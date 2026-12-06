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
    /// Turns a prim's shape into a PhysX shape: a native box or sphere when
    /// the prim is a plain one, otherwise the region mesher's triangle mesh,
    /// or a convex hull PhysX cooks from its vertices. The plain-shape test
    /// is ubOde's.
    /// </summary>
    internal static class PhysXShapes
    {
        private static readonly ILog m_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        // Below this size in every axis a prim is a box; meshing it is not worth it.
        private const float MinSizeToMesh = 0.1f;

        /// <summary>The kind Build reports when it fell back to a box.</summary>
        public const string MeshFailed = "box (mesh failed)";

        /// <summary>
        /// Build the shape. Falls back to a box when meshing fails so an
        /// object is never left without collision. kind is for logging.
        /// </summary>
        public static IntPtr Build(PhysXApi api, IMesher mesher, string name, PrimitiveBaseShape pbs,
            Vector3 size, bool convex, out string kind)
        {
            if (!NeedsMeshing(pbs, size))
            {
                if (IsSphere(pbs))
                {
                    kind = "sphere";
                    return api.CreateSphereShape(size.X * 0.5f);
                }
                kind = "box";
                return api.CreateBoxShape(size);
            }

            IMesh mesh = mesher != null
                ? mesher.CreateMesh(name, pbs, size, (float)LevelOfDetail.High, true, convex, true)
                : null;
            if (mesh != null)
            {
                mesh.getVertexListAsPtrToFloatArray(out IntPtr vertices, out int vertexStride, out int vertexCount);
                mesh.getIndexListAsPtrToIntArray(out IntPtr indices, out int triStride, out int indexCount);
                IntPtr shape = IntPtr.Zero;
                if (vertexCount > 0 && indexCount > 0)
                {
                    if (convex)
                    {
                        shape = api.CreateConvexShape(vertices, vertexStride, vertexCount, out int hullVertices);
                        kind = "convex " + hullVertices + " verts";
                    }
                    else
                    {
                        shape = api.CreateTriangleMeshShape(vertices, vertexStride, vertexCount, indices, triStride, indexCount, out int triangles);
                        kind = "trimesh " + triangles + " tris";
                    }
                }
                else
                    kind = "empty mesh";

                mesher.ReleaseMesh(mesh);
                if (shape != IntPtr.Zero)
                    return shape;
                m_log.WarnFormat("[PHYSX] {0}: {1}, using a box instead", name, kind);
            }

            kind = MeshFailed;
            return api.CreateBoxShape(size);
        }

        private static bool IsSphere(PrimitiveBaseShape pbs)
        {
            return pbs.ProfileShape == ProfileShape.HalfCircle && pbs.PathCurve == (byte)Extrusion.Curve1;
        }

        /// <summary>ubOde's test for a prim that a native box or sphere can represent.</summary>
        private static bool NeedsMeshing(PrimitiveBaseShape pbs, Vector3 size)
        {
            if (size.X <= MinSizeToMesh && size.Y <= MinSizeToMesh && size.Z <= MinSizeToMesh)
                return false;

            if (pbs.SculptEntry)
                return true;

            bool plainBox = pbs.ProfileShape == ProfileShape.Square && pbs.PathCurve == (byte)Extrusion.Straight;
            bool plainSphere = IsSphere(pbs) && size.X == size.Y && size.Y == size.Z;
            if (!plainBox && !plainSphere)
                return true;

            return !(pbs.ProfileBegin == 0 && pbs.ProfileEnd == 0
                && pbs.ProfileHollow == 0
                && pbs.PathTwist == 0 && pbs.PathTwistBegin == 0
                && pbs.PathBegin == 0 && pbs.PathEnd == 0
                && pbs.PathTaperX == 0 && pbs.PathTaperY == 0
                && pbs.PathScaleX == 100 && pbs.PathScaleY == 100
                && pbs.PathShearX == 0 && pbs.PathShearY == 0);
        }
    }
}
