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
using System.Reflection;
using System.Threading;

using log4net;
using Mono.Addins;
using Nini.Config;
using OpenMetaverse;

using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Services.Connectors.Hypergrid;
using OpenSim.Services.Interfaces;

namespace OpenSim.Region.CoreModules.Framework.UserManagement
{
    /// <summary>
    /// Gets additional information about Hypergrid visitors from their home grids.
    /// </summary>
    [Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "VisitorInfoModule")]
    public class VisitorInfoModule : INonSharedRegionModule, IVisitorInfo
    {
        private static readonly ILog m_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        // How long to cache a successful answer
        private const int AnswerExpireSeconds = 3600;

        // How long to cache a failed answer
        private const int FailureExpireSeconds = 600;

        private class Entry
        {
            public string HomeURI;
            public int Flags;
            public UUID SponsorID;

            // Whether the home grid answered. Done is set when the request ends, even if it fails.
            public volatile bool Answered;

            public readonly long Started = Environment.TickCount64;
            public readonly ManualResetEventSlim Done = new(false);
        }

        private readonly ExpiringCacheOS<UUID, Entry> m_entries = new(60000);
        private Scene m_scene;

        #region INonSharedRegionModule

        public string Name => "VisitorInfoModule";

        public Type ReplaceableInterface => null;

        public void Initialise(IConfigSource source)
        {
        }

        public void AddRegion(Scene scene)
        {
            m_scene = scene;
            scene.RegisterModuleInterface<IVisitorInfo>(this);
            scene.EventManager.OnMakeRootAgent += OnMakeRootAgent;
        }

        public void RegionLoaded(Scene scene)
        {
        }

        public void RemoveRegion(Scene scene)
        {
            scene.EventManager.OnMakeRootAgent -= OnMakeRootAgent;
            scene.UnregisterModuleInterface<IVisitorInfo>(this);
            m_scene = null;
        }

        public void Close()
        {
            m_entries.Dispose();
        }

        #endregion

        #region IVisitorInfo

        public bool RequestInfo(UUID agentID, string homeURI, int waitMs)
        {
            Entry entry;
            bool ask = false;

            homeURI = homeURI?.Trim().TrimEnd('/') ?? string.Empty;
            if (homeURI.Length == 0 || IsLocalUser(agentID))
                return false;

            lock (m_entries)
            {
                // An answer counts only for the home URI that we asked. The home URI comes from
                // other grids, and a grid might send a false one. So if this call has a different
                // home URI than the cached answer, then we ask again.
                if (!m_entries.TryGetValue(agentID, out entry) || entry.HomeURI != homeURI)
                {
                    entry = new Entry() { HomeURI = homeURI };
                    m_entries.AddOrUpdate(agentID, entry, FailureExpireSeconds);
                    ask = true;
                }
            }

            if (ask)
                Util.FireAndForget(delegate { AskHomeGrid(agentID, entry); }, null, "VisitorInfoModule.AskHomeGrid");

            // The wait counts from the start of the *initial* request (which isn't necessarily
            // this one)
            long remaining = waitMs - (Environment.TickCount64 - entry.Started);
            if (remaining > 0)
                entry.Done.Wait((int)remaining);

            return entry.Answered;
        }

        public int GetFlags(UUID agentID)
        {
            return m_entries.TryGetValue(agentID, out Entry entry) ? entry.Flags : 0;
        }

        public UUID GetSponsorID(UUID agentID)
        {
            return m_entries.TryGetValue(agentID, out Entry entry) ? entry.SponsorID : UUID.Zero;
        }

        #endregion

        private bool IsLocalUser(UUID agentID)
        {
            return m_scene.UserAccountService.GetUserAccount(m_scene.RegionInfo.ScopeID, agentID) is not null;
        }

        private void OnMakeRootAgent(ScenePresence sp)
        {
            if (sp.IsNPC)
                return;

            // Visitors from other grids usually come with a request already. But a visitor can
            // arrive without one, for example from a neighboring region.
            AgentCircuitData circuit = m_scene.AuthenticateHandler.GetAgentCircuitData(sp.UUID);
            string homeURI = string.Empty;
            if (circuit?.ServiceURLs is not null && circuit.ServiceURLs.TryGetValue("HomeURI", out object uri))
                homeURI = uri?.ToString();
            RequestInfo(sp.UUID, homeURI, 0);

            // The answer may have come before the presence existed
            int flags = GetFlags(sp.UUID);
            if (flags != 0)
                Util.FireAndForget(delegate { ApplyFlags(sp.UUID, flags); }, null, "VisitorInfoModule.ApplyFlags");
        }

        private void AskHomeGrid(UUID agentID, Entry entry)
        {
            bool answered = false;
            try
            {
                Dictionary<string, object> info = new UserAgentServiceConnector(entry.HomeURI).GetUserInfo(agentID);
                if (info.TryGetValue("result", out object result) && "success".Equals(result?.ToString()))
                {
                    answered = true;
                    if (info.TryGetValue("user_flags", out object flags) && flags is not null)
                        entry.Flags = Convert.ToInt32(flags) & Constants.UserFlagAutomated;
                    if (info.TryGetValue("user_sponsor", out object sponsor) && UUID.TryParse(sponsor?.ToString(), out UUID sponsorID))
                        entry.SponsorID = sponsorID;
                }
            }
            catch (Exception e)
            {
                m_log.DebugFormat("[VISITOR INFO]: Couldn't get the flags and sponsor of {0} from {1}: {2}", agentID, entry.HomeURI, e.Message);
            }

            if (answered)
            {
                lock (m_entries)
                {
                    if (m_entries.TryGetValue(agentID, out Entry current) && current == entry)
                        m_entries.AddOrUpdate(agentID, entry, AnswerExpireSeconds);
                }
            }

            entry.Answered = answered;
            entry.Done.Set();

            if (entry.Flags != 0)
            {
                ApplyFlags(agentID, entry.Flags);

                // This asks the home grid again, for the sponsor. Here it's in a thread already.
                UserAccount sponsor = GetSponsorInfo(agentID);
                m_log.InfoFormat("[VISITOR INFO]: {0} is a bot, according to {1}. Sponsor: {2}",
                    agentID, entry.HomeURI,
                    sponsor is not null ? $"{sponsor.Name} ({sponsor.PrincipalID})" :
                    entry.SponsorID.IsZero() ? "none" : $"{entry.SponsorID}, whose name the home grid didn't give");
            }
        }

        public UserAccount GetSponsorInfo(UUID agentID)
        {
            // The sponsor is a user of the visitor's home grid, so ask that grid. A local user has
            // no entry here.
            if (!m_entries.TryGetValue(agentID, out Entry entry) || entry.SponsorID.IsZero())
                return null;

            try
            {
                Dictionary<string, object> info = new UserAgentServiceConnector(entry.HomeURI).GetUserInfo(entry.SponsorID);
                if (!info.TryGetValue("result", out object result) || !"success".Equals(result?.ToString()))
                    return null;

                UserAccount sponsor = new(UUID.Zero, entry.SponsorID,
                    info.TryGetValue("user_firstname", out object first) ? first?.ToString() : string.Empty,
                    info.TryGetValue("user_lastname", out object last) ? last?.ToString() : string.Empty,
                    string.Empty)
                {
                    LocalToGrid = false
                };
                sponsor.ServiceURLs["HomeURI"] = entry.HomeURI;
                if (info.TryGetValue("user_flags", out object flags) && flags is not null)
                    sponsor.UserFlags = Convert.ToInt32(flags);
                if (info.TryGetValue("user_created", out object created) && created is not null)
                    sponsor.Created = Convert.ToInt32(created);
                if (info.TryGetValue("user_title", out object title))
                    sponsor.UserTitle = title?.ToString() ?? string.Empty;
                return sponsor;
            }
            catch (Exception e)
            {
                m_log.DebugFormat("[VISITOR INFO]: Couldn't get the sponsor {0} from {1}: {2}", entry.SponsorID, entry.HomeURI, e.Message);
                return null;
            }
        }

        /// <summary>
        /// Gives a visitor in the region the flags that their home grid sent. Then sends the
        /// visitor home if the estate doesn't allow AI-controlled avatars.
        /// </summary>
        private void ApplyFlags(UUID agentID, int flags)
        {
            Scene scene = m_scene;
            if (scene is null)
                return;

            ScenePresence sp = scene.GetScenePresence(agentID);
            if (sp is null || sp.IsDeleted)
                return;

            sp.UserFlags |= flags;

            if (sp.IsChildAgent || !scene.m_strictAccessControl || scene.Permissions.IsGod(agentID))
                return;

            if (!scene.RegionInfo.EstateSettings.DeniesBot(agentID, sp.UserFlags))
                return;

            m_log.InfoFormat("[VISITOR INFO]: Sending {0} ({1}) home from {2}, because the avatar is AI-controlled",
                sp.Name, agentID, scene.RegionInfo.RegionName);

            sp.ControllingClient.SendAlertMessage("This region doesn't allow AI-controlled avatars.");
            if (!scene.TeleportClientHome(agentID, sp.ControllingClient))
            {
                sp.ControllingClient.Kick("This region doesn't allow AI-controlled avatars, and the teleport home failed - you have been logged out.");
                scene.CloseAgent(agentID, false);
            }
        }
    }
}
