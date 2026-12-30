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

using System.Threading.Channels;

using Newtonsoft.Json.Linq;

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
    /// The stanza trace on a real connection: there without having been asked
    /// for, and out of the way of everything else.
    /// </summary>
    [TestFixture]
    public class StanzaTraceEndToEndTests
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

            root = Path.Combine(Path.GetTempPath(), "XMPPWebApp-trace-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(root);

            xmpp = new XMPPServer(useTLS: false);
            xmpp.Start();

            xmpp.AddAccount("me");
            xmpp.AddAccount("alice");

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

        private static async Task Until(Func<Boolean> Condition, String What)
        {
            Assert.That(await XMPPServer.WaitUntilAsync(Condition, TimeSpan.FromSeconds(20)),
                        Is.True,
                        $"Timeout while waiting for: {What}");
        }

        #endregion


        #region TheSignInIsThere_AndNotInTheEventStream()

        /// <summary>
        /// Nobody switched anything on, and the whole sign-in can be read - but
        /// it did not go down the event stream.
        /// </summary>
        /// <remarks>
        /// The event stream keeps its last two hundred events for a browser that
        /// comes back after a hiccup. With every stanza among them the messages
        /// it missed would be gone from there within minutes, and nobody would
        /// find out why.
        /// </remarks>
        [Test]
        public async Task TheSignInIsThere_AndNotInTheEventStream()
        {

            var seen       = new List<String>();
            var published  = api!.Events.Subscribe("test");

            Int32 StanzasPublished()
            {

                while (published.TryRead(out var published_))
                    seen.Add(published_.Subevent ?? "");

                return seen.Count(name => name == "stanza");

            }

            await api.ApplyAccountAsync(
                      new AccountSettings(JID.Parse($"me@{xmpp!.Domain}"),
                                          "pw",
                                          xmpp.Uri.ToString(),
                                          AllowInsecure: true),
                      Save: false
                  );

            await Until(() => api.Client?.IsConnected == true, "the web app to sign in");

            var kept = api.Trace.Snapshot();

            Assert.Multiple(() =>
            {

                Assert.That(kept.Any(stanza => stanza.Outgoing && stanza.XML.StartsWith("<auth", StringComparison.Ordinal)),
                            Is.True,
                            "the sign-in is where most of the odd things happen");

                Assert.That(kept.Any(stanza => !stanza.Outgoing),
                            Is.True,
                            "and so is what the server said");

            });

            var alice = JID.Parse($"alice@{xmpp.Domain}");

            // A chat event behind the stanzas of the sign-in: once that one has
            // arrived, theirs would have arrived as well.
            api.Chats.Open(alice);

            await Until(() => { StanzasPublished(); return seen.Contains("chat"); }, "the chat to be published");

            Assert.That(StanzasPublished(), Is.Zero,
                        "stanzas went down the event stream although nobody is recording");

            api.Trace.Recording = true;

            api.Chats.SetEncryption(alice, On: false);

            await api.SendToAsync(alice, "Shall we meet at eight?");

            await Until(() => StanzasPublished() > 0, "a stanza to be published while recording");

        }

        #endregion

    }

}
