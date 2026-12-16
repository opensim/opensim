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
using OpenSim.Services.Interfaces;

namespace OpenSim.Region.Framework.Interfaces
{
    /// <summary>
    /// Information about a Hypergrid visitor, that is supplied by its home grid in get_user_info.
    /// Currently this is meant to give information about bot avatars, so we only provide two items:
    /// The flag Constants.UserFlagAutomated, and the bot's human sponsor.
    /// </summary>
    public interface IVisitorInfo
    {
        /// <summary>
        /// Requests a visitor's information from their home grid.
        /// </summary>
        /// <remarks>
        /// The request is asynchronous. That's because the home grid might be slow, and we don't
        /// want to delay the visitor while we wait for the grid's answer. But sometimes we need the
        /// answer before we can continue. In that case, call this function with waitMs > 0. Then
        /// the call waits for the answer, up to waitMs.
        ///
        /// It's safe to call this function many times. Only the first call starts a request. A
        /// later call joins the request that's already running, or it uses the answer that's
        /// already cached.
        ///
        /// Here's how the region uses this. When a Hypergrid visitor asks to enter the region, we
        /// call this function with waitMs = 0. That starts the request, but it doesn't delay the
        /// visitor. Later, while the visitor enters, we might find that the estate doesn't allow
        /// AI-controlled avatars. Then we need to know whether the visitor is a bot, before we let
        /// them in. So we call this function again, this time with waitMs > 0.
        ///
        /// waitMs counts from the start of the request, *not* from this call. For example, if the
        /// request started 2 seconds ago and waitMs is 5000, then this call waits up to 3 seconds.
        ///
        /// If the call returns true, then you can call GetFlags, GetSponsorID and GetSponsorInfo,
        /// and get the information that the visitor's home grid sent. If it returns false then
        /// these functions return "not known".
        ///
        /// The response could still arrive later. That also works, because at that point the estate
        /// will boot the avatar if it's AI-controlled (again, only if that's the estate's policy).
        ///
        /// The region caches a successful answer for an hour, and a failure for 10 minutes. While
        /// we have a cached result, this function returns immediately.
        /// </remarks>
        /// <returns>
        /// True if the home grid's answer is available. False if the request is still pending or
        /// has failed. Also false if the user is local, or if homeURI is empty.
        /// </returns>
        bool RequestInfo(UUID agentID, string homeURI, int waitMs);

        /// <summary>
        /// The visitor's flags, or 0 if not known.
        /// </summary>
        int GetFlags(UUID agentID);

        /// <summary>
        /// The visitor's human sponsor, or UUID.Zero. The UUID belongs to the visitor's home grid.
        /// </summary>
        UUID GetSponsorID(UUID agentID);

        /// <summary>
        /// The account of a bot's human sponsor.
        /// null if the visitor doesn't have a sponsor or the region can't get it.
        /// </summary>
        UserAccount GetSponsorInfo(UUID agentID);
    }
}
