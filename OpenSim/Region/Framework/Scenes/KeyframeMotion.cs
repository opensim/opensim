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
using System.Timers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.PhysicsModules.SharedBase;
using OpenSim.Region.Framework.Scenes.Serialization;
using Timer = System.Timers.Timer;
using log4net;

namespace OpenSim.Region.Framework.Scenes
{
    public class KeyframeTimer
    {
        private static Dictionary<Scene, KeyframeTimer> m_timers =
                new Dictionary<Scene, KeyframeTimer>();

        private Timer m_timer;
        private Dictionary<KeyframeMotion, object> m_motions = new Dictionary<KeyframeMotion, object>();
        private object m_lockObject = new object();
        private object m_timerLock = new object();
        private const double m_tickDuration = 50.0;

        public double TickDuration
        {
            get { return m_tickDuration; }
        }

        public KeyframeTimer(Scene scene)
        {
            m_timer = new Timer();
            m_timer.Interval = TickDuration;
            m_timer.AutoReset = true;
            m_timer.Elapsed += OnTimer;
        }

        public void Start()
        {
            lock (m_timer)
            {
                if (!m_timer.Enabled)
                    m_timer.Start();
            }
        }

        private void OnTimer(object sender, ElapsedEventArgs ea)
        {
            if (!Monitor.TryEnter(m_timerLock))
                return;

            try
            {
                List<KeyframeMotion> motions;

                lock (m_lockObject)
                {
                    motions = new List<KeyframeMotion>(m_motions.Keys);
                }

                foreach (KeyframeMotion m in motions)
                {
                    try
                    {
                        m.OnTimer(TickDuration);
                    }
                    catch (Exception)
                    {
                        // Don't stop processing
                    }
                }
            }
            catch (Exception)
            {
                // Keep running no matter what
            }
            finally
            {
                Monitor.Exit(m_timerLock);
            }
        }

        public static void Add(KeyframeMotion motion)
        {
            KeyframeTimer timer;

            if (motion.Scene == null)
                return;

            lock (m_timers)
            {
                if (!m_timers.TryGetValue(motion.Scene, out timer))
                {
                    timer = new KeyframeTimer(motion.Scene);
                    m_timers[motion.Scene] = timer;

                    if (!SceneManager.Instance.AllRegionsReady)
                    {
                        // Start the timers only once all the regions are ready. This is required
                        // when using megaregions, because the megaregion is correctly configured
                        // only after all the regions have been loaded. (If we don't do this then
                        // when the prim moves it might think that it crossed into a region.)
                        SceneManager.Instance.OnRegionsReadyStatusChange += delegate(SceneManager sm)
                        {
                            if (sm.AllRegionsReady)
                                timer.Start();
                        };
                    }

                    // Check again, in case the regions were started while we were adding the event handler
                    if (SceneManager.Instance.AllRegionsReady)
                    {
                        timer.Start();
                    }
                }
            }

            lock (timer.m_lockObject)
            {
                timer.m_motions[motion] = null;
            }
        }

        public static void Remove(KeyframeMotion motion)
        {
            KeyframeTimer timer;

            if (motion.Scene == null)
                return;

            lock (m_timers)
            {
                if (!m_timers.TryGetValue(motion.Scene, out timer))
                {
                    return;
                }
            }

            lock (timer.m_lockObject)
            {
                timer.m_motions.Remove(motion);
            }
        }
    }

    [Serializable]
    public class KeyframeMotion
    {
        //private static readonly ILog m_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        public enum PlayMode : int
        {
            Forward = 0,
            Reverse = 1,
            Loop = 2,
            PingPong = 3
        };

        [Flags]
        public enum DataFormat : int
        {
            Translation = 2,
            Rotation = 1
        }

        [Serializable]
        public struct Keyframe
        {
            public Vector3? Position;
            public Quaternion? Rotation;
            public Quaternion StartRotation;
            public int TimeMS;
            public int TimeTotal;
            public Vector3 AngularVelocity;
            public Vector3 StartPosition;
        };

        private Vector3 m_serializedPosition;
        private Vector3 m_basePosition;
        private Quaternion m_baseRotation;

        private Keyframe m_currentFrame;

        private List<Keyframe> m_frames = new List<Keyframe>();

        private Keyframe[] m_keyframes;

        // skip timer events.
        //timer.stop doesn't assure there aren't event threads still being fired
        [NonSerialized()]
        private bool m_timerStopped;

        [NonSerialized()]
        private bool m_isCrossing;

        [NonSerialized()]
        private bool m_waitingCrossing;

        // retry position for cross fail
        [NonSerialized()]
        private Vector3 m_nextPosition;

        [NonSerialized()]
        private SceneObjectGroup m_group;

        private PlayMode m_mode = PlayMode.Forward;
        private DataFormat m_data = DataFormat.Translation | DataFormat.Rotation;

        private bool m_running = false;

        [NonSerialized()]
        private bool m_selected = false;

        private int m_iterations = 0;

        private int m_skipLoops = 0;

        [NonSerialized()]
        private Scene m_scene;

        public Scene Scene
        {
            get { return m_scene; }
        }

        public DataFormat Data
        {
            get { return m_data; }
        }

        public bool Selected
        {
            set
            {
                if (m_group != null)
                {
                    if (!value)
                    {
                        // Once we're let go, recompute positions
                        if (m_selected)
                            UpdateSceneObject(m_group);
                    }
                    else
                    {
                        // Save selection position in case we get moved
                        if (!m_selected)
                        {
                            StopTimer();
                            m_serializedPosition = m_group.AbsolutePosition;
                        }
                    }
                }
                m_isCrossing = false;
                m_waitingCrossing = false;
                m_selected = value;
            }
        }

        private void StartTimer()
        {
            lock (m_frames)
            {
                KeyframeTimer.Add(this);
                m_lasttickMS = Util.GetTimeStampMS();
                m_timerStopped = false;
            }
        }

        private void StopTimer()
        {
            lock (m_frames)
                m_timerStopped = true;
        }

        // Serialized data format.
        // This data arrives from untrusted sources (object XML from other regions, hypergrid
        // visitors' assets, OARs/IARs), so it must never be handed to BinaryFormatter.
        // Format 1: "KFM" + version byte, followed by the fields written by WriteFormat1().
        // Older data, written by BinaryFormatter (MS-NRBF), is read with the safe NrbfReader,
        // which only builds plain values and never instantiates types named in the payload.
        private static readonly byte[] m_formatMagic = { (byte)'K', (byte)'F', (byte)'M' };
        private const byte FORMAT_VERSION = 1;
        private const int MAX_FRAMES = 65536;
        private const int MIN_KEYFRAME_BYTES = 1 + 16 + 4 + 4 + 12 + 12;
        private const string NRBF_TYPENAME = "OpenSim.Region.Framework.Scenes.KeyframeMotion";

        public static KeyframeMotion FromData(SceneObjectGroup grp, Byte[] data)
        {
            KeyframeMotion newMotion = null;

            try
            {
                if (data is null || data.Length == 0)
                    return null;

                newMotion = new KeyframeMotion(null, PlayMode.Forward, DataFormat.Translation | DataFormat.Rotation);
                bool ok = IsFormat1(data) ? newMotion.ReadFormat1(data) : newMotion.ReadLegacyNrbf(data);
                if (!ok || !newMotion.IsValid())
                    return null;

                // match the state BinaryFormatter used to leave behind (constructor not run)
                newMotion.m_timerStopped = false;

                newMotion.m_group = grp;

                if (grp != null)
                {
                    newMotion.m_scene = grp.Scene;
                    if (grp.IsSelected)
                        newMotion.m_selected = true;
                }

//                newMotion.m_timerStopped = false;
//                newMotion.m_running = true;
                newMotion.m_isCrossing = false;
                newMotion.m_waitingCrossing = false;
            }
            catch
            {
                newMotion = null;
            }

            return newMotion;
        }

        public void UpdateSceneObject(SceneObjectGroup grp)
        {
            m_isCrossing = false;
            m_waitingCrossing = false;
            StopTimer();

            if (grp == null)
                return;

            m_group = grp;
            m_scene = grp.Scene;


            lock (m_frames)
            {
                Vector3 grppos = grp.AbsolutePosition;
                Vector3 offset = grppos - m_serializedPosition;
                // avoid doing it more than once
                // current this will happen draging a prim to other region
                m_serializedPosition = grppos;

                m_basePosition += offset;
                m_currentFrame.Position += offset;

                m_nextPosition += offset;

                for (int i = 0; i < m_frames.Count; i++)
                {
                    Keyframe k = m_frames[i];
                    k.Position += offset;
                    m_frames[i] = k;
                }
            }

            if (m_running)
                Start();
        }

        public KeyframeMotion(SceneObjectGroup grp, PlayMode mode, DataFormat data)
        {
            m_mode = mode;
            m_data = data;

            m_group = grp;
            if (grp != null)
            {
                m_basePosition = grp.AbsolutePosition;
                m_baseRotation = grp.GroupRotation;
                m_scene = grp.Scene;
            }

            m_timerStopped = true;
            m_isCrossing = false;
            m_waitingCrossing = false;
        }

        public void SetKeyframes(Keyframe[] frames)
        {
            m_keyframes = frames;
        }

        public KeyframeMotion Copy(SceneObjectGroup newgrp)
        {
            StopTimer();

            KeyframeMotion newmotion = new KeyframeMotion(null, m_mode, m_data);

            newmotion.m_group = newgrp;
            newmotion.m_scene = newgrp.Scene;

            if (m_keyframes != null)
            {
                newmotion.m_keyframes = new Keyframe[m_keyframes.Length];
                m_keyframes.CopyTo(newmotion.m_keyframes, 0);
            }

            lock (m_frames)
            {
                newmotion.m_frames = new List<Keyframe>(m_frames);

                newmotion.m_basePosition = m_basePosition;
                newmotion.m_baseRotation = m_baseRotation;

                if (m_selected)
                    newmotion.m_serializedPosition = m_serializedPosition;
                else
                {
                    if (m_group != null)
                        newmotion.m_serializedPosition = m_group.AbsolutePosition;
                    else
                        newmotion.m_serializedPosition = m_serializedPosition;
                }

                newmotion.m_currentFrame = m_currentFrame;

                newmotion.m_iterations = m_iterations;
                newmotion.m_running = m_running;
            }

            if (m_running && !m_waitingCrossing)
                StartTimer();

            return newmotion;
        }

        public void Delete()
        {
            m_running = false;
            StopTimer();
            m_isCrossing = false;
            m_waitingCrossing = false;
            m_frames.Clear();
            m_keyframes = null;
        }

        public void Start()
        {
            m_isCrossing = false;
            m_waitingCrossing = false;
            if (m_keyframes != null && m_group != null && m_keyframes.Length > 0)
            {
                StartTimer();
                m_running = true;
                m_group.Scene.EventManager.TriggerMovingStartEvent(m_group.RootPart.LocalId);
            }
            else
            {
                StopTimer();
                m_running = false;
            }
        }

        public void Stop()
        {
            StopTimer();
            bool running = m_running;
            m_running = false;
            m_isCrossing = false;
            m_waitingCrossing = false;

            m_basePosition = m_group.AbsolutePosition;
            m_baseRotation = m_group.GroupRotation;

            m_group.RootPart.Velocity = Vector3.Zero;
            m_group.RootPart.AngularVelocity = Vector3.Zero;
//            m_group.SendGroupRootTerseUpdate();
            m_group.RootPart.ScheduleTerseUpdate();
            m_frames.Clear();
            if(running)
                m_group.Scene.EventManager.TriggerMovingEndEvent(m_group.RootPart.LocalId);
        }

        public void Pause()
        {
            StopTimer();
            bool running = m_running;
            m_running = false;

            m_group.RootPart.Velocity = Vector3.Zero;
            m_group.RootPart.AngularVelocity = Vector3.Zero;
//            m_skippedUpdates = 1000;
//            m_group.SendGroupRootTerseUpdate();
            m_group.RootPart.ScheduleTerseUpdate();
            if(running)
                m_group.Scene.EventManager.TriggerMovingEndEvent(m_group.RootPart.LocalId);
        }

        public void Suspend()
        {
            lock (m_frames)
            {
                if (m_timerStopped)
                    return;
                m_timerStopped = true;
            }
        }

        public void Resume()
        {
            lock (m_frames)
            {
                if (!m_timerStopped)
                    return;
                if (m_running && !m_waitingCrossing)
                    StartTimer();
//                m_skippedUpdates = 1000;
            }
        }

        private void GetNextList()
        {
            m_frames.Clear();
            Vector3 pos = m_basePosition;
            Quaternion rot = m_baseRotation;

            if (m_mode == PlayMode.Loop || m_mode == PlayMode.PingPong || m_iterations == 0)
            {
                int direction = 1;
                if (m_mode == PlayMode.Reverse || ((m_mode == PlayMode.PingPong) && ((m_iterations & 1) != 0)))
                    direction = -1;

                int start = 0;
                int end = m_keyframes.Length;

                if (direction < 0)
                {
                    start = m_keyframes.Length - 1;
                    end = -1;
                }

                for (int i = start; i != end ; i += direction)
                {
                    Keyframe k = m_keyframes[i];

                    k.StartPosition = pos;
                    if (k.Position.HasValue)
                    {
                        k.Position = (k.Position * direction);
//                        k.Velocity = (Vector3)k.Position / (k.TimeMS / 1000.0f);
                        k.Position += pos;
                    }
                    else
                    {
                        k.Position = pos;
//                        k.Velocity = Vector3.Zero;
                    }

                    k.StartRotation = rot;
                    if (k.Rotation.HasValue)
                    {
                        if (direction == -1)
                            k.Rotation = Quaternion.Conjugate(k.Rotation.Value);
                        k.Rotation = rot * k.Rotation.Value;
                    }
                    else
                    {
                        k.Rotation = rot;
                    }

/* ang vel not in use for now

                    float angle = 0;

                    float aa = k.StartRotation.X * k.StartRotation.X + k.StartRotation.Y * k.StartRotation.Y + k.StartRotation.Z * k.StartRotation.Z + k.StartRotation.W * k.StartRotation.W;
                    float bb = ((Quaternion)k.Rotation).X * ((Quaternion)k.Rotation).X + ((Quaternion)k.Rotation).Y * ((Quaternion)k.Rotation).Y + ((Quaternion)k.Rotation).Z * ((Quaternion)k.Rotation).Z + ((Quaternion)k.Rotation).W * ((Quaternion)k.Rotation).W;
                    float aa_bb = aa * bb;

                    if (aa_bb == 0)
                    {
                        angle = 0;
                    }
                    else
                    {
                        float ab = k.StartRotation.X * ((Quaternion)k.Rotation).X +
                                   k.StartRotation.Y * ((Quaternion)k.Rotation).Y +
                                   k.StartRotation.Z * ((Quaternion)k.Rotation).Z +
                                   k.StartRotation.W * ((Quaternion)k.Rotation).W;
                        float q = (ab * ab) / aa_bb;

                        if (q > 1.0f)
                        {
                            angle = 0;
                        }
                        else
                        {
                            angle = (float)Math.Acos(2 * q - 1);
                        }
                    }

                    k.AngularVelocity = (new Vector3(0, 0, 1) * (Quaternion)k.Rotation) * (angle / (k.TimeMS / 1000));
 */
                    k.TimeTotal = k.TimeMS;

                    m_frames.Add(k);

                    pos = (Vector3)k.Position;
                    rot = (Quaternion)k.Rotation;

                }

                m_basePosition = pos;
                m_baseRotation = rot;

                m_iterations++;
            }
        }

        public void OnTimer(double tickDuration)
        {
            if (!Monitor.TryEnter(m_frames))
                return;
            if (m_timerStopped)
                KeyframeTimer.Remove(this);
            else
                DoOnTimer(tickDuration);
            Monitor.Exit(m_frames);
        }

        private void Done()
        {
            KeyframeTimer.Remove(this);
            m_timerStopped = true;
            m_running = false;
            m_isCrossing = false;
            m_waitingCrossing = false;

            m_basePosition = m_group.AbsolutePosition;
            m_baseRotation = m_group.GroupRotation;

            m_group.RootPart.Velocity = Vector3.Zero;
            m_group.RootPart.AngularVelocity = Vector3.Zero;
//            m_group.SendGroupRootTerseUpdate();
            m_group.RootPart.ScheduleTerseUpdate();
            m_frames.Clear();
        }

//        [NonSerialized()] Vector3 m_lastPosUpdate;
//        [NonSerialized()] Quaternion m_lastRotationUpdate;
        [NonSerialized()] Vector3 m_currentVel;
//        [NonSerialized()] int m_skippedUpdates;
        [NonSerialized()] double m_lasttickMS;

        private void DoOnTimer(double tickDuration)
        {
            if (m_skipLoops > 0)
            {
                m_skipLoops--;
                return;
            }

            if (m_group == null)
                return;

//            bool update = false;

            if (m_selected)
            {
                if (m_group.RootPart.Velocity != Vector3.Zero)
                {
                    m_group.RootPart.Velocity = Vector3.Zero;
//                    m_skippedUpdates = 1000;
//                    m_group.SendGroupRootTerseUpdate();
                    m_group.RootPart.ScheduleTerseUpdate();
                }
                return;
            }

            if (m_isCrossing)
            {
                // if crossing and timer running then cross failed
                // wait some time then
                // retry to set the position that evtually caused the outbound
                // if still outside region this will call startCrossing below
                m_isCrossing = false;
//                m_skippedUpdates = 1000;
                m_group.AbsolutePosition = m_nextPosition;

                if (!m_isCrossing)
                {
                    StopTimer();
                    StartTimer();
                }
                return;
            }

            double nowMS = Util.GetTimeStampMS();

            if (m_frames.Count == 0)
            {
                lock (m_frames)
                {
                    GetNextList();

                    if (m_frames.Count == 0)
                    {
                        Done();
                        m_group.Scene.EventManager.TriggerMovingEndEvent(m_group.RootPart.LocalId);
                        return;
                    }

                    m_currentFrame = m_frames[0];
                }
                m_nextPosition = m_group.AbsolutePosition;
                m_currentVel = (Vector3)m_currentFrame.Position - m_nextPosition;
                m_currentVel /= (m_currentFrame.TimeMS * 0.001f);

                m_currentFrame.TimeMS += (int)tickDuration;
                m_lasttickMS = nowMS - 50f;
//                update = true;
            }

            int elapsed = (int)(nowMS - m_lasttickMS);
            if( elapsed > 3 * tickDuration)
                elapsed = (int)tickDuration;

            m_currentFrame.TimeMS -= elapsed;
            m_lasttickMS = nowMS;

            // Do the frame processing
            double remainingSteps = (double)m_currentFrame.TimeMS / tickDuration;

            if (remainingSteps <= 1.0)
            {
                m_group.RootPart.Velocity = Vector3.Zero;
                m_group.RootPart.AngularVelocity = Vector3.Zero;

                m_nextPosition = (Vector3)m_currentFrame.Position;
                m_group.AbsolutePosition = m_nextPosition;

                m_group.RootPart.RotationOffset = (Quaternion)m_currentFrame.Rotation;

                lock (m_frames)
                {
                    m_frames.RemoveAt(0);
                    if (m_frames.Count > 0)
                    {
                        m_currentFrame = m_frames[0];
                        m_currentVel = (Vector3)m_currentFrame.Position - m_nextPosition;
                        m_currentVel /= (m_currentFrame.TimeMS * 0.001f);
                        m_group.RootPart.Velocity = m_currentVel;
                        m_currentFrame.TimeMS += (int)tickDuration;
                    }
                    else
                        m_group.RootPart.Velocity = Vector3.Zero;
                }
//                update = true;
            }
            else
            {
//                bool lastSteps = remainingSteps < 4;
        
                Vector3 currentPosition = m_group.AbsolutePosition;
                Vector3 motionThisFrame = (Vector3)m_currentFrame.Position - currentPosition;
                motionThisFrame /= (float)remainingSteps;
 
                m_nextPosition = currentPosition + motionThisFrame;

                Quaternion currentRotation = m_group.GroupRotation;
                if ((Quaternion)m_currentFrame.Rotation != currentRotation)
                {
                    float completed = ((float)m_currentFrame.TimeTotal - (float)m_currentFrame.TimeMS) / (float)m_currentFrame.TimeTotal;
                    Quaternion step = Quaternion.Slerp(m_currentFrame.StartRotation, (Quaternion)m_currentFrame.Rotation, completed);
                    step.Normalize();
                    m_group.RootPart.RotationOffset = step;
/*
                    if (Math.Abs(step.X - m_lastRotationUpdate.X) > 0.001f
                        || Math.Abs(step.Y - m_lastRotationUpdate.Y) > 0.001f
                        || Math.Abs(step.Z - m_lastRotationUpdate.Z) > 0.001f)
                        update = true;
*/
                }

                m_group.AbsolutePosition = m_nextPosition;
//                if(lastSteps)
//                    m_group.RootPart.Velocity = Vector3.Zero;
//                else
                    m_group.RootPart.Velocity = m_currentVel;
/*
                if(!update && (
//                    lastSteps ||
                    m_skippedUpdates * tickDuration > 0.5 ||
                    Math.Abs(m_nextPosition.X - currentPosition.X) > 5f ||
                    Math.Abs(m_nextPosition.Y - currentPosition.Y) > 5f ||
                    Math.Abs(m_nextPosition.Z - currentPosition.Z) > 5f
                    ))
                {
                    update = true;
                }
                else
                    m_skippedUpdates++;
*/
            }
//            if(update)
//            {
//                m_lastPosUpdate = m_nextPosition;
//                m_lastRotationUpdate = m_group.GroupRotation; 
//                m_skippedUpdates = 0;
//                m_group.SendGroupRootTerseUpdate();
                m_group.RootPart.ScheduleTerseUpdate();
//            }
        }

        public Byte[] Serialize()
        {
            bool timerWasStopped;
            lock (m_frames)
            {
                timerWasStopped = m_timerStopped;
            }
            StopTimer();

            SceneObjectGroup tmp = m_group;

            using (MemoryStream ms = new MemoryStream())
            {
                if (!m_selected && tmp != null)
                    m_serializedPosition = tmp.AbsolutePosition;

                using (BinaryWriter bw = new BinaryWriter(ms))
                {
                    lock (m_frames)
                        WriteFormat1(bw);
                }

                if (!timerWasStopped && m_running && !m_waitingCrossing)
                    StartTimer();

                return ms.ToArray();
            }
        }

        private static bool IsFormat1(byte[] data)
        {
            return data.Length > m_formatMagic.Length &&
                   data[0] == m_formatMagic[0] && data[1] == m_formatMagic[1] && data[2] == m_formatMagic[2];
        }

        private void WriteFormat1(BinaryWriter bw)
        {
            bw.Write(m_formatMagic);
            bw.Write(FORMAT_VERSION);
            WriteVector3(bw, m_serializedPosition);
            WriteVector3(bw, m_basePosition);
            WriteQuaternion(bw, m_baseRotation);
            WriteKeyframe(bw, m_currentFrame);

            bw.Write(m_frames.Count);
            foreach (Keyframe k in m_frames)
                WriteKeyframe(bw, k);

            if (m_keyframes is null)
                bw.Write(-1);
            else
            {
                bw.Write(m_keyframes.Length);
                foreach (Keyframe k in m_keyframes)
                    WriteKeyframe(bw, k);
            }

            bw.Write((int)m_mode);
            bw.Write((int)m_data);
            bw.Write(m_running);
            bw.Write(m_iterations);
            bw.Write(m_skipLoops);
        }

        private bool ReadFormat1(byte[] data)
        {
            using MemoryStream ms = new MemoryStream(data, false);
            using BinaryReader br = new BinaryReader(ms);

            br.ReadBytes(m_formatMagic.Length);
            if (br.ReadByte() != FORMAT_VERSION)
                return false;

            m_serializedPosition = ReadVector3(br);
            m_basePosition = ReadVector3(br);
            m_baseRotation = ReadQuaternion(br);
            m_currentFrame = ReadKeyframe(br);

            int count = ReadFrameCount(br, false);
            m_frames = new List<Keyframe>(count);
            for (int i = 0; i < count; ++i)
                m_frames.Add(ReadKeyframe(br));

            count = ReadFrameCount(br, true);
            if (count < 0)
                m_keyframes = null;
            else
            {
                m_keyframes = new Keyframe[count];
                for (int i = 0; i < count; ++i)
                    m_keyframes[i] = ReadKeyframe(br);
            }

            m_mode = (PlayMode)br.ReadInt32();
            m_data = (DataFormat)br.ReadInt32();
            m_running = br.ReadBoolean();
            m_iterations = br.ReadInt32();
            m_skipLoops = br.ReadInt32();
            return true;
        }

        private static int ReadFrameCount(BinaryReader br, bool allowNull)
        {
            int count = br.ReadInt32();
            if (allowNull && count == -1)
                return -1;
            long left = br.BaseStream.Length - br.BaseStream.Position;
            if (count < 0 || count > MAX_FRAMES || (long)count * MIN_KEYFRAME_BYTES > left)
                throw new InvalidDataException("bad keyframe count");
            return count;
        }

        private static void WriteVector3(BinaryWriter bw, Vector3 v)
        {
            bw.Write(v.X);
            bw.Write(v.Y);
            bw.Write(v.Z);
        }

        private static Vector3 ReadVector3(BinaryReader br)
        {
            return new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        }

        private static void WriteQuaternion(BinaryWriter bw, Quaternion q)
        {
            bw.Write(q.X);
            bw.Write(q.Y);
            bw.Write(q.Z);
            bw.Write(q.W);
        }

        private static Quaternion ReadQuaternion(BinaryReader br)
        {
            return new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        }

        private static void WriteKeyframe(BinaryWriter bw, Keyframe k)
        {
            byte flags = 0;
            if (k.Position.HasValue)
                flags |= 1;
            if (k.Rotation.HasValue)
                flags |= 2;
            bw.Write(flags);
            if (k.Position.HasValue)
                WriteVector3(bw, k.Position.Value);
            if (k.Rotation.HasValue)
                WriteQuaternion(bw, k.Rotation.Value);
            WriteQuaternion(bw, k.StartRotation);
            bw.Write(k.TimeMS);
            bw.Write(k.TimeTotal);
            WriteVector3(bw, k.AngularVelocity);
            WriteVector3(bw, k.StartPosition);
        }

        private static Keyframe ReadKeyframe(BinaryReader br)
        {
            Keyframe k = new Keyframe();
            byte flags = br.ReadByte();
            if ((flags & ~3) != 0)
                throw new InvalidDataException("bad keyframe flags");
            if ((flags & 1) != 0)
                k.Position = ReadVector3(br);
            if ((flags & 2) != 0)
                k.Rotation = ReadQuaternion(br);
            k.StartRotation = ReadQuaternion(br);
            k.TimeMS = br.ReadInt32();
            k.TimeTotal = br.ReadInt32();
            k.AngularVelocity = ReadVector3(br);
            k.StartPosition = ReadVector3(br);
            return k;
        }

        // Reads data written by the old BinaryFormatter based Serialize().
        // Uses NrbfReader, so nothing named in the payload is ever instantiated.
        private bool ReadLegacyNrbf(byte[] data)
        {
            if (!NrbfReader.TryRead(data, out NrbfPayload p))
                return false;
            if (p.Root is not NrbfObject root || root.TypeName != NRBF_TYPENAME)
                return false;

            if (!NrbfVector3(p, root.Get("m_serializedPosition"), out m_serializedPosition) ||
                !NrbfVector3(p, root.Get("m_basePosition"), out m_basePosition) ||
                !NrbfQuaternion(p, root.Get("m_baseRotation"), out m_baseRotation) ||
                !NrbfKeyframe(p, root.Get("m_currentFrame"), out m_currentFrame))
                return false;

            m_frames = new List<Keyframe>();
            object frames = p.Resolve(root.Get("m_frames"));
            if (frames is NrbfObject list)
            {
                if (p.Resolve(list.Get("_size")) is not int size || size < 0 || size > MAX_FRAMES)
                    return false;
                if (size > 0)
                {
                    if (p.Resolve(list.Get("_items")) is not object[] items || items.Length < size)
                        return false;
                    for (int i = 0; i < size; ++i)
                    {
                        if (!NrbfKeyframe(p, items[i], out Keyframe k))
                            return false;
                        m_frames.Add(k);
                    }
                }
            }
            else if (frames is not null)
                return false;

            object keyframes = p.Resolve(root.Get("m_keyframes"));
            if (keyframes is null)
                m_keyframes = null;
            else if (keyframes is object[] karr && karr.Length <= MAX_FRAMES)
            {
                m_keyframes = new Keyframe[karr.Length];
                for (int i = 0; i < karr.Length; ++i)
                {
                    if (!NrbfKeyframe(p, karr[i], out m_keyframes[i]))
                        return false;
                }
            }
            else
                return false;

            if (!NrbfInt(p, root.Get("m_mode"), out int mode) || !NrbfInt(p, root.Get("m_data"), out int fmt))
                return false;
            m_mode = (PlayMode)mode;
            m_data = (DataFormat)fmt;

            if (p.Resolve(root.Get("m_running")) is not bool running ||
                p.Resolve(root.Get("m_iterations")) is not int iterations ||
                p.Resolve(root.Get("m_skipLoops")) is not int skipLoops)
                return false;
            m_running = running;
            m_iterations = iterations;
            m_skipLoops = skipLoops;
            return true;
        }

        // enums are stored either as a primitive or as an object with a value__ member
        private static bool NrbfInt(NrbfPayload p, object v, out int value)
        {
            v = p.Resolve(v);
            if (v is NrbfObject o)
                v = p.Resolve(o.Get("value__"));
            if (v is int i)
            {
                value = i;
                return true;
            }
            value = 0;
            return false;
        }

        private static bool NrbfVector3(NrbfPayload p, object v, out Vector3 value)
        {
            value = Vector3.Zero;
            if (p.Resolve(v) is not NrbfObject o)
                return false;
            if (o.Get("X") is not float x || o.Get("Y") is not float y || o.Get("Z") is not float z)
                return false;
            value = new Vector3(x, y, z);
            return true;
        }

        private static bool NrbfQuaternion(NrbfPayload p, object v, out Quaternion value)
        {
            value = Quaternion.Identity;
            if (p.Resolve(v) is not NrbfObject o)
                return false;
            if (o.Get("X") is not float x || o.Get("Y") is not float y ||
                o.Get("Z") is not float z || o.Get("W") is not float w)
                return false;
            value = new Quaternion(x, y, z, w);
            return true;
        }

        // Nullable<T> fields are stored as null, as the boxed value, or as hasValue/value members
        private static object NrbfNullable(NrbfPayload p, object v)
        {
            v = p.Resolve(v);
            if (v is NrbfObject o && o.TypeName.StartsWith("System.Nullable`1", StringComparison.Ordinal))
                return o.Get("hasValue") is true ? p.Resolve(o.Get("value")) : null;
            return v;
        }

        private static bool NrbfKeyframe(NrbfPayload p, object v, out Keyframe k)
        {
            k = new Keyframe();
            if (p.Resolve(v) is not NrbfObject o)
                return false;

            object pos = NrbfNullable(p, o.Get("Position"));
            if (pos is not null)
            {
                if (!NrbfVector3(p, pos, out Vector3 position))
                    return false;
                k.Position = position;
            }

            object rot = NrbfNullable(p, o.Get("Rotation"));
            if (rot is not null)
            {
                if (!NrbfQuaternion(p, rot, out Quaternion rotation))
                    return false;
                k.Rotation = rotation;
            }

            if (!NrbfQuaternion(p, o.Get("StartRotation"), out k.StartRotation) ||
                !NrbfVector3(p, o.Get("AngularVelocity"), out k.AngularVelocity) ||
                !NrbfVector3(p, o.Get("StartPosition"), out k.StartPosition))
                return false;
            if (o.Get("TimeMS") is not int timeMS || o.Get("TimeTotal") is not int timeTotal)
                return false;
            k.TimeMS = timeMS;
            k.TimeTotal = timeTotal;
            return true;
        }

        // Structural checks only. Values are otherwise accepted exactly as before, since
        // llSetKeyframedMotion itself accepts any data format and frame times.
        private bool IsValid()
        {
            return m_mode >= PlayMode.Forward && m_mode <= PlayMode.PingPong && m_frames is not null;
        }

        public void StartCrossingCheck()
        {
            // timer will be restart by crossingFailure
            // or never since crossing worked and this
            // should be deleted
            StopTimer();

            m_isCrossing = true;
            m_waitingCrossing = true;

            // to remove / retune to smoth crossings
            if (m_group.RootPart.Velocity != Vector3.Zero)
            {
                m_group.RootPart.Velocity = Vector3.Zero;
//                m_skippedUpdates = 1000;
//                m_group.SendGroupRootTerseUpdate();
                m_group.RootPart.ScheduleTerseUpdate();
            }
        }

        public void CrossingFailure()
        {
            m_waitingCrossing = false;

            if (m_group != null)
            {
                m_group.RootPart.Velocity = Vector3.Zero;
//                m_skippedUpdates = 1000;
//                m_group.SendGroupRootTerseUpdate();
                m_group.RootPart.ScheduleTerseUpdate();

                if (m_running)
                {
                    StopTimer();
                    m_skipLoops = 1200; // 60 seconds
                    StartTimer();
                }
            }
        }
    }
}
