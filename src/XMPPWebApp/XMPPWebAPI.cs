/*
 * Copyright (c) 2010-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of XMPPWebApp <https://www.github.com/Vanaheimr/XMPPWebApp>
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Passkeys;
using org.GraphDefined.Vanaheimr.Ratatoskr;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Account;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Chats;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Rooms;

#endregion

namespace org.GraphDefined.Vanaheimr.XMPPWebApp
{

    /// <summary>
    /// The JSON API the browser talks to, registered at "/api": the sign-in,
    /// the account, the list of chats, the messages of one chat, sending, and
    /// one Server-Sent Events stream that carries everything that happens.
    /// </summary>
    /// <remarks>
    /// It lives in its own HTTPAPI so that unknown API paths never reach the
    /// single-page-application fallback of the web HTTPAPI at "/": Hermod
    /// dispatches a request to the most specific HTTPAPI first.
    ///
    /// Everything below /api/v1 except the sign-in itself needs the session
    /// cookie. The XMPP side - the account, the client made from it, and which
    /// of its events end up where - lives in XMPPWebAPI.XMPP.cs.
    /// </remarks>
    public sealed partial class XMPPWebAPI : HTTPExtAPI
    {

        #region Data

        /// <summary>
        /// How long a file may take to arrive from the browser. The upload
        /// service has the same time to take it, as it is passed on while it
        /// arrives.
        /// </summary>
        public static readonly TimeSpan FileSendTimeout = TimeSpan.FromMinutes(10);

        /// <summary>
        /// XEP-0454: the largest file that is sent encrypted, 256 MByte.
        /// </summary>
        /// <remarks>
        /// One in the clear is passed on as it arrives; this one is held in
        /// memory whole, and more than once, because the tag of AES-GCM covers
        /// all of it. So it is this process that needs a limit where the upload
        /// service names none.
        /// </remarks>
        public const Int64 MaxEncryptedFileSize = 256L * 1024 * 1024;

        /// <summary>
        /// XEP-0454: what the encryption adds to a file, the tag.
        /// </summary>
        private const Int64 EncryptionOverhead = 16;

        /// <summary>
        /// The default root path of this API.
        /// </summary>
        public static readonly HTTPPath  DefaultRootPath     = HTTPPath.Parse("/api");

        /// <summary>
        /// The identification of the Server-Sent Events source.
        /// </summary>
        public const           String    EventSourceName     = "chat";

        /// <summary>
        /// A session ends when it was not used for this long.
        /// </summary>
        /// <remarks>
        /// Named here rather than left to HTTPExtAPI, whose sessions have no
        /// idle timeout at all and last thirty days. That is a reasonable answer
        /// for a service people sign in to from their own machines; it is the
        /// wrong one for a page that holds somebody's chat archive open, where
        /// the browser left behind is the likelier way in than the password.
        /// </remarks>
        public static readonly TimeSpan  SessionIdleTime     = TimeSpan.FromHours(12);

        /// <summary>
        /// A session ends this long after the sign-in at the latest, used or
        /// not.
        /// </summary>
        public static readonly TimeSpan  SessionLifetime     = TimeSpan.FromDays(7);

        /// <summary>
        /// How long a failed sign-in waits before it answers. Not a lock-out,
        /// just enough to make guessing a slow business.
        /// </summary>
        public static readonly TimeSpan  FailedLoginDelay    = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// The most characters a message may have.
        /// </summary>
        public const           Int32     MaxMessageLength    = 10_000;

        /// <summary>
        /// The most messages one scroll into the past may ask the archive for.
        /// </summary>
        public const           Int32     MaxHistoryPageSize  = 500;

        private readonly DateTimeOffset  startedAt           = DateTimeOffset.UtcNow;
        private readonly ILogger         logger;
        private readonly ILoggerFactory? loggerFactory;

        /// <summary>
        /// The conversations that have been told, once, that a message of
        /// theirs went out unencrypted.
        /// </summary>
        /// <remarks>
        /// Not in the <see cref="ChatStore"/> and not on disk: this is about
        /// what has been said to whoever is looking at the page, not about
        /// what a conversation is. A restart says it again, and should -
        /// nobody saw the first one.
        ///
        /// <b>An encrypted message does not take an address out again</b>,
        /// and the reason is <see cref="HowToSend"/>: a conversation that has
        /// been encrypted once is refused rather than written in the clear,
        /// so this sentence can only ever belong to a conversation in which
        /// nothing has ever travelled encrypted. Re-arming it after an
        /// encrypted message would be a line reachable by nothing - except
        /// through a thousand further messages, which is how long the store
        /// holds one before the encrypted one it remembers falls out of it.
        ///
        /// <b>Two things do</b>, and both are somebody having been told the
        /// opposite since: the lock above the conversation being set back to
        /// trying, and the notice that a device of theirs has shown up. After
        /// either, a line in the clear is news again.
        /// </remarks>
        private readonly ConcurrentDictionary<String, Byte>
                                         saidItWentInTheClear  = new();

        /// <summary>
        /// The contacts whose sessions are being replaced right now - see
        /// <see cref="RenewEncryption"/>.
        /// </summary>
        private readonly ConcurrentDictionary<String, Byte>
                                         beingRenewed          = new();

        /// <summary>
        /// What the file behind <see cref="NoOmemoChats"/> is called below the
        /// OMEMO directory.
        /// </summary>
        public const String NoOmemoFileName = "no-omemo-chats.json";

        /// <summary>
        /// And what it is called while the older version of OMEMO is spoken as
        /// well - see <see cref="NoOmemoChats"/>.
        /// </summary>
        public const String NoOmemoAtAllFileName = "no-omemo-at-all-chats.json";

        #endregion

        #region Properties

        /// <summary>
        /// The version reported by the status resource.
        /// </summary>
        public String                    Version     { get; }

        /// <summary>
        /// The conversations, as far as this process has seen them.
        /// </summary>
        public ChatStore                 Chats          { get; }

        /// <summary>
        /// Where the conversations are kept between starts, or null when
        /// nothing is kept.
        /// </summary>
        public ChatArchive?              Archive        { get; }

        /// <summary>
        /// How much of the archive is loaded into the store at a start, and
        /// therefore how far back a browser can look without asking for more.
        /// </summary>
        public TimeSpan                  HistoryWindow  { get; }

        /// <summary>
        /// XEP-0384: the conversations somebody turned encryption off for, or
        /// null when there is no OMEMO at all.
        /// </summary>
        public PlaintextChats?           PlaintextChats { get; }

        /// <summary>
        /// XEP-0384: the conversations whose far end was found to publish no
        /// OMEMO device, or null when there is no OMEMO at all.
        /// </summary>
        /// <remarks>
        /// The same kind of file as <see cref="PlaintextChats"/> and
        /// deliberately not the same file: that one holds what somebody
        /// decided, this one what a server answered, and only one of the two
        /// may be taken back by the program on its own.
        ///
        /// <b>One file per question.</b> "Publishes no device" was asked about the
        /// newer version only, or about both, and whoever uses Conversations is a
        /// yes to the first and a no to the second. With one file for both, the
        /// contacts the older version is switched on for would be the ones it is
        /// never tried with.
        /// </remarks>
        public PlaintextChats?           NoOmemoChats   { get; }

        /// <summary>
        /// What went over the wire last, for when something was odd.
        /// </summary>
        public StanzaTrace               Trace          { get; } = new ();

        /// <summary>
        /// XEP-0045: the rooms this app is in.
        /// </summary>
        /// <remarks>
        /// Beside <see cref="Chats"/> and never inside it. A room looks like a
        /// conversation and none of the rules underneath are the same - see
        /// <see cref="RoomStore"/>, and D116, where Ratatoskr made the same
        /// split for the same reason.
        /// </remarks>
        public RoomStore                 Rooms          { get; }

        /// <summary>
        /// XEP-0084: the faces in the conversation list, or null when there is
        /// nowhere to keep them.
        /// </summary>
        /// <remarks>
        /// The same shape as <see cref="Archive"/> and
        /// <see cref="PlaintextChats"/>: a place to keep things, or nothing and
        /// the feature is not there. Nothing is fetched and no route answers
        /// when this is null, which is what a process started without a data
        /// directory gets.
        /// </remarks>
        public AvatarStore?              Avatars        { get; }

        /// <summary>
        /// The Server-Sent Events source every browser hangs on (/api/v1/events).
        /// </summary>
        public HTTPEventSource<JObject>  Events         { get; }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Create and register the JSON API within the given HTTP server.
        /// Nothing connects yet: <see cref="ConnectAsync"/> does, once the
        /// web server answers.
        /// </summary>
        /// <param name="HTTPServer">The HTTP server.</param>
        /// <param name="AccountFile">The file the account settings live in.</param>
        /// <param name="Settings">The account to start with, or null when none is configured yet.</param>
        /// <param name="Source">Where those settings came from.</param>
        /// <param name="RootPath">The root path of the API, "/api" by default.</param>
        /// <param name="Version">The version reported by the status resource.</param>
        /// <param name="Chats">The chat store; an empty one by default.</param>
        /// <param name="Archive">Where the conversations are kept, or null to keep none.</param>
        /// <param name="HistoryWindow">How much of the archive is loaded at a start.</param>
        /// <param name="OmemoDirectory">XEP-0384: where the OMEMO keys live, or null to do no OMEMO.</param>
        /// <param name="LegacyOmemo">Whether the older version of OMEMO is spoken as well - see <see cref="LegacyOmemo"/>.</param>
        /// <param name="DataDirectory">Where the account database and the logs go.</param>
        /// <param name="SecureCookies">Whether the session cookie is marked Secure - true behind TLS.</param>
        /// <param name="WebAuthnSettings">Passkeys, or null not to register those routes at all.</param>
        /// <param name="LoggerFactory">An optional logger factory, handed on to every XMPP client.</param>
        public XMPPWebAPI(HTTPServer        HTTPServer,
                          AccountFile       AccountFile,
                          AccountSettings?  Settings        = null,
                          AccountSource     Source          = AccountSource.None,
                          HTTPPath?         RootPath        = null,
                          String?           Version         = null,
                          ChatStore?        Chats           = null,
                          ChatArchive?      Archive         = null,
                          TimeSpan?         HistoryWindow   = null,
                          String?            OmemoDirectory    = null,
                          Boolean            LegacyOmemo       = false,
                          String             DataDirectory     = "",
                          Boolean            SecureCookies     = false,
                          WebAuthnSettings?  WebAuthnSettings  = null,
                          ILoggerFactory?    LoggerFactory     = null)

            : base(HTTPServer,
                   RootPath:              RootPath ?? DefaultRootPath,
                   Description:           I18NString.Create("XMPP WebApp JSON API"),

                   // What this application does not have and does not want: the
                   // HTML templates of the account pages - this front end is a
                   // single-page application of its own - and the notification
                   // machinery, which wants an SMTP submission client and an
                   // e-mail address for a robot. Sign-up is a separate object
                   // (SelfSignUpAPI) and is simply never made.
                   SkipURLTemplates:      true,
                   DisableNotifications:  true,

                   LoggingPath:               DataDirectory,
                   HTTPCookiePath:            "/",
                   UseSecureCookies:          SecureCookies,

                   MaxSignInSessionLifetime:  SessionLifetime,
                   SessionIdleTimeout:        SessionIdleTime,

                   // Null and the seven passkey routes are not registered at
                   // all; set and they are. What decides it is whether this
                   // process can name one origin a browser will accept - see
                   // Program.cs.
                   WebAuthnSettings:          WebAuthnSettings)

        {

            this.Version        = Version
                                      ?? typeof(XMPPWebAPI).Assembly.GetName().Version?.ToString(3)
                                      ?? "0.0.0";

            this.AccountFile    = AccountFile;
            this.Chats          = Chats ?? new ChatStore();
            this.Rooms          = new RoomStore();
            this.JoinedRooms    = new JoinedRooms(DataDirectory.Length == 0
                                                      ? null
                                                      : Path.Combine(DataDirectory, XMPPWebApp.Rooms.JoinedRooms.DefaultFileName));
            this.Archive        = Archive;
            this.HistoryWindow  = HistoryWindow ?? ChatArchive.DefaultHistoryWindow;
            this.OmemoDirectory = OmemoDirectory;
            this.LegacyOmemo    = LegacyOmemo && OmemoDirectory is not null;

            // Beside the keys, and only when there are keys: without OMEMO
            // there is nothing to turn off.
            this.PlaintextChats = OmemoDirectory is null
                                      ? null
                                      : new PlaintextChats(Path.Combine(OmemoDirectory, XMPPWebApp.Chats.PlaintextChats.DefaultFileName));

            this.NoOmemoChats   = OmemoDirectory is null
                                      ? null
                                      : new PlaintextChats(Path.Combine(OmemoDirectory, LegacyOmemo
                                                                                            ? NoOmemoAtAllFileName
                                                                                            : NoOmemoFileName));

            // And the faces beside them, when there is a directory to put them
            // in. An empty DataDirectory means this process was given nowhere
            // to write, and "nowhere" is not the working directory.
            this.Avatars        = DataDirectory.Length == 0
                                      ? null
                                      : new AvatarStore(DataDirectory);
            this.loggerFactory  = LoggerFactory;
            this.logger         = LoggerFactory?.CreateLogger<XMPPWebAPI>() ?? NullLogger<XMPPWebAPI>.Instance;

            // Hermod caches the last events and replays them to a new client.
            // The browser ignores everything older than the snapshot it loaded,
            // so a replay costs nothing but bytes; what it buys is that a browser
            // which reconnects after a hiccup gets what it missed in between.
            this.Events         = this.AddJSONEventSource(
                                      HTTPEventSource_Id.Parse(EventSourceName),
                                      MaxNumberOfCachedEvents:  200,
                                      RetryInterval:            TimeSpan.FromSeconds(2),
                                      EnableLogging:            false
                                  );

            this.Chats.OnChatChanged     += (sequence, chat)    => Publish("chat",    sequence, new JObject(new JProperty("chat",    chat.   ToJSON())));

            // Sub-events of their own, and not "chat" with a flag on it: a page
            // that shows rooms is a different page, and it must not have to
            // filter every conversation event to find out whether this one is
            // for it. Nothing is archived - see RoomStore.
            this.Rooms.OnRoomChanged     += (sequence, room)    => Publish("room",        sequence, new JObject(new JProperty("room",    room.   ToJSON())));
            this.Rooms.OnRoomMessage     += (sequence, message) => Publish("roomMessage", sequence, new JObject(new JProperty("message", message.ToJSON())));

            // Into the archive first, then to the browsers: both are a handover
            // that returns at once - a queue and a fire-and-forget - and of the
            // two, the one that must not be dropped goes first.
            this.Chats.OnMessageChanged  += (sequence, message) => {
                                                this.Archive?.Record(message);
                                                Publish("message", sequence, new JObject(new JProperty("message", message.ToJSON())));
                                            };

            // A file the archive fetched becomes part of its message, which
            // sends it on to the browsers - and, through the handler above,
            // back into the archive, where the line is recognised as one
            // already written.
            //
            // "this." throughout, and not for tidiness: the parameters of this
            // constructor shadow the properties, and one of them may be null
            // where the property never is.
            if (this.Archive is not null)
            {

                this.Archive.OnMediaStored += (chat, messageId, media) => this.Chats.AttachMedia(chat, messageId, media);

                // Who answers the one question MediaPrefetch.RosterChats asks.
                // The store is asked at the moment of the fetch rather than
                // read once: a contact added this afternoon is a known contact
                // this afternoon, and one removed is not.
                this.Archive.IsAKnownContact = this.Chats.IsAKnownContact;

            }

            if (Settings is not null)
            {
                this.Settings  = Settings;
                this.Source    = Source == AccountSource.None ? AccountSource.File : Source;
                this.Client    = WireUp(Settings);

                Archive?.UseAccount(Settings.BareJID);
                Avatars?.UseAccount(Settings.BareJID);

            }

            // A file takes as long as the line it comes over, and the thirty
            // seconds a request body has by default are for a request. It can
            // only be said for the whole server. What a stranger gains by it is
            // a connection held open for longer, at the routes that read a body
            // before anybody is signed in - the sign-in itself, first of all.
            // The routes of this class refuse before they read, and what is
            // left unread is thrown away within the receive timeout.
            if (HTTPServer.BodyReadTimeout != Timeout.InfiniteTimeSpan &&
                HTTPServer.BodyReadTimeout <  FileSendTimeout)
                HTTPServer.BodyReadTimeout = FileSendTimeout;

            RegisterURLTemplates();

        }

        #endregion


        #region (private) RegisterURLTemplates()

        private void RegisterURLTemplates()
        {

            // The sign-in, the sign-out and "who am I" are not registered
            // here any more: they come from HTTPExtAPI as /api/auth/login,
            // /api/auth/logout and /api/auth/me, together with the password
            // change and - once WebAuthnSettings is set - the passkeys. What is
            // left below is this application's own API, which is what the "v1"
            // was ever a promise about.

            AddHandler(HTTPPath.Root + "v1/status",                   GetStatus,      HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/connection/reconnect",     Reconnect,      HTTPMethod.POST);

            AddHandler(HTTPPath.Root + "v1/account",                  GetAccount,     HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/account",                  PutAccount,     HTTPMethod.PUT);
            AddHandler(HTTPPath.Root + "v1/account",                  DeleteAccount,  HTTPMethod.DELETE);

            // XEP-0084. The own picture hangs off the account because that is
            // what it is a property of; everybody's picture, ours included, is
            // read back through the one address below, which is keyed by the
            // hash of the bytes and not by whose face it is.
            AddHandler(HTTPPath.Root + "v1/account/avatar",           PutOwnAvatar,     HTTPMethod.PUT);
            AddHandler(HTTPPath.Root + "v1/account/avatar",           DeleteOwnAvatar,  HTTPMethod.DELETE);
            AddHandler(HTTPPath.Root + "v1/avatars/{id}",             GetAvatar,        HTTPMethod.GET);

            // The web login of this page used to be a route of its own here.
            // It is HTTPExtAPI's now: GET and PUT /api/auth/me for the account
            // itself, POST /api/auth/password to change the password.

            AddHandler(HTTPPath.Root + "v1/chats",                    ListChats,      HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/chats",                    OpenChat,       HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/messages",     GetMessages,    HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/search",       SearchMessages, HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/messages",     SendMessage,    HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/media/{name}", GetMedia,       HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/files",        GetFileLimit,   HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/files",        SendFile,       HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/read",         MarkRead,       HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/encryption",   SetEncryption,  HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/encryption/renew", RenewEncryption, HTTPMethod.POST);

            AddHandler(HTTPPath.Root + "v1/debug/stanzas",            GetStanzas,     HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/debug/stanzas",            SetStanzas,     HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/state",        SendChatState,  HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/chats/{jid}/contact",      Contact,        HTTPMethod.POST);

            // XEP-0045. Their own branch of the API, because they are their own
            // view: nothing below /rooms is a conversation and nothing below
            // /chats is a room.
            AddHandler(HTTPPath.Root + "v1/rooms",                    ListRooms,      HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/rooms",                    JoinRoom,       HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/rooms/{jid}",              LeaveRoom,      HTTPMethod.DELETE);
            AddHandler(HTTPPath.Root + "v1/rooms/{jid}/messages",     GetRoomMessages, HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/rooms/{jid}/messages",     SendRoomMessage, HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/rooms/{jid}/read",         MarkRoomRead,   HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/rooms/{jid}/subject",      SetRoomSubject, HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/rooms/{jid}/encryption",   OpenRoomUp,     HTTPMethod.POST);

            AddHandler(HTTPMethod.GET,
                       HTTPPath.Root + "v1/events",
                       HTTPContentType.Text.EVENTSTREAM,
                       StreamEvents);

            // Everything else below /api answers with a JSON 404 instead of
            // Hermod's mixed 404/500 for unknown paths.
            foreach (var method in new[] { HTTPMethod.GET, HTTPMethod.HEAD, HTTPMethod.POST, HTTPMethod.PUT, HTTPMethod.DELETE })
                AddHandler(HTTPPath.Root + "{path..}", UnknownPath, method);

        }

        #endregion


        #region (private) GetStatus      (Request)

        /// <summary>
        /// GET /api/v1/status: the XMPP connection as it is right now.
        /// </summary>
        private Task<HTTPResponse> GetStatus(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            var now = DateTimeOffset.UtcNow;

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           new JObject(
                               new JProperty("service",           "XMPP WebApp"),
                               new JProperty("version",           Version),
                               new JProperty("hermod",            typeof(HTTPServer).Assembly.GetName().Version?.ToString(3)),
                               new JProperty("ratatoskr",         typeof(XMPPClient).Assembly.GetName().Version?.ToString(3)),
                               new JProperty("timestamp",         now.ToString("o")),
                               new JProperty("uptime",            (now - startedAt).ToString(@"d\.hh\:mm\:ss")),
                               new JProperty("connection",        ConnectionJSON()),
                               new JProperty("account",           AccountJSON()),
                               new JProperty("contacts",          Client?.Roster.Items.Count ?? 0),
                               new JProperty("chats",             Chats.Count),
                               new JProperty("unread",            Chats.Unread),

                               // Counted apart, like everything else about
                               // rooms: adding them into "unread" would make
                               // the number on the chat page wrong.
                               new JProperty("rooms",             Rooms.Count),
                               new JProperty("roomsUnread",       Rooms.Unread),
                               new JProperty("sessions",          Sessions.Count),
                               new JProperty("seq",               Chats.Sequence)
                           )
                       )
                   );

        }

        #endregion

        #region (private) Reconnect      (Request)

        /// <summary>
        /// POST /api/v1/connection/reconnect: connect now, rather than when the
        /// next attempt is due or when nothing is going to happen by itself any
        /// more. 409 while connected or connecting, or without an account.
        /// </summary>
        private Task<HTTPResponse> Reconnect(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return Task.FromResult(refused);

            if (Client is null)
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.Conflict, "No XMPP account is configured yet."));

            if (Client.IsConnected)
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.Conflict, "Already connected."));

            if (!StartConnecting())
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.Conflict, "Already connecting."));

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.Accepted,
                           new JObject(new JProperty("connection", ConnectionJSON()))
                       )
                   );

        }

        #endregion


        #region (private) GetAccount     (Request)

        /// <summary>
        /// GET /api/v1/account: the account settings without the password, and
        /// the connection made from them.
        /// </summary>
        private Task<HTTPResponse> GetAccount(HTTPRequest Request)

            => Task.FromResult(
                   TryGetSession(Request, out _, out var unauthorized)
                       ? JSONResponse(Request, HTTPStatusCode.OK, AccountResponseJSON())
                       : unauthorized
               );

        #endregion

        #region (private) PutAccount     (Request)

        /// <summary>
        /// PUT /api/v1/account with {"jid", "password", "websocket",
        /// "minimumSasl", "allowInsecure", "trustAnnouncement"}: writes the
        /// account file, drops the old connection and connects anew. An empty
        /// password keeps the one already stored - but only for the same
        /// account on the same endpoint, see
        /// <see cref="AccountSettings.RefuseStoredPassword"/>.
        /// </summary>
        private async Task<HTTPResponse> PutAccount(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var errorResponse))
                return errorResponse;

            // Before anything is read out of the body: a session that was left
            // open must not be able to reconfigure the account it can read.
            if (Unconfirmed(Request, json, out var unconfirmed))
                return unconfirmed;

            var password    = json.Value<String>("password");
            var fromTheFile = String.IsNullOrEmpty(password);

            if (fromTheFile)
                password = Settings?.Password;

            if (!AccountSettings.TryCreate(json.Value<String>("jid"),
                                           password,
                                           json.Value<String>("websocket"),
                                           json.Value<String>("minimumSasl"),
                                           json.Value<Boolean?>("allowInsecure")     ?? false,
                                           json.Value<Boolean?>("trustAnnouncement") ?? false,
                                           out var settings,
                                           out var error))
            {
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);
            }

            // A password the browser is never shown must not be one the browser
            // can send elsewhere either. Reusing the stored one is a convenience
            // for the same account on the same endpoint and nothing beyond that:
            // saving a new endpoint - or a new domain, which an endpointless
            // account is asked for by name - means typing the password again.
            // Checked after TryCreate so that what is compared is the endpoint
            // as it was understood, not the text that arrived.
            if (fromTheFile &&
                AccountSettings.RefuseStoredPassword(Settings, settings) is String refusal)
            {
                logger.LogWarning("An account change to {Account} was refused: the stored password would have gone somewhere else.", settings);
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, refusal);
            }

            try
            {
                await ApplyAccountAsync(settings);
            }
            catch (Exception e)
            {
                logger.LogError("The account could not be saved to '{File}': {Error}", AccountFile.Path, e.Message);
                return ErrorJSON(Request, HTTPStatusCode.InternalServerError, $"The account could not be saved to '{AccountFile.Path}': {e.Message}");
            }

            logger.LogInformation("Account changed to {Account}", settings);

            return JSONResponse(Request, HTTPStatusCode.OK, AccountResponseJSON());

        }

        #endregion

        #region (private) DeleteAccount  (Request)

        /// <summary>
        /// DELETE /api/v1/account: forgets the account, deletes the file,
        /// disconnects. The next start asks again.
        /// </summary>
        private async Task<HTTPResponse> DeleteAccount(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            // A DELETE that carries a body is unusual and is the lesser oddity:
            // the alternative is the confirmation in a query string, where it
            // would end up in every log this request passes.
            var json = new JObject();

            if (Request.HTTPBodyAsUTF8String is { Length: > 0 } body)
            {
                try
                {
                    json = JObject.Parse(body);
                }
                catch (Exception)
                {
                    return ErrorJSON(Request, HTTPStatusCode.BadRequest, "Invalid JSON.");
                }
            }

            if (Unconfirmed(Request, json, out var unconfirmed))
                return unconfirmed;

            try
            {
                await ForgetAccountAsync();
            }
            catch (Exception e)
            {
                logger.LogError("The account file '{File}' could not be removed: {Error}", AccountFile.Path, e.Message);
                return ErrorJSON(Request, HTTPStatusCode.InternalServerError, $"The account file could not be removed: {e.Message}");
            }

            logger.LogInformation("Account forgotten");

            return JSONResponse(Request, HTTPStatusCode.OK, AccountResponseJSON());

        }

        #endregion


        #region (private) ListChats      (Request)

        /// <summary>
        /// GET /api/v1/chats: every conversation, the most recently active first.
        /// </summary>
        private Task<HTTPResponse> ListChats(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            var sequence = Chats.Snapshot(out var chats);

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           new JObject(
                               new JProperty("seq",    sequence),
                               new JProperty("chats",  new JArray(chats.Select(chat => chat.ToJSON())))
                           )
                       )
                   );

        }

        #endregion

        #region (private) OpenChat       (Request)

        /// <summary>
        /// POST /api/v1/chats with {"jid"}: a conversation with somebody who
        /// is not in the list yet.
        /// </summary>
        private Task<HTTPResponse> OpenChat(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return Task.FromResult(refused);

            if (!TryParseJSONObject(Request, out var json, out var errorResponse))
                return Task.FromResult(errorResponse);

            if (!TryParseChatJID(json.Value<String>("jid"), out var jid, out var error))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, error));

            var chat = Chats.Open(jid);

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.Created,
                           new JObject(
                               new JProperty("seq",   Chats.Sequence),
                               new JProperty("chat",  chat.ToJSON())
                           )
                       )
                   );

        }

        #endregion

        #region (private) GetMessages    (Request)

        /// <summary>
        /// GET /api/v1/chats/{jid}/messages: the conversation, oldest message
        /// first. Looking at it is reading it: the unread count drops to zero.
        ///
        /// With <c>?before=&lt;timestamp&gt;</c> it answers the other question -
        /// what was said before that - out of the archive, and changes nothing:
        /// how far somebody has scrolled back is their browser's business.
        /// <c>?limit=</c> says how many, 100 by default.
        /// </summary>
        private Task<HTTPResponse> GetMessages(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, error));

            var limit = Math.Clamp(Request.QueryString.GetInt32("limit") ?? ChatArchive.DefaultPageSize,
                                   1,
                                   MaxHistoryPageSize);

            #region ?before=... - the older messages, straight from the archive

            if (Request.QueryString.GetString("before") is String beforeText)
            {

                if (!DateTimeOffset.TryParse(beforeText,
                                             System.Globalization.CultureInfo.InvariantCulture,
                                             System.Globalization.DateTimeStyles.RoundtripKind,
                                             out var before))
                {
                    return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest,
                                                     $"'{beforeText}' is not a timestamp."));
                }

                if (Archive is null)
                    return Task.FromResult(
                               JSONResponse(
                                   Request,
                                   HTTPStatusCode.OK,
                                   new JObject(
                                       new JProperty("seq",       Chats.Sequence),
                                       new JProperty("before",    before.ToString("o")),
                                       new JProperty("messages",  new JArray()),
                                       new JProperty("hasMore",   false)
                                   )
                               )
                           );

                var (older, hasMore) = Archive.LoadBefore(jid, before, limit);

                return Task.FromResult(
                           JSONResponse(
                               Request,
                               HTTPStatusCode.OK,
                               new JObject(
                                   new JProperty("seq",       Chats.Sequence),
                                   new JProperty("before",    before.ToString("o")),
                                   new JProperty("messages",  new JArray(older.Select(message => message.ToJSON()))),
                                   new JProperty("hasMore",   hasMore)
                               )
                           )
                       );

            }

            #endregion

            // A deep link to somebody nobody has talked to yet opens the chat.
            Chats.Open(jid);
            Chats.MarkRead(jid);

            // And the question an encrypted message to them would otherwise
            // ask with somebody already waiting for it to go out: which
            // devices they have. Asked here, where a conversation is being
            // opened anyway, it is answered long before anybody has finished
            // typing - and asked at all only once per quarter of an hour, see
            // OmemoDeviceLists.
            //
            // Neither awaited nor reported: it is a head start and nothing
            // more, and whatever it does not bring, the sending asks for
            // itself.
            //
            // What comes back is also what keeps the note "this contact does
            // no OMEMO" honest in both directions - see LookAgainAsync.
            if (Client is { IsConnected: true } client && client.OmemoEnabled)
                _ = LookAgainAsync(client, jid);

            Chats.TrySnapshot(jid, out var sequence, out var chat, out var messages);

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           new JObject(
                               new JProperty("seq",       sequence),
                               new JProperty("chat",      chat?.ToJSON()),
                               new JProperty("messages",  new JArray(messages.Select(message => message.ToJSON()))),
                               new JProperty("hasMore",   HasOlderThan(jid, messages))
                           )
                       )
                   );

        }


        /// <summary>
        /// Whether the archive holds anything of this conversation from before
        /// what the browser is about to be handed - which is what tells the
        /// browser whether scrolling up leads anywhere.
        /// </summary>
        private Boolean HasOlderThan(JID                             Chat,
                                     IReadOnlyList<ChatMessage>      Loaded)

            => Archive is not null &&
               Archive.HasOlderThan(Chat,
                                    Loaded.Count > 0
                                        ? Loaded[0].Timestamp
                                        : DateTimeOffset.UtcNow);

        #endregion

        #region (private) GetMedia       (Request)

        /// <summary>
        /// GET /api/v1/chats/{jid}/media/{name}: a file that was shared in this
        /// conversation and fetched into the archive.
        /// </summary>
        /// <remarks>
        /// It is served from this program's own origin, so what it is served as
        /// is a security decision and not a convenience: only the types
        /// <see cref="MediaStore"/> is willing to keep are named, everything
        /// else is a download, and nothing is ever sniffed. The
        /// Content-Security-Policy of the page does the same job from the other
        /// side.
        ///
        /// A session is required, like everywhere below /api/v1 - the pictures
        /// of a conversation are the conversation.
        /// </remarks>
        private Task<HTTPResponse> GetMedia(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, error));

            if (Archive is null ||
                !Archive.TryGetMedia(jid, Request.TryGetURLParameter("name"), out var path, out var contentType))
            {
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.NotFound, "No such file."));
            }

            Byte[] content;

            try
            {
                content = File.ReadAllBytes(path!);
            }
            catch (Exception e)
            {
                logger.LogWarning("'{Path}' could not be read: {Error}", path, e.Message);
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.InternalServerError, "The file could not be read."));
            }

            var builder = new HTTPResponse.Builder(Request) {
                              HTTPStatusCode  = HTTPStatusCode.OK,
                              ContentType     = HTTPContentType.TryParse(contentType ?? "", out var parsed)
                                                    ? parsed
                                                    : HTTPContentType.Application.OCTETSTREAM,
                              Content         = content,
                              // The name is the time it arrived: a file in here
                              // never changes, and nothing but this session may
                              // see it - so a browser may keep it, and no proxy
                              // may.
                              CacheControl    = "private, max-age=31536000, immutable"
                          };

            // A type this program does not vouch for is not opened in a tab.
            if (contentType is null)
                builder.SetHeaderField("Content-Disposition", "attachment");

            return Task.FromResult(builder.WithCommonSecurityHeaders().AsImmutable);

        }

        #endregion

        #region (private) The rooms (XEP-0045)

        /// <summary>
        /// GET /api/v1/rooms: the rooms this app is in.
        /// </summary>
        private Task<HTTPResponse> ListRooms(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            var sequence = Rooms.Snapshot(out var rooms);

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           new JObject(
                               new JProperty("seq",    sequence),
                               new JProperty("rooms",  new JArray(rooms.Select(room => room.ToJSON())))
                           )
                       )
                   );

        }

        /// <summary>
        /// POST /api/v1/rooms with <c>{ jid, nick }</c>: enters a room.
        /// </summary>
        /// <remarks>
        /// <b>A room that does not exist comes into being by this</b>, and comes
        /// into being <i>locked</i> until its owner configures it (section
        /// 10.1.2) - so an owner's join is followed by the empty submit that
        /// unlocks it. Without that, somebody creates a room nobody else can
        /// enter and no error anywhere says so.
        ///
        /// The refusal is an answer and not a failure: a nickname already taken,
        /// a members-only room, a ban. It goes back with the status the
        /// condition earns, and the room stays in the list carrying the reason.
        /// </remarks>
        private async Task<HTTPResponse> JoinRoom(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!Request.TryParseJSONObjectRequestBody(out var json, out var wrong))
                return wrong;

            if (!TryParseChatJID(json["jid"]?.Value<String>(), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            var nick = json["nick"]?.Value<String>()?.Trim() is { Length: > 0 } wanted
                           ? wanted
                           : client.BareJid.Localpart ?? "me";

            // A nickname is the resource of the address the room writes somebody
            // under, so one carrying a '/' names a different room entirely.
            if (nick.Contains('/') || nick.Contains('@'))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest,
                                 "A nickname cannot contain '/' or '@'.");

            // Refused here and not left to the library: it puts the room into
            // its table before it builds the address, so a nickname that is no
            // resource (RFC 7622) left a room half entered - and one carrying
            // a control character would have reached the stream at all.
            // Refused rather than cleaned, because the name somebody walks in
            // under is theirs to choose, not this program's to change.
            if (XmlText.Sanitize(nick) != nick || !JID.TryParse($"{jid.Bare}/{nick}", out _))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest,
                                 "That is not a usable nickname.");

            Rooms.Joining(jid, nick);

            MucJoinOutcome outcome;

            try
            {
                outcome = await client.JoinRoomAsync(jid, nick);
            }
            catch (Exception e)
            {
                Rooms.Refused(jid, e.Message);
                logger.LogWarning("Entering {Room} failed: {Error}", jid, e.Message);
                return ErrorJSON(Request, HTTPStatusCode.BadGateway, $"The room could not be entered: {e.Message}");
            }

            if (!outcome.Joined)
            {

                var why = outcome.TimedOut
                              ? "The room never answered."
                              : $"The service refused: {outcome.Refusal?.Condition ?? "unknown"}.";

                Rooms.Refused(jid, why);

                return ErrorJSON(Request,
                                 outcome.TimedOut ? HTTPStatusCode.GatewayTimeout : HTTPStatusCode.Conflict,
                                 why);

            }

            // A room this join brought into being is locked until it is
            // configured, and nobody else can enter in the meantime.
            if (outcome.Room!.WasCreated && !await client.CreateInstantRoomAsync(jid))
                logger.LogWarning("{Room} was created and stayed locked: nobody else can enter it", jid);

            JoinedRooms.Add(client.BareJid, jid, outcome.Room.Nick);

            RoomJoined(client, outcome.Room);

            Rooms.TrySnapshot(jid, out var sequence, out var summary, out _);

            return JSONResponse(
                       Request,
                       HTTPStatusCode.Created,
                       new JObject(
                           new JProperty("seq",   sequence),
                           new JProperty("room",  summary?.ToJSON())
                       )
                   );

        }

        /// <summary>
        /// DELETE /api/v1/rooms/{jid}: leaves a room.
        /// </summary>
        private async Task<HTTPResponse> LeaveRoom(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            // Before the room is told, and not after: whoever is just being
            // brought back into it looks here to find out that they no longer
            // want to be.
            if (Settings is not null)
                JoinedRooms.Remove(Settings.BareJID, jid);

            if (Client is { IsConnected: true } client)
                await client.LeaveRoomAsync(jid);

            // Out of the list either way. A room this app is not connected to is
            // one it is not in, whatever the service still thinks.
            ForgetRoom(jid);

            return NoContent(Request);

        }

        /// <summary>
        /// GET /api/v1/rooms/{jid}/messages: what has been said in it.
        /// </summary>
        /// <remarks>
        /// What this app has seen since it started, and no more. Rooms are not
        /// archived here - a room keeps its history on the server (XEP-0313),
        /// which is the one place it belongs, because somebody joining later
        /// gets it from there too.
        /// </remarks>
        private Task<HTTPResponse> GetRoomMessages(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, error));

            if (!Rooms.TrySnapshot(jid, out var sequence, out var summary, out var messages))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.NotFound, "This app is not in that room."));

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           new JObject(
                               new JProperty("seq",       sequence),
                               new JProperty("room",      summary!.ToJSON()),
                               new JProperty("messages",  new JArray(messages.Select(m => m.ToJSON())))
                           )
                       )
                   );

        }

        /// <summary>
        /// POST /api/v1/rooms/{jid}/messages with <c>{ body }</c>: says
        /// something in a room.
        /// </summary>
        /// <remarks>
        /// <b>Encrypted when the room can carry it, in the clear when it
        /// cannot</b>, and the line says which of the two it was - the same rule
        /// a conversation follows, with a different thing deciding it. A chat is
        /// encrypted when the far end has a device that can read it; a room can
        /// be encrypted in only when it names its occupants, because one
        /// encrypts to real addresses (D125).
        ///
        /// A refusal from the encrypted path is <b>not</b> quietly retried in
        /// the clear. It means somebody present could not have read it, and
        /// sending anyway behind the writer's back is the mistake this whole
        /// lane exists to avoid.
        /// </remarks>
        private async Task<HTTPResponse> SendRoomMessage(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (!Request.TryParseJSONObjectRequestBody(out var json, out var wrong))
                return wrong;

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            // XEP-0424 in a room. The page names the line by its id; what
            // goes on the wire is the name the room gave it, which the store
            // carries beside that id - a retraction by the wrong one names,
            // for every other reader, a line that is not the one that was
            // meant.
            if (json.Value<String>("retracts") is String retracts && retracts.Length > 0)
            {

                if (!Rooms.TrySnapshot(jid, out _, out var here, out _) || here is null)
                    return ErrorJSON(Request, HTTPStatusCode.NotFound, "Not in that room.");

                if (Rooms.Find(jid, retracts) is not RoomMessage line || !line.Mine)
                    return ErrorJSON(Request, HTTPStatusCode.NotFound,
                                     "There is no line of ours by that name in this room. A " +
                                     "retraction may only take back what this account said.");

                if (line.RetractableId is not String named)
                    return ErrorJSON(Request, HTTPStatusCode.Conflict,
                                     "The room has given that line no name everybody shares " +
                                     "(XEP-0359), so a retraction could not say which line it means.");

                if (Rooms.Retract(jid, here.Nick, named) is not RoomMessage taken)
                    return ErrorJSON(Request, HTTPStatusCode.NotFound,
                                     "There is no line of ours by that name in this room.");

                await client.RetractMessageAsync(jid.Bare, named, MessageType.GroupChat);

                return JSONResponse(Request, HTTPStatusCode.OK, taken.ToJSON());

            }

            // The same two gates a conversation has, and they were missing
            // here: a pasted control character is not escaped by anybody, it
            // becomes a stream error - and that ends the connection for every
            // conversation and every room, not only for this line. See
            // XmlText. The length is the same limit for the same reason.
            var body = XmlText.Sanitize((json["body"]?.Value<String>() ?? "").TrimEnd());

            if (body.Trim().Length == 0)
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, "There is nothing to say.");

            if (body.Length > MaxMessageLength)
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, $"The message is longer than {MaxMessageLength} characters.");

            // XEP-0308 in a room, possible at all since D135: "corrects":
            // true replaces the last line this app said here.
            //
            // The room is where a correction is worth most - a mistyped word
            // stands in front of everybody until it is fixed - and it was the
            // one place it could not be done, because nothing said in a room
            // was ever written down as correctable.
            //
            // The correction names the original line, a correction of a
            // correction included (section 5), and the line keeps its id.
            //
            // It travels the way its line did, for the reason a conversation's
            // does (CorrectAsync): a line that went encrypted is corrected
            // encrypted, and refused rather than corrected in the clear when
            // the room can no longer carry an encrypted one.
            if (json.Value<Boolean?>("corrects") == true)
            {

                if (Rooms.LastOwnLine(jid) is not RoomMessage line)
                    return ErrorJSON(Request, HTTPStatusCode.Conflict,
                                     "Nothing has been said here yet, so there is nothing to correct.");

                if (line.Encrypted)
                {

                    if (!client.OmemoEnabled)
                        return ErrorJSON(Request, HTTPStatusCode.Conflict,
                                         "That line went encrypted, and encryption is not on here now. " +
                                         "A correction in the clear would carry the very text that was " +
                                         "encrypted - say the line again instead.");

                    var sent = await client.SendEncryptedRoomCorrectionAsync(jid, body, line.Id);

                    if (!sent.Sent)
                        return ErrorJSON(Request, HTTPStatusCode.Conflict,
                                         $"The correction could not be encrypted: {sent.Refusal ?? "nobody here could read it"}. " +
                                         "In the clear it would carry the very text that was encrypted.");

                }

                else
                    await client.Connection.SendMessageAsync(jid.Bare,
                                                             body,
                                                             type:      MessageType.GroupChat,
                                                             corrects:  line.Id);

                return JSONResponse(Request, HTTPStatusCode.OK,
                                    Rooms.CorrectOwn(jid, line.Id, body)?.ToJSON()
                                        ?? new JObject());

            }

            if (client.Room(jid) is null)
                return ErrorJSON(Request, HTTPStatusCode.NotFound, "This app is not in that room.");

            // XEP-0461 in a room: "repliesTo": "<id>" answers that line. The
            // reference on the wire is the name the room gave it and never
            // the id on its stanza (section 4) - everybody present sees a
            // different one of those.
            RoomMessage? answered = null;

            if (json.Value<String>("repliesTo") is String repliesTo && repliesTo.Length > 0)
            {

                answered = Rooms.Find(jid, repliesTo);

                if (answered is null)
                    return ErrorJSON(Request, HTTPStatusCode.NotFound,
                                     "There is no line by that name in this room.");

                // An answer goes to the whole room and carries what it
                // answers along. For a word said to us alone that would be
                // repeating it out loud to everybody present.
                if (answered.Private)
                    return ErrorJSON(Request, HTTPStatusCode.Conflict,
                                     "That was said to you alone. An answer here goes to the whole " +
                                     "room and would repeat it to everybody.");

                if (answered.Retracted)
                    return ErrorJSON(Request, HTTPStatusCode.Conflict,
                                     "That line was taken back, so there is nothing left to answer.");

                if (answered.RetractableId is null)
                    return ErrorJSON(Request, HTTPStatusCode.Conflict,
                                     "The room has given that line no name everybody shares " +
                                     "(XEP-0359), so an answer could not say which line it means.");

            }

            var canEncrypt  = client.OmemoEnabled && client.CannotEncryptInRoom(jid) is null;
            var now         = DateTimeOffset.UtcNow;

            // In a room the quotation says whose words they were: there is
            // more than one person they could be from.
            var quote       = answered is null
                                  ? ""
                                  : MessageReply.Quote(answered.Body, answered.Nick);

            try
            {

                // Encrypted, the reference and the quotation's marking go
                // inside the envelope: beside it the <reply/> would tell
                // anybody watching who answered whom.
                if (canEncrypt)
                {

                    var sent = answered is null

                                   ? await client.SendEncryptedRoomMessageAsync(jid, body)

                                   : await client.SendEncryptedRoomReplyAsync(
                                               jid,
                                               body,
                                               answered.RetractableId!,
                                               replyToAuthor:  JID.TryParse($"{jid.Bare}/{answered.Nick}", out var occupant)
                                                                   ? occupant
                                                                   : null,
                                               quotedText:     quote.Length > 0 ? answered.Body : null,
                                               quotedAuthor:   answered.Nick
                                           );

                    if (!sent.Sent)
                        return ErrorJSON(Request, HTTPStatusCode.Conflict,
                                         sent.Refusal ?? "The message was not sent.");

                    return JSONResponse(
                               Request,
                               HTTPStatusCode.Created,
                               new JObject(new JProperty("message",
                                                         Rooms.AddOutgoing(jid, sent.MessageId!, body, now, true,
                                                                           RepliesTo:  answered?.RetractableId,
                                                                           Quote:      quote.Length > 0 ? quote : null).ToJSON()))
                           );

                }

                var messageId = answered is null

                                    ? await client.SendRoomMessageAsync(jid, body)

                                    : await client.Connection.SendReplyAsync(
                                                jid.Bare,
                                                body,
                                                answered.RetractableId!,
                                                replyToAuthor:  JID.TryParse($"{jid.Bare}/{answered.Nick}", out var author)
                                                                    ? author
                                                                    : null,
                                                quotedText:     quote.Length > 0 ? answered.Body : null,
                                                quotedAuthor:   answered.Nick,
                                                type:           MessageType.GroupChat
                                            );

                return JSONResponse(
                           Request,
                           HTTPStatusCode.Created,
                           new JObject(new JProperty("message",
                                                     Rooms.AddOutgoing(jid, messageId, body, now, false,
                                                                       RepliesTo:  answered?.RetractableId,
                                                                       Quote:      quote.Length > 0 ? quote : null).ToJSON()))
                       );

            }
            catch (Exception e)
            {
                logger.LogWarning("Saying something in {Room} failed: {Error}", jid, e.Message);
                return ErrorJSON(Request, HTTPStatusCode.BadGateway, $"It could not be sent: {e.Message}");
            }

        }

        /// <summary>
        /// POST /api/v1/rooms/{jid}/read: nobody has to look at it again.
        /// </summary>
        private Task<HTTPResponse> MarkRoomRead(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return Task.FromResult(refused);

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, error));

            Rooms.MarkRead(jid);

            return Task.FromResult(NoContent(Request));

        }

        /// <summary>
        /// POST /api/v1/rooms/{jid}/subject with <c>{ subject }</c>.
        /// </summary>
        private async Task<HTTPResponse> SetRoomSubject(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (!Request.TryParseJSONObjectRequestBody(out var json, out var wrong))
                return wrong;

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            // An empty subject is a subject: it is how one is removed. Cleaned
            // and limited like a line, because it travels like one - as the
            // text of a message, where a control character ends the stream.
            var subject = XmlText.Sanitize(json["subject"]?.Value<String>() ?? "");

            if (subject.Length > MaxMessageLength)
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, $"The subject is longer than {MaxMessageLength} characters.");

            return await client.SetRoomSubjectAsync(jid, subject)
                       ? NoContent(Request)
                       : ErrorJSON(Request, HTTPStatusCode.Forbidden,
                                   "The service would not change the subject. A room may allow only " +
                                   "its moderators to.");

        }

        /// <summary>
        /// POST /api/v1/rooms/{jid}/encryption: makes the room one that can be
        /// written in encrypted (XEP-0045 section 10.2.1, and D125).
        /// </summary>
        /// <remarks>
        /// <b>It changes what the room is, for everybody in it.</b> From then on
        /// every occupant can see who every other occupant really is - which is
        /// the price of being able to encrypt to them, and is why the page asks
        /// before calling this rather than offering it as a lock to flip.
        ///
        /// And it helps only the people who come in afterwards: a service need
        /// not send the occupants again, and Prosody does not, so whoever is
        /// already standing in the room stays nameless until they say something.
        /// The answer carries the room so the page can show that straight away
        /// rather than leaving somebody to wonder why the lock is still shut.
        /// </remarks>
        private async Task<HTTPResponse> OpenRoomUp(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            if (client.Room(jid) is not MucRoom room)
                return ErrorJSON(Request, HTTPStatusCode.NotFound, "This app is not in that room.");

            if (!await client.MakeRoomNonAnonymousAsync(jid))
                return ErrorJSON(Request, HTTPStatusCode.Forbidden,
                                 "The service would not do it. Only an owner may configure a room, " +
                                 "and not every service offers the setting.");

            RoomChanged(client, room);

            Rooms.TrySnapshot(jid, out var sequence, out var summary, out _);

            return JSONResponse(
                       Request,
                       HTTPStatusCode.OK,
                       new JObject(
                           new JProperty("seq",   sequence),
                           new JProperty("room",  summary?.ToJSON())
                       )
                   );

        }

        #endregion

        #region (private) GetAvatar      (Request)

        /// <summary>
        /// GET /api/v1/avatars/{id}: somebody's picture (XEP-0084).
        /// </summary>
        /// <remarks>
        /// <b>By the id and not by the JID</b>, because the id is the SHA-1 of
        /// the bytes: this address means one particular picture forever, so it
        /// can be cached forever, and a contact who changes their face changes
        /// the address rather than the content behind it. Keying it by JID would
        /// give an address whose content changes, which is the one thing a cache
        /// cannot be told about after the fact.
        ///
        /// These bytes came from a contact and go out of this program's own
        /// origin, so the same rules as <see cref="GetMedia"/>: the type is the
        /// one <see cref="AvatarStore"/> stored it as and never one guessed from
        /// anything in the request, and nosniff throughout. The store also
        /// refused to keep anything whose first bytes disagreed with its claimed
        /// type, so what is served here has at least said the same thing twice.
        ///
        /// A session is required. A picture is not a secret - it is published to
        /// everybody subscribed - but who <i>this</i> account has in its roster
        /// is, and an open route would answer "is this picture one of yours"
        /// for any id anybody cared to try.
        /// </remarks>
        private Task<HTTPResponse> GetAvatar(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (Avatars is null ||
                !Avatars.TryGet(Request.TryGetURLParameter("id") ?? "", out var path, out var contentType))
            {
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.NotFound, "No such picture."));
            }

            Byte[] content;

            try
            {
                content = File.ReadAllBytes(path!);
            }
            catch (Exception e)
            {
                logger.LogWarning("The avatar '{Path}' could not be read: {Error}", path, e.Message);
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.InternalServerError, "The picture could not be read."));
            }

            return Task.FromResult(
                       new HTTPResponse.Builder(Request) {
                           HTTPStatusCode  = HTTPStatusCode.OK,
                           ContentType     = HTTPContentType.TryParse(contentType, out var parsed)
                                                 ? parsed
                                                 : HTTPContentType.Application.OCTETSTREAM,
                           Content         = content,
                           // The name is the hash of the content, so this is
                           // the one case where "immutable" is not a hope. And
                           // private: whose face it is is the roster.
                           CacheControl    = "private, max-age=31536000, immutable"
                       }.WithCommonSecurityHeaders().AsImmutable
                   );

        }

        #endregion

        #region (private) PutOwnAvatar   (Request) / DeleteOwnAvatar(Request)

        /// <summary>
        /// PUT /api/v1/account/avatar with the image as the body: publishes it
        /// over PEP (XEP-0084 over XEP-0163).
        /// </summary>
        /// <remarks>
        /// <b>The type is read out of the bytes and not out of the request.</b>
        /// A Content-Type header would be a claim by the browser about a file
        /// the person picked, and it travels on to every contact as the type
        /// they will be told the picture is - so it is taken from the one place
        /// that cannot be wrong by accident.
        ///
        /// It goes through <see cref="AvatarStore"/> on the way out as well,
        /// which is not symmetry for its own sake: the page shows its own face
        /// from the same route as everybody else's, and a picture that was
        /// published but not kept would be a face in the roster of every contact
        /// and a blank in ours.
        /// </remarks>
        private async Task<HTTPResponse> PutOwnAvatar(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (Avatars is null)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable,
                                 "This process has nowhere to keep pictures.");

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            var content = Request.HTTPBody;

            if (content is null || content.Length == 0)
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, "There is no picture in the request.");

            if (content.Length > AvatarStore.MaxBytes)
                return ErrorJSON(Request, HTTPStatusCode.RequestEntityTooLarge,
                                 $"The picture is {content.Length} bytes; an avatar travels inside a " +
                                 $"stanza and {AvatarStore.MaxBytes} is the most that is sent or read.");

            var type = AvatarStore.AllowedTypes.Keys.FirstOrDefault(candidate => AvatarStore.LooksLike(candidate, content));

            if (type is null)
                return ErrorJSON(Request, HTTPStatusCode.UnsupportedMediaType,
                                 "That is not a PNG, JPEG, GIF or WebP.");

            AvatarInfo? info;

            try
            {
                info = await client.PublishAvatarAsync(content, type);
            }
            catch (Exception e)
            {
                logger.LogWarning("Publishing the avatar failed: {Error}", e.Message);
                return ErrorJSON(Request, HTTPStatusCode.BadGateway, $"The picture could not be published: {e.Message}");
            }

            if (info is null)
                return ErrorJSON(Request, HTTPStatusCode.BadGateway,
                                 "The server would not take the picture. Does it do personal eventing (XEP-0163)?");

            var (id, problem) = await Avatars.StoreAsync(client.BareJid, info, content);

            if (id is null)
                logger.LogWarning("The published avatar was not kept here: {Problem}", problem);

            // No event goes out. Everybody subscribed was told over PEP, which
            // is what publishing means; the browser that did this is told by
            // this response. A second settings page open somewhere else shows
            // the old picture until it is reloaded, and that is left as it is
            // rather than given a stream event of its own - the account travels
            // to the browsers on connection changes and this is not one.
            return JSONResponse(
                       Request,
                       HTTPStatusCode.OK,
                       new JObject(
                           new JProperty("avatar", info.Id),
                           new JProperty("type",   info.Type),
                           new JProperty("bytes",  info.Bytes)
                       )
                   );

        }

        /// <summary>
        /// DELETE /api/v1/account/avatar: takes the picture down (XEP-0084,
        /// section 4).
        /// </summary>
        /// <remarks>
        /// An empty <c>&lt;metadata/&gt;</c> goes out and the data node is left
        /// alone, which is what the specification asks for - the library does
        /// that part. Here the local copy is forgotten rather than deleted, for
        /// the same reason: it may be somebody else's face too, and a picture
        /// that comes back is one that need not be fetched again.
        /// </remarks>
        private async Task<HTTPResponse> DeleteOwnAvatar(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            Boolean gone;

            try
            {
                gone = await client.RemoveAvatarAsync();
            }
            catch (Exception e)
            {
                logger.LogWarning("Removing the avatar failed: {Error}", e.Message);
                return ErrorJSON(Request, HTTPStatusCode.BadGateway, $"The picture could not be taken down: {e.Message}");
            }

            if (!gone)
                return ErrorJSON(Request, HTTPStatusCode.BadGateway,
                                 "The server would not take the picture down.");

            Avatars?.Forget(client.BareJid);

            return JSONResponse(Request, HTTPStatusCode.OK, new JObject(new JProperty("avatar", null as String)));

        }

        #endregion

        #region (private) GetFileLimit   (Request)

        /// <summary>
        /// GET /api/v1/chats/{jid}/files: how large a file sent here may be, in
        /// bytes, or null when the upload service names no limit.
        /// </summary>
        /// <remarks>
        /// For the page to ask before it sends one. <see cref="SendFile"/>
        /// checks the same thing, but a browser in the middle of a large body
        /// does not always get to read the answer: the server is not going to
        /// read the rest of it, closes the connection, and what the page is
        /// told is that the network failed.
        /// </remarks>
        private async Task<HTTPResponse> GetFileLimit(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            if (await client.DiscoverUploadServiceAsync() is not UploadService service)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NoUploadService);

            return JSONResponse(Request, HTTPStatusCode.OK,
                                new JObject(new JProperty("maxSize", LargestFile(service, HowToSendAFile(client, jid)))));

        }

        #endregion

        #region (private) SendFile       (Request)

        /// <summary>
        /// POST /api/v1/chats/{jid}/files?name=… with the file as the body:
        /// puts it on the server's upload service and sends the address.
        /// </summary>
        /// <remarks>
        /// <b>The conversation's encryption decides the file's.</b> Somebody who
        /// turned encryption on for a chat and then sent a photograph in the
        /// clear would be right to be surprised - so where a message would go
        /// out encrypted the file goes up encrypted (XEP-0454), and its address
        /// with the key on it travels in an encrypted message. See
        /// <see cref="SendFileToAsync"/>.
        ///
        /// The name travels as a query parameter and the bytes as the body,
        /// rather than as a multipart form. There is one file and one field;
        /// multipart would be a parser for a shape nothing here needs.
        ///
        /// <b>And they are passed on as they arrive</b>, not collected first.
        /// What a request holds in memory ends at 8 MByte, and it is the upload
        /// service that decides what a file may weigh.
        /// </remarks>
        private async Task<HTTPResponse> SendFile(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            var name = Request.QueryString?.GetString("name") ?? "";

            // A name travels into the URL the service hands out, so one carrying
            // a path separator is a way of writing somewhere else. Refused
            // rather than repaired: a name that had to be changed is not the
            // name that was asked for, and the sender should know.
            //
            // And it travels into the slot request first, as an attribute,
            // where a control character - a file system that is not Windows
            // allows them in a name - is a stream error like in a body.
            if (name.Length == 0 ||
                name.Contains('/') ||
                name.Contains('\\') ||
                name.Contains("..") ||
                XmlText.Sanitize(name) != name)
            {
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, "That is not a usable file name.");
            }

            // A slot is asked for by size, so the size has to be known before
            // the file is. A browser always says it.
            if (Request.IsChunkedTransferEncoding)
                return ErrorJSON(Request, HTTPStatusCode.LengthRequired, "A file has to come with its size.");

            if (Request.ContentLength  is not UInt64 announced || announced == 0 ||
                Request.HTTPBodyStream is not Stream body)
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, "There is no file in the request.");

            // Asked before anything is read, because the service announces its
            // limit here and nowhere else - and a refusal after the bytes have
            // crossed the browser is a worse way to learn it.
            if (await client.DiscoverUploadServiceAsync() is not UploadService service)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NoUploadService);

            if (LargestFile(service, HowToSendAFile(client, jid)) is Int64 largest && announced > (UInt64) largest)
                return ErrorJSON(Request, HTTPStatusCode.RequestEntityTooLarge,
                                 $"The file is {announced} bytes, and {largest} at most can be sent here.");

            ChatMessage?  message;
            String?       refusal;

            try
            {

                // Wrapped, because whoever sends the file on closes what it was
                // given - and what comes after it on this connection is the
                // next request.
                using var content = new MaximumLengthStream(body, announced, LeaveInnerStreamOpen: true);

                (message, refusal) = await SendFileToAsync(jid, content, (Int64) announced, name);

            }
            catch (Exception e) when (e is HTTPReadTimeoutException || e.InnerException is HTTPReadTimeoutException)
            {
                return ErrorJSON(Request, HTTPStatusCode.RequestTimeout,
                                 $"The file did not arrive within {FileSendTimeout.TotalMinutes:0} minutes.");
            }
            catch (Exception e)
            {
                logger.LogWarning("Sending a file to {Jid} failed: {Error}", jid, e.Message);
                return ErrorJSON(Request, HTTPStatusCode.BadGateway,
                                 $"The file could not be sent: {e.Message}");
            }

            if (message is null)
                return ErrorJSON(Request, HTTPStatusCode.Conflict, refusal ?? "The file was not sent.");

            return JSONResponse(
                       Request,
                       HTTPStatusCode.Created,
                       new JObject(new JProperty("message", message.ToJSON()))
                   );

        }

        #endregion

        #region (private) HowToSendAFile(Client, Jid) / LargestFile(Service, Delivery)

        private const String NoUploadService = "This server has no upload service, so a file cannot be sent.";

        /// <summary>
        /// What a file sent to somebody travels as, as far as that is known
        /// without asking their server.
        /// </summary>
        /// <remarks>
        /// <see cref="HowToSend"/> with the same three things a message asks it
        /// with, and no rule of its own. Until files asked it, one sent into a
        /// conversation that had been encrypted went up in the clear when this
        /// side had no OMEMO at the moment - where a message was refused.
        /// </remarks>
        private Delivery HowToSendAFile(XMPPClient Client, JID Jid)

            => HowToSend(CanEncrypt:          Client.OmemoEnabled && !KnownToDoNoOmemo(Jid),
                         TurnedOff:           !Chats.EncryptionOn(Jid),
                         WasEncryptedBefore:  Chats.WasEncrypted(Jid));

        /// <summary>
        /// The largest file the service takes, as the file is before anything is
        /// done to it; null when nothing limits it.
        /// </summary>
        private static Int64? LargestFile(UploadService Service, Delivery Delivery)

            => Delivery != Delivery.Encrypted
                   ? Service.MaxFileSize
                   : Service.MaxFileSize is Int64 most
                         ? Math.Clamp(most - EncryptionOverhead, 0, MaxEncryptedFileSize)
                         : MaxEncryptedFileSize;

        #endregion

        #region (internal) SendFileToAsync(Jid, Content, Size, Name)

        /// <summary>
        /// Uploads a file and puts the line into the conversation.
        /// </summary>
        /// <remarks>
        /// Apart from the route for the same reason <see cref="SendToAsync"/>
        /// is: the route reads a request and writes a status code, this decides
        /// what a file is. Keeping them together would mean the interesting half
        /// could only be exercised through a signed-in browser.
        ///
        /// <b>Encrypted means the file and the message about it.</b> The key
        /// stands on the address, so whoever reads the message reads the file.
        /// This app used to encrypt the file and then say in the clear where it
        /// was: the storage was shut out, and every server that carried the
        /// message was not - mostly the very same machine.
        ///
        /// <b>And the far end is asked for before the upload</b>, which is the
        /// one difference to a message. A message finds out by being encrypted
        /// and can then still be said in the clear. A file is read once, as it
        /// arrives from the browser, and what is up lies on somebody's server -
        /// so it has to be known beforehand whether it goes up encrypted, in
        /// the clear or not at all. The answers are the same three, and so is
        /// what follows from them.
        /// </remarks>
        internal async Task<(ChatMessage? Message, String? Refusal)> SendFileToAsync(JID     Jid,
                                                                                     Stream  Content,
                                                                                     Int64   Size,
                                                                                     String  Name)
        {

            if (Client is not { IsConnected: true } client)
                return (null, NotConnectedText());

            // Taken once: the switch may be turned while an answer is waited
            // for, and what was noted then would be noted without one.
            var turnedOff           = !Chats.EncryptionOn(Jid);
            var wasEncryptedBefore  = Chats.WasEncrypted(Jid);
            var delivery            = HowToSendAFile(client, Jid);
            var foundOut            = false;

            if (delivery == Delivery.Encrypted)
            {

                await client.Connection.WarmOmemoDeviceListAsync(Jid);

                var hasADevice = HasOmemoDevice(client, Jid);

                if (hasADevice != true)
                {

                    if (HowToSend(CanEncrypt:              false,
                                  TurnedOff:               turnedOff,
                                  WasEncryptedBefore:      wasEncryptedBefore,
                                  PlainWouldBeADowngrade:  hasADevice is null) == Delivery.Refused)
                        return (null, wasEncryptedBefore
                                          ? CannotEncryptText  (Jid, null)
                                          : CouldNotFindOutText(Jid, null));

                    delivery  = Delivery.Plain;
                    foundOut  = true;

                }

            }

            else if (delivery == Delivery.Refused)
                return (null, CannotEncryptText(Jid, null));

            if (delivery == Delivery.Encrypted)
                return await SendFileEncryptedAsync(client, Jid, Content, Name);

            var sent = await client.SendFileAsync(Jid, Content, Size, Name,
                                                  HttpFileUpload.GuessContentType(Name));

            if (!sent.Sent)
                return (null, NotUploadedText(sent.Upload));

            // Just found out, or found out earlier - and said and kept in the
            // way a message says and keeps it.
            if (foundOut)
            {

                NoteNoOmemo(Jid);

                if (saidItWentInTheClear.TryAdd(Jid.Bare.ToString(), 0))
                    PublishNotice("warning", InTheClearText(Jid, null));

            }
            else
                SayNotedInTheClear(client, Jid);

            // The address is the body, which is what XEP-0363 asks for and what
            // every other client shows. The page turns it back into a picture -
            // see links.ts - and the archive replaces it with its own copy as
            // soon as it has one.
            //
            // Declared, because here there is nothing to infer: this side
            // uploaded the file a moment ago. The name the upload service gave
            // it decides nothing, which it otherwise would - see MediaLinks.
            return (Chats.AddOutgoing(Jid,
                                      sent.MessageId!,
                                      sent.Url!.AbsoluteUri,
                                      DateTimeOffset.UtcNow,
                                      Declared: sent.Url),
                    null);

        }

        /// <summary>
        /// Uploads a file nobody but the far end can read, and says so in an
        /// encrypted message - or not at all.
        /// </summary>
        /// <remarks>
        /// <b>Nothing here falls back to the clear.</b> By the time the message
        /// turns out to reach nobody the file is up, as bytes nobody has the key
        /// to, and that is where it ends.
        /// </remarks>
        private async Task<(ChatMessage? Message, String? Refusal)> SendFileEncryptedAsync(XMPPClient  Client,
                                                                                           JID         Jid,
                                                                                           Stream      Content,
                                                                                           String      Name)
        {

            var sent = await Client.SendOmemoFileAsync(Jid, Content, Name);

            if (sent.Message is null)
                return (null, NotUploadedText(sent.Upload));

            if (!sent.Sent)
                return (null, Chats.WasEncrypted(Jid)
                                  ? CannotEncryptText  (Jid, sent.Message)
                                  : CouldNotFindOutText(Jid, sent.Message));

            if (sent.Message.Skipped.Count > 0)
                PublishNotice("warning", SkippedText(Jid, sent.Message.Skipped));

            // Known, for the reason SendToAsync gives.
            return (Chats.AddOutgoing(Jid,
                                      sent.MessageId!,
                                      sent.Upload.Url!.AbsoluteUri,
                                      DateTimeOffset.UtcNow,
                                      Identity:     OmemoIdentityCheck.Known,
                                      Declared:     sent.Upload.Url,
                                      LegacyOmemo:  sent.Message.Legacy),
                    null);

        }

        /// <summary>
        /// Why a file did not go up.
        /// </summary>
        private static String NotUploadedText(UploadOutcome Upload)

            => Upload.Refusal    is not null ? $"The upload service refused it: {Upload.Refusal}"
             : Upload.Url        is not null ? "The upload service gave the file an address without TLS. The key of an encrypted file would be readable on the way there, so nobody was told where it is."
             : Upload.HttpStatus is not null ? $"The upload was refused with HTTP {(Int32) Upload.HttpStatus}."
             :                                 "The file was not sent, and the service said nothing either.";

        #endregion

        #region (private) SendMessage    (Request)

        /// <summary>
        /// POST /api/v1/chats/{jid}/messages with {"body"}: sends the message
        /// and answers with the line as it now stands in the conversation.
        /// </summary>
        private async Task<HTTPResponse> SendMessage(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (!TryParseJSONObject(Request, out var json, out var errorResponse))
                return errorResponse;

            // XEP-0424: "retracts": "<id>" takes that line back. Before the
            // body is looked at, because a retraction has none of its own -
            // what goes on the wire is a fallback sentence this app writes,
            // not something anybody typed.
            if (json.Value<String>("retracts") is String retracts && retracts.Length > 0)
            {

                if (Client is not { IsConnected: true })
                    return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

                ChatMessage?  taken;
                String?       notTaken;

                try
                {
                    (taken, notTaken) = await TakeBackAsync(jid, retracts);
                }
                catch (Exception e)
                {
                    logger.LogWarning("Taking back a line to {Jid} failed: {Error}", jid, e.Message);
                    return ErrorJSON(Request, HTTPStatusCode.BadGateway, $"The line could not be taken back: {e.Message}");
                }

                return taken is null
                           ? ErrorJSON(Request, HTTPStatusCode.NotFound, notTaken ?? "The line was not taken back.")
                           : JSONResponse(Request, HTTPStatusCode.OK, taken.ToJSON());

            }

            var body = XmlText.Sanitize((json.Value<String>("body") ?? "").TrimEnd());

            if (body.Trim().Length == 0)
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, "The message is empty.");

            if (body.Length > MaxMessageLength)
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, $"The message is longer than {MaxMessageLength} characters.");

            if (Client is not { IsConnected: true })
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            // XEP-0308: "corrects": true means replace the last line this app
            // sent here rather than say a new one - see CorrectAsync.
            if (json.Value<Boolean?>("corrects") == true)
            {

                ChatMessage?  corrected;
                String?       notCorrected;

                try
                {
                    (corrected, notCorrected) = await CorrectAsync(jid, body);
                }
                catch (Exception e)
                {
                    logger.LogWarning("Correcting a line to {Jid} failed: {Error}", jid, e.Message);
                    return ErrorJSON(Request, HTTPStatusCode.BadGateway, $"The correction could not be sent: {e.Message}");
                }

                return corrected is null
                           ? ErrorJSON(Request, HTTPStatusCode.Conflict, notCorrected ?? "The line was not corrected.")
                           : JSONResponse(Request, HTTPStatusCode.OK, corrected.ToJSON());

            }

            // XEP-0461: "repliesTo": "<id>" answers that line. Looked up here
            // rather than taken from the browser, so that what is quoted is
            // what the line said and not what somebody claims it said.
            ChatMessage? answered = null;

            if (json.Value<String>("repliesTo") is String repliesTo && repliesTo.Length > 0)
            {

                answered = Chats.Find(jid, repliesTo) ?? Archive?.Find(jid, repliesTo);

                if (answered is null)
                    return ErrorJSON(Request, HTTPStatusCode.NotFound,
                                     "There is no line by that name in this conversation.");

                if (answered.Retracted)
                    return ErrorJSON(Request, HTTPStatusCode.Conflict,
                                     "That line was taken back, so there is nothing left to answer.");

            }

            ChatMessage?  message;
            String?       refusal;

            try
            {
                (message, refusal) = await SendToAsync(jid, body, answered);
            }
            catch (Exception e)
            {
                logger.LogWarning("Sending to {Jid} failed: {Error}", jid, e.Message);
                return ErrorJSON(Request, HTTPStatusCode.BadGateway, $"The message could not be sent: {e.Message}");
            }

            if (message is null)
                return ErrorJSON(Request, HTTPStatusCode.Conflict, refusal ?? "The message was not sent.");

            return JSONResponse(
                       Request,
                       HTTPStatusCode.Created,
                       new JObject(
                           new JProperty("seq",      Chats.Sequence),
                           new JProperty("message",  message.ToJSON())
                       )
                   );

        }

        #endregion

        #region (internal) CorrectAsync  (Jid, Body)

        /// <summary>
        /// XEP-0308: says the last line this app sent here again, properly.
        /// </summary>
        /// <remarks>
        /// Apart from the route for the reason <see cref="SendToAsync"/> is.
        ///
        /// <b>The line is the one the conversation shows</b>, named by its id -
        /// not whatever the library remembers having sent last. That memory
        /// ends with the process, and a page offering to edit the line in
        /// front of it after a restart would otherwise be told there is
        /// nothing to correct. Every correction names the original line, a
        /// correction of a correction included (section 5).
        ///
        /// <b>A correction travels the way its line did.</b> A line that went
        /// encrypted is corrected encrypted, the &lt;replace/&gt; inside the
        /// envelope; in the clear the correction would carry the very words
        /// that were encrypted a moment ago, and it would look, to whoever
        /// reads the result, like a correction of an encrypted line. So when
        /// nobody at the far end can read an encrypted one any more, the
        /// correction is refused rather than sent in the clear. A line that
        /// went in the clear is corrected in the clear, which tells nobody
        /// anything the line had not told them already.
        ///
        /// <b>The refusal says which of the two happened</b>, because the way
        /// out differs: a far end that has said it has no OMEMO device will not
        /// start having one, so what is left is to say the line again or take
        /// it back - and taking it back works, which the retraction's own
        /// weighing makes sure of. A server that did not answer usually answers
        /// the next time, and then the advice is to wait a moment rather than
        /// to give up on the line.
        /// </remarks>
        /// <returns>
        /// The line as it now stands, or null and the sentence that says why
        /// it was not corrected.
        /// </returns>
        internal async Task<(ChatMessage? Message, String? Refusal)> CorrectAsync(JID     Jid,
                                                                                 String  Body)
        {

            if (Client is not { IsConnected: true } client)
                return (null, NotConnectedText());

            if (Chats.LastOwnLine(Jid) is not ChatMessage line)
                return (null, "Nothing has gone out here yet, so there is nothing to correct.");

            var legacyOmemo = false;

            if (line.Encrypted)
            {

                if (!client.OmemoEnabled)
                    return (null, "That line went encrypted, and encryption is not on here now. A " +
                                  "correction in the clear would carry the very text that was " +
                                  "encrypted - say the line again, or take it back.");

                var sent = await client.SendEncryptedCorrectionAsync(Jid, Body, line.Id);

                // Refused either way - in the clear the correction would carry
                // the very words that were encrypted - but not for the same
                // reason, and the way out is not the same either. Where the far
                // end has said they have no device, there is nothing to wait
                // for and the retraction is what is left; where nobody said
                // anything, the next attempt usually gets through.
                if (!sent.Readable)
                    return (null, sent.NoOmemoThere
                                      ? $"That line went encrypted, and {Jid} now has no device that can read " +
                                         "an encrypted correction. In the clear it would carry the very text " +
                                         "that was encrypted - say the line again, or take it back."
                                      : $"That line went encrypted, and the correction reached none of {Jid}'s " +
                                         "devices - while nothing says they could not have read it, because " +
                                         "their server did not answer. In the clear it would carry the very " +
                                         "text that was encrypted. Try again in a moment.");

                legacyOmemo = sent.Legacy;

            }

            else
                NoteSeen(client.BareJid,
                         await client.Connection.SendMessageAsync(Jid, Body, corrects: line.Id));

            return (Chats.CorrectOutgoing(Jid, line.Id, Body, legacyOmemo), null);

        }

        #endregion

        #region (internal) TakeBackAsync (Jid, MessageId)

        /// <summary>
        /// XEP-0424: takes back a line this app said here.
        /// </summary>
        /// <remarks>
        /// <b>A line that went encrypted is taken back encrypted</b>, the
        /// &lt;retract/&gt; inside the envelope, so that which line it was is
        /// not said in the clear either.
        ///
        /// <b>Where no encrypted retraction can get through at all, the plain
        /// one goes.</b> Unlike a correction it carries no words, and a line
        /// that could not be taken back at all would be worse than the name of
        /// it on the wire. That holds where the far end has said they have no
        /// OMEMO device, and where there is no OMEMO on this side - in both,
        /// the choice really is between the name and never.
        ///
        /// <b>Where nobody said anything, it is refused instead.</b> That
        /// weighing assumed the alternative was never, and for an answer that
        /// simply did not arrive it is not: the next attempt usually gets
        /// through. The plain retraction would give away which line was
        /// withdrawn for no gain - and give it to whoever held the answer up in
        /// order to be given it, which is the same stanza-delaying trick the
        /// sending policy refuses to reward (see <see cref="HowToSend"/>).
        ///
        /// Sent before the line is emptied here, so that a retraction that
        /// could not be sent leaves the line as it was - which is what makes
        /// the retry a real offer rather than advice about a line that is
        /// already gone from this side.
        /// </remarks>
        /// <returns>
        /// The emptied line, or null and the sentence that says why there was
        /// nothing to take back.
        /// </returns>
        internal async Task<(ChatMessage? Message, String? Refusal)> TakeBackAsync(JID     Jid,
                                                                                  String  MessageId)
        {

            if (Client is not { IsConnected: true } client)
                return (null, NotConnectedText());

            if (Chats.Find(Jid, MessageId) is not ChatMessage line ||
                line.Direction != MessageDirection.Outgoing ||
                line.Retracted)
            {
                return (null, "There is no line of ours by that name here. A retraction may " +
                              "only take back what this account said.");
            }

            // Null where nothing encrypted was even attempted: the line itself
            // went in the clear, or there is no OMEMO here to take it back
            // with.
            var sent = line.Encrypted && client.OmemoEnabled
                           ? await client.SendEncryptedRetractionAsync(Jid, MessageId)
                           : null;

            if (sent is not null && !sent.Readable && !sent.NoOmemoThere)
                return (null, CouldNotTakeBackText(Jid));

            if (sent?.Readable != true)
                await client.RetractMessageAsync(Jid, MessageId);

            return (Chats.Retract(Jid, MessageId, Incoming: false), null);

        }

        /// <summary>
        /// Why a line was not taken back: the encrypted retraction reached none
        /// of the far end's devices, and nothing says it could not have been
        /// read.
        /// </summary>
        /// <remarks>
        /// <b>No switch is offered here, unlike the refusals around sending,
        /// and that is not an omission.</b> Turning encryption off for the
        /// conversation would not help: what is being protected is the name of
        /// a line that <i>already</i> went encrypted, and nothing anybody sets
        /// now changes what that line was. The retry is the whole of the way
        /// out, and it is usually enough.
        /// </remarks>
        private static String CouldNotTakeBackText(JID Jid)

            => $"That line went encrypted, and the retraction reached none of {Jid}'s devices - while " +
               "nothing says they could not have read it, because their server did not answer that " +
               "question. A retraction in the clear would name the line that was taken back, which is " +
               "the one thing the encryption was keeping quiet. The line is still here: try again in a " +
               "moment.";

        #endregion

        #region (internal) SendToAsync   (Jid, Body, Answering = null)

        /// <summary>
        /// Sends one message the way the policy says it should travel, and puts
        /// the line into the conversation.
        /// </summary>
        /// <remarks>
        /// Apart from the route because the two are different jobs: the route
        /// reads a request and writes a status code, this decides what a
        /// message is. Keeping them together meant the interesting half could
        /// only be exercised through a signed-in browser.
        ///
        /// <b>The rule is asked twice, and it has to be.</b> Whether the far end
        /// can be encrypted to is not knowable before trying - the device list
        /// is fetched by the encrypting itself - so the first answer is "OMEMO
        /// is on, encrypt", and if that message turns out to have reached
        /// nobody, the same rule is asked again with what has just been learnt.
        /// Falling back is safe precisely there and nowhere else: a message
        /// nobody could open was not delivered, so sending it again in the clear
        /// duplicates nothing.
        ///
        /// <b>What has just been learnt is two things, and the second one
        /// decides.</b> Not only that nobody could read it, but whether the far
        /// end said so. A device list nobody answered about produces the first
        /// without the second, and a sender who acts on the first alone writes
        /// in the clear precisely on cue - see <see cref="HowToSend"/>.
        ///
        /// <b>An answer is a proper XEP-0461 reply in either lane</b>: the
        /// reference, and the quoted lines marked as fallback. Encrypted, both
        /// go inside the envelope next to the body (XEP-0420) - beside the
        /// &lt;encrypted/&gt; the &lt;reply/&gt; would tell anybody watching the
        /// connection who answered whom. What this side keeps is the same line
        /// either way.
        /// </remarks>
        /// <param name="Jid">The far end.</param>
        /// <param name="Body">What was typed.</param>
        /// <param name="Answering">XEP-0461: the line this answers, or null.</param>
        /// <returns>
        /// The line as the conversation now holds it, or null and the sentence
        /// that says why it was not sent.
        /// </returns>
        internal async Task<(ChatMessage? Message, String? Refusal)> SendToAsync(JID           Jid,
                                                                                String        Body,
                                                                                ChatMessage?  Answering   = null)
        {

            if (Client is not { IsConnected: true } client)
                return (null, NotConnectedText());

            var turnedOff           = !Chats.EncryptionOn(Jid);
            var wasEncryptedBefore  = Chats.WasEncrypted(Jid);

            // What an earlier message found out, kept: their server answered
            // that they publish no OMEMO device. Then nothing is asked before
            // this one goes out - the asking is what somebody who has pressed
            // send would be waiting for, up to the IQ timeout, every time the
            // remembered answer has run out.
            var noOmemoThere        = KnownToDoNoOmemo(Jid);

            // What an answer carries along, written the way every client
            // writes it. Empty for a line without text, which quotes nothing.
            var quote               = Answering is null
                                          ? ""
                                          : MessageReply.Quote(Answering.Body);

            // Who wrote the line being answered: this account, or the far end
            // under the address it wrote from.
            JID? author             = Answering is null                                   ? null
                                    : Answering.Direction == MessageDirection.Outgoing    ? client.BareJid
                                    : JID.TryParse(Answering.From, out var from)          ? from
                                    :                                                       Jid;

            String               messageId;
            OmemoIdentityCheck?  identity     = null;
            var                  legacyOmemo  = false;

            Task<String> SendInTheClear()

                => Answering is null
                       ? client.SendMessageAsync(Jid, Body)
                       : client.SendReplyAsync(Jid,
                                               Body,
                                               Answering.Id,
                                               author,
                                               quotedText: quote.Length > 0 ? Answering.Body : null);

            Task<OmemoSent> SendEncrypted()

                => Answering is null
                       ? client.SendEncryptedMessageAsync(Jid, Body)
                       : client.SendEncryptedReplyAsync(Jid,
                                                        Body,
                                                        Answering.Id,
                                                        author,
                                                        quotedText: quote.Length > 0 ? Answering.Body : null);

            switch (HowToSend(client.OmemoEnabled && !noOmemoThere, turnedOff, wasEncryptedBefore))
            {

                case Delivery.Encrypted:
                {

                    var sent = await SendEncrypted();

                    if (sent.Readable)
                    {

                        // Readable and sent are one and the same since an
                        // unreadable message stopped going out at all - see
                        // the remark on OmemoSent.
                        messageId  = sent.MessageId!;

                        // Known rather than New: a session with this device
                        // exists, because a message has just gone through it.
                        // Nothing on the sending side asks the question the
                        // receiving side asks, and calling it New would say
                        // something about a key that was never checked.
                        identity     = OmemoIdentityCheck.Known;
                        legacyOmemo  = sent.Legacy;

                        if (sent.Skipped.Count > 0)
                            PublishNotice("warning", SkippedText(Jid, sent.Skipped));

                        break;

                    }

                    // Asked with both halves of what the attempt produced: the
                    // message reached nobody, and whether that was an answer.
                    if (HowToSend(false, turnedOff, wasEncryptedBefore,
                                  PlainWouldBeADowngrade: !sent.NoOmemoThere) == Delivery.Refused)
                        return (null, wasEncryptedBefore
                                          ? CannotEncryptText(Jid, sent)
                                          : CouldNotFindOutText(Jid, sent));

                    logger.LogInformation("OMEMO: {Jid} has no device that can read an encrypted message; sending in the clear", Jid);

                    messageId = await SendInTheClear();

                    // Kept, so that the next message does not ask again and
                    // wait again. Only here and in LookAgainAsync, and both
                    // hold the same thing in their hands: an answer.
                    NoteNoOmemo(Jid);

                    // After the sending and not before it: a line that did not
                    // go out has not gone out in the clear either, and the
                    // throw would be reported twice over.
                    if (saidItWentInTheClear.TryAdd(Jid.Bare.ToString(), 0))
                        PublishNotice("warning", InTheClearText(Jid, sent));

                    break;

                }

                case Delivery.Refused:
                    return (null, CannotEncryptText(Jid, null));

                default:

                    messageId = await SendInTheClear();

                    SayNotedInTheClear(client, Jid);

                    break;

            }

            return (Chats.AddOutgoing(Jid,
                                      messageId,
                                      Body,
                                      DateTimeOffset.UtcNow,
                                      Identity:     identity,
                                      RepliesTo:    Answering?.Id,
                                      Quote:        quote.Length > 0 ? quote : null,
                                      LegacyOmemo:  legacyOmemo),
                    null);

        }

        /// <summary>
        /// Why a message was not sent: this conversation has been encrypted
        /// before and cannot be now.
        /// </summary>
        /// <remarks>
        /// <b>A refusal has to be actionable or it is just an obstacle.</b> The
        /// two things that produce this are a contact who has genuinely removed
        /// every OMEMO device, and somebody who has taken their device list out
        /// of the way - and the reader cannot tell them apart either, which is
        /// exactly why the program does not quietly pick one. So it names both
        /// and names the way out.
        ///
        /// <b>A third one is this side's own doing</b>: lines here travelled in the
        /// older OMEMO, and this program was started without it. Nothing happened
        /// at the far end then, and the two guesses above would send the reader
        /// looking in the wrong place.
        /// </remarks>
        private String CannotEncryptText(JID         Jid,
                                         OmemoSent?  Sent)

            => $"This conversation has been encrypted before, and {Jid} now has no device that can read an " +
               "encrypted message. Either they removed their last one, or somebody took their device list out " +
               "of the way - from here the two look the same, so this was not sent in the clear. Ask them " +
               "through another channel, or turn encryption off for this conversation if you know why." +
               (!LegacyOmemo && Chats.WasLegacyOmemo(Jid)
                    ? " Or it is this side: lines here travelled in the older OMEMO, which is not switched on any " +
                      "more. Starting with --legacy-omemo brings it back."
                    : "") +
               (Sent?.Skipped.Count > 0
                    ? $" ({Describe(Sent.Skipped)})"
                    : "");

        /// <summary>
        /// Why a message was not sent: it could not be encrypted, and nobody
        /// said whether the far end could have read it encrypted.
        /// </summary>
        /// <remarks>
        /// <b>The refusal that used to be a message in the clear.</b> This is a
        /// conversation with nothing encrypted in it yet, so the refusal above
        /// does not apply - and for most contacts in that position the right
        /// answer really is to write in the clear, because most of the world
        /// does no OMEMO. The difference is whether their server said so. It
        /// did not here: it said nothing, or something that was about the asking
        /// rather than about them.
        ///
        /// <b>So this one names the retry first</b>, unlike its neighbour. The
        /// likeliest cause by far is a server that was slow, and the next
        /// attempt usually works - which is also why this must not be the end
        /// of the road: the switch stays named, for the contact whose client is
        /// broken in a way no patience fixes.
        /// </remarks>
        private static String CouldNotFindOutText(JID         Jid,
                                                  OmemoSent?  Sent)

            => $"This message to {Jid} was not sent. It could not be encrypted, and nothing says they are " +
               "unable to read an encrypted message - their server did not answer that question. A message " +
               "in the clear is exactly what somebody arranging this would be after, so it was not sent as " +
               "one. Try again in a moment, or turn encryption off for this conversation if you know why." +
               (Sent?.Skipped.Count > 0
                    ? $" ({Describe(Sent.Skipped)})"
                    : "");

        /// <summary>
        /// What a message says that was meant to be encrypted and went out in
        /// the clear instead.
        /// </summary>
        /// <remarks>
        /// <b>Not a refusal, so it names no way out.</b> This is the ordinary
        /// case of writing to somebody who does no OMEMO, and most of the
        /// world does no OMEMO. What it is for is that the sender knows it -
        /// which is the one thing this program must never let them be wrong
        /// about, and until now the only place it was said was a line in the
        /// server's log.
        ///
        /// <b>Said once per run of them rather than once per message.</b> The
        /// lock missing from the line says it for every single one, where it
        /// stays and can be looked at afterwards; a toast per message is a
        /// toast nobody reads, and this one disappears after a few seconds
        /// like every other notice.
        /// </remarks>
        private static String InTheClearText(JID         Jid,
                                             OmemoSent?  Sent)

            => $"This message to {Jid} went out unencrypted: their server answered that they publish no " +
               "OMEMO device, so there was nothing to encrypt it to. A line that travelled encrypted " +
               "carries a lock - this one does not, and neither will the next ones while that stays true. " +
               "That answer is remembered: the next messages go out at once instead of asking first, until " +
               "a device of theirs shows up - or until you say otherwise at the lock above the conversation." +
               (Sent?.Skipped.Count > 0
                    ? $" ({Describe(Sent.Skipped)})"
                    : "");

        /// <summary>
        /// What a message says that went out in the clear because of what was
        /// noted about the far end earlier, without anything being asked.
        /// </summary>
        /// <remarks>
        /// The first one of a run, like <see cref="InTheClearText"/>: a
        /// restart forgets what was said to whoever is looking at the page,
        /// and it does not forget the note. So the note says itself again,
        /// once, and names where it can be changed - a thing remembered on
        /// somebody's behalf has to be a thing they can find.
        /// </remarks>
        private static String NotedInTheClearText(JID Jid)

            => $"This message to {Jid} went out unencrypted: they were found to publish no OMEMO device, and " +
               "that is remembered, so nothing was asked first. It is looked into again in the background, " +
               "and encryption comes back by itself when a device of theirs shows up. To have it tried " +
               "again right now, use the lock above the conversation.";

        /// <summary>
        /// After something went out in the clear: says so, where that was
        /// because of what was noted and not because somebody chose it.
        /// </summary>
        /// <remarks>
        /// Said once per run like <see cref="InTheClearText"/>, for the same
        /// reason and to the same reader - and then asked about behind the
        /// reader's back, so that the note is given up when it stops being true
        /// and not when somebody happens to think of it.
        /// </remarks>
        private void SayNotedInTheClear(XMPPClient Client, JID Jid)
        {

            if (!Client.OmemoEnabled     ||
                !Chats.EncryptionOn(Jid) ||
                !KnownToDoNoOmemo(Jid))
            {
                return;
            }

            if (saidItWentInTheClear.TryAdd(Jid.Bare.ToString(), 0))
                PublishNotice("warning", NotedInTheClearText(Jid));

            _ = LookAgainAsync(Client, Jid);

        }

        /// <summary>
        /// Which devices of the recipient could not be written to, for a
        /// message that did go out to the others.
        /// </summary>
        private static String SkippedText(JID                                Jid,
                                          IReadOnlyList<OmemoSkippedDevice>  Skipped)

            => $"The message to {Jid} went out encrypted, but not every device can read it: {Describe(Skipped)}. " +
               "Those devices will show nothing at all rather than something unreadable.";

        private static String Describe(IReadOnlyList<OmemoSkippedDevice> Skipped)

            => String.Join(", ",
                           Skipped.Select(device => device.DeviceId == 0
                                                        ? $"{device.Jid} ({device.Reason})"
                                                        : $"{device.Jid} device {device.DeviceId} ({device.Reason})"));

        #endregion

        #region (private) KnownToDoNoOmemo / NoteNoOmemo / ForgetNoOmemo / HasOmemoDevice / LookAgainAsync

        /// <summary>
        /// Whether a message to this conversation may go out in the clear
        /// without anybody being asked first.
        /// </summary>
        /// <remarks>
        /// <b>Never where anything has travelled encrypted.</b> The note is
        /// about somebody who does no OMEMO, and a conversation with a lock in
        /// it is not that - there the refusal in <see cref="HowToSend"/>
        /// stands, and a note that got in its way would be the downgrade it
        /// exists to stop, made permanent.
        /// </remarks>
        private Boolean KnownToDoNoOmemo(JID Jid)

            => Chats.NoOmemoThere(Jid) &&
               !Chats.WasEncrypted(Jid);

        /// <summary>
        /// Keeps that this contact's server answered: no OMEMO device.
        /// </summary>
        /// <remarks>
        /// <b>Only ever called with an answer in hand.</b> A question nobody
        /// answered is not kept, here or anywhere: whoever can hold up one
        /// stanza would otherwise have a contact written to in the clear for
        /// good, rather than for one message that is refused anyway.
        /// </remarks>
        private void NoteNoOmemo(JID Jid)
        {

            if (Chats.WasEncrypted(Jid) ||
                !Chats.SetNoOmemoThere(Jid, true))
            {
                return;
            }

            if (Settings is not null)
                NoOmemoChats?.Set(Settings.BareJID, Jid, true);

            logger.LogInformation("OMEMO: {Jid} publishes no device; noted, and not asked again before sending", Jid);

        }

        /// <summary>
        /// Takes the note away again.
        /// </summary>
        /// <returns>Whether there was one.</returns>
        private Boolean ForgetNoOmemo(JID Jid)
        {

            if (!Chats.SetNoOmemoThere(Jid, false))
                return false;

            if (Settings is not null)
                NoOmemoChats?.Set(Settings.BareJID, Jid, false);

            return true;

        }

        /// <summary>
        /// What is known about whether somebody has an OMEMO device this side can
        /// write to: yes, no, or null where that has not been answered.
        /// </summary>
        /// <remarks>
        /// <b>One yes is enough, and a no needs every version that is spoken
        /// here.</b> A message in the clear hangs on that no. An answer about the
        /// newer version and silence about the older one is silence - and the
        /// contact with Conversations is exactly who would be written to in the
        /// clear if it were not.
        /// </remarks>
        private static Boolean? HasOmemoDevice(XMPPClient  Client,
                                               JID         Jid)
        {

            var connection  = Client.Connection;
            var newer       = connection.OmemoDeviceLists.Get(Jid);
            var older       = connection.LegacyOmemo is not null
                                  ? connection.LegacyOmemoDeviceLists.Get(Jid)
                                  : null;

            if (newer?.List?.Devices.Count > 0 ||
                older?.List?.Devices.Count > 0)
            {
                return true;
            }

            return newer is null || (older is null && connection.LegacyOmemo is not null)
                       ? null
                       : false;

        }

        /// <summary>
        /// Asks which devices the far end has, away from anybody waiting, and
        /// puts the note right in whichever direction the answer points.
        /// </summary>
        /// <remarks>
        /// <b>This is what makes the note safe to keep.</b> A contact who
        /// moves to a client that does OMEMO must not stay written to in the
        /// clear because of what their old one answered, and nobody should
        /// have to remember to flip a switch for that. So the question the
        /// sending no longer asks is asked here instead - when a conversation
        /// is opened, and after every message that went out on the strength of
        /// the note - and the library asks the server at most once in five
        /// minutes for it.
        ///
        /// <b>No answer changes nothing</b>, in either direction: it neither
        /// makes a note nor removes one.
        /// </remarks>
        internal async Task LookAgainAsync(XMPPClient  client,
                                           JID         Jid)
        {

            try
            {

                await client.Connection.WarmOmemoDeviceListAsync(Jid);

                // The account may have been changed while the answer was on
                // its way, and the note belongs to the one that asked.
                if (!ReferenceEquals(client, Client))
                    return;

                switch (HasOmemoDevice(client, Jid))
                {

                    case true:
                        NowDoesOmemo(Jid);
                        break;

                    case false when Chats.EncryptionOn(Jid):
                        NoteNoOmemo(Jid);
                        break;

                }

            }
            catch (Exception e)
            {
                logger.LogDebug("OMEMO: looking again at the devices of {Jid} failed: {Reason}", Jid, e.Message);
            }

        }

        /// <summary>
        /// A device of theirs has shown up: the note goes, and the page is
        /// told why the next line will carry a lock.
        /// </summary>
        private void NowDoesOmemo(JID Jid)
        {

            if (!ForgetNoOmemo(Jid))
                return;

            saidItWentInTheClear.TryRemove(Jid.Bare.ToString(), out _);

            PublishNotice("info",
                          $"{Jid.Bare} now publishes an OMEMO device. Messages to them were going out unencrypted " +
                          "because they had none - from here on they are encrypted again.");

        }

        #endregion

        #region (private) SetEncryption  (Request)

        /// <summary>
        /// POST /api/v1/chats/{jid}/encryption with {"enabled"}: turns OMEMO
        /// off for this conversation, or back on.
        /// </summary>
        /// <remarks>
        /// <b>Off is not a preference, it is a decision with a consequence</b>,
        /// so it is stored where it survives a restart and the browser is told
        /// the state it ended in rather than the state it asked for. What it is
        /// for: clients whose OMEMO is broken in ways no correctness on this
        /// side repairs - and the alternative to a switch is a contact who
        /// cannot be written to at all.
        ///
        /// Not behind the account gate. It changes what one conversation does,
        /// not who this program is; a stolen session that turns encryption off
        /// has to write the message too, and the messages are what the session
        /// already opens.
        /// </remarks>
        private Task<HTTPResponse> SetEncryption(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return Task.FromResult(refused);

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, error));

            if (!TryParseJSONObject(Request, out var json, out var errorResponse))
                return Task.FromResult(errorResponse);

            if (json.Value<Boolean?>("enabled") is not Boolean enabled)
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, "'enabled' has to be true or false."));

            var on = Chats.SetEncryption(jid, enabled);

            if (Settings is not null)
                PlaintextChats?.Set(Settings.BareJID, jid, !on);

            // Either way the note goes: off needs none, and whoever turns
            // encryption back on is asking for it to be tried - not for the
            // answer that was remembered, and not for one the library still
            // holds from five minutes ago either. What the next message finds
            // out is then said again like the first time.
            ForgetNoOmemo(jid);

            if (on)
            {
                Client?.Connection.OmemoDeviceLists.Forget(jid);
                Client?.Connection.LegacyOmemoDeviceLists.Forget(jid);
                saidItWentInTheClear.TryRemove(jid.Bare.ToString(), out _);
            }

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           new JObject(
                               new JProperty("seq",         Chats.Sequence),
                               new JProperty("encryption",  on ? "auto" : "off")
                           )
                       )
                   );

        }

        #endregion

        #region (private) RenewEncryption(Request)

        /// <summary>
        /// POST /api/v1/chats/{jid}/encryption/renew: begins the encrypted
        /// sessions with this contact anew, and says with how many of their
        /// devices that worked.
        /// </summary>
        /// <remarks>
        /// <b>Only somebody asking for it may bring this about.</b> A session
        /// breaks when one side goes back to an older state of it - restoring a
        /// backup does that - and from here it cannot be told from a message
        /// somebody has tampered with. XEP-0384 forbids to react to one by
        /// itself (section 8): whoever can send such a message could have
        /// sessions thrown away at will. So nothing else in this program calls
        /// it, and the page asks before it does.
        ///
        /// Where a session is missing altogether nobody has to press anything;
        /// there the library begins one.
        ///
        /// It changes neither whether this conversation is encrypted nor whom
        /// this side trusts: a device with a changed identity key is skipped
        /// here like everywhere else.
        ///
        /// One at a time per contact. Each run asks their server about every
        /// device and throws the oldest session kept for reading away, and a
        /// second click while the first is waiting would do both again.
        /// </remarks>
        private async Task<HTTPResponse> RenewEncryption(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            if (!client.OmemoEnabled)
                return ErrorJSON(Request, HTTPStatusCode.Conflict, "Encryption is not switched on here, so there is nothing to set up again.");

            var contact = jid.Bare.ToString();

            if (!beingRenewed.TryAdd(contact, 0))
                return ErrorJSON(Request, HTTPStatusCode.Conflict, $"Encryption with {contact} is being set up again already.");

            try
            {

                var outcome = await client.ReplaceOmemoSessionsAsync(jid.Bare);

                logger.LogInformation("OMEMO: asked to replace the sessions with {Jid}: {Replaced} replaced, {Skipped} left as they were",
                                      contact, outcome.Replaced.Count, outcome.Skipped.Count);

                return JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           new JObject(
                               new JProperty("renewed",  outcome.Replaced.Count),
                               new JProperty("skipped",  new JArray(
                                                             outcome.Skipped.Select(device => new JObject(
                                                                 new JProperty("device",  device.DeviceId),
                                                                 new JProperty("reason",  device.Reason)
                                                             ))
                                                         ))
                           )
                       );

            }
            finally
            {
                beingRenewed.TryRemove(contact, out _);
            }

        }

        #endregion

        #region (private) SearchMessages (Request)

        /// <summary>
        /// GET /api/v1/chats/{jid}/search?q=... : the lines of this
        /// conversation that contain the text, newest first.
        /// </summary>
        /// <remarks>
        /// <b>The archive answers this, not the chat store</b> - the store
        /// holds the recent past, the archive holds the conversation, and a
        /// search that found nothing older than the last restart would be worse
        /// than no search.
        ///
        /// The store is asked as well and the two are merged, because the
        /// archive is written through a queue: the line somebody sent ten
        /// seconds ago may not be on disk yet, and "I just said that" is
        /// exactly what people search for. Merged by id, because the same line
        /// is in both.
        ///
        /// Changes nothing - not the unread count either. Searching a
        /// conversation is not reading it.
        /// </remarks>
        private Task<HTTPResponse> SearchMessages(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, error));

            var needle = (Request.QueryString.GetString("q") ?? "").Trim();

            if (needle.Length == 0)
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, "Nothing to search for."));

            var limit = Math.Clamp(Request.QueryString.GetInt32("limit") ?? ChatArchive.DefaultSearchResults,
                                   1,
                                   MaxHistoryPageSize);

            var (archived, hasMore) = Archive?.Search(jid, needle, limit) ?? ([], false);

            // What the store holds and the archive may not have written yet.
            var live = Chats.TrySnapshot(jid, out _, out _, out var loaded)
                           ? loaded.Where(message => message.Body.Contains(needle, StringComparison.OrdinalIgnoreCase))
                           : [];

            var found = live.Concat(archived).
                             GroupBy  (message => message.Id).
                             Select   (group   => group.First()).
                             OrderByDescending(message => message.Timestamp).
                             Take     (limit).
                             ToList();

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           new JObject(
                               new JProperty("seq",       Chats.Sequence),
                               new JProperty("query",     needle),
                               new JProperty("messages",  new JArray(found.Select(message => message.ToJSON()))),

                               // True when the archive stopped early. A live
                               // match that pushed an archived one off the end
                               // does not count as "more": nothing was left
                               // unread, it was only ordered differently.
                               new JProperty("hasMore",   hasMore)
                           )
                       )
                   );

        }

        #endregion

        #region (private) GetStanzas     (Request) / SetStanzas(Request)

        /// <summary>
        /// GET /api/v1/debug/stanzas: what went over the wire last, and
        /// whether more than that is being recorded.
        /// </summary>
        /// <remarks>
        /// Behind the session like everything else here, and that is the whole
        /// of the protection it needs to have: whoever is signed in can read
        /// every conversation on the chat page anyway. What it must not do is
        /// show more than that, which is why the SASL exchange is emptied out
        /// before anything is kept - see <see cref="StanzaTrace.Redact"/>.
        /// </remarks>
        private Task<HTTPResponse> GetStanzas(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           StanzasJSON()
                       )
                   );

        }

        /// <summary>
        /// POST /api/v1/debug/stanzas with {"enabled"} and optionally
        /// {"clear"}: switches the longer recording on or off, and throws away
        /// what is kept.
        /// </summary>
        /// <remarks>
        /// Switching off goes back to the last few and does not clear: they are
        /// there at any time, recording or not. <c>clear</c> is what somebody
        /// does right before reproducing the thing they are chasing.
        /// </remarks>
        private Task<HTTPResponse> SetStanzas(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return Task.FromResult(refused);

            if (!TryParseJSONObject(Request, out var json, out var errorResponse))
                return Task.FromResult(errorResponse);

            if (json.Value<Boolean?>("enabled") is Boolean enabled)
            {
                Trace.Recording = enabled;
                logger.LogInformation("The stanza trace keeps the last {Capacity} stanzas now", Trace.Capacity);
            }

            if (json.Value<Boolean?>("clear") == true)
                Trace.Clear();

            return Task.FromResult(
                       JSONResponse(
                           Request,
                           HTTPStatusCode.OK,
                           StanzasJSON()
                       )
                   );

        }

        private JObject StanzasJSON()
        {

            var kept = Trace.Snapshot();

            return new JObject(
                       new JProperty("enabled",            Trace.Recording),
                       new JProperty("capacity",           Trace.Capacity),
                       new JProperty("recordingCapacity",  Trace.RecordingCapacity),
                       new JProperty("seq",                kept.Count > 0 ? kept[^1].Sequence : Trace.Sequence),
                       new JProperty("stanzas",            new JArray(kept.Select(stanza => stanza.ToJSON())))
                   );

        }

        #endregion

        #region (private) MarkRead       (Request)

        /// <summary>
        /// POST /api/v1/chats/{jid}/read: somebody looked at the conversation.
        /// </summary>
        private Task<HTTPResponse> MarkRead(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return Task.FromResult(refused);

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, error));

            Chats.MarkRead(jid);

            return Task.FromResult(NoContent(Request));

        }

        #endregion

        #region (private) SendChatState  (Request)

        /// <summary>
        /// POST /api/v1/chats/{jid}/state with {"state"}: tells the far end
        /// that we are typing, paused, active, inactive or gone (XEP-0085).
        /// Best effort - without a connection there is nobody to tell.
        /// </summary>
        private async Task<HTTPResponse> SendChatState(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (!TryParseJSONObject(Request, out var json, out var errorResponse))
                return errorResponse;

            if (!Enum.TryParse<ChatState>(json.Value<String>("state") ?? "", ignoreCase: true, out var state))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, "The state has to be one of: active, composing, paused, inactive, gone.");

            if (Client is { IsConnected: true } client)
            {
                try
                {
                    await client.Connection.SendChatStateAsync(jid, state);
                }
                catch (Exception e)
                {
                    logger.LogDebug("Chat state to {Jid} not sent: {Error}", jid, e.Message);
                }
            }

            return NoContent(Request);

        }

        #endregion

        #region (private) Contact        (Request)

        /// <summary>
        /// POST /api/v1/chats/{jid}/contact with {"action"}: "add" asks the far
        /// end to become a contact, "accept" and "deny" answer their request,
        /// "remove" takes them out of the roster.
        /// </summary>
        private async Task<HTTPResponse> Contact(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return unauthorized;

            if (RefuseCrossSite(Request) is HTTPResponse refused)
                return refused;

            if (!TryParseChatJID(Request.TryGetURLParameter("jid"), out var jid, out var error))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, error);

            if (!TryParseJSONObject(Request, out var json, out var errorResponse))
                return errorResponse;

            var action = json.Value<String>("action")?.Trim().ToLowerInvariant();

            if (action is not ("add" or "accept" or "deny" or "remove"))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, "The action has to be one of: add, accept, deny, remove.");

            if (Client is not { IsConnected: true } client)
                return ErrorJSON(Request, HTTPStatusCode.ServiceUnavailable, NotConnectedText());

            try
            {

                switch (action)
                {

                    case "add":
                        await client.AddContactAsync(jid);
                        break;

                    case "accept":
                        await client.AcceptSubscriptionAsync(jid);
                        Chats.SetPendingRequest(jid, false);
                        break;

                    case "deny":
                        await client.DenySubscriptionAsync(jid);
                        Chats.SetPendingRequest(jid, false);
                        break;

                    case "remove":
                        await client.RemoveContactAsync(jid);
                        break;

                }

            }
            catch (Exception e)
            {
                logger.LogWarning("Contact action '{Action}' for {Jid} failed: {Error}", action, jid, e.Message);
                return ErrorJSON(Request, HTTPStatusCode.BadGateway, $"The request could not be sent: {e.Message}");
            }

            return NoContent(Request);

        }

        #endregion

        #region (private) StreamEvents   (Request)

        /// <summary>
        /// GET /api/v1/events: the Server-Sent Events stream. Modelled on
        /// Hermod's MapEventSource, with the session checked first and
        /// without opening the stream to other origins.
        /// </summary>
        /// <remarks>
        /// The session is checked again for every event, and that is the
        /// difference between a stream and every other route here. A route
        /// answers one request and the check it made is as old as the answer.
        /// This one stays open for hours and keeps delivering, so a check made
        /// only at the start would mean that signing out, changing the web
        /// password, or letting a session time out ends the right to ask for
        /// chats while leaving a channel open that keeps handing them over.
        /// The settings page says a password change ends every other session;
        /// without this it did not.
        ///
        /// Per event and not on a timer: an event is the only moment at which
        /// this stream could disclose anything, so it is the moment worth
        /// guarding. A revoked stream that nobody sends anything to sits there
        /// until the next event or until the browser goes away - and delivers
        /// nothing either way.
        /// </remarks>
        private Task<HTTPResponse> StreamEvents(HTTPRequest Request)
        {

            if (!TryGetSession(Request, out _, out var unauthorized))
                return Task.FromResult(unauthorized);

            // Out of the cookie, and not off the session: a session keeps
            // the hash of its token and nothing else, so Session.Token is
            // empty on everything but the object the sign-in was handed.
            // See StillLive. The line above has just found this session by
            // this very cookie, so it is there; an empty token here would
            // end the stream at its first event rather than open it to
            // anybody, which is the right way round.
            var token    = TryGetSecurityTokenFromCookie(Request, out var fromCookie)
                               ? fromCookie
                               : default;
            var clientId = Request.RemoteSocket.ToString();

            // The ids count from one at every start of this process, while a
            // page that was open before it goes on asking from where it was. An
            // id this process has not reached is therefore one of an earlier
            // process - and taken at its word, nothing would be sent until the
            // count had caught up with it: a page that says "connected" and
            // stays silent.
            var lastEventId = Request.GetHeaderField(HTTPRequestHeaderField.LastEventId);

            if (lastEventId > Events.LastEventId)
                lastEventId = 0;

            return Task.FromResult(
                       new HTTPResponse.Builder(Request) {

                           HTTPStatusCode  = HTTPStatusCode.OK,
                           Server          = HTTPServer.HTTPServerName,
                           ContentType     = HTTPContentType.Text.EVENTSTREAM,
                           CacheControl    = "no-cache",
                           Connection      = ConnectionType.KeepAlive,

                           HTTPSSEWorker   = async (response, stream) => {

                               try
                               {

                                   await stream.WriteAsync("retry: ");
                                   await stream.WriteAsync(((UInt32) Events.RetryInterval.TotalMilliseconds).ToString());
                                   await stream.WriteAsync("\n\n");

                                   // The preamble has to leave the buffer now, not with
                                   // the first event: on a quiet evening the browser would
                                   // otherwise wait for its first byte until its own read
                                   // timeout expired.
                                   await stream.FlushAsync(Request.CancellationToken);

                                   await foreach (var httpEvent in Events.GetAllEventsGreater(
                                                                       clientId,
                                                                       lastEventId,
                                                                       Request.CancellationToken
                                                                   ))
                                   {

                                       // Before the write, never after it: the
                                       // question is whether this event may be
                                       // handed over at all.
                                       if (!StillLive(token))
                                       {
                                           logger.LogInformation("The event stream of {Client} ended: its session is gone.", clientId);
                                           await Events.Unsubscribe(clientId);
                                           break;
                                       }

                                       await stream.WriteAsync(httpEvent.SerializedHeader);
                                       await stream.WriteAsync(httpEvent.SerializedData);
                                       await stream.WriteAsync("\n\n");
                                       await stream.FlushAsync(Request.CancellationToken);

                                   }

                               }
                               catch (OperationCanceledException)
                               {
                                   await Events.Unsubscribe(clientId);
                               }
                               catch (ObjectDisposedException)
                               {
                                   await Events.Unsubscribe(clientId);
                               }
                               catch (Exception e)
                               {
                                   await Events.Unsubscribe(clientId);
                                   logger.LogDebug("The event stream of {Client} ended: {Error}", clientId, e.Message);
                               }

                           }

                       }.WithCommonSecurityHeaders().AsImmutable
                   );

        }

        #endregion

        #region (private) UnknownPath    (Request)

        private Task<HTTPResponse> UnknownPath(HTTPRequest Request)

            => Task.FromResult(
                   JSONResponse(
                       Request,
                       HTTPStatusCode.NotFound,
                       new JObject(
                           new JProperty("error",  "Unknown API path"),
                           new JProperty("path",   Request.Path.ToString())
                       )
                   )
               );

        #endregion


        #region (private) Publish(SubEvent, Sequence, JSON)

        /// <summary>
        /// Hands an event to every browser. Fire-and-forget on purpose: this is
        /// called from inside the chat store's lock and from the XMPP receive
        /// loop, and neither should wait for a slow browser.
        /// </summary>
        private void Publish(String   SubEvent,
                             Int64    Sequence,
                             JObject  JSON)
        {

            JSON.AddFirst(new JProperty("seq", Sequence));

            Events.SubmitEvent(SubEvent, JSON).
                   ContinueWith(task => logger.LogWarning("Publishing a '{Event}' event failed: {Error}", SubEvent, task.Exception?.GetBaseException().Message),
                                TaskContinuationOptions.OnlyOnFaulted);

        }

        #endregion

        #region (private) Unconfirmed(Request, JSON, out Refusal)

        /// <summary>
        /// Whether this request carries a fresh proof that the person is still
        /// there - the password of the account, or a passkey - and the 403 to
        /// answer with when it does not.
        /// </summary>
        /// <remarks>
        /// The session alone opens the chats, and that is what a session is for.
        /// It must not also be enough to point this program's XMPP account at
        /// another server or to delete it: a browser left open on a desk is the
        /// likeliest way in here, likelier than the password, and those two are
        /// the requests that cannot be undone by closing the tab again.
        ///
        /// So the two routes that reconfigure or forget the account ask once
        /// more, in the same request. Not a confirmation that is remembered for
        /// five minutes: remembering it means deciding what invalidates it, and
        /// every answer to that is a new way to be wrong. Twice into the same
        /// form is cheap, and for a passkey it is a fingerprint.
        ///
        /// <b>Which password.</b> The one of this page's account, not the XMPP
        /// one. The XMPP password has a rule of its own, further down: it may
        /// not follow a changed endpoint. The two are different questions - "are
        /// you still there" and "may this secret go there" - and a request that
        /// moves the account to another server has to answer both.
        /// </remarks>
        private Boolean Unconfirmed(HTTPRequest                            Request,
                                    JObject                                JSON,
                                    [NotNullWhen(true)] out HTTPResponse?  Refusal)
        {

            Refusal = null;

            if (!TryGetSignedInUser(Request, out var user, out _, out _))
            {
                Refusal = ErrorJSON(Request, HTTPStatusCode.Unauthorized, "Sign in required.");
                return true;
            }

            if (JSON["confirm"] is not JObject confirmation)
                return NotConfirmed(Request, out Refusal);

            // A password, which everybody has.
            if (confirmation.Value<String>("password") is { Length: > 0 } password)
            {

                if (VerifyPassword(user.Id, password))
                    return false;

                Refusal = ErrorJSON(Request, HTTPStatusCode.Forbidden, "The password is wrong.");
                return true;

            }

            // Or a passkey, which is a fingerprint rather than a password typed
            // into a page for the second time.
            if (confirmation["credential"] is JObject credential &&
                WebAuthnSettings is not null)
            {

                if (!PasskeyCeremonies.TryTake(confirmation.Value<String>("ceremonyId") ?? "",
                                               CeremonyType.Authentication,
                                               out var ceremony))
                {
                    Refusal = ErrorJSON(Request, HTTPStatusCode.Forbidden, "The confirmation timed out or was already used; please try again.");
                    return true;
                }

                if (!TryGetPasskey(credential.Value<String>("id") ?? "", out var owner, out var passkey) ||
                    owner is null || passkey is null || owner.Id != user.Id)
                {
                    Refusal = ErrorJSON(Request, HTTPStatusCode.Forbidden, "That passkey does not belong to this account.");
                    return true;
                }

                if (!WebAuthn.TryVerifyAuthentication(WebAuthnSettings, ceremony, credential, passkey, user.Id, out _, out var problem))
                {
                    Refusal = ErrorJSON(Request, HTTPStatusCode.Forbidden, problem);
                    return true;
                }

                return false;

            }

            return NotConfirmed(Request, out Refusal);

        }

        /// <summary>
        /// The 403 that asks for a confirmation, with a flag the page can act on
        /// rather than a sentence it would have to read.
        /// </summary>
        private static Boolean NotConfirmed(HTTPRequest       Request,
                                            out HTTPResponse  Refusal)
        {

            Refusal = JSONResponse(
                          Request,
                          HTTPStatusCode.Forbidden,
                          new JObject(
                              new JProperty("error",                  "Please confirm with your password or a passkey."),
                              new JProperty("confirmationRequired",   true)
                          )
                      );

            return true;

        }

        #endregion

        #region (private) TryGetSession(Request, out Session, out Unauthorized)

        /// <summary>
        /// The live session behind the request's cookie, or the 401 to answer
        /// with.
        /// </summary>
        /// <remarks>
        /// A thin name over <see cref="HTTPExtAPI.TryGetSignedInUser"/>, kept
        /// because every route here asks the same question and because this API
        /// wants the stronger promise: HTTPExtAPI can hand back a user without a
        /// session - that is what its other ways in are for - and a route of
        /// this application without a session has nothing to answer with, since
        /// the session is what the event stream and the archive are keyed on.
        /// </remarks>
        private Boolean TryGetSession(HTTPRequest                             Request,
                                      [NotNullWhen(true)]  out Session?       Session,
                                      [NotNullWhen(false)] out HTTPResponse?  Unauthorized)
        {

            if (TryGetSignedInUser(Request, out _, out Session, out Unauthorized) &&
                Session is not null)
            {
                return true;
            }

            Session       = null;
            Unauthorized ??= new HTTPResponse.Builder(Request) {
                                 HTTPStatusCode  = HTTPStatusCode.Unauthorized,
                                 ContentType     = HTTPContentType.Application.JSON_UTF8,
                                 Content         = Encoding.UTF8.GetBytes(new JObject(new JProperty("error", "Sign in required.")).ToString(Formatting.None)),
                                 CacheControl    = "no-store"
                             }.WithCommonSecurityHeaders().AsImmutable;

            return false;

        }

        #endregion

        #region (private) StillLive(Token)

        /// <summary>
        /// Whether the session with this token is still live - asked without
        /// touching it.
        /// </summary>
        /// <remarks>
        /// For the event stream, which holds a session open for hours instead of
        /// asking once per request. It reads and does not write, because
        /// SessionStore.TryGet slides the idle timeout on every lookup: a stream
        /// that checked itself that way would renew its own session for every
        /// event, and "twelve hours unused" would quietly become "twelve hours
        /// after the browser was closed".
        ///
        /// <b>TryPeek is that lookup, and it is Hermod's.</b> This read its way
        /// through the sessions itself for as long as a session carried the
        /// token it was found by. It does not any more: the store keeps the
        /// SHA-256 of the token and nothing else, so that whoever reads the
        /// sessions - or their file - cannot sign in with what is there, and
        /// Session.Token is filled on exactly one object, the one handed back
        /// to the sign-in that is about to put it into a cookie. Comparing it
        /// here therefore compared against nothing: every event found its
        /// session gone and every stream closed after its first one, which is
        /// what two tests of this file reported the moment the submodule moved.
        /// </remarks>
        private Boolean StillLive(SecurityToken_Id Token)

            => Sessions.TryPeek(Token, out _);

        #endregion

        #region (private static) RefuseCrossSite(Request)

        /// <summary>
        /// The 403 for a request that another site made the browser send, or
        /// null when the request is our own page's.
        /// </summary>
        /// <remarks>
        /// The cookie is SameSite=strict, so a cross-site request would arrive
        /// without a session anyway. This is the second lock on the same door:
        /// browsers say where a request came from (Sec-Fetch-Site, Origin), and
        /// a state-changing request from anywhere but this origin is refused
        /// before it is even read.
        /// </remarks>
        private static HTTPResponse? RefuseCrossSite(HTTPRequest Request)
        {

            var site = Request.GetHeaderField("Sec-Fetch-Site");

            if (site is not null && site is not ("same-origin" or "none"))
                return ErrorJSON(Request, HTTPStatusCode.Forbidden, "Cross-site requests are refused.");

            var origin = Request.GetHeaderField("Origin");

            if (origin is not null && origin != "null")
            {

                var host = Request.GetHeaderField("Host") ?? "";

                if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                    !uri.Authority.Equals(host, StringComparison.OrdinalIgnoreCase))
                {
                    return ErrorJSON(Request, HTTPStatusCode.Forbidden, "Cross-site requests are refused.");
                }

            }

            return null;

        }

        #endregion

        #region (private static) TryParseJSONObject(Request, out JSON, out ErrorResponse)

        /// <summary>
        /// The request body as a JSON object, or the 400 response describing
        /// what is wrong with it.
        /// </summary>
        private static Boolean TryParseJSONObject(HTTPRequest                             Request,
                                                  [NotNullWhen(true)]  out JObject?       JSON,
                                                  [NotNullWhen(false)] out HTTPResponse?  ErrorResponse)
        {

            JSON           = null;
            ErrorResponse  = null;

            var text = Request.HTTPBodyAsUTF8String;

            if (String.IsNullOrWhiteSpace(text))
            {
                ErrorResponse = ErrorJSON(Request, HTTPStatusCode.BadRequest, "The request body must be a JSON object!");
                return false;
            }

            try
            {
                JSON = JObject.Parse(text);
                return true;
            }
            catch (JsonException e)
            {
                ErrorResponse = ErrorJSON(Request, HTTPStatusCode.BadRequest, $"Invalid JSON: {e.Message}");
                return false;
            }

        }

        #endregion

        #region (private static) TryParseChatJID(Text, out JID, out Error)

        /// <summary>
        /// The far end of a conversation: an account, without its resource.
        /// </summary>
        private static Boolean TryParseChatJID(String?                            Text,
                                               out JID                            JID,
                                               [NotNullWhen(false)] out String?   Error)
        {

            JID    = default;
            Error  = null;

            if (String.IsNullOrWhiteSpace(Text))
            {
                Error = "A JID is required.";
                return false;
            }

            if (!Ratatoskr.JID.TryParse(Text.Trim(), out var parsed))
            {
                Error = $"'{Text.Trim()}' is not a valid JID.";
                return false;
            }

            if (parsed.Localpart is null)
            {
                Error = $"'{parsed}' names a domain and no account.";
                return false;
            }

            JID = parsed.Bare;
            return true;

        }

        #endregion

        #region (private) MeJSON(Session) / AccountResponseJSON() / NotConnectedText()

        private static JObject MeJSON(Session Session)

            => new (
                   new JProperty("username",  Session.UserId.ToString()),
                   new JProperty("session",   new JObject(
                                                  new JProperty("createdAt",  Session.CreatedAt.ToString("o")),
                                                  new JProperty("expiresAt",  Session.ExpiresAt.ToString("o"))
                                              ))
               );

        private JObject AccountResponseJSON()

            => new (
                   new JProperty("configured",  Settings is not null),
                   new JProperty("source",      Source.ToString().ToLowerInvariant()),
                   new JProperty("account",     AccountJSON()),
                   new JProperty("connection",  ConnectionJSON())
               );

        private String NotConnectedText()

            => Client is null
                   ? "No XMPP account is configured yet."
                   : "Not connected to the XMPP server.";

        #endregion

        #region (private static) NoContent(Request) / ErrorJSON(...) / JSONResponse(...)

        private static HTTPResponse NoContent(HTTPRequest Request)

            => new HTTPResponse.Builder(Request) {
                   HTTPStatusCode  = HTTPStatusCode.NoContent,
                   CacheControl    = "no-store"
               }.WithCommonSecurityHeaders().AsImmutable;


        private static HTTPResponse ErrorJSON(HTTPRequest     Request,
                                              HTTPStatusCode  StatusCode,
                                              String          Message)

            => JSONResponse(
                   Request,
                   StatusCode,
                   new JObject(new JProperty("error", Message))
               );


        /// <summary>
        /// An error that says when it is worth asking again, as a header a
        /// client can act on and a sentence a person can read.
        /// </summary>
        private static HTTPResponse RetryLaterJSON(HTTPRequest     Request,
                                                   HTTPStatusCode  StatusCode,
                                                   TimeSpan        RetryAfter,
                                                   String          Message)

            => new HTTPResponse.Builder(Request) {
                   HTTPStatusCode  = StatusCode,
                   ContentType     = HTTPContentType.Application.JSON_UTF8,
                   Content         = Encoding.UTF8.GetBytes(new JObject(new JProperty("error", Message)).ToString(Formatting.None)),
                   CacheControl    = "no-store",
                   RetryAfter      = Math.Max(1, (Int32) Math.Ceiling(RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture)
               }.WithCommonSecurityHeaders().AsImmutable;


        private static HTTPResponse JSONResponse(HTTPRequest     Request,
                                                 HTTPStatusCode  StatusCode,
                                                 JToken          JSON)

            => new HTTPResponse.Builder(Request) {
                   HTTPStatusCode  = StatusCode,
                   ContentType     = HTTPContentType.Application.JSON_UTF8,
                   Content         = Encoding.UTF8.GetBytes(JSON.ToString(Formatting.None)),
                   CacheControl    = "no-store"
               }.WithCommonSecurityHeaders().AsImmutable;

        #endregion

    }

}
