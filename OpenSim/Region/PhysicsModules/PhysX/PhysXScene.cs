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
using log4net;
using Nini.Config;
using OpenMetaverse;
using OpenMetaverse.StructuredData;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Region.PhysicsModules.SharedBase;

namespace OpenSim.Region.PhysicsModule.PhysX
{
    /// <summary>
    /// PhysicsScene backed by one NVIDIA PhysX PxScene. The simulation runs
    /// at a fixed step; Simulate() accumulates wall time and takes as many
    /// steps as fit, the same scheme ubOde uses.
    /// </summary>
    public class PhysXScene : PhysicsScene
    {
        private static readonly ILog m_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private readonly Scene m_frameWorkScene;
        private readonly IConfigSource m_config;
        private readonly object m_simLock = new object();

        private PhysXApi m_api;
        private IMesher m_mesher;
        private readonly List<PhysXCharacter> m_characters = new List<PhysXCharacter>();
        private readonly List<PhysXPrim> m_prims = new List<PhysXPrim>();
        private readonly HashSet<PhysXPrim> m_activePrims = new HashSet<PhysXPrim>();
        private readonly HashSet<PhysXPrim> m_subscribedPrims = new HashSet<PhysXPrim>();
        private readonly HashSet<PhysXPrim> m_kinematicPrims = new HashSet<PhysXPrim>();

        /// <summary>Kinematic prims are watched so they can turn static again when idle. Called under the scene lock.</summary>
        internal void SetPrimKinematic(PhysXPrim prim, bool kinematic)
        {
            if (kinematic)
                m_kinematicPrims.Add(prim);
            else
                m_kinematicPrims.Remove(prim);
        }
        private readonly Dictionary<IntPtr, PhysXPrim> m_actorPrims = new Dictionary<IntPtr, PhysXPrim>();
        private float m_gravity = -9.8f;

        /// <summary>Native actor to prim, for query and contact results. Called under the scene lock.</summary>
        internal void RegisterActor(IntPtr actor, PhysXPrim prim)
        {
            m_actorPrims[actor] = prim;
        }

        internal void UnregisterActor(IntPtr actor)
        {
            m_actorPrims.Remove(actor);
        }

        internal PhysXPrim FindPrim(IntPtr actor)
        {
            return m_actorPrims.TryGetValue(actor, out PhysXPrim prim) ? prim : null;
        }

        // Bodies currently inside a volume detect (trigger actor, other actor).
        // PhysX reports only entry and exit; the prim must hear every interval.
        private readonly HashSet<(IntPtr, IntPtr)> m_triggerPairs = new HashSet<(IntPtr, IntPtr)>();

        /// <summary>From PhysXApi inside fetchResults, under the scene lock.</summary>
        private void OnContact(IntPtr actor0, IntPtr actor1, Vector3 position, Vector3 normal, float depth)
        {
            PhysXPrim prim0 = FindPrim(actor0);
            PhysXPrim prim1 = FindPrim(actor1);
            bool ground0 = actor0 == m_api.TerrainActor;
            bool ground1 = actor1 == m_api.TerrainActor;
            if ((prim0 == null && !ground0) || (prim1 == null && !ground1))
                return;                 // an avatar's controller: avatars report their own contacts

            if (prim0 != null)
                prim0.CollisionScore += 1f;
            if (prim1 != null)
                prim1.CollisionScore += 1f;

            // PhysX's normal points from actor1 towards actor0.
            if (prim0 != null)
                prim0.AddCollisionEvent(ground1 ? 0 : prim1.LocalID, new ContactPoint(position, -normal, depth, false));
            if (prim1 != null)
                prim1.AddCollisionEvent(ground0 ? 0 : prim0.LocalID, new ContactPoint(position, normal, depth, false));
        }

        private void OnTrigger(IntPtr triggerActor, IntPtr otherActor, bool entered)
        {
            if (entered)
                m_triggerPairs.Add((triggerActor, otherActor));
            else
                m_triggerPairs.Remove((triggerActor, otherActor));
        }

        /// <summary>A volume detect turned solid or phantom: nothing is inside it any more.</summary>
        internal void ForgetTriggerPairs(IntPtr triggerActor)
        {
            m_triggerPairs.RemoveWhere(pair => pair.Item1 == triggerActor);
        }

        private void ReportTriggerPairs()
        {
            if (m_triggerPairs.Count == 0)
                return;
            List<(IntPtr, IntPtr)> stale = null;
            foreach ((IntPtr trigger, IntPtr other) in m_triggerPairs)
            {
                PhysXPrim vd = FindPrim(trigger);
                PhysXPrim body = FindPrim(other);
                if (vd == null || body == null)
                {
                    (stale ??= new List<(IntPtr, IntPtr)>()).Add((trigger, other));
                    continue;
                }
                vd.AddVDTCCollisionEvent(body.LocalID, new ContactPoint(body.Position, Vector3.UnitZ, 0f, false));
            }
            if (stale != null)
                foreach ((IntPtr, IntPtr) pair in stale)
                    m_triggerPairs.Remove(pair);
        }

        internal void SetPrimSubscribed(PhysXPrim prim, bool subscribed)
        {
            if (subscribed)
                m_subscribedPrims.Add(prim);
            else
                m_subscribedPrims.Remove(prim);
        }

        /// <summary>Dynamic prims are polled after every step; statics are not. Called under the scene lock.</summary>
        internal void SetPrimActive(PhysXPrim prim, bool active)
        {
            if (active)
                m_activePrims.Add(prim);
            else
                m_activePrims.Remove(prim);
        }

        /// <summary>Taken for every native call outside Simulate.</summary>
        internal object SimLock { get { return m_simLock; } }

        /// <summary>The region's mesher (Meshmerizer or ubODEMeshmerizer), available after RegionLoaded.</summary>
        internal IMesher Mesher { get { return m_mesher; } }

        // Fixed step, matching ubOde's 50 Hz. Half a step of slack avoids
        // taking a step when the heartbeat arrives slightly early.
        private float m_fixedStep = 0.02f;
        private float m_halfStep;
        private float m_stepTime;
        private double m_lastFrame;
        private int m_frameCount;

        // Region water height; used for buoyancy and FloatOnWater, not a collider.
        private float m_waterLevel;

        // Optional sea waves on top of m_waterLevel ([PhysX] Waves = true), null when off.
        // The waves are asked in grid-wide metres at the time the current frame started.
        private PhysXWaves m_waves;
        private float m_waveHeight = 1f;
        private float m_waveStyle = 0.2f;
        private float m_waveDirection = 90f;
        private bool m_wavesFromEnvironment = true;
        private ISimulatorFeaturesModule m_simFeatures;

        // [PhysX] WaveViewerWarning: on a waves region, a visitor whose viewer does not draw the waves gets a
        // popup with a download link, once per visit. A viewer draws them when its name holds one of
        // WaveViewerNames (DreamStorm reports "Firestorm-DreamStorm", the first build "Firestorm-Water").
        private bool m_viewerWarning = true;
        private string m_viewerUrl = "https://github.com/Outworldz/DreamStorm/releases";
        private string m_viewerMessage = "This region uses the DreamStorm viewer to make water. Download it here:";
        private string[] m_viewerNames = { "DreamStorm", "Water" };
        private readonly HashSet<UUID> m_viewerWarned = new HashSet<UUID>();
        private const int ViewerWarningDelayMs = 5000;

        // [PhysX] FloatByDensity: physical prims float or sink in water by their
        // density (Archimedes), against this water density in kg/m^3.
        private bool m_floatByDensity;
        private float m_waterDensity = 1025f;

        // [PhysX] ScriptWaterWaves: llWater returns the wave height instead of the flat
        // level. A test switch for wave diagnostics; SL content expects flat llWater.
        private bool m_scriptWaterWaves;
        private double m_nextWaveDirectionCheck;
        private double m_regionOriginX;
        private double m_regionOriginY;
        private double m_waveTime;

        // Copy of the last heightmap, indexed [y * sizeX + x], for height lookups.
        private float[] m_heightMap;
        private int m_heightMapSizeX;
        private int m_heightMapSizeY;

        /// <summary>Mean water height, without waves.</summary>
        internal float WaterLevel { get { return m_waterLevel; } }

        internal bool FloatByDensity { get { return m_floatByDensity; } }

        internal float WaterDensity { get { return m_waterDensity; } }

        /// <summary>Highest the water surface can be anywhere: the level plus the highest crest.</summary>
        internal bool HasWaves { get { return m_waves != null; } }

        internal float WaterTop { get { return m_waves == null ? m_waterLevel : m_waterLevel + m_waves.MaxHeight; } }

        /// <summary>Water surface height at a region x,y, waves included.</summary>
        public float WaterHeightAt(float x, float y)
        {
            if (m_waves == null)
                return m_waterLevel;
            return m_waterLevel + m_waves.HeightAt(m_regionOriginX + x, m_regionOriginY + y, m_waveTime);
        }

        /// <summary>Unit normal of the water surface at a region x,y; straight up without waves.</summary>
        public Vector3 WaterNormalAt(float x, float y)
        {
            if (m_waves == null)
                return Vector3.UnitZ;
            return m_waves.NormalAt(m_regionOriginX + x, m_regionOriginY + y, m_waveTime);
        }

        /// <summary>llWater's height: the waves the physics uses, when ScriptWaterWaves is on.</summary>
        public float ScriptWaterHeightAt(float x, float y)
        {
            if (!m_scriptWaterWaves || m_waves == null)
                return float.NaN;
            return WaterHeightAt(x, y);
        }

        internal float Gravity { get { return m_gravity; } }

        internal float FixedStep { get { return m_fixedStep; } }

        /// <summary>Terrain height at a world x,y from the last SetTerrain, or 0 if none.</summary>
        internal float TerrainHeightAt(float x, float y)
        {
            if (m_heightMap == null)
                return 0f;
            int ix = (int)Math.Clamp(x, 0, m_heightMapSizeX - 1);
            int iy = (int)Math.Clamp(y, 0, m_heightMapSizeY - 1);
            return m_heightMap[iy * m_heightMapSizeX + ix];
        }

        public PhysXScene(Scene pscene, IConfigSource psourceconfig, string pname, string pversion)
        {
            EngineType = pname;
            PhysicsSceneName = EngineType + "/" + pscene.RegionInfo.RegionName;
            EngineName = pname + " " + pversion;
            m_config = psourceconfig;
            m_frameWorkScene = pscene;

            Vector3 gravity = new Vector3(0f, 0f, -9.8f);
            uint workerThreads = 0;  // 0 = step on the region's own thread; beat 1 in every benchmark

            IConfig physicsconfig = m_config.Configs["PhysX"];
            if (physicsconfig != null)
            {
                m_fixedStep = physicsconfig.GetFloat("FixedTimeStep", m_fixedStep);
                gravity.Z = physicsconfig.GetFloat("Gravity", gravity.Z);
                // A plain cast turned -1 into 4294967295 threads. 0 is valid: PhysX then runs the step's tasks
                // on the thread that calls simulate.
                int wanted = physicsconfig.GetInt("WorkerThreads", (int)workerThreads);
                int clamped = Math.Clamp(wanted, 0, Environment.ProcessorCount);
                if (clamped != wanted)
                    m_log.WarnFormat("[PHYSX] {0}: WorkerThreads {1} is out of range 0..{2}, using {3}",
                        PhysicsSceneName, wanted, Environment.ProcessorCount, clamped);
                workerThreads = (uint)clamped;

                m_floatByDensity = physicsconfig.GetBoolean("FloatByDensity", m_floatByDensity);
                m_waterDensity = Math.Max(1f, physicsconfig.GetFloat("WaterDensity", m_waterDensity));
                m_scriptWaterWaves = physicsconfig.GetBoolean("ScriptWaterWaves", m_scriptWaterWaves);

                if (physicsconfig.GetBoolean("Waves", false))
                {
                    m_waveHeight = physicsconfig.GetFloat("WaveHeight", m_waveHeight);
                    m_waveStyle = physicsconfig.GetFloat("WaveStyle", m_waveStyle);
                    m_waveDirection = physicsconfig.GetFloat("WaveDirection", m_waveDirection);
                    m_wavesFromEnvironment = physicsconfig.GetBoolean("WavesFromEnvironment", m_wavesFromEnvironment);
                    m_viewerWarning = physicsconfig.GetBoolean("WaveViewerWarning", m_viewerWarning);
                    m_viewerUrl = physicsconfig.GetString("WaveViewerUrl", m_viewerUrl);
                    m_viewerMessage = physicsconfig.GetString("WaveViewerMessage", m_viewerMessage);
                    string names = physicsconfig.GetString("WaveViewerNames", string.Join(",", m_viewerNames));
                    m_viewerNames = names.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    m_waves = new PhysXWaves(m_waveHeight, m_waveStyle, m_waveDirection);
                    if (!m_waves.Enabled)
                        m_waves = null;
                    else
                    {
                        ISimulatorFeaturesModule featuresModule = m_frameWorkScene.RequestModuleInterface<ISimulatorFeaturesModule>();
                        if (featuresModule != null)
                        {
                            OSDMap physXWaves = new()
                            {
                                ["Height"] = m_waveHeight,
                                ["Style"] = m_waveStyle,
                                ["Direction"] = m_waveDirection
                            };
                            featuresModule.AddOpenSimExtraFeature("PhysXWaves", physXWaves);
                        }
                    }
                }
            }
            m_regionOriginX = pscene.RegionInfo.WorldLocX;
            m_regionOriginY = pscene.RegionInfo.WorldLocY;
            m_waveTime = PhysXWaves.Now();
            m_halfStep = m_fixedStep * 0.5f;
            m_gravity = gravity.Z;

            m_api = new PhysXApi(gravity, workerThreads);
            if (!m_api.IsValid)
            {
                m_log.ErrorFormat("[PHYSX] {0}: failed to create PxScene; physics disabled", PhysicsSceneName);
                m_api.Dispose();
                m_api = null;
                return;
            }

            m_api.OnContactReport = OnContact;
            m_api.OnTriggerReport = OnTrigger;

            m_frameWorkScene.RegisterModuleInterface<PhysicsScene>(this);
            m_lastFrame = Util.GetTimeStamp();
            m_log.InfoFormat("[PHYSX] {0}: scene created, step {1} s, {2} worker thread(s)",
                PhysicsSceneName, m_fixedStep, workerThreads);
            if (m_waves != null)
            {
                m_log.InfoFormat("[PHYSX] {0}: sea waves on, crests up to {1} m", PhysicsSceneName, m_waves.MaxHeight);
                if (m_scriptWaterWaves)
                    m_log.InfoFormat("[PHYSX] {0}: ScriptWaterWaves on: llWater returns the wave height (test switch)", PhysicsSceneName);
            }
        }

        public void RegionLoaded()
        {
            if (m_api == null)
                return;

            m_mesher = m_frameWorkScene.RequestModuleInterface<IMesher>();
            if (m_mesher == null)
            {
                m_log.ErrorFormat("[PHYSX] {0}: no mesher, module disabled", PhysicsSceneName);
                return;
            }

            // The terrain module only pushes edits; the engine pulls the initial
            // heightmap and water height itself, as ubOde and BulletSim do.
            RegionInfo info = m_frameWorkScene.RegionInfo;
            float[] heightMap = m_frameWorkScene.Heightmap != null
                ? m_frameWorkScene.Heightmap.GetFloatsSerialised()
                : new float[info.RegionSizeX * info.RegionSizeY];
            Initialise(m_frameWorkScene.PhysicsRequestAsset, heightMap, (float)info.RegionSettings.WaterHeight);
            UpdateWaveDirection();

            m_simFeatures = m_frameWorkScene.RequestModuleInterface<ISimulatorFeaturesModule>();
            if (m_simFeatures != null)
                m_simFeatures.OnSimulatorFeaturesRequest += OnSimulatorFeaturesRequest;

            if (m_waves != null && m_viewerWarning)
            {
                m_frameWorkScene.EventManager.OnMakeRootAgent += OnMakeRootAgent;
                m_frameWorkScene.EventManager.OnRemovePresence += OnRemovePresence;
            }

            m_frameWorkScene.PhysicsEnabled = true;
        }

        /// <summary>
        /// With WavesFromEnvironment, turn the waves to travel the way the region
        /// environment's water ripples do in the viewer. Checked at load and then
        /// every 30 s, so an environment change is picked up without a restart.
        /// </summary>
        private void UpdateWaveDirection()
        {
            m_nextWaveDirectionCheck = Util.GetTimeStamp() + 30.0;
            if (m_waves == null || !m_wavesFromEnvironment)
                return;
            IEnvironmentModule environment = m_frameWorkScene.RequestModuleInterface<IEnvironmentModule>();
            ViewerEnvironment viewerEnvironment = environment?.GetRegionEnvironment();
            if (viewerEnvironment == null)
                return;
            // RegionLightShareData's littleWaveDirection holds the viewer's wave1Dir,
            // which drives the big ripples.
            float direction = PhysXWaves.CompassFromViewerWaveDir(viewerEnvironment.ToLightShare().littleWaveDirection);
            if (float.IsNaN(direction))
                return;
            float turn = Math.Abs(direction - m_waveDirection) % 360f;
            if (Math.Min(turn, 360f - turn) < 1f)
                return;
            m_waveDirection = direction;
            m_waves = new PhysXWaves(m_waveHeight, m_waveStyle, m_waveDirection);
            m_log.InfoFormat("[PHYSX] {0}: waves travel {1:F0} degrees, from the region environment", PhysicsSceneName, m_waveDirection);
        }

        /// <summary>
        /// This region's waves for viewers, so a viewer with the sea-waves patch
        /// draws the same surface the physics uses: { Height, Style, Direction },
        /// the PhysXWaves constructor arguments. Null when the sea is flat.
        /// </summary>
        public OSDMap WaveFeatures()
        {
            if (m_waves == null)
                return null;
            OSDMap waves = new OSDMap();
            waves["Height"] = OSD.FromReal(m_waveHeight);
            waves["Style"] = OSD.FromReal(m_waveStyle);
            waves["Direction"] = OSD.FromReal(m_waveDirection);
            return waves;
        }

        /// <summary>
        /// True when the viewer string (e.g. "Firestorm-DreamStorm 7.2.5.81390") names a viewer that draws the
        /// waves. A blank string is unknown and gets the warning.
        /// </summary>
        public static bool ViewerDrawsWaves(string viewer, string[] names)
        {
            if (string.IsNullOrEmpty(viewer) || names == null)
                return false;
            foreach (string name in names)
            {
                if (viewer.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        // An avatar arrived (login, teleport or border crossing). Wait for the viewer to settle, then warn once.
        private void OnMakeRootAgent(ScenePresence sp)
        {
            if (sp == null || sp.IsNPC || sp.IsChildAgent)
                return;
            UUID agentID = sp.UUID;
            lock (m_viewerWarned)
            {
                if (!m_viewerWarned.Add(agentID))
                    return;
            }

            AgentCircuitData circuit = m_frameWorkScene.AuthenticateHandler.GetAgentCircuitData(agentID);
            string viewer = circuit?.Viewer ?? string.Empty;
            if (ViewerDrawsWaves(viewer, m_viewerNames))
                return;

            System.Threading.Tasks.Task.Delay(ViewerWarningDelayMs).ContinueWith(_ =>
            {
                try
                {
                    ScenePresence still = m_frameWorkScene.GetScenePresence(agentID);
                    if (still == null || still.IsChildAgent)
                        return;
                    IDialogModule dialog = m_frameWorkScene.RequestModuleInterface<IDialogModule>();
                    if (dialog == null)
                        return;
                    dialog.SendUrlToUser(agentID, "DreamGrid OceanMotion", UUID.Zero, UUID.Zero, false,
                        m_viewerMessage, m_viewerUrl);
                    m_log.InfoFormat("[PHYSX] {0}: told {1} ({2}) to get the wave viewer",
                        PhysicsSceneName, still.Name, viewer);
                }
                catch (Exception e)
                {
                    m_log.WarnFormat("[PHYSX] {0}: wave viewer warning failed: {1}", PhysicsSceneName, e.Message);
                }
            });
        }

        // Gone from this region: the next visit warns again.
        private void OnRemovePresence(UUID agentID)
        {
            lock (m_viewerWarned)
                m_viewerWarned.Remove(agentID);
        }

        // Sent to each viewer as SimulatorFeatures OpenSimExtras.PhysXWaves.
        private void OnSimulatorFeaturesRequest(UUID agentID, ref OSDMap features)
        {
            OSDMap waves = WaveFeatures();
            if (waves == null)
                return;
            if (!(features.TryGetValue("OpenSimExtras", out OSD extras) && extras is OSDMap))
            {
                extras = new OSDMap();
                features["OpenSimExtras"] = extras;
            }
            ((OSDMap)extras)["PhysXWaves"] = waves;
        }

        #region PhysicsScene

        public override PhysicsActor AddAvatar(string avName, Vector3 position, Vector3 velocity, Vector3 size, bool isFlying)
        {
            if (m_api == null)
                return PhysicsActor.Null;

            PhysXCharacter character;
            lock (m_simLock)
            {
                character = new PhysXCharacter(avName, this, m_api, position, size, isFlying);
                if (!character.IsValid)
                {
                    m_log.ErrorFormat("[PHYSX] {0}: could not create a controller for {1}", PhysicsSceneName, avName);
                    return PhysicsActor.Null;
                }
                m_characters.Add(character);
            }
            character.TargetVelocity = velocity;
            return character;
        }

        public override void RemoveAvatar(PhysicsActor actor)
        {
            if (actor is not PhysXCharacter character)
                return;

            lock (m_simLock)
            {
                m_characters.Remove(character);
                character.Release();
            }
        }

        public override PhysicsActor AddPrimShape(string primName, PrimitiveBaseShape pbs, Vector3 position,
                                                  Vector3 size, Quaternion rotation, bool isPhysical, uint localid)
        {
            return AddPrimShape(primName, pbs, position, size, rotation, isPhysical, false, 0, localid);
        }

        public override PhysicsActor AddPrimShape(string primName, PrimitiveBaseShape pbs, Vector3 position,
                                                  Vector3 size, Quaternion rotation, bool isPhysical, bool isPhantom, byte shapetype, uint localid)
        {
            if (m_api == null)
                return PhysicsActor.Null;

            PhysXPrim prim;
            lock (m_simLock)
            {
                prim = new PhysXPrim(primName, this, m_api, pbs, position, size, rotation, isPhysical, isPhantom, shapetype, localid);
                if (!prim.IsValid)
                {
                    m_log.ErrorFormat("[PHYSX] {0}: could not create an actor for {1}", PhysicsSceneName, primName);
                    prim.Release();
                    return PhysicsActor.Null;
                }
                m_prims.Add(prim);
            }
            return prim;
        }

        public override void RemovePrim(PhysicsActor actor)
        {
            if (actor is not PhysXPrim prim)
                return;

            lock (m_simLock)
            {
                m_prims.Remove(prim);
                m_subscribedPrims.Remove(prim);
                prim.Release();
            }
        }

        public override float Simulate(float reqTimeStep)
        {
            if (m_api == null)
                return 0;

            double now = Util.GetTimeStamp();
            m_stepTime += (float)(now - m_lastFrame);
            m_lastFrame = now;

            if (m_stepTime < m_halfStep)
                return 0;

            if (now > m_nextWaveDirectionCheck)
                UpdateWaveDirection();

            int steps = 0;
            lock (m_simLock)
            {
                // Never let a stall turn into a burst of catch-up steps.
                if (m_stepTime > 5f * m_fixedStep)
                    m_stepTime = 5f * m_fixedStep;

                m_waveTime = PhysXWaves.Now();
                while (m_stepTime > m_halfStep)
                {
                    for (int i = 0; i < m_characters.Count; i++)
                        m_characters[i].Step(m_fixedStep, m_gravity);
                    foreach (PhysXPrim prim in m_activePrims)
                        prim.PreStep(m_fixedStep, m_gravity);

                    m_api.Step(m_fixedStep);
                    m_stepTime -= m_fixedStep;
                    steps++;
                }

                if (steps > 0 && m_activePrims.Count > 0)
                {
                    foreach (PhysXPrim prim in m_activePrims)
                        prim.UpdateFromBody(steps * m_fixedStep);
                }

                if (steps > 0)
                    ReportTriggerPairs();

                if (steps > 0 && m_kinematicPrims.Count > 0)
                {
                    // Copy: an idle prim leaves the set as it turns static.
                    foreach (PhysXPrim prim in new List<PhysXPrim>(m_kinematicPrims))
                        prim.KinematicTick(steps);
                }

                if (steps > 0 && m_subscribedPrims.Count > 0)
                {
                    int elapsedMs = (int)(steps * m_fixedStep * 1000f);
                    // Copy: a script's collision handler may unsubscribe.
                    foreach (PhysXPrim prim in new List<PhysXPrim>(m_subscribedPrims))
                        prim.SendCollisions(elapsedMs);
                }
            }

            m_frameCount += steps;

            // Same convention as ubOde: the fraction of the requested time
            // that was actually simulated, 1.0 when keeping up.
            return steps * m_fixedStep / reqTimeStep;
        }

        public override void SetTerrain(float[] heightMap)
        {
            if (m_api == null)
                return;

            int sizeX = (int)m_frameWorkScene.RegionInfo.RegionSizeX;
            int sizeY = (int)m_frameWorkScene.RegionInfo.RegionSizeY;
            if (heightMap == null || heightMap.Length < sizeX * sizeY)
            {
                m_log.ErrorFormat("[PHYSX] {0}: heightmap has {1} samples, region needs {2}x{3}",
                    PhysicsSceneName, heightMap == null ? 0 : heightMap.Length, sizeX, sizeY);
                return;
            }

            float scale;
            lock (m_simLock)
            {
                scale = m_api.SetTerrain(heightMap, sizeX, sizeY);
                m_heightMap = (float[])heightMap.Clone();
                m_heightMapSizeX = sizeX;
                m_heightMapSizeY = sizeY;
            }

            if (scale > 0f)
            {
                float min = float.MaxValue, max = float.MinValue;
                for (int i = 0; i < sizeX * sizeY; i++)
                {
                    if (heightMap[i] < min) min = heightMap[i];
                    if (heightMap[i] > max) max = heightMap[i];
                }
                m_log.DebugFormat("[PHYSX] {0}: terrain {1}x{2} height field built, height scale {3} m, heights {4:F2}..{5:F2}, centre {6:F2}",
                    PhysicsSceneName, sizeX, sizeY, scale, min, max, TerrainHeightAt(sizeX / 2, sizeY / 2));
            }
            else
                m_log.ErrorFormat("[PHYSX] {0}: height field cooking failed", PhysicsSceneName);
        }

        public override void SetWaterLevel(float baseheight)
        {
            m_waterLevel = baseheight;
            m_log.DebugFormat("[PHYSX] {0}: water level {1} m", PhysicsSceneName, m_waterLevel);
        }

        public override void DeleteTerrain()
        {
            if (m_api == null)
                return;

            lock (m_simLock)
            {
                m_api.RemoveTerrain();
            }
        }

        public override void Dispose()
        {
            if (m_simFeatures != null)
            {
                m_simFeatures.OnSimulatorFeaturesRequest -= OnSimulatorFeaturesRequest;
                m_simFeatures = null;
            }
            if (m_frameWorkScene != null)
            {
                m_frameWorkScene.EventManager.OnMakeRootAgent -= OnMakeRootAgent;
                m_frameWorkScene.EventManager.OnRemovePresence -= OnRemovePresence;
            }
            lock (m_simLock)
            {
                if (m_api != null)
                {
                    foreach (PhysXCharacter character in m_characters)
                        character.Release();
                    m_characters.Clear();
                    foreach (PhysXPrim prim in m_prims)
                        prim.Release(false);
                    m_prims.Clear();
                    m_subscribedPrims.Clear();

                    m_api.Dispose();
                    m_api = null;
                    m_log.InfoFormat("[PHYSX] {0}: scene released after {1} steps", PhysicsSceneName, m_frameCount);
                }
            }
        }

        /// <summary>
        /// The 25 prims with the most contact reports since the last call,
        /// for the estate Top Colliders list; the counts then start again.
        /// </summary>
        public override Dictionary<uint, float> GetTopColliders()
        {
            Dictionary<uint, float> top = new Dictionary<uint, float>();
            lock (m_simLock)
            {
                List<PhysXPrim> scored = new List<PhysXPrim>();
                foreach (PhysXPrim prim in m_prims)
                {
                    if (prim.CollisionScore > 0f)
                        scored.Add(prim);
                }
                scored.Sort((a, b) => b.CollisionScore.CompareTo(a.CollisionScore));
                for (int i = 0; i < scored.Count && i < 25; i++)
                    top[scored[i].LocalID] = scored[i].CollisionScore;
                foreach (PhysXPrim prim in scored)
                    prim.CollisionScore = 0f;
            }
            return top;
        }

        #endregion

        #region Ray casts

        public override bool SupportsRayCast()
        {
            return true;
        }

        public override bool SupportsRaycastWorldFiltered()
        {
            return true;
        }

        public override void RaycastWorld(Vector3 position, Vector3 direction, float length, RaycastCallback retMethod)
        {
            if (retMethod == null)
                return;
            List<ContactResult> hits = CastRay(null, position, direction, length, 1, RayFilterFlags.AllPrims);
            if (hits.Count > 0)
                retMethod(true, hits[0].Pos, hits[0].ConsumerID, hits[0].Depth, hits[0].Normal);
            else
                retMethod(false, Vector3.Zero, 0, 999999999999f, Vector3.Zero);
        }

        public override void RaycastWorld(Vector3 position, Vector3 direction, float length, int Count, RayCallback retMethod)
        {
            retMethod?.Invoke(CastRay(null, position, direction, length, Count, RayFilterFlags.AllPrims));
        }

        public override List<ContactResult> RaycastWorld(Vector3 position, Vector3 direction, float length, int Count)
        {
            return CastRay(null, position, direction, length, Count, RayFilterFlags.AllPrims);
        }

        public override object RaycastWorld(Vector3 position, Vector3 direction, float length, int Count, RayFilterFlags filter)
        {
            return CastRay(null, position, direction, length, Count, filter);
        }

        public override List<ContactResult> RaycastActor(PhysicsActor actor, Vector3 position, Vector3 direction, float length, int Count, RayFilterFlags flags)
        {
            if (actor == null)
                return new List<ContactResult>();
            return CastRay(actor, position, direction, length, Count, RayFilterFlags.All);
        }

        /// <summary>
        /// Ray cast under the simulation lock, so it never overlaps a step.
        /// Hits are filtered by OpenSim's RayFilterFlags and reported nearest
        /// first with the hit prim's (or linkset root's) or avatar's localID;
        /// the terrain is localID 0. With only, keep hits on that actor.
        /// </summary>
        private List<ContactResult> CastRay(PhysicsActor only, Vector3 position, Vector3 direction, float length, int count, RayFilterFlags filter)
        {
            List<ContactResult> results = new List<ContactResult>();
            if (m_api == null || !position.IsFinite() || !direction.IsFinite())
                return results;

            uint mask = 0;
            if ((filter & (RayFilterFlags.land | RayFilterFlags.nonphysical | RayFilterFlags.physical)) != 0)
                mask |= PhysXApi.QuerySolid;
            if ((filter & RayFilterFlags.phantom) != 0)
                mask |= PhysXApi.QueryPhantom;
            if ((filter & RayFilterFlags.volumedtc) != 0)
                mask |= PhysXApi.QueryVolumeDetect;
            if ((filter & RayFilterFlags.agent) != 0)
                mask |= PhysXApi.QueryAgent;
            if (only != null)
                mask = PhysXApi.QuerySolid | PhysXApi.QueryPhantom | PhysXApi.QueryVolumeDetect | PhysXApi.QueryAgent;
            if (mask == 0)
                return results;

            if (count <= 0 || (filter & RayFilterFlags.ClosestHit) != 0)
                count = 1;

            lock (m_simLock)
            {
                if (m_api == null)
                    return results;
                PhysXApi.RayHit[] hits = new PhysXApi.RayHit[64];
                int n = m_api.Raycast(position, direction, length, mask, hits);
                for (int i = 0; i < n && results.Count < count; i++)
                {
                    uint id;
                    if (!ClassifyHit(hits[i].Actor, filter, only, out id))
                        continue;
                    results.Add(new ContactResult
                    {
                        Pos = hits[i].Position,
                        Normal = hits[i].Normal,
                        Depth = hits[i].Distance,
                        ConsumerID = id
                    });
                }
            }
            return results;
        }

        private bool ClassifyHit(IntPtr actor, RayFilterFlags filter, PhysicsActor only, out uint localID)
        {
            localID = 0;
            if (actor == m_api.TerrainActor)
                return only == null && (filter & RayFilterFlags.land) != 0;

            PhysXPrim prim = FindPrim(actor);
            if (prim != null)
            {
                localID = prim.LocalID;
                if (only != null)
                    return only == prim || only.ParentActor == prim;
                if (prim.IsVolumeDtc)
                    return (filter & RayFilterFlags.volumedtc) != 0;
                if (prim.Phantom)
                    return (filter & RayFilterFlags.phantom) != 0;
                return (filter & (prim.IsPhysical ? RayFilterFlags.physical : RayFilterFlags.nonphysical)) != 0;
            }

            foreach (PhysXCharacter character in m_characters)
            {
                if (character.Actor == actor)
                {
                    localID = character.LocalID;
                    return only != null ? only == character : (filter & RayFilterFlags.agent) != 0;
                }
            }
            return false;
        }

        #endregion
    }
}
