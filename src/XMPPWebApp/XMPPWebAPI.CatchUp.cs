/*
 * Copyright (c) 2010-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using org.GraphDefined.Vanaheimr.Ratatoskr;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Chats;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Rooms;

#endregion

namespace org.GraphDefined.Vanaheimr.XMPPWebApp
{

    /// <summary>
    /// What happens once a connection is up again: taking in what was said in
    /// the meantime, and going back into the rooms.
    /// </summary>
    public sealed partial class XMPPWebAPI
    {

        #region Data

        /// <summary>
        /// How much of the server's archive is taken in the first time, when
        /// nothing says where to go on from.
        /// </summary>
        /// <remarks>
        /// A page and not everything there is: this is not meant to become a
        /// second copy of the whole history. From then on the position is
        /// known, and everything after it is taken in however much it is.
        /// </remarks>
        private const Int32 ArchiveBackfill     = 50;

        /// <summary>
        /// How much is asked for at a time from then on.
        /// </summary>
        private const Int32 ArchivePageSize     = 100;

        /// <summary>
        /// How many messages that arrived live are remembered - see
        /// <see cref="NoteSeen"/>.
        /// </summary>
        private const Int32 MaxSeen             = 5000;

        /// <summary>
        /// How often a room that does not let us back in is tried again.
        /// </summary>
        private const Int32 MaxRejoinAttempts   = 6;

        /// <summary>
        /// How long to wait in between.
        /// </summary>
        internal TimeSpan RejoinDelay           { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// How long an encrypted message may still arrive the ordinary way
        /// before it is reported as unreadable.
        /// </summary>
        internal TimeSpan UnreadablePatience    { get; set; } = TimeSpan.FromSeconds(5);

        private readonly SemaphoreSlim                            fillingFromArchive   = new(1, 1);

        /// <summary>
        /// Where the server's archive was read up to, for a process that keeps
        /// no archive of its own to write it down in.
        /// </summary>
        private readonly Dictionary<JID, ServerArchivePosition>   positions            = [];

        private readonly HashSet<(JID From, String Id)>           seen                 = [];
        private readonly Queue<(JID From, String Id)>             seenInOrder          = [];

        /// <summary>
        /// The time of the newest line that was read back from disk.
        /// </summary>
        private          DateTimeOffset                           newestLoaded         = DateTimeOffset.MinValue;

        private          Int32                                    rejoinRound;
        private          String?                                  lastErrorWhileDown;

        #endregion

        #region Properties

        /// <summary>
        /// The rooms to go back into.
        /// </summary>
        public JoinedRooms  JoinedRooms    { get; }

        #endregion


        #region (private) NoteSeen(From, MessageId) / HasSeen(...)

        /// <summary>
        /// Remembers that a message arrived the ordinary way.
        /// </summary>
        /// <remarks>
        /// The archive is read on from where the last reading ended, and what
        /// arrived live in between is in it as well. An ordinary line is
        /// recognised by its id; a correction is not, because it left no line
        /// of its own - and applied a second time it would put an older text
        /// over a newer one.
        /// </remarks>
        private void NoteSeen(JID From, String? MessageId)
        {

            if (MessageId is null)
                return;

            lock (seen)
            {

                if (!seen.Add((From.Bare, MessageId)))
                    return;

                seenInOrder.Enqueue((From.Bare, MessageId));

                if (seenInOrder.Count > MaxSeen)
                    seen.Remove(seenInOrder.Dequeue());

            }

        }

        private Boolean HasSeen(JID From, String MessageId)
        {
            lock (seen)
                return seen.Contains((From.Bare, MessageId));
        }

        #endregion

        #region (private) FillFromArchiveAsync (Client)

        /// <summary>
        /// XEP-0313: takes what the server kept into the conversations.
        /// </summary>
        /// <remarks>
        /// What was said to this account on another device, or while this
        /// program was not running, is in the server's archive and nowhere
        /// else. It is read <b>on from where the last reading ended</b> and
        /// until the archive says there is no more: taking the newest page and
        /// stopping there left a hole as soon as more than a page was missed,
        /// and nothing on the page said so.
        ///
        /// The position is written down after the messages of a page, never
        /// before: a reading that is cut short is taken up again, and a line
        /// taken in twice is recognised by its id.
        ///
        /// What comes in this way does not count as unread. Messages somebody
        /// read on another device must not arrive here as new ones.
        ///
        /// <b>What the server keeps is the server's decision.</b> Prosody by
        /// default keeps only what was exchanged with somebody in the roster,
        /// and a server may keep nothing at all. An empty answer is therefore
        /// not a fault, and neither is a refusal - both leave what is on disk
        /// as the whole of it.
        /// </remarks>
        private async Task FillFromArchiveAsync(XMPPClient Client)
        {

            await fillingFromArchive.WaitAsync();

            try
            {

                if (!Mine(Client))
                    return;

                var account     = Client.BareJid;
                var position    = ArchivePositionOf(account);
                var added       = new HashSet<(JID, String)>();
                var unreadable  = new List<(JID Chat, String Id)>();

                var page        = position is null
                                      ? await Client.QueryArchiveAsync(max: ArchiveBackfill, before: "")
                                      : await NextPageAsync(Client, position);

                while (page is not null)
                {

                    foreach (var entry in page.Messages)
                    {

                        if (!Mine(Client))
                            return;

                        TakeFromArchive(account, entry, added, unreadable);

                    }

                    var last  = page.Last ?? page.Messages.LastOrDefault()?.ArchiveId;

                    var next  = new ServerArchivePosition(
                                    last ?? position?.Id,

                                    // An archive that is still empty has no
                                    // position, only a moment. Set back a
                                    // little, because two clocks are never the
                                    // same.
                                    page.Messages.LastOrDefault()?.Timestamp
                                        ?? position?.Timestamp
                                        ?? DateTimeOffset.UtcNow.AddHours(-1)
                                );

                    if (next != position)
                        await SaveArchivePositionAsync(account, next);

                    if (position is null || page.Complete || last is null || last == position.Id)
                        break;

                    position  = next;
                    page      = await NextPageAsync(Client, position);

                }

                if (added.Count > 0)
                    logger.LogInformation("{Count} message(s) were taken in from the archive of the server", added.Count);

                if (unreadable.Count > 0)
                    _ = ReportUnreadableAsync(Client, unreadable);

            }
            catch (Exception e)
            {
                // An archive that will not answer is not a reason to lose the
                // connection: what is on disk stays the whole of it.
                logger.LogWarning("The archive could not be read: {Error}", e.Message);
            }
            finally
            {
                fillingFromArchive.Release();
            }

        }

        /// <summary>
        /// What the archive holds after a position.
        /// </summary>
        /// <remarks>
        /// An archive that has thrown away the message it is asked to go on
        /// from refuses the question (XEP-0059, section 2.6). The time that
        /// message was from leads to the same place.
        /// </remarks>
        private static async Task<ArchivePage?> NextPageAsync(XMPPClient             Client,
                                                              ServerArchivePosition  Position)
        {

            if (Position.Id is not null &&
                await Client.QueryArchiveAsync(max: ArchivePageSize, after: Position.Id) is ArchivePage page)
            {
                return page;
            }

            return await Client.QueryArchiveAsync(max: ArchivePageSize, start: Position.Timestamp);

        }

        private ServerArchivePosition? ArchivePositionOf(JID Account)

            => Archive is not null
                   ? Archive.ServerPositionOf(Account)
                   : positions.GetValueOrDefault(Account);

        private async Task SaveArchivePositionAsync(JID                    Account,
                                                    ServerArchivePosition  Position)
        {

            if (Archive is null)
            {
                positions[Account] = Position;
                return;
            }

            await Archive.FlushAsync();
            Archive.SaveServerPosition(Account, Position);

        }

        #endregion

        #region (private) TakeFromArchive (Account, Entry, Added, Unreadable)

        /// <summary>
        /// Files one message out of the server's archive - by the same rules as
        /// one that arrives (see <see cref="HandleMessage"/>).
        /// </summary>
        private void TakeFromArchive(JID                           Account,
                                     ArchivedMessage               Entry,
                                     HashSet<(JID, String)>        Added,
                                     List<(JID Chat, String Id)>   Unreadable)
        {

            var message   = Entry.Message;

            if (message.Type is MessageType.GroupChat or MessageType.Error)
                return;

            // An archive holds both directions, and which one this is decides
            // where it belongs: the conversation is always the *other* end,
            // whoever did the talking.
            var outgoing  = message.From.Bare == Account;
            var chat      = outgoing ? message.To.Bare : message.From.Bare;
            var id        = message.MessageId ?? Entry.ArchiveId;

            // XEP-0045, section 7.5: a private word in a room belongs to the
            // room and never opens a conversation. The list of rooms is asked
            // as well as the library, which knows only the ones it is standing
            // in - and right after connecting that is none.
            if (message.IsRoomPrivate || JoinedRooms.Contains(Account, chat))
                return;

            // Its text is not what was said, only a sentence saying that it
            // cannot be read.
            if (Entry.Encrypted)
            {

                if (!outgoing &&
                    Entry.Timestamp > newestLoaded &&
                    !HasSeen(message.From, id) &&
                    !IsKnownLine(chat, id, Entry.Timestamp))
                {
                    Unreadable.Add((chat, id));
                }

                return;

            }

            // XEP-0424, before the text is looked at: it is only the sentence
            // for clients that cannot do this.
            if (message.RetractsId is String taken)
            {

                if (Chats.Find(chat, taken) is { Retracted: false })
                    Chats.Retract(chat, taken, Incoming: !outgoing);

                return;

            }

            if (String.IsNullOrEmpty(message.Text))
                return;

            // XEP-0308. One that has been applied already is not applied
            // again: a later one may have followed it. That is so when it
            // arrived live in this process - or, by its time, in an earlier
            // one, unless the line it corrects has only just come in.
            if (message.ReplacesId is String corrects &&
                Chats.Find(chat, corrects) is ChatMessage line &&
                (line.Retracted ||
                 line.Body == message.Text ||
                 HasSeen(message.From, id) ||
                 (Entry.Timestamp <= newestLoaded && !Added.Contains((chat, corrects)))))
            {
                return;
            }

            if (IsKnownLine(chat, id, Entry.Timestamp))
                return;

            Added.Add((chat, id));

            if (outgoing)
                Chats.AddOutgoing(
                    chat,
                    id,
                    message.Text,
                    Entry.Timestamp,
                    RepliesTo:  message.RepliesTo?.Id,
                    Quote:      message.Quote,
                    Corrects:   message.ReplacesId,

                    // XEP-0066, out of the archived stanza: a file shared a
                    // year ago is still a file.
                    Declared:   message.FileUrl
                );

            else
                Chats.AddIncoming(
                    chat,
                    message.From.ToString(),
                    id,
                    message.Text,
                    Entry.Timestamp,
                    Corrects:   message.ReplacesId,
                    RepliesTo:  message.RepliesTo?.Id,
                    Quote:      message.Quote,
                    Archived:   true,
                    Declared:   message.FileUrl
                );

        }

        /// <summary>
        /// Whether a line is here already - on disk, when it is older than what
        /// is held in memory.
        /// </summary>
        /// <remarks>
        /// Taking it in again would write it a second time as it once was, over
        /// what has become of it since.
        /// </remarks>
        private Boolean IsKnownLine(JID Chat, String Id, DateTimeOffset When)

            => Chats.Find(Chat, Id) is not null ||
               (Chats.MayHaveDropped(Chat, When) &&
                Archive?.Find(Chat, Id) is not null);

        #endregion

        #region (private) ReportUnreadableAsync (Client, Messages)

        /// <summary>
        /// Says that there are encrypted messages this device could not read.
        /// </summary>
        /// <remarks>
        /// Nothing out of an archive is decrypted here, and mostly nothing has
        /// to be: what was sent encrypted while this program was away is
        /// usually delivered as well, and read then. Hence the wait. What is
        /// left after it was said to somebody who would never have known.
        /// </remarks>
        private async Task ReportUnreadableAsync(XMPPClient                    Client,
                                                 IReadOnlyList<(JID Chat, String Id)>  Messages)
        {

            await Task.Delay(UnreadablePatience);

            if (!Mine(Client))
                return;

            foreach (var chat in Messages.Where  (message => !HasSeen(message.Chat, message.Id)).
                                          GroupBy(message => message.Chat))
            {

                var count = chat.Count();

                PublishNotice("warning",
                              (count == 1
                                   ? $"An encrypted message from {chat.Key} is"
                                   : $"{count} encrypted messages from {chat.Key} are") +
                              " in the archive of the server and could not be read here. Another device " +
                              "of yours may show them; otherwise they have to be sent again.");

            }

        }

        #endregion


        #region (private) RejoinRoomsAsync (Client, Delay = null)

        /// <summary>
        /// XEP-0045: goes back into the rooms nobody has left.
        /// </summary>
        /// <remarks>
        /// After a stream that was resumed (XEP-0198) we never were outside, and
        /// the list only takes over what the library knows. After a new session
        /// every room has to be entered again.
        ///
        /// One round at a time: a connection that is lost again starts the next
        /// one, and what is left of this one has nothing more to say.
        /// </remarks>
        private async Task RejoinRoomsAsync(XMPPClient  Client,
                                            TimeSpan?   Delay   = null)
        {

            var round = Interlocked.Increment(ref rejoinRound);

            try
            {

                if (Delay.HasValue)
                    await Task.Delay(Delay.Value);

                await Task.WhenAll(
                          JoinedRooms.Of(Client.BareJid).
                                      Select(room => RejoinRoomAsync(Client, room.Key, room.Value, round))
                      );

            }
            catch (Exception e)
            {
                logger.LogWarning("Going back into the rooms failed: {Error}", e.Message);
            }

        }

        private async Task RejoinRoomAsync(XMPPClient  Client,
                                           JID         Room,
                                           String      Nick,
                                           Int32       Round)
        {

            for (var attempt = 1; ; attempt++)
            {

                Boolean StillWanted()

                    => Mine(Client)                                  &&
                       Client.IsConnected                            &&
                       Round == Volatile.Read(ref rejoinRound)       &&
                       JoinedRooms.Contains(Client.BareJid, Room);

                if (!StillWanted())
                    return;

                if (Client.Room(Room) is { State: MucRoomState.Joined } standing)
                {
                    RoomJoined(Client, standing);
                    return;
                }

                Rooms.Joining(Room, Nick);

                MucJoinOutcome  outcome;

                try
                {
                    outcome = await Client.JoinRoomAsync(Room, Nick);
                }
                catch (Exception e)
                {
                    // The connection is gone again; the next one starts over.
                    logger.LogDebug("Going back into {Room} failed: {Error}", Room, e.Message);
                    return;
                }

                if (outcome.Joined)
                {

                    if (outcome.Room!.WasCreated && !await Client.CreateInstantRoomAsync(Room))
                        logger.LogWarning("{Room} was created and stayed locked: nobody else can enter it", Room);

                    // Left while we were on our way in.
                    if (Mine(Client) && !JoinedRooms.Contains(Client.BareJid, Room))
                        await Client.LeaveRoomAsync(Room);

                    return;

                }

                if (!StillWanted())
                    return;

                // Worth another try: a service that is just starting up, and a
                // nickname that is still taken - usually by ourselves, from the
                // connection the server has not given up on yet.
                var again = outcome.TimedOut ||
                            outcome.Refusal is { Type: StanzaErrorType.Wait } ||
                            outcome.Refusal?.Condition is "conflict"
                                                       or "service-unavailable"
                                                       or "recipient-unavailable"
                                                       or "remote-server-not-found"
                                                       or "remote-server-timeout"
                                                       or "internal-server-error";

                if (!again || attempt >= MaxRejoinAttempts)
                {
                    Rooms.Refused(Room,
                                  outcome.TimedOut
                                      ? "The room never answered."
                                      : $"The service refused: {outcome.Refusal?.Condition ?? "unknown"}.");
                    return;
                }

                await Task.Delay(RejoinDelay);

            }

        }

        #endregion

        #region (private) RoomLeft (Client, Room, Why)

        /// <summary>
        /// Out of a room - for good, unless it was the service that went away.
        /// </summary>
        /// <remarks>
        /// XEP-0045, section 17.3: a service that shuts down puts everybody out
        /// of every room first, with status 332. Prosody does so on every
        /// restart, moments before the connection goes - so taken for a
        /// departure it would be the one thing that makes this program forget
        /// all of its rooms exactly when it is meant to go back into them.
        /// </remarks>
        private void RoomLeft(XMPPClient    Client,
                              MucRoom       Room,
                              MucUserInfo?  Why)
        {

            if (Why?.Has(MucStatus.Shutdown) == true &&
                JoinedRooms.Contains(Client.BareJid, Room.Address))
            {
                Rooms.Interrupted(Room.Address);
                _ = RejoinRoomsAsync(Client, RejoinDelay);
                return;
            }

            ForgetRoom(Room.Address);

        }

        /// <summary>
        /// Out of the list, and not to be gone back into.
        /// </summary>
        private void ForgetRoom(JID Room)
        {

            if (Settings is not null)
                JoinedRooms.Remove(Settings.BareJID, Room);

            Rooms.Left(Room);

        }

        #endregion

        #region (private) HandleError (Client, Error)

        /// <summary>
        /// Hands an error of the library on to the page - once, while the
        /// connection is down.
        /// </summary>
        /// <remarks>
        /// Every attempt to reconnect fails with the same sentence, and there
        /// is no limit to them. Said every half a minute it would bury whatever
        /// else the page has to say.
        /// </remarks>
        private void HandleError(XMPPClient Client, String Error)
        {

            if (Client.State != ConnectionState.Connected)
            {

                if (lastErrorWhileDown == Error)
                    return;

                lastErrorWhileDown = Error;

            }

            PublishNotice("error", Error);

        }

        #endregion

    }

}
