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
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.PhysicsModules.SharedBase;

namespace OpenSim.Region.PhysicsModule.PhysX
{
    /// <summary>
    /// A prim: a static PhysX actor, or a dynamic body (convex hull) while it
    /// is physical, unselected and not phantom. Each step the scene asks a
    /// dynamic prim to read back its pose and velocities and report movement
    /// to the scene presence. Changes are applied directly under the scene's
    /// simulation lock.
    /// </summary>
    public class PhysXPrim : PhysicsActor
    {
        private static readonly ILog m_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        // Movement smaller than this is reported as stopped (ubOde's thresholds).
        private const float PositionErrorMoving = 0.005f;
        private const float PositionErrorStopped = 0.01f;
        private const float AngleErrorMoving = 0.0005f;
        private const float AngleErrorStopped = 0.001f;

        private readonly PhysXScene m_scene;
        private readonly PhysXApi m_api;

        private IntPtr m_actor;
        private IntPtr m_shape;
        private bool m_isDynamic;
        // Whether the object's shapes, root or linked, include a triangle mesh or a hull.
        // Only those change when volume detect goes on or off; a box or sphere does not.
        private bool m_hasTriMesh;
        private bool m_hasHull;

        // Linksets (physical only; OpenSim links nothing else). A child owns no
        // actor: its shape rides on the root's actor at a local pose, as in
        // the InWorldz compound-actor design.
        private PhysXPrim m_parent;
        private readonly List<PhysXPrim> m_children = new List<PhysXPrim>();
        private Vector3 m_localPos;
        private Quaternion m_localRot = Quaternion.Identity;

        private Vector3 m_velocity;
        private Vector3 m_rotationalVelocity;
        private Vector3 m_acceleration;
        private bool m_zeroFlag = true;

        // Collision event reporting, the same cadence as PhysXCharacter.
        private int m_eventSubscription;
        private int m_eventElapsed;
        private readonly CollisionEventUpdate m_collisionEvents = new CollisionEventUpdate();
        private bool m_sentEmptyCollisionsEvent;

        private PrimitiveBaseShape m_pbs;
        private Vector3 m_position;
        private Vector3 m_size;
        private Quaternion m_orientation;
        private bool m_isPhysical;
        private bool m_isPhantom;
        private byte m_shapeType;
        private bool m_selected;
        private bool m_isVolumeDetect;
        private int m_vehicleType;
        private float m_density = 1000f;
        private float m_gravModifier = 1f;
        private float m_friction = 0.5f;
        private float m_restitution = 0.1f;
        private float m_buoyancy;
        private byte m_angularLocks;
        private Vector3 m_constantForce;
        private Vector3 m_constantTorque;

        // llMoveToTarget and llSetHoverHeight, ubOde's controllers.
        private Vector3 m_pidTarget;
        private float m_pidTau;
        private bool m_usePID;
        private float m_hoverHeight;
        private float m_hoverTau;
        private bool m_useHoverPID;
        private PIDHoverType m_hoverType;

        private PhysXDynamics m_vehicle;
        private float m_frictionFactor = 1f;

        // A non-physical prim that a script moves becomes kinematic, so it
        // pushes bodies and carries avatars (the InWorldz KinematicManager
        // idea); it turns static again after this many idle steps.
        private const int KinematicIdleSteps = 50;
        private bool m_isKinematic;
        private bool m_wantKinematic;
        private int m_kinematicIdle;

        // OpenSim material numbers to friction and restitution, ubOde's table.
        private static readonly float[,] s_materialTable =
        {
            { 0.8f, 0.4f },     // Stone
            { 0.3f, 0.4f },     // Metal
            { 0.2f, 0.7f },     // Glass
            { 0.6f, 0.5f },     // Wood
            { 0.9f, 0.3f },     // Flesh
            { 0.4f, 0.7f },     // Plastic
            { 0.9f, 0.95f },    // Rubber
            { 0.0f, 0.0f },     // light
        };

        internal PhysXPrim(string name, PhysXScene scene, PhysXApi api, PrimitiveBaseShape pbs, Vector3 position,
            Vector3 size, Quaternion rotation, bool isPhysical, bool isPhantom, byte shapeType, uint localID)
        {
            Name = name;
            m_scene = scene;
            m_api = api;
            m_pbs = pbs;
            m_position = position;
            m_size = size;
            m_orientation = IsFinite(rotation) ? rotation : Quaternion.Identity;
            m_isPhysical = isPhysical;
            m_isPhantom = isPhantom;
            m_shapeType = shapeType;
            m_baseLocalID = localID;

            BuildActor();
        }

        public bool IsValid { get { return m_actor != IntPtr.Zero; } }

        internal bool IsDynamic { get { return m_isDynamic; } }

        private bool WantsDynamic
        {
            // Physical phantoms and volume detects move too, as in ubOde; their
            // shapes decide what they touch.
            get { return m_isPhysical && !m_selected; }
        }

        /// <summary>
        /// (Re)create the actor and its shape for the current state. Called
        /// under the scene lock. Dynamic bodies need a convex shape.
        /// </summary>
        private void BuildActor()
        {
            if (m_parent != null)
            {
                m_parent.BuildActor();
                return;
            }

            ReleaseActor();

            m_isDynamic = WantsDynamic;
            // Only a moving body is a convex hull. A still one keeps its full mesh even when set to
            // Convex Hull, as in Bullet (BSShapeCollection.CreateGeomMeshOrHull): one hull around a whole
            // mesh left avatars standing on air above fly_island1_ground_0 in Outworldz Welcome.
            // A volume detect is a hull too: PhysX refuses a trigger on a triangle mesh
            // ("triangle mesh and heightfield triggers are not supported") and the trigger never fires.
            bool convex = m_isDynamic || m_isVolumeDetect;
            m_shape = PhysXShapes.Build(m_api, m_scene.Mesher, Name, m_pbs, m_size, convex, out string kind);
            m_hasTriMesh = kind.StartsWith("trimesh");
            m_hasHull = kind.StartsWith("convex");
            if (m_shape == IntPtr.Zero)
                return;
            if (kind == PhysXShapes.MeshFailed)
                RequestMeshAsset();

            PhysXApi.ShapeKind shapeKind = ShapeKind;
            m_api.SetShapeKind(m_shape, shapeKind);
            m_api.SetShapeMaterial(m_shape, m_friction, m_restitution);
            m_frictionFactor = 1f;
            if (shapeKind != PhysXApi.ShapeKind.Solid)
                kind += " " + shapeKind.ToString().ToLowerInvariant();

            if (m_isDynamic)
            {
                m_actor = m_api.CreateDynamicActor(m_position, m_orientation, m_shape, Mass);
                if (m_actor != IntPtr.Zero)
                {
                    if (m_velocity != Vector3.Zero)
                        m_api.SetBodyLinearVelocity(m_actor, m_velocity);
                    if (m_rotationalVelocity != Vector3.Zero)
                        m_api.SetBodyAngularVelocity(m_actor, m_rotationalVelocity);
                    if (m_angularLocks != 0)
                        m_api.SetAngularLocks(m_actor, m_angularLocks);
                    m_zeroFlag = false;
                    m_scene.SetPrimActive(this, true);
                }
            }
            else if (m_wantKinematic && !m_selected)
            {
                m_actor = m_api.CreateKinematicActor(m_position, m_orientation, m_shape);
                m_isKinematic = m_actor != IntPtr.Zero;
                if (m_isKinematic)
                    m_scene.SetPrimKinematic(this, true);
                m_kinematicIdle = 0;
                m_velocity = Vector3.Zero;
                m_rotationalVelocity = Vector3.Zero;
                m_acceleration = Vector3.Zero;
                m_zeroFlag = true;
            }
            else
            {
                m_actor = m_api.CreateStaticActor(m_position, m_orientation, m_shape);
                m_velocity = Vector3.Zero;
                m_rotationalVelocity = Vector3.Zero;
                m_acceleration = Vector3.Zero;
                m_zeroFlag = true;
            }
            if (m_actor != IntPtr.Zero)
            {
                m_scene.RegisterActor(m_actor, this);
                foreach (PhysXPrim child in m_children)
                {
                    string built = child.AttachTo(this, convex, shapeKind);
                    m_hasTriMesh |= built.StartsWith("trimesh");
                    m_hasHull |= built.StartsWith("convex");
                }
                if (m_isDynamic && m_children.Count > 0)
                    m_api.SetBodyMass(m_actor, TotalMass);
            }
            m_log.DebugFormat("[PHYSX] {0}: {1} {2} {3}{4}", Name, m_isDynamic ? "dynamic" : m_isKinematic ? "kinematic" : "static", kind, m_size,
                m_children.Count > 0 ? " + " + m_children.Count + " linked" : "");
        }

        private PhysXApi.ShapeKind ShapeKind
        {
            get
            {
                return m_isVolumeDetect ? PhysXApi.ShapeKind.VolumeDetect
                    : m_isPhantom ? PhysXApi.ShapeKind.Phantom
                    : PhysXApi.ShapeKind.Solid;
            }
        }

        /// <summary>
        /// Phantom or volume detect changed. A static or kinematic actor keeps its
        /// shapes and only their flags change, as in ubOde, where this costs nothing:
        /// a script that resets and turns llVolumeDetect off and on again in a loop
        /// made every toggle remesh and rebuild the object. Volume detect also
        /// implies phantom, so most toggles change nothing at all. A dynamic body is
        /// rebuilt, since its mass comes from its shapes. Called under the scene lock.
        /// </summary>
        private void ChangeShapeKind(PhysXApi.ShapeKind before)
        {
            PhysXApi.ShapeKind after = ShapeKind;
            if (after == before)
                return;
            // Into or out of volume detect, a mesh prim swaps its triangle mesh for a hull or back.
            bool convex = m_isDynamic || after == PhysXApi.ShapeKind.VolumeDetect;
            if (m_actor == IntPtr.Zero || m_shape == IntPtr.Zero || m_isDynamic
                || (convex ? m_hasTriMesh : m_hasHull))
            {
                BuildActor();
                return;
            }
            m_api.SetShapeKind(m_shape, after);
            foreach (PhysXPrim child in m_children)
                if (child.m_shape != IntPtr.Zero)
                    m_api.SetShapeKind(child.m_shape, after);
            m_api.ResetFiltering(m_actor);
            if (before == PhysXApi.ShapeKind.VolumeDetect)
                m_scene.ForgetTriggerPairs(m_actor);
        }

        /// <summary>Build this child's shape onto the root's actor. Called under the scene lock.</summary>
        private string AttachTo(PhysXPrim root, bool convex, PhysXApi.ShapeKind kind)
        {
            m_shape = PhysXShapes.Build(m_api, m_scene.Mesher, Name, m_pbs, m_size, convex, out string built);
            if (m_shape == IntPtr.Zero)
                return built;
            if (built == PhysXShapes.MeshFailed)
                RequestMeshAsset();
            m_api.SetShapeKind(m_shape, kind);
            m_api.SetShapeMaterial(m_shape, m_friction, m_restitution);
            m_api.AttachShape(root.m_actor, m_shape, m_localPos, m_localRot);
            return built;
        }

        // The mesh or sculpt asset already asked for, so a mesh that stays bad is asked for once
        private UUID m_meshAssetRequested = UUID.Zero;
        private bool m_released;

        /// <summary>
        /// The Meshmerizer meshes a mesh or sculpt only from SculptData, and nothing
        /// loads that for it: BulletSim fetches the asset itself (BSShapes), PhysX did
        /// not, so such a prim stayed the box around it. A wall with a doorway was a
        /// solid block, and avatars landing inside a 103 m island's box fell through.
        /// Fetch the asset, then rebuild. The rebuild runs on another thread, since the
        /// asset may arrive at once on this one, inside BuildActor. The Meshmerizer
        /// caches the mesh, so later rebuilds no longer need the data. Called under the
        /// scene lock.
        /// </summary>
        private void RequestMeshAsset()
        {
            if (!m_pbs.SculptEntry || m_pbs.SculptTexture == UUID.Zero || m_meshAssetRequested == m_pbs.SculptTexture)
                return;
            if (m_pbs.SculptData != null && m_pbs.SculptData.Length > 0)
                return;                 // the data is there and did not mesh; asking again will not help
            RequestAssetDelegate provider = m_scene.RequestAssetMethod;
            if (provider == null)
                return;

            UUID assetId = m_pbs.SculptTexture;
            m_meshAssetRequested = assetId;
            provider(assetId, asset =>
            {
                if (asset == null || asset.Data == null || asset.Data.Length == 0)
                {
                    m_log.WarnFormat("[PHYSX] {0}: mesh asset {1} not found, keeping a box", Name, assetId);
                    return;
                }
                Util.FireAndForget(_ =>
                {
                    lock (m_scene.SimLock)
                    {
                        if (m_released || m_pbs.SculptTexture != assetId)
                            return;
                        m_pbs.SculptData = asset.Data;
                        BuildActor();   // a child builds its root
                    }
                }, null, "PhysXMeshAsset");
            });
        }

        private float TotalMass
        {
            get
            {
                float mass = Mass;
                foreach (PhysXPrim child in m_children)
                    mass += child.Mass;
                return mass;
            }
        }

        /// <summary>Record this prim's pose relative to its root from a world pose.</summary>
        private void SetLocalPoseFromWorld(Vector3 worldPos, Quaternion worldRot)
        {
            Quaternion inverse = Quaternion.Inverse(m_parent.m_orientation);
            m_localPos = (worldPos - m_parent.m_position) * inverse;
            m_localRot = inverse * worldRot;
        }

        private Vector3 WorldPosition
        {
            get { return m_parent == null ? m_position : m_parent.m_position + m_localPos * m_parent.m_orientation; }
        }

        private Quaternion WorldRotation
        {
            get { return m_parent == null ? m_orientation : m_parent.m_orientation * m_localRot; }
        }

        /// <summary>
        /// Before each simulation step, for a dynamic root: correct gravity for
        /// buoyancy and the gravity modifier, as ubOde does with
        /// mass * g * (1 - buoyancy) * gravmod, and apply llSetForce/llSetTorque.
        /// PhysX already applies mass * g, so only the difference is added.
        /// Called under the scene lock.
        /// </summary>
        internal void PreStep(float dt, float gravity)
        {
            if (!m_isDynamic || m_actor == IntPtr.Zero)
                return;

            float mass = TotalMass;
            Vector3 force = m_constantForce;
            if (m_vehicle != null && m_vehicle.Type != Vehicle.TYPE_NONE)
            {
                m_vehicle.Step();      // handles gravity and buoyancy itself
                ApplyFrictionFactor(m_vehicle.FrictionFactor);
            }
            else if (!ApplyMotionControl(dt, gravity, mass, ref force))
            {
                float factor = (1f - m_buoyancy) * m_gravModifier;
                if (factor != 1f)
                    force.Z += mass * gravity * (factor - 1f);
                if (m_scene.FloatByDensity)
                    ApplyWaterBuoyancy(gravity, mass);
            }
            if (force != Vector3.Zero)
                m_api.AddBodyForce(m_actor, force, false);
            if (m_constantTorque != Vector3.Zero)
                m_api.AddBodyTorque(m_actor, m_constantTorque, false);
        }

        // Water drag on a fully submerged body, per second, linear and angular.
        private const float WaterLinearDrag = 1.0f;
        private const float WaterAngularDrag = 1.0f;

        /// <summary>
        /// Archimedes for a dynamic root and its linked parts. Each part is a box
        /// cut into 3 x 3 columns; the part of a column under the (wavy) water
        /// pushes up with water density * g * volume at that column, so a body
        /// floats by its density and tilts with the waves. Water drag scales with
        /// how much of the body is under. Called under the scene lock.
        /// </summary>
        private void ApplyWaterBuoyancy(float gravity, float mass)
        {
            m_api.GetActorPose(m_actor, out Vector3 pos, out Quaternion rot);
            float reach = m_size.Length() * 0.5f;
            foreach (PhysXPrim child in m_children)
                reach = Math.Max(reach, child.m_localPos.Length() + child.m_size.Length() * 0.5f);
            if (pos.Z - reach > m_scene.WaterTop)
                return;     // clear of the highest crest

            float under = 0f, total = 0f;
            AddPartBuoyancy(pos, rot, Vector3.Zero, Quaternion.Identity, m_size, gravity, ref under, ref total);
            foreach (PhysXPrim child in m_children)
                AddPartBuoyancy(pos, rot, child.m_localPos, child.m_localRot, child.m_size, gravity, ref under, ref total);
            if (under <= 0f || total <= 0f)
                return;

            float fraction = under / total;
            m_api.GetBodyVelocities(m_actor, out Vector3 linear, out Vector3 angular);
            m_api.AddBodyForce(m_actor, linear * (-WaterLinearDrag * fraction * mass), false);
            m_api.AddBodyAngularAcceleration(m_actor, angular * (-WaterAngularDrag * fraction));
        }

        private void AddPartBuoyancy(Vector3 pos, Quaternion rot, Vector3 localPos, Quaternion localRot, Vector3 size,
            float gravity, ref float under, ref float total)
        {
            Quaternion partRot = rot * localRot;
            // Half the part's height in world Z, from its three axes.
            float halfZ = 0.5f * (Math.Abs((Vector3.UnitX * partRot).Z) * size.X
                + Math.Abs((Vector3.UnitY * partRot).Z) * size.Y
                + Math.Abs((Vector3.UnitZ * partRot).Z) * size.Z);
            float columnVolume = size.X * size.Y * size.Z / 9f;
            total += 9f * columnVolume;

            for (int i = -1; i <= 1; i++)
            {
                for (int j = -1; j <= 1; j++)
                {
                    Vector3 local = localPos + new Vector3(i * size.X / 3f, j * size.Y / 3f, 0f) * localRot;
                    Vector3 world = pos + local * rot;
                    float depth = m_scene.WaterHeightAt(world.X, world.Y) - (world.Z - halfZ);
                    if (depth <= 0f)
                        continue;
                    float fraction = halfZ > 0.001f ? Math.Min(1f, depth / (2f * halfZ)) : 1f;
                    float volume = columnVolume * fraction;
                    under += volume;
                    m_api.AddBodyForceAtLocalPos(m_actor, new Vector3(0f, 0f, -gravity * m_scene.WaterDensity * volume), local);
                }
            }
        }

        /// <summary>
        /// A static, unselected root moved by a script turns kinematic so the
        /// move is a sweep, not a teleport; a kinematic one gets a new target.
        /// Returns true when the move was handled. Called under the scene lock.
        /// </summary>
        private bool MoveKinematic()
        {
            if (m_parent != null || m_isDynamic || m_selected || m_actor == IntPtr.Zero)
                return false;
            if (!m_isKinematic)
            {
                m_wantKinematic = true;
                BuildActor();
                if (!m_isKinematic)
                    return false;
            }
            m_kinematicIdle = 0;
            m_api.SetKinematicTarget(m_actor, m_position, m_orientation);
            return true;
        }

        /// <summary>After each frame: an idle kinematic prim turns static again. Called under the scene lock.</summary>
        internal void KinematicTick(int steps)
        {
            if (!m_isKinematic)
                return;
            m_kinematicIdle += steps;
            if (m_kinematicIdle < KinematicIdleSteps)
                return;
            m_wantKinematic = false;
            BuildActor();
        }

        /// <summary>
        /// ubOde's move-to-target and hover controllers. Both work in velocity:
        /// the wanted velocity is the error over tau, limited to 0.05..50 m/s,
        /// and the force is mass * (wanted - current) / dt with gravity
        /// cancelled. Within 2 cm (1 cm for hover) the body is placed exactly.
        /// Returns false when neither controller is active.
        /// </summary>
        private bool ApplyMotionControl(float dt, float gravity, float mass, ref Vector3 force)
        {
            if (m_usePID && m_pidTau > 0f)
            {
                m_api.GetActorPose(m_actor, out Vector3 pos, out Quaternion rot);
                Vector3 error = m_pidTarget - pos;
                if (error.ApproxZero(0.02f))
                {
                    m_api.SetActorPose(m_actor, m_pidTarget, rot);
                    m_api.SetBodyLinearVelocity(m_actor, Vector3.Zero);
                    force.Z -= mass * gravity;
                    return true;
                }

                m_zeroFlag = false;
                Vector3 wanted = error / m_pidTau;
                float speed = wanted.Length();
                if (speed > 50f)
                    wanted *= 50f / speed;
                else if (speed < 0.05f)
                    wanted *= 0.05f / speed;
                Vector3 velocity = m_api.GetBodyLinearVelocity(m_actor);
                force += (wanted - velocity) * (mass / dt);
                force.Z -= mass * gravity;
                return true;
            }

            if (m_useHoverPID && m_hoverTau != 0f && m_hoverHeight != 0f)
            {
                m_api.GetActorPose(m_actor, out Vector3 pos, out Quaternion rot);
                float ground = m_scene.TerrainHeightAt(pos.X, pos.Y);
                float target;
                switch (m_hoverType)
                {
                    case PIDHoverType.GroundAndWater:
                        target = Math.Max(ground, m_scene.WaterHeightAt(pos.X, pos.Y)) + m_hoverHeight;
                        break;
                    case PIDHoverType.Water:
                        target = m_scene.WaterHeightAt(pos.X, pos.Y) + m_hoverHeight;
                        break;
                    case PIDHoverType.Absolute:
                        target = m_hoverHeight;
                        break;
                    default:
                        target = ground + m_hoverHeight;
                        break;
                }

                force.Z -= mass * gravity;
                if (target <= ground && !m_isVolumeDetect)
                    return true;    // never hover underground: just float

                Vector3 velocity = m_api.GetBodyLinearVelocity(m_actor);
                float error = target - pos.Z;
                if (Math.Abs(error) < 0.01f)
                {
                    m_api.SetActorPose(m_actor, new Vector3(pos.X, pos.Y, target), rot);
                    m_api.SetBodyLinearVelocity(m_actor, new Vector3(velocity.X, velocity.Y, 0f));
                    return true;
                }

                m_zeroFlag = false;
                float wantedZ = error / m_hoverTau;
                if (wantedZ < 0f)
                    wantedZ = Math.Clamp(wantedZ, -50f, -0.1f);
                else
                    wantedZ = Math.Clamp(wantedZ, 0.1f, 50f);
                force.Z += mass * (wantedZ - velocity.Z) / dt;
                return true;
            }

            return false;
        }

        private void WakeIfDynamic()
        {
            if (m_isDynamic && m_actor != IntPtr.Zero)
                m_api.WakeBody(m_actor);
        }

        #region Vehicle body access, for PhysXDynamics (called under the scene lock)

        internal float VehicleMass { get { return TotalMass; } }

        internal void GetVehicleState(out Vector3 position, out Quaternion rotation, out Vector3 linear, out Vector3 angular)
        {
            m_api.GetActorPose(m_actor, out position, out rotation);
            m_api.GetBodyVelocities(m_actor, out linear, out angular);
        }

        internal void AddVehicleAcceleration(Vector3 acceleration)
        {
            m_api.AddBodyAcceleration(m_actor, acceleration);
        }

        internal void AddVehicleAngularAcceleration(Vector3 acceleration)
        {
            m_api.AddBodyAngularAcceleration(m_actor, acceleration);
        }

        internal void AddVehicleForceAtLocalPos(Vector3 force, Vector3 localPos)
        {
            m_api.AddBodyForceAtLocalPos(m_actor, force, localPos);
        }

        internal void WakeForVehicle()
        {
            if (!m_selected)
                WakeIfDynamic();
        }

        #endregion

        /// <summary>
        /// After a simulation step: read the body back and tell the scene
        /// presence when it moved. Called under the scene lock.
        /// </summary>
        internal void UpdateFromBody(float dt)
        {
            if (!m_isDynamic || m_actor == IntPtr.Zero)
                return;

            bool sleeping = m_api.IsBodySleeping(m_actor);
            if (sleeping && m_zeroFlag)
                return;

            m_api.GetActorPose(m_actor, out Vector3 pos, out Quaternion rot);

            // Out of the simulation range: stop the body where it is and let the scene decide.
            if (pos.Z < Constants.MinSimulationHeight || pos.Z > Constants.MaxSimulationHeight)
            {
                pos.Z = Math.Clamp(pos.Z, Constants.MinSimulationHeight, Constants.MaxSimulationHeight);
                m_position = pos;
                m_velocity = Vector3.Zero;
                m_rotationalVelocity = Vector3.Zero;
                m_api.SetBodyLinearVelocity(m_actor, Vector3.Zero);
                m_api.SetBodyAngularVelocity(m_actor, Vector3.Zero);
                m_api.SetActorPose(m_actor, m_position, m_orientation);
                m_zeroFlag = true;
                base.RequestPhysicsterseUpdate();
                base.RaiseOutOfBounds(m_position);
                return;
            }

            bool wasZero = m_zeroFlag;
            if (sleeping)
            {
                m_zeroFlag = true;
            }
            else
            {
                float posError = m_zeroFlag ? PositionErrorStopped : PositionErrorMoving;
                float angError = m_zeroFlag ? AngleErrorStopped : AngleErrorMoving;
                Vector3 dpos = pos - m_position;
                bool moved = Math.Abs(dpos.X) > posError || Math.Abs(dpos.Y) > posError || Math.Abs(dpos.Z) > posError
                    || Math.Abs(rot.X - m_orientation.X) > angError || Math.Abs(rot.Y - m_orientation.Y) > angError
                    || Math.Abs(rot.Z - m_orientation.Z) > angError || Math.Abs(rot.W - m_orientation.W) > angError;
                m_zeroFlag = !moved;
            }

            if (m_zeroFlag)
            {
                m_velocity = Vector3.Zero;
                m_rotationalVelocity = Vector3.Zero;
                m_acceleration = Vector3.Zero;
                if (!wasZero)
                {
                    // One last update so the viewer sees the object settle.
                    m_position = pos;
                    m_orientation = rot;
                    base.RequestPhysicsterseUpdate();
                }
                return;
            }

            m_api.GetBodyVelocities(m_actor, out Vector3 linear, out Vector3 angular);
            m_acceleration = (linear - m_velocity) / dt;
            m_velocity = linear;
            m_rotationalVelocity = angular;
            m_position = pos;
            m_orientation = rot;
            base.RequestPhysicsterseUpdate();
        }

        /// <summary>Drop this prim's own actor and every shape attached to it. Called under the scene lock.</summary>
        private void ReleaseActor()
        {
            if (m_isDynamic)
                m_scene.SetPrimActive(this, false);
            if (m_isKinematic)
            {
                m_scene.SetPrimKinematic(this, false);
                m_isKinematic = false;
            }
            if (m_actor != IntPtr.Zero)
            {
                m_scene.UnregisterActor(m_actor);
                m_api.RemoveActor(m_actor);     // releases the shapes attached to it, children's too
                m_actor = IntPtr.Zero;
                m_shape = IntPtr.Zero;
                foreach (PhysXPrim child in m_children)
                    child.m_shape = IntPtr.Zero;
            }
            else if (m_shape != IntPtr.Zero && m_parent == null)
            {
                m_api.ReleaseShape(m_shape);    // built but never attached
                m_shape = IntPtr.Zero;
            }
            m_isDynamic = false;
        }

        /// <summary>
        /// The prim leaves the scene. A child leaves its root's compound; a
        /// root's children become standalone, unless the whole scene is going
        /// (rebuild false). Called under the scene lock.
        /// </summary>
        internal void Release(bool rebuild = true)
        {
            m_released = true;
            if (m_parent != null)
            {
                PhysXPrim root = m_parent;
                root.m_children.Remove(this);
                m_parent = null;
                m_shape = IntPtr.Zero;          // owned by the root's actor
                if (rebuild)
                    root.BuildActor();
                return;
            }

            List<PhysXPrim> orphans = new List<PhysXPrim>(m_children);
            foreach (PhysXPrim child in orphans)
            {
                child.m_position = child.WorldPosition;
                child.m_orientation = child.WorldRotation;
            }
            ReleaseActor();
            m_children.Clear();
            foreach (PhysXPrim child in orphans)
            {
                child.m_parent = null;
                if (rebuild)
                    child.BuildActor();
            }
        }

        #region PhysicsActor

        public override int PhysicsActorType
        {
            get { return (int)ActorTypes.Prim; }
            set { }
        }

        public override bool Stopped { get { return m_zeroFlag; } }

        public override Vector3 Size
        {
            get { return m_size; }
            set
            {
                if (!value.IsFinite() || value == m_size)
                    return;
                lock (m_scene.SimLock)
                {
                    m_size = value;
                    BuildActor();
                }
            }
        }

        public override PrimitiveBaseShape Shape
        {
            set
            {
                lock (m_scene.SimLock)
                {
                    m_pbs = value;
                    BuildActor();
                }
            }
        }

        public override bool Grabbed { set { } }

        public override bool Selected
        {
            set
            {
                if (value == m_selected)
                    return;
                lock (m_scene.SimLock)
                {
                    m_selected = value;
                    if (value && m_isKinematic)
                        m_wantKinematic = false;
                    if (m_parent == null && (m_isDynamic != WantsDynamic || (value && m_isKinematic)))
                        BuildActor();
                }
            }
        }

        public override void CrossingFailure() { }
        public override void link(PhysicsActor obj)
        {
            if (obj is not PhysXPrim root || root == this)
                return;
            lock (m_scene.SimLock)
            {
                if (root.m_parent != null)
                    root = root.m_parent;
                if (m_parent == root)
                    return;
                if (m_parent != null)
                    DelinkLocked();
                foreach (PhysXPrim child in new List<PhysXPrim>(m_children))
                    child.DelinkLocked();

                ReleaseActor();
                m_velocity = Vector3.Zero;
                m_rotationalVelocity = Vector3.Zero;
                m_zeroFlag = true;

                m_parent = root;
                SetLocalPoseFromWorld(m_position, m_orientation);
                root.m_children.Add(this);
                root.BuildActor();
            }
        }

        public override void delink()
        {
            lock (m_scene.SimLock)
                DelinkLocked();
        }

        private void DelinkLocked()
        {
            if (m_parent == null)
                return;
            PhysXPrim root = m_parent;
            m_position = WorldPosition;
            m_orientation = WorldRotation;
            root.m_children.Remove(this);
            m_parent = null;
            m_shape = IntPtr.Zero;              // released with the root's old actor
            root.BuildActor();
            BuildActor();
        }

        public override PhysicsActor ParentActor
        {
            get { return m_parent ?? (PhysicsActor)this; }
        }
        public override void LockAngularMotion(byte axislocks)
        {
            lock (m_scene.SimLock)
            {
                m_angularLocks = axislocks;
                if (m_isDynamic && m_actor != IntPtr.Zero)
                    m_api.SetAngularLocks(m_actor, m_angularLocks);
            }
        }

        public override void SetMaterial(int material)
        {
            if (material < 0 || material >= s_materialTable.GetLength(0))
                return;
            m_friction = s_materialTable[material, 0];
            m_restitution = s_materialTable[material, 1];
            ApplyMaterial();
        }

        /// <summary>
        /// ubOde scales a vehicle's contact friction by its FrictionFactor:
        /// zero while the linear motor runs, so the vehicle can turn, one
        /// otherwise. PhysX has no per-contact hook in this binding, so the
        /// factor goes onto the linkset's shape materials when it changes.
        /// Called under the scene lock.
        /// </summary>
        private void ApplyFrictionFactor(float factor)
        {
            if (factor == m_frictionFactor)
                return;
            m_frictionFactor = factor;
            if (m_shape != IntPtr.Zero)
                m_api.SetShapeMaterial(m_shape, m_friction * factor, m_restitution);
            foreach (PhysXPrim child in m_children)
            {
                if (child.m_shape != IntPtr.Zero)
                    m_api.SetShapeMaterial(child.m_shape, child.m_friction * factor, child.m_restitution);
            }
        }

        /// <summary>Push the current friction and restitution onto this prim's shape.</summary>
        private void ApplyMaterial()
        {
            lock (m_scene.SimLock)
            {
                if (m_shape != IntPtr.Zero)
                    m_api.SetShapeMaterial(m_shape, m_friction, m_restitution);
                m_frictionFactor = 1f;
            }
        }

        public override Vector3 Position
        {
            get { return WorldPosition; }
            set
            {
                if (!value.IsFinite())
                    return;
                lock (m_scene.SimLock)
                {
                    if (m_parent != null)
                    {
                        // Editing a linked part moves its shape on the root's actor.
                        SetLocalPoseFromWorld(value, WorldRotation);
                        m_position = value;
                        if (m_shape != IntPtr.Zero)
                            m_api.SetShapeLocalPose(m_shape, m_localPos, m_localRot);
                        return;
                    }
                    if (!m_isDynamic && value == m_position)
                        return;         // not a move: never turn a prim kinematic for it
                    m_position = value;
                    if (MoveKinematic())
                        return;
                    if (m_actor != IntPtr.Zero)
                    {
                        m_api.SetActorPose(m_actor, m_position, m_orientation);
                        if (m_isDynamic)
                            m_api.WakeBody(m_actor);
                    }
                }
            }
        }

        private static bool IsFinite(Quaternion q)
        {
            return float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);
        }

        public override Quaternion Orientation
        {
            get { return WorldRotation; }
            set
            {
                if (!IsFinite(value))
                    return;
                lock (m_scene.SimLock)
                {
                    if (m_parent != null)
                    {
                        SetLocalPoseFromWorld(WorldPosition, value);
                        m_orientation = value;
                        if (m_shape != IntPtr.Zero)
                            m_api.SetShapeLocalPose(m_shape, m_localPos, m_localRot);
                        return;
                    }
                    if (!m_isDynamic && value == m_orientation)
                        return;
                    m_orientation = value;
                    if (MoveKinematic())
                        return;
                    if (m_actor != IntPtr.Zero)
                        m_api.SetActorPose(m_actor, m_position, m_orientation);
                }
            }
        }

        public override float Mass
        {
            get { return Math.Max(0.01f, m_density * m_size.X * m_size.Y * m_size.Z); }
        }

        /// <summary>llSetForce: a force applied every step until changed.</summary>
        public override Vector3 Force
        {
            get { return m_constantForce; }
            set
            {
                if (!value.IsFinite())
                    return;
                lock (m_scene.SimLock)
                {
                    m_constantForce = value;
                    if (m_isDynamic && m_actor != IntPtr.Zero)
                        m_api.WakeBody(m_actor);
                }
            }
        }

        public override int VehicleType
        {
            get { return m_vehicle == null ? 0 : (int)m_vehicle.Type; }
            set
            {
                lock (m_scene.SimLock)
                {
                    m_vehicleType = value;
                    if (value == (int)Vehicle.TYPE_NONE)
                    {
                        m_vehicle = null;
                        ApplyFrictionFactor(1f);
                        return;
                    }
                    m_vehicle ??= new PhysXDynamics(this, m_scene);
                    m_vehicle.ProcessTypeChange((Vehicle)value);
                    WakeIfDynamic();
                }
            }
        }

        public override void VehicleFloatParam(int param, float value)
        {
            lock (m_scene.SimLock)
            {
                if (m_vehicle == null)
                    return;
                m_vehicle.ProcessFloatVehicleParam((Vehicle)param, value);
                WakeIfDynamic();
            }
        }

        public override void VehicleVectorParam(int param, Vector3 value)
        {
            lock (m_scene.SimLock)
            {
                if (m_vehicle == null)
                    return;
                m_vehicle.ProcessVectorVehicleParam((Vehicle)param, value);
                WakeIfDynamic();
            }
        }

        public override void VehicleRotationParam(int param, Quaternion rotation)
        {
            lock (m_scene.SimLock)
            {
                if (m_vehicle == null)
                    return;
                m_vehicle.ProcessRotationVehicleParam((Vehicle)param, rotation);
                WakeIfDynamic();
            }
        }

        public override void VehicleFlags(int param, bool remove)
        {
            lock (m_scene.SimLock)
            {
                if (m_vehicle == null)
                    return;
                m_vehicle.ProcessVehicleFlags(param, remove);
                WakeIfDynamic();
            }
        }

        public override void SetVehicle(object vdata)
        {
            lock (m_scene.SimLock)
            {
                m_vehicle ??= new PhysXDynamics(this, m_scene);
                m_vehicle.DoSetVehicle((VehicleData)vdata);
                WakeIfDynamic();
            }
        }

        public override void SetVolumeDetect(int param)
        {
            IsVolumeDtc = param != 0;
        }

        public override bool IsVolumeDtc
        {
            get { return m_isVolumeDetect; }
            set
            {
                if (value == m_isVolumeDetect)
                    return;
                lock (m_scene.SimLock)
                {
                    PhysXApi.ShapeKind before = ShapeKind;
                    m_isVolumeDetect = value;
                    if (m_parent == null)
                        ChangeShapeKind(before);
                }
            }
        }

        public override Vector3 GeometricCenter { get { return m_position; } }
        public override Vector3 CenterOfMass { get { return m_position; } }

        public override Vector3 Velocity
        {
            get { return m_zeroFlag ? Vector3.Zero : m_velocity; }
            set
            {
                if (!value.IsFinite())
                    return;
                lock (m_scene.SimLock)
                {
                    m_velocity = value;
                    if (m_isDynamic && m_actor != IntPtr.Zero)
                    {
                        m_api.SetBodyLinearVelocity(m_actor, value);
                        m_zeroFlag = false;
                    }
                }
            }
        }

        /// <summary>llSetTorque: a torque applied every step until changed.</summary>
        public override Vector3 Torque
        {
            get { return m_constantTorque; }
            set
            {
                if (!value.IsFinite())
                    return;
                lock (m_scene.SimLock)
                {
                    m_constantTorque = value;
                    if (m_isDynamic && m_actor != IntPtr.Zero)
                        m_api.WakeBody(m_actor);
                }
            }
        }

        private float m_collisionScore;

        /// <summary>Contact reports since the estate tools last asked for top colliders.</summary>
        public override float CollisionScore
        {
            get { return m_collisionScore; }
            set { m_collisionScore = value; }
        }

        public override Vector3 Acceleration
        {
            get { return m_acceleration; }
            set { }
        }

        public override bool IsPhysical
        {
            get { return m_isPhysical; }
            set
            {
                if (value == m_isPhysical)
                    return;
                lock (m_scene.SimLock)
                {
                    m_isPhysical = value;
                    if (m_parent == null && m_isDynamic != WantsDynamic)
                        BuildActor();
                }
            }
        }

        public override bool Phantom
        {
            get { return m_isPhantom; }
            set
            {
                if (value == m_isPhantom)
                    return;
                lock (m_scene.SimLock)
                {
                    PhysXApi.ShapeKind before = ShapeKind;
                    m_isPhantom = value;
                    if (m_parent == null)
                        ChangeShapeKind(before);
                }
            }
        }

        public override byte PhysicsShapeType
        {
            get { return m_shapeType; }
            set
            {
                if (value == m_shapeType)
                    return;
                lock (m_scene.SimLock)
                {
                    m_shapeType = value;
                    BuildActor();
                }
            }
        }

        public override bool Flying
        {
            get { return false; }
            set { }
        }

        public override bool SetAlwaysRun
        {
            get { return false; }
            set { }
        }

        public override bool ThrottleUpdates
        {
            get { return false; }
            set { }
        }

        public override bool IsColliding
        {
            get { return false; }
            set { }
        }

        public override bool CollidingGround
        {
            get { return false; }
            set { }
        }

        public override bool CollidingObj
        {
            get { return false; }
            set { }
        }

        public override Vector3 RotationalVelocity
        {
            get { return m_zeroFlag ? Vector3.Zero : m_rotationalVelocity; }
            set
            {
                if (!value.IsFinite())
                    return;
                lock (m_scene.SimLock)
                {
                    m_rotationalVelocity = value;
                    if (m_isDynamic && m_actor != IntPtr.Zero)
                    {
                        m_api.SetBodyAngularVelocity(m_actor, value);
                        m_zeroFlag = false;
                    }
                }
            }
        }

        public override bool Kinematic
        {
            get { return !m_isDynamic; }
            set { }
        }

        public override float Buoyancy
        {
            get { return m_buoyancy; }
            set
            {
                lock (m_scene.SimLock)
                {
                    m_buoyancy = value;
                    if (m_isDynamic && m_actor != IntPtr.Zero)
                        m_api.WakeBody(m_actor);
                }
            }
        }

        public override float Density
        {
            get { return m_density; }
            set
            {
                if (value <= 0f || value == m_density)
                    return;
                lock (m_scene.SimLock)
                {
                    m_density = value;
                    if (m_isDynamic && m_actor != IntPtr.Zero)
                        m_api.SetBodyMass(m_actor, Mass);
                }
            }
        }

        public override float GravModifier
        {
            get { return m_gravModifier; }
            set
            {
                lock (m_scene.SimLock)
                {
                    m_gravModifier = value;
                    if (m_vehicle != null)
                        m_vehicle.GravMod = value;
                    if (m_isDynamic && m_actor != IntPtr.Zero)
                        m_api.WakeBody(m_actor);
                }
            }
        }

        public override float Friction
        {
            get { return m_friction; }
            set
            {
                if (value == m_friction || !float.IsFinite(value))
                    return;
                m_friction = value;
                ApplyMaterial();
            }
        }

        public override float Restitution
        {
            get { return m_restitution; }
            set
            {
                if (value == m_restitution || !float.IsFinite(value))
                    return;
                m_restitution = value;
                ApplyMaterial();
            }
        }

        public override Vector3 PIDTarget
        {
            set
            {
                if (!value.IsFinite())
                    return;
                lock (m_scene.SimLock)
                {
                    m_pidTarget = value;
                    WakeIfDynamic();
                    m_log.DebugFormat("[PHYSX] {0}: move to target {1} from {2}, tau {3}, {4}{5}{6}", Name, value, m_position, m_pidTau,
                        m_isDynamic ? "dynamic" : "not dynamic", m_selected ? ", selected" : "", m_parent != null ? ", linked child" : "");
                }
            }
        }

        public override bool PIDActive
        {
            get { return m_usePID; }
            set
            {
                lock (m_scene.SimLock)
                {
                    m_usePID = value;
                    WakeIfDynamic();
                }
            }
        }

        /// <summary>Time constant in seconds; values under 0.05 s are raised to 0.05 s, as in ubOde.</summary>
        public override float PIDTau
        {
            set
            {
                lock (m_scene.SimLock)
                {
                    m_pidTau = value > 0f ? Math.Max(0.05f, value) : 0f;
                    WakeIfDynamic();
                }
            }
        }

        public override bool PIDHoverActive
        {
            get { return m_useHoverPID; }
            set
            {
                lock (m_scene.SimLock)
                {
                    m_useHoverPID = value;
                    WakeIfDynamic();
                }
            }
        }

        public override float PIDHoverHeight
        {
            set
            {
                lock (m_scene.SimLock)
                {
                    m_hoverHeight = value;
                    if (value == 0f)
                        m_useHoverPID = false;
                    WakeIfDynamic();
                }
            }
        }

        public override PIDHoverType PIDHoverType
        {
            set
            {
                lock (m_scene.SimLock)
                {
                    m_hoverType = value;
                    WakeIfDynamic();
                }
            }
        }

        public override float PIDHoverTau
        {
            set
            {
                lock (m_scene.SimLock)
                {
                    m_hoverTau = value > 0f ? Math.Max(0.05f, value) : 0f;
                    WakeIfDynamic();
                }
            }
        }

        public override Quaternion APIDTarget { set { } }
        public override bool APIDActive { set { } }
        public override float APIDStrength { set { } }
        public override float APIDDamping { set { } }

        /// <summary>pushforce is a continuing force; otherwise the scene means an impulse, as in ubOde.</summary>
        public override void AddForce(Vector3 force, bool pushforce)
        {
            if (!force.IsFinite())
                return;
            lock (m_scene.SimLock)
            {
                if (m_isDynamic && m_actor != IntPtr.Zero)
                {
                    m_api.AddBodyForce(m_actor, force, !pushforce);
                    m_zeroFlag = false;
                }
            }
        }

        /// <summary>
        /// An avatar walking into a dynamic prim pushes it. PhysX character
        /// controllers do not push bodies themselves (that needs a hit-report
        /// callback MagicPhysX cannot provide), so the scene applies the
        /// velocity change a plain collision of the two masses would give,
        /// in the walking direction only. Called under the scene lock.
        /// </summary>
        internal void PushedByAvatar(Vector3 direction, float speed, float avatarMass, float dt)
        {
            if (!m_isDynamic || m_selected || m_actor == IntPtr.Zero)
                return;
            float gap = speed - Vector3.Dot(m_velocity, direction);
            if (gap <= 0f)
                return;
            float change = gap * avatarMass / (avatarMass + TotalMass);
            m_api.AddBodyAcceleration(m_actor, direction * (change / dt));
            m_zeroFlag = false;
        }

        public override void AvatarJump(float forceZ) { }

        public override void AddAngularForce(Vector3 force, bool pushforce)
        {
            if (!force.IsFinite())
                return;
            lock (m_scene.SimLock)
            {
                if (m_isDynamic && m_actor != IntPtr.Zero)
                {
                    m_api.AddBodyTorque(m_actor, force, false);
                    m_zeroFlag = false;
                }
            }
        }

        public override void SetMomentum(Vector3 momentum)
        {
            Velocity = momentum;
        }

        internal bool IsVolumeDetectShape { get { return m_isVolumeDetect; } }

        public override void SubscribeEvents(int ms)
        {
            lock (m_scene.SimLock)
            {
                m_eventSubscription = ms;
                m_eventElapsed = 0;
                m_sentEmptyCollisionsEvent = false;
                m_collisionEvents.Clear();
                m_scene.SetPrimSubscribed(this, ms > 0);
            }
        }

        public override void UnSubscribeEvents()
        {
            lock (m_scene.SimLock)
            {
                m_eventSubscription = 0;
                m_collisionEvents.Clear();
                m_scene.SetPrimSubscribed(this, false);
            }
        }

        public override bool SubscribedEvents()
        {
            return m_eventSubscription > 0;
        }

        public override void AddCollisionEvent(uint collidedWith, ContactPoint contact)
        {
            if (m_eventSubscription > 0)
                m_collisionEvents.AddCollider(collidedWith, contact);
        }

        public override void AddVDTCCollisionEvent(uint collidedWith, ContactPoint contact)
        {
            AddCollisionEvent(collidedWith, contact);
        }

        /// <summary>Called by the scene after the steps of a frame, under the scene lock.</summary>
        internal void SendCollisions(int elapsedMs)
        {
            if (m_eventSubscription <= 0)
                return;
            if (m_eventElapsed < 50000)
                m_eventElapsed += elapsedMs;
            if (m_eventElapsed < m_eventSubscription)
                return;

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

        #endregion
    }
}
