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

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Ratatoskr;
using org.GraphDefined.Vanaheimr.Ratatoskr.Server;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Account;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Chats;

#endregion

namespace org.GraphDefined.Vanaheimr.XMPPWebApp.Tests
{

    /// <summary>
    /// A contact whose app speaks the older OMEMO and nothing else - which is
    /// Conversations, Gajim and Dino - and this app started with and without
    /// <c>--legacy-omemo</c>.
    /// </summary>
    /// <remarks>
    /// Whether the two sides understand each other's bytes is for Ratatoskr to
    /// check, and it does, against python-oldmemo. Here it is about what this app
    /// makes of it: what it sends, what it notes, and what the line says.
    ///
    /// Alice is a client of the library that speaks both, and the server is made
    /// to forget that she speaks the newer one. She has never been near a real
    /// Conversations.
    /// </remarks>
    [TestFixture]
    public class LegacyOmemoEndToEndTests
    {

        #region Data

        private const String LegacyDevices = "eu.siacs.conversations.axolotl.devicelist";

        private XMPPServer?   xmpp;
        private HTTPServer?   web;
        private XMPPWebAPI?   api;
        private ChatArchive?  archive;
        private String        root   = "";

        #endregion

        #region Setup / Teardown

        [SetUp]
        public void StartTheServer()
        {

            root = Path.Combine(Path.GetTempPath(), "XMPPWebApp-legacy-omemo-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(root);

            StartXMPP(UseTLS: false);

        }

        [TearDown]
        public async Task StopEverything()
        {

            await StopApp();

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

        private void StartXMPP(Boolean UseTLS)
        {

            xmpp = new XMPPServer(useTLS: UseTLS) { OfferFileUploads = true };
            xmpp.Start();

            xmpp.AddAccount("me");
            xmpp.AddAccount("alice");

            Roster("me",    "alice");
            Roster("alice", "me");

        }

        private void Roster(String LocalPart, String Contact)
        {

            xmpp!.GetAccount($"{LocalPart}@{xmpp.Domain}")!
                 .SetRosterEntry(new RosterEntry($"{Contact}@{xmpp.Domain}", null, "both"));

        }

        private static async Task Until(Func<Boolean> Condition, String What)
        {
            Assert.That(await XMPPServer.WaitUntilAsync(Condition, TimeSpan.FromSeconds(20)),
                        Is.True,
                        $"Timeout while waiting for: {What}");
        }

        private JID Me     => JID.Parse($"me@{xmpp!.Domain}");
        private JID Alice  => JID.Parse($"alice@{xmpp!.Domain}");

        /// <summary>
        /// The web app, signed in and announced - with the same files on every
        /// start of a test, as a restart has them.
        /// </summary>
        private async Task StartApp(Boolean LegacyOmemo)
        {

            web      = await HTTPServer.StartNew(IPv4Address.Parse("127.0.0.1"));
            archive  = new ChatArchive(Path.Combine(root, "chats"), KeepMedia: false);

            api = new XMPPWebAPI(
                      web,
                      new AccountFile(Path.Combine(root, "xmpp-account.json")),
                      Archive:         archive,
                      OmemoDirectory:  Path.Combine(root, "omemo"),
                      LegacyOmemo:     LegacyOmemo,
                      DataDirectory:   root
                  );

            await api.LoadDatabase();
            await api.ApplyAccountAsync(new AccountSettings(Me, "pw", xmpp!.Uri.ToString(), AllowInsecure: true), Save: false);

            // Only looked at in the handshake: an attempt that was quicker than
            // this line is refused and made again.
            api.Client!.Connection.ServerCertificateValidator = xmpp.IsOwnCertificate;

            await Until(() => api.Client?.OmemoAnnounced == true &&
                              api.Client.Connection.LegacyOmemoAnnounced == LegacyOmemo,
                        "the web app to announce its OMEMO device");

        }

        private async Task StopApp()
        {

            if (web is not null)
                await web.Stop();

            if (api?.Client is not null)
                await api.Client.DisposeAsync();

            if (archive is not null)
                await archive.DisposeAsync();

            web      = null;
            api      = null;
            archive  = null;

        }

        /// <summary>
        /// Alice, whose app speaks the older OMEMO and nothing else.
        /// </summary>
        private async Task<XMPPClient> AliceWithTheOlderOne()
        {

            var alice = new XMPPClient(new XMPPConnection(Alice, "pw", xmpp!.Uri) {
                                           ServerCertificateValidator = xmpp.IsOwnCertificate
                                       });

            alice.UseOmemo(new OmemoMemoryStore(), legacy: true);

            await alice.ConnectAsync();
            await alice.EnableOmemoAsync();

            Assert.That(alice.Connection.LegacyOmemoAnnounced, Is.True, "Alice could not be announced in the older version");

            HasNoNewerOne(Alice);

            return alice;

        }

        /// <summary>
        /// Empties somebody's device list of the newer version, behind the back
        /// of everybody who is signed in.
        /// </summary>
        private void HasNoNewerOne(JID Jid)

            => xmpp!.GetAccount(Jid.ToString())!
                    .PublishPepItem(OmemoDeviceList.Node,
                                    OmemoDeviceList.ItemId,
                                    "<devices xmlns='urn:xmpp:omemo:2'/>");

        /// <summary>
        /// The device list of the older version as the server keeps it.
        /// </summary>
        private String OlderList(JID Jid)
            => String.Concat(xmpp!.GetAccount(Jid.ToString())!.GetPepItems(LegacyDevices).Select(item => item.Payload));

        private PlaintextChats NotesOnDisk(String FileName)
            => new (Path.Combine(root, "omemo", FileName));

        private String[] MessagesSeen()
            => [.. xmpp!.Sessions.SelectMany(session => session.Received.Concat(session.Sent)).
                                  Where     (stanza  => stanza.StartsWith("<message", StringComparison.Ordinal) &&
                                                       !stanza.Contains  ("type='headline'", StringComparison.Ordinal))];

        private IReadOnlyList<ChatMessage> Lines()
        {
            api!.Chats.TrySnapshot(Alice, out _, out _, out var messages);
            return messages;
        }

        #endregion


        #region WithTheOlderOne_BothSidesReadEachOther_AndTheLineSaysSo()

        /// <summary>
        /// A message goes out encrypted, is corrected, and is answered - and
        /// every line says which version it was.
        /// </summary>
        [Test]
        public async Task WithTheOlderOne_BothSidesReadEachOther_AndTheLineSaysSo()
        {

            await using var alice = await AliceWithTheOlderOne();

            var atAlice = new ConcurrentQueue<XMPPMessage>();
            alice.OnEncryptedMessage += (_, _, received, _, _) => { atAlice.Enqueue(received); return Task.CompletedTask; };

            await StartApp(LegacyOmemo: true);

            var (sent, refusal) = await api!.SendToAsync(Alice, "Platform nine");

            Assert.That(sent, Is.Not.Null, refusal);

            await Until(() => atAlice.Any(message => message.Body == "Platform nine"), "the message at Alice");

            var (corrected, notCorrected) = await api.CorrectAsync(Alice, "Platform ten");

            Assert.That(corrected, Is.Not.Null, notCorrected);

            await Until(() => atAlice.Any(message => message.Body == "Platform ten" && message.ReplacesId == sent!.Id), "the correction at Alice");

            // And back. She is told that this account has no newer one either.
            HasNoNewerOne(Me);
            alice.Connection.OmemoDeviceLists.Forget(Me);

            await alice.SendEncryptedMessageAsync(Me, "I will be there");
            await Until(() => Lines().Any(line => line.Body == "I will be there"), "the answer");

            var answer = Lines().Single(line => line.Body == "I will be there");

            Assert.Multiple(() =>
            {

                Assert.That((sent!.    Encrypted, sent.    LegacyOmemo),  Is.EqualTo((true, true)), "the message");
                Assert.That((corrected!.Encrypted, corrected.LegacyOmemo), Is.EqualTo((true, true)), "its correction");
                Assert.That((answer.   Encrypted, answer.  LegacyOmemo),  Is.EqualTo((true, true)), "the answer");

                // What the page gets, and what is read back after a restart.
                Assert.That(answer.ToJSON().Value<Boolean>("legacyOmemo"), Is.True);

                Assert.That(ChatMessage.TryParse(answer.ToJSON(), Alice, out var readBack) && readBack.LegacyOmemo, Is.True,
                            "after a restart the line says it was the newer one");

                Assert.That(api.Chats.NoOmemoThere(Alice), Is.False);

                foreach (var text in new[] { "Platform nine", "Platform ten", "I will be there" })
                    Assert.That(MessagesSeen(), Has.None.Contains(text), "the server could read it");

            });

        }

        #endregion

        #region AFile_GoesTheSameWay()

        /// <summary>
        /// A file asks the same question before it goes up, and its key stays
        /// inside.
        /// </summary>
        [Test]
        public async Task AFile_GoesTheSameWay()
        {

            await xmpp!.DisposeAsync();
            StartXMPP(UseTLS: true);

            await using var alice = await AliceWithTheOlderOne();

            XMPPMessage? atAlice = null;
            alice.OnEncryptedMessage += (_, _, received, _, _) => { atAlice = received; return Task.CompletedTask; };

            await StartApp(LegacyOmemo: true);

            var file                = new Byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var (message, refusal)  = await api!.SendFileToAsync(Alice, new MemoryStream(file), file.Length, "ticket.png");

            Assert.That(message, Is.Not.Null, refusal);

            await Until(() => atAlice is not null, "the file at Alice");

            var url = new Uri(message!.Body);

            Assert.That(await alice.DownloadEncryptedFileAsync(new Uri(atAlice!.Body)), Is.EqualTo(file));

            Assert.Multiple(() =>
            {
                Assert.That(AesGcmUrl.IsAesGcmUrl(url),                    Is.True);
                Assert.That((message.Encrypted, message.LegacyOmemo),      Is.EqualTo((true, true)));
                Assert.That(MessagesSeen(), Has.None.Contains(url.Fragment.TrimStart('#')), "the key went out in the clear");
            });

        }

        #endregion


        #region ANoteFromBefore_DoesNotCountOnceTheOlderOneIsOn()

        /// <summary>
        /// Without the older version Alice is somebody who does no OMEMO, and
        /// that is noted. Started with it, the app asks again.
        /// </summary>
        /// <remarks>
        /// <b>She is whom the switch is for.</b> With the note still counting,
        /// every contact it was made about would go on being written to in the
        /// clear, and the switch would do nothing for anybody already known.
        /// </remarks>
        [Test]
        public async Task ANoteFromBefore_DoesNotCountOnceTheOlderOneIsOn()
        {

            await using var alice = await AliceWithTheOlderOne();

            await StartApp(LegacyOmemo: false);

            var (before, _) = await api!.SendToAsync(Alice, "In the clear, then");

            Assert.Multiple(() =>
            {
                Assert.That(before?.Encrypted,                                                Is.False);
                Assert.That(api.Client!.Connection.LegacyOmemo,                               Is.Null, "the older version is spoken without having been asked for");
                Assert.That(OlderList(Me),                                                    Is.Empty);
                Assert.That(NotesOnDisk(XMPPWebAPI.NoOmemoFileName).IsOff(Me, Alice),         Is.True, "the state this test starts from");
            });

            await StopApp();
            await StartApp(LegacyOmemo: true);

            Assert.That(api!.Chats.NoOmemoThere(Alice), Is.False, "what was asked about one version was taken for both");

            var (after, refusal) = await api.SendToAsync(Alice, "And now under lock");

            Assert.Multiple(() =>
            {

                Assert.That(after?.LegacyOmemo, Is.True, refusal ?? "it went in the clear again");

                Assert.That(NotesOnDisk(XMPPWebAPI.NoOmemoFileName).IsOff(Me, Alice), Is.True,
                            "the answer about the newer version is still the right one");

            });

        }

        #endregion

        #region SilenceAboutTheOlderOne_IsNoAnswer()

        /// <summary>
        /// Her server says she has no newer one and nothing about the older one:
        /// that makes no note, and nothing goes out in the clear.
        /// </summary>
        /// <remarks>
        /// Otherwise holding up the question about the older version would be
        /// enough to read what is written to somebody with Conversations.
        /// </remarks>
        [Test]
        public async Task SilenceAboutTheOlderOne_IsNoAnswer()
        {

            await StartApp(LegacyOmemo: true);

            // Nothing that could be read, which ends like a server that does
            // not answer.
            xmpp!.GetAccount(Alice.ToString())!
                 .PublishPepItem(LegacyDevices, "current", "<something xmlns='somewhere'/>");

            await api!.LookAgainAsync(api.Client!, Alice);

            Assert.That(api.Chats.NoOmemoThere(Alice), Is.False, "silence was noted as an answer");

            var (message, _)  = await api.SendToAsync(Alice, "Eight at the station");
            var (file,    _)  = await api.SendFileToAsync(Alice, new MemoryStream([1, 2, 3]), 3, "ticket.png");

            Assert.Multiple(() =>
            {
                Assert.That(message,                        Is.Null, "the message went out in the clear");
                Assert.That(file,                           Is.Null, "the file went out in the clear");
                Assert.That(MessagesSeen(), Has.None.Contains("Eight at the station"));
            });

        }

        #endregion

        #region AnOlderDeviceThatShowsUp_TakesTheNoteAway()

        /// <summary>
        /// Alice has neither and is noted for it. Then her Conversations
        /// announces itself, and the note goes without anybody asking.
        /// </summary>
        [Test]
        public async Task AnOlderDeviceThatShowsUp_TakesTheNoteAway()
        {

            await StartApp(LegacyOmemo: true);

            await api!.LookAgainAsync(api.Client!, Alice);

            Assert.Multiple(() =>
            {
                Assert.That(api.Chats.NoOmemoThere(Alice),                                      Is.True, "both answers were no, and that was not kept");
                Assert.That(NotesOnDisk(XMPPWebAPI.NoOmemoAtAllFileName).IsOff(Me, Alice),      Is.True);
                Assert.That(NotesOnDisk(XMPPWebAPI.NoOmemoFileName).     IsOff(Me, Alice),      Is.False);
            });

            await Until(() => xmpp!.SessionOf(api.Client!.FullJid.ToString())?.WantsNotificationsFor(LegacyDevices) == true,
                        "the server to know what the web app wants to be told");

            await using var alice = new XMPPClient(new XMPPConnection(Alice, "pw", xmpp!.Uri));

            await alice.ConnectAsync();

            // Only this list and not the newer one: with both, either could have
            // been what took the note away.
            var answer = await alice.Connection.SendIqAsync(
                             null,
                             "set",
                             XElement.Parse("<pubsub xmlns='http://jabber.org/protocol/pubsub'>" +
                                                $"<publish node='{LegacyDevices}'><item id='current'>" +
                                                    "<list xmlns='eu.siacs.conversations.axolotl'><device id='4711'/></list>" +
                                                "</item></publish>" +
                                            "</pubsub>")
                         );

            Assert.That(answer?.Attribute("type")?.Value, Is.EqualTo("result"), "the list was not published");

            await Until(() => !api.Chats.NoOmemoThere(Alice),       "the note to go");

            // Which is written down a moment later, and under the lock this asks for.
            await Until(() => !api.NoOmemoChats!.IsOff(Me, Alice),  "the note to go from the disk as well");

            Assert.That(NotesOnDisk(XMPPWebAPI.NoOmemoAtAllFileName).IsOff(Me, Alice), Is.False, "and back after the next start");

        }

        #endregion

        #region SwitchedOffAgain_TheDeviceLeavesTheList()

        /// <summary>
        /// Started without it again, the app takes its device out of the older
        /// list - and what was encrypted does not go on in the clear.
        /// </summary>
        /// <remarks>
        /// As long as the device stands in there, Alice encrypts to it, and
        /// nobody here can read what she writes. And where a conversation is
        /// refused for it, the reason is on this side: the text that sends the
        /// reader to ask Alice what happened would be wrong.
        /// </remarks>
        [Test]
        public async Task SwitchedOffAgain_TheDeviceLeavesTheList()
        {

            await using var alice = await AliceWithTheOlderOne();

            await StartApp(LegacyOmemo: true);

            var device               = $"'{api!.Client!.Omemo!.Identity.DeviceId}'";
            var (message, refusal)   = await api.SendToAsync(Alice, "Platform nine");

            Assert.That(message?.LegacyOmemo,  Is.True, refusal);
            Assert.That(OlderList(Me).Replace('"', '\''), Does.Contain(device));

            await StopApp();
            await StartApp(LegacyOmemo: false);

            await Until(() => !OlderList(Me).Replace('"', '\'').Contains(device), "the device to leave the older list");

            var (refused, why) = await api.SendToAsync(Alice, "Platform ten");

            Assert.Multiple(() =>
            {
                Assert.That(refused,        Is.Null, "a conversation that was encrypted went on in the clear");
                Assert.That(why,            Does.Contain("--legacy-omemo"));
                Assert.That(MessagesSeen(), Has.None.Contains("Platform ten"));
            });

        }

        #endregion

        #region WhoCanReadTheNewerOne_IsWrittenToInIt()

        /// <summary>
        /// The switch changes nothing for somebody whose app speaks both.
        /// </summary>
        [Test]
        public async Task WhoCanReadTheNewerOne_IsWrittenToInIt()
        {

            await using var alice = new XMPPClient(new XMPPConnection(Alice, "pw", xmpp!.Uri));

            alice.UseOmemo(new OmemoMemoryStore(), legacy: true);

            await alice.ConnectAsync();
            await alice.EnableOmemoAsync();

            await StartApp(LegacyOmemo: true);

            var (message, refusal) = await api!.SendToAsync(Alice, "Platform nine");

            Assert.That(message, Is.Not.Null, refusal);
            Assert.That((message!.Encrypted, message.LegacyOmemo), Is.EqualTo((true, false)));

        }

        #endregion

    }

}
