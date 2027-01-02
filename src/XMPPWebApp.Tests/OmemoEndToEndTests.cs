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
using System.Net;
using System.Text;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Ratatoskr;
using org.GraphDefined.Vanaheimr.Ratatoskr.Server;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Account;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Chats;

#endregion

namespace org.GraphDefined.Vanaheimr.XMPPWebApp.Tests
{

    /// <summary>
    /// A real XMPP server, a real contact, a real encrypted message - and the
    /// web app's own chat store at the far end of it.
    /// </summary>
    /// <remarks>
    /// <b>This is the test the unit tests beside it cannot be.</b> Everything
    /// they check is a decision taken on a value that was handed to them; what
    /// is checked here is whether anything ever hands that value over. Switching
    /// OMEMO on hangs off a connection state change, the decrypted message
    /// arrives on a second event that a guard may throw away, and both of those
    /// are wiring rather than logic - the kind that is right in every line and
    /// still does nothing.
    ///
    /// The server speaks <c>ws://</c>, which this application refuses unless it
    /// is told to (<c>--insecure</c>), and the settings here say so. The
    /// alternative would be the test server's self-signed certificate, and
    /// AccountSettings offers no way to trust one - rightly, because a web app
    /// that could would be a web app that can be talked into it.
    /// </remarks>
    [TestFixture]
    public class OmemoEndToEndTests
    {

        #region Data

        private XMPPServer?  xmpp;
        private HTTPServer?  web;
        private XMPPWebAPI?  api;
        private String       root   = "";

        #endregion

        #region Setup / Teardown

        [SetUp]
        public async Task StartEverything()
        {

            root = Path.Combine(Path.GetTempPath(), "XMPPWebApp-omemo-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(root);

            xmpp = new XMPPServer(useTLS: false);
            xmpp.Start();

            xmpp.AddAccount("me");
            xmpp.AddAccount("alice");

            // The two-sided subscription a complete handshake would have left
            // behind. OMEMO fetches the other side's PEP nodes, and a server is
            // entitled to answer those only to somebody who is allowed to see
            // the presence.
            Roster("me",    "alice");
            Roster("alice", "me");

            web = await HTTPServer.StartNew(IPv4Address.Parse("127.0.0.1"));

            api = new XMPPWebAPI(
                      web,
                      new AccountFile(Path.Combine(root, "xmpp-account.json")),
                      OmemoDirectory:  Path.Combine(root, "omemo"),
                      DataDirectory:   root
                  );

            await api.LoadDatabase();

        }

        [TearDown]
        public async Task StopEverything()
        {

            if (web is not null)
                await web.Stop();

            if (api?.Client is not null)
                await api.Client.DisposeAsync();

            if (xmpp is not null)
                await xmpp.DisposeAsync();

            web   = null;
            api   = null;
            xmpp  = null;

            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
            catch (Exception)
            { }

        }

        private void Roster(String LocalPart, String Contact)
        {

            xmpp!.GetAccount($"{LocalPart}@{xmpp.Domain}")!
                 .SetRosterEntry(new RosterEntry($"{Contact}@{xmpp.Domain}", null, "both"));

        }

        /// <summary>
        /// The account this web app signs in with.
        /// </summary>
        private AccountSettings Account(String LocalPart)

            => new (JID.Parse($"{LocalPart}@{xmpp!.Domain}"),
                    "pw",
                    xmpp.Uri.ToString(),
                    AllowInsecure: true);

        private static async Task Until(Func<Boolean> Condition, String What)
        {
            Assert.That(await XMPPServer.WaitUntilAsync(Condition, TimeSpan.FromSeconds(20)),
                        Is.True,
                        $"Timeout while waiting for: {What}");
        }

        /// <summary>
        /// A second client, straight off the library, standing in for whatever
        /// the contact really uses.
        /// </summary>
        private XMPPClient ClientFor(String LocalPart)

            => new (new XMPPConnection(JID.Parse($"{LocalPart}@{xmpp!.Domain}"),
                                       "pw",
                                       xmpp.Uri));

        private const String WebUser      = "admin";
        private const String WebPassword  = "correct-horse-battery-staple";

        /// <summary>
        /// A browser signed in to the web page, for the one thing that only
        /// happens on a route: opening a conversation.
        /// </summary>
        private async Task<HttpClient> BrowserAsync()
        {

            Assert.That(await api!.CreateUserIfNotExists(
                                   User_Id.Parse(WebUser),
                                   I18NString.Create(WebUser),
                                   SimpleEMailAddress.Parse($"{WebUser}@localhost"),
                                   Password:                  WebPassword,
                                   IsAuthenticated:           true,
                                   SkipNewUserEMail:          true,
                                   SkipNewUserNotifications:  true,
                                   SkipDefaultNotifications:  true
                               ),
                        Is.Not.Null,
                        "the account the browser signs in as");

            var browser = new HttpClient(new HttpClientHandler {
                                             CookieContainer    = new CookieContainer(),
                                             UseCookies         = true,
                                             AllowAutoRedirect  = false
                                         }) {
                              BaseAddress = new Uri($"http://127.0.0.1:{web!.TCPPort}/"),
                              Timeout     = TimeSpan.FromSeconds(30)
                          };

            var signIn = await browser.PostAsync(
                                   "api/auth/login",
                                   new StringContent(
                                       new JObject(new JProperty("login",    WebUser),
                                                   new JProperty("password", WebPassword)).ToString(),
                                       Encoding.UTF8,
                                       "application/json"
                                   )
                               );

            Assert.That(signIn.IsSuccessStatusCode, Is.True, "the sign-in");

            return browser;

        }

        #endregion


        #region OpeningAConversation_AsksForTheDeviceListInAdvance()

        /// <summary>
        /// Opening a chat asks who the other side's devices are - so that the
        /// first encrypted message does not wait for the answer.
        /// </summary>
        /// <remarks>
        /// The round trip is the same one the sending path would make. What
        /// differs is who waits for it: a history being drawn, or somebody who
        /// has pressed send and watches nothing happen for up to the IQ
        /// timeout. Which answer comes back does not matter here - Alice does
        /// no OMEMO in this test, and "publishes nothing" is an answer like
        /// any other.
        /// </remarks>
        [Test]
        public async Task OpeningAConversation_AsksForTheDeviceListInAdvance()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            await Until(() => api.Client?.OmemoAnnounced == true,
                        "the web app to announce its OMEMO device");

            var aliceJid = JID.Parse($"alice@{xmpp!.Domain}");

            Assert.That(api.Client!.Connection.OmemoDeviceLists.Get(aliceJid), Is.Null,
                        "nobody has asked about Alice yet, so this is the wrong state to measure");

            using var browser = await BrowserAsync();

            var opened = await browser.GetAsync($"api/v1/chats/{Uri.EscapeDataString(aliceJid.ToString())}/messages");

            Assert.That(opened.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                        await opened.Content.ReadAsStringAsync());

            await Until(() => api.Client.Connection.OmemoDeviceLists.Get(aliceJid) is not null,
                        "Alice's device list to be asked for while the conversation opens");

        }

        #endregion


        #region AnEncryptedMessage_ArrivesWithItsLockOn()

        /// <summary>
        /// Alice writes encrypted; the conversation on the page shows it, says
        /// it was encrypted, and the server never saw the words.
        /// </summary>
        /// <remarks>
        /// The last of those three is the one that makes the other two worth
        /// anything. Without it this test would pass just as well if the
        /// message had travelled in the clear beside a lock drawn on it.
        /// </remarks>
        [Test]
        public async Task AnEncryptedMessage_ArrivesWithItsLockOn()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            // Announced and not merely switched on: OMEMO is on three round
            // trips before this device stands in the account's own list.
            await Until(() => api.Client?.OmemoAnnounced == true,
                        "the web app to announce its OMEMO device");

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();

                Assert.That(await alice.EnableOmemoAsync(), Is.True,
                            "Alice could not switch OMEMO on.");

                const String secret = "Shall we meet at eight?";

                var sent = await alice.SendEncryptedMessageAsync(JID.Parse($"me@{xmpp!.Domain}"), secret);

                Assert.That(sent.Skipped, Is.Empty,
                            "Not every device could read along: " +
                            String.Join(", ", sent.Skipped.Select(device => $"{device.Jid}/{device.DeviceId}: {device.Reason}")));

                await Until(() => Message() is not null, "the decrypted message in the chat store");

                var message = Message()!;

                Assert.Multiple(() =>
                {

                    Assert.That(message.Body,       Is.EqualTo(secret));
                    Assert.That(message.Direction,  Is.EqualTo(MessageDirection.Incoming));
                    Assert.That(message.Chat,       Is.EqualTo(JID.Parse($"alice@{xmpp.Domain}")),
                                "it belongs in the conversation with Alice and nowhere else");

                    Assert.That(message.Encrypted,  Is.True,
                                "the line does not say how it arrived");
                    Assert.That(message.Identity,   Is.EqualTo(OmemoIdentityCheck.New),
                                "Alice's device was supposedly known here already");

                });

                // And the check without which none of the above means anything.
                var stanzas = xmpp.Sessions.SelectMany(session => session.Received.Concat(session.Sent)).ToList();

                Assert.Multiple(() =>
                {

                    Assert.That(stanzas.Any(stanza => stanza.Contains(secret, StringComparison.Ordinal)),
                                Is.False,
                                "the words stand in a stanza the server has seen");

                    Assert.That(stanzas.Any(stanza => stanza.Contains("urn:xmpp:omemo:2", StringComparison.Ordinal)),
                                Is.True,
                                "nothing encrypted went over the wire at all - then this test is measuring something else");

                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        #endregion

        #region APlainMessage_CarriesNoLock()

        /// <summary>
        /// The same path without encryption, so that the lock is known to mean
        /// something.
        /// </summary>
        /// <remarks>
        /// Written because the test above would pass even if <c>Encrypted</c>
        /// were true for every message that ever arrives - and then the lock
        /// would say nothing at all while looking like it did.
        /// </remarks>
        [Test]
        public async Task APlainMessage_CarriesNoLock()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            // Announced and not merely switched on: OMEMO is on three round
            // trips before this device stands in the account's own list.
            await Until(() => api.Client?.OmemoAnnounced == true,
                        "the web app to announce its OMEMO device");

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();

                await alice.SendMessageAsync(JID.Parse($"me@{xmpp!.Domain}"), "In the clear.");

                await Until(() => Message() is not null, "the message in the chat store");

                var message = Message()!;

                Assert.Multiple(() =>
                {
                    Assert.That(message.Body,       Is.EqualTo("In the clear."));
                    Assert.That(message.Encrypted,  Is.False);
                    Assert.That(message.Identity,   Is.Null);
                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        #endregion

        #region AKeptStore_KeepsTheFingerprintAcrossAStart()

        /// <summary>
        /// The keys survive the process - which is the whole reason they are on
        /// disk.
        /// </summary>
        /// <remarks>
        /// A device whose fingerprint changes at every start is a device nobody
        /// can ever compare anything with, and blind trust before verification
        /// rests entirely on the verification being possible later. So the
        /// store is written once, read again by a second API against the same
        /// directory, and the fingerprint has to be the one from before.
        /// </remarks>
        [Test]
        public async Task AKeptStore_KeepsTheFingerprintAcrossAStart()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            // Announced and not merely switched on: OMEMO is on three round
            // trips before this device stands in the account's own list.
            await Until(() => api.Client?.OmemoAnnounced == true, "the first start to announce its device");

            var first  = api.Client!.Omemo!.Fingerprint;
            var device = api.Client.Omemo.Identity.DeviceId;

            await api.Client.DisposeAsync();

            // A second API on the same private directory - what a restart is,
            // as far as the keys are concerned.
            var second = new XMPPWebAPI(
                             web!,
                             new AccountFile(Path.Combine(root, "xmpp-account.json")),
                             RootPath:        HTTPPath.Parse("/api2"),
                             OmemoDirectory:  Path.Combine(root, "omemo"),
                             DataDirectory:   root
                         );

            try
            {

                await second.LoadDatabase();
                await second.ApplyAccountAsync(Account("me"), Save: false);

                // Announced and not merely switched on: OMEMO is on three round
                // trips before this device stands in the account's own list.
                await Until(() => second.Client?.OmemoAnnounced == true, "the second start to announce its device");

                Assert.Multiple(() =>
                {
                    Assert.That(second.Client!.Omemo!.Fingerprint,          Is.EqualTo(first),
                                "a new fingerprint at every start makes every comparison worthless");
                    Assert.That(second.Client.Omemo.Identity.DeviceId,      Is.EqualTo(device),
                                "and a new device number leaves the old one in the list forever");
                });

            }
            finally
            {

                if (second.Client is not null)
                    await second.Client.DisposeAsync();

            }

        }

        #endregion

        #region WhatWasSentEncryptedWhileAway_IsReadAfterAStart(KnownToEachOther)

        /// <summary>
        /// Alice writes encrypted while the web app is not running. The server
        /// keeps it and hands it over at the next start - and then it has to be
        /// readable.
        /// </summary>
        /// <remarks>
        /// <b>What was held is delivered on the first presence</b>, and that
        /// goes out before the connection counts as connected. Keys that are
        /// only fetched once it does come too late: the message has been
        /// looked at by then, nobody could read it, and the server has struck
        /// it off. It is not delivered a second time.
        ///
        /// Both ways a message can come: over a session that exists, and with
        /// the key exchange that founds one.
        /// </remarks>
        [Test]
        public async Task WhatWasSentEncryptedWhileAway_IsReadAfterAStart([Values] Boolean KnownToEachOther)
        {

            var me = JID.Parse($"me@{xmpp!.Domain}");

            await api!.ApplyAccountAsync(Account("me"), Save: false);
            await Until(() => api.Client?.OmemoAnnounced == true, "the first start to announce its device");

            var alice   = ClientFor("alice");
            var second  = new XMPPWebAPI(
                              web!,
                              new AccountFile(Path.Combine(root, "xmpp-account.json")),
                              RootPath:        HTTPPath.Parse("/api2"),
                              OmemoDirectory:  Path.Combine(root, "omemo"),
                              DataDirectory:   root
                          );

            try
            {

                await alice.ConnectAsync();
                Assert.That(await alice.EnableOmemoAsync(), Is.True, "Alice could not switch OMEMO on.");

                if (KnownToEachOther)
                {
                    await alice.SendEncryptedMessageAsync(me, "Are you there?");
                    await Until(() => Message()?.Body == "Are you there?", "the message before the stop");
                }

                await api.Client!.DisposeAsync();
                await Until(() => !xmpp.Sessions.Any(session => session.FullJid?.StartsWith($"{me}/", StringComparison.Ordinal) == true), "the server to see the web app go");

                String[] said = ["Gone already?", "Then until tomorrow."];

                foreach (var line in said)
                    Assert.That((await alice.SendEncryptedMessageAsync(me, line)).Skipped, Is.Empty);

                await Until(() => xmpp.GetAccount(me.ToString())!.OfflineMessages.Count == said.Length,
                            "the server to have put both aside");

                await second.LoadDatabase();
                await second.ApplyAccountAsync(Account("me"), Save: false);
                await Until(() => second.Client?.OmemoAnnounced == true, "the second start to announce its device");

                IReadOnlyList<ChatMessage> Lines()
                {
                    second.Chats.TrySnapshot(JID.Parse($"alice@{xmpp.Domain}"), out _, out _, out var messages);
                    return messages ?? [];
                }

                await Until(() => Lines().Count == said.Length, "what was said while the web app was away");

                Assert.Multiple(() =>
                {
                    Assert.That(Lines().Select(line => line.Body), Is.EqualTo(said));
                    Assert.That(Lines().All(line => line.Encrypted), Is.True);
                });

            }
            finally
            {

                await alice.DisposeAsync();

                if (second.Client is not null)
                    await second.Client.DisposeAsync();

            }

        }

        #endregion

        #region AChangedIdentityKey_IsSaidOutLoud()

        /// <summary>
        /// A device that has written before turns up with another key: the
        /// message is refused, and the page is told - with both fingerprints in
        /// it.
        /// </summary>
        /// <remarks>
        /// <b>The half blind trust is paid for with.</b> Reading the first
        /// message from a device without a fingerprint comparison is a trade
        /// against noticing a change afterwards; without this, such a device
        /// simply stops arriving, and from the outside that is what nobody
        /// writing looks like.
        ///
        /// The notice is checked for both fingerprints and not merely for
        /// existing. The one on file is the one somebody may once have read out
        /// to the person at the other end, and a warning naming only the new key
        /// says "something changed" while leaving the reader no way to find out
        /// what.
        ///
        /// The case is set up by seeding the key store before this side ever
        /// opens it - which is also the only way round: nothing in the running
        /// program can put a wrong key on file, and that is the point of it.
        /// </remarks>
        [Test]
        public async Task AChangedIdentityKey_IsSaidOutLoud()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();
                await alice.EnableOmemoAsync();

                // A key that is not Alice's, on file for exactly Alice's device.
                // She knows nothing of it and writes in good faith, which is how
                // the case looks from both ends.
                var onFile = OmemoIdentity.Create().PublicIdentityKey;

                Directory.CreateDirectory(Path.Combine(root, "omemo"));

                new OmemoFileStore(Path.Combine(root, "omemo", ChatArchivePaths.SafeName($"me@{xmpp!.Domain}") + ".json")).
                    RecordIdentity($"alice@{xmpp.Domain}",
                                   alice.Omemo!.Identity.DeviceId,
                                   onFile);

                // And only now does this side start, on that store.
                await api!.ApplyAccountAsync(Account("me"), Save: false);

                // Announced and not merely switched on: OMEMO is on three round
                // trips before this device stands in the account's own list -
                // and of all the tests here this is the one that notices. Alice
                // is connected and encrypting already, and what she encrypts to
                // is whatever that list says when she sends, two lines down. On
                // "is it on" she reads it before anything stands in it, so
                // there is nothing to encrypt to, nothing arrives, and the
                // notice this test waits for never comes - a delay of a second
                // and a half between the fetch and the publication is enough to
                // see it happen.
                await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

                await alice.SendEncryptedMessageAsync(JID.Parse($"me@{xmpp.Domain}"), "Shall we meet at eight?");

                var notice = await Notice();

                Assert.That(notice, Is.Not.Null, "nothing was said about the changed key");

                var text = notice!.Value<String>("text") ?? "";

                Assert.Multiple(() =>
                {

                    Assert.That(notice.Value<String>("level"), Is.EqualTo("warning"));

                    Assert.That(text, Does.Contain($"alice@{xmpp.Domain}"));

                    Assert.That(text, Does.Contain(Groups(Convert.ToHexString(onFile).ToLowerInvariant())),
                                "the fingerprint on file - the one somebody may have compared");

                    Assert.That(text, Does.Contain(Groups(alice.Omemo.Fingerprint)),
                                "and the one the device reports with now");

                });

                // Saying so is not accepting: no line appears in any chat.
                Assert.That(Message(), Is.Null, "the refused message was shown anyway");

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        /// <summary>
        /// The first "notice" the API published, or null if none came within
        /// the waiting time.
        /// </summary>
        /// <remarks>
        /// <b>The token is not a nicety, it is the only way out.</b> The event
        /// source replays its history and then subscribes to the live stream -
        /// it is a Server-Sent Events feed, so of course it does not end. A
        /// reader that only ever breaks out when it has found what it wanted
        /// hangs forever on the case where the event never comes, which is
        /// exactly the case a test has to be able to fail on.
        /// </remarks>
        private async Task<JObject?> Notice()
        {

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            try
            {

                await foreach (var published in api!.Events.GetAllEventsGreater("test", 0, deadline.Token))
                {
                    if (published.Subevent == "notice")
                        return published.Data;
                }

            }
            catch (OperationCanceledException)
            {
                // Nothing came. The caller says what that means.
            }

            return null;

        }

        /// <summary>
        /// A fingerprint as the notice writes it.
        /// </summary>
        private static String Groups(String Fingerprint)

            => String.Join(' ',
                           Enumerable.Range(0, (Fingerprint.Length + 7) / 8)
                                     .Select(group => Fingerprint.Substring(group * 8,
                                                                            Math.Min(8, Fingerprint.Length - group * 8))));

        #endregion

        #region WritingToSomebodyWithOmemo_GoesOutEncrypted()

        /// <summary>
        /// The app writes; Alice reads it decrypted, and the server never saw
        /// the words.
        /// </summary>
        /// <remarks>
        /// The sending half of everything the receiving tests check. The line
        /// the page keeps has to say it went encrypted, because a sent line
        /// with no lock and a sent line with one are the difference between
        /// "they can read this" and "so can their server".
        /// </remarks>
        [Test]
        public async Task WritingToSomebodyWithOmemo_GoesOutEncrypted()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();
                await alice.EnableOmemoAsync();

                await api!.ApplyAccountAsync(Account("me"), Save: false);

                // Announced and not merely switched on: OMEMO is on three round
                // trips before this device stands in the account's own list.
                await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

                XMPPMessage? atAlice = null;
                alice.OnEncryptedMessage += (timestamp, sender, message, _, ct) => { atAlice = message; return Task.CompletedTask; };

                const String secret = "Eight suits me.";

                var written = await Send($"alice@{xmpp!.Domain}", secret);

                Assert.Multiple(() =>
                {
                    Assert.That(written.Direction,  Is.EqualTo(MessageDirection.Outgoing));
                    Assert.That(written.Body,       Is.EqualTo(secret));
                    Assert.That(written.Encrypted,  Is.True,
                                "the line the page keeps does not say it went encrypted");
                });

                await Until(() => atAlice is not null, "the message at Alice");

                Assert.That(atAlice!.Body, Is.EqualTo(secret));

                var stanzas = xmpp.Sessions.SelectMany(session => session.Received.Concat(session.Sent)).ToList();

                Assert.That(stanzas.Any(stanza => stanza.Contains(secret, StringComparison.Ordinal)),
                            Is.False,
                            "the words stand in a stanza the server has seen");

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        #endregion

        #region AnEncryptedAnswer_IsAnAnswerBothWays()

        /// <summary>
        /// XEP-0461 under OMEMO, in both directions: an encrypted answer that
        /// arrives keeps its quotation beside its text, and one this app sends
        /// carries its reference where only the reader can see it.
        /// </summary>
        /// <remarks>
        /// Until now an encrypted answer came in as one line with the quoted
        /// lines in the middle of its text, and went out as quoted lines with
        /// no reference at all - the library neither read the &lt;reply/&gt;
        /// from inside the envelope nor put one there.
        /// </remarks>
        [Test]
        public async Task AnEncryptedAnswer_IsAnAnswerBothWays()
        {

            var alice = ClientFor("alice");

            try
            {

                // The app's device first, as AnEncryptedMessage_ArrivesWithItsLockOn
                // has it: Alice learns whom she can encrypt to when she switches
                // OMEMO on, and a device announced after that may be one she
                // does not know of yet - her first line then reaches nobody
                // here, now and then, depending on who was quicker. Which is
                // also why the wait below is for the announcement and not for
                // OMEMO being on: on is true three round trips earlier - a
                // fetch and two publications - so waiting for that left open
                // the very window this ordering is here to close.
                await api!.ApplyAccountAsync(Account("me"), Save: false);
                await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

                await alice.ConnectAsync();
                await alice.EnableOmemoAsync();

                var me    = JID.Parse($"me@{xmpp!.Domain}");
                var peer  = JID.Parse($"alice@{xmpp.Domain}");

                // Alice asks, the app answers.
                var asked = await alice.SendEncryptedMessageAsync(me, "Shall we meet at eight?");

                await Until(() => Message()?.Body == "Shall we meet at eight?", "her question in the chat store");

                var question = Message()!;

                XMPPMessage? atAlice = null;
                alice.OnEncryptedMessage += (timestamp, sender, message, _, ct) => { atAlice = message; return Task.CompletedTask; };

                var (sent, refusal) = await api.SendToAsync(peer, "Eight is fine", question);

                Assert.That(sent, Is.Not.Null, refusal);

                var answer = sent!;

                await Until(() => atAlice is not null, "the answer at Alice");

                // And Alice answers the answer.
                await alice.SendEncryptedReplyAsync(me,
                                                    "See you there",
                                                    answer.Id,
                                                    me,
                                                    quotedText: "Eight is fine");

                await Until(() => Message()?.Body == "See you there", "her answer in the chat store");

                var hers     = Message()!;

                var messages = xmpp.Sessions
                                   .SelectMany(session => session.Received.Concat(session.Sent))
                                   .Where     (frame   => frame.StartsWith("<message", StringComparison.Ordinal))
                                   .ToList();

                Assert.Multiple(() =>
                {

                    Assert.That(question.Id,            Is.EqualTo(asked.MessageId));

                    Assert.That(answer.Encrypted,       Is.True);
                    Assert.That(answer.RepliesTo,       Is.EqualTo(question.Id));

                    Assert.That(atAlice!.RepliesTo?.Id, Is.EqualTo(question.Id),
                                "The encrypted answer from here arrived as one that answers nothing.");
                    Assert.That(atAlice.Text,           Is.EqualTo("Eight is fine"));
                    Assert.That(atAlice.Quote,          Is.EqualTo("> Shall we meet at eight?\n"));

                    Assert.That(hers.Encrypted,         Is.True);
                    Assert.That(hers.RepliesTo,         Is.EqualTo(answer.Id),
                                "Her encrypted answer arrived here as one that answers nothing.");
                    Assert.That(hers.Quote,             Is.EqualTo("> Eight is fine\n"),
                                "The quotation of her answer was left in its text.");

                    Assert.That(messages.Any(frame => frame.Contains("urn:xmpp:reply:0", StringComparison.Ordinal)),
                                Is.False,
                                "A reference stood beside the encryption, in the clear.");

                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        #endregion

        #region AnEncryptedLine_IsCorrectedAndTakenBackEncrypted_BothWays()

        /// <summary>
        /// XEP-0308 and XEP-0424 under OMEMO, in both directions: an encrypted
        /// line can be corrected and taken back from here, and a correction or
        /// a retraction that arrives encrypted does what it says.
        /// </summary>
        /// <remarks>
        /// Until now an encrypted line could not be edited at all - the only
        /// correction this app could send went in the clear, carrying the
        /// encrypted words - and the far end's encrypted correction arrived as
        /// a second line, its retraction as a line with the fallback sentence.
        /// Nothing about which line was meant may stand on the wire either.
        /// </remarks>
        [Test]
        public async Task AnEncryptedLine_IsCorrectedAndTakenBackEncrypted_BothWays()
        {

            var alice = ClientFor("alice");

            try
            {

                // The app's device first, as AnEncryptedMessage_ArrivesWithItsLockOn
                // has it: Alice learns whom she can encrypt to when she switches
                // OMEMO on, and a device announced after that may be one she
                // does not know of yet - her first line then reaches nobody
                // here, now and then, depending on who was quicker. Which is
                // also why the wait below is for the announcement and not for
                // OMEMO being on: on is true three round trips earlier - a
                // fetch and two publications - so waiting for that left open
                // the very window this ordering is here to close.
                await api!.ApplyAccountAsync(Account("me"), Save: false);
                await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

                await alice.ConnectAsync();
                await alice.EnableOmemoAsync();

                var me    = JID.Parse($"me@{xmpp!.Domain}");
                var peer  = JID.Parse($"alice@{xmpp.Domain}");

                var atAlice = new List<XMPPMessage>();
                alice.OnEncryptedMessage += (timestamp, sender, message, _, ct) => { lock (atAlice) atAlice.Add(message); return Task.CompletedTask; };

                // Her line, corrected by her.
                var hers = await alice.SendEncryptedMessageAsync(me, "Shall we meat at eight?");
                await Until(() => Lines().Count == 1, "her line");

                await alice.SendEncryptedCorrectionAsync(me, "Shall we meet at eight?", hers.MessageId!);
                await Until(() => Lines().Single().Corrected, "her correction");

                // A moment for anything that would hear the same message twice.
                await Task.Delay(TimeSpan.FromMilliseconds(500));

                var herCorrected = Lines().Single();

                // Our line, corrected and then taken back from here.
                var ours = await Send(peer.ToString(), "Eight is fien");
                await Until(() => { lock (atAlice) return atAlice.Count == 1; }, "our line at Alice");

                var (corrected, notCorrected) = await api.CorrectAsync(peer, "Eight is fine");
                Assert.That(corrected, Is.Not.Null, notCorrected);
                await Until(() => { lock (atAlice) return atAlice.Count == 2; }, "our correction at Alice");

                var (taken, notTaken) = await api.TakeBackAsync(peer, ours.Id);
                Assert.That(taken, Is.Not.Null, notTaken);
                await Until(() => { lock (atAlice) return atAlice.Count == 3; }, "our retraction at Alice");

                // And she takes hers back.
                await alice.SendEncryptedRetractionAsync(me, hers.MessageId!);
                await Until(() => Lines().First().Retracted, "her retraction");

                var lines    = Lines();
                var messages = xmpp.Sessions
                                   .SelectMany(session => session.Received.Concat(session.Sent))
                                   .Where     (frame   => frame.StartsWith("<message", StringComparison.Ordinal))
                                   .ToList();

                api.Chats.Snapshot(out var chats);

                Assert.Multiple(() =>
                {

                    Assert.That(herCorrected.Body,       Is.EqualTo("Shall we meet at eight?"));
                    Assert.That(herCorrected.Encrypted,  Is.True,
                                "Her encrypted correction took the lock off her line - the decrypted " +
                                "message was filed a second time as a plain one.");

                    Assert.That(chats.Select(chat => chat.Jid.ToString()), Is.EqualTo(new[] { peer.ToString() }),
                                "A conversation was opened that is not the one with Alice.");

                    Assert.That(lines, Has.Count.EqualTo(2),
                                "A correction or a retraction stood as a line of its own.");

                    Assert.That(lines[0].Id,         Is.EqualTo(hers.MessageId));
                    Assert.That(lines[0].Corrected,  Is.True);
                    Assert.That(lines[0].Retracted,  Is.True, "her encrypted retraction did nothing here");

                    Assert.That(corrected!.Id,        Is.EqualTo(ours.Id), "our corrected line took another id");
                    Assert.That(corrected.Body,       Is.EqualTo("Eight is fine"));
                    Assert.That(corrected.Encrypted,  Is.True);

                    Assert.That(lines[1].Retracted,  Is.True);

                    Assert.That(atAlice[1].ReplacesId, Is.EqualTo(ours.Id),
                                "our encrypted correction arrived as a line that replaces nothing");
                    Assert.That(atAlice[1].Body,       Is.EqualTo("Eight is fine"));
                    Assert.That(atAlice[2].RetractsId, Is.EqualTo(ours.Id),
                                "our encrypted retraction arrived as a line that takes nothing back");

                    Assert.That(messages.Any(frame => frame.Contains(MessageCorrection.Namespace, StringComparison.Ordinal) ||
                                                      frame.Contains(MessageRetraction.Namespace, StringComparison.Ordinal)),
                                Is.False,
                                "Which line was corrected or taken back stood beside the encryption, in the clear.");

                    Assert.That(messages.Any(frame => frame.Contains("Eight is fine", StringComparison.Ordinal)),
                                Is.False,
                                "The corrected words stand in a stanza the server has seen.");

                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        /// <summary>
        /// The lines of the one conversation, oldest first.
        /// </summary>
        private IReadOnlyList<ChatMessage> Lines()
        {

            api!.Chats.Snapshot(out var chats);

            if (chats.Count == 0 ||
                !api.Chats.TrySnapshot(chats[0].Jid, out _, out _, out var messages))
            {
                return [];
            }

            return messages;

        }

        #endregion

        #region ALineInTheClear_SaysWhy_AndSaysItOnce()

        /// <summary>
        /// A message that was meant to be encrypted and went out unencrypted
        /// says so on the page - once for the conversation, not once per
        /// message.
        /// </summary>
        /// <remarks>
        /// The decision itself is right and is tested next door: most of the
        /// world does no OMEMO, and a program that refuses to write to them is
        /// no use. What was missing is that anybody is told. Until now it
        /// stood in the server's log, where whoever is typing never looks.
        ///
        /// The second half of the test is the part that would otherwise go
        /// wrong by itself: a notice is a toast that disappears after a few
        /// seconds, so one per message is a column of them nobody reads, and
        /// the missing lock on each line is what carries the truth from the
        /// second message onwards.
        /// </remarks>
        [Test]
        public async Task ALineInTheClear_SaysWhy_AndSaysItOnce()
        {

            var alice = ClientFor("alice");

            try
            {

                // Connected, and no OMEMO: nothing to encrypt to, and the
                // server says so rather than staying silent.
                await alice.ConnectAsync();

                await api!.ApplyAccountAsync(Account("me"), Save: false);

                await Until(() => api.Client?.OmemoAnnounced == true,
                            "the web app to announce its OMEMO device");

                var to      = $"alice@{xmpp!.Domain}";

                var first   = await Send(to, "In the clear, then.");
                var second  = await Send(to, "And once more.");

                var said    = await NoticesAbout("unencrypted", TimeSpan.FromSeconds(2));

                Assert.Multiple(() =>
                {

                    Assert.That(first.Encrypted,  Is.False);
                    Assert.That(second.Encrypted, Is.False);

                    Assert.That(said, Has.Count.EqualTo(1),
                                $"two messages in the clear, and the page was told {said.Count} times");

                    Assert.That(said.FirstOrDefault()?.Value<String>("level"),
                                Is.EqualTo("warning"),
                                "a message that went out unencrypted is not an aside");

                    Assert.That(said.FirstOrDefault()?.Value<String>("text") ?? "",
                                Does.Contain(to),
                                "the sentence does not say who it is about");

                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        #endregion

        #region TurningEncryptionOff_SaysNothing()

        /// <summary>
        /// What somebody chose themselves is not news.
        /// </summary>
        /// <remarks>
        /// The sentence next door is for the message that was meant to go
        /// encrypted and could not. Turning the switch off for a conversation
        /// is the other thing entirely - a decision, made on the page, by the
        /// person the notice would be shown to.
        /// </remarks>
        [Test]
        public async Task TurningEncryptionOff_SaysNothing()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();

                Assert.That(await alice.EnableOmemoAsync(), Is.True,
                            "Alice could not switch OMEMO on.");

                await api!.ApplyAccountAsync(Account("me"), Save: false);

                await Until(() => api.Client?.OmemoAnnounced == true,
                            "the web app to announce its OMEMO device");

                var peer = JID.Parse($"alice@{xmpp!.Domain}");

                api.Chats.SetEncryption(peer, false);

                var written = await Send(peer.ToString(), "Deliberately in the clear.");

                var said    = await NoticesAbout("unencrypted", TimeSpan.FromSeconds(2));

                Assert.Multiple(() =>
                {

                    Assert.That(written.Encrypted, Is.False);

                    Assert.That(said, Is.Empty,
                                "the page was told about a decision it made itself");

                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        #endregion

        #region WritingToSomebodyWithoutOmemo_GoesOutInTheClear()

        /// <summary>
        /// Nobody at the far end does OMEMO: the message goes in the clear, and
        /// the line says so by carrying no lock.
        /// </summary>
        /// <remarks>
        /// <b>The case that must not become a refusal.</b> Most of the world
        /// does not do OMEMO; a client that could not write to them would be a
        /// client nobody uses. What it must also not become is a silent
        /// success - hence the lock per line rather than per conversation.
        /// </remarks>
        [Test]
        public async Task WritingToSomebodyWithoutOmemo_GoesOutInTheClear()
        {

            var alice = ClientFor("alice");

            try
            {

                // Connected, and no OMEMO: there is no device list to fetch and
                // nothing to encrypt to.
                await alice.ConnectAsync();

                await api!.ApplyAccountAsync(Account("me"), Save: false);

                // Announced and not merely switched on: OMEMO is on three round
                // trips before this device stands in the account's own list.
                await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

                XMPPMessage? atAlice = null;
                alice.OnMessage += (timestamp, sender, message, ct) => { atAlice = message; return Task.CompletedTask; };

                var written = await Send($"alice@{xmpp!.Domain}", "In the clear, then.");

                Assert.That(written.Encrypted, Is.False,
                            "a line that went in the clear must not wear a lock");

                await Until(() => atAlice is not null, "the plain message at Alice");

                Assert.That(atAlice!.Body, Is.EqualTo("In the clear, then."));

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        #endregion

        #region ANeverEncryptedChat_IsNotDowngradedOnASilentAnswer()

        /// <summary>
        /// The far end could not be encrypted to and nothing says they are
        /// unable to read encryption: the message is not sent at all.
        /// </summary>
        /// <remarks>
        /// <b>The other half of the test above, and the harder half to see.</b>
        /// There, Alice does no OMEMO, her server says so, and in the clear is
        /// where the message belongs. Here her device-list node holds something
        /// this program cannot read - so the node is there, she is plainly doing
        /// OMEMO with somebody, and all this side knows is that it did not find
        /// out. The two used to end in the same place: the encryption reached
        /// nobody, so out it went unencrypted.
        ///
        /// <b>Which is the downgrade, and it was reachable from outside.</b> The
        /// refusal for a conversation that had been encrypted before did not
        /// cover this one, because nothing in it ever was - and it is the first
        /// message of a new conversation, which is the one that says what the
        /// conversation is for. Holding up a single stanza long enough was
        /// enough to get it, and it looked to both sides like an ordinary
        /// message.
        ///
        /// An unreadable list is the quickest way to produce the state through a
        /// real server; a server that takes longer than ten seconds to answer
        /// produces the same one, and both arrive here as the same value - see
        /// PepLookup, and the Ratatoskr tests that hold the timeout itself.
        /// </remarks>
        [Test]
        public async Task ANeverEncryptedChat_IsNotDowngradedOnASilentAnswer()
        {

            // Alice's device list, in a dialect this program does not read. She
            // is not connected and does not need to be: what answers is the
            // node, and the node is hers.
            xmpp!.GetAccount($"alice@{xmpp.Domain}")!
                 .PublishPepItem(OmemoDeviceList.Node,
                                 OmemoDeviceList.ItemId,
                                 "<devices xmlns='urn:xmpp:omemo:1'><device id='4711'/></devices>");

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            // Announced and not merely switched on: OMEMO is on three round
            // trips before this device stands in the account's own list.
            await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

            var peer = JID.Parse($"alice@{xmpp.Domain}");

            var (message, refusal) = await api.SendToAsync(peer, "Eight at the station, then.");

            Assert.Multiple(() =>
            {

                Assert.That(message, Is.Null,
                            "the message was sent although nothing said Alice cannot read an " +
                            "encrypted one - and in the clear is how it went");

                Assert.That(Lines(), Is.Empty,
                            "and a line nobody sent stands in the conversation");

                // A refusal has to be actionable or it is an obstacle. The
                // likeliest cause is a server that was slow, so the retry is
                // named - and the switch, for the client that is broken for
                // good.
                Assert.That(refusal, Does.Contain("Try again"),
                            "the refusal does not say the one thing that usually helps");

                Assert.That(refusal, Does.Contain("encryption off"),
                            "nor the way out for a contact whose client stays broken");

            });

        }

        #endregion

        #region ARetractionOfAnEncryptedLine_IsNotNamedInTheClearOnASilence()

        /// <summary>
        /// The encrypted retraction reached nobody and nothing says it could
        /// not have been read: the line stays, and its name does not go on the
        /// wire.
        /// </summary>
        /// <remarks>
        /// <b>A retraction carries no words, which is why it used to go in the
        /// clear whenever the encrypted one did not get through.</b> It does
        /// carry the id of the line it takes back, though - and that line went
        /// encrypted. Which message in this conversation was withdrawn is the
        /// shape of the conversation around words that were not said in the
        /// clear, and the library puts the &lt;retract/&gt; inside the envelope
        /// for exactly that reason.
        ///
        /// The weighing behind the fallback - better the name on the wire than
        /// a line that can never be taken back - holds where no encrypted
        /// retraction can ever get through. It does not hold for an answer that
        /// merely did not arrive, because the next attempt usually gets
        /// through; and it is the same delayed stanza that the sending policy
        /// refuses to reward, so rewarding it here would have left the trick
        /// one door.
        /// </remarks>
        [Test]
        public async Task ARetractionOfAnEncryptedLine_IsNotNamedInTheClearOnASilence()
        {

            // Alice's device list, in a dialect this program does not read -
            // so her devices stay unknown rather than known to be absent.
            xmpp!.GetAccount($"alice@{xmpp.Domain}")!
                 .PublishPepItem(OmemoDeviceList.Node,
                                 OmemoDeviceList.ItemId,
                                 "<devices xmlns='urn:xmpp:omemo:1'><device id='4711'/></devices>");

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            // Announced and not merely switched on: OMEMO is on three round
            // trips before this device stands in the account's own list.
            await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

            var peer = JID.Parse($"alice@{xmpp.Domain}");

            // A line that went encrypted, as the conversation remembers it.
            api.Chats.AddOutgoing(peer, "m1", "Forget I said that.", DateTimeOffset.UtcNow,
                                  Identity: OmemoIdentityCheck.Known);

            var (taken, refusal) = await api.TakeBackAsync(peer, "m1");

            Assert.Multiple(() =>
            {

                Assert.That(taken, Is.Null,
                            "the line was taken back although the only retraction that got out named " +
                            "it in the clear");

                Assert.That(api.Chats.Find(peer, "m1")?.Retracted, Is.False,
                            "and it is emptied here, so the retry the refusal offers is about a line " +
                            "this side has already thrown away");

                Assert.That(MessageFrames().Any(frame => frame.Contains(MessageRetraction.Namespace,
                                                                        StringComparison.Ordinal)),
                            Is.False,
                            "which line was taken back stood beside the encryption, in the clear");

                Assert.That(refusal, Does.Contain("try again"),
                            "the refusal does not name the one thing that usually helps");

            });

        }

        #endregion

        #region ARetractionGoesInTheClear_WhereTheFarEndSaysItHasNoOmemo()

        /// <summary>
        /// The far end publishes no OMEMO device: the plain retraction goes,
        /// and the line is taken back.
        /// </summary>
        /// <remarks>
        /// <b>The case the fallback was written for, and it has to stay.</b>
        /// Here no encrypted retraction will ever get through - Alice's server
        /// says there is no device list, and no amount of trying again changes
        /// that. The name of the line on the wire is then the lesser of the two
        /// evils, because the other one is a line that cannot be taken back at
        /// all.
        ///
        /// Which is why the refusal beside this one had to be narrowed rather
        /// than simply added: reading every unreadable retraction as a reason to
        /// refuse would have left regretted lines standing for everybody who
        /// does no OMEMO, and that is most of the world.
        /// </remarks>
        [Test]
        public async Task ARetractionGoesInTheClear_WhereTheFarEndSaysItHasNoOmemo()
        {

            // Alice has published nothing at all, which her server says plainly.
            await api!.ApplyAccountAsync(Account("me"), Save: false);

            // Announced and not merely switched on: OMEMO is on three round
            // trips before this device stands in the account's own list.
            await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

            var peer = JID.Parse($"alice@{xmpp!.Domain}");

            api.Chats.AddOutgoing(peer, "m1", "Forget I said that.", DateTimeOffset.UtcNow,
                                  Identity: OmemoIdentityCheck.Known);

            var (taken, refusal) = await api.TakeBackAsync(peer, "m1");

            Assert.Multiple(() =>
            {

                Assert.That(taken, Is.Not.Null,
                            refusal ?? "a line nobody will ever be able to take back encrypted was " +
                                       "left standing");

                Assert.That(api.Chats.Find(peer, "m1")?.Retracted, Is.True);

            });

            // Waited for and not looked up: sent is not yet received, and on a
            // busy machine the server had not got round to it.
            await Until(() => MessageFrames().Any(frame => frame.Contains(MessageRetraction.Namespace,
                                                                          StringComparison.Ordinal)),
                        "a retraction to get out - in neither form, the line stands at the far end");

        }

        #endregion

        /// <summary>
        /// Every message stanza the server has seen, in either direction.
        /// </summary>
        private IReadOnlyList<String> MessageFrames()

            => [.. xmpp!.Sessions
                        .SelectMany(session => session.Received.Concat(session.Sent))
                        .Where     (frame   => frame.StartsWith("<message", StringComparison.Ordinal))];

        #region AnAnnouncementThatFailed_IsMadeAgainOnTheNextConnection()

        /// <summary>
        /// The device list could not be published, so this device is not
        /// announced - and the next connection says so again rather than
        /// assuming it is done.
        /// </summary>
        /// <remarks>
        /// <b>What this is about is one word in the gate.</b> Switching OMEMO
        /// on is reached from every transition into Connected and leaves at
        /// once if there is nothing to do - and "nothing to do" used to mean
        /// "OMEMO is on". It can be on with this device in nobody's list: then
        /// what is written from here still goes out encrypted, and everybody
        /// who writes here first writes in the clear, because a contact
        /// encrypts to the devices they can see. Gated on "is it on", that
        /// state lasted the whole run of the program and nothing said so.
        ///
        /// The failure used here is the one worth having twice: this account's
        /// own node holds a list in a dialect this program cannot read - another
        /// client of the same person, one version apart. Publishing over it
        /// would displace whatever device stands in it, so nothing is published
        /// at all, and the state above is exactly what is left behind.
        /// </remarks>
        [Test]
        public async Task AnAnnouncementThatFailed_IsMadeAgainOnTheNextConnection()
        {

            var mine = $"me@{xmpp!.Domain}";

            xmpp.GetAccount(mine)!
                .PublishPepItem(OmemoDeviceList.Node,
                                OmemoDeviceList.ItemId,
                                "<devices xmlns='urn:xmpp:omemo:1'><device id='4711'/></devices>");

            await api!.ApplyAccountAsync(Account("me"), Save: false);
            await Until(() => api.Client is { OmemoEnabled: true, IsConnected: true }, "OMEMO to be switched on");

            // Waits out whatever the connection set off - the gate serialises
            // the two - and then asks once itself, which is what a second
            // connection would do.
            await api.SwitchOmemoOnAsync(api.Client!);

            Assert.Multiple(() =>
            {

                Assert.That(api.Client!.OmemoAnnounced, Is.False,
                            "this device counts as announced although nothing was published");

                Assert.That(api.Client!.OmemoEnabled, Is.True,
                            "OMEMO was switched off over a list that could not be read, which answers " +
                            "it by writing in the clear");

                Assert.That(OwnStoredList(), Does.Contain("urn:xmpp:omemo:1"),
                            "the unreadable list was published over, which displaces whatever device " +
                            "stood in it");

            });

            // The other client publishes something this one can read.
            xmpp.GetAccount(mine)!
                .PublishPepItem(OmemoDeviceList.Node,
                                OmemoDeviceList.ItemId,
                                $"<devices xmlns='{OmemoEncryptedElement.Namespace}'>" +
                                "<device id='4711'/></devices>");

            await api.SwitchOmemoOnAsync(api.Client!);

            Assert.Multiple(() =>
            {

                Assert.That(api.Client!.OmemoAnnounced, Is.True,
                            "a failed announcement was never made again, so nobody can encrypt to " +
                            "this device for as long as the program runs");

                Assert.That(OwnStoredList(), Does.Contain("4711"),
                            "and the device that was already in the list is gone from it");

                Assert.That(OwnStoredList(), Does.Contain(api.Client!.Omemo!.Identity.DeviceId.ToString()),
                            "while this one is still not in it");

            });

        }

        /// <summary>
        /// This account's own device list as the server keeps it.
        /// </summary>
        private String OwnStoredList()
        {

            var stored = xmpp!.GetAccount($"me@{xmpp.Domain}")!
                              .GetPepItems(OmemoDeviceList.Node, OmemoDeviceList.ItemId);

            return stored.Count == 1 ? stored[0].Payload : "";

        }

        #endregion

        #region TheSwitch_TurnsItOffAndIsRemembered()

        /// <summary>
        /// Turned off for one conversation, the message goes in the clear -
        /// and the setting is on disk, not in this process.
        /// </summary>
        /// <remarks>
        /// The switch exists for clients whose OMEMO is broken in ways no
        /// correctness here repairs. A switch that forgot would have to be
        /// found and set again every morning, which is a thing people stop
        /// doing.
        /// </remarks>
        [Test]
        public async Task TheSwitch_TurnsItOffAndIsRemembered()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();
                await alice.EnableOmemoAsync();

                await api!.ApplyAccountAsync(Account("me"), Save: false);

                // Announced and not merely switched on: OMEMO is on three round
                // trips before this device stands in the account's own list.
                await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

                var peer = JID.Parse($"alice@{xmpp!.Domain}");

                api.Chats.SetEncryption(peer, false);
                api.PlaintextChats!.Set(JID.Parse($"me@{xmpp.Domain}"), peer, true);

                XMPPMessage? atAlice = null;
                alice.OnMessage += (timestamp, sender, message, ct) => { atAlice = message; return Task.CompletedTask; };

                var written = await Send(peer.ToString(), "Your client is broken, so: in the clear.");

                Assert.That(written.Encrypted, Is.False,
                            "the switch was set and the message went encrypted anyway");

                await Until(() => atAlice is not null, "the plain message at Alice");

                // And a second start on the same directory finds it again.
                var again = new PlaintextChats(Path.Combine(root, "omemo", PlaintextChats.DefaultFileName));

                Assert.Multiple(() =>
                {
                    Assert.That(again.IsOff(JID.Parse($"me@{xmpp.Domain}"), peer), Is.True,
                                "the switch did not survive being read back");
                    Assert.That(again.IsOff(JID.Parse($"someone-else@{xmpp.Domain}"), peer), Is.False,
                                "and it belongs to the account that set it");
                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        #endregion

        #region The note that a contact does no OMEMO

        private JID Me
            => JID.Parse($"me@{xmpp!.Domain}");

        private JID Peer
            => JID.Parse($"alice@{xmpp!.Domain}");

        /// <summary>
        /// The note as a second start would read it: off the disk, not out of
        /// this process.
        /// </summary>
        private PlaintextChats NotesOnDisk()
            => new (Path.Combine(root, "omemo", XMPPWebAPI.NoOmemoFileName));

        private async Task SignInAsync()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            // Announced and not merely switched on: OMEMO is on three round
            // trips before this device stands in the account's own list.
            await Until(() => api.Client?.OmemoAnnounced == true,
                        "the web app to announce its OMEMO device");

        }

        /// <summary>
        /// Puts something into Alice's device-list node that this program
        /// cannot read, and makes the library forget what it knew: from here
        /// on, asking about her devices produces no answer.
        /// </summary>
        private void NobodyAnswersAboutAlice()
        {

            xmpp!.GetAccount(Peer.ToString())!
                 .PublishPepItem(OmemoDeviceList.Node,
                                 OmemoDeviceList.ItemId,
                                 "<devices xmlns='urn:xmpp:omemo:1'><device id='4711'/></devices>");

            api!.Client!.Connection.OmemoDeviceLists.Forget(Peer);

        }

        private String? EncryptionOnThePage()
        {

            api!.Chats.Snapshot(out var chats);

            return chats.FirstOrDefault(chat => chat.Jid == Peer)?.ToJSON().Value<String>("encryption");

        }

        /// <summary>
        /// A contact whose server answered "no OMEMO device" is noted, on
        /// disk, and the next message asks nobody before it goes out.
        /// </summary>
        /// <remarks>
        /// <b>What this is for is somebody who has pressed send.</b> The
        /// answer the library remembers runs out after five minutes, and the
        /// message after that asked again - up to the IQ timeout, in front of
        /// a button that does nothing, and with a refusal at the end of it
        /// when the far server was slow. For a contact who does no OMEMO that
        /// happened over and over, to find out the same thing.
        ///
        /// How "asks nobody" is shown: after the first message, asking about
        /// Alice is made to produce no answer at all. A send that asked would
        /// be refused - that is the test further up - and this one goes out.
        /// </remarks>
        [Test]
        public async Task AContactWithoutOmemo_IsNoted_AndNotAskedAgain()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();
                await SignInAsync();

                Assert.That(EncryptionOnThePage(), Is.Not.EqualTo("unsupported"),
                            "noted before anybody answered anything");

                var first = await Send(Peer.ToString(), "In the clear, then.");

                Assert.Multiple(() =>
                {

                    Assert.That(first.Encrypted, Is.False);

                    Assert.That(api!.Chats.NoOmemoThere(Peer), Is.True,
                                "her server said she publishes no device, and that was not kept");

                    Assert.That(EncryptionOnThePage(), Is.EqualTo("unsupported"),
                                "the page is not told, so the lock above the conversation says 'auto'");

                    Assert.That(NotesOnDisk().IsOff(Me, Peer), Is.True,
                                "kept in this process only - the next start asks all over again");

                    Assert.That(NotesOnDisk().IsOff(JID.Parse($"someone-else@{xmpp!.Domain}"), Peer), Is.False,
                                "and it belongs to the account that found it out");

                    Assert.That(api.PlaintextChats!.IsOff(Me, Peer), Is.False,
                                "what was found out was filed as what somebody decided");

                });

                NobodyAnswersAboutAlice();

                var second = await Send(Peer.ToString(), "And without waiting.");

                Assert.That(second.Encrypted, Is.False);

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        /// <summary>
        /// The note is made where a conversation is opened, too - and the
        /// first message that goes out on the strength of it says so.
        /// </summary>
        /// <remarks>
        /// Opening a conversation asks about the devices anyway. With the
        /// answer kept, even the first message to somebody who does no OMEMO
        /// waits for nothing - which leaves the sentence "this went out
        /// unencrypted" without the place it used to be said in, so it has one
        /// of its own.
        /// </remarks>
        [Test]
        public async Task LookingAhead_NotesIt_AndTheFirstMessageSaysSo()
        {

            await SignInAsync();

            await api!.LookAgainAsync(api.Client!, Peer);

            Assert.That(api.Chats.NoOmemoThere(Peer), Is.True,
                        "the answer arrived while the conversation was opened, and was thrown away");

            var first   = await Send(Peer.ToString(), "One.");
            var second  = await Send(Peer.ToString(), "Two.");

            var said    = await NoticesAbout("unencrypted", TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {

                Assert.That(first.Encrypted,  Is.False);
                Assert.That(second.Encrypted, Is.False);

                Assert.That(said, Has.Count.EqualTo(1),
                            $"two messages in the clear, and the page was told {said.Count} times");

                Assert.That(said.FirstOrDefault()?.Value<String>("text"), Does.Contain("remembered"),
                            "it does not say why nothing was asked");

            });

        }

        /// <summary>
        /// A device list that arrives takes the note away, and the next
        /// message is encrypted - without anybody touching a switch.
        /// </summary>
        /// <remarks>
        /// <b>This is what makes the note safe to keep.</b> The contact who
        /// moves to a client that does OMEMO must not stay written to in the
        /// clear on the word of the old one, and "remember to turn it back on"
        /// is not a thing anybody remembers.
        /// </remarks>
        [Test]
        public async Task ADeviceThatShowsUp_TakesTheNoteAway()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();
                await SignInAsync();

                await Send(Peer.ToString(), "In the clear, then.");

                Assert.That(api!.Chats.NoOmemoThere(Peer), Is.True, "the state this test starts from");

                // She changes clients. Her list is pushed to everybody who
                // sees her presence (XEP-0163).
                await alice.EnableOmemoAsync();

                await Until(() => !api.Chats.NoOmemoThere(Peer),
                            "the note to go once Alice publishes a device");

                var written  = await Send(Peer.ToString(), "And now under lock.");
                var said     = await NoticesAbout("now publishes", TimeSpan.FromSeconds(2));

                Assert.Multiple(() =>
                {

                    Assert.That(written.Encrypted, Is.True,
                                "she has a device now, and the message went in the clear anyway");

                    Assert.That(NotesOnDisk().IsOff(Me, Peer), Is.False,
                                "gone from this process and still on disk - back after the next start");

                    Assert.That(said, Has.Count.EqualTo(1),
                                "why the lock is back was not said, or said more than once");

                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        /// <summary>
        /// And where no push arrived - this side was offline when she changed
        /// clients - looking again finds the device all the same.
        /// </summary>
        [Test]
        public async Task LookingAgain_GivesTheNoteUp()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();
                await alice.EnableOmemoAsync();

                await SignInAsync();

                // What an earlier run left behind, from before she had one.
                api!.Chats.SetNoOmemoThere(Peer, true);
                api.Client!.Connection.OmemoDeviceLists.Forget(Peer);

                await api.LookAgainAsync(api.Client, Peer);

                Assert.That(api.Chats.NoOmemoThere(Peer), Is.False,
                            "her list was fetched, holds a device, and the note stayed");

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        /// <summary>
        /// No answer is not an answer: it makes no note, and it removes none.
        /// </summary>
        /// <remarks>
        /// <b>The one way this could have become a hole.</b> A note made from
        /// silence would turn "hold up one stanza" from a message that is
        /// refused into a contact written to in the clear for good. And a note
        /// removed by silence would bring the waiting back for exactly the
        /// contacts whose server is slow, which is whom it is for.
        /// </remarks>
        [Test]
        public async Task ASilentAnswer_NeitherMakesANote_NorRemovesOne()
        {

            await SignInAsync();

            NobodyAnswersAboutAlice();

            await api!.LookAgainAsync(api.Client!, Peer);

            var (message, _) = await api.SendToAsync(Peer, "Eight at the station, then.");

            Assert.Multiple(() =>
            {

                Assert.That(message, Is.Null,
                            "the wrong state to measure: this was supposed to be refused");

                Assert.That(api.Chats.NoOmemoThere(Peer), Is.False,
                            "nobody said she has no device, and it was noted that she has none");

            });

            api.Chats.SetNoOmemoThere(Peer, true);

            await api.LookAgainAsync(api.Client!, Peer);

            Assert.That(api.Chats.NoOmemoThere(Peer), Is.True,
                        "a question nobody answered took away what an answer had put there");

        }

        /// <summary>
        /// A note never stands in front of a lock: where something has
        /// travelled encrypted, it is not even looked at.
        /// </summary>
        /// <remarks>
        /// The note says "this is somebody who does no OMEMO", and a
        /// conversation with an encrypted line in it is the proof that it is
        /// wrong. Acting on it there would be the downgrade the sending policy
        /// refuses, with a file on disk as the excuse.
        /// </remarks>
        [Test]
        public async Task ANote_NeverOutranksAConversationThatWasEncrypted()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();
                await alice.EnableOmemoAsync();

                await SignInAsync();

                var first = await Send(Peer.ToString(), "Under lock.");

                Assert.That(first.Encrypted, Is.True, "the state this test starts from");

                // However it got there - an old file, a forged answer.
                api!.Chats.SetNoOmemoThere(Peer, true);

                var second = await Send(Peer.ToString(), "And still.");

                Assert.That(second.Encrypted, Is.True,
                            "a note about no OMEMO sent a line in the clear into an encrypted conversation");

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        /// <summary>
        /// An encrypted line that comes in takes the note away: whoever
        /// writes encrypted has a device to write from.
        /// </summary>
        /// <remarks>
        /// The sending would not act on the note any more either way - a
        /// conversation with a lock in it is never written to in the clear.
        /// What this keeps right is the page: the lock above a conversation
        /// that has just been encrypted must not go on saying that the far
        /// end cannot do it.
        /// </remarks>
        [Test]
        public async Task AnEncryptedLineThatComesIn_TakesTheNoteAway()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();
                await alice.EnableOmemoAsync();

                await SignInAsync();

                // What an earlier run left behind, from before she had one -
                // and her list was pushed before it was put here.
                api!.Chats.Open(Peer);
                api.Chats.SetNoOmemoThere(Peer, true);

                Assert.That(EncryptionOnThePage(), Is.EqualTo("unsupported"), "the state this test starts from");

                await alice.SendEncryptedMessageAsync(Me, "Shall we meet at eight?");

                await Until(() => Lines().Count == 1, "Alice's encrypted line");

                Assert.That(EncryptionOnThePage(), Is.EqualTo("auto"),
                            "she has just written encrypted, and the page says she cannot");

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        /// <summary>
        /// Turning encryption back on at the lock throws the note away, and
        /// what the library still believed with it - so the next message
        /// really asks.
        /// </summary>
        /// <remarks>
        /// The note is editable, and this is the edit: somebody who knows
        /// their contact has changed clients does not want to wait for the
        /// program to notice.
        /// </remarks>
        [Test]
        public async Task TurningEncryptionBackOn_ThrowsTheNoteAway()
        {

            var alice = ClientFor("alice");

            try
            {

                await alice.ConnectAsync();
                await SignInAsync();

                await Send(Peer.ToString(), "In the clear, then.");

                Assert.That(api!.Chats.NoOmemoThere(Peer), Is.True, "the state this test starts from");

                using var browser = await BrowserAsync();

                var answer = await browser.PostAsync(
                                       $"api/v1/chats/{Uri.EscapeDataString(Peer.ToString())}/encryption",
                                       new StringContent("{\"enabled\":true}", Encoding.UTF8, "application/json")
                                   );

                var text = await answer.Content.ReadAsStringAsync();

                Assert.Multiple(() =>
                {

                    Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);

                    Assert.That(JObject.Parse(text).Value<String>("encryption"), Is.EqualTo("auto"));

                    Assert.That(api.Chats.NoOmemoThere(Peer), Is.False,
                                "asked to try again, and the note is still there");

                    Assert.That(EncryptionOnThePage(), Is.EqualTo("auto"));

                    Assert.That(NotesOnDisk().IsOff(Me, Peer), Is.False,
                                "and it would be back after the next start");

                    Assert.That(api.Client!.Connection.OmemoDeviceLists.Get(Peer), Is.Null,
                                "the next message would be answered out of what was believed five minutes ago");

                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        /// <summary>
        /// The note comes back with the account it belongs to.
        /// </summary>
        [Test]
        public async Task ANote_IsThereAgainAfterAStart()
        {

            // What a previous run wrote.
            api!.NoOmemoChats!.Set(JID.Parse($"me@{xmpp!.Domain}"), JID.Parse($"alice@{xmpp.Domain}"), true);

            await SignInAsync();

            Assert.That(api.Chats.NoOmemoThere(Peer), Is.True,
                        "the file was written and never read");

        }

        #endregion

        #region Setting up encryption again

        /// <summary>
        /// Presses the button, and gives back what the page is told.
        /// </summary>
        private async Task<(HttpStatusCode Status, JObject Answer)> Renew(HttpClient Browser, String? CameFrom = null)
        {

            using var request = new HttpRequestMessage(
                                    HttpMethod.Post,
                                    $"api/v1/chats/{Uri.EscapeDataString(Peer.ToString())}/encryption/renew"
                                );

            if (CameFrom is not null)
                request.Headers.Add("Sec-Fetch-Site", CameFrom);

            using var answer = await Browser.SendAsync(request);

            return (answer.StatusCode, JObject.Parse(await answer.Content.ReadAsStringAsync()));

        }

        /// <summary>
        /// Alice has restored a backup and can read nothing any more. Pressing
        /// the button here is enough: what is written afterwards arrives, in
        /// both directions.
        /// </summary>
        /// <remarks>
        /// Her backup is her session as it stood two messages earlier, which is
        /// what a backup is. And "lost" is looked for at the very end: messages
        /// arrive in order, so once a later one is there, it is not coming.
        /// </remarks>
        [Test]
        public async Task ABrokenSession_IsSetUpAgain_WhenSomebodyAsks()
        {

            var alice    = ClientFor("alice");
            var keys     = new OmemoMemoryStore();
            var hasRead  = new ConcurrentQueue<String>();

            alice.OnEncryptedMessage += (_, _, message, _, _) => { hasRead.Enqueue(message.Body ?? ""); return Task.CompletedTask; };

            try
            {

                await alice.ConnectAsync();
                await alice.EnableOmemoAsync(keys);

                await SignInAsync();

                await Send(Peer.ToString(), "one");
                await Until(() => hasRead.Contains("one"), "Alice to read the first message");

                await alice.SendEncryptedMessageAsync(Me, "two");
                await Until(() => Lines().Any(line => line.Body == "two"), "Alice's first answer");

                var here    = api!.Client!.Connection.Omemo!.Identity.DeviceId;
                var backup  = keys.LoadSession(Me.ToString(), here);

                Assert.That(backup, Is.Not.Null, "Alice has no session with the web app, so there is nothing to break");

                await Send(Peer.ToString(), "three");
                await Until(() => hasRead.Contains("three"), "Alice to read the second message");

                await alice.SendEncryptedMessageAsync(Me, "four");
                await Until(() => Lines().Any(line => line.Body == "four"), "Alice's second answer");

                keys.SaveSession(Me.ToString(), here, backup!);

                await Send(Peer.ToString(), "lost");

                using var browser = await BrowserAsync();

                var (status, answer) = await Renew(browser);

                Assert.Multiple(() =>
                {
                    Assert.That(status,                                 Is.EqualTo(HttpStatusCode.OK), answer.ToString());
                    Assert.That(answer.Value<Int32>("renewed"),         Is.EqualTo(1),                 answer.ToString());
                    Assert.That(answer["skipped"]?.Count(),             Is.Zero,                       answer.ToString());
                });

                await Send(Peer.ToString(), "five");
                await Until(() => hasRead.Contains("five"), "Alice to read what was written after the button was pressed");

                await alice.SendEncryptedMessageAsync(Me, "six");
                await Until(() => Lines().Any(line => line.Body == "six"), "what Alice answers in the new session");

                Assert.Multiple(() =>
                {

                    Assert.That(hasRead, Is.EqualTo(new[] { "one", "three", "five" }),
                                "Alice has read \"lost\": then her session was never broken, and this test shows nothing");

                    Assert.That(Lines().Select(line => line.Body),
                                Is.EqualTo(new[] { "one", "two", "three", "four", "lost", "five", "six" }),
                                "setting it up again must not leave a line of its own");

                });

            }
            finally
            {
                await alice.DisposeAsync();
            }

        }

        /// <summary>
        /// Without a session nothing is broken, and the page is told so rather
        /// than that something was done.
        /// </summary>
        [Test]
        public async Task WithoutASession_ThereIsNothingToSetUpAgain()
        {

            await SignInAsync();

            using var browser = await BrowserAsync();

            var (status, answer) = await Renew(browser);

            Assert.Multiple(() =>
            {
                Assert.That(status,                          Is.EqualTo(HttpStatusCode.OK), answer.ToString());
                Assert.That(answer.Value<Int32>("renewed"),  Is.Zero);
                Assert.That(answer["skipped"]?.Count(),      Is.Zero);
            });

        }

        /// <summary>
        /// Another site cannot press the button, and without a connection it
        /// says what is missing.
        /// </summary>
        [Test]
        public async Task SettingUpAgain_IsRefused_ToAnotherSite_AndWithoutAConnection()
        {

            using var browser = await BrowserAsync();

            var (fromElsewhere, _)  = await Renew(browser, CameFrom: "cross-site");
            var (offline,       _)  = await Renew(browser);

            Assert.Multiple(() =>
            {
                Assert.That(fromElsewhere,  Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That(offline,        Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            });

        }

        #endregion

        /// <summary>
        /// Writes a message the way the page does, and gives back the line as
        /// the conversation now holds it.
        /// </summary>
        /// <remarks>
        /// Not through HTTP: the route reads a request and writes a status
        /// code, and everything interesting about sending sits behind it. What
        /// the route adds - the session, the cross-site refusal, the shape of
        /// the JSON - has its own fixture.
        /// </remarks>
        private async Task<ChatMessage> Send(String To, String Body)
        {

            var (message, refusal) = await api!.SendToAsync(JID.Parse(To), Body);

            Assert.That(message, Is.Not.Null, refusal ?? "the message was not sent, and nothing said why");

            return message!;

        }

        /// <summary>
        /// The notices published so far whose text carries the given word -
        /// collected up to a deadline, because what is being measured is also
        /// how many of them there are <b>not</b>.
        /// </summary>
        private async Task<List<JObject>> NoticesAbout(String Word, TimeSpan Window)
        {

            var found = new List<JObject>();

            using var deadline = new CancellationTokenSource(Window);

            try
            {

                await foreach (var published in api!.Events.GetAllEventsGreater("test", 0, deadline.Token))
                {
                    if (published.Subevent == "notice" &&
                        (published.Data.Value<String>("text") ?? "").Contains(Word, StringComparison.Ordinal))
                    {
                        found.Add(published.Data);
                    }
                }

            }
            catch (OperationCanceledException)
            {
                // The deadline is the point: nothing more is coming.
            }

            return found;

        }

        #region OnUnix_TheKeyStore_IsOwnerOnly()


        /// <summary>
        /// The one file in this program whose loss and whose theft are both
        /// serious.
        /// </summary>
        /// <remarks>
        /// It holds the identity key and every chain key of every session, and
        /// it is not encrypted - so on Unix it wants 0600 with 0700 around it,
        /// and this is where that is checked rather than asserted in a comment.
        /// The directory is the half that goes wrong quietly: the library
        /// creating it would take whatever the umask gives, and a 0755
        /// directory is a listing of who this account talks to.
        ///
        /// On Windows the directory decides and there are no modes to read -
        /// see PrivatePathsTests for the half that holds there.
        /// </remarks>
        [Test]
        public async Task OnUnix_TheKeyStore_IsOwnerOnly()
        {

            // Written out rather than called from a helper, because CA1416 has
            // to see it: an analyser cannot know that Assert.Ignore never
            // returns, and GetUnixFileMode is unsupported on Windows.
            if (OperatingSystem.IsWindows())
            {
                Assert.Ignore("Unix file modes. On Windows the directory decides, not the file.");
                return;
            }

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            // Announced and not merely switched on: OMEMO is on three round
            // trips before this device stands in the account's own list.
            await Until(() => api.Client?.OmemoAnnounced == true, "the web app to announce its OMEMO device");

            var directory = Path.Combine(root, "omemo");
            var files     = Directory.GetFiles(directory);

            Assert.That(files, Has.Length.EqualTo(1), "one key file, named after the account");

            // Read outside the Assert.Multiple below: CA1416 follows the guard
            // above through straight-line code and not into a lambda.
            var fileMode       = File.GetUnixFileMode(files[0]);
            var directoryMode  = File.GetUnixFileMode(directory);

            Assert.Multiple(() =>
            {

                Assert.That(fileMode,
                            Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite),
                            "0600 - whoever reads this file reads the conversations along");

                Assert.That(directoryMode,
                            Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
                            "0700 - and the names in it are a list of who this account talks to");

            });

        }

        #endregion


        /// <summary>
        /// The one message in the one conversation, or null while there is
        /// none yet.
        /// </summary>
        private ChatMessage? Message()
        {

            api!.Chats.Snapshot(out var chats);

            if (chats.Count == 0 ||
                !api.Chats.TrySnapshot(chats[0].Jid, out _, out _, out var messages))
            {
                return null;
            }

            return messages.LastOrDefault();

        }

    }

}
