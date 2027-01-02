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

using System.Net.Sockets;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Ratatoskr;
using org.GraphDefined.Vanaheimr.Ratatoskr.Server;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Account;

#endregion

namespace org.GraphDefined.Vanaheimr.XMPPWebApp.Tests
{

    /// <summary>
    /// The first connection, when it does not succeed at once.
    /// </summary>
    /// <remarks>
    /// The one after a break has been the library's for a while and is tested
    /// there. The first one was tried for half a minute and then left to
    /// whoever pressed a button - so after a power cut, with the web app up
    /// before the XMPP server, it stayed signed out until somebody noticed.
    /// </remarks>
    [TestFixture]
    public class ConnectRetryTests
    {

        #region Data

        private XMPPServer?  xmpp;
        private HTTPServer?  web;
        private XMPPWebAPI?  api;
        private String       root   = "";

        #endregion

        #region Setup / Teardown

        [SetUp]
        public async Task StartTheApp()
        {

            root = Path.Combine(Path.GetTempPath(), "XMPPWebApp-retry-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(root);

            web  = await HTTPServer.StartNew(IPv4Address.Parse("127.0.0.1"));

            api  = new XMPPWebAPI(
                       web,
                       new AccountFile(Path.Combine(root, "xmpp-account.json")),
                       DataDirectory:  root
                   ) {
                       FirstConnectPause    = TimeSpan.FromMilliseconds(50),
                       LongestConnectPause  = TimeSpan.FromMilliseconds(200)
                   };

            await api.LoadDatabase();

        }

        [TearDown]
        public async Task StopEverything()
        {

            // First, so that no attempt is left waiting for its turn.
            if (api is not null)
                await api.ForgetAccountAsync();

            if (web is not null)
                await web.Stop();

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

        private void StartTheXMPPServer(Int32 Port = 0)
        {
            xmpp = new XMPPServer(port: Port, useTLS: false);
            xmpp.Start();
            xmpp.AddAccount("me");
        }

        private static AccountSettings Account(String URI, String Password = "pw")

            => new (JID.Parse("me@localhost"),
                    Password,
                    URI,
                    AllowInsecure: true);

        /// <summary>
        /// A port nobody listens on, for now.
        /// </summary>
        private static Int32 AFreePort()
        {
            using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            return ((System.Net.IPEndPoint) listener.LocalEndpoint).Port;
        }

        /// <summary>
        /// Waits for a condition, and says how far the connecting had come when
        /// it did not come true.
        /// </summary>
        /// <remarks>
        /// AServerThatComesLater_IsFound ran into the time limit once, on a busy
        /// machine, and nothing said whether an attempt was hanging, had failed
        /// or was never made. The last error is kept here, because every attempt
        /// clears the one before it.
        /// </remarks>
        private async Task Until(Func<Boolean> Condition, String What)
        {

            String? lastError = null;

            var cameTrue = await XMPPServer.WaitUntilAsync(
                                     () => {
                                         lastError = api?.LastConnectionError ?? lastError;
                                         return Condition();
                                     },
                                     TimeSpan.FromSeconds(20)
                                 );

            Assert.That(cameTrue,
                        Is.True,
                        $"Timeout while waiting for: {What}. {HowFarItCame(lastError)}");

        }

        private String HowFarItCame(String? LastError)
        {

            var next = api?.NextAttemptAt is DateTimeOffset due
                           ? $"due in {(due - DateTimeOffset.UtcNow).TotalMilliseconds:F0} ms"
                           : "none planned";

            return $"The client is {api?.Client?.State.ToString() ?? "not there"}; " +
                   $"next attempt: {next}; " +
                   $"last error: {LastError ?? "none"}; " +
                   $"connections the XMPP server has seen: {xmpp?.ConnectionCount.ToString() ?? "no server"}.";

        }

        #endregion


        #region AServerThatComesLater_IsFound()

        /// <summary>
        /// This program is up before the XMPP server is.
        /// </summary>
        [Test]
        public async Task AServerThatComesLater_IsFound()
        {

            var port = AFreePort();

            await api!.ApplyAccountAsync(Account($"ws://localhost:{port}/xmpp"), Save: false);

            await Until(() => api.NextAttemptAt is not null, "the first attempt to fail and another to be due");

            Assert.That(api.LastConnectionError, Is.Not.Null.And.Not.Empty,
                        "While it waits, the page has to say for what.");

            // Longer than the attempts the library makes of its own accord
            // would last with these pauses.
            await Task.Delay(TimeSpan.FromSeconds(1));

            StartTheXMPPServer(port);

            Assert.That(xmpp!.Uri.ToString(), Is.EqualTo($"ws://localhost:{port}/xmpp"),
                        "the endpoint the app was told, so that this is the server it was looking for");

            await Until(() => api.Client?.IsConnected == true, "the server that came later to be found");

            Assert.Multiple(() =>
            {
                Assert.That(api.LastConnectionError,  Is.Null);
                Assert.That(api.NextAttemptAt,        Is.Null, "Connected, and still something to wait for.");
            });

        }

        #endregion

        #region ALoginRefusedForNow_IsTriedAgain()

        /// <summary>
        /// A server that is back before its user database is.
        /// </summary>
        [Test]
        public async Task ALoginRefusedForNow_IsTriedAgain()
        {

            StartTheXMPPServer();

            xmpp!.RefuseLoginsWith = "temporary-auth-failure";

            await api!.ApplyAccountAsync(Account(xmpp.Uri.ToString()), Save: false);

            await Until(() => xmpp.ConnectionCount >= 3, "another attempt after a refusal that is only for now");

            xmpp.RefuseLoginsWith = null;

            await Until(() => api.Client?.IsConnected == true, "the login once the server can check it again");

        }

        #endregion

        #region AWrongPassword_IsNotTriedAgain()

        /// <summary>
        /// The one thing waiting does not help with - and a server may well
        /// lock an account out over it.
        /// </summary>
        [Test]
        public async Task AWrongPassword_IsNotTriedAgain()
        {

            StartTheXMPPServer();

            await api!.ApplyAccountAsync(Account(xmpp!.Uri.ToString(), "wrong"), Save: false);

            await Until(() => api.LastConnectionError is not null, "the login to be refused");

            // Many times the longest pause.
            await Task.Delay(TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(xmpp.ConnectionCount,     Is.EqualTo(1));
                Assert.That(api.NextAttemptAt,        Is.Null);
                Assert.That(api.LastConnectionError,  Does.Contain("not-authorized"), "and the page still says why");
            });

        }

        #endregion

        #region AnotherAccount_EndsTheAttemptsOfTheFirst()

        /// <summary>
        /// Correcting a mistyped endpoint ends the attempts at the wrong one,
        /// and leaves exactly one connection behind.
        /// </summary>
        [Test]
        public async Task AnotherAccount_EndsTheAttemptsOfTheFirst()
        {

            await api!.ApplyAccountAsync(Account($"ws://localhost:{AFreePort()}/xmpp"), Save: false);

            await Until(() => api.NextAttemptAt is not null, "the mistyped endpoint to fail");

            StartTheXMPPServer();

            await api.ApplyAccountAsync(Account(xmpp!.Uri.ToString()), Save: false);

            await Until(() => api.Client?.IsConnected == true, "the corrected account to sign in");

            await Task.Delay(TimeSpan.FromSeconds(1));

            Assert.Multiple(() =>
            {
                Assert.That(xmpp.ConnectionCount,     Is.EqualTo(1));
                Assert.That(api.Client?.IsConnected,  Is.True);
                Assert.That(api.NextAttemptAt,        Is.Null);
            });

        }

        #endregion

    }

}
