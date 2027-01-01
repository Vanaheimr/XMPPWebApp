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

using Microsoft.Extensions.Logging;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Ratatoskr;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Account;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Chats;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Rooms;

#endregion

namespace org.GraphDefined.Vanaheimr.XMPPWebApp
{

    /// <summary>
    /// The XMPP side of the API: the account, the client made from it, how
    /// the connection is made, and which events of the <see cref="XMPPClient"/>
    /// end up in the chat store.
    /// </summary>
    /// <remarks>
    /// This is the counterpart of WireUpUserInterface in XMPPConsole. There
    /// every event became a line on the console; here it becomes a change of
    /// the chat store, which the store turns into an event for the browsers.
    /// The handlers do nothing that could block the receive loop: the store
    /// takes a lock for a few microseconds, and publishing is fire-and-forget.
    ///
    /// The client is not for the lifetime of the process: the account page
    /// replaces it. Every handler therefore compares the client that raised
    /// the event against the current one - a client on its way out must not
    /// write into the store of its successor.
    /// </remarks>
    public sealed partial class XMPPWebAPI
    {

        #region Data

        /// <summary>
        /// How many messages are loaded for a conversation that has nothing
        /// inside the history window - enough for the list to show what it was
        /// about, and no more.
        /// </summary>
        public const Int32 QuietConversationMessages = 20;

        // One account change at a time: writing the file, dropping the old
        // client and building the new one is a sequence a second request must
        // not interleave with.
        private readonly SemaphoreSlim  applying           = new(1, 1);
        private          XMPPClient?    connectingClient;

        // How often connecting failed in a row.
        private          Int32          failedConnects;

        // Switching OMEMO on is reached from every transition into Connected,
        // and a reconnect can produce several of those in a row. The gate makes
        // sure the key material is read and the device list published once.
        private readonly SemaphoreSlim  switchingOnOmemo   = new(1, 1);

        #endregion

        #region Properties

        /// <summary>
        /// The file the account settings live in.
        /// </summary>
        public AccountFile       AccountFile            { get; }

        /// <summary>
        /// The account in use, or null when none is configured yet.
        /// </summary>
        public AccountSettings?  Settings               { get; private set; }

        /// <summary>
        /// Where the account in use came from.
        /// </summary>
        public AccountSource     Source                 { get; private set; }

        /// <summary>
        /// The XMPP client of the account in use, or null when none is
        /// configured yet.
        /// </summary>
        public XMPPClient?       Client                 { get; private set; }

        /// <summary>
        /// Why the last attempt to connect failed, or null.
        /// </summary>
        public String?           LastConnectionError    { get; private set; }

        /// <summary>
        /// When the current connection was established.
        /// </summary>
        public DateTimeOffset?   ConnectedAt            { get; private set; }

        /// <summary>
        /// When connecting is tried again by itself, or null while there is
        /// nothing to wait for - or nothing to be had by waiting.
        /// </summary>
        public DateTimeOffset?   NextAttemptAt          { get; private set; }

        /// <summary>
        /// How long after a first failed attempt to connect the next one
        /// follows. It doubles with every failure, up to
        /// <see cref="LongestConnectPause"/>.
        /// </summary>
        public TimeSpan          FirstConnectPause      { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The longest wait between two attempts to connect.
        /// </summary>
        public TimeSpan          LongestConnectPause    { get; init; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// XEP-0384: where the OMEMO keys and sessions are kept, or null to do
        /// no OMEMO at all.
        /// </summary>
        /// <remarks>
        /// The same shape as <see cref="Archive"/>: a place to keep things, or
        /// nothing and the feature is not there. It is a place and not a
        /// Boolean because OMEMO without one would be worse than none - a
        /// device whose keys do not survive the process has a new fingerprint
        /// at every start, and every comparison anybody ever makes with it is
        /// worthless.
        /// </remarks>
        public String?           OmemoDirectory         { get; }

        /// <summary>
        /// Whether the older version of OMEMO (XEP-0384 0.3) is spoken as well.
        /// </summary>
        /// <remarks>
        /// Conversations, Gajim and Dino speak nothing else. Off unless asked for,
        /// because it protects less - only the text is encrypted, and what a line
        /// answers or corrects can be read on the way - and because it has not been
        /// tried with any of them yet.
        /// </remarks>
        public Boolean           LegacyOmemo            { get; }

        /// <summary>
        /// The client whose device still has to be taken out of the list of the
        /// older version, because an earlier run put it there and this one does
        /// not speak it. Under the gate.
        /// </summary>
        private XMPPClient?      inTheOlderList;

        #endregion


        #region ConnectAsync(CancellationToken = default)

        /// <summary>
        /// Connect the current client to its XMPP server. A failure is not an
        /// exception here but a state: it is kept in
        /// <see cref="LastConnectionError"/>, shown to the browsers, and the
        /// web app keeps running - a page that says why it is not connected
        /// is worth more than a process that is gone. Nothing happens without
        /// an account.
        /// </summary>
        /// <remarks>
        /// <b>And it is tried again until it succeeds</b>, unless the server
        /// said no to the login. After a power cut this process and the XMPP
        /// server start together, and whichever is first must not be signed out
        /// for good because of it. An endpoint that is mistyped is tried again
        /// as well, which is wasted and does no harm: the page says all the
        /// while what is wrong, and correcting it ends the attempts.
        /// </remarks>
        public async Task ConnectAsync(CancellationToken CancellationToken = default)
        {

            var client = Client;

            if (client is null)
                return;

            // One attempt per client at a time; an attempt for a client that
            // was replaced meanwhile does not hold the new one back.
            if (Interlocked.CompareExchange(ref connectingClient, client, null) is not null)
                return;

            DateTimeOffset? again = null;

            try
            {

                if (ReferenceEquals(client, Client))
                {
                    LastConnectionError  = null;
                    NextAttemptAt        = null;
                }

                await TakeOmemoKeysAsync(client);

                await client.ConnectAsync(CancellationToken);

            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                // Shutting down.
            }
            catch (SaslDowngradeException e) when (ReferenceEquals(client, Client))
            {

                // The same three causes as in XMPPConsole, and the same care:
                // only one of them is answered by lowering the bar.
                LastConnectionError = e.Cause switch {

                    SaslDowngradeCause.BelowConfiguredMinimum
                        => $"{e.Message} If {e.Offered} is really all the server offers, lower the minimum " +
                           $"SASL mechanism to {e.Offered} on the account page.",

                    SaslDowngradeCause.BelowPinnedMechanism
                        => $"{e.Message} This server logged in with {e.Demanded} before; a server does not lose a " +
                           "mechanism by itself - treat this as a man in the middle until you know otherwise.",

                    SaslDowngradeCause.ForgedAnnouncement
                        => $"{e.Message} Either something in between changed the mechanism list in flight, or the " +
                           "server implements a later revision of XEP-0474 than this client; if you have " +
                           "established that it is the latter, allow it on the account page.",

                    _   => e.Message

                };

                logger.LogError("XMPP sign-in refused: {Error}", LastConnectionError);
                PublishConnection(ConnectionState.Connecting, ConnectionState.Disconnected);

            }
            catch (Exception e) when (ReferenceEquals(client, Client))
            {

                LastConnectionError = e.InnerException is not null
                                          ? $"{e.Message} ({e.InnerException.Message})"
                                          : e.Message;

                // A login the server refused is refused again - unless all it
                // said was that it could not check it. And a client that was
                // disposed of is one nobody wants connected.
                if (e is not (AuthenticationException { IsTemporary: false } or ObjectDisposedException))
                    NextAttemptAt = again = DateTimeOffset.UtcNow + NextConnectPause();

                logger.LogError("XMPP connection failed: {Error}{Again}",
                                LastConnectionError,
                                again is null ? "" : $" - trying again at {again:HH:mm:ss} UTC");

                PublishConnection(ConnectionState.Connecting, ConnectionState.Disconnected);

            }
            catch (Exception e)
            {
                // A client on its way out: whatever it says is history.
                logger.LogDebug("A replaced client's connection attempt ended: {Error}", e.Message);
            }
            finally
            {
                Interlocked.CompareExchange(ref connectingClient, null, client);
            }

            if (again is DateTimeOffset due)
                _ = ConnectAgainAsync(client, due, CancellationToken);

        }

        #endregion

        #region (private) NextConnectPause() / ConnectAgainAsync(ForClient, Due, CancellationToken)

        /// <summary>
        /// How long to wait after one more failure.
        /// </summary>
        private TimeSpan NextConnectPause()

            => TimeSpan.FromMilliseconds(
                   Math.Min(FirstConnectPause.TotalMilliseconds * Math.Pow(2, failedConnects++),
                            LongestConnectPause.TotalMilliseconds)
               );

        /// <summary>
        /// Connects once the time has come - unless somebody did so in the
        /// meantime, or put another account in its place.
        /// </summary>
        /// <remarks>
        /// <see cref="NextAttemptAt"/> is what tells: every attempt clears it,
        /// and one that fails sets it anew. So there is one wait that counts, and
        /// one that was overtaken recognises itself as such.
        /// </remarks>
        private async Task ConnectAgainAsync(XMPPClient         ForClient,
                                             DateTimeOffset     Due,
                                             CancellationToken  CancellationToken)
        {

            try
            {

                var pause = Due - DateTimeOffset.UtcNow;

                if (pause > TimeSpan.Zero)
                    await Task.Delay(pause, CancellationToken);

            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (ReferenceEquals(ForClient, Client) && NextAttemptAt == Due)
                await ConnectAsync(CancellationToken);

        }

        #endregion

        #region ApplyAccountAsync(Settings, Save = true)

        /// <summary>
        /// Switch to another account: write the file, drop the old connection,
        /// forget the old conversations when the account is a different one,
        /// and connect anew in the background.
        /// </summary>
        /// <param name="Settings">The account to use from now on.</param>
        /// <param name="Save">Whether to write the account file; the command
        /// line overrides for one run without touching the file.</param>
        public async Task ApplyAccountAsync(AccountSettings  Settings,
                                            Boolean          Save   = true)
        {

            await applying.WaitAsync();

            try
            {

                if (Save)
                    AccountFile.Save(Settings);

                // A different account is a different world: what was said to
                // the old one is nothing the new one should show. The same
                // account reconnecting keeps its conversations.
                var sameAccount = this.Settings is not null &&
                                  this.Settings.BareJID == Settings.BareJID;

                await ReplaceClientAsync(WireUp(Settings), Settings, Save ? AccountSource.File : AccountSource.Arguments);

                if (!sameAccount)
                {
                    Chats.Clear();
                    LoadHistory();
                }

            }
            finally
            {
                applying.Release();
            }

            // Outside the lock: connecting can take a while, and a second
            // account change should be able to interrupt it.
            _ = ConnectAsync();

        }

        #endregion

        #region ForgetAccountAsync()

        /// <summary>
        /// Drop the account entirely: disconnect, delete the file, forget the
        /// conversations. The next start - and the account page - ask again.
        /// </summary>
        public async Task ForgetAccountAsync()
        {

            await applying.WaitAsync();

            try
            {

                AccountFile.Delete();

                if (Settings is not null)
                    JoinedRooms.RemoveAll(Settings.BareJID);

                await ReplaceClientAsync(null, null, AccountSource.None);

                Chats.Clear();

                ConnectedAt          = null;
                LastConnectionError  = null;

                PublishConnection(ConnectionState.Disconnected, ConnectionState.Disconnected);

            }
            finally
            {
                applying.Release();
            }

        }

        #endregion

        #region LoadHistory()

        /// <summary>
        /// Puts the recent past back into the chat store: every conversation
        /// the archive holds for the account in use, as far back as
        /// <see cref="HistoryWindow"/> reaches. What lies before that stays on
        /// disk until a browser scrolls up to it.
        /// </summary>
        /// <remarks>
        /// Called at a start and after an account change, before the browsers
        /// ask - so this reads files on the thread it is called on rather than
        /// handing the browsers an empty page and filling it in afterwards.
        /// A month of conversations is a few megabytes of JSON; the wait is
        /// shorter than the XMPP connection that follows it.
        /// </remarks>
        /// <returns>How many messages came back.</returns>
        public Int32 LoadHistory()
        {

            if (Archive is null || Settings is null)
                return 0;

            var since         = DateTimeOffset.UtcNow - HistoryWindow;
            var messageCount  = 0;
            var chatCount     = 0;
            var newest        = DateTimeOffset.MinValue;

            foreach (var peer in Archive.Conversations())
            {

                var messages = Archive.Load(peer, since, MaxHistoryPageSize);

                // A conversation nobody has said anything in for longer than
                // the window is still a conversation: without a line of it, it
                // would not be in the list at all - and what is not in the list
                // cannot be scrolled back either.
                if (messages.Count == 0)
                    messages = Archive.LoadBefore(peer, DateTimeOffset.UtcNow, QuietConversationMessages).Messages;

                if (messages.Count == 0)
                    continue;

                Chats.LoadHistory(peer, messages);

                if (messages[^1].Timestamp > newest)
                    newest = messages[^1].Timestamp;

                messageCount += messages.Count;
                chatCount++;

            }

            newestLoaded = newest;

            if (messageCount > 0)
                logger.LogInformation("{Messages} archived message(s) in {Chats} conversation(s) were loaded from '{Root}'",
                                      messageCount, chatCount, Archive.Root);

            return messageCount;

        }

        #endregion

        #region (private) ReplaceClientAsync(NewClient, NewSettings, NewSource)

        /// <summary>
        /// Put a new client (or none) in place of the old one and tear the old
        /// one down. The old client is dropped from <see cref="Client"/> first,
        /// so that its dying events are ignored by the guarded handlers.
        /// </summary>
        private async Task ReplaceClientAsync(XMPPClient?       NewClient,
                                              AccountSettings?  NewSettings,
                                              AccountSource     NewSource)
        {

            var old = Client;

            Client       = NewClient;
            Settings     = NewSettings;
            Source       = NewSource;
            ConnectedAt  = null;

            // Whatever was being waited for was waited for on behalf of the old
            // one.
            NextAttemptAt   = null;
            failedConnects  = 0;

            // The archive is filed by account, so it has to learn of the change
            // before the first message of the new one arrives. So are the
            // avatars, and for a sharper reason: they are served by id from a
            // route that has no account in it, so a store still pointing at the
            // previous account would answer this one's browser out of somebody
            // else's pictures.
            Archive?.UseAccount(NewSettings?.BareJID);
            Avatars?.UseAccount(NewSettings?.BareJID);

            // The rooms go with the client. A room is a place one is in while a
            // connection holds it open - not a list of addresses that survives
            // being pointed at a different account, the way the conversations
            // do. Leaving them standing would show somebody rooms they are not
            // in, under a nickname that is not theirs.
            Rooms.Clear();

            ApplyPlaintextChats(NewSettings?.BareJID);

            if (old is not null)
            {

                try
                {
                    await old.DisposeAsync();
                }
                catch (Exception e)
                {
                    logger.LogDebug("The previous client did not close cleanly: {Error}", e.Message);
                }

                // Free the connecting slot if the old client still held it, so
                // that the new client's ConnectAsync is not turned away by an
                // attempt that belongs to a client already gone.
                Interlocked.CompareExchange(ref connectingClient, null, old);

            }

        }

        #endregion

        #region (private) StartConnecting()

        /// <summary>
        /// Connect in the background, unless an attempt for the current client
        /// is already running or there is no account.
        /// </summary>
        private Boolean StartConnecting()
        {

            if (Client is null || Volatile.Read(ref connectingClient) is not null)
                return false;

            _ = ConnectAsync();
            return true;

        }

        #endregion


        #region (private) WireUp(Settings)

        /// <summary>
        /// A client for the given account, with its events forwarded into the
        /// chat store - but only while it is the current client.
        /// </summary>
        private XMPPClient WireUp(AccountSettings Settings)
        {

            var client = Settings.CreateClient(loggerFactory);

            // Nobody sits in front of this process to press the button again,
            // and a server that is away for a night is back in the morning.
            //
            // The first connection is not the library's to repeat: it gives up
            // after a few attempts and does not say a word until then. See
            // ConnectAsync, which does neither.
            client.Connection.KeepReconnecting      = true;
            client.Connection.MaxReconnectAttempts  = 0;

            client.OnMessage             += (timestamp, sender, message,      ct) => { if (Mine(sender)) HandleMessage    (message);      return Task.CompletedTask; };
            client.OnEncryptedMessage    += (timestamp, sender, message, omemo, ct) => { if (Mine(sender)) HandleEncrypted(message, omemo); return Task.CompletedTask; };
            client.OnRawXml              += (timestamp, sender, xml,      ct) => { if (Mine(sender)) HandleRawXml(xml);            return Task.CompletedTask; };
            client.OnOmemoIdentityChanged += (timestamp, sender, change,   ct) => { if (Mine(sender)) HandleIdentityChanged(change);   return Task.CompletedTask; };
            // XEP-0163: a device list that arrives unasked. For a contact
            // noted as doing no OMEMO this is the news that they now do.
            client.Connection.OnOmemoDeviceListChanged       += (timestamp, sender, who, devices, ct) => { if (Mine(client) && devices.Devices.Count > 0) NowDoesOmemo(who); return Task.CompletedTask; };
            client.Connection.OnLegacyOmemoDeviceListChanged += (timestamp, sender, who, devices, ct) => { if (Mine(client) && devices.Devices.Count > 0) NowDoesOmemo(who); return Task.CompletedTask; };

            client.OnCarbonMessage       += (timestamp, sender, carbon,       ct) => { if (Mine(sender)) HandleCarbon     (carbon);       return Task.CompletedTask; };
            client.OnChatState           += (timestamp, sender, from, state,  ct) => { if (Mine(sender)) HandleChatState  (from, state);  return Task.CompletedTask; };
            client.OnChatMarker          += (timestamp, sender, marker,       ct) => { if (Mine(sender)) HandleChatMarker (marker);       return Task.CompletedTask; };
            client.OnReceiptReceived     += (timestamp, sender, from, id,     ct) => { if (Mine(sender)) HandleReceipt    (from, id);     return Task.CompletedTask; };
            client.OnPresenceChanged     += (timestamp, sender, from, type,   ct) => { if (Mine(sender)) HandlePresence   (sender, from); return Task.CompletedTask; };
            client.OnStateChanged        += (timestamp, sender, old, current, ct) => { if (Mine(sender)) HandleState      (sender, old, current); return Task.CompletedTask; };

            // XEP-0084, and the only handler here that does anything slow: it
            // may go and fetch a picture. Awaited rather than forgotten, so two
            // announcements from the same contact cannot race each other into
            // the store and leave the older one showing.
            //
            // On the connection and not on the client, because that is where
            // the event is - and therefore Mine(client), like the roster above,
            // since the sender is the connection and not the client.
            client.Connection.OnAvatarChanged
                                         += async (timestamp, sender, jid, infos, ct) => { if (Mine(client)) await HandleAvatarChangedAsync(client, jid, infos, ct); };

            // XEP-0045. Every one of these hands the library's own picture of
            // the room back to the store rather than patching a second copy:
            // a missed occupant event would otherwise leave somebody in the
            // list for ever, and in an encrypted room that is not cosmetic -
            // the count of who can read this would be wrong.
            client.OnRoomJoined          += (timestamp, sender, room,         ct) => { if (Mine(client)) RoomJoined(client, room);      return Task.CompletedTask; };
            client.OnRoomLeft            += (timestamp, sender, room, why,    ct) => { if (Mine(client)) RoomLeft  (client, room, why); return Task.CompletedTask; };

            // XEP-0359: an encrypted line of ours came back from its room. It
            // cannot be read - no OMEMO element carries a key for the device
            // that made it - but the name the room gave it can, and that name
            // is what an answer and a retraction use there. A plain line
            // learns it in HandleRoomMessage; this is the same, for the lane
            // where nothing else of the reflection is readable.
            client.OnOwnRoomLineNamed    += (timestamp, sender, from, id, named, ct) => {
                                                if (Mine(client) && from.Resourcepart is String nick)
                                                    Rooms.Named(from.Bare, id, nick, named);
                                                return Task.CompletedTask;
                                            };

            // XEP-0045, section 10.9. Its own line and not the one above, and
            // that is the whole reason this was written: until D130 a
            // destruction arrived as an ordinary departure and this row
            // disappeared by accident. Now the library tells the two apart, so
            // a room taken down would have stayed in the list for ever with
            // somebody typing into it - and the address everybody was sent to
            // would have gone nowhere.
            client.OnRoomDestroyed       += (timestamp, sender, destroyed,    ct) => {

                                                if (!Mine(client))
                                                    return Task.CompletedTask;

                                                ForgetRoom(destroyed.Room);

                                                PublishNotice("warning",
                                                              $"{destroyed.Room} has been taken down" +
                                                              (destroyed.Reason is not null ? $": {destroyed.Reason}" : ".") +
                                                              (destroyed.Alternate is JID goingTo
                                                                   ? $" Everybody was sent to {goingTo}."
                                                                   : ""));

                                                return Task.CompletedTask;

                                            };
            client.OnOccupantJoined      += (timestamp, sender, room, who, w, ct) => { if (Mine(client)) RoomChanged(client, room);     return Task.CompletedTask; };
            client.OnOccupantChanged     += (timestamp, sender, room, who, w, ct) => { if (Mine(client)) RoomChanged(client, room);     return Task.CompletedTask; };
            client.OnOccupantLeft        += (timestamp, sender, room, who, w, ct) => { if (Mine(client)) RoomChanged(client, room);     return Task.CompletedTask; };
            client.OnOccupantRenamed     += (timestamp, sender, room, o, n, s, ct) => { if (Mine(client)) RoomChanged(client, room);    return Task.CompletedTask; };
            client.OnRoomSubject         += (timestamp, sender, room, sub, by, ct) => { if (Mine(client)) Rooms.SetSubject(room.Address, sub, by.Resourcepart); return Task.CompletedTask; };

            client.OnRosterItemAdded     += (timestamp, sender, item,         ct) => { if (Mine(sender)) { Chats.SetContact(item.BareJid, item.Name, item.Subscription); RestoreAvatar(item.BareJid); } return Task.CompletedTask; };
            client.Roster.OnItemUpdated  += (timestamp, sender, item,         ct) => { if (Mine(client)) Chats.SetContact(item.BareJid, item.Name, item.Subscription); return Task.CompletedTask; };
            client.OnRosterItemRemoved   += (timestamp, sender, jid,          ct) => { if (Mine(sender)) Chats.RemoveContact(jid);                                      return Task.CompletedTask; };
            client.OnSubscriptionRequest += (timestamp, sender, from, status, ct) => { if (Mine(sender)) Chats.SetPendingRequest(from.Bare, true);                      return Task.CompletedTask; };

            client.OnError               += (timestamp, sender, error,        ct) => { if (Mine(sender)) HandleError(client, error);                                                      return Task.CompletedTask; };
            client.OnSpoofingAttempt     += (timestamp, sender, details,      ct) => { if (Mine(sender)) PublishNotice("warning", $"Spoofing attempt fended off: {details}");             return Task.CompletedTask; };
            client.OnStanzaError         += (timestamp, sender, from, error,  ct) => { if (Mine(sender)) PublishNotice("error",   $"{from?.ToString() ?? "The server"} refused a stanza: {error}"); return Task.CompletedTask; };
            client.OnStreamError         += (timestamp, sender, error,        ct) => { if (Mine(sender)) PublishNotice("error",   $"The server ended the stream: {error}");               return Task.CompletedTask; };

            return client;

        }

        /// <summary>
        /// Whether this object is the current client - the roster events name
        /// the roster as their sender, so the client is passed for those.
        /// </summary>
        private Boolean Mine(Object? Sender)
            => ReferenceEquals(Sender, Client) ||
               (Client is not null && ReferenceEquals(Sender, Client.Roster));

        #endregion


        #region (private) HandleMessage   (Message)

        private void HandleMessage(XMPPMessage Message)
        {

            // Chat states and receipts travel in messages without a body; they
            // have events of their own.
            if (String.IsNullOrEmpty(Message.Body) ||
                Message.Type is MessageType.Error)
            {
                return;
            }

            NoteSeen(Message.From, Message.MessageId);

            // A decrypted message is heard here as well - the library raises
            // it a second time for whoever does not know OMEMO - and it has
            // been filed already, by HandleEncrypted, with what this path does
            // not have: how the sending device's key stood, and which way an
            // encrypted carbon went. Filed again here a correction would be
            // applied twice, the second time taking the lock off the line.
            if (Message.Decrypted)
                return;

            // XEP-0424: somebody took something back. Before the branches
            // below, because a retraction carries a body - the fallback
            // sentence for clients that cannot do this - and filing that as a
            // message would put the sentence on screen as though somebody had
            // typed it, beside the line it was supposed to take back.
            if (Message.RetractsId is String taken)
            {

                if (Message.Type is MessageType.GroupChat &&
                    Message.From.Resourcepart is String who)
                {
                    Rooms.Retract(Message.FromBareJid, who, taken);
                }

                else
                    Chats.Retract(Message.FromBareJid, taken, Incoming: true);

                return;

            }

            // A room goes to the rooms, which are a view of their own and a
            // store of their own - see RoomStore for why they are not filed as
            // conversations. Until D126 this line dropped them.
            if (Message.Type is MessageType.GroupChat)
            {
                HandleRoomMessage(Message, Encrypted: false);
                return;
            }

            // XEP-0045, section 7.5: said to us alone, inside a room - and it
            // belongs to the room, because that is where it was said.
            //
            // Filed as a chat it opened a conversation keyed by the room's
            // bare address, because the chat store bares every key it is
            // given; and whoever typed into that conversation addressed
            // room@service, which reaches nobody at all on the two services
            // measured in D134 and everybody on one that treats it as a shout.
            //
            // Nothing here could tell a private word from a chat with a
            // contact until D134 - both are a <chat/> from a full address - so
            // this app was right by not having the case. It has it now.
            if (Message.IsRoomPrivate)
            {
                HandleRoomMessage(Message, Encrypted: false, Private: true);
                return;
            }

            // XEP-0461: Text and not Body. An answer carries the text it
            // answers a second time, as "> " lines, for clients that cannot
            // follow the reference - and putting both into the archive files the
            // same sentence twice, once as somebody's line and once inside the
            // answer to it. The quotation is kept beside the text instead,
            // because it is sometimes the only copy of what is being answered.
            Chats.AddIncoming(
                Message.FromBareJid,
                Message.From.ToString(),
                Message.MessageId,
                Message.Text,
                new DateTimeOffset(Message.Timestamp),
                Delayed:    Message.IsDelayed,
                Corrects:   Message.ReplacesId,
                RepliesTo:  Message.RepliesTo?.Id,
                Quote:      Message.Quote,

                // XEP-0066: the sender saying this message is about a file
                // somewhere else. It is what decides whether the archive
                // fetches the address - and the only thing that can decide it
                // for an upload URL whose name says nothing. See MediaLinks.
                Declared:   Message.FileUrl
            );

        }

        #endregion

        #region (private) RoomJoined / RoomChanged / HandleRoomMessage

        /// <summary>
        /// XEP-0045: in a room.
        /// </summary>
        private void RoomJoined(XMPPClient Client, MucRoom Room)
            => Rooms.Joined(Room, Client.CannotEncryptInRoom(Room.Address));

        /// <summary>
        /// Somebody came, went, or was renamed. The whole occupant list is
        /// taken over again - see <see cref="RoomStore.SetOccupants"/>.
        /// </summary>
        private void RoomChanged(XMPPClient Client, MucRoom Room)
            => Rooms.SetOccupants(Room, Client.CannotEncryptInRoom(Room.Address));

        /// <summary>
        /// A line said in a room, encrypted or not.
        /// </summary>
        /// <remarks>
        /// <b>The reflection is dropped here and nowhere else.</b> A service
        /// hands every message to everybody including the sender, so the line
        /// this app wrote a moment ago comes straight back with the same id. It
        /// is already in the store, put there on sending - which it has to be
        /// for an encrypted room, where the reflection cannot be read at all: an
        /// OMEMO element carries no key for the device that made it.
        ///
        /// So one path for both, and the id is what recognises it. A service
        /// that rewrote ids would show every own line twice; none does, and the
        /// nickname check below catches that case anyway.
        /// </remarks>
        private void HandleRoomMessage(XMPPMessage  Message,
                                       Boolean      Encrypted,
                                       Boolean      Private = false)
        {

            var room = Message.FromBareJid;
            var nick = Message.From.Resourcepart;

            // No resource means the room itself said something, which is not a
            // line anybody wrote.
            if (nick is null)
                return;

            if (Rooms.Has(room, Message.MessageId))
            {

                // The reflection carries the one thing the line put in on
                // sending cannot know: the name the room gave it (XEP-0359),
                // which is what an answer and a retraction have to use here.
                if (Message.RetractableId is String named)
                    Rooms.Named(room, Message.MessageId!, nick, named);

                return;

            }

            Rooms.AddIncoming(
                room,
                nick,
                Message.MessageId,
                Message.Text,
                new DateTimeOffset(Message.Timestamp),
                Delayed:    Message.IsDelayed,
                Encrypted:  Encrypted,
                RepliesTo:  Message.RepliesTo?.Id,
                Quote:      Message.Quote,
                Private:    Private,
                Corrects:   Message.ReplacesId,

                // XEP-0424: the name the room gave it, which is not the id on
                // the stanza and is the only one a retraction may use here.
                RetractableId: Message.RetractableId
            );

        }

        #endregion

        #region (private) HandleEncrypted (Message, Omemo)

        /// <summary>
        /// A message that arrived OMEMO-encrypted and has been decrypted
        /// (XEP-0384).
        /// </summary>
        /// <remarks>
        /// <b>The one thing that has to be decided here is which way it went.</b>
        /// An encrypted message reaches this from two places: addressed to this
        /// device, and wrapped in a carbon of another device of our own. In the
        /// second case it may be one the other device <i>sent</i> - OMEMO
        /// encrypts to one's own further devices, which is the whole reason the
        /// carbon can be read at all - and then the sender is this very account.
        /// Filing that as incoming would open a conversation with oneself and
        /// put one's own sentence into it, attributed to a stranger.
        ///
        /// So the sender decides: our own address means it went out, and the
        /// conversation is the one it was addressed to. That sender is not the
        /// one from the stanza but the one out of the encrypted envelope, which
        /// the library compared against it (XEP-0420) - the outer one anybody
        /// can write.
        ///
        /// <b>An answer, a correction and a retraction are what they are here
        /// too.</b> The library reads the reference and the quotation's
        /// marking (XEP-0461), the &lt;replace/&gt; (XEP-0308) and the
        /// &lt;retract/&gt; (XEP-0424) from inside the envelope (XEP-0420) -
        /// and only from there, because the stanza around it is anybody's to
        /// rewrite - and the stamp of a message that was held (XEP-0203) from
        /// outside, where only a server can put it. So an encrypted line is
        /// filed exactly as a plain one: the same routing for a retraction
        /// before anything looks at the body, the same correction in place,
        /// the same time it was written rather than the time it arrived.
        ///
        /// <b>What reaches this method is
        /// <see cref="OmemoIdentityCheck.New"/> or
        /// <see cref="OmemoIdentityCheck.Known"/>, never
        /// <see cref="OmemoIdentityCheck.Changed"/>.</b> A device reporting with
        /// a second key has its message refused - a program cannot tell a new
        /// installation from somebody pushing in between - so there is no line
        /// to mark. That case arrives on an event of its own; see
        /// <see cref="HandleIdentityChanged"/>.
        /// </remarks>
        private void HandleEncrypted(XMPPMessage     Message,
                                     OmemoDecrypted  Omemo)
        {

            if (String.IsNullOrEmpty(Message.Body))
                return;

            // XEP-0424: taken back, encrypted. Before everything else for the
            // reason HandleMessage gives - a retraction carries the fallback
            // sentence as its body, and filed as a line it would stand there
            // as though somebody had typed it.
            if (Message.RetractsId is String taken)
            {

                if (Message.Type is MessageType.GroupChat)
                {
                    if (Message.From.Resourcepart is String who)
                        Rooms.Retract(Message.FromBareJid, who, taken);
                }

                else
                {
                    // Our own other device taking back our line is a carbon
                    // of a retraction that went out; the far end taking back
                    // theirs is one that came in.
                    var (conversation, ours) = EncryptedBelongsTo(Message, Settings?.BareJID);
                    Chats.Retract(conversation, taken, Incoming: !ours);
                }

                return;

            }

            // A room, and it goes the room way. Nothing below applies: there is
            // no carbon of a groupchat message and no "which conversation is
            // this" to work out - the address is the room, and the nickname on
            // it is who spoke.
            if (Message.Type is MessageType.GroupChat)
            {
                HandleRoomMessage(Message, Encrypted: true);
                return;
            }

            var written            = new DateTimeOffset(Message.Timestamp);
            var (chat, outgoing)   = EncryptedBelongsTo(Message, Settings?.BareJID);

            if (outgoing)
            {

                Chats.AddOutgoing(
                    chat,
                    Message.MessageId ?? Guid.NewGuid().ToString("N"),
                    Message.Text,
                    written,
                    Carbon:     true,
                    Identity:   Omemo.IdentityCheck,
                    RepliesTo:  Message.RepliesTo?.Id,
                    Quote:      Message.Quote,
                    Corrects:     Message.ReplacesId,
                    Declared:     Message.FileUrl,
                    LegacyOmemo:  Omemo.IsLegacy
                );

                return;

            }

            // Whoever writes encrypted has a device to write from, whatever
            // was noted about them before.
            ForgetNoOmemo(chat);

            // The declaration is the one from inside the envelope, never one
            // beside it (see XMPPConnection.DecryptedMessage). An aesgcm://
            // address (XEP-0454) would be fetched without it, on its own rule;
            // an https:// one whose name says nothing would not.
            Chats.AddIncoming(
                chat,
                Message.From.ToString(),
                Message.MessageId,
                Message.Text,
                written,
                Delayed:    Message.IsDelayed,
                Corrects:   Message.ReplacesId,
                Identity:     Omemo.IdentityCheck,
                RepliesTo:    Message.RepliesTo?.Id,
                Quote:        Message.Quote,
                Declared:     Message.FileUrl,
                LegacyOmemo:  Omemo.IsLegacy
            );

        }

        #endregion

        #region (private) HandleIdentityChanged(Change)

        /// <summary>
        /// XEP-0384: a device that has written before reports with a different
        /// identity key - and its message was refused.
        /// </summary>
        /// <remarks>
        /// <b>This is what blind trust is paid for with.</b> Reading the first
        /// message from a device without anybody comparing a fingerprint is a
        /// deliberate trade, and what it is traded against is noticing a change
        /// afterwards. Without this the device would simply stop arriving,
        /// which from the outside is what nobody writing looks like.
        ///
        /// A notice and not a line in a conversation, because there is no line:
        /// the message that carried the new key was refused and no text of it
        /// exists on this side. Putting it in a chat would mean inventing one.
        ///
        /// Both fingerprints go into the text. The one on file is the one
        /// somebody may once have read out to the person at the other end, and
        /// without it the reader has nothing to compare against - a notice
        /// naming only the new key says "something changed" and leaves them no
        /// way to find out what.
        ///
        /// <b>Nothing is decided here, and there is nothing to decide with.</b>
        /// This version has no way to accept a new key, and inventing a button
        /// for it would be the worst of both: a decision asked of somebody who
        /// has not been given the means to make it. What it can do is say so,
        /// name the two fingerprints, and point at the one way of settling it
        /// that works - asking the person through some other channel.
        /// </remarks>
        private void HandleIdentityChanged(OmemoIdentityChanged Change)
        {

            logger.LogWarning("OMEMO: {Jid} writes from device {Device} with the key {Offered}, " +
                              "which is not the {Known} on file; the message was refused",
                              Change.Jid, Change.DeviceId, Change.OfferedFingerprint, Change.KnownFingerprint);

            PublishNotice("warning",
                          $"{Change.Jid} wrote from device {Change.DeviceId} with a key this side has not seen " +
                          $"before, and the message was not accepted. On file: {Groups(Change.KnownFingerprint)}. " +
                          $"Offered now: {Groups(Change.OfferedFingerprint)}. Either they set that device up anew, " +
                          "or somebody is writing as them - from here the two look the same, so ask them through " +
                          "another channel.");

        }

        /// <summary>
        /// A fingerprint in groups of eight.
        /// </summary>
        /// <remarks>
        /// Sixty-four characters in one run is not something a human being
        /// compares, and comparing it is the only thing it is for. The same
        /// grouping the settings page uses for this side's own.
        /// </remarks>
        private static String Groups(String Fingerprint)

            => String.Join(' ',
                           Enumerable.Range(0, (Fingerprint.Length + 7) / 8)
                                     .Select(group => Fingerprint.Substring(group * 8,
                                                                            Math.Min(8, Fingerprint.Length - group * 8))));

        #endregion

        #region (private) EncryptedBelongsTo(Message, OwnBareJID)

        /// <summary>
        /// Which conversation a decrypted message belongs in, and whether it
        /// went out rather than came in.
        /// </summary>
        /// <remarks>
        /// Apart because it is the one decision in the encrypted path that can
        /// be got wrong quietly - and the wrong answer is not a missing message
        /// but a conversation with oneself, holding one's own sentences under a
        /// stranger's name.
        /// </remarks>
        /// <param name="Message">The decrypted message, whose sender the library compared against the envelope.</param>
        /// <param name="OwnBareJID">This account, or null when none is configured - then nothing can be ours.</param>
        internal static (JID Chat, Boolean Outgoing) EncryptedBelongsTo(XMPPMessage  Message,
                                                                       JID?         OwnBareJID)

            => OwnBareJID is not null && Message.From.Bare == OwnBareJID

                   // Our own address on the inside of a carbon: another device
                   // of ours wrote this, and the conversation is the one it
                   // wrote to.
                   ? (Message.To.Bare,   true)

                   : (Message.From.Bare, false);

        #endregion

        #region (private) TakeOmemoKeysAsync(Client)

        /// <summary>
        /// XEP-0384: has the keys in hand before the connection is made.
        /// </summary>
        /// <remarks>
        /// What was sent encrypted while this program was not running is
        /// delivered on the first presence, before the connection counts as
        /// connected - and only once. With the keys fetched after that, every
        /// one of those messages was lost.
        ///
        /// Here and not where the client is made: at that point the client
        /// before it may still be running on the same file, and two that each
        /// hold a copy of it write over one another's sessions.
        ///
        /// A file that cannot be read is no reason not to connect.
        /// <see cref="SwitchOmemoOnAsync"/> comes across it again and says so
        /// on the page.
        /// </remarks>
        private async Task TakeOmemoKeysAsync(XMPPClient Client)
        {

            if (OmemoDirectory is null || Client.OmemoEnabled)
                return;

            await switchingOnOmemo.WaitAsync();

            try
            {
                if (ReferenceEquals(Client, this.Client))
                    LoadOmemoKeys(Client);
            }
            catch (Exception e)
            {
                logger.LogError("The OMEMO keys could not be read: {Error}", e.Message);
            }
            finally
            {
                switchingOnOmemo.Release();
            }

        }

        /// <summary>
        /// Reads the keys of this account, once per client. Under the gate.
        /// </summary>
        private void LoadOmemoKeys(XMPPClient Client)
        {

            if (Client.OmemoEnabled)
                return;

            // The directory before the file: OmemoFileStore creates what is
            // missing, but with whatever the umask gives. What lies in there is
            // the identity key and every chain key of every session - on Unix
            // that wants 0700 around it, and this is the call that sets it.
            OwnerOnlyFile.CreateDirectory(OmemoDirectory!);

            var store = new OmemoFileStore(OmemoStorePath(Client.BareJid));

            Client.UseOmemo(store, LegacyOmemo);

            // Keys for the older version are only ever made by a run that spoke
            // it, and such a run has told everybody so.
            if (!LegacyOmemo && store.Legacy.LoadIdentity() is not null)
                inTheOlderList = Client;

            // Blind trust before verification, said out loud although it is the
            // default of the library as well. It decides what happens with a
            // device nobody has compared a fingerprint with, and a security
            // decision that is only a default is one nobody made.
            //
            // For receiving it changes nothing - a message that decrypts is
            // shown whatever one thinks of the device it came from, and the
            // rating travels with the line. It is the switch that decides the
            // sending, and it is set where the decision belongs.
            Client.Omemo!.TrustNewDevicesBlindly = true;

            if (Client.Connection.LegacyOmemo is OmemoManager older)
                older.TrustNewDevicesBlindly = true;

        }

        #endregion

        #region (internal) SwitchOmemoOnAsync(Client)

        /// <summary>
        /// XEP-0384: reads this account's key material off the disk, publishes
        /// the device and its bundle, and from then on encrypted messages can
        /// be read.
        /// </summary>
        /// <remarks>
        /// <b>Reached from every transition into Connected and not from
        /// ConnectAsync</b>, because a connection that only came about at the
        /// third attempt was never in ConnectAsync's successful path. The gate
        /// and <see cref="XMPPClient.OmemoAnnounced"/> make the repetition
        /// harmless: what would otherwise be repeated is the publishing of a
        /// device list, and that is the one operation in OMEMO which hurts
        /// other people's clients when it goes wrong.
        ///
        /// <b>Announced and not merely switched on</b>, and the difference is
        /// the whole point of coming back here. A publication that did not get
        /// through leaves OMEMO on with this device in nobody's list: what is
        /// written from here still goes out encrypted, and everybody who writes
        /// here first writes in the clear, because a contact encrypts to the
        /// devices they can see. Gated on "is OMEMO on" that state lasted the
        /// whole run of the program. Gated on this, the next connection mends
        /// it - and the key material is kept, which is also what keeps a retry
        /// from changing this account's fingerprint; the file is not read a
        /// second time.
        ///
        /// Internal rather than private for the same reason as the sending: the
        /// gate is the whole of what this method decides, and reaching it
        /// through a connection that has to fail and then stop failing would
        /// mean a test about timing instead of a test about the gate.
        ///
        /// <b>Nothing here can fail the connection.</b> A web app that refused
        /// to sign in because a key file is unreadable would have turned an
        /// encryption that was a bonus into a dependency. It says so instead -
        /// in the log and in the corner of the page - and goes on in the clear.
        ///
        /// <b>What this does is visible from outside.</b> A new device appears
        /// in the account's OMEMO device list, and the clients of every contact
        /// start encrypting to it. Which is why it is possible not to: without
        /// a directory to keep the keys in, this returns at once and the
        /// account never learns of this device. See --no-omemo.
        ///
        /// <b>The older version is announced with it, or taken back.</b> It has a
        /// list of its own, and a device that stays in there after a run that
        /// spoke it is one that Conversations goes on encrypting to, and nobody
        /// here can read that. So both the announcing and the taking back are
        /// repeated on the next connection until they got through.
        /// </remarks>
        internal async Task SwitchOmemoOnAsync(XMPPClient Client)
        {

            if (OmemoDirectory is null || EverythingIsAnnounced(Client))
                return;

            await switchingOnOmemo.WaitAsync();

            try
            {

                // Both again, inside the gate: the check above keeps the
                // ordinary case out of the semaphore, this one is the one that
                // holds. And a client replaced while we waited is a client
                // whose keys are no longer this account's.
                if (EverythingIsAnnounced(Client) || !ReferenceEquals(Client, this.Client))
                    return;

                // In hand already, unless reading them failed before the
                // connection was made. The error is then raised here once more,
                // and this time somebody is told.
                LoadOmemoKeys(Client);

                // With the keys in hand the store is not looked at, so none is
                // opened a second time: this only announces.
                if (!await Client.EnableOmemoAsync())
                {

                    logger.LogWarning("OMEMO: the device list or the bundle was not published; " +
                                      "encrypted messages cannot be read");

                    // Not "the server refused it": it may equally have said
                    // nothing, and in that case nothing was published on
                    // purpose - a list built on an answer that never came would
                    // have displaced this account's other devices. See
                    // EnableOmemoAsync.
                    PublishNotice("warning",
                                  "This device could not be announced for encrypted messages: the OMEMO device list " +
                                  "was not published. Whatever is sent encrypted will not be readable here.");

                    return;

                }

                logger.LogInformation("OMEMO: device {Device} announced, fingerprint {Fingerprint}",
                                      Client.Omemo!.Identity.DeviceId,
                                      Client.Omemo.Fingerprint);

                if (LegacyOmemo && !Client.Connection.LegacyOmemoAnnounced)
                {

                    logger.LogWarning("OMEMO: the device was not announced in the older version");

                    PublishNotice("warning",
                                  "This device could not be announced for the older OMEMO. Contacts whose app speaks " +
                                  "nothing else cannot write to it encrypted until the next connection tries again.");

                }

                else if (ReferenceEquals(inTheOlderList, Client))
                {

                    if (await Client.Connection.WithdrawLegacyOmemoDeviceAsync())
                    {
                        inTheOlderList = null;
                        logger.LogInformation("OMEMO: the older version is off, and this device no longer stands in its list");
                    }
                    else
                        logger.LogWarning("OMEMO: the older version is off, and this device could not be taken out of its " +
                                          "list; the next connection tries again");

                }

                // So that the page learns the fingerprint without a reload.
                PublishConnection(Client.State, Client.State);

            }
            catch (Exception e)
            {

                logger.LogError("OMEMO could not be switched on: {Error}", e.Message);

                PublishNotice("warning",
                              $"Encrypted messages cannot be read: {e.Message}");

            }
            finally
            {
                switchingOnOmemo.Release();
            }

        }

        #endregion

        #region (private) EverythingIsAnnounced(Client)

        /// <summary>
        /// Whether this device stands in every list it belongs in, and in none it
        /// does not.
        /// </summary>
        private Boolean EverythingIsAnnounced(XMPPClient Client)

            => Client.OmemoAnnounced &&
               (LegacyOmemo
                    ? Client.Connection.LegacyOmemoAnnounced
                    : !ReferenceEquals(inTheOlderList, Client));

        #endregion

        #region (private) OmemoStorePath  (BareJID)

        /// <summary>
        /// Where one account's OMEMO keys and sessions live.
        /// </summary>
        /// <remarks>
        /// One file per account, named after it, because the account page can
        /// change the account while the program runs - and a device identity is
        /// the identity <i>of an account</i>. One file for both would hand the
        /// second account the first one's sessions, which decrypt nothing and
        /// would then be published as its own.
        ///
        /// Through SafeName like every other JID that becomes a path: the
        /// account comes out of a file somebody typed into.
        /// </remarks>
        private String OmemoStorePath(JID BareJID)

            => Path.Combine(OmemoDirectory ?? PrivatePaths.Directory(),
                            ChatArchivePaths.SafeName(BareJID.Bare.ToString()) + ".json");

        #endregion

        #region (private) HandleRawXml    (Raw)

        /// <summary>
        /// One frame off the wire, for the debug view.
        /// </summary>
        /// <remarks>
        /// <b>This is on the receive loop</b>, so it does what the other
        /// handlers do and nothing more: the trace takes a lock for the length
        /// of an enqueue, and publishing is the same fire-and-forget as
        /// everywhere else.
        ///
        /// <b>Kept always, published only while recording.</b> The event stream
        /// caches its last two hundred events for a browser that comes back
        /// after a hiccup, and a keepalive or a presence is not what it missed:
        /// with every stanza in there the messages would be gone from it within
        /// minutes.
        /// </remarks>
        private void HandleRawXml(String Raw)
        {

            var stanza = Trace.Record(Raw);

            if (Trace.Recording)
                Publish("stanza", Chats.Sequence, new JObject(new JProperty("stanza", stanza.ToJSON())));

        }

        #endregion

        #region (private) ApplyPlaintextChats(Account)

        /// <summary>
        /// Puts the stored "write this one in the clear" switches into the chat
        /// store for the account now in use.
        /// </summary>
        /// <remarks>
        /// <b>Cleared first.</b> The switches belong to an account, and the one
        /// leaving takes its own with it - carrying them over would silently
        /// turn encryption off for a contact of the new account who happens to
        /// share an address with a contact of the old one.
        /// </remarks>
        private void ApplyPlaintextChats(JID? Account)
        {

            if (PlaintextChats is null)
                return;

            foreach (var chat in Chats.PlaintextConversations())
                Chats.SetEncryption(chat, true);

            foreach (var chat in Chats.NoOmemoConversations())
                Chats.SetNoOmemoThere(chat, false);

            // JID is a struct, so the null check does not narrow it - Value is
            // what the account actually is.
            if (Account is not JID account)
                return;

            foreach (var chat in PlaintextChats.Chats(account))
                Chats.SetEncryption(chat, false);

            // And what was found out about them, which is the account's in
            // the same way: the contact of one is not the contact of another.
            foreach (var chat in NoOmemoChats?.Chats(account) ?? [])
                Chats.SetNoOmemoThere(chat, true);

        }

        #endregion

        #region (internal) HowToSend(CanEncrypt, TurnedOff, WasEncryptedBefore)

        /// <summary>
        /// What a message to one conversation travels as.
        /// </summary>
        public enum Delivery
        {

            /// <summary>OMEMO (XEP-0384).</summary>
            Encrypted,

            /// <summary>In the clear, and the line will say so.</summary>
            Plain,

            /// <summary>Not at all - see <see cref="HowToSend"/>.</summary>
            Refused

        }

        /// <summary>
        /// The whole sending policy, in one expression.
        /// </summary>
        /// <remarks>
        /// <b>Automatic, with one thing it will not do.</b> Encrypt when the far
        /// end can read it, otherwise write in the clear and let the line say so
        /// - a lock per message rather than per conversation, because this
        /// program does both and a lock on the conversation would be wrong for
        /// half the lines in it.
        ///
        /// The exception is the case that matters: a conversation that <i>has</i>
        /// been encrypted and suddenly cannot be. Falling back there would hand
        /// whoever took the recipient's device list out of the way exactly what
        /// they were after, and it would look to the writer like an ordinary
        /// message. So it refuses instead, and says why.
        ///
        /// <b>And the same thing one conversation earlier.</b> That refusal
        /// wanted an encrypted line in the conversation already, which left the
        /// first line of every conversation open: nothing had been encrypted
        /// yet, so nothing was being given up, so in the clear it went. But the
        /// device list is fetched by the encrypting itself, and a fetch nobody
        /// answers is indistinguishable from a contact who does no OMEMO unless
        /// somebody keeps the two apart - so whoever could delay one stanza had
        /// the first message of every new conversation in the clear, which is
        /// where the ones worth reading are. That is what the fourth answer is
        /// for: fall back where the far end said they cannot read encryption,
        /// refuse where nobody said anything. <see cref="OmemoSent.NoOmemoThere"/>
        /// is what it is asked with.
        ///
        /// <b>Off outranks all of it</b>, including the refusal. There are
        /// clients whose OMEMO is broken in ways no correctness on this side
        /// repairs, and the answer to those is a switch rather than a contact
        /// who cannot be written to. Somebody who turns it off has been told
        /// what they are turning off.
        ///
        /// This is asked twice for one message, which is why it is a function
        /// and not a branch: once before sending, with what the client can do,
        /// and again if the encrypted message turns out to have reached nobody -
        /// then with <paramref name="CanEncrypt"/> false, because that is what
        /// it has just been shown to be.
        /// </remarks>
        /// <param name="CanEncrypt">Whether OMEMO is on and the far end reachable by it.</param>
        /// <param name="TurnedOff">Whether somebody turned encryption off for this conversation.</param>
        /// <param name="WasEncryptedBefore">Whether anything in this conversation ever travelled encrypted.</param>
        /// <param name="PlainWouldBeADowngrade">
        /// Whether sending this in the clear instead would be giving something
        /// up. True where the encryption reached nobody and the far end was not
        /// shown to be unable to read it; false where there is nothing to give
        /// up - their server answered that they publish no OMEMO device, or
        /// this client has no OMEMO of its own and nothing was ever attempted.
        ///
        /// The default is false, which is what the first of the two questions
        /// wants: before sending, nothing has been attempted and there is
        /// nothing to give up yet.
        /// </param>
        internal static Delivery HowToSend(Boolean  CanEncrypt,
                                           Boolean  TurnedOff,
                                           Boolean  WasEncryptedBefore,
                                           Boolean  PlainWouldBeADowngrade = false)

            => TurnedOff                ? Delivery.Plain
             : CanEncrypt               ? Delivery.Encrypted
             : WasEncryptedBefore       ? Delivery.Refused
             : PlainWouldBeADowngrade   ? Delivery.Refused
             :                            Delivery.Plain;

        #endregion

        #region (private) HandleCarbon    (Carbon)

        /// <summary>
        /// The same conversation seen from another device of our own: it goes
        /// into the same chat, under the far end, whichever way it went.
        /// </summary>
        private void HandleCarbon(CarbonMessage Carbon)
        {

            if (String.IsNullOrEmpty(Carbon.Body))
                return;

            NoteSeen(Carbon.OriginalFrom, Carbon.MessageId);

            // XEP-0424, seen from another device of ours: either it took back
            // a line of ours, or it received the far end taking back one of
            // theirs. Before the line is filed, for the reason HandleMessage
            // gives - the body is only the fallback sentence.
            if (Carbon.RetractsId is String taken)
            {

                if (Carbon.IsSent)
                    Chats.Retract(Carbon.OriginalTo.Bare,   taken, Incoming: false);
                else
                    Chats.Retract(Carbon.OriginalFrom.Bare, taken, Incoming: true);

                return;

            }

            // XEP-0461: Text and not Body, for the reason HandleMessage gives -
            // an answer written on another device of ours carries its
            // quotation like any other, and it belongs beside the text and not
            // in it.
            //
            // XEP-0066 on both branches: a file shared from another device of
            // ours and one received by it are a file shared and a file
            // received. Without the declaration the copy that lies beside this
            // conversation would depend on which device one happened to be
            // reading it on.
            if (Carbon.IsSent)
                Chats.AddOutgoing(
                    Carbon.OriginalTo.Bare,
                    Carbon.MessageId ?? Guid.NewGuid().ToString("N"),
                    Carbon.Text ?? Carbon.Body,
                    new DateTimeOffset(Carbon.ReceivedAt),
                    Carbon:     true,
                    RepliesTo:  Carbon.RepliesTo?.Id,
                    Quote:      Carbon.Quote,
                    Corrects:   Carbon.ReplacesId,
                    Declared:   Carbon.FileUrl
                );

            else
                Chats.AddIncoming(
                    Carbon.OriginalFrom.Bare,
                    Carbon.OriginalFrom.ToString(),
                    Carbon.MessageId,
                    Carbon.Text ?? Carbon.Body,
                    new DateTimeOffset(Carbon.ReceivedAt),
                    Carbon:     true,
                    Corrects:   Carbon.ReplacesId,
                    RepliesTo:  Carbon.RepliesTo?.Id,
                    Quote:      Carbon.Quote,
                    Declared:   Carbon.FileUrl
                );

        }

        #endregion

        #region (private) HandleChatState (From, State)

        private void HandleChatState(JID From, ChatState State)

            => Chats.SetPeerChatState(From.Bare,
                                      State == ChatState.Active ? null : State);

        #endregion

        #region (private) HandleChatMarker(Marker)

        private void HandleChatMarker(ChatMarker Marker)
        {

            if (!JID.TryParse(Marker.From, out var from))
                return;

            switch (Marker.Type)
            {

                case ChatMarkerType.Received:
                    Chats.MarkDelivered(from.Bare, Marker.MessageId);
                    break;

                case ChatMarkerType.Displayed:
                case ChatMarkerType.Acknowledged:
                    Chats.MarkDisplayed(from.Bare, Marker.MessageId);
                    break;

            }

        }

        #endregion

        #region (private) HandleReceipt   (From, MessageId)

        private void HandleReceipt(JID From, String MessageId)
            => Chats.MarkDelivered(From.Bare, MessageId);

        #endregion

        #region (private) HandleAvatarChangedAsync(Client, Jid, Infos, CancellationToken) / RestoreAvatar(Jid)

        /// <summary>
        /// XEP-0084: somebody's picture changed, was taken down, or is simply
        /// being announced again because they came online.
        /// </summary>
        /// <remarks>
        /// <b>This is the one place in this program where somebody else's
        /// announcement causes a request</b>, so it is worth saying exactly what
        /// that hands them and why it is still the right thing.
        ///
        /// The console does the opposite: it shows a note and fetches nothing,
        /// because a terminal cannot draw a face anyway, so the fetch would buy
        /// nothing at all. A page can draw one, and a conversation list without
        /// faces is the feature not being there.
        ///
        /// What a contact gets by announcing, then: one IQ round trip through
        /// our own server to their own PEP node - not an address they chose, so
        /// none of <see cref="MediaStore"/>'s problem - and at most
        /// <see cref="AvatarStore.MaxBytes"/> written to this disk, bounded
        /// again by <see cref="AvatarStore.MaxTotalBytes"/> across all of them.
        /// Three things keep that small:
        ///
        ///   - <b>only contacts.</b> <see cref="ChatStore.SetAvatar"/> refuses a
        ///     JID that has no conversation, and every contact has one; a
        ///     stranger's announcement therefore ends here having cost a
        ///     dictionary lookup;
        ///
        ///   - <b>only what will be shown.</b> <see cref="AvatarStore.Acceptable"/>
        ///     is asked <i>before</i> the round trip, so a picture that is too
        ///     large, of a type this does not serve, or offered only over HTTP
        ///     costs nothing;
        ///
        ///   - <b>only what is not already here.</b> The id is the hash of the
        ///     bytes, so the usual case - a contact coming online and announcing
        ///     the picture this client has had for a month - is a lookup and a
        ///     return.
        /// </remarks>
        private async Task HandleAvatarChangedAsync(XMPPClient                 Client,
                                                    JID                        Jid,
                                                    IReadOnlyList<AvatarInfo>  Infos,
                                                    CancellationToken          CancellationToken)
        {

            if (Avatars is null || Jid.Bare == Client.BareJid)
                return;

            // An empty list is the removal (XEP-0084, section 4) and is the
            // reason the library distinguishes it from an announcement it could
            // not read: a node left alone goes on announcing the old picture,
            // so taking one down has to arrive as something.
            if (Infos.Count == 0)
            {
                Avatars.Forget(Jid.Bare);
                Chats.SetAvatar(Jid.Bare, null);
                return;
            }

            var wanted = Infos.FirstOrDefault(AvatarStore.Acceptable);

            if (wanted is null)
            {
                logger.LogDebug("XEP-0084: nothing usable in what {Jid} announced ({Infos})",
                                Jid, String.Join(", ", Infos));
                return;
            }

            // Already on the disk - which is the common case and the whole
            // point of publishing the id rather than the picture.
            if (Avatars.Has(wanted.Id))
            {
                Avatars.Remember(Jid.Bare, wanted.Id);
                Chats.SetAvatar(Jid.Bare, wanted.Id);
                return;
            }

            // And only now, and only for a contact, a round trip. Asked of the
            // roster rather than of the chat store, because this is the question
            // being asked - "do we know this person" - and not a side effect of
            // one that happens to answer it.
            if (Client.Roster.GetItem(Jid.Bare) is null)
            {
                logger.LogDebug("XEP-0084: {Jid} announced a picture and is not a contact; not fetched", Jid);
                return;
            }

            try
            {

                var avatar = await Client.FetchAvatarAsync(Jid.Bare, wanted, CancellationToken);

                if (avatar is null)
                {
                    logger.LogDebug("XEP-0084: the picture {Id} of {Jid} could not be fetched, or was " +
                                    "not the one announced", wanted.Id, Jid);
                    return;
                }

                var (id, problem) = await Avatars.StoreAsync(Jid.Bare, avatar.Info, avatar.Data, CancellationToken);

                if (id is null)
                {
                    logger.LogDebug("XEP-0084: the picture of {Jid} was not kept: {Problem}", Jid, problem);
                    return;
                }

                Chats.SetAvatar(Jid.Bare, id);

            }
            catch (Exception e)
            {
                // A face that could not be fetched is a missing face, which is
                // what the list shows for everybody who never published one.
                logger.LogDebug("XEP-0084: fetching the picture of {Jid} failed: {Error}", Jid, e.Message);
            }

        }

        /// <summary>
        /// Puts the face this client already has back on a contact.
        /// </summary>
        /// <remarks>
        /// Called as the roster arrives, and it is what makes the list look
        /// right at a start rather than one announcement later. An announcement
        /// comes when a contact is online and something happens; without this,
        /// somebody who signs in before their contacts do would see a list of
        /// blanks fill in over the following minutes, having had every one of
        /// those pictures on the disk the whole time.
        /// </remarks>
        private void RestoreAvatar(JID Jid)
        {

            var id = Avatars?.IdOf(Jid.Bare);

            if (id is not null)
                Chats.SetAvatar(Jid.Bare, id);

        }

        #endregion

        #region (private) HandlePresence  (Client, From)

        /// <summary>
        /// The event itself carries only the type; the show and the status
        /// text are in the roster, which the connection updated before this
        /// runs.
        /// </summary>
        private void HandlePresence(XMPPClient Client, JID From)
        {

            var bare = From.Bare;

            if (bare == Client.BareJid)
                return;

            var item = Client.Roster.GetItem(bare);

            Chats.SetPresence(
                bare,
                item?.Presence       ?? PresenceState.Offline,
                item?.PresenceStatus
            );

        }

        #endregion

        #region (private) HandleState     (Client, Old, New)

        private void HandleState(XMPPClient Client, ConnectionState Old, ConnectionState New)
        {

            if (New == ConnectionState.Connected)
            {

                ConnectedAt          = DateTimeOffset.UtcNow;
                LastConnectionError  = null;
                lastErrorWhileDown   = null;
                failedConnects       = 0;

                // Whatever the roster holds at this point goes into the list;
                // whatever arrives later comes through the roster events.
                foreach (var item in Client.Roster.Items)
                {
                    Chats.SetContact (item.BareJid, item.Name, item.Subscription);
                    Chats.SetPresence(item.BareJid, item.Presence, item.PresenceStatus);
                }

                foreach (var pending in Client.PendingSubscriptions)
                    Chats.SetPendingRequest(pending.Bare, true);

                // XEP-0313: what the server kept while this app was not
                // running, or was running somewhere else. Not awaited - the
                // connection is up and usable either way, and an archive that
                // takes its time must not hold up the first message.
                _ = FillFromArchiveAsync(Client);

                // XEP-0045: and the rooms. Not awaited either, and here it
                // could not be: a room answers through the very connection
                // whose state change this is.
                _ = RejoinRoomsAsync(Client);

                // Not awaited, and it must not be: this runs inside the
                // connection's own state change, and switching OMEMO on is two
                // round trips to the server. Whatever goes wrong in there is
                // handled in there - the connection is up either way.
                _ = SwitchOmemoOnAsync(Client);

            }

            else if (New == ConnectionState.Disconnected)
            {

                ConnectedAt = null;

                // Nobody is online as far as this side can tell any more.
                foreach (var item in Client.Roster.Items)
                    Chats.SetPresence(item.BareJid, PresenceState.Offline, null);

                // Nor is this side in any room. Left standing as they were they
                // would invite somebody to type into them.
                Rooms.Interrupted();

            }

            PublishConnection(Old, New);

        }

        #endregion


        #region (private) PublishConnection(Old, New) / PublishNotice(Level, Text)

        private void PublishConnection(ConnectionState  Old,
                                       ConnectionState  New)

            => Publish("connection",
                       Chats.Sequence,
                       new JObject(
                           new JProperty("previous",    Old.ToString().ToLowerInvariant()),
                           new JProperty("connection",  ConnectionJSON(New)),
                           new JProperty("account",     AccountJSON())
                       ));


        private void PublishNotice(String  Level,
                                   String  Text)

            => Publish("notice",
                       Chats.Sequence,
                       new JObject(
                           new JProperty("level",      Level),
                           new JProperty("text",       Text),
                           new JProperty("timestamp",  DateTimeOffset.UtcNow.ToString("o"))
                       ));

        #endregion

        #region (private) ConnectionJSON(State = null)

        /// <summary>
        /// The connection as the browser shows it in the corner. Without an
        /// account it is "unconfigured", which is how the page knows to open
        /// the account page instead of the chat.
        /// </summary>
        private JObject ConnectionJSON(ConnectionState? State = null)
        {

            var client = Client;

            if (client is null)
                return new JObject(
                           new JProperty("state",  "unconfigured"),
                           new JProperty("error",  LastConnectionError)
                       );

            var state = State ?? client.State;

            return new JObject(
                       new JProperty("state",             state.ToString().ToLowerInvariant()),
                       new JProperty("jid",               client.BareJid.ToString()),
                       new JProperty("fullJid",           state == ConnectionState.Connected ? client.FullJid.ToString() : null),
                       new JProperty("websocket",         WebSocketURI(client)),
                       new JProperty("carbons",           client.CarbonsEnabled),
                       new JProperty("streamManagement",  client.StreamManagement?.IsEnabled == true),
                       new JProperty("omemo",             OmemoJSON(client)),
                       new JProperty("connectedAt",       ConnectedAt?.ToString("o")),
                       new JProperty("error",             LastConnectionError),
                       new JProperty("nextAttemptAt",     state == ConnectionState.Disconnected ? NextAttemptAt?.ToString("o") : null)
                   );

        }

        private static String? WebSocketURI(XMPPClient Client)
        {
            try
            {
                return Client.WebSocketUri.ToString();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// XEP-0384: what this side can and cannot do with encryption.
        /// </summary>
        /// <remarks>
        /// Reading and writing are named separately because they are different
        /// capabilities: one can encrypt before anybody has heard of this device,
        /// and nobody writes to it encrypted until they have. What this cannot say is whether a
        /// <i>particular</i> message will be encrypted - that depends on the
        /// devices of the far end and on the switch for that conversation, and
        /// it is answered per line rather than guessed at here.
        /// </remarks>
        private JObject OmemoJSON(XMPPClient Client)

            => new (
                   new JProperty("configured",   OmemoDirectory is not null),

                   // Announced, because that is what the page says about it: the
                   // keys are in hand before anybody has heard of this device.
                   new JProperty("receiving",    Client.OmemoAnnounced),

                   new JProperty("sending",      Client.OmemoEnabled),

                   // The older version, for contacts whose app speaks nothing else.
                   new JProperty("legacy",           LegacyOmemo),
                   new JProperty("legacyReceiving",  Client.Connection.LegacyOmemoAnnounced),
                   new JProperty("deviceId",     Client.Omemo?.Identity.DeviceId),
                   new JProperty("fingerprint",  Client.Omemo?.Fingerprint)
               );

        #endregion

        #region (private) AccountJSON()

        /// <summary>
        /// The account settings without the password, or null when none is
        /// configured yet. <see cref="AccountResponseJSON"/> in XMPPWebAPI.cs
        /// wraps it with the connection for the account routes.
        /// </summary>
        /// <remarks>
        /// The picture is added here rather than inside
        /// <see cref="AccountSettings"/>, because it is not a setting: it is not
        /// written into the account file, it does not survive being pointed at a
        /// different server, and it is not ours to keep - it is what this
        /// account last published, which the server holds.
        /// </remarks>
        private JObject? AccountJSON()
        {

            var json = Settings?.ToJSON(IncludePassword: false);

            if (json is not null && Settings is not null)
                json.Add(new JProperty("avatar", Avatars?.IdOf(Settings.BareJID)));

            return json;

        }

        #endregion

    }

}
