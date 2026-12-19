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

/* TODO
using System;
using NUnit.Framework;
using OpenSim.Region.ScriptEngine.Yengine;
using OpenSim.Tests.Common;

namespace OpenSim.Region.ScriptEngine.YEngine.Tests
{
    /// <summary>
    /// YEngine script state can hold exceptions caught by scripts. Older versions saved them
    /// with BinaryFormatter; that data must be read without BinaryFormatter.
    /// </summary>
    [TestFixture]
    public class YEngineLegacyStateTests : OpenSimTestCase
    {
        // a System.NullReferenceException, as saved by BinaryFormatter (Ser.SYSERIAL)
        private const string LegacySysSerial =
            "AAEAAAD/////AQAAAAAAAAAEAQAAAB1TeXN0ZW0uTnVsbFJlZmVyZW5jZUV4Y2VwdGlvbgwAAAAJQ2xhc3NOYW1lB01lc3Nh" +
            "Z2UERGF0YQ5Jbm5lckV4Y2VwdGlvbgdIZWxwVVJMEFN0YWNrVHJhY2VTdHJpbmcWUmVtb3RlU3RhY2tUcmFjZVN0cmluZxBS" +
            "ZW1vdGVTdGFja0luZGV4D0V4Y2VwdGlvbk1ldGhvZAdIUmVzdWx0BlNvdXJjZQ1XYXRzb25CdWNrZXRzAQEDAwEBAQABAAEH" +
            "HlN5c3RlbS5Db2xsZWN0aW9ucy5JRGljdGlvbmFyeRBTeXN0ZW0uRXhjZXB0aW9uCAgCBgIAAAAdU3lzdGVtLk51bGxSZWZl" +
            "cmVuY2VFeGNlcHRpb24GAwAAADVPYmplY3QgcmVmZXJlbmNlIG5vdCBzZXQgdG8gYW4gaW5zdGFuY2Ugb2YgYW4gb2JqZWN0" +
            "LgoKCgYEAAAAISAgIGF0IFByb2dyYW0uR2VuKFN0cmluZyBvdXRGaWxlKQoAAAAACgNAAIAGBQAAAAliZmhhcm5lc3MKCw==";

        // a ScriptThrownException("boom from script"), as saved by BinaryFormatter (Ser.THROWNEX)
        private const string LegacyThrownEx =
            "AAEAAAD/////AQAAAAAAAAAMAgAAAFpPcGVuU2ltLlJlZ2lvbi5TY3JpcHRFbmdpbmUuWUVuZ2luZSwgVmVyc2lvbj0wLjAu" +
            "MC4wLCBDdWx0dXJlPW5ldXRyYWwsIFB1YmxpY0tleVRva2VuPW51bGwFAQAAADlPcGVuU2ltLlJlZ2lvbi5TY3JpcHRFbmdp" +
            "bmUuWWVuZ2luZS5TY3JpcHRUaHJvd25FeGNlcHRpb24MAAAACUNsYXNzTmFtZQdNZXNzYWdlBERhdGEOSW5uZXJFeGNlcHRp" +
            "b24HSGVscFVSTBBTdGFja1RyYWNlU3RyaW5nFlJlbW90ZVN0YWNrVHJhY2VTdHJpbmcQUmVtb3RlU3RhY2tJbmRleA9FeGNl" +
            "cHRpb25NZXRob2QHSFJlc3VsdAZTb3VyY2UNV2F0c29uQnVja2V0cwEBAwMBAQEAAQABBx5TeXN0ZW0uQ29sbGVjdGlvbnMu" +
            "SURpY3Rpb25hcnkQU3lzdGVtLkV4Y2VwdGlvbggIAgIAAAAGAwAAADlPcGVuU2ltLlJlZ2lvbi5TY3JpcHRFbmdpbmUuWWVu" +
            "Z2luZS5TY3JpcHRUaHJvd25FeGNlcHRpb24GBAAAABBib29tIGZyb20gc2NyaXB0CgoKBgUAAAAhICAgYXQgUHJvZ3JhbS5H" +
            "ZW4oU3RyaW5nIG91dEZpbGUpCgAAAAAKABUTgAYGAAAACWJmaGFybmVzcwoL";

        // a foreign [Serializable] type whose deserialization constructor runs code
        private const string ForeignTypePayload =
            "AAEAAAD/////AQAAAAAAAAAMAgAAAEBiZmhhcm5lc3MsIFZlcnNpb249MS4wLjAuMCwgQ3VsdHVyZT1uZXV0cmFsLCBQdWJs" +
            "aWNLZXlUb2tlbj1udWxsBQEAAAAMTWFya2VyR2FkZ2V0AQAAAAFwAQIAAAAGAwAAAAF4Cw==";

        [Test]
        public void TestLegacySystemException()
        {
            Assert.That(XMRInstAbstract.TryDecodeLegacyException(Convert.FromBase64String(LegacySysSerial),
                out string type, out string message, out string stack), Is.True);
            Assert.That(type, Is.EqualTo("System.NullReferenceException"));
            Assert.That(message, Is.EqualTo("Object reference not set to an instance of an object."));
            Assert.That(stack, Is.Not.Empty);
        }

        [Test]
        public void TestLegacyThrownException()
        {
            Assert.That(XMRInstAbstract.TryDecodeLegacyException(Convert.FromBase64String(LegacyThrownEx),
                out string type, out string message, out string stack), Is.True);
            Assert.That(type, Is.EqualTo("OpenSim.Region.ScriptEngine.Yengine.ScriptThrownException"));
            Assert.That(message, Is.EqualTo("boom from script"));
            Assert.That(stack, Is.Not.Empty);
        }

        [Test]
        public void TestForeignTypeIsRejected()
        {
            Assert.That(XMRInstAbstract.TryDecodeLegacyException(Convert.FromBase64String(ForeignTypePayload),
                out _, out _, out _), Is.False);
            Assert.That(XMRInstAbstract.TryDecodeLegacyException(new byte[] { 0, 1, 2, 3 }, out _, out _, out _), Is.False);
        }

        [Test]
        public void TestRestoredExceptionKeepsScriptVisibleValues()
        {
            Exception e = new ScriptRestoredException("NullReferenceException", "msg", "  at x");
            Assert.That(XMRInstAbstract.xmrExceptionTypeName(e), Is.EqualTo("NullReferenceException"));
            Assert.That(XMRInstAbstract.xmrExceptionMessage(e), Is.EqualTo("msg"));
            Assert.That(e.StackTrace, Is.EqualTo("  at x"));

            ScriptThrownException t = ScriptThrownException.Restore("boom", "  at y");
            Assert.That(XMRInstAbstract.xmrExceptionTypeName(t), Is.EqualTo("ScriptThrownException"));
            Assert.That(t.Message, Is.EqualTo("boom"));
            Assert.That(t.StackTrace, Is.EqualTo("  at y"));
        }
    }
}
*/
