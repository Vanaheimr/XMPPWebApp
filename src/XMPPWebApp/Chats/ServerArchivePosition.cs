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

namespace org.GraphDefined.Vanaheimr.XMPPWebApp.Chats
{

    /// <summary>
    /// XEP-0313: how far the archive of the server has been taken in.
    /// </summary>
    /// <param name="Id">
    /// What the archive calls the last message that was, or null when it held
    /// none yet.
    /// </param>
    /// <param name="Timestamp">
    /// When that message was written - the way back in once the archive no
    /// longer has it.
    /// </param>
    public sealed record ServerArchivePosition(String?         Id,
                                               DateTimeOffset  Timestamp);

}
