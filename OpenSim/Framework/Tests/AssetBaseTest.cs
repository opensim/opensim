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
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using OpenMetaverse;
using OpenSim.Tests.Common;

namespace OpenSim.Framework.Tests
{
    [TestFixture]
    public class AssetBaseTest : OpenSimTestCase
    {
        [Test]
        public void TestContainsReferences()
        {
            CheckContainsReferences(AssetType.Bodypart, true);
            CheckContainsReferences(AssetType.Clothing, true);

            CheckContainsReferences(AssetType.Animation, false);
            CheckContainsReferences(AssetType.CallingCard, false);
            CheckContainsReferences(AssetType.Folder     , false);
            CheckContainsReferences(AssetType.Gesture    , false);
            CheckContainsReferences(AssetType.ImageJPEG  , false);
            CheckContainsReferences(AssetType.ImageTGA   , false);
            CheckContainsReferences(AssetType.Landmark   , false);
            CheckContainsReferences(AssetType.LSLBytecode, false);
            CheckContainsReferences(AssetType.LSLText, false);
            CheckContainsReferences(AssetType.Notecard, false);
            CheckContainsReferences(AssetType.Object, false);
            CheckContainsReferences(AssetType.Simstate, false);
            CheckContainsReferences(AssetType.Sound, false);
            CheckContainsReferences(AssetType.SoundWAV, false);
            CheckContainsReferences(AssetType.Texture, false);
            CheckContainsReferences(AssetType.TextureTGA, false);
            CheckContainsReferences(AssetType.Unknown, false);
        }

        // An AssetBase written by the old flotsam cache with BinaryFormatter.
        private const string LegacyCacheFile =
            "AAEAAAD/////AQAAAAAAAAAMAgAAAEhPcGVuU2ltLkZyYW1ld29yaywgVmVyc2lvbj0wLjkuMy4xLCBDdWx0dXJlPW5ldXRy" +
            "YWwsIFB1YmxpY0tleVRva2VuPW51bGwFAQAAABtPcGVuU2ltLkZyYW1ld29yay5Bc3NldEJhc2UDAAAABm1fZGF0YQptX21l" +
            "dGFkYXRhEG1fdXBsb2FkQXR0ZW1wdHMHBAACH09wZW5TaW0uRnJhbWV3b3JrLkFzc2V0TWV0YWRhdGECAAAACAIAAAAJAwAA" +
            "AAkEAAAAAAAAAA8DAAAACAAAAAIBAgMEBfr7/AwFAAAASU9wZW5NZXRhdmVyc2VUeXBlcywgVmVyc2lvbj0wLjAuMC4wLCBD" +
            "dWx0dXJlPW5ldXRyYWwsIFB1YmxpY0tleVRva2VuPW51bGwFBAAAAB9PcGVuU2ltLkZyYW1ld29yay5Bc3NldE1ldGFkYXRh" +
            "DAAAAAhtX2Z1bGxpZARtX2lkBm1fbmFtZQ1tX2Rlc2NyaXB0aW9uD21fY3JlYXRpb25fZGF0ZQZtX3R5cGUObV9jb250ZW50" +
            "X3R5cGUGbV9zaGExB21fbG9jYWwLbV90ZW1wb3JhcnkLbV9jcmVhdG9yaWQHbV9mbGFncwQBAQEAAAEHAAABBBJPcGVuTWV0" +
            "YXZlcnNlLlVVSUQFAAAADQoCAQEcT3BlblNpbS5GcmFtZXdvcmsuQXNzZXRGbGFncwIAAAACAAAABfr///8ST3Blbk1ldGF2" +
            "ZXJzZS5VVUlEAQAAAARHdWlkAwtTeXN0ZW0uR3VpZAUAAAAE+f///wtTeXN0ZW0uR3VpZAsAAAACX2ECX2ICX2MCX2QCX2UC" +
            "X2YCX2cCX2gCX2kCX2oCX2sAAAAAAAAAAAAAAAgHBwICAgICAgICPSwbCl9OYUCCk6S1xtfo+QYIAAAAJDBhMWIyYzNkLTRl" +
            "NWYtNDA2MS04MjkzLWE0YjVjNmQ3ZThmOQYJAAAADGxlZ2FjeSBhc3NldAYKAAAAFWNhY2hlZCBieSBvbGQgZmxvdHNhbQCg" +
            "xnhrRd9IBwoKAQAGCwAAACQxMTExMTExMS0yMjIyLTMzMzMtNDQ0NC01NTU1NTU1NTU1NTUF9P///xxPcGVuU2ltLkZyYW1l" +
            "d29yay5Bc3NldEZsYWdzAQAAAAd2YWx1ZV9fAAgCAAAABgAAAAs=";

        [Test]
        public void TestLegacyCacheFileDecodes()
        {
            Assert.That(AssetBase.DecodeFromNRBF(Convert.FromBase64String(LegacyCacheFile), out AssetBase a), Is.True);
            CheckLegacyAsset(a);
            // legacy data is not mistaken for the current cache format
            Assert.That(AssetBase.TryDecodeCacheFormat(Convert.FromBase64String(LegacyCacheFile), out _), Is.False);
        }

        [Test]
        public void TestCacheFormatRoundTrip()
        {
            Assert.That(AssetBase.DecodeFromNRBF(Convert.FromBase64String(LegacyCacheFile), out AssetBase a), Is.True);
            a.Metadata.SHA1 = new byte[20];
            a.Metadata.ContentType = "text/plain";
            a.Type = (sbyte)AssetType.Notecard;

            byte[] bytes;
            using (System.IO.MemoryStream ms = new System.IO.MemoryStream())
            {
                a.WriteCacheFormat(ms);
                bytes = ms.ToArray();
            }
            Assert.That(AssetBase.TryDecodeCacheFormat(bytes, out AssetBase b), Is.True);
            CheckLegacyAsset(b);
            Assert.That(b.Metadata.ContentType, Is.EqualTo("text/plain"));
            Assert.That(b.Metadata.SHA1, Is.EqualTo(a.Metadata.SHA1));

            for (int len = 0; len < bytes.Length; ++len)
                Assert.That(AssetBase.TryDecodeCacheFormat(bytes.AsSpan(0, len).ToArray(), out _), Is.False, "length " + len);

            // data length larger than the file
            byte[] bad = (byte[])bytes.Clone();
            BitConverter.GetBytes(int.MaxValue).CopyTo(bad, bad.Length - a.Data.Length - 4);
            Assert.That(AssetBase.TryDecodeCacheFormat(bad, out _), Is.False);
        }

        private static void CheckLegacyAsset(AssetBase a)
        {
            Assert.That(a.FullID, Is.EqualTo(new UUID("0a1b2c3d-4e5f-4061-8293-a4b5c6d7e8f9")));
            Assert.That(a.Name, Is.EqualTo("legacy asset"));
            Assert.That(a.Description, Is.EqualTo("cached by old flotsam"));
            Assert.That(a.Type, Is.EqualTo((sbyte)AssetType.Notecard));
            Assert.That(a.CreatorID, Is.EqualTo("11111111-2222-3333-4444-555555555555"));
            Assert.That(a.Local, Is.True);
            Assert.That(a.Temporary, Is.False);
            Assert.That(a.Flags, Is.EqualTo(AssetFlags.Rewritable | AssetFlags.Collectable));
            Assert.That(a.Metadata.CreationDate, Is.EqualTo(new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc)));
            Assert.That(a.Data, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 250, 251, 252 }));
        }

        private void CheckContainsReferences(AssetType assetType, bool expected)
        {
            AssetBase asset = new AssetBase(UUID.Zero, String.Empty, (sbyte)assetType, UUID.Zero.ToString());
            bool actual = asset.ContainsReferences;
            Assert.AreEqual(expected, actual, "Expected "+assetType+".ContainsReferences to be "+expected+" but was "+actual+".");
        }
    }
}
