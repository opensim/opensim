/*
 * Copyright (c) Contributors, http://opensimulator.org/
 * See CONTRIBUTORS.TXT for a full list of copyright holders.
 *
 * Redistribution and use in source and binary forms, with or without
 * modification, are permitted provided that the following conditions are met:
 *     * Redistributions of source code must retain the above copyright
 *       notice, this list of conditions and the following disclaimer.
 *     * Redistributions in binary form must reproduce the above copyright
 *       notice, this list of conditions and the following disclaimer in the
 *       documentation and/or other materials provided with the distribution.
 *     * Neither the name of the OpenSimulator Project nor the
 *       names of its contributors may be used to endorse or promote products
 *       derived from this software without specific prior written permission.
 *
 * THIS SOFTWARE IS PROVIDED BY THE DEVELOPERS ``AS IS'' AND ANY
 * EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
 * WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
 * DISCLAIMED. IN NO EVENT SHALL THE CONTRIBUTORS BE LIABLE FOR ANY
 * DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
 * (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
 * LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND
 * ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
 * (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
 * SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
 */

using OpenMetaverse;
using OpenMetaverse.StructuredData;

namespace OpenSim.Framework
{
    /// <summary>
    /// Warns an avatar that it's chatting with an AI-controlled avatar.
    /// The warning is an IM. Its binary bucket is the JSON map {"ai_warning": true}.
    /// </summary>
    public static class AiAvatarWarning
    {
        public const string Text = "You are chatting with an AI-controlled avatar.";

        // The viewer shows the IM as a system line only if the notice has an ID. Therefore, we must
        // provide an ID. But which ID? Well, if the viewer knows the ID, i.e. it has a string with
        // that ID, then it shows its own string instead of whatever we send. We don't want that, so
        // we send an ID that doesn't exist in any viewer.
        private const string NoticeID = "opensim_ai_avatar_warning";

        private const string WarningKey = "ai_warning";

        private const int MaxDataLength = 1000;

        // The MetaData block of the packet to the viewer
        public static readonly byte[] Metadata = OSDParser.SerializeLLSDBinary(
            new OSDMap { ["notice"] = new OSDMap { ["id"] = NoticeID } }, false);

        public static GridInstantMessage Create(IScene scene, UUID aiID, string aiName, UUID otherID)
        {
            return new GridInstantMessage(scene, aiID, aiName, otherID,
                (byte)InstantMessageDialog.MessageFromAgent, Text, false, Vector3.Zero)
            {
                binaryBucket = OSDParser.SerializeJsonToBytes(new OSDMap { [WarningKey] = true })
            };
        }

        public static bool IsWarning(GridInstantMessage im)
        {
            if (im.dialog != (byte)InstantMessageDialog.MessageFromAgent)
                return false;

            byte[] data = im.binaryBucket;
            if (data is null || data.Length == 0 || data.Length > MaxDataLength || data[0] != (byte)'{')
                return false;

            try
            {
                return OSDParser.DeserializeJson(data) is OSDMap map
                    && map.TryGetValue(WarningKey, out OSD warning) && warning.AsBoolean();
            }
            catch
            {
                return false;
            }
        }
    }
}
