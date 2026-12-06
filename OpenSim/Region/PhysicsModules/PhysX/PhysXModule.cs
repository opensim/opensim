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
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using log4net;
using Nini.Config;
using Mono.Addins;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Region.Framework.Interfaces;

namespace OpenSim.Region.PhysicsModule.PhysX
{
    /// <summary>
    /// Region module that selects the NVIDIA PhysX 5 engine when
    /// [Startup] physics = PhysX. Follows the ubOde module pattern.
    /// </summary>
    [Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "PhysXPhysicsScene")]
    class PhysXModule : INonSharedRegionModule
    {
        private static readonly ILog m_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        // The MagicPhysX binding resolves its native library from this path
        // relative to the application base directory. There is no dllmap.
        private const string NativeName = "libmagicphysx";

        private PhysXScene m_scene = null;

        private IConfigSource m_config;
        private bool m_Enabled = false;

        #region INonSharedRegionModule

        public string Name
        {
            get { return "PhysX"; }
        }

        public string Version
        {
            get { return "1.0"; }
        }

        public Type ReplaceableInterface
        {
            get { return null; }
        }

        public void Initialise(IConfigSource source)
        {
            IConfig config = source.Configs["Startup"];
            if (config == null)
                return;

            string physics = config.GetString("physics", string.Empty);
            if (physics != Name)
                return;

            m_config = source;

            // PhysX only needs triangles from the mesher and cooks its own hulls,
            // so either full mesher works.
            string mesher = config.GetString("meshing", string.Empty);
            if (!mesher.Equals("Meshmerizer") && !mesher.Equals("ubODEMeshmerizer"))
            {
                m_log.Error("[PHYSX] Opensim.ini meshing option must be set to \"Meshmerizer\" or \"ubODEMeshmerizer\"");
            }

            string nativePath = GetNativePath();
            if (!File.Exists(nativePath))
            {
                m_log.ErrorFormat("[PHYSX] Native library not found at {0}; PhysX disabled", nativePath);
                return;
            }

            m_log.InfoFormat("[PHYSX] PhysX 5.1.3 via MagicPhysX {0}, native {1}",
                typeof(MagicPhysX.NativeMethods).Assembly.GetName().Version, nativePath);
            m_Enabled = true;
        }

        public void Close()
        {
        }

        public void AddRegion(Scene scene)
        {
            if (!m_Enabled)
                return;

            m_scene = new PhysXScene(scene, m_config, Name, Version);
        }

        public void RemoveRegion(Scene scene)
        {
            if (!m_Enabled)
                return;

            // scene.Dispose() is called later directly by Scene.cs
            // since it is seen as a module interface
            m_scene = null;
        }

        public void RegionLoaded(Scene scene)
        {
            if (!m_Enabled)
                return;

            m_scene?.RegionLoaded();
        }

        #endregion

        /// <summary>
        /// Mirrors the lookup in MagicPhysX's DllImport resolver:
        /// runtimes/{os}-{arch}/native/libmagicphysx.{ext}
        /// </summary>
        private static string GetNativePath()
        {
            string os, ext;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                os = "win";
                ext = ".dll";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                os = "osx";
                ext = ".dylib";
            }
            else
            {
                os = "linux";
                ext = ".so";
            }

            string arch = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => "x64"
            };

            return Path.Combine(AppContext.BaseDirectory, "runtimes", os + "-" + arch, "native", NativeName + ext);
        }
    }
}
