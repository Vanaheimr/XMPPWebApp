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

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Ratatoskr;
using org.GraphDefined.Vanaheimr.XMPPWebApp.Account;

#endregion

namespace org.GraphDefined.Vanaheimr.XMPPWebApp.Rooms
{

    /// <summary>
    /// The rooms somebody has walked into and not left, kept between
    /// connections and between starts.
    /// </summary>
    /// <remarks>
    /// <b>Being in a room and wanting to be in it are two things.</b> The first
    /// ends with the session and is what <see cref="RoomStore"/> shows; the
    /// second ends when somebody leaves, is thrown out, or the room is taken
    /// down. Without the second written down anywhere, every lost connection
    /// and every restart walked out of all rooms and told nobody.
    ///
    /// Addresses and nicknames, and nothing that was said: a room keeps its
    /// history on the server. One file for every account, keyed by account, and
    /// readable by its owner only - it is a list of where somebody is, which is
    /// nobody else's business.
    ///
    /// Unreadable, it counts as empty: what is lost is having to walk in again.
    /// </remarks>
    public sealed class JoinedRooms
    {

        #region Data

        /// <summary>
        /// What the file is called below the data directory.
        /// </summary>
        public const String DefaultFileName = "joined-rooms.json";

        private readonly String?                                    path;
        private readonly Lock                                       @lock   = new();
        private readonly Dictionary<JID, Dictionary<JID, String>>   rooms   = [];

        #endregion

        #region Constructor(s)

        /// <param name="Path">The file, or null to remember for as long as the process runs.</param>
        public JoinedRooms(String? Path)
        {

            path = Path is null
                       ? null
                       : System.IO.Path.GetFullPath(Path);

            if (path is null || !File.Exists(path))
                return;

            try
            {

                foreach (var account in JObject.Parse(File.ReadAllText(path)).Properties())
                {

                    if (!JID.TryParse(account.Name, out var accountJID) ||
                        account.Value is not JObject entries)
                    {
                        continue;
                    }

                    var known = new Dictionary<JID, String>();

                    foreach (var entry in entries.Properties())
                        if (JID.TryParse(entry.Name, out var room) &&
                            entry.Value.Type == JTokenType.String &&
                            JID.TryParse($"{room.Bare}/{entry.Value.Value<String>()}", out _))
                        {
                            known[room.Bare] = entry.Value.Value<String>()!;
                        }

                    if (known.Count > 0)
                        rooms[accountJID.Bare] = known;

                }

            }
            catch (Exception)
            {
                // Started empty. See the remarks above.
            }

        }

        #endregion


        #region Of(Account) / Contains(Account, Room)

        /// <summary>
        /// The rooms of this account, and the name it goes by in each.
        /// </summary>
        public IReadOnlyDictionary<JID, String> Of(JID Account)
        {
            lock (@lock)
                return rooms.TryGetValue(Account.Bare, out var known)
                           ? new Dictionary<JID, String>(known)
                           : [];
        }

        public Boolean Contains(JID Account, JID Room)
        {
            lock (@lock)
                return rooms.TryGetValue(Account.Bare, out var known) &&
                       known.ContainsKey(Room.Bare);
        }

        #endregion

        #region Add(Account, Room, Nick) / Remove(Account, Room) / RemoveAll(Account)

        public void Add(JID Account, JID Room, String Nick)
        {
            lock (@lock)
            {

                if (!rooms.TryGetValue(Account.Bare, out var known))
                    rooms[Account.Bare] = known = [];

                if (known.TryGetValue(Room.Bare, out var before) && before == Nick)
                    return;

                known[Room.Bare] = Nick;
                Save();

            }
        }

        public void Remove(JID Account, JID Room)
        {
            lock (@lock)
                if (rooms.TryGetValue(Account.Bare, out var known) &&
                    known.Remove(Room.Bare))
                {
                    Save();
                }
        }

        public void RemoveAll(JID Account)
        {
            lock (@lock)
                if (rooms.Remove(Account.Bare))
                    Save();
        }

        #endregion

        #region (private) Save()

        /// <summary>
        /// Written in full at every change, under the lock.
        /// </summary>
        private void Save()
        {

            if (path is null)
                return;

            var directory = System.IO.Path.GetDirectoryName(path);

            if (!String.IsNullOrEmpty(directory))
                OwnerOnlyFile.CreateDirectory(directory);

            OwnerOnlyFile.Write(
                path,
                new JObject(
                    rooms.Where (account => account.Value.Count > 0).
                          Select(account => new JProperty(
                                                account.Key.ToString(),
                                                new JObject(account.Value.Select(room => new JProperty(room.Key.ToString(), room.Value)))
                                            ))
                ).ToString()
            );

        }

        #endregion

    }

}
