using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FluentAssertions;
using Helion.Audio.Impl;
using Helion.Geometry.Vectors;
using Helion.Layer.Worlds;
using Helion.Maps.Shared;
using Helion.Render.OpenGL.Renderers.Legacy.World.Voxels;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Archives.Locator;
using Helion.Resources.IWad;
using Helion.Resources.Voxels;
using Helion.Tests.Unit.GameAction;
using Helion.Util;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Impl.SinglePlayer;
using Helion.ZScript.Runtime;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

[Collection("GameActions")]
public class CosmogenesisHotspotBenchmarkTests
{
    [Fact(Skip = "Manual performance benchmark - run explicitly when profiling Cosmogenesis MAP05 hotspots", DisplayName = "Profile Cosmogenesis MAP05 densest active-combat hotspots (playsim + voxel CPU/GPU budget)")]
    public void ProfileCosmogenesisMap05CombatHotspots()
    {
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? voxelDoomPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "VoxelDoom_v2.4.pk3"));
        string? doomExpPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Offi_xp_v2.5.1_a.pk3"));
        string? addonPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "DoomXP_Voxels_Addon_v1.1.pk3"));
        string? cosmoPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Cosmogenesis.wad"));
        if (doom2Path == null || voxelDoomPath == null || doomExpPath == null || addonPath == null || cosmoPath == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.Render.Voxels.Set(true);
        config.SlowTick.Enabled.Set(true);
        config.SlowTick.Distance.Set(1500);
        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([voxelDoomPath, doomExpPath, addonPath, cosmoPath], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var map = archives.FindMap("MAP05")!;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault("MAP05");
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(SkillLevel.Medium)!;
        var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, "MAP05", out var outputMap);
        outputMap!.Behavior = map.Behavior;

        var hotspots = new (string Name, double X, double Y, double YawDeg, double WakeRadius)[]
        {
            ("SW_MegaHorde_ZombiesImps", -11300, -12200, 90, 2400),
            ("NW_ImpRevenant_Arena", -11320, 10200, 90, 2200),
            ("NC_ImpDemonCaco_Arena", 0, 12800, 90, 2200),
        };

        VoxelRenderer.ComputeLodDistances(1920, out double lod1Dist, out double farFallbackDist);
        double lod1DistSq = lod1Dist * lod1Dist;
        double farFallbackDistSq = farFallbackDist * farFallbackDist;

        Console.WriteLine($"[Config] SlowTickEnabled={config.SlowTick.Enabled.Value} SlowTickDist={config.SlowTick.Distance.Value} | VoxelLOD1={lod1Dist:F0} FarFallback={farFallbackDist:F0}");

        foreach (var hs in hotspots)
        {
            var profiler = new Profiler();
            using var globalData = new GlobalData();
            using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives,
                profiler, mapDef, skillDef, outputMap, null, null, new DoomRandom(), unitTest: true)!;
            world.Start(null);
            world.Finalize(false);

            var rt = world.ZScriptRuntime!;
            rt.GetCVar("cheello_smoothmonsterrotation")!.SetBool(true);
            rt.GetCVar("cheello_monsterpitchtotarget")!.SetBool(true);

            // Settle initial map spawn (including ZombieFodderSpawner)
            for (int i = 0; i < 80; i++)
                world.Tick();

            // Place invulnerable player in the hotspot
            var sub = world.ToSubsector(hs.X, hs.Y);
            double floorZ = sub.Sector.Floor.Z;
            world.Player.UnlinkFromWorld();
            world.Player.Position = new Vec3D(hs.X, hs.Y, floorZ);
            world.Player.PrevPosition = world.Player.Position;
            world.Player.AngleRadians = hs.YawDeg * ZScriptMath.DegToRad;
            world.Player.Health = 999999;
            world.Player.Flags.SetInvulnerable();
            world.PhysicsManager.LinkToWorld(world.Player);

            // Wake all monsters within WakeRadius into active combat!
            int woken = 0;
            double wakeRadSq = hs.WakeRadius * hs.WakeRadius;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || e.IsPlayer || !e.Flags.IsMonster() || e.IsDead())
                    continue;
                double dx = e.Position.X - hs.X;
                double dy = e.Position.Y - hs.Y;
                if (dx * dx + dy * dy <= wakeRadSq)
                {
                    e.SetTarget(world.Player);
                    e.SetSeeState();
                    e.WakeForTick();
                    woken++;
                }
            }

            // Warmup combat ticks while updating RenderDistanceSquared & LastRenderGametick like LegacyWorldRenderer
            void SimulateVisibilityPass()
            {
                double cosYaw = Math.Cos(world.Player.AngleRadians);
                double sinYaw = Math.Sin(world.Player.AngleRadians);
                int gt = world.Gametick;
                world.LastRenderGametick = gt;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.IsDisposed || e.IsPlayer) continue;
                    double dx = e.Position.X - world.Player.Position.X;
                    double dy = e.Position.Y - world.Player.Position.Y;
                    double distSq = dx * dx + dy * dy;
                    if (distSq > 4608.0 * 4608.0) continue;
                    // Front hemisphere / 110 deg cone like RenderEntity occlude check
                    double dot = dx * cosYaw + dy * sinYaw;
                    if (dot >= -64.0)
                    {
                        e.RenderDistanceSquared = distSq;
                        e.LastRenderGametick = gt;
                    }
                }
            }

            for (int i = 0; i < 20; i++)
            {
                SimulateVisibilityPass();
                world.Tick();
            }

            // Measure 60 active combat ticks with per-phase breakdown
            const int MeasureTicks = 60;
            var tickTimesMs = new double[MeasureTicks];
            double sumEntityMs = 0;
            double sumPostMs = 0;
            double sumTotalMs = 0;

            for (int i = 0; i < MeasureTicks; i++)
            {
                SimulateVisibilityPass();
                profiler.ResetTimers();
                var sw = Stopwatch.StartNew();
                world.Tick();
                sw.Stop();

                double totalMs = sw.Elapsed.TotalMilliseconds;
                tickTimesMs[i] = totalMs;
                sumTotalMs += totalMs;
                sumEntityMs += profiler.World.TickEntity.FrameMilliseconds;

                // Also directly time a standalone TickWorldPost call once every 6 ticks for exact post-tick cost
                if (i % 6 == 0)
                {
                    var swP = Stopwatch.StartNew();
                    rt.TickWorldPost();
                    swP.Stop();
                    sumPostMs += swP.Elapsed.TotalMilliseconds;
                }
            }

            Array.Sort(tickTimesMs);
            double avgTotal = sumTotalMs / MeasureTicks;
            double p95Total = tickTimesMs[(int)(MeasureTicks * 0.95)];
            double avgEntity = sumEntityMs / MeasureTicks;
            double avgPost = sumPostMs / (MeasureTicks / 6);
            double avgOther = Math.Max(0, avgTotal - avgEntity - avgPost);

            // Tally entity breakdown using the live screen-space LOD0/LOD1/LOD2 + crowd-budget + static-cache pipeline
            int aliveCombat = 0, slowTicked = 0, projectiles = 0, corpses = 0, quiescent = 0, activeTokens = 0;
            int visTotal = 0, visLod0 = 0, visLod1 = 0, visLod2 = 0, visFarFallback = 0, visSpriteOnly = 0;
            int visRotating = 0, visInterpolateFlag = 0, visDynamicXform = 0;
            long trisLod0 = 0, trisLod1 = 0, trisLod2 = 0;
            var uniqueMeshesLod0 = new HashSet<int>();
            var uniqueMeshesLod1 = new HashSet<int>();
            var uniqueMeshesLod2 = new HashSet<int>();
            var trisByClass = new Dictionary<string, (int count, long tris, int lod0, int lod1, int lod2)>(StringComparer.OrdinalIgnoreCase);
            var dynamicVoxelList = new List<(Entity ent, VoxelDefinition def, bool allowInterp)>(512);

            double cosV = Math.Cos(world.Player.AngleRadians);
            double sinV = Math.Sin(world.Player.AngleRadians);
            double smoothRotDistSq = world.EffectiveSmoothRotationDistanceSquared;

            // Pass 1: count visible voxels (matches VoxelRenderer's m_prevVisibleVoxelCount)
            int estVisibleVoxels = 0;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || e.IsPlayer) continue;
                double dx = e.Position.X - world.Player.Position.X;
                double dy = e.Position.Y - world.Player.Position.Y;
                double distSq = dx * dx + dy * dy;
                if (distSq > 4608.0 * 4608.0) continue;
                double fwd = dx * cosV + dy * sinV;
                double right = Math.Abs(-dx * sinV + dy * cosV);
                if (fwd < 0 || right > fwd * 1.1) continue;
                var frame = e.FrameState.Frame;
                int sprIdx = e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : frame.SpriteIndex;
                int frmIdx = e.ScriptFrame >= 0 ? e.ScriptFrame : frame.Frame;
                if (archives.Voxels.GetVoxel(sprIdx, frmIdx) != null)
                    estVisibleVoxels++;
            }

            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || e.IsPlayer) continue;
                if (e.Flags.Missile()) projectiles++;
                if (e.Flags.IsMonster())
                {
                    if (e.IsDead()) corpses++;
                    else if (e.Target() != null)
                    {
                        aliveCombat++;
                        if (e.SlowTickMultiplier > 1) slowTicked++;
                    }
                    if (e.HasQuiescentScriptInventory) quiescent++;
                    else if (rt.FindScriptInventory(e, "DxpVoxSmoothToken") != null) activeTokens++;
                }

                // Check visibility in 95-deg forward frustum within 4608 units
                double dx = e.Position.X - world.Player.Position.X;
                double dy = e.Position.Y - world.Player.Position.Y;
                double distSq = dx * dx + dy * dy;
                if (distSq > 4608.0 * 4608.0) continue;
                double fwd = dx * cosV + dy * sinV;
                double right = Math.Abs(-dx * sinV + dy * cosV);
                if (fwd < 0 || right > fwd * 1.1) continue;

                visTotal++;
                var frame = e.FrameState.Frame;
                int sprIdx = e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : frame.SpriteIndex;
                int frmIdx = e.ScriptFrame >= 0 ? e.ScriptFrame : frame.Frame;
                var vdef = archives.Voxels.GetVoxel(sprIdx, frmIdx);
                if (vdef == null)
                {
                    visSpriteOnly++;
                    continue;
                }

                var cachedMesh = vdef.Data.CachedMesh;
                double actorScale = Math.Max(e.Scale.X > 0 ? e.Scale.X : 1.0, e.Scale.Y > 0 ? e.Scale.Y : 1.0) * vdef.Scale;
                double maxExtent = cachedMesh != null
                    ? Math.Max(cachedMesh.BoundsMax.X - cachedMesh.BoundsMin.X,
                        Math.Max(cachedMesh.BoundsMax.Y - cachedMesh.BoundsMin.Y, cachedMesh.BoundsMax.Z - cachedMesh.BoundsMin.Z)) * actorScale
                    : 64.0;
                int lod0Tris = (cachedMesh?.Indices.Length ?? 0) / 3;
                VoxelRenderer.ComputeEffectiveLodDistances(1920, 1.0, actorScale, lod0Tris, estVisibleVoxels,
                    out double effLod1, out double effLod2, out double effFar);

                int spin = e.Flags.Dropped() ? vdef.DroppedSpin : vdef.PlacedSpin;
                bool isFarFallback = distSq > effFar * effFar && maxExtent <= 128.0 &&
                    spin == 0 && (!vdef.UseActorPitch || Math.Abs(e.PitchRadians) < 0.15) && !vdef.UseActorRoll && !vdef.PitchFromMomentum;
                if (isFarFallback)
                {
                    visFarFallback++;
                    continue;
                }

                bool allowInterp = (e.RenderFlags & (int)ZScriptRenderFlags.InterpolateAngles) != 0 && distSq <= smoothRotDistSq;
                if ((e.RenderFlags & (int)ZScriptRenderFlags.InterpolateAngles) != 0) visInterpolateFlag++;
                bool hasAngleDelta = allowInterp && (e.AngleRadians != e.PrevAngleRadians || e.PitchRadians != e.PrevPitchRadians || e.RollRadians != e.PrevRollRadians);
                if (hasAngleDelta) visRotating++;
                bool isDynXform = spin != 0 || vdef.PitchFromMomentum || hasAngleDelta;
                if (isDynXform)
                {
                    visDynamicXform++;
                    dynamicVoxelList.Add((e, vdef, allowInterp));
                }

                byte lodLevel = 0;
                if (distSq > effLod2 * effLod2 && vdef.Data.CachedLod2Mesh != null) lodLevel = 2;
                else if (distSq > effLod1 * effLod1 && vdef.Data.CachedLodMesh != null) lodLevel = 1;

                var mesh = lodLevel == 2 ? vdef.Data.CachedLod2Mesh! : (lodLevel == 1 ? vdef.Data.CachedLodMesh! : cachedMesh);
                long meshTris = (mesh?.Indices.Length ?? 0) / 3;
                if (lodLevel == 2)
                {
                    visLod2++;
                    trisLod2 += meshTris;
                    uniqueMeshesLod2.Add(vdef.VoxelId);
                }
                else if (lodLevel == 1)
                {
                    visLod1++;
                    trisLod1 += meshTris;
                    uniqueMeshesLod1.Add(vdef.VoxelId);
                }
                else
                {
                    visLod0++;
                    trisLod0 += meshTris;
                    uniqueMeshesLod0.Add(vdef.VoxelId);
                }

                string cls = e.Definition.Name;
                var cur = trisByClass.GetValueOrDefault(cls);
                trisByClass[cls] = (cur.count + 1, cur.tris + meshTris, cur.lod0 + (lodLevel == 0 ? 1 : 0), cur.lod1 + (lodLevel == 1 ? 1 : 0), cur.lod2 + (lodLevel == 2 ? 1 : 0));
            }

            // Benchmark CPU VoxelTransform.Compute per-frame cost (only dynamic-orientation voxels run on intermediate 144Hz/240Hz frames!)
            var swXform = Stopwatch.StartNew();
            double checksum = 0;
            const int FrameIters = 20;
            for (int f = 0; f < FrameIters; f++)
            {
                double frac = (f % 10) * 0.1;
                for (int i = 0; i < dynamicVoxelList.Count; i++)
                {
                    var item = dynamicVoxelList[i];
                    var xf = VoxelTransform.Compute(item.ent, item.def, world.Gametick, frac, false, item.allowInterp);
                    checksum += xf.Row0.X;
                }
            }
            swXform.Stop();
            double xformMsPerFrame = swXform.Elapsed.TotalMilliseconds / FrameIters;
            double effSmoothDist = double.IsPositiveInfinity(smoothRotDistSq) ? -1 : Math.Sqrt(smoothRotDistSq);

            Console.WriteLine($"\n==================== HOTSPOT: {hs.Name} ({hs.X:F0},{hs.Y:F0}) ====================");
            Console.WriteLine($"  Woken={woken} | AliveCombat={aliveCombat} (SlowTicked={slowTicked}) | Projectiles={projectiles} | Corpses={corpses}");
            Console.WriteLine($"  ActiveTick={world.EntityManager.ActiveTickCount}/{world.EntityManager.EntityCount} | Wheel={world.EntityManager.TickWheelCount} | IdleLook={world.EntityManager.IdleLookSleepCount} | ActiveTok={activeTokens} | QuiescentTok={quiescent}");
            Console.WriteLine($"  PLAYSIM: Total={avgTotal:F2} ms/tic (P95={p95Total:F2} ms) | TickEntity={avgEntity:F2} ms | TickWorldPost={avgPost:F2} ms | Other={avgOther:F2} ms | SmoothRotBudgetDist={effSmoothDist:F0} (Budget=28.57 ms @ 35Hz)");
            Console.WriteLine($"  RENDER (95deg FOV): Visible={visTotal} | LOD0={visLod0} ({uniqueMeshesLod0.Count}b, {trisLod0:N0} tris) | LOD1={visLod1} ({uniqueMeshesLod1.Count}b, {trisLod1:N0} tris) | LOD2={visLod2} ({uniqueMeshesLod2.Count}b, {trisLod2:N0} tris) | FarFallback={visFarFallback} | SpriteOnly={visSpriteOnly}");
            Console.WriteLine($"  TOTAL VOXEL GPU WORK: {trisLod0 + trisLod1 + trisLod2:N0} tris/frame across {uniqueMeshesLod0.Count + uniqueMeshesLod1.Count + uniqueMeshesLod2.Count} draw calls | InterpFlag={visInterpolateFlag} DynamicXform={visDynamicXform} | VoxelTransformCPU={xformMsPerFrame:F3} ms/frame (chk={checksum:F0})");
            Console.WriteLine("  Top visible voxel classes by GPU triangles:");
            foreach (var kv in trisByClass.OrderByDescending(k => k.Value.tris).Take(8))
            {
                long avgTris = kv.Value.count > 0 ? kv.Value.tris / kv.Value.count : 0;
                Console.WriteLine($"    {kv.Key,-22} count={kv.Value.count,4} (LOD0={kv.Value.lod0,4} LOD1={kv.Value.lod1,4} LOD2={kv.Value.lod2,4}) totalTris={kv.Value.tris,10:N0} avgTris={avgTris,5:N0}");
            }

            avgTotal.Should().BeLessThan(25.0, $"{hs.Name} average playsim tick must stay comfortably inside the 35 Hz (28.57 ms) budget");
            avgPost.Should().BeLessThan(8.0, $"{hs.Name} TickWorldPost smooth-rotation budget must stay low under 5k+ combat monsters");
            (trisLod0 + trisLod1 + trisLod2).Should().BeLessThan(12_000_000, $"{hs.Name} total visible voxel triangles must stay well below unoptimized 22M-33M baseline");
        }
    }

    [Fact(DisplayName = "Profile Project Brutality Cosmogenesis MAP05 savegame10.hsg",
        Skip = "Manual performance benchmark requiring local Cosmogenesis.wad, Project_Brutality-0.4.1.zip, and savegame10.hsg")]
    public void ProfileProjectBrutalityCosmogenesisSave10()
    {
        string savePath = @"C:\Users\Alexander\Saved Games\Helion\savegame10.hsg";
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        string? cosmoPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Cosmogenesis.wad"));
        if (!File.Exists(savePath) || doom2Path == null || pbPath == null || cosmoPath == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.SlowTick.Enabled.Set(true);
        config.SlowTick.Distance.Set(2500);
        config.SlowTick.ChaseMultiplier.Set(4);
        config.SlowTick.LookMultiplier.Set(2);
        config.SlowTick.TracerMultiplier.Set(4);
        config.SlowTick.ChaseFailureSkipCount.Set(4);

        var swLoad = Stopwatch.StartNew();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pbPath, cosmoPath], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
        double archiveLoadMs = swLoad.Elapsed.TotalMilliseconds;

        var saveGame = new Helion.World.Save.SaveGame(Path.GetDirectoryName(savePath)!, Path.GetFileName(savePath));
        var worldModel = saveGame.ReadWorldModel()!;
        double worldModelReadMs = swLoad.Elapsed.TotalMilliseconds - archiveLoadMs;

        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(worldModel.MapName);
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill(Helion.Maps.Shared.SkillLevel.Medium)
            ?? archives.Definitions.MapInfoDefinition.MapInfo.Skills[0];
        var outputMap = SharedModTestCache.GetOrBuildMap(archives, worldModel.MapName);
        using var globalData = new GlobalData();
        var audio = new MockAudioSystem();
        var profiler = new Profiler();

        var swWorld = Stopwatch.StartNew();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives, profiler, mapDef, skillDef, outputMap, null, worldModel, new DoomRandom(12345), unitTest: true)!;
        world.Start(worldModel);
        world.Finalize(true);
        double worldCreateMs = swWorld.Elapsed.TotalMilliseconds;

        var rt = world.ZScriptRuntime!;
        int totalEnt = world.EntityManager.EntityCount;
        int hasTickOverride = 0, hasTickInv = 0, hasDmgInv = 0, hasQuiescent = 0, hasScriptInst = 0;
        int hasTarget = 0, deadEnt = 0, dynLights = world.EntityManager.DynamicLightEntities.Count;
        var tickOverrideClasses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tickInvClasses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var scriptInvTotal = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.Definition.HasScriptTickOverride)
            {
                hasTickOverride++;
                tickOverrideClasses[e.Definition.Name] = tickOverrideClasses.GetValueOrDefault(e.Definition.Name) + 1;
            }
            if (e.TickingScriptInventoryCount > 0) hasTickInv++;
            if (e.DamageScriptInventoryCount > 0) hasDmgInv++;
            if (e.HasQuiescentScriptInventory) hasQuiescent++;
            if (e.ScriptInstance != null) hasScriptInst++;
            if (e.Target() != null) hasTarget++;
            if (e.IsDead()) deadEnt++;
            if (e.ScriptInventory != null)
            {
                scriptInvTotal += e.ScriptInventory.Count;
                for (int i = 0; i < e.ScriptInventory.Count; i++)
                {
                    var inv = e.ScriptInventory[i];
                    if (inv.Class.HasCustomTick || inv.Class.HasCustomDoEffect)
                        tickInvClasses[inv.Class.Name] = tickInvClasses.GetValueOrDefault(inv.Class.Name) + 1;
                }
            }
        }

        Console.WriteLine($"=== LOAD TIMES: Archive={archiveLoadMs:F0}ms WorldModel={worldModelReadMs:F0}ms WorldCreate+ZScriptDeser={worldCreateMs:F0}ms ===");
        Console.WriteLine($"=== COUNTS: Total={totalEnt} ActiveTick={world.EntityManager.ActiveTickCount} Wheel={world.EntityManager.TickWheelCount} IdleLook={world.EntityManager.IdleLookSleepCount} ===");
        Console.WriteLine($"=== SCRIPT: ScriptInst={hasScriptInst} HasTickOverride={hasTickOverride} HasTickInv={hasTickInv} HasDmgInv={hasDmgInv} Quiescent={hasQuiescent} ScriptInvTotal={scriptInvTotal} ===");
        Console.WriteLine($"=== COMBAT/RENDER: HasTarget={hasTarget} Dead={deadEnt} DynamicLightEntities={dynLights} Thinkers={rt.Thinkers.Thinkers.Count} Events={rt.Events.Handlers.Count} ===");
        Console.WriteLine("Top TickOverride classes: " + string.Join(", ", tickOverrideClasses.OrderByDescending(k => k.Value).Take(10).Select(k => $"{k.Key}={k.Value}")));
        Console.WriteLine("Top TickingScriptInv classes: " + string.Join(", ", tickInvClasses.OrderByDescending(k => k.Value).Take(10).Select(k => $"{k.Key}={k.Value}")));

        // Warmup 3 ticks
        for (int i = 0; i < 3; i++) world.Tick();

        // Measure 25 ticks with fine-grained profiler breakdown
        const int MeasureTicks = 25;
        var tickMs = new List<double>(MeasureTicks);
        double sumEntity = 0, sumPlayer = 0;
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);

        for (int i = 0; i < MeasureTicks; i++)
        {
            profiler.ResetTimers();
            var sw = Stopwatch.StartNew();
            world.Tick();
            sw.Stop();
            tickMs.Add(sw.Elapsed.TotalMilliseconds);
            sumEntity += profiler.World.TickEntity.FrameMilliseconds;
            sumPlayer += profiler.World.TickPlayer.FrameMilliseconds;
        }

        long allocAfter = GC.GetTotalAllocatedBytes(true);
        int dg0 = GC.CollectionCount(0) - g0, dg1 = GC.CollectionCount(1) - g1, dg2 = GC.CollectionCount(2) - g2;
        var rawTickMs = tickMs.ToArray();
        tickMs.Sort();
        double avgTotal = tickMs.Average();
        double p50 = tickMs[tickMs.Count / 2];
        double p95 = tickMs[(int)(tickMs.Count * 0.95)];
        double max = tickMs[^1];

        var swPost = Stopwatch.StartNew();
        rt.TickWorldPost();
        swPost.Stop();

        Console.WriteLine($"=== PLAYSIM ({MeasureTicks} ticks): Avg={avgTotal:F2}ms P50={p50:F2}ms P95={p95:F2}ms Max={max:F2}ms (35Hz budget=28.57ms) ===");
        Console.WriteLine($"    PerTickMs: {string.Join(", ", rawTickMs.Select(t => t.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)))}");
        Console.WriteLine($"    TickEntity={sumEntity / MeasureTicks:F2}ms | TickPlayer={sumPlayer / MeasureTicks:F2}ms | StandaloneTickWorldPost={swPost.Elapsed.TotalMilliseconds:F2}ms");
        Console.WriteLine($"    ActiveTickAfter={world.EntityManager.ActiveTickCount}/{world.EntityManager.EntityCount} Wheel={world.EntityManager.TickWheelCount} IdleLook={world.EntityManager.IdleLookSleepCount}");
        Console.WriteLine($"    GC: +Gen0={dg0} +Gen1={dg1} +Gen2={dg2} | Alloc={(allocAfter - allocBefore) / (1024.0 * MeasureTicks):F1} KB/tick");

        // Break down TickEntity into TickEntity script vs TickEntityInventory vs Thinkers vs Events on one sampled pass
        var swScriptTick = new Stopwatch();
        var swInvTick = new Stopwatch();
        var swThinkers = new Stopwatch();
        var swEvents = new Stopwatch();
        int cntScriptTick = 0, cntInvTick = 0;
        long allocScriptTick = 0, allocInvTick = 0;
        var scriptTickAllocByClass = new Dictionary<string, (int cnt, long bytes, double ms)>(StringComparer.OrdinalIgnoreCase);
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer) continue;
            if (e.Definition.HasScriptTickOverride && !e.ScriptTickQuiescent)
            {
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                var t0 = Stopwatch.GetTimestamp();
                swScriptTick.Start();
                rt.TickEntity(e);
                swScriptTick.Stop();
                long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                allocScriptTick += da;
                cntScriptTick++;
                var cur = scriptTickAllocByClass.GetValueOrDefault(e.Definition.Name);
                scriptTickAllocByClass[e.Definition.Name] = (cur.cnt + 1, cur.bytes + da, cur.ms + dm);
            }
            if (e.TickingScriptInventoryCount > 0)
            {
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                swInvTick.Start();
                rt.TickEntityInventory(e);
                swInvTick.Stop();
                allocInvTick += GC.GetAllocatedBytesForCurrentThread() - a0;
                cntInvTick++;
            }
        }
        swThinkers.Start();
        rt.Thinkers.TickAll(rt.Vm);
        swThinkers.Stop();
        swEvents.Start();
        rt.Events.OnWorldTick();
        swEvents.Stop();

        Console.WriteLine($"=== SUB-BREAKDOWN (1 pass): ScriptTick({cntScriptTick})={swScriptTick.Elapsed.TotalMilliseconds:F2}ms ({allocScriptTick / 1024.0:F1}KB) | ScriptInvTick({cntInvTick})={swInvTick.Elapsed.TotalMilliseconds:F2}ms ({allocInvTick / 1024.0:F1}KB) | TickQuiescentEnts={rt.TickQuiescentEntityCount} | Thinkers({rt.Thinkers.Thinkers.Count})={swThinkers.Elapsed.TotalMilliseconds:F2}ms | Events({rt.Events.Handlers.Count})={swEvents.Elapsed.TotalMilliseconds:F2}ms ===");
        foreach (var kv in scriptTickAllocByClass.OrderByDescending(k => k.Value.bytes).Take(8))
            Console.WriteLine($"    ScriptTickClass {kv.Key,-28}: cnt={kv.Value.cnt,4} ms={kv.Value.ms,6:F2} alloc={kv.Value.bytes / 1024.0,6:F1}KB");

        // Probe first impure reason on top non-quiescent monster classes by count
        var nonQuiescentCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sampleByClass = new Dictionary<string, Helion.World.Entities.Entity>(StringComparer.OrdinalIgnoreCase);
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer) continue;
            if (e.Definition.HasScriptTickOverride && !e.ScriptTickQuiescent)
            {
                nonQuiescentCounts[e.Definition.Name] = nonQuiescentCounts.GetValueOrDefault(e.Definition.Name) + 1;
                sampleByClass.TryAdd(e.Definition.Name, e);
            }
        }
        if (nonQuiescentCounts.Count > 0)
        {
            Console.WriteLine("=== TOP NON-QUIESCENT SCRIPT TICK CLASSES ===");
            foreach (var kv in nonQuiescentCounts.OrderByDescending(k => k.Value).Take(10))
            {
                var e = sampleByClass[kv.Key];
                rt.Vm.TraceCaptureReason = true;
                rt.Vm.TraceImpureReason = null;
                rt.TickEntity(e);
                rt.Vm.TraceCaptureReason = false;
                Console.WriteLine($"  {kv.Key,-32} count={kv.Value,5} : Quiesced={e.ScriptTickQuiescent} SuperCalls={rt.Vm.TraceSuperTickCalls} Reason={rt.Vm.TraceImpureReason ?? "none"}");
            }
        }

        // Inspect why IdleLook == 0 on top monster classes
        var idleSamples = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int lightsWithin2048 = 0, lightsActuallyEmitting = 0;
        var pPos = world.Player.Position;
        var gldefs = archives.Definitions.GldefsDefinition;
        foreach (var le in world.EntityManager.DynamicLightEntities)
        {
            if (le.IsDisposed) continue;
            double dx = le.Position.X - pPos.X, dy = le.Position.Y - pPos.Y, dz = le.Position.Z - pPos.Z;
            if (dx * dx + dy * dy + dz * dz <= 2048.0 * 2048.0)
            {
                lightsWithin2048++;
                if (!string.IsNullOrEmpty(le.FrameState.Frame.Properties.Light) ||
                    (le.AttachedLights != null && le.AttachedLights.Count > 0))
                    lightsActuallyEmitting++;
            }
        }
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || !e.Flags.IsMonster() || idleSamples.Count >= 12) continue;
            if (idleSamples.ContainsKey(e.Definition.Name)) continue;
            var fr = e.FrameState.Frame;
            idleSamples[e.Definition.Name] = $"ValidSingle={e.Definition.ValidForSingleFrameIdleLook} Fast={fr.FastAction} Act={fr.ActionFunction?.Method.Name ?? "null"} ScriptAct={fr.ScriptAction != null} Ticks={fr.Ticks} CurTick={e.FrameState.CurrentTick} NextSame={ReferenceEquals(fr.NextFrame, fr)} ActorInv={e.ActorInventory?.Count ?? 0} HasTickOv={e.Definition.HasScriptTickOverride} TickInv={e.TickingScriptInventoryCount}";
        }
        // Count monsters due to tick right now across all frames (by SlowTickLook vs non-SlowTickLook)
        int dueLook = 0, dueNonLook = 0;
        var dueClasses = new Dictionary<string, (int count, int minTicks, bool isSlowLook, bool scriptAct)>(StringComparer.OrdinalIgnoreCase);
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || !e.Flags.IsMonster()) continue;
            var f = e.FrameState.Frame;
            if (f.IsSlowTickLook) dueLook++;
            else dueNonLook++;
            if (!dueClasses.TryGetValue(e.Definition.Name, out var info))
                dueClasses[e.Definition.Name] = (1, f.Ticks, f.IsSlowTickLook, f.ScriptAction != null);
            else
                dueClasses[e.Definition.Name] = (info.count + 1, Math.Min(info.minTicks, f.Ticks), info.isSlowLook && f.IsSlowTickLook, info.scriptAct || f.ScriptAction != null);
        }
        Console.WriteLine($"=== MONSTER IDLE FRAMES: IsSlowTickLook={dueLook} NonSlowTickLook={dueNonLook} ===");
        foreach (var kv in dueClasses.OrderByDescending(k => k.Value.count).Take(12))
            Console.WriteLine($"    IdleFrame {kv.Key,-28}: cnt={kv.Value.count,5} minTicks={kv.Value.minTicks,2} slowLook={kv.Value.isSlowLook} scriptAct={kv.Value.scriptAct}");
        Console.WriteLine("=== SAMPLE IDLE MONSTERS ===");
        foreach (var kv in idleSamples)
            Console.WriteLine($"  {kv.Key,-28}: {kv.Value}");

        // Measure spatial GetDynamicPointLights cost across 200 frames
        var cam = new Helion.Render.OpenGL.Shared.OldCamera(
            new Vec3F((float)pPos.X, (float)pPos.Y, (float)(pPos.Z + world.Player.ViewZ)),
            new Vec3F((float)pPos.X, (float)pPos.Y, (float)(pPos.Z + world.Player.ViewZ)),
            0f, 0f);
        var swLights = Stopwatch.StartNew();
        int dynLightCount = 0;
        for (int k = 0; k < 200; k++)
            dynLightCount = Helion.Render.Renderer.GetDynamicPointLights(world.Player, cam).Count;
        swLights.Stop();
        Console.WriteLine($"=== DYN LIGHTS (200 frames, Total={world.EntityManager.DynamicLightEntities.Count}): {swLights.Elapsed.TotalMilliseconds / 200.0:F4} ms/frame (active={dynLightCount}) ===");

        // Warmup 1 HUD frame to populate one-time texture info caches, then measure 20 steady-state frames
        var dummyDrawer = new NoopScreenDrawer();
        var viewPos = new ZScriptVec3(pPos.X, pPos.Y, pPos.Z + world.Player.ViewZ);
        rt.RenderOverlay(dummyDrawer, viewPos, 0, 0, 0, 1.0, world.Player, 1);
        var swHud = Stopwatch.StartNew();
        long hudAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 20; k++)
            rt.RenderOverlay(dummyDrawer, viewPos, 0, 0, 0, 1.0, world.Player, 1);
        long hudAlloc = GC.GetAllocatedBytesForCurrentThread() - hudAlloc0;
        swHud.Stop();
        Console.WriteLine($"=== HUD RenderOverlay (20 steady frames): {swHud.Elapsed.TotalMilliseconds / 20.0:F3} ms/frame ({hudAlloc / (1024.0 * 20.0):F1} KB/frame) ===");

        rt.Vm.UiContext = dummyDrawer;
        try
        {
            var swEv = Stopwatch.StartNew();
            long evA0 = GC.GetAllocatedBytesForCurrentThread();
            for (int k = 0; k < 20; k++)
                rt.Events.OnRenderOverlay(viewPos, 0, 0, 0, 1.0, world.Player);
            long evA = GC.GetAllocatedBytesForCurrentThread() - evA0;
            swEv.Stop();
            Console.WriteLine($"    HUD Split: Events.OnRenderOverlay={swEv.Elapsed.TotalMilliseconds / 20.0:F3}ms ({evA / (1024.0 * 20.0):F1}KB/frame)");
            foreach (var h in rt.Events.Handlers)
            {
                var m = h.Class.FindMethod("RenderOverlay");
                if (m == null || m.NativeImpl != null) continue;
                var evObj = rt.Program.FindClass("RenderEvent")?.CreateInstance(0);
                var swH = Stopwatch.StartNew();
                long ha0 = GC.GetAllocatedBytesForCurrentThread();
                if (evObj != null)
                {
                    for (int k = 0; k < 10; k++)
                        rt.Vm.InvokeMethod(m, h, [ZScriptValue.FromRef(evObj)]);
                }
                long ha = GC.GetAllocatedBytesForCurrentThread() - ha0;
                swH.Stop();
                if (ha > 1024 || swH.Elapsed.TotalMilliseconds > 1.0)
                    Console.WriteLine($"      RenderOverlay {h.Class.Name}: {swH.Elapsed.TotalMilliseconds / 10.0:F3}ms ({ha / (1024.0 * 10.0):F1}KB/frame)");
            }
        }
        finally { rt.Vm.UiContext = null; }

        foreach (var h in rt.Events.Handlers)
        {
            var m = h.Class.FindMethod("WorldTick");
            if (m == null) continue;
            var swH = Stopwatch.StartNew();
            for (int k = 0; k < 3; k++) rt.Vm.InvokeMethod(m, h, ReadOnlySpan<ZScriptValue>.Empty);
            swH.Stop();
            Console.WriteLine($"    EventHandler {h.Class.Name}.WorldTick: {swH.Elapsed.TotalMilliseconds / 3.0:F3} ms/tic");
        }
    }

    private sealed class NoopScreenDrawer : Helion.ZScript.Bindings.IZScriptScreenDrawer
    {
        public int Width => 1920;
        public int Height => 1080;
        public void Dim(uint argbColor, float alpha, int x, int y, int width, int height) { }
        public void DrawLine(int x0, int y0, int x1, int y1, uint color, int alpha = 255) { }
        public void DrawText(string fontName, int translationColor, double x, double y, string text) { }
        public void DrawText(string fontName, int translationColor, double x, double y, string text, in Helion.ZScript.Bindings.ZScriptDrawOptions options) { }
        public void DrawTexture(int textureIndex, double x, double y) { }
        public void DrawTexture(int textureIndex, double x, double y, in Helion.ZScript.Bindings.ZScriptDrawOptions options) { }
        public void DrawShape(int textureIndex, ZScriptShape2D shape, in Helion.ZScript.Bindings.ZScriptDrawOptions options) { }
    }

    [Fact(Skip = "Manual performance benchmark requiring local Cosmogenesis.wad, Project_Brutality-0.4.1.zip, and quicksave28.hsg",
          DisplayName = "Profile Project Brutality Cosmogenesis MAP05 intense battles (quicksave28 + SW MegaHorde)")]
    public void ProfileProjectBrutalityBattleHotspots()
    {
        string savePath = @"C:\Users\Alexander\Saved Games\Helion\quicksave28.hsg";
        if (!File.Exists(savePath))
            savePath = @"C:\Users\Alexander\Saved Games\Helion\savegame10.hsg";
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        string? cosmoPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Cosmogenesis.wad"));
        if (!File.Exists(savePath) || doom2Path == null || pbPath == null || cosmoPath == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.SlowTick.Enabled.Set(true);
        config.SlowTick.Distance.Set(2500);
        config.SlowTick.ChaseMultiplier.Set(4);
        config.SlowTick.LookMultiplier.Set(2);
        config.SlowTick.TracerMultiplier.Set(4);
        config.SlowTick.ChaseFailureSkipCount.Set(4);

        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pbPath, cosmoPath], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();

        var saveGame = new Helion.World.Save.SaveGame(Path.GetDirectoryName(savePath)!, Path.GetFileName(savePath));
        var worldModel = saveGame.ReadWorldModel()!;
        var mapName = worldModel.MapName;
        var mapDef = archives.Definitions.MapInfoDefinition.MapInfo.GetMapInfoOrDefault(mapName);
        var skillDef = archives.Definitions.MapInfoDefinition.MapInfo.GetSkill((SkillLevel)worldModel.Skill)!;
        var map = archives.FindMap(mapName)!;
        var zdbsp = new Helion.Maps.Bsp.Zdbsp.Zdbsp();
        zdbsp.RunZdbsp(map.ArchivePath, mapName, out var outputMap);
        outputMap!.Behavior = map.Behavior;

        var profiler = new Profiler();
        using var globalData = new GlobalData();
        using var world = WorldLayer.CreateWorldGeometry(globalData, config, audio, archives,
            profiler, mapDef, skillDef, outputMap, null, worldModel, new DoomRandom(), unitTest: true)!;
        world.Start(worldModel);
        world.Finalize(true);
        var rt = world.ZScriptRuntime!;

        void SimulateVisibilityPass()
        {
            double cosYaw = Math.Cos(world.Player.AngleRadians);
            double sinYaw = Math.Sin(world.Player.AngleRadians);
            int gt = world.Gametick;
            world.LastRenderGametick = gt;
            var pPos = world.Player.Position;
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || e.IsPlayer) continue;
                double dx = e.Position.X - pPos.X;
                double dy = e.Position.Y - pPos.Y;
                double distSq = dx * dx + dy * dy;
                if (distSq > 4608.0 * 4608.0) continue;
                double dot = dx * cosYaw + dy * sinYaw;
                if (dot >= -64.0)
                {
                    e.RenderDistanceSquared = distSq;
                    e.LastRenderGametick = gt;
                }
            }
        }

        void ReportScenario(string label, int warmupTicks, int measureTicks)
        {
            for (int i = 0; i < warmupTicks; i++)
            {
                SimulateVisibilityPass();
                world.Tick();
            }

            var tickMs = new List<double>(measureTicks);
            double sumEntity = 0, sumPlayer = 0;
            long allocBefore = GC.GetTotalAllocatedBytes(true);
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);

            for (int i = 0; i < measureTicks; i++)
            {
                SimulateVisibilityPass();
                profiler.ResetTimers();
                var sw = Stopwatch.StartNew();
                world.Tick();
                sw.Stop();
                tickMs.Add(sw.Elapsed.TotalMilliseconds);
                sumEntity += profiler.World.TickEntity.FrameMilliseconds;
                sumPlayer += profiler.World.TickPlayer.FrameMilliseconds;
            }

            long allocAfter = GC.GetTotalAllocatedBytes(true);
            int dg0 = GC.CollectionCount(0) - g0, dg1 = GC.CollectionCount(1) - g1, dg2 = GC.CollectionCount(2) - g2;
            var raw = tickMs.ToArray();
            tickMs.Sort();

            int awakeMonsters = 0, missiles = 0, corpses = 0, activeScriptTick = 0, activeInvTick = 0, nonMonstersActive = 0;
            var activeClasses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var awakeClasses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || e.IsPlayer) continue;
                if (e.Flags.Missile()) missiles++;
                if (e.IsDead()) corpses++;
                if (e.Flags.IsMonster() && !e.IsDead() && e.Target() != null)
                {
                    awakeMonsters++;
                    awakeClasses[e.Definition.Name] = awakeClasses.GetValueOrDefault(e.Definition.Name) + 1;
                }
                if (e.IsTickActive)
                {
                    activeClasses[e.Definition.Name] = activeClasses.GetValueOrDefault(e.Definition.Name) + 1;
                    if (!e.Flags.IsMonster()) nonMonstersActive++;
                }
                if (e.Definition.HasScriptTickOverride && !e.ScriptTickQuiescent) activeScriptTick++;
                if (e.TickingScriptInventoryCount > 0) activeInvTick++;
            }

            Console.WriteLine($"\n==================== SCENARIO: {label} ====================");
            Console.WriteLine($"  PlayerPos=({world.Player.Position.X:F0},{world.Player.Position.Y:F0},{world.Player.Position.Z:F0}) Total={world.EntityManager.EntityCount} Active={world.EntityManager.ActiveTickCount} Wheel={world.EntityManager.TickWheelCount} AwakeMonsters={awakeMonsters} Missiles={missiles} Corpses={corpses} ActiveNonMonsters={nonMonstersActive}");
            Console.WriteLine($"  ScriptTickActive={activeScriptTick} InvTickActive={activeInvTick} Quiescent={rt.TickQuiescentEntityCount} DynLights={world.EntityManager.DynamicLightEntities.Count} Decals={world.Decals?.Count ?? 0} Thinkers={rt.Thinkers.Thinkers.Count}");
            Console.WriteLine($"  PLAYSIM ({measureTicks}t): Avg={tickMs.Average():F2}ms P50={tickMs[tickMs.Count / 2]:F2}ms P95={tickMs[(int)(tickMs.Count * 0.95)]:F2}ms Max={tickMs[^1]:F2}ms (35Hz=28.57ms)");
            Console.WriteLine($"  PerTickMs: {string.Join(", ", raw.Select(t => t.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)))}");
            Console.WriteLine($"  TickEntity={sumEntity / measureTicks:F2}ms | TickPlayer={sumPlayer / measureTicks:F2}ms | GC: +G0={dg0} +G1={dg1} +G2={dg2} | Alloc={(allocAfter - allocBefore) / (1024.0 * measureTicks):F1} KB/tick");
            Console.WriteLine("  Top Active classes: " + string.Join(", ", activeClasses.OrderByDescending(k => k.Value).Take(10).Select(k => $"{k.Key}={k.Value}")));
            if (awakeClasses.Count > 0)
                Console.WriteLine("  Top Awake classes: " + string.Join(", ", awakeClasses.OrderByDescending(k => k.Value).Take(10).Select(k => $"{k.Key}={k.Value}")));

            // Fine-grained 1-pass breakdown of active entities: ScriptTick vs ScriptInvTick vs Physics vs Events/Thinkers vs DynLights
            var swScript = new Stopwatch();
            var swInv = new Stopwatch();
            var swPhys = new Stopwatch();
            var swFrame = new Stopwatch();
            long aScript = 0, aInv = 0, aPhys = 0, aFrame = 0;
            int cScript = 0, cInv = 0, cPhys = 0, cFrame = 0;
            var scriptByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
            var invByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
            var frameByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);

            var activeSnapshot = new List<Entity>(world.EntityManager.ActiveTickCount + 64);
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
                if (!e.IsDisposed && !e.IsPlayer && e.IsTickActive) activeSnapshot.Add(e);

            for (int i = 0; i < activeSnapshot.Count; i++)
            {
                var e = activeSnapshot[i];
                if (e.IsDisposed || e.Definition == null) continue;
                string defName = e.Definition.Name;
                if (e.Definition.HasScriptTickOverride && !e.ScriptTickQuiescent)
                {
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    long t0 = Stopwatch.GetTimestamp();
                    swScript.Start();
                    rt.TickEntity(e);
                    swScript.Stop();
                    long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                    double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    aScript += da; cScript++;
                    var cur = scriptByClass.GetValueOrDefault(defName);
                    scriptByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                }
                else
                {
                    if (!e.CanSkipStationaryPhysics())
                    {
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        swPhys.Start();
                        world.PhysicsManager.Move(e);
                        swPhys.Stop();
                        aPhys += GC.GetAllocatedBytesForCurrentThread() - a0; cPhys++;
                    }
                    if (!e.IsDisposed)
                    {
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        swFrame.Start();
                        e.FrameState.TickEntity(e);
                        swFrame.Stop();
                        long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                        double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        aFrame += da; cFrame++;
                        var cur = frameByClass.GetValueOrDefault(defName);
                        frameByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                    }
                }
                if (!e.IsDisposed && e.TickingScriptInventoryCount > 0)
                {
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    long t0 = Stopwatch.GetTimestamp();
                    swInv.Start();
                    rt.TickEntityInventory(e);
                    swInv.Stop();
                    long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                    double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    aInv += da; cInv++;
                    var cur = invByClass.GetValueOrDefault(defName);
                    invByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                }
            }

            var swEv = Stopwatch.StartNew();
            rt.Events.OnWorldTick();
            swEv.Stop();
            var swTh = Stopwatch.StartNew();
            rt.Thinkers.TickAll(rt.Vm);
            swTh.Stop();
            var cam = new Helion.Render.OpenGL.Shared.OldCamera(
                new Vec3F((float)world.Player.Position.X, (float)world.Player.Position.Y, (float)(world.Player.Position.Z + world.Player.ViewZ)),
                new Vec3F((float)world.Player.Position.X, (float)world.Player.Position.Y, (float)(world.Player.Position.Z + world.Player.ViewZ)),
                0f, 0f);
            var swLights = Stopwatch.StartNew();
            int activeLights = 0;
            for (int k = 0; k < 50; k++)
                activeLights = Helion.Render.Renderer.GetDynamicPointLights(world.Player, cam).Count;
            swLights.Stop();

            Console.WriteLine($"  1-PASS ACTIVE BREAKDOWN: ScriptTick({cScript})={swScript.Elapsed.TotalMilliseconds:F2}ms ({aScript / 1024.0:F1}KB) | ScriptInv({cInv})={swInv.Elapsed.TotalMilliseconds:F2}ms ({aInv / 1024.0:F1}KB) | NonScriptPhys({cPhys})={swPhys.Elapsed.TotalMilliseconds:F2}ms ({aPhys / 1024.0:F1}KB) | NonScriptFrame({cFrame})={swFrame.Elapsed.TotalMilliseconds:F2}ms ({aFrame / 1024.0:F1}KB) | Events={swEv.Elapsed.TotalMilliseconds:F2}ms | Thinkers={swTh.Elapsed.TotalMilliseconds:F2}ms | DynLights={swLights.Elapsed.TotalMilliseconds / 50.0:F3}ms (n={activeLights})");
            Console.WriteLine("  Top ScriptTick by ms:");
            foreach (var kv in scriptByClass.OrderByDescending(k => k.Value.ms).Take(8))
                Console.WriteLine($"    {kv.Key,-28}: cnt={kv.Value.cnt,4} ms={kv.Value.ms,6:F2} alloc={kv.Value.bytes / 1024.0,6:F1}KB");
            Console.WriteLine("  Top NonScriptFrame by ms:");
            foreach (var kv in frameByClass.OrderByDescending(k => k.Value.ms).Take(8))
                Console.WriteLine($"    {kv.Key,-28}: cnt={kv.Value.cnt,4} ms={kv.Value.ms,6:F2} alloc={kv.Value.bytes / 1024.0,6:F1}KB");
            if (invByClass.Count > 0)
            {
                Console.WriteLine("  Top ScriptInv by ms:");
                foreach (var kv in invByClass.OrderByDescending(k => k.Value.ms).Take(5))
                    Console.WriteLine($"    {kv.Key,-28}: cnt={kv.Value.cnt,4} ms={kv.Value.ms,6:F2} alloc={kv.Value.bytes / 1024.0,6:F1}KB");
            }
        }

        // Scenario 1: Exact quicksave28.hsg state as saved!
        ReportScenario(Path.GetFileName(savePath) + " (As-Saved)", warmupTicks: 5, measureTicks: 25);

        // Scenario 2: Extreme dense combat in SW MegaHorde (-11300, -12200) with ~4,000+ awake fighting monsters + kills/gore!
        var sub = world.ToSubsector(-11300, -12200);
        world.Player.UnlinkFromWorld();
        world.Player.Position = new Vec3D(-11300, -12200, sub.Sector.Floor.Z);
        world.Player.PrevPosition = world.Player.Position;
        world.Player.AngleRadians = Math.PI * 0.5;
        world.Player.Health = 999999;
        world.Player.Flags.SetInvulnerable();
        world.PhysicsManager.LinkToWorld(world.Player);

        int woken = 0, killed = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer || !e.Flags.IsMonster() || e.IsDead()) continue;
            double dx = e.Position.X - (-11300);
            double dy = e.Position.Y - (-12200);
            double dSq = dx * dx + dy * dy;
            if (dSq <= 2400.0 * 2400.0)
            {
                e.SetTarget(world.Player);
                e.SetSeeState();
                e.WakeForTick();
                woken++;
                // Also gib/kill ~40 nearby monsters to trigger NashGore blood, gibs, decals, and drops!
                if (dSq <= 700.0 * 700.0 && killed < 40)
                {
                    world.DamageEntity(e, world.Player, 500, DamageType.Normal);
                    killed++;
                }
            }
        }
        Console.WriteLine($"\n>>> Woke {woken} monsters at SW_MegaHorde (-11300,-12200) and killed {killed} for gore/particles <<<");
        ReportScenario("SW_MegaHorde Dense Active Battle + Gore", warmupTicks: 15, measureTicks: 30);
    }
}
