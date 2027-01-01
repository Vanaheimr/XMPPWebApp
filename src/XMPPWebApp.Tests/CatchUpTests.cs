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
using System.Xml.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Ratatoskr;
using org.GraphDefined.Vanaheimr.Ratatoskr.Server;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Account;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Chats;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Rooms;

#endregion

namespace org.GraphDefined.Vanaheimr.XMPPWebApp.Tests
{

    /// <summary>
    /// What a lost connection, or a restart, leaves behind - and what it must
    /// not.
    /// </summary>
    /// <remarks>
    /// The test server has neither an archive nor rooms, so the test plays
    /// both. It answers while the server is still being told about the stanza,
    /// which puts its answer before the refusal the server itself sends.
    /// </remarks>
    [TestFixture]
    public class CatchUpTests
    {

        #region Data

        private sealed record Kept(String Id, DateTimeOffset When, String Stanza);

        private static readonly DateTimeOffset  Start  = new (DateTimeOffset.UtcNow.Date.AddDays(-2), TimeSpan.Zero);

        private XMPPServer?                      xmpp;
        private HTTPServer?                      web;
        private XMPPWebAPI?                      api;
        private ChatArchive?                     archive;
        private CancellationTokenSource?         listening;
        private String                           root             = "";

        private readonly List<Kept>              kept             = [];
        private readonly ConcurrentQueue<String> asked            = [];
        private readonly ConcurrentQueue<String> joined           = [];
        private readonly ConcurrentQueue<String> events           = [];
        private          Int32                   refusals;

        private JID Me       => JID.Parse($"me@{xmpp!.Domain}");
        private JID Alice    => JID.Parse($"alice@{xmpp!.Domain}");
        private JID TheRoom  => JID.Parse($"chat@conference.{xmpp!.Domain}");

        #endregion

        #region Setup / Teardown

        [SetUp]
        public void StartServer()
        {

            root = Path.Combine(Path.GetTempPath(), "XMPPWebApp-catchup-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(root);

            kept.  Clear();
            asked. Clear();
            joined.Clear();
            events.Clear();
            refusals = 0;

            // Without stream management every return is a new session, which is
            // the harder half: nothing is carried over.
            xmpp = new XMPPServer(useTLS: false) { OfferStreamManagement = false };
            xmpp.OnStanzaReceived += (timestamp, server, session, frame, ct) => AnswerAsync(session, frame);
            xmpp.Start();

            xmpp.AddAccount("me");

        }

        [TearDown]
        public async Task StopEverything()
        {

            await StopApp();

            listening?.Dispose();

            if (xmpp is not null)
                await xmpp.DisposeAsync();

            xmpp = null;

            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
            catch (Exception)
            { }

        }

        private async Task StartApp()
        {

            web      = await HTTPServer.StartNew(IPv4Address.Parse("127.0.0.1"));
            archive  = new ChatArchive(Path.Combine(root, "chats"), KeepMedia: false);

            api      = new XMPPWebAPI(
                           web,
                           new AccountFile(Path.Combine(root, "xmpp-account.json")),
                           Archive:        archive,
                           HistoryWindow:  TimeSpan.FromDays(30),
                           DataDirectory:  root
                       ) {
                           RejoinDelay         = TimeSpan.FromMilliseconds(300),
                           UnreadablePatience  = TimeSpan.FromMilliseconds(300)
                       };

            await api.LoadDatabase();

            listening = new CancellationTokenSource();
            _         = ListenAsync(api, listening.Token);

            await api.ApplyAccountAsync(new AccountSettings(Me, "pw", xmpp!.Uri.ToString(), AllowInsecure: true),
                                        Save: false);

            await Until(() => api.Client?.IsConnected == true, "the web app to sign in");

        }

        private async Task ListenAsync(XMPPWebAPI API, CancellationToken Token)
        {
            try
            {
                await foreach (var happened in API.Events.GetAllEventsGreater("test", 0, Token))
                    events.Enqueue(happened.SerializedData);
            }
            catch (OperationCanceledException)
            { }
        }

        private async Task StopApp()
        {

            if (listening is not null)
                await listening.CancelAsync();

            if (web is not null)
                await web.Stop();

            if (api?.Client is not null)
                await api.Client.DisposeAsync();

            if (archive is not null)
                await archive.DisposeAsync();

            listening  = null;
            web        = null;
            api        = null;
            archive    = null;

        }

        private static async Task Until(Func<Boolean> Condition, String What)
        {
            Assert.That(await XMPPServer.WaitUntilAsync(Condition, TimeSpan.FromSeconds(20)),
                        Is.True,
                        $"Timeout while waiting for: {What}");
        }

        private IReadOnlyList<ChatMessage> Lines(JID Chat)
        {
            api!.Chats.TrySnapshot(Chat, out _, out _, out var messages);
            return messages;
        }

        private RoomSummary? Row()
        {
            api!.Rooms.TrySnapshot(TheRoom, out _, out var summary, out _);
            return summary;
        }

        #endregion

        #region (private) The archive and the room

        private async Task AnswerAsync(XMPPSession Session, String Frame)
        {

            if (Frame.Contains("queryid"))
                await AnswerQueryAsync(Session, XElement.Parse(Frame));

            else if (Frame.StartsWith("<presence") &&
                     Frame.Contains("http://jabber.org/protocol/muc'"))
            {
                await AnswerJoinAsync(Session, XElement.Parse(Frame));
            }

        }

        private async Task AnswerQueryAsync(XMPPSession Session, XElement IQ)
        {

            asked.Enqueue(IQ.ToString());

            var query    = IQ.Elements().First();
            var queryId  = query.Attribute("queryid")!.Value;

            String? Rsm  (String Name) => query.Descendants(XName.Get(Name, "http://jabber.org/protocol/rsm")).FirstOrDefault()?.Value;
            String? Field(String Name) => query.Descendants(XName.Get("field", "jabber:x:data")).
                                                FirstOrDefault(field => field.Attribute("var")?.Value == Name)?.Value;

            var max      = Int32.Parse(Rsm("max")!);
            var found    = kept.ToList();
            var after    = Rsm("after");

            if (after is not null)
            {

                var at = found.FindIndex(entry => entry.Id == after);

                if (at < 0)
                {
                    await Session.SendAsync($"<iq type='error' id='{IQ.Attribute("id")!.Value}'>" +
                                                "<error type='cancel'><item-not-found xmlns='urn:ietf:params:xml:ns:xmpp-stanzas'/></error>" +
                                            "</iq>");
                    return;
                }

                found = found[(at + 1)..];

            }

            if (Field("start") is String from)
                found = [.. found.Where(entry => entry.When >= DateTimeOffset.Parse(from))];

            var page = Rsm("before") is not null
                           ? found.TakeLast(max).ToList()
                           : found.Take    (max).ToList();

            // Without a 'from', the way Prosody sends them.
            foreach (var entry in page)
                await Session.SendAsync(
                          $"<message to='{Session.FullJid}'>" +
                              $"<result xmlns='urn:xmpp:mam:2' queryid='{queryId}' id='{entry.Id}'>" +
                                  "<forwarded xmlns='urn:xmpp:forward:0'>" +
                                      $"<delay xmlns='urn:xmpp:delay' stamp='{entry.When:yyyy-MM-ddTHH:mm:ssZ}'/>" +
                                      entry.Stanza +
                                  "</forwarded>" +
                              "</result>" +
                          "</message>");

            await Session.SendAsync(
                      $"<iq type='result' id='{IQ.Attribute("id")!.Value}'>" +
                          "<fin xmlns='urn:xmpp:mam:2'" + (page.Count == found.Count ? " complete='true'" : "") + ">" +
                              "<set xmlns='http://jabber.org/protocol/rsm'>" +
                                  (page.Count > 0 ? $"<first>{page[0].Id}</first><last>{page[^1].Id}</last>" : "") +
                              "</set>" +
                          "</fin>" +
                      "</iq>");

        }

        private async Task AnswerJoinAsync(XMPPSession Session, XElement Presence)
        {

            var address = JID.Parse(Presence.Attribute("to")!.Value);

            joined.Enqueue(address.ToString());

            if (Interlocked.Decrement(ref refusals) >= 0)
            {
                await Session.SendAsync($"<presence from='{address}' to='{Session.FullJid}' type='error'>" +
                                            "<error type='cancel'><conflict xmlns='urn:ietf:params:xml:ns:xmpp-stanzas'/></error>" +
                                        "</presence>");
                return;
            }

            await Session.SendAsync(Occupant($"{address.Bare}/alice", Session.FullJid!.ToString()!));
            await Session.SendAsync(Occupant(address.ToString(),      Session.FullJid!.ToString()!, "<status code='110'/>"));

        }

        private static String Occupant(String From, String To, String Status = "", String Type = "")

            => $"<presence from='{From}' to='{To}'{Type}>" +
                   "<x xmlns='http://jabber.org/protocol/muc#user'>" +
                       "<item affiliation='none' role='participant'/>" + Status +
                   "</x>" +
               "</presence>";

        /// <summary>
        /// The server keeps something, a minute after the thing before it.
        /// </summary>
        private void Keep(String Id, String Inner, Boolean Outgoing = false, JID? With = null)
        {

            var other = With ?? JID.Parse($"{Alice}/phone");

            kept.Add(new Kept(
                         $"archive-{Id}",
                         Start.AddMinutes(kept.Count),
                         "<message xmlns='jabber:client' type='chat' " +
                                  (Outgoing
                                       ? $"from='{Me}/phone' to='{other}' "
                                       : $"from='{other}' to='{Me}' ") +
                                  $"id='{Id}'>{Inner}</message>"
                     ));

        }

        private static String Body(String Text)
            => $"<body>{Text}</body>";

        /// <summary>
        /// Loses the connection and waits until the archive has been asked
        /// again.
        /// </summary>
        private async Task LoseTheConnection()
        {

            var before = asked.Count;

            xmpp!.KillAllSessions();

            await Until(() => asked.Count > before && api!.Client!.IsConnected, "the connection to come back");

        }

        #endregion


        #region MoreThanAPageMissed_IsAllTakenIn(Restarted)

        /// <summary>
        /// However much was missed, all of it comes in - and nothing twice.
        /// </summary>
        /// <remarks>
        /// The newest fifty of the whole account used to be all there was. Of
        /// whatever lay before them nobody was told.
        /// </remarks>
        [Test]
        public async Task MoreThanAPageMissed_IsAllTakenIn([Values] Boolean Restarted)
        {

            Keep("m0", Body("before"));

            await StartApp();
            await Until(() => Lines(Alice).Count == 1, "what was in the archive to begin with");

            await Until(() => archive!.ServerPositionOf(Me)?.Id == "archive-m0", "the position to be written down");

            if (Restarted)
                await StopApp();

            for (var i = 1; i <= 230; i++)
                Keep($"m{i}", Body($"line {i}"));

            if (Restarted)
                await StartApp();
            else
                await LoseTheConnection();

            await Until(() => Lines(Alice).Count >= 231, "everything that was missed");

            Assert.That(Lines(Alice).Select(line => line.Id),
                        Is.EqualTo(Enumerable.Range(0, 231).Select(i => $"m{i}")));

            Assert.That(asked.Skip(1).First(), Does.Contain(">archive-m0<"),
                        "The archive was not read on from where the last reading ended.");

        }

        #endregion

        #region APositionTheArchiveHasForgotten_LeadsBackByItsTime()

        /// <summary>
        /// An archive throws old messages away, and with them the place to go
        /// on from.
        /// </summary>
        [Test]
        public async Task APositionTheArchiveHasForgotten_LeadsBackByItsTime()
        {

            Keep("m0", Body("before"));

            await StartApp();
            await Until(() => archive!.ServerPositionOf(Me)?.Id == "archive-m0", "the position to be written down");

            for (var i = 1; i <= 120; i++)
                Keep($"m{i}", Body($"line {i}"));

            kept.RemoveAt(0);

            await LoseTheConnection();
            await Until(() => Lines(Alice).Count >= 121, "everything that was missed");

            Assert.That(Lines(Alice), Has.Count.EqualTo(121));

        }

        #endregion

        #region WhatWasTakenBackOrCorrected_IsSoOutOfTheArchiveToo()

        /// <summary>
        /// XEP-0424 and XEP-0308, out of the archive: words taken back stay
        /// taken back, and a correction is no second line.
        /// </summary>
        [Test]
        public async Task WhatWasTakenBackOrCorrected_IsSoOutOfTheArchiveToo()
        {

            Keep("m1", Body("meet at eight"));
            Keep("m2", Body(MessageRetraction.FallbackBody.Replace("&", "&amp;")) + MessageRetraction.Extras("m1"));
            Keep("m3", Body("helo"), Outgoing: true);
            Keep("m4", Body("hello") + MessageCorrection.ReplaceXml("m3"), Outgoing: true);
            Keep("m5", Body("the last one"));

            await StartApp();
            await Until(() => Lines(Alice).Any(line => line.Id == "m5"), "the last line of the archive");

            var lines = Lines(Alice);

            Assert.That(lines.Select(line => line.Id), Is.EqualTo(new[] { "m1", "m3", "m5" }));

            Assert.Multiple(() =>
            {
                Assert.That(lines[0].Retracted,  Is.True);
                Assert.That(lines[0].Body,       Is.Empty);
                Assert.That(lines[1].Body,       Is.EqualTo("hello"));
                Assert.That(lines[1].Corrected,  Is.True);
            });

        }

        #endregion

        #region WhatArrivedLive_IsNotUndoneByTheArchive()

        /// <summary>
        /// What arrived live is in the archive as well. Reading it there must
        /// not put an older correction over a newer one.
        /// </summary>
        [Test]
        public async Task WhatArrivedLive_IsNotUndoneByTheArchive()
        {

            Keep("m0", Body("before"));

            await StartApp();
            await Until(() => archive!.ServerPositionOf(Me)?.Id == "archive-m0", "the position to be written down");

            Keep("m1", Body("one"));
            Keep("m2", Body("two")   + MessageCorrection.ReplaceXml("m1"));
            Keep("m3", Body("three") + MessageCorrection.ReplaceXml("m1"));

            foreach (var entry in kept.Skip(1))
                await xmpp!.SessionOf(api!.Client!.FullJid.ToString())!.SendAsync(entry.Stanza);

            await Until(() => Lines(Alice).Any(line => line.Body == "three"), "the second correction");

            var texts = new ConcurrentQueue<String>();
            api!.Chats.OnMessageChanged += (sequence, message) => texts.Enqueue(message.Body);

            Keep("m4", Body("after"));

            await LoseTheConnection();
            await Until(() => Lines(Alice).Any(line => line.Id == "m4"), "the line that was missed");

            Assert.Multiple(() =>
            {

                // In no particular order: what arrived live carries today's time, and
                // what the archive holds the one it was given above.
                Assert.That(Lines(Alice).Select(line => line.Body), Is.EquivalentTo(new[] { "before", "three", "after" }));

                Assert.That(texts, Is.EqualTo(new[] { "after" }),
                            "Something that had arrived live was filed once more.");

            });

        }

        #endregion

        #region AnEncryptedMessageNobodyCouldRead_IsSaid()

        /// <summary>
        /// XEP-0384: an archive is not decrypted here, and what is lost that
        /// way is not lost in silence.
        /// </summary>
        [Test]
        public async Task AnEncryptedMessageNobodyCouldRead_IsSaid()
        {

            Keep("m1", "<encrypted xmlns='urn:xmpp:omemo:2'><header sid='7'/><payload>AAAA</payload></encrypted>" +
                       Body("This message is encrypted"));

            // The older OMEMO, which this app was not even started with. Without
            // its text it would be a line that says it cannot be read.
            Keep("m3", "<encrypted xmlns='eu.siacs.conversations.axolotl'><header sid='7'><key rid='8'>AAAA</key><iv>AAAA</iv></header>" +
                       "<payload>AAAA</payload></encrypted>" +
                       Body("This message is encrypted as well"));

            // Only keys, and nothing said: nobody has missed anything by it.
            Keep("k1", "<encrypted xmlns='urn:xmpp:omemo:2'><header sid='7'/></encrypted>");

            Keep("m2", Body("in the clear"));

            await StartApp();
            await Until(() => Lines(Alice).Count > 0, "the readable line");
            await Until(() => events.Any(data => data.Contains("2 encrypted messages from")), "the notice");

            Assert.That(Lines(Alice).Select(line => line.Id), Is.EqualTo(new[] { "m2" }),
                        "The sentence for clients that cannot read it passed for what was said.");

        }

        #endregion


        #region ARoomIsGoneBackInto(Restarted)

        /// <summary>
        /// XEP-0045: whoever has not left a room is in it again after a lost
        /// connection, and after a restart.
        /// </summary>
        [Test]
        public async Task ARoomIsGoneBackInto([Values] Boolean Restarted)
        {

            await StartApp();
            await Enter();

            Keep("p1", Body("between us"), With: JID.Parse($"{TheRoom}/alice"));

            if (Restarted)
            {
                await StopApp();
                await StartApp();
            }

            else
                await LoseTheConnection();

            await Until(() => joined.Count == 2 && Row()?.State == RoomState.Joined, "the room to be entered again");

            Assert.Multiple(() =>
            {

                Assert.That(joined.Last(),          Is.EqualTo($"{TheRoom}/nick"));
                Assert.That(Row()!.Occupants.Select(occupant => occupant.Nick), Is.EquivalentTo(new[] { "alice", "nick" }));

                Assert.That(Lines(TheRoom),         Is.Empty,
                            "A private word in a room opened a conversation with the room.");

            });

        }

        #endregion

        #region ANicknameStillTaken_IsTriedAgain()

        /// <summary>
        /// The one holding the name is usually ourselves: the server has not
        /// given up on the connection before yet.
        /// </summary>
        [Test]
        public async Task ANicknameStillTaken_IsTriedAgain()
        {

            await StartApp();
            await Enter();

            refusals = 2;

            await LoseTheConnection();
            await Until(() => Row()?.State == RoomState.Joined && joined.Count == 4, "the third attempt to succeed");

        }

        #endregion

        #region ARoomThatWasLeft_IsNotGoneBackInto()

        [Test]
        public async Task ARoomThatWasLeft_IsNotGoneBackInto()
        {

            await StartApp();
            await Enter();

            await api!.Client!.LeaveRoomAsync(TheRoom);
            await xmpp!.SessionOf(api.Client.FullJid.ToString())!.SendAsync(
                      Occupant($"{TheRoom}/nick", api.Client.FullJid.ToString(), "<status code='110'/>", " type='unavailable'"));

            await Until(() => Row() is null, "the room to be gone from the list");

            await LoseTheConnection();
            await Task.Delay(1000);

            Assert.That(joined, Has.Count.EqualTo(1), "A room somebody had left was entered again.");

        }

        #endregion

        #region AServiceShuttingDown_IsNoDeparture()

        /// <summary>
        /// XEP-0045, section 17.3: before a service goes down it puts everybody
        /// out of every room.
        /// </summary>
        [Test]
        public async Task AServiceShuttingDown_IsNoDeparture()
        {

            await StartApp();
            await Enter();

            await xmpp!.SessionOf(api!.Client!.FullJid.ToString())!.SendAsync(
                      Occupant($"{TheRoom}/nick", api.Client.FullJid.ToString(),
                               "<status code='110'/><status code='332'/>", " type='unavailable'"));

            await Until(() => joined.Count == 2 && Row()?.State == RoomState.Joined, "the room to be entered again");

        }

        #endregion

        #region (private) Enter()

        private async Task Enter()
        {

            Assert.That((await api!.Client!.JoinRoomAsync(TheRoom, "nick")).Joined, Is.True);

            // What the route does once somebody asked for the room.
            api.JoinedRooms.Add(Me, TheRoom, "nick");

            await Until(() => Row()?.State == RoomState.Joined, "the room in the list");

        }

        #endregion

    }

}
