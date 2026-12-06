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
using System.Reflection;
using log4net;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.PhysicsModules.SharedBase;

namespace OpenSim.Region.PhysicsModule.PhysX
{
    /// <summary>
    /// An avatar: a PhysX capsule character controller moved by the target
    /// velocity the scene presence sets. Walking and gravity only at this
    /// stage; flying and collision events come later.
    /// </summary>
    public class PhysXCharacter : PhysicsActor
    {
        private const float CapsuleRadius = 0.25f;
        private const float StepOffset = 0.3f;
        // While pushing a body the controller must not step up onto it.
        private const float PushingStepOffset = 0.02f;
        private const float SlopeLimit = 0.707f;      // cos 45 degrees
        private const float TerminalVelocity = -50f;

        // The animator calls AvatarJump(9.4f); ubOde turns that into a mass-free
        // force that gives roughly a one metre hop. This scale gives the same
        // 4.7 m/s take-off speed directly.
        private const float JumpVelocityScale = 0.5f;

        private const byte CollisionDown = 4;         // PxControllerCollisionFlags

        // A grounded controller rests contactOffset above the surface, so the
        // per-step downward probe must reach at least that far or contact
        // flickers and the animator shows the avatar falling.
        private const float GroundProbe = 0.08f;

        // Steps without contact before IsColliding clears (0.2 s at 50 Hz),
        // so a single missed probe does not start a fall animation.
        private const int ContactGraceSteps = 10;

        private static readonly ILog m_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private readonly PhysXScene m_scene;
        private readonly PhysXApi m_api;
        private IntPtr m_controller;

        private Vector3 m_position;
        private Vector3 m_velocity;
        private Vector3 m_size;
        private Quaternion m_orientation = Quaternion.Identity;
        private float m_verticalVelocity;
        private bool m_flying;
        private bool m_isColliding;
        private bool m_collidingGround;
        private bool m_alwaysRun;
        private bool m_throttleUpdates;
        private int m_stepsSinceContact = ContactGraceSteps;
        private bool m_groundContact;                 // raw result of the last step's sweep
        private bool m_collidingObj;

        // Riding: the prim under the feet and where it was last step. PhysX
        // controllers ride moving objects only through a C++ behaviour
        // callback the C binding cannot provide, so, as in InWorldz's
        // CharacterRideOnBehavior, the platform's own motion is added to ours.
        private PhysXPrim m_standingOn;
        private bool m_pushing;
        private bool m_lowStep;
        private Vector3 m_standingOnLast;
        private Quaternion m_standingOnLastRot = Quaternion.Identity;
        private readonly IntPtr[] m_overlapHits = new IntPtr[32];
        private bool m_loggedFirstLanding;

        // While a flying avatar rides the sea: its height above the water, kept wave after wave. NaN when not riding.
        private float m_rideHeight = float.NaN;

        // Hover drift probe (field report 2026-11-20: a hovering avatar slowly climbs over minutes). While the
        // avatar flies with no input, compares how far it really moved up with how far it was asked to move,
        // every ProbeSteps steps, and logs it when it moved. Asked = our own displacement (target velocity, the
        // waves); the rest is the controller itself.
        private const int ProbeSteps = 500;          // 10 s at 50 Hz
        private int m_probeSteps;
        private float m_probeStartZ;
        private float m_probeAsked;
        private byte m_probeFlags;

        // Collision event reporting, same scheme as ubOde: contacts accumulate
        // per step and are sent every m_eventSubscription ms; after the last
        // contact one empty update tells the presence the collision ended.
        private int m_eventSubscription;
        private int m_eventElapsed;
        private readonly CollisionEventUpdate m_collisionEvents = new CollisionEventUpdate();
        private bool m_sentEmptyCollisionsEvent;

        internal PhysXCharacter(string avName, PhysXScene scene, PhysXApi api, Vector3 position, Vector3 size, bool isFlying)
        {
            Name = avName;
            m_scene = scene;
            m_api = api;
            m_size = size;
            m_position = position;
            m_flying = isFlying;

            m_controller = m_api.CreateCharacter(position, CapsuleRadius, CapsuleHeight(size), StepOffset, SlopeLimit);
        }

        public bool IsValid { get { return m_controller != IntPtr.Zero; } }

        /// <summary>The controller's kinematic actor, for matching query results.</summary>
        internal IntPtr Actor { get { return m_controller == IntPtr.Zero ? IntPtr.Zero : m_api.GetCharacterActor(m_controller); } }

        private static float CapsuleHeight(Vector3 size)
        {
            // PhysX capsule height excludes the two hemispherical ends.
            return Math.Max(0.1f, size.Z - 2f * CapsuleRadius);
        }

        /// <summary>
        /// One fixed step, called by the scene under its simulation lock.
        /// </summary>
        internal void Step(float dt, float gravity)
        {
            if (m_controller == IntPtr.Zero)
                return;

            if (m_flying)
            {
                // The viewer drives up and down; no gravity while flying.
                m_verticalVelocity = m_targetVelocity.Z;
            }
            else
            {
                if (m_groundContact && m_verticalVelocity < 0f)
                    m_verticalVelocity = 0f;
                m_verticalVelocity += gravity * dt;
                if (m_verticalVelocity < TerminalVelocity)
                    m_verticalVelocity = TerminalVelocity;
            }

            Vector3 displacement = new Vector3(
                m_targetVelocity.X * dt,
                m_targetVelocity.Y * dt,
                m_verticalVelocity * dt);

            // A flying avatar at the sea surface that is not climbing or diving
            // rides the waves: it keeps the height above the water it had when the
            // ride began. It used to add the water's step-to-step change instead,
            // and over land a falling wave was stopped by the floor while the rise
            // after it lifted the avatar the whole way: every wave left it higher
            // (field report 2026-11-20, a house on a low island, 1 m in 25 s in the
            // test). Only over open water: no land above the sea under it, and
            // nothing touched in the last ContactGraceSteps.
            float water = float.NaN;
            if (m_flying && m_scene.HasWaves && Math.Abs(m_targetVelocity.Z) < 0.1f)
            {
                float here = m_scene.WaterHeightAt(m_position.X, m_position.Y);
                bool openWater = m_scene.TerrainHeightAt(m_position.X, m_position.Y) < here - m_size.Z &&
                                 m_stepsSinceContact >= ContactGraceSteps;
                if (openWater && Math.Abs(m_position.Z - here) < m_size.Z)
                    water = here;
            }
            if (float.IsNaN(water))
                m_rideHeight = float.NaN;
            else
            {
                if (float.IsNaN(m_rideHeight))
                    m_rideHeight = m_position.Z - water;     // the height above the water to keep
                displacement.Z += water + m_rideHeight - m_position.Z;
            }

            // Keep a grounded or falling avatar probing the floor every step,
            // but never shorten an upward move (a jump).
            if (!m_flying && m_verticalVelocity <= 0f && displacement.Z > -GroundProbe)
                displacement.Z = -GroundProbe;

            // Carried by a moving platform (after the probe, so a rising lift is not cancelled).
            if (m_standingOn != null && m_groundContact && !m_flying)
            {
                // Where our spot on the deck went: the platform's move plus its turn
                // about its centre, so a turning boat swings us round with it.
                Vector3 now = m_standingOn.Position;
                Quaternion turnedTo = m_standingOn.Orientation;
                Vector3 onDeck = (m_position - m_standingOnLast) * Quaternion.Conjugate(m_standingOnLastRot);
                Vector3 carry = now + onDeck * turnedTo - m_position;
                m_standingOnLast = now;
                m_standingOnLastRot = turnedTo;
                if (carry.LengthSquared() < 4f)   // ignore teleports of the platform
                    displacement += carry;
            }

            if (m_pushing != m_lowStep)
            {
                m_lowStep = m_pushing;
                m_api.SetCharacterStepOffset(m_controller, m_lowStep ? PushingStepOffset : StepOffset);
            }

            byte flags = m_api.MoveCharacter(m_controller, displacement, dt);
            m_groundContact = (flags & CollisionDown) != 0;
            if (flags != 0)
                m_stepsSinceContact = 0;
            else if (m_stepsSinceContact < ContactGraceSteps)
                m_stepsSinceContact++;

            // What the animator sees: contact held through the short grace period.
            m_collidingGround = m_groundContact || (m_collidingGround && m_stepsSinceContact < ContactGraceSteps && !m_flying);
            m_isColliding = m_stepsSinceContact < ContactGraceSteps;
            if (m_groundContact && m_verticalVelocity < 0f)
                m_verticalVelocity = 0f;

            Vector3 newPosition = m_api.GetCharacterPosition(m_controller);
            if ((newPosition - m_position).LengthSquared() > 25f)
                m_log.WarnFormat("[PHYSX] {0} jumped {1} -> {2} in one step; disp {3}, flags {4}, flying {5}, target {6}",
                    Name, m_position, newPosition, displacement, flags, m_flying, m_targetVelocity);

            // Low-pass the reported velocity: the viewer extrapolates from it,
            // and raw per-step deltas make flight look jerky.
            Vector3 stepVelocity = (newPosition - m_position) / dt;
            m_velocity = m_velocity * 0.6f + stepVelocity * 0.4f;
            if (m_groundContact && !m_flying && m_velocity.Z < 0f)
                m_velocity.Z = 0f;
            m_position = newPosition;

            ProbeHover(displacement.Z, flags, dt);

            if (m_groundContact && !m_loggedFirstLanding)
            {
                m_loggedFirstLanding = true;
                float terrain = m_scene.TerrainHeightAt(m_position.X, m_position.Y);
                m_log.DebugFormat("[PHYSX] {0} landed: feet z={1:F2}, heightmap at ({2:F0},{3:F0}) = {4:F2}, difference {5:F2}",
                    Name, m_position.Z - m_size.Z * 0.5f, m_position.X, m_position.Y, terrain, m_position.Z - m_size.Z * 0.5f - terrain);
            }

            bool onObject = ReportObjectContacts(stepVelocity, dt);

            if (m_eventSubscription > 0)
            {
                if (m_collidingGround && !onObject)
                {
                    // Same convention as ubOde: the normal points from the avatar
                    // into the ground and RelativeSpeed is the approach speed
                    // (negative). ScenePresence negates the normal for the viewer's
                    // foot plane and uses RelativeSpeed for fall damage.
                    Vector3 feet = new Vector3(m_position.X, m_position.Y, m_position.Z - m_size.Z * 0.5f);
                    ContactPoint contact = new ContactPoint(feet, -Vector3.UnitZ, 0.01f)
                    {
                        RelativeSpeed = Math.Min(0f, stepVelocity.Z)
                    };
                    AddCollisionEvent(0, contact);
                }
                SendCollisions((int)(dt * 1000f));
            }
        }

        /// <summary>
        /// The hover drift probe: see m_probeSteps. A flying avatar with no input should not move; if over 10 s it
        /// moved more than 1 cm up or down, says how much of that we asked for.
        /// </summary>
        private void ProbeHover(float askedZ, byte flags, float dt)
        {
            bool idle = m_flying && Math.Abs(m_targetVelocity.Z) < 0.01f &&
                        Math.Abs(m_targetVelocity.X) < 0.01f && Math.Abs(m_targetVelocity.Y) < 0.01f;
            if (!idle)
            {
                m_probeSteps = 0;
                return;
            }
            if (m_probeSteps == 0)
            {
                m_probeStartZ = m_position.Z - askedZ;     // where it was before this step
                m_probeAsked = 0f;
                m_probeFlags = 0;
            }
            m_probeAsked += askedZ;
            m_probeFlags |= flags;
            if (++m_probeSteps < ProbeSteps)
                return;

            float rose = m_position.Z - m_probeStartZ;
            if (Math.Abs(rose) > 0.01f)
                m_log.InfoFormat("[PHYSX] {0} hovering: moved {1:+0.000;-0.000} m up in {2:F0} s, asked {3:+0.000;-0.000} m, controller {4:+0.000;-0.000} m; z {5:F3}, terrain {6:F2}, waves {7}, flags seen {8}, target {9}",
                    Name, rose, m_probeSteps * dt, m_probeAsked, rose - m_probeAsked, m_position.Z,
                    m_scene.TerrainHeightAt(m_position.X, m_position.Y), m_scene.HasWaves, m_probeFlags, m_targetVelocity);
            m_probeSteps = 0;
        }

        /// <summary>
        /// Find prims touching the capsule (slightly inflated) and report the
        /// contacts both ways, as ubOde does. Volume-detect prims hear about
        /// the avatar but do not touch it. Returns true when the avatar stands
        /// on an object rather than the terrain.
        /// </summary>
        private bool ReportObjectContacts(Vector3 stepVelocity, float dt)
        {
            float halfHeight = CapsuleHeight(m_size) * 0.5f;
            int count = m_api.OverlapCapsule(m_position, CapsuleRadius + 0.06f, halfHeight + 0.04f,
                PhysXApi.QuerySolid | PhysXApi.QueryVolumeDetect, m_overlapHits);

            float feetZ = m_position.Z - m_size.Z * 0.5f;
            bool onObject = m_groundContact && feetZ - m_scene.TerrainHeightAt(m_position.X, m_position.Y) > 0.2f;
            bool touchedSolid = false;
            bool pushing = false;
            PhysXPrim standingOn = null;

            for (int i = 0; i < count; i++)
            {
                PhysXPrim prim = m_scene.FindPrim(m_overlapHits[i]);
                if (prim == null)
                    continue;               // terrain or another controller

                Vector3 toAvatar = m_position - prim.Position;
                bool below = toAvatar.Z > halfHeight;
                Vector3 normal = below ? -Vector3.UnitZ : -Vector3.Normalize(new Vector3(toAvatar.X, toAvatar.Y, 0f) + new Vector3(0f, 0f, 0.0001f));
                Vector3 at = below ? new Vector3(m_position.X, m_position.Y, feetZ) : m_position;
                ContactPoint contact = new ContactPoint(at, normal, 0.01f, below && onObject)
                {
                    RelativeSpeed = below ? Math.Min(0f, stepVelocity.Z) : 0f
                };

                if (prim.IsVolumeDetectShape)
                {
                    prim.AddVDTCCollisionEvent(LocalID, contact);
                    continue;
                }

                touchedSolid = true;

                // A dynamic prim whose centre is above the feet is beside the
                // avatar, not underfoot, even when small enough to look "below":
                // walking into it pushes it along at up to walking speed.
                if (prim.IsDynamic && prim.Position.Z > feetZ && !m_flying)
                {
                    Vector3 away = -Vector3.Normalize(new Vector3(toAvatar.X, toAvatar.Y, 0f) + new Vector3(0f, 0f, 0.0001f));
                    float speed = Vector3.Dot(new Vector3(m_targetVelocity.X, m_targetVelocity.Y, 0f), away);
                    if (speed > 0f)
                    {
                        pushing = true;
                        prim.PushedByAvatar(away, speed, Mass, dt);
                    }
                }
                else if (below && standingOn == null)
                    standingOn = prim;
                if (m_eventSubscription > 0)
                    AddCollisionEvent(prim.LocalID, contact);
                ContactPoint reverse = contact;
                reverse.SurfaceNormal = -contact.SurfaceNormal;
                prim.AddCollisionEvent(LocalID, reverse);
            }

            m_collidingObj = touchedSolid;
            m_pushing = pushing;
            if (standingOn != m_standingOn)
            {
                m_standingOn = standingOn;
                if (standingOn != null)
                {
                    m_standingOnLast = standingOn.Position;
                    m_standingOnLastRot = standingOn.Orientation;
                }
            }
            return onObject && touchedSolid;
        }

        private void SendCollisions(int stepMs)
        {
            if (m_eventElapsed < 50000)
                m_eventElapsed += stepMs;
            if (m_eventElapsed < m_eventSubscription)
                return;

            lock (m_collisionEvents)
            {
                int count = m_collisionEvents.Count;
                if (!m_sentEmptyCollisionsEvent || count > 0)
                {
                    base.SendCollisionUpdate(m_collisionEvents);
                    m_eventElapsed = 0;
                    if (count == 0)
                    {
                        m_sentEmptyCollisionsEvent = true;
                    }
                    else
                    {
                        m_sentEmptyCollisionsEvent = false;
                        m_collisionEvents.Clear();
                    }
                }
            }
        }

        internal void Release()
        {
            if (m_controller != IntPtr.Zero)
            {
                m_api.ReleaseCharacter(m_controller);
                m_controller = IntPtr.Zero;
            }
        }

        #region PhysicsActor

        public override int PhysicsActorType
        {
            get { return (int)ActorTypes.Agent; }
            set { }
        }

        public override bool Stopped { get { return false; } }

        public override Vector3 Size
        {
            get { return m_size; }
            set
            {
                m_size = value;
                if (m_controller != IntPtr.Zero)
                {
                    lock (m_scene.SimLock)
                        m_api.ResizeCharacter(m_controller, CapsuleRadius, CapsuleHeight(value));
                }
            }
        }

        public override PrimitiveBaseShape Shape { set { } }

        public override bool Grabbed { set { } }
        public override bool Selected { set { } }

        public override void CrossingFailure() { }
        public override void link(PhysicsActor obj) { }
        public override void delink() { }
        public override void LockAngularMotion(byte axislocks) { }

        public override Vector3 Position
        {
            get { return m_position; }
            set
            {
                m_position = value;
                m_verticalVelocity = 0f;
                if (m_controller != IntPtr.Zero)
                {
                    lock (m_scene.SimLock)
                        m_api.SetCharacterPosition(m_controller, value);
                }
            }
        }

        public override float Mass { get { return 80f; } }

        public override Vector3 Force
        {
            get { return Vector3.Zero; }
            set { }
        }

        public override int VehicleType
        {
            get { return 0; }
            set { }
        }

        public override void VehicleFloatParam(int param, float value) { }
        public override void VehicleVectorParam(int param, Vector3 value) { }
        public override void VehicleRotationParam(int param, Quaternion rotation) { }
        public override void VehicleFlags(int param, bool remove) { }
        public override void SetVolumeDetect(int param) { }

        public override Vector3 GeometricCenter { get { return m_position; } }
        public override Vector3 CenterOfMass { get { return m_position; } }

        public override Vector3 Velocity
        {
            get { return m_velocity; }
            set { m_velocity = value; }
        }

        public override Vector3 Torque
        {
            get { return Vector3.Zero; }
            set { }
        }

        public override float CollisionScore
        {
            get { return 0f; }
            set { }
        }

        public override Vector3 Acceleration
        {
            get { return Vector3.Zero; }
            set { }
        }

        public override Quaternion Orientation
        {
            get { return m_orientation; }
            set { m_orientation = value; }
        }

        public override bool IsPhysical
        {
            get { return false; }
            set { }
        }

        public override bool Flying
        {
            get { return m_flying; }
            set
            {
                if (value && !m_flying)
                    m_verticalVelocity = 0f;      // stop a fall when flight starts
                m_flying = value;
            }
        }

        public override bool SetAlwaysRun
        {
            get { return m_alwaysRun; }
            set { m_alwaysRun = value; }
        }

        public override bool ThrottleUpdates
        {
            get { return m_throttleUpdates; }
            set { m_throttleUpdates = value; }
        }

        public override bool IsColliding
        {
            get { return m_isColliding; }
            set { m_isColliding = value; }
        }

        public override bool CollidingGround
        {
            get { return m_collidingGround; }
            set { m_collidingGround = value; }
        }

        public override bool CollidingObj
        {
            get { return m_collidingObj; }
            set { m_collidingObj = value; }
        }

        public override Vector3 RotationalVelocity
        {
            get { return Vector3.Zero; }
            set { }
        }

        public override bool Kinematic
        {
            get { return false; }
            set { }
        }

        public override float Buoyancy
        {
            get { return 0f; }
            set { }
        }

        public override Vector3 PIDTarget { set { } }

        public override bool PIDActive
        {
            get { return false; }
            set { }
        }

        public override float PIDTau { set { } }

        public override bool PIDHoverActive
        {
            get { return false; }
            set { }
        }

        public override float PIDHoverHeight { set { } }
        public override PIDHoverType PIDHoverType { set { } }
        public override float PIDHoverTau { set { } }

        public override Quaternion APIDTarget { set { } }
        public override bool APIDActive { set { } }
        public override float APIDStrength { set { } }
        public override float APIDDamping { set { } }

        public override void AddForce(Vector3 force, bool pushforce) { }

        public override void AvatarJump(float forceZ)
        {
            if (!m_flying && m_groundContact && forceZ > 0f)
                m_verticalVelocity = forceZ * JumpVelocityScale;
        }

        public override void AddAngularForce(Vector3 force, bool pushforce) { }

        public override void SetMomentum(Vector3 momentum)
        {
            // Velocity carried in from a teleport or crossing; X/Y are
            // re-asserted by the scene presence's TargetVelocity next frame.
            if (momentum.IsFinite())
            {
                m_velocity = momentum;
                m_verticalVelocity = momentum.Z;
            }
        }

        public override void SubscribeEvents(int ms)
        {
            m_eventSubscription = ms;
            m_eventElapsed = 0;
            m_sentEmptyCollisionsEvent = false;
            lock (m_collisionEvents)
                m_collisionEvents.Clear();
        }

        public override void UnSubscribeEvents()
        {
            m_eventSubscription = 0;
            lock (m_collisionEvents)
                m_collisionEvents.Clear();
        }

        public override bool SubscribedEvents()
        {
            return m_eventSubscription > 0;
        }

        public override void AddCollisionEvent(uint collidedWith, ContactPoint contact)
        {
            lock (m_collisionEvents)
                m_collisionEvents.AddCollider(collidedWith, contact);
        }

        #endregion
    }
}
