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

using System.Net;
using System.Security.Cryptography;
using System.Text;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Ratatoskr;
using org.GraphDefined.Vanaheimr.Ratatoskr.Server;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Account;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Chats;

#endregion

namespace org.GraphDefined.Vanaheimr.XMPPWebApp.Tests
{

    /// <summary>
    /// A real server with an upload service, and a file sent through the web
    /// app to it.
    /// </summary>
    /// <remarks>
    /// <b>The rule this is here for is one line long and easy to get backwards:
    /// the conversation's encryption decides the file's.</b> Somebody who turned
    /// encryption on for a chat and then sent a photograph in the clear would be
    /// right to be surprised - and nothing about a working upload would tell
    /// them it had happened.
    ///
    /// So both directions are checked, and both by looking at what is actually
    /// on the server: an <c>aesgcm://</c> address and bytes the service cannot
    /// read in the one case, an ordinary address and the file itself in the
    /// other. An assertion on the address alone would pass for a client that
    /// wrote the scheme and forgot the encryption.
    /// </remarks>
    [TestFixture]
    public class FileSendEndToEndTests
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

            root = Path.Combine(Path.GetTempPath(), "XMPPWebApp-files-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(root);

            // The upload service switched on before the start, because the
            // address it hands out has to name the port the bind settles.
            xmpp = new XMPPServer(useTLS: false) { OfferFileUploads = true };
            xmpp.Start();

            xmpp.AddAccount("me");
            xmpp.AddAccount("alice");

            Roster("me",    "alice");
            Roster("alice", "me");

            // A server that gives a request body one second, which is thirty
            // by default and too long to wait for here: what a file needs is
            // for the API to ask for.
            web = await HTTPServer.StartNew(IPv4Address.Parse("127.0.0.1"),
                                            BodyReadTimeout:  TimeSpan.FromSeconds(1));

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

        private JID Alice => JID.Parse($"alice@{xmpp!.Domain}");

        private static Byte[] APicture()
            => RandomNumberGenerator.GetBytes(1024);

        private Task<(ChatMessage? Message, String? Refusal)> SendAsync(JID To, Byte[] File, String Name)
            => api!.SendFileToAsync(To, new MemoryStream(File), File.LongLength, Name);

        private const String WebUser      = "admin";
        private const String WebPassword  = "correct-horse-battery-staple";

        /// <summary>
        /// A browser signed in to the web page: what a file may weigh and how
        /// long it may take is decided on the route.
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

        /// <summary>
        /// Signed in on both sides, in a conversation that is not encrypted.
        /// </summary>
        private async Task<HttpClient> InAPlainConversationAsync()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            await Until(() => api.Client?.IsConnected == true, "the web app to sign in");

            api.Chats.Open(Alice);
            api.Chats.SetEncryption(Alice, On: false);

            return await BrowserAsync();

        }

        private String FilesOf(JID Chat, String? Name = null)
            => $"api/v1/chats/{Uri.EscapeDataString(Chat.ToString())}/files" + (Name is null ? "" : $"?name={Name}");

        private Int32 LinesWithAlice()
        {
            api!.Chats.TrySnapshot(Alice, out _, out _, out var messages);
            return messages.Count;
        }

        /// <summary>
        /// A file over a slow line: it arrives in pieces, with a pause before
        /// each of them.
        /// </summary>
        private sealed class SlowContent(Byte[]    File,
                                         Int32     Pieces,
                                         TimeSpan  Pause) : HttpContent
        {

            protected override async Task SerializeToStreamAsync(Stream Stream, TransportContext? Context)
            {
                foreach (var piece in File.Chunk(File.Length / Pieces))
                {
                    await Task.Delay(Pause);
                    await Stream.WriteAsync(piece);
                    await Stream.FlushAsync();
                }
            }

            protected override Boolean TryComputeLength(out Int64 Length)
            {
                Length = File.Length;
                return true;
            }

        }

        #endregion


        #region AFileMayBeAsLargeAsTheServiceTakes()

        /// <summary>
        /// The limit is the one the upload service announces.
        /// </summary>
        /// <remarks>
        /// 9 MByte, because the HTTP server in between holds 8 in memory and
        /// refused everything beyond that - whatever the service would have
        /// taken, and with an error that named neither.
        /// </remarks>
        [Test]
        public async Task AFileMayBeAsLargeAsTheServiceTakes()
        {

            xmpp!.Upload!.MaxFileSize = 16 * 1024 * 1024;

            using var browser = await InAPlainConversationAsync();

            var film    = RandomNumberGenerator.GetBytes(9 * 1024 * 1024);
            var sent    = await browser.PostAsync(FilesOf(Alice, "film.mp4"), new ByteArrayContent(film));
            var answer  = await sent.Content.ReadAsStringAsync();

            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), answer);

            var url     = JObject.Parse(answer)["message"]!.Value<String>("body")!;

            Assert.That((await api!.Client!.DownloadFileAsync(new Uri(url)))!.AsSpan().SequenceEqual(film), Is.True,
                        "What the service is holding is not the file that was sent.");

        }

        #endregion

        #region AFileMayTakeLongerThanARequest()

        /// <summary>
        /// A slow line is not a stalled one.
        /// </summary>
        [Test]
        public async Task AFileMayTakeLongerThanARequest()
        {

            using var browser = await InAPlainConversationAsync();

            var picture  = RandomNumberGenerator.GetBytes(60_000);
            var sent     = await browser.PostAsync(FilesOf(Alice, "holiday.png"),
                                                   new SlowContent(picture, 6, TimeSpan.FromMilliseconds(400)));

            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created),
                        await sent.Content.ReadAsStringAsync());

        }

        #endregion

        #region TheLimitIsKnownBeforehand_AndHoldsAfterwards()

        /// <summary>
        /// The page can ask what a file may weigh before it sends one, and one
        /// that weighs more is refused by that number.
        /// </summary>
        /// <remarks>
        /// Asking is what a browser needs: a server that answers before it has
        /// read the whole file closes the connection on it, and what the page
        /// is then told is that the network failed.
        /// </remarks>
        [Test]
        public async Task TheLimitIsKnownBeforehand_AndHoldsAfterwards()
        {

            xmpp!.Upload!.MaxFileSize = 100_000;

            using var browser = await InAPlainConversationAsync();

            var asked    = await browser.GetAsync(FilesOf(Alice));
            var answer   = await asked.Content.ReadAsStringAsync();

            Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.OK), answer);

            var before   = LinesWithAlice();
            var tooMuch  = await browser.PostAsync(FilesOf(Alice, "film.mp4"), new ByteArrayContent(new Byte[100_001]));
            var enough   = await browser.PostAsync(FilesOf(Alice, "film.mp4"), new ByteArrayContent(new Byte[100_000]));

            Assert.Multiple(() =>
            {
                Assert.That(JObject.Parse(answer).Value<Int64>("maxSize"),  Is.EqualTo(100_000));
                Assert.That(tooMuch.StatusCode,                             Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
                Assert.That(enough. StatusCode,                             Is.EqualTo(HttpStatusCode.Created));
                Assert.That(LinesWithAlice(),                               Is.EqualTo(before + 1));
            });

        }

        #endregion

        #region AnEncryptedFileWeighsMoreThanItself()

        /// <summary>
        /// Encrypted, a file goes up with sixteen bytes more, and those count
        /// against the limit as well.
        /// </summary>
        [Test]
        public async Task AnEncryptedFileWeighsMoreThanItself()
        {

            xmpp!.Upload!.MaxFileSize = 100_000;

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            await Until(() => api.Client?.OmemoAnnounced == true,
                        "the web app to announce its OMEMO device");

            api.Chats.Open(Alice);
            api.Chats.SetEncryption(Alice, On: true);

            using var browser = await BrowserAsync();

            var asked    = await browser.GetAsync(FilesOf(Alice));
            var tooMuch  = await browser.PostAsync(FilesOf(Alice, "film.mp4"), new ByteArrayContent(new Byte[99_985]));

            Assert.Multiple(async () =>
            {
                Assert.That(JObject.Parse(await asked.Content.ReadAsStringAsync()).Value<Int64>("maxSize"), Is.EqualTo(99_984));
                Assert.That(tooMuch.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
            });

        }

        #endregion

        #region AFileWithoutASession_IsNotEvenRead()

        [Test]
        public async Task AFileWithoutASession_IsNotEvenRead()
        {

            using var stranger = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{web!.TCPPort}/") };

            var asked  = await stranger.GetAsync (FilesOf(Alice));
            var sent   = await stranger.PostAsync(FilesOf(Alice, "holiday.png"), new ByteArrayContent(APicture()));

            Assert.Multiple(() =>
            {
                Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(sent. StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            });

        }

        #endregion


        #region AFileGoesUpAndTheConversationSaysWhere()

        /// <summary>
        /// The plain case: the file is on the server and the line names it.
        /// </summary>
        /// <remarks>
        /// <b>Encryption is turned off for this conversation rather than left to
        /// chance</b>, and that is the whole difference between this round
        /// measuring the plain case and it measuring whichever case the timing
        /// produced. The rule is that the conversation decides - so a round
        /// about the plain path has to say what the conversation is, or OMEMO
        /// switching on between the sign-in and the send silently turns it into
        /// the encrypted path, which over this plaintext test server is the
        /// refusal the round below pins.
        ///
        /// Found by D126, which added enough fixtures to make the race show:
        /// one full run in three.
        /// </remarks>
        [Test]
        public async Task AFileGoesUpAndTheConversationSaysWhere()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            await Until(() => api.Client?.IsConnected == true, "the web app to sign in");

            api.Chats.Open(Alice);
            api.Chats.SetEncryption(Alice, On: false);

            var picture = APicture();

            var (message, refusal) = await SendAsync(Alice, picture, "holiday.png");

            Assert.That(message, Is.Not.Null, $"Nothing was sent: {refusal}");

            Assert.That(Uri.TryCreate(message!.Body, UriKind.Absolute, out var url), Is.True,
                        "The line in the conversation is not an address, so nothing downstream can " +
                        "show it as a picture.");

            Assert.That(AesGcmUrl.IsAesGcmUrl(url!), Is.False,
                        "An unencrypted conversation produced an aesgcm:// address.");

            // And the file really is there, fetched the way any recipient would.
            var fetched = await api.Client!.DownloadFileAsync(url!);

            Assert.That(fetched, Is.EqualTo(picture),
                        "What the service is holding is not the file that was sent.");

        }

        #endregion

        #region AFileInAnEncryptedChatIsNotPublishedOverPlainHttp()

        /// <summary>
        /// The rule, and what it does when the transport will not carry it.
        /// </summary>
        /// <remarks>
        /// <b>The conversation's encryption decides the file's</b> - somebody who
        /// turned encryption on and then sent a photograph in the clear would be
        /// right to be surprised. Here the encryption is on, so the file is meant
        /// to travel under XEP-0454.
        ///
        /// And here it cannot. <c>aesgcm://</c> is defined as an https address
        /// with the scheme swapped, so an aesgcm URL built over plain http names
        /// somewhere that does not answer - and, worse, carries the key on a
        /// transport that shows it. This test server speaks <c>ws://</c> and
        /// <c>http://</c>, because AccountSettings offers no way to trust a
        /// self-signed certificate and rightly so.
        ///
        /// So the right outcome is a refusal, and that is what this pins. It
        /// was found rather than reasoned out: the first version of this round
        /// expected the round trip and spent thirty seconds failing a TLS
        /// handshake against a server that speaks none.
        ///
        /// The encrypted round trip itself is checked where there is TLS to check
        /// it over - against our own server in Ratatoskr's FileUploadServiceTests,
        /// and against Prosody and ejabberd in the conformance suite.
        /// </remarks>
        [Test]
        public async Task AFileInAnEncryptedChatIsNotPublishedOverPlainHttp()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            // Announced and not merely switched on: OMEMO is on three round
            // trips before this device stands in the account's own list.
            await Until(() => api.Client?.OmemoAnnounced == true,
                        "the web app to announce its OMEMO device");

            var (message, refusal) = await SendAsync(Alice, APicture(), "passport.png");

            Assert.Multiple(() =>
            {

                Assert.That(message, Is.Null,
                            "A file in an encrypted conversation was published at a plain http " +
                            "address - which would put the key on a transport that shows it.");

                Assert.That(refusal, Is.Not.Null.And.Not.Empty,
                            "It was not sent and nothing said why.");

            });

        }

        #endregion

        #region AFileToSomebodyNotedAsDoingNoOmemo_GoesUpInTheClear()

        /// <summary>
        /// A file follows the same note a message does: where the far end is
        /// known to publish no OMEMO device, it is not encrypted to nobody.
        /// </summary>
        /// <remarks>
        /// The round above is what happens without the note - OMEMO is on, so
        /// the file is meant to travel encrypted. Same server, same account,
        /// and the only thing that differs here is what is known about Alice.
        /// </remarks>
        [Test]
        public async Task AFileToSomebodyNotedAsDoingNoOmemo_GoesUpInTheClear()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            await Until(() => api.Client?.OmemoAnnounced == true,
                        "the web app to announce its OMEMO device");

            api.Chats.Open(Alice);
            api.Chats.SetNoOmemoThere(Alice, true);

            var picture = APicture();

            var (message, refusal) = await SendAsync(Alice, picture, "holiday.png");

            Assert.That(message, Is.Not.Null, $"Nothing was sent: {refusal}");

            Assert.That(Uri.TryCreate(message!.Body, UriKind.Absolute, out var url), Is.True);

            Assert.That(AesGcmUrl.IsAesGcmUrl(url!), Is.False,
                        "A file was encrypted for somebody noted as having nothing to read it with.");

        }

        #endregion

        #region AFileNameThatWritesElsewhereIsRefused()

        /// <summary>
        /// The name travels into the URL the service hands out.
        /// </summary>
        /// <remarks>
        /// Checked at the route rather than here, so this asks the route. A name
        /// that had to be repaired is not the name that was asked for, and the
        /// sender should be told rather than have it quietly changed.
        /// </remarks>
        [Test]
        public async Task AFileNameThatWritesElsewhereIsRefused()
        {

            await api!.ApplyAccountAsync(Account("me"), Save: false);

            await Until(() => api.Client?.IsConnected == true, "the web app to sign in");

            // Through SendFileToAsync the name reaches the upload service, which
            // refuses it in turn - so this checks that the refusal happens at
            // all, wherever it happens.
            var (message, refusal) = await SendAsync(
                                         Alice,
                                         Encoding.UTF8.GetBytes("x"),
                                         "../../etc/passwd");

            Assert.That(message, Is.Null,
                        "A file name with a path in it was accepted.");

            Assert.That(refusal, Is.Not.Null.And.Not.Empty,
                        "It was refused and nothing said why.");

        }

        #endregion

    }

}
