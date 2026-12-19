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
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MagicPhysX;
using OpenMetaverse;
using static MagicPhysX.NativeMethods;

namespace OpenSim.Region.PhysicsModule.PhysX
{
    /// <summary>
    /// The only class that talks to the native PhysX SDK (through the
    /// MagicPhysX C binding). One PxFoundation/PxPhysics exists per process
    /// and is shared by every region; each instance of this class owns one
    /// PxScene. Keeping all native calls here means a different binding
    /// (for example a GPU-capable shim) replaces this file only.
    /// </summary>
    internal unsafe sealed class PhysXApi : IDisposable
    {
        private static readonly object s_sdkLock = new object();
        private static PxFoundation* s_foundation;
        private static PxPhysics* s_physics;
        private static int s_sceneCount;

        private PxDefaultCpuDispatcher* m_dispatcher;
        private PxScene* m_scene;
        private PxMaterial* m_defaultMaterial;

        private PxHeightField* m_terrainHeightField;
        private PxRigidStatic* m_terrainActor;

        /// <summary>The terrain's actor, reported as localID 0 in contacts.</summary>
        public IntPtr TerrainActor { get { return (IntPtr)m_terrainActor; } }

        private PxControllerManager* m_controllerManager;
        private PxControllerFilters m_controllerFilters;
        private PxFilterData* m_controllerFilterData;   // native memory: PxControllerFilters keeps the pointer

        // Scene query categories in PxFilterData.word0. Character sweeps and
        // solid-only queries use SolidMask, so phantoms and volume detects
        // never block an avatar but can still be found by a ray that asks.
        public const uint QuerySolid = 1;
        public const uint QueryPhantom = 2;
        public const uint QueryVolumeDetect = 4;
        public const uint QueryAgent = 8;
        // Simulation filter only: lets the filter shader tell land from prims.
        public const uint CategoryTerrain = 16;

        public enum ShapeKind { Solid, Phantom, VolumeDetect }

        #region Contact and trigger reports

        /// <summary>Contact between two actors during the last fetchResults: actor0, actor1, position, normal, penetration.</summary>
        public delegate void ContactReport(IntPtr actor0, IntPtr actor1, Vector3 position, Vector3 normal, float depth);
        /// <summary>A shape entered (true) or left (false) a trigger.</summary>
        public delegate void TriggerReport(IntPtr triggerActor, IntPtr otherActor, bool entered);

        public ContactReport OnContactReport;
        public TriggerReport OnTriggerReport;

        private GCHandle m_self;
        private PxSimulationEventCallback* m_eventCallback;

        private const ushort PairSolveContact = 1;
        private const ushort PairTouchFound = 4;
        private const ushort PairTouchPersists = 8;
        private const ushort PairTouchLost = 16;
        private const ushort PairContactPoints = 512;
        // MagicPhysX's PxContactPair declares its shape pointers as two bytes,
        // so its later fields sit at the wrong offsets. In the real C++ struct
        // (shapes[2] 0, patches 16, points 24, impulses 32, requiredBufferSize
        // 40, contactCount 44, patchCount 45, contactStreamSize 46, flags 48)
        // the PxPairFlags 'events' field is at byte 50; verified live.
        private const int ContactPairEventsOffset = 50;

        /// <summary>
        /// Runs on a PhysX thread for every new pair, after the default shader
        /// has filled pairFlags. A phantom touches only the land, as a physical
        /// phantom does in ubOde. Contact pairs also ask for touch reports.
        /// </summary>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static PxFilterFlags FilterShader(FilterShaderCallbackInfo* info)
        {
            uint categories = info->filterData0.word0 | info->filterData1.word0;
            if ((categories & QueryPhantom) != 0 && (categories & CategoryTerrain) == 0)
                return PxFilterFlags.Suppress;

            ushort flags = (ushort)*info->pairFlags;
            if ((flags & PairSolveContact) != 0)
                *info->pairFlags = (PxPairFlags)(flags | PairTouchFound | PairTouchPersists | PairTouchLost | PairContactPoints);
            return 0;
        }

        /// <summary>Runs inside fetchResults on the simulation thread.</summary>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void OnContact(void* userData, PxContactPairHeader* header, PxContactPair* pairs, uint nbPairs)
        {
            try
            {
                if (nbPairs == 0 || userData == null)
                    return;
                PhysXApi api = (PhysXApi)GCHandle.FromIntPtr((IntPtr)userData).Target;
                if (api?.OnContactReport == null)
                    return;

                ushort events = *(ushort*)((byte*)pairs + ContactPairEventsOffset);
                if ((events & (PairTouchFound | PairTouchPersists)) == 0)
                    return;             // touch lost: the empty-update cadence reports the end

                IntPtr actor0 = ((IntPtr*)header)[0];
                IntPtr actor1 = ((IntPtr*)header)[1];
                PxContactPairPoint point;
                uint n = PxContactPair_extractContacts(pairs, &point, 1);
                Vector3 pos = n > 0 ? new Vector3(point.position.x, point.position.y, point.position.z) : Vector3.Zero;
                Vector3 normal = n > 0 ? new Vector3(point.normal.x, point.normal.y, point.normal.z) : Vector3.UnitZ;
                float depth = n > 0 ? -point.separation : 0f;
                api.OnContactReport(actor0, actor1, pos, normal, depth);
            }
            catch
            {
                // never let an exception cross into native code
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void OnTrigger(void* userData, PxTriggerPair* pairs, uint count)
        {
            try
            {
                if (userData == null)
                    return;
                PhysXApi api = (PhysXApi)GCHandle.FromIntPtr((IntPtr)userData).Target;
                if (api?.OnTriggerReport == null)
                    return;
                for (uint i = 0; i < count; i++)
                {
                    PxTriggerPair* p = pairs + i;
                    bool entered = ((int)p->status & PairTouchFound) != 0;
                    bool left = ((int)p->status & PairTouchLost) != 0;
                    if (entered || left)
                        api.OnTriggerReport((IntPtr)p->triggerActor, (IntPtr)p->otherActor, entered);
                }
            }
            catch
            {
            }
        }

        #endregion

        // PhysX height fields are Y-up in local space: local X = row, local Y =
        // height, local Z = column. This +90 degree rotation about X maps local
        // Y to world +Z and local Z to world -Y, so with the actor placed at
        // y = sizeY - 1 the mapping is world x = row, world y = (sizeY-1) - column.
        private static readonly PxQuat s_heightFieldRotation = PxQuat_new_3(0.70710678f, 0f, 0f, 0.70710678f);

        public bool IsValid { get { return m_scene != null; } }

        public PhysXApi(Vector3 gravity, uint workerThreads)
        {
            lock (s_sdkLock)
            {
                if (s_sceneCount == 0)
                {
                    s_foundation = physx_create_foundation();
                    s_physics = physx_create_physics(s_foundation);
                    phys_PxInitExtensions(s_physics, null);
                }
                s_sceneCount++;
            }

            PxSceneDesc desc = PxSceneDesc_new(PxPhysics_getTolerancesScale(s_physics));
            desc.gravity = PxVec3_new_3(gravity.X, gravity.Y, gravity.Z);
            m_dispatcher = phys_PxDefaultCpuDispatcherCreate(workerThreads, null,
                PxDefaultCpuDispatcherWaitForWorkMode.WaitForWork, 0);
            desc.cpuDispatcher = (PxCpuDispatcher*)m_dispatcher;
            // PhysX's default shader runs first; ours only adds touch reports to contact pairs.
            enable_custom_filter_shader(&desc, &FilterShader, 1);
            m_scene = PxPhysics_createScene_mut(s_physics, &desc);

            if (m_scene != null)
            {
                m_self = GCHandle.Alloc(this);
                SimulationEventCallbackInfo events = default;
                events.collision_callback = &OnContact;
                events.collision_user_data = (void*)GCHandle.ToIntPtr(m_self);
                events.trigger_callback = &OnTrigger;
                events.trigger_user_data = (void*)GCHandle.ToIntPtr(m_self);
                m_eventCallback = create_simulation_event_callbacks(&events);
                PxScene_setSimulationEventCallback_mut(m_scene, m_eventCallback);
            }

            // static friction, dynamic friction, restitution
            m_defaultMaterial = PxPhysics_createMaterial_mut(s_physics, 0.5f, 0.5f, 0.1f);
        }

        /// <summary>
        /// Replace the terrain with a height field built from an OpenSim
        /// heightmap indexed [y * sizeX + x]. Returns the height scale used.
        /// </summary>
        public float SetTerrain(float[] heightMap, int sizeX, int sizeY)
        {
            RemoveTerrain();

            // S16 samples: pick the coarsest scale that still fits the tallest
            // point, 1 cm for ordinary terrain and never worse than needed for
            // the -100..4000 m range OpenSim allows.
            float maxAbs = 1f;
            for (int i = 0; i < heightMap.Length; i++)
            {
                float a = Math.Abs(heightMap[i]);
                if (a > maxAbs)
                    maxAbs = a;
            }
            float heightScale = Math.Max(0.01f, maxAbs / 32000f);
            float invScale = 1f / heightScale;

            PxHeightFieldSample[] samples = new PxHeightFieldSample[sizeX * sizeY];
            for (int r = 0; r < sizeX; r++)
            {
                for (int c = 0; c < sizeY; c++)
                {
                    int y = sizeY - 1 - c;
                    samples[r * sizeY + c].height = (short)Math.Round(heightMap[y * sizeX + r] * invScale);
                }
            }

            fixed (PxHeightFieldSample* sp = samples)
            {
                PxHeightFieldDesc hfDesc = PxHeightFieldDesc_new();
                hfDesc.nbRows = (uint)sizeX;
                hfDesc.nbColumns = (uint)sizeY;
                hfDesc.format = PxHeightFieldFormat.S16Tm;
                hfDesc.samples.stride = (uint)sizeof(PxHeightFieldSample);
                hfDesc.samples.data = sp;
                m_terrainHeightField = phys_PxCreateHeightField(&hfDesc, PxPhysics_getPhysicsInsertionCallback_mut(s_physics));
            }
            if (m_terrainHeightField == null)
                return 0f;

            PxHeightFieldGeometry geom = PxHeightFieldGeometry_new(m_terrainHeightField, (PxMeshGeometryFlags)0, heightScale, 1f, 1f);
            PxVec3 pos = PxVec3_new_3(0f, sizeY - 1, 0f);
            PxQuat rot = s_heightFieldRotation;
            PxTransform pose = PxTransform_new_5(&pos, &rot);
            m_terrainActor = PxPhysics_createRigidStatic_mut(s_physics, &pose);
            PxShape* terrainShape = PxRigidActorExt_createExclusiveShape_1((PxRigidActor*)m_terrainActor, (PxGeometry*)&geom, m_defaultMaterial,
                PxShapeFlags.SimulationShape | PxShapeFlags.SceneQueryShape);
            if (terrainShape != null)
            {
                SetShapeKind((IntPtr)terrainShape, ShapeKind.Solid);
                PxFilterData sim = PxFilterData_new_2(CategoryTerrain, 0, 0, 0);
                PxShape_setSimulationFilterData_mut(terrainShape, &sim);
            }
            PxScene_addActor_mut(m_scene, (PxActor*)m_terrainActor, null);

            return heightScale;
        }

        #region Shapes

        private IntPtr CreateShape(PxGeometry* geometry)
        {
            PxShape* shape = PxPhysics_createShape_mut(s_physics, geometry, m_defaultMaterial, true,
                PxShapeFlags.SimulationShape | PxShapeFlags.SceneQueryShape);
            return (IntPtr)shape;
        }

        public IntPtr CreateBoxShape(Vector3 size)
        {
            PxBoxGeometry geom = PxBoxGeometry_new(size.X * 0.5f, size.Y * 0.5f, size.Z * 0.5f);
            return CreateShape((PxGeometry*)&geom);
        }

        public IntPtr CreateSphereShape(float radius)
        {
            PxSphereGeometry geom = PxSphereGeometry_new(radius);
            return CreateShape((PxGeometry*)&geom);
        }

        /// <summary>
        /// Cook a triangle mesh from a mesher's pinned float vertices and int
        /// indices (strides in bytes) and wrap it in a shape. The mesh data is
        /// copied by PhysX; the caller may release the source afterwards.
        /// Returns IntPtr.Zero if cooking fails.
        /// </summary>
        public IntPtr CreateTriangleMeshShape(IntPtr vertices, int vertexStride, int vertexCount,
            IntPtr indices, int triStride, int indexCount, out int triangleCount)
        {
            triangleCount = 0;
            PxTriangleMeshDesc desc = PxTriangleMeshDesc_new();
            desc.points.data = (void*)vertices;
            desc.points.stride = (uint)vertexStride;
            desc.points.count = (uint)vertexCount;
            desc.triangles.data = (void*)indices;
            desc.triangles.stride = (uint)triStride;
            desc.triangles.count = (uint)(indexCount / 3);
            if (!PxTriangleMeshDesc_isValid(&desc))
                return IntPtr.Zero;

            PxCookingParams cookParams = PxCookingParams_new(PxPhysics_getTolerancesScale(s_physics));
            PxTriangleMeshCookingResult result;
            PxTriangleMesh* mesh = phys_PxCreateTriangleMesh(&cookParams, &desc,
                PxPhysics_getPhysicsInsertionCallback_mut(s_physics), &result);
            if (mesh == null)
                return IntPtr.Zero;

            triangleCount = (int)PxTriangleMesh_getNbTriangles(mesh);
            PxMeshScale scale = PxMeshScale_new();
            // Double-sided, as Bullet and ODE triangle meshes are. One-sided, an avatar collided only with the
            // front of a triangle, and fell through a mesh ground whose faces were exported pointing down
            // (fly_island1_ground_0, Outworldz Welcome). 2 = PxMeshGeometryFlag::eDOUBLE_SIDED.
            PxTriangleMeshGeometry geom = PxTriangleMeshGeometry_new(mesh, &scale, (PxMeshGeometryFlags)2);
            IntPtr shape = CreateShape((PxGeometry*)&geom);
            // The shape holds its own reference to the mesh.
            PxTriangleMesh_release_mut(mesh);
            return shape;
        }

        /// <summary>
        /// Cook a convex hull from pinned float vertices (stride in bytes) and
        /// wrap it in a shape. Returns IntPtr.Zero if cooking fails.
        /// </summary>
        public IntPtr CreateConvexShape(IntPtr vertices, int vertexStride, int vertexCount, out int hullVertexCount)
        {
            hullVertexCount = 0;
            PxConvexMeshDesc desc = PxConvexMeshDesc_new();
            desc.points.data = (void*)vertices;
            desc.points.stride = (uint)vertexStride;
            desc.points.count = (uint)vertexCount;
            desc.flags = PxConvexFlags.ComputeConvex;

            PxCookingParams cookParams = PxCookingParams_new(PxPhysics_getTolerancesScale(s_physics));
            PxConvexMeshCookingResult result;
            PxConvexMesh* mesh = phys_PxCreateConvexMesh(&cookParams, &desc,
                PxPhysics_getPhysicsInsertionCallback_mut(s_physics), &result);
            if (mesh == null)
                return IntPtr.Zero;

            hullVertexCount = (int)PxConvexMesh_getNbVertices(mesh);
            PxMeshScale scale = PxMeshScale_new();
            PxConvexMeshGeometry geom = PxConvexMeshGeometry_new(mesh, &scale, (PxConvexMeshGeometryFlags)0);
            IntPtr shape = CreateShape((PxGeometry*)&geom);
            PxConvexMesh_release_mut(mesh);
            return shape;
        }

        /// <summary>
        /// Make a shape solid, phantom (touches only the land, found only by
        /// queries that ask for phantoms) or a volume-detect trigger. Works on a
        /// new shape or one already attached; for an attached one call
        /// ResetFiltering afterwards so its pairs are filtered again.
        /// </summary>
        public void SetShapeKind(IntPtr shape, ShapeKind kind)
        {
            PxShape* s = (PxShape*)shape;
            uint category;
            // A shape may not be both a simulation shape and a trigger, so the flag
            // being turned off goes first.
            if (kind == ShapeKind.VolumeDetect)
            {
                PxShape_setFlag_mut(s, PxShapeFlag.SimulationShape, false);
                PxShape_setFlag_mut(s, PxShapeFlag.TriggerShape, true);
                category = QueryVolumeDetect;
            }
            else
            {
                PxShape_setFlag_mut(s, PxShapeFlag.TriggerShape, false);
                PxShape_setFlag_mut(s, PxShapeFlag.SimulationShape, true);
                category = kind == ShapeKind.Phantom
                    ? QueryPhantom          // the filter shader keeps it off everything but land
                    : QuerySolid;
            }
            PxFilterData fd = PxFilterData_new_2(category, 0, 0, 0);
            PxShape_setQueryFilterData_mut(s, &fd);
            PxShape_setSimulationFilterData_mut(s, &fd);
        }

        // PhysX capsules lie along local X; this turns X into world Z.
        private static readonly PxQuat s_capsuleUpright = PxQuat_new_3(0f, -0.70710678f, 0f, 0.70710678f);

        /// <summary>
        /// Actors whose shapes overlap a Z-up capsule (radius, half height of
        /// the cylinder part) centred at center, limited to shapes whose query
        /// category is in categoryMask. Returns the number written to hits.
        /// </summary>
        public int OverlapCapsule(Vector3 center, float radius, float halfHeight, uint categoryMask, IntPtr[] hits)
        {
            PxCapsuleGeometry geom = PxCapsuleGeometry_new(radius, halfHeight);
            PxVec3 p = PxVec3_new_3(center.X, center.Y, center.Z);
            PxQuat q = s_capsuleUpright;
            PxTransform pose = PxTransform_new_5(&p, &q);

            PxQueryFilterData filter = PxQueryFilterData_new();
            filter.data = PxFilterData_new_2(categoryMask, 0, 0, 0);
            filter.flags = PxQueryFlags.Static | PxQueryFlags.Dynamic;

            int max = Math.Min(hits.Length, 32);
            PxOverlapHit* buffer = stackalloc PxOverlapHit[32];
            int count = PxSceneQueryExt_overlapMultiple(m_scene, (PxGeometry*)&geom, &pose, buffer, (uint)max, &filter, null);
            if (count < 0)
                count = max;            // buffer overflow: the first max hits are valid
            for (int i = 0; i < count; i++)
                hits[i] = (IntPtr)buffer[i].actor;
            return count;
        }

        // Materials are shared PhysX objects; one per friction/restitution pair.
        private readonly System.Collections.Generic.Dictionary<(float, float), IntPtr> m_materials =
            new System.Collections.Generic.Dictionary<(float, float), IntPtr>();

        private IntPtr GetMaterial(float friction, float restitution)
        {
            var key = (friction, restitution);
            if (!m_materials.TryGetValue(key, out IntPtr material))
            {
                material = (IntPtr)PxPhysics_createMaterial_mut(s_physics, friction, friction, restitution);
                // ubOde combines friction as sqrt(mu1 * mu2), so a frictionless
                // side always wins; PhysX averages unless told otherwise.
                if (friction == 0f)
                    PxMaterial_setFrictionCombineMode_mut((PxMaterial*)material, PxCombineMode.Min);
                m_materials[key] = material;
            }
            return material;
        }

        public void SetShapeMaterial(IntPtr shape, float friction, float restitution)
        {
            PxMaterial* material = (PxMaterial*)GetMaterial(friction, restitution);
            PxShape_setMaterials_mut((PxShape*)shape, &material, 1);
        }

        /// <summary>Lock rotation about the axes given in OpenSim's RotationAxisLocks bits (0x02 X, 0x04 Y, 0x08 Z).</summary>
        public void SetAngularLocks(IntPtr body, byte locks)
        {
            PxRigidDynamic* b = (PxRigidDynamic*)body;
            PxRigidDynamic_setRigidDynamicLockFlag_mut(b, PxRigidDynamicLockFlag.LockAngularX, (locks & 0x02) != 0);
            PxRigidDynamic_setRigidDynamicLockFlag_mut(b, PxRigidDynamicLockFlag.LockAngularY, (locks & 0x04) != 0);
            PxRigidDynamic_setRigidDynamicLockFlag_mut(b, PxRigidDynamicLockFlag.LockAngularZ, (locks & 0x08) != 0);
        }

        public void ReleaseShape(IntPtr shape)
        {
            if (shape != IntPtr.Zero)
                PxShape_release_mut((PxShape*)shape);
        }

        #endregion

        #region Rigid actors

        private static PxTransform ToTransform(Vector3 position, Quaternion rotation)
        {
            PxVec3 p = PxVec3_new_3(position.X, position.Y, position.Z);
            PxQuat q = PxQuat_new_3(rotation.X, rotation.Y, rotation.Z, rotation.W);
            return PxTransform_new_5(&p, &q);
        }

        /// <summary>Create a static actor with one shape and add it to the scene.</summary>
        public IntPtr CreateStaticActor(Vector3 position, Quaternion rotation, IntPtr shape)
        {
            PxTransform pose = ToTransform(position, rotation);
            PxRigidStatic* actor = PxPhysics_createRigidStatic_mut(s_physics, &pose);
            if (actor == null)
                return IntPtr.Zero;
            AttachShape((IntPtr)actor, shape, Vector3.Zero, Quaternion.Identity);
            PxScene_addActor_mut(m_scene, (PxActor*)actor, null);
            return (IntPtr)actor;
        }

        /// <summary>
        /// Create a dynamic body with one shape (convex, box or sphere; PhysX
        /// forbids triangle meshes on dynamics), set its mass and add it.
        /// </summary>
        public IntPtr CreateDynamicActor(Vector3 position, Quaternion rotation, IntPtr shape, float mass)
        {
            PxTransform pose = ToTransform(position, rotation);
            PxRigidDynamic* actor = PxPhysics_createRigidDynamic_mut(s_physics, &pose);
            if (actor == null)
                return IntPtr.Zero;
            AttachShape((IntPtr)actor, shape, Vector3.Zero, Quaternion.Identity);
            // Trigger shapes count too: a physical volume detect has no others.
            PxRigidBodyExt_setMassAndUpdateInertia_1((PxRigidBody*)actor, mass, null, true);
            PxRigidBody_setMaxDepenetrationVelocity_mut((PxRigidBody*)actor, 5f);
            // A 0.5 m ball dropped from 40 m moves 0.38 m a step when it reaches the land and could pass the
            // height field between two steps (a quarter of 1000 did). Speculative CCD widens the contact
            // search by the body's speed, so it is caught.
            PxRigidBody_setRigidBodyFlag_mut((PxRigidBody*)actor, PxRigidBodyFlag.EnableSpeculativeCcd, true);
            PxScene_addActor_mut(m_scene, (PxActor*)actor, null);
            return (IntPtr)actor;
        }

        /// <summary>
        /// A body moved only by SetKinematicTarget: it pushes dynamics and
        /// carries character controllers, which a teleported static cannot.
        /// The kinematic flag is set before the shape goes on, since triangle
        /// meshes are only allowed on kinematic, not simulated, bodies.
        /// </summary>
        public IntPtr CreateKinematicActor(Vector3 position, Quaternion rotation, IntPtr shape)
        {
            PxTransform pose = ToTransform(position, rotation);
            PxRigidDynamic* actor = PxPhysics_createRigidDynamic_mut(s_physics, &pose);
            if (actor == null)
                return IntPtr.Zero;
            PxRigidBody_setRigidBodyFlag_mut((PxRigidBody*)actor, PxRigidBodyFlag.Kinematic, true);
            AttachShape((IntPtr)actor, shape, Vector3.Zero, Quaternion.Identity);
            PxScene_addActor_mut(m_scene, (PxActor*)actor, null);
            return (IntPtr)actor;
        }

        /// <summary>Where a kinematic body should be at the end of the next step.</summary>
        public void SetKinematicTarget(IntPtr actor, Vector3 position, Quaternion rotation)
        {
            PxTransform pose = ToTransform(position, rotation);
            PxRigidDynamic_setKinematicTarget_mut((PxRigidDynamic*)actor, &pose);
        }

        public void SetActorPose(IntPtr actor, Vector3 position, Quaternion rotation)
        {
            PxTransform pose = ToTransform(position, rotation);
            PxRigidActor_setGlobalPose_mut((PxRigidActor*)actor, &pose, true);
        }

        public void GetActorPose(IntPtr actor, out Vector3 position, out Quaternion rotation)
        {
            PxTransform pose = PxRigidActor_getGlobalPose((PxRigidActor*)actor);
            position = new Vector3(pose.p.x, pose.p.y, pose.p.z);
            rotation = new Quaternion(pose.q.x, pose.q.y, pose.q.z, pose.q.w);
        }

        public void GetBodyVelocities(IntPtr body, out Vector3 linear, out Vector3 angular)
        {
            PxVec3 v = PxRigidBody_getLinearVelocity((PxRigidBody*)body);
            PxVec3 w = PxRigidBody_getAngularVelocity((PxRigidBody*)body);
            linear = new Vector3(v.x, v.y, v.z);
            angular = new Vector3(w.x, w.y, w.z);
        }

        public void SetBodyLinearVelocity(IntPtr body, Vector3 velocity)
        {
            PxVec3 v = PxVec3_new_3(velocity.X, velocity.Y, velocity.Z);
            PxRigidDynamic_setLinearVelocity_mut((PxRigidDynamic*)body, &v, true);
        }

        public void SetBodyAngularVelocity(IntPtr body, Vector3 velocity)
        {
            PxVec3 v = PxVec3_new_3(velocity.X, velocity.Y, velocity.Z);
            PxRigidDynamic_setAngularVelocity_mut((PxRigidDynamic*)body, &v, true);
        }

        public Vector3 GetBodyLinearVelocity(IntPtr body)
        {
            PxVec3 v = PxRigidBody_getLinearVelocity((PxRigidBody*)body);
            return new Vector3(v.x, v.y, v.z);
        }

        public bool IsBodySleeping(IntPtr body)
        {
            return PxRigidDynamic_isSleeping((PxRigidDynamic*)body);
        }

        public void WakeBody(IntPtr body)
        {
            PxRigidDynamic_wakeUp_mut((PxRigidDynamic*)body);
        }

        /// <summary>Apply a force (N) or, with impulse, an instantaneous impulse (N s).</summary>
        public void AddBodyForce(IntPtr body, Vector3 force, bool impulse)
        {
            PxVec3 f = PxVec3_new_3(force.X, force.Y, force.Z);
            PxRigidBody_addForce_mut((PxRigidBody*)body, &f, impulse ? PxForceMode.Impulse : PxForceMode.Force, true);
        }

        public void AddBodyTorque(IntPtr body, Vector3 torque, bool impulse)
        {
            PxVec3 t = PxVec3_new_3(torque.X, torque.Y, torque.Z);
            PxRigidBody_addTorque_mut((PxRigidBody*)body, &t, impulse ? PxForceMode.Impulse : PxForceMode.Force, true);
        }

        /// <summary>A mass-free linear acceleration (m/s^2) for this step.</summary>
        public void AddBodyAcceleration(IntPtr body, Vector3 acceleration)
        {
            PxVec3 a = PxVec3_new_3(acceleration.X, acceleration.Y, acceleration.Z);
            PxRigidBody_addForce_mut((PxRigidBody*)body, &a, PxForceMode.Acceleration, true);
        }

        /// <summary>An inertia-free angular acceleration (rad/s^2, world frame) for this step.</summary>
        public void AddBodyAngularAcceleration(IntPtr body, Vector3 acceleration)
        {
            PxVec3 a = PxVec3_new_3(acceleration.X, acceleration.Y, acceleration.Z);
            PxRigidBody_addTorque_mut((PxRigidBody*)body, &a, PxForceMode.Acceleration, true);
        }

        /// <summary>A world-frame force (N) applied at a point given in the body's frame.</summary>
        public void AddBodyForceAtLocalPos(IntPtr body, Vector3 force, Vector3 localPos)
        {
            PxVec3 f = PxVec3_new_3(force.X, force.Y, force.Z);
            PxVec3 p = PxVec3_new_3(localPos.X, localPos.Y, localPos.Z);
            PxRigidBodyExt_addForceAtLocalPos((PxRigidBody*)body, &f, &p, PxForceMode.Force, true);
        }

        public void SetBodyMass(IntPtr body, float mass)
        {
            PxRigidBodyExt_setMassAndUpdateInertia_1((PxRigidBody*)body, mass, null, true);
        }

        /// <summary>
        /// Attach a freshly created shape at a local pose and hand its creation
        /// reference to the actor, so releasing the actor frees the shape. The
        /// shape pointer stays valid while it is attached.
        /// </summary>
        /// <summary>Run the filter shader again for every pair of an actor whose shapes changed kind.</summary>
        public void ResetFiltering(IntPtr actor)
        {
            PxScene_resetFiltering_mut(m_scene, (PxActor*)actor);
        }

        public void AttachShape(IntPtr actor, IntPtr shape, Vector3 localPosition, Quaternion localRotation)
        {
            if (localPosition != Vector3.Zero || localRotation != Quaternion.Identity)
                SetShapeLocalPose(shape, localPosition, localRotation);
            PxRigidActor_attachShape_mut((PxRigidActor*)actor, (PxShape*)shape);
            PxShape_release_mut((PxShape*)shape);
        }

        public void SetShapeLocalPose(IntPtr shape, Vector3 localPosition, Quaternion localRotation)
        {
            PxTransform pose = ToTransform(localPosition, localRotation);
            PxShape_setLocalPose_mut((PxShape*)shape, &pose);
        }

        /// <summary>Remove the actor from the scene and release it and its exclusive shapes.</summary>
        public void RemoveActor(IntPtr actor)
        {
            if (actor == IntPtr.Zero)
                return;
            PxScene_removeActor_mut(m_scene, (PxActor*)actor, true);
            PxRigidActor_release_mut((PxRigidActor*)actor);
        }

        #endregion

        #region Character controllers

        /// <summary>
        /// Create a Z-up capsule controller centred on position. The capsule's
        /// total height is height + 2 * radius. Returns an opaque handle for
        /// the other character calls, or IntPtr.Zero on failure.
        /// </summary>
        public IntPtr CreateCharacter(Vector3 position, float radius, float height, float stepOffset, float slopeLimit)
        {
            if (m_controllerManager == null)
            {
                m_controllerManager = phys_PxCreateControllerManager(m_scene, false);
                m_controllerFilterData = (PxFilterData*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)sizeof(PxFilterData));
                // Avatars sweep against solid shapes and each other, as in ubOde.
                *m_controllerFilterData = PxFilterData_new_2(QuerySolid | QueryAgent, 0, 0, 0);
                m_controllerFilters = PxControllerFilters_new(m_controllerFilterData, null, null);
            }

            PxCapsuleControllerDesc* desc = PxCapsuleControllerDesc_new_alloc();
            PxCapsuleControllerDesc_setToDefault_mut(desc);

            SetCapsuleSize(desc, radius, height);
            desc->upDirection = PxVec3_new_3(0f, 0f, 1f);
            desc->position = PxExtendedVec3_new_1(position.X, position.Y, position.Z);
            desc->stepOffset = stepOffset;
            desc->slopeLimit = slopeLimit;
            desc->contactOffset = 0.05f;
            desc->material = m_defaultMaterial;

            PxController* controller = null;
            if (PxControllerDesc_isValid((PxControllerDesc*)desc))
                controller = PxControllerManager_createController_mut(m_controllerManager, (PxControllerDesc*)desc);
            PxCapsuleControllerDesc_delete(desc);

            if (controller != null)
            {
                // Tag the capsule so ray casts can find avatars.
                PxRigidActor* actor = (PxRigidActor*)PxController_getActor(controller);
                PxShape* shape;
                if (PxRigidActor_getShapes(actor, &shape, 1, 0) == 1)
                {
                    PxFilterData fd = PxFilterData_new_2(QueryAgent, 0, 0, 0);
                    PxShape_setQueryFilterData_mut(shape, &fd);
                }
            }

            return (IntPtr)controller;
        }

        /// <summary>
        /// Write radius and height into a native PxCapsuleControllerDesc.
        /// MagicPhysX's C# struct follows the MSVC layout, where PxCapsuleControllerDesc's
        /// own fields start after PxControllerDesc's padded size (136). gcc and clang
        /// (Itanium C++ ABI) put them in the base class's tail padding instead, so on
        /// Linux and macOS radius, height and climbingMode sit at 132, 136 and 140.
        /// Writing through the C# fields there leaves the native radius at 0, so
        /// isValid() fails and no controller is created.
        /// </summary>
        private static void SetCapsuleSize(PxCapsuleControllerDesc* desc, float radius, float height)
        {
            if (System.OperatingSystem.IsWindows())
            {
                desc->radius = radius;
                desc->height = height;
                return;
            }

            // Itanium ABI: fields start at the base class's unpadded data size,
            // right after the 4-byte mType at 128 (hidden in structgen_pad4).
            const int offset = 132;
            byte* p = (byte*)desc;
            *(float*)(p + offset) = radius;
            *(float*)(p + offset + 4) = height;
            // climbingMode stays as setToDefault left it (eEASY).
        }

        /// <summary>
        /// Sweep the controller by displacement. Returns the PxControllerCollisionFlags
        /// bits: 1 sides, 2 up, 4 down.
        /// </summary>
        public byte MoveCharacter(IntPtr handle, Vector3 displacement, float dt)
        {
            PxVec3 disp = PxVec3_new_3(displacement.X, displacement.Y, displacement.Z);
            fixed (PxControllerFilters* filters = &m_controllerFilters)
            {
                return (byte)PxController_move_mut((PxController*)handle, &disp, 0.001f, dt, filters, null);
            }
        }

        /// <summary>The highest ledge the controller steps up onto by itself.</summary>
        public void SetCharacterStepOffset(IntPtr handle, float stepOffset)
        {
            PxController_setStepOffset_mut((PxController*)handle, stepOffset);
        }

        /// <summary>The kinematic actor PhysX moves for a controller, as seen in query results.</summary>
        public IntPtr GetCharacterActor(IntPtr handle)
        {
            return (IntPtr)PxController_getActor((PxController*)handle);
        }

        public struct RayHit
        {
            public IntPtr Actor;
            public Vector3 Position;
            public Vector3 Normal;
            public float Distance;
        }

        /// <summary>
        /// Every shape of the given query categories along a ray, nearest
        /// first, up to hits.Length. Returns the number of hits written.
        /// </summary>
        public int Raycast(Vector3 origin, Vector3 direction, float length, uint categoryMask, RayHit[] hits)
        {
            if (length <= 0f || direction.LengthSquared() < 1e-12f)
                return 0;
            direction = Vector3.Normalize(ref direction);
            PxVec3 o = PxVec3_new_3(origin.X, origin.Y, origin.Z);
            PxVec3 dir = PxVec3_new_3(direction.X, direction.Y, direction.Z);
            PxQueryFilterData filter = PxQueryFilterData_new();
            filter.data = PxFilterData_new_2(categoryMask, 0, 0, 0);
            filter.flags = PxQueryFlags.Static | PxQueryFlags.Dynamic | PxQueryFlags.NoBlock;

            const int Max = 64;
            PxRaycastHit* buffer = stackalloc PxRaycastHit[Max];
            bool blockingHit;
            int count = PxSceneQueryExt_raycastMultiple(m_scene, &o, &dir, length,
                PxHitFlags.Position | PxHitFlags.Normal, buffer, Max, &blockingHit, &filter, null, null);
            if (count < 0)
                count = Max;            // overflow: the buffer holds Max valid hits

            // Touching hits are not sorted; order them nearest first.
            Span<int> order = stackalloc int[count];
            for (int i = 0; i < count; i++)
                order[i] = i;
            for (int i = 1; i < count; i++)
            {
                int k = order[i];
                int j = i - 1;
                while (j >= 0 && buffer[order[j]].distance > buffer[k].distance)
                {
                    order[j + 1] = order[j];
                    j--;
                }
                order[j + 1] = k;
            }

            int n = Math.Min(count, hits.Length);
            for (int i = 0; i < n; i++)
            {
                PxRaycastHit* h = buffer + order[i];
                hits[i].Actor = (IntPtr)h->actor;
                hits[i].Position = new Vector3(h->position.x, h->position.y, h->position.z);
                hits[i].Normal = new Vector3(h->normal.x, h->normal.y, h->normal.z);
                hits[i].Distance = h->distance;
            }
            return n;
        }

        public Vector3 GetCharacterPosition(IntPtr handle)
        {
            PxExtendedVec3* p = PxController_getPosition((PxController*)handle);
            return new Vector3((float)p->x, (float)p->y, (float)p->z);
        }

        public void SetCharacterPosition(IntPtr handle, Vector3 position)
        {
            PxExtendedVec3 p = PxExtendedVec3_new_1(position.X, position.Y, position.Z);
            PxController_setPosition_mut((PxController*)handle, &p);
        }

        public void ResizeCharacter(IntPtr handle, float radius, float height)
        {
            PxCapsuleController_setRadius_mut((PxCapsuleController*)handle, radius);
            PxController_resize_mut((PxController*)handle, height);
        }

        public void ReleaseCharacter(IntPtr handle)
        {
            if (handle != IntPtr.Zero)
                PxController_release_mut((PxController*)handle);
        }

        #endregion

        public void RemoveTerrain()
        {
            if (m_terrainActor != null)
            {
                PxScene_removeActor_mut(m_scene, (PxActor*)m_terrainActor, true);
                PxRigidActor_release_mut((PxRigidActor*)m_terrainActor);
                m_terrainActor = null;
            }
            if (m_terrainHeightField != null)
            {
                PxHeightField_release_mut(m_terrainHeightField);
                m_terrainHeightField = null;
            }
        }

        /// <summary>
        /// Advance the scene by one fixed step and block until results are ready.
        /// </summary>
        public void Step(float dt)
        {
            uint error = 0;
            PxScene_simulate_mut(m_scene, dt, null, null, 0, true);
            PxScene_fetchResults_mut(m_scene, true, &error);
        }

        public uint ActorCount
        {
            get
            {
                return PxScene_getNbActors(m_scene,
                    PxActorTypeFlags.RigidStatic | PxActorTypeFlags.RigidDynamic);
            }
        }

        public void Dispose()
        {
            if (m_scene != null)
            {
                // Callers release their controllers first; the manager must go before the scene.
                if (m_controllerManager != null)
                {
                    PxControllerManager_release_mut(m_controllerManager);
                    m_controllerManager = null;
                }
                if (m_controllerFilterData != null)
                {
                    System.Runtime.InteropServices.NativeMemory.Free(m_controllerFilterData);
                    m_controllerFilterData = null;
                }
                RemoveTerrain();
                PxScene_release_mut(m_scene);
                m_scene = null;
            }
            foreach (IntPtr material in m_materials.Values)
                PxRefCounted_release_mut((PxRefCounted*)material);
            m_materials.Clear();
            if (m_eventCallback != null)
            {
                destroy_simulation_event_callbacks(m_eventCallback);
                m_eventCallback = null;
            }
            if (m_self.IsAllocated)
                m_self.Free();
            if (m_defaultMaterial != null)
            {
                PxRefCounted_release_mut((PxRefCounted*)m_defaultMaterial);
                m_defaultMaterial = null;
            }
            if (m_dispatcher != null)
            {
                PxDefaultCpuDispatcher_release_mut(m_dispatcher);
                m_dispatcher = null;
            }

            lock (s_sdkLock)
            {
                s_sceneCount--;
                if (s_sceneCount == 0 && s_physics != null)
                {
                    phys_PxCloseExtensions();
                    PxPhysics_release_mut(s_physics);
                    PxFoundation_release_mut(s_foundation);
                    s_physics = null;
                    s_foundation = null;
                }
            }
        }
    }
}
