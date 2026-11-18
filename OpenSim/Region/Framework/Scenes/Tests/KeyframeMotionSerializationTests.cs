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

using System;
using NUnit.Framework;
using OpenSim.Tests.Common;

namespace OpenSim.Region.Framework.Scenes.Tests
{
    /// <summary>
    /// KeyframeMotion data arrives inside object XML from untrusted sources, so it must be
    /// read without BinaryFormatter, while still accepting data written by older versions.
    /// </summary>
    [TestFixture]
    public class KeyframeMotionSerializationTests : OpenSimTestCase
    {
        // Written by the old BinaryFormatter based KeyframeMotion.Serialize(): PingPong mode,
        // 3 keyframes (one without position, one without rotation), 2 pending frames, running.
        private const string LegacyNrbf =
            "AAEAAAD/////AQAAAAAAAAAMAgAAAE9PcGVuU2ltLlJlZ2lvbi5GcmFtZXdvcmssIFZlcnNpb249MC45LjMuMSwgQ3VsdHVy" +
            "ZT1uZXV0cmFsLCBQdWJsaWNLZXlUb2tlbj1udWxsDAMAAABJT3Blbk1ldGF2ZXJzZVR5cGVzLCBWZXJzaW9uPTAuMC4wLjAs" +
            "IEN1bHR1cmU9bmV1dHJhbCwgUHVibGljS2V5VG9rZW49bnVsbAUBAAAALk9wZW5TaW0uUmVnaW9uLkZyYW1ld29yay5TY2Vu" +
            "ZXMuS2V5ZnJhbWVNb3Rpb24LAAAAFG1fc2VyaWFsaXplZFBvc2l0aW9uDm1fYmFzZVBvc2l0aW9uDm1fYmFzZVJvdGF0aW9u" +
            "Dm1fY3VycmVudEZyYW1lCG1fZnJhbWVzC21fa2V5ZnJhbWVzBm1fbW9kZQZtX2RhdGEJbV9ydW5uaW5nDG1faXRlcmF0aW9u" +
            "cwttX3NraXBMb29wcwQEBAQDBAQEAAAAFU9wZW5NZXRhdmVyc2UuVmVjdG9yMwMAAAAVT3Blbk1ldGF2ZXJzZS5WZWN0b3Iz" +
            "AwAAABhPcGVuTWV0YXZlcnNlLlF1YXRlcm5pb24DAAAAN09wZW5TaW0uUmVnaW9uLkZyYW1ld29yay5TY2VuZXMuS2V5ZnJh" +
            "bWVNb3Rpb24rS2V5ZnJhbWUCAAAArQFTeXN0ZW0uQ29sbGVjdGlvbnMuR2VuZXJpYy5MaXN0YDFbW09wZW5TaW0uUmVnaW9u" +
            "LkZyYW1ld29yay5TY2VuZXMuS2V5ZnJhbWVNb3Rpb24rS2V5ZnJhbWUsIE9wZW5TaW0uUmVnaW9uLkZyYW1ld29yaywgVmVy" +
            "c2lvbj0wLjkuMy4xLCBDdWx0dXJlPW5ldXRyYWwsIFB1YmxpY0tleVRva2VuPW51bGxdXTlPcGVuU2ltLlJlZ2lvbi5GcmFt" +
            "ZXdvcmsuU2NlbmVzLktleWZyYW1lTW90aW9uK0tleWZyYW1lW10CAAAAN09wZW5TaW0uUmVnaW9uLkZyYW1ld29yay5TY2Vu" +
            "ZXMuS2V5ZnJhbWVNb3Rpb24rUGxheU1vZGUCAAAAOU9wZW5TaW0uUmVnaW9uLkZyYW1ld29yay5TY2VuZXMuS2V5ZnJhbWVN" +
            "b3Rpb24rRGF0YUZvcm1hdAIAAAABCAgCAAAABfz///8VT3Blbk1ldGF2ZXJzZS5WZWN0b3IzAwAAAAFYAVkBWgAAAAsLCwMA" +
            "AAAAAAFDAAD+QgAA0EEB+/////z///8AAABDAAAAQwAAyEEF+v///xhPcGVuTWV0YXZlcnNlLlF1YXRlcm5pb24EAAAAAVgB" +
            "WQFaAVcAAAAACwsLCwMAAAAAAAAAAAAAABXvwz5eg2w/Bfn///83T3BlblNpbS5SZWdpb24uRnJhbWV3b3JrLlNjZW5lcy5L" +
            "ZXlmcmFtZU1vdGlvbitLZXlmcmFtZQcAAAAIUG9zaXRpb24IUm90YXRpb24NU3RhcnRSb3RhdGlvbgZUaW1lTVMJVGltZVRv" +
            "dGFsD0FuZ3VsYXJWZWxvY2l0eQ1TdGFydFBvc2l0aW9uAwQEAAAEBHVTeXN0ZW0uTnVsbGFibGVgMVtbT3Blbk1ldGF2ZXJz" +
            "ZS5WZWN0b3IzLCBPcGVuTWV0YXZlcnNlVHlwZXMsIFZlcnNpb249MC4wLjAuMCwgQ3VsdHVyZT1uZXV0cmFsLCBQdWJsaWNL" +
            "ZXlUb2tlbj1udWxsXV0YT3Blbk1ldGF2ZXJzZS5RdWF0ZXJuaW9uAwAAABhPcGVuTWV0YXZlcnNlLlF1YXRlcm5pb24DAAAA" +
            "CAgVT3Blbk1ldGF2ZXJzZS5WZWN0b3IzAwAAABVPcGVuTWV0YXZlcnNlLlZlY3RvcjMDAAAAAgAAAAoB+P////r///8AAAAA" +
            "Fe/DPgAAAABeg2w/Aff////6////AAAAAAAAAADzBDU/8wQ1P/QBAADuAgAAAfb////8////AAAAAAAAAAAAAAAAAfX////8" +
            "////AIABQwAA/EIAAOJBCQwAAAAJDQAAAAXy////N09wZW5TaW0uUmVnaW9uLkZyYW1ld29yay5TY2VuZXMuS2V5ZnJhbWVN" +
            "b3Rpb24rUGxheU1vZGUBAAAAB3ZhbHVlX18ACAIAAAADAAAABfH///85T3BlblNpbS5SZWdpb24uRnJhbWV3b3JrLlNjZW5l" +
            "cy5LZXlmcmFtZU1vdGlvbitEYXRhRm9ybWF0AQAAAAd2YWx1ZV9fAAgCAAAAAwAAAAEHAAAAAwAAAAQMAAAArQFTeXN0ZW0u" +
            "Q29sbGVjdGlvbnMuR2VuZXJpYy5MaXN0YDFbW09wZW5TaW0uUmVnaW9uLkZyYW1ld29yay5TY2VuZXMuS2V5ZnJhbWVNb3Rp" +
            "b24rS2V5ZnJhbWUsIE9wZW5TaW0uUmVnaW9uLkZyYW1ld29yaywgVmVyc2lvbj0wLjkuMy4xLCBDdWx0dXJlPW5ldXRyYWws" +
            "IFB1YmxpY0tleVRva2VuPW51bGxdXQMAAAAGX2l0ZW1zBV9zaXplCF92ZXJzaW9uBAAAOU9wZW5TaW0uUmVnaW9uLkZyYW1l" +
            "d29yay5TY2VuZXMuS2V5ZnJhbWVNb3Rpb24rS2V5ZnJhbWVbXQIAAAAICAkQAAAAAgAAAAIAAAAHDQAAAAABAAAAAwAAAAQ3" +
            "T3BlblNpbS5SZWdpb24uRnJhbWV3b3JrLlNjZW5lcy5LZXlmcmFtZU1vdGlvbitLZXlmcmFtZQIAAAAB7/////n///8B7v//" +
            "//z///8AAMA/AAAAwAAAUEAB7f////r///8AAAAAAAAAAPMENT/zBDU/Aez////6////AAAAAAAAAAAAAAAAAACAP9AHAADQ" +
            "BwAAAev////8////AAAAAAAAAAAAAAA/Aer////8////AAAAQwAAAEMAAMhBAen////5////CgHo////+v///wAAAAAV78M+" +
            "AAAAAF6DbD8B5/////r///8AAAAAAAAAAPMENT/zBDU/9AEAAO4CAAAB5v////z///8AAAAAAAAAAAAAAAAB5f////z///8A" +
            "gAFDAAD8QgAA4kEB5P////n///8B4/////z///8AAMC/AAAAQAAAUMAKAeL////6////AAAAAAAAAAAAAAAAAAAAAOgDAADo" +
            "AwAAAeH////8////AAAAAAAAAAAAAAAAAeD////8////AAAAAAAAAAAAAAAABxAAAAAAAQAAAAQAAAAEN09wZW5TaW0uUmVn" +
            "aW9uLkZyYW1ld29yay5TY2VuZXMuS2V5ZnJhbWVNb3Rpb24rS2V5ZnJhbWUCAAAAAd/////5////CgHe////+v///wAAAAAV" +
            "78M+AAAAAF6DbD8B3f////r///8AAAAAAAAAAPMENT/zBDU/9AEAAO4CAAAB3P////z///8AAAAAAAAAAAAAAAAB2/////z/" +
            "//8AgAFDAAD8QgAA4kEB2v////n///8B2f////z///8AAMC/AAAAQAAAUMAKAdj////6////AAAAAAAAAAAAAAAAAAAAAOgD" +
            "AADoAwAAAdf////8////AAAAAAAAAAAAAAAAAdb////8////AAAAAAAAAAAAAAAAAdX////5////CgoB1P////r///8AAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAB0/////z///8AAAAAAAAAAAAAAAAB0v////z///8AAAAAAAAAAAAAAAAB0f////n///8K" +
            "CgHQ////+v///wAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHP/////P///wAAAAAAAAAAAAAAAAHO/////P///wAAAAAAAAAA" +
            "AAAAAAs=";

        // The same motion in the current format, as written by Serialize().
        private const string Format1 =
            "S0ZNAQAAAUMAAP5CAADQQQAAAEMAAABDAADIQQAAAAAAAAAAFe/DPl6DbD8CAAAAABXvwz4AAAAAXoNsPwAAAAAAAAAA8wQ1" +
            "P/MENT/0AQAA7gIAAAAAAAAAAAAAAAAAAACAAUMAAPxCAADiQQIAAAACAAAAABXvwz4AAAAAXoNsPwAAAAAAAAAA8wQ1P/ME" +
            "NT/0AQAA7gIAAAAAAAAAAAAAAAAAAACAAUMAAPxCAADiQQEAAMC/AAAAQAAAUMAAAAAAAAAAAAAAAAAAAAAA6AMAAOgDAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADAAAAAwAAwD8AAADAAABQQAAAAAAAAAAA8wQ1P/MENT8AAAAAAAAAAAAAAAAAAIA/" +
            "0AcAANAHAAAAAAAAAAAAAAAAAD8AAABDAAAAQwAAyEECAAAAABXvwz4AAAAAXoNsPwAAAAAAAAAA8wQ1P/MENT/0AQAA7gIA" +
            "AAAAAAAAAAAAAAAAAACAAUMAAPxCAADiQQEAAMC/AAAAQAAAUMAAAAAAAAAAAAAAAAAAAAAA6AMAAOgDAAAAAAAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAADAAAAAwAAAAEHAAAAAwAAAA==";

        // A BinaryFormatter payload of a foreign [Serializable] type whose deserialization
        // constructor runs code. The old FromData() would construct it before the cast failed.
        private const string ForeignTypePayload =
            "AAEAAAD/////AQAAAAAAAAAMAgAAAEBiZmhhcm5lc3MsIFZlcnNpb249MS4wLjAuMCwgQ3VsdHVyZT1uZXV0cmFsLCBQdWJs" +
            "aWNLZXlUb2tlbj1udWxsBQEAAAAMTWFya2VyR2FkZ2V0AQAAAAFwAQIAAAAGAwAAAAF4Cw==";

        [Test]
        public void TestLegacyDataIsDecoded()
        {
            KeyframeMotion m = KeyframeMotion.FromData(null, Convert.FromBase64String(LegacyNrbf));
            Assert.That(m, Is.Not.Null);
            Assert.That(m.Data, Is.EqualTo(KeyframeMotion.DataFormat.Translation | KeyframeMotion.DataFormat.Rotation));
            Assert.That(Convert.ToBase64String(m.Serialize()), Is.EqualTo(Format1));
        }

        [Test]
        public void TestCurrentFormatRoundTrip()
        {
            KeyframeMotion m = KeyframeMotion.FromData(null, Convert.FromBase64String(Format1));
            Assert.That(m, Is.Not.Null);
            Assert.That(Convert.ToBase64String(m.Serialize()), Is.EqualTo(Format1));
        }

        [Test]
        public void TestForeignTypeIsRejected()
        {
            Assert.That(KeyframeMotion.FromData(null, Convert.FromBase64String(ForeignTypePayload)), Is.Null);
        }

        [Test]
        public void TestBadDataIsRejected()
        {
            Assert.That(KeyframeMotion.FromData(null, null), Is.Null);
            Assert.That(KeyframeMotion.FromData(null, Array.Empty<byte>()), Is.Null);
            Assert.That(KeyframeMotion.FromData(null, new byte[] { 1, 2, 3, 4, 5 }), Is.Null);

            byte[] good = Convert.FromBase64String(Format1);

            // every truncation must fail cleanly
            for (int len = 1; len < good.Length; ++len)
                Assert.That(KeyframeMotion.FromData(null, good.AsSpan(0, len).ToArray()), Is.Null, "length " + len);

            // unknown format version
            byte[] badVersion = (byte[])good.Clone();
            badVersion[3] = 99;
            Assert.That(KeyframeMotion.FromData(null, badVersion), Is.Null);

            // frame count larger than the data, must not allocate or throw
            byte[] hugeCount = (byte[])good.Clone();
            int countOffset = 4 + 12 + 12 + 16 + KeyframeSize(good, 4 + 12 + 12 + 16);
            BitConverter.GetBytes(int.MaxValue).CopyTo(hugeCount, countOffset);
            Assert.That(KeyframeMotion.FromData(null, hugeCount), Is.Null);
        }

        private static int KeyframeSize(byte[] data, int offset)
        {
            byte flags = data[offset];
            return 1 + ((flags & 1) != 0 ? 12 : 0) + ((flags & 2) != 0 ? 16 : 0) + 16 + 4 + 4 + 12 + 12;
        }
    }
}
