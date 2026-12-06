# Opensimulator_Physx

An NVIDIA **PhysX 5** physics engine for [OpenSimulator](http://opensimulator.org/), built as an add-on module. You don't need to change OpenSim itself.

- **Engine:** PhysX 5.1.3, run on the CPU through the [MagicPhysX](https://github.com/Cysharp/MagicPhysX) .NET binding.
- **Targets:** OpenSim 0.9.3.x on .NET 8.
- **Origin:** written as a normal OpenSim physics module, using the InWorldz/Halcyon `InWorldz.PhysxPhysics` engine (2018, PhysX 3) as a guide. Halcyon's PhysX 3 and C++/CLI wrapper can't run on .NET 8, so the engine code is new and sits on top of MagicPhysX.
- **Load:** a region uses it when its ini says `physics = PhysX`. Every other region keeps its own engine.

## What works

All of these were tested live in a viewer (2026-11-05 to 2026-11-07):

- **Avatars:** walk, fly, land, jump, stairs, push. Avatars can't climb walls.
- **Prims:**
  - every basic shape;
  - mesh and sculpt physics shapes;
  - physical drops;
  - linksets;
  - phantom and volume detect, also on physical objects.
- **Materials:** friction and bounce, so rubber bounces higher than stone.
- **Motion:**
  - vehicles (a port of ubODE's vehicle code);
  - hover;
  - move-to-target;
  - buoyancy;
  - force, torque and axis locks;
  - moving platforms that carry avatars;
  - avatars bumping into objects.
- **Queries:** `llCastRay`.
- **Land and water:** the terrain height field and the water level.
- **Fast objects:** speculative CCD stops small, fast objects from passing through the land.

**Not done yet:** an avatar riding on a moving object (the Halcyon "ride-on" behaviour).

## Install

1. Put this repository in your OpenSim source tree as `addon-modules/PhysX`. Either way works:
   ```
   git submodule add https://github.com/Outworldz/Opensimulator_Physx.git addon-modules/PhysX
   ```
   or copy the folder there. OpenSim's `prebuild.xml` picks up `addon-modules/*/prebuild*.xml` by itself.
2. Run `runprebuild.bat` (or `runprebuild.sh`), then build (`compile.bat` or `dotnet build OpenSim.sln`). This builds `bin/OpenSim.Region.PhysicsModule.PhysX.dll`.
3. Copy everything in `files for bin dir/` into OpenSim's `bin/`:
   - `MagicPhysX.dll`;
   - `runtimes/<platform>/native/libmagicphysx.*`, the native PhysX for win-x64, linux-x64, linux-arm64, osx-x64 and osx-arm64.

   Keep the `runtimes` folder layout as it is, because MagicPhysX looks for its native library at exactly that path.
4. In the region's `OpenSim.ini`:
   ```ini
   [Startup]
       physics = PhysX
       meshing = Meshmerizer        ; ubODEMeshmerizer also works
   ```

## Settings

All settings are optional. Put them in a `[PhysX]` section:

```ini
[PhysX]
    ; Fixed simulation step in seconds. 0.02 matches ubODE's 50 steps a second.
    FixedTimeStep = 0.02

    ; Gravity along Z in m/s^2.
    Gravity = -9.8

    ; CPU worker threads per region, 0 to the CPU count.
    ; 0 steps physics on the region's own thread and is fastest for most regions;
    ; 2 to 4 help a large, busy region.
    WorkerThreads = 0

    ; Sea waves. Off by default: the water is flat, as in every other engine.
    ; When on, llSetHoverHeight over water and vehicle hover (boats) ride the waves,
    ; and a flying avatar at the surface that is not going up or down bobs with them.
    Waves = false
    ; Crest-to-trough height of the biggest wave, metres.
    WaveHeight = 1.0
    ; 0 = long slow ocean swell .. 1 = short choppy sea.
    WaveStyle = 0.2
    ; Compass direction the waves travel to, degrees (0 = north, 90 = east).
    WaveDirection = 90
    ; Use the region environment's water ripple direction instead of WaveDirection,
    ; so the physics waves travel the way the viewer's ripples move. Checked every 30 s.
    WavesFromEnvironment = true
    ; On a waves region, a visitor whose viewer does not draw the waves gets a popup
    ; with a download button, once per visit. A viewer draws them when its name
    ; (as sent at login) contains one of WaveViewerNames.
    WaveViewerWarning = true
    WaveViewerNames = DreamStorm,Water
    WaveViewerUrl = https://github.com/Outworldz/DreamStorm/releases
    WaveViewerMessage = This region uses the DreamStorm viewer to make water. Download it here:

    ; Physical prims float or sink in water by their density (llSetPhysicsMaterial),
    ; Archimedes style, and ride the waves. Off by default: as in other engines,
    ; only vehicles and llSetBuoyancy lift things. Default prims (density 1000)
    ; float low; wood (500) floats half out; stone (2500) sinks.
    FloatByDensity = false
    ; Water density, kg/m^3. Sea water is 1025, fresh water 1000.
    WaterDensity = 1025
```

An out-of-range `WorkerThreads` value is clamped, and the log shows a warning.

Waves are computed from grid-wide position and the clock, so neighbouring
regions with the same settings meet at their border. Viewers still draw flat
water; only the physics moves.

## Speed

This is a benchmark, not a live test.
- **Setup:** 1,000 half-metre balls and cubes per region, dropped from 40 m into a bowl-shaped terrain, on 16 cores.
- **Measure:** milliseconds of physics work per simulated second. Lower is better, and over 1,000 means the region can't keep up.

| Case | PhysX (WorkerThreads 0 / 4) | ubODE | Bullet |
|---|---|---|---|
| 1 region | 84 / 55 | 225 | 279 |
| 4 regions in one OpenSim | 103 / 67 | 965 | 319 |
| 16 regions in one OpenSim | 144 / 123 | 3,282 (fell behind) | 426 |
| 4 regions, each in its own OpenSim | 89 | 230 | 281 |
| 4,000 bodies in 1 region | 424 / 245 | 1,965, 1,788 bodies lost | 1,557 (fell behind) |

With the stock ubode.dll, ubODE uses one lock for the whole process, so regions in one OpenSim take turns stepping physics. PhysX and Bullet regions step side by side. OpenSim's `ubOde/native/` has a patched ubode.dll that lets ubODE regions step side by side too (16 regions: about 280 each).

## Tests

`Tests/PhysXSceneTests.cs` holds 30 NUnit 3 tests, covering:
- scene start-up and settings;
- terrain;
- avatars;
- prims and linksets;
- contacts;
- materials;
- vehicles;
- ray casts;
- platforms;
- fast falling bodies.

The tests are left out of `prebuild.xml`, because many OpenSim trees ship NUnit 2 and comment out their test projects. Run them, and the speed benchmark above, with the NUnit 3 project in `Test_OpenSim_Physics/` (`dotnet test`); its README.md explains both.

## Notes for developers

- **MagicPhysX gotchas:**
  - `PxContactPairHeader` and `PxContactPair` are declared wrong in MagicPhysX: pointer arrays appear as `byte[2]`. The module reads the actors at offset 0 and the events at their real offset.
  - Character-controller hit-report callbacks need a C++ vtable, which MagicPhysX can't provide. Avatar contacts come from a capsule overlap query instead.
  - Callbacks are `[UnmanagedCallersOnly(CallConvs = Cdecl)]`.
- **Avatar ground normal:** it points into the ground, as in ubODE. Otherwise the viewer twists the legs.
- **Simulate():** it returns the fraction of the requested time that was stepped (1.0 = keeping up), not seconds.

## License

BSD 3-Clause; see `LICENSE`.
- [MagicPhysX](https://github.com/Cysharp/MagicPhysX) is MIT-licensed.
- NVIDIA PhysX is BSD 3-Clause.
- OpenSimulator is BSD.
- The design follows InWorldz Halcyon (BSD 3-Clause, © 2015 InWorldz Halcyon Developers).
