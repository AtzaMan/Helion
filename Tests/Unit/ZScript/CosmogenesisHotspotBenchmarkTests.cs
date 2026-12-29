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
                    if (e.VisualOnlyScriptInventoryCount > 0 && !e.IsTickActive)
                        e.WakeForTick();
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

    [Fact(DisplayName = "Manual profile savegame19 imp/revenant battle hotspots", Skip = "Manual local benchmark requiring savegame19.hsg, Project Brutality, and Cosmogenesis")]
    public void ProfileSavegame19ImpRevenantHotspots()
    {
        string savePath = @"C:\Users\Alexander\Saved Games\Helion\savegame19.hsg";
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

        // Keep player alive during profiling so the imp/revenant battle stays at peak intensity
        world.Player.Flags.SetInvulnerable();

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
                    if (e.VisualOnlyScriptInventoryCount > 0 && !e.IsTickActive)
                        e.WakeForTick();
                }
            }
        }

        // Measure 120 ticks of live combat
        const int warmup = 10;
        const int measure = 100;
        for (int i = 0; i < warmup; i++)
        {
            SimulateVisibilityPass();
            world.Tick();
        }

        var tickMs = new List<double>(measure);
        double sumEntity = 0, sumPlayer = 0;
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);

        // Uninstrumented 100-tick measurement for exact real-world playsim timing
        for (int i = 0; i < measure; i++)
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
        var sorted = tickMs.OrderBy(x => x).ToList();

        Console.WriteLine($"\n=== SAVEGAME19 ({measure} ticks UNINSTRUMENTED) ===");
        Console.WriteLine($"  Total={world.EntityManager.EntityCount} Active={world.EntityManager.ActiveTickCount} Wheel={world.EntityManager.TickWheelCount} DynLights={world.EntityManager.DynamicLightEntities.Count} Decals={world.Decals?.Count ?? 0} Thinkers={rt.Thinkers.Thinkers.Count}");
        Console.WriteLine($"  PLAYSIM: Avg={sorted.Average():F2}ms P50={sorted[measure / 2]:F2}ms P90={sorted[(int)(measure * 0.90)]:F2}ms P95={sorted[(int)(measure * 0.95)]:F2}ms Max={sorted[^1]:F2}ms (35Hz=28.57ms)");
        Console.WriteLine($"  20-tick buckets: t0-19={tickMs.Take(20).Average():F2}ms | t20-39={tickMs.Skip(20).Take(20).Average():F2}ms | t40-59={tickMs.Skip(40).Take(20).Average():F2}ms | t60-79={tickMs.Skip(60).Take(20).Average():F2}ms | t80-99={tickMs.Skip(80).Take(20).Average():F2}ms");
        Console.WriteLine($"  TickEntity={sumEntity / measure:F2}ms | TickPlayer={sumPlayer / measure:F2}ms | GC: +G0={dg0} +G1={dg1} +G2={dg2} | Alloc={(allocAfter - allocBefore) / (1024.0 * measure):F1} KB/tick");

        // Diagnostic: JIT status & TraceImpureReason for top ScriptTick classes + PB_Monster dead vs alive split + GreenTrailSparks/NewFuelTankPhysics details
        Console.WriteLine("\n  DEEP DIAGNOSTICS:");
        var probeSamples = new Dictionary<string, Entity>(StringComparer.OrdinalIgnoreCase);
        int gtsCnt = 0; double gtsMinScale = 999, gtsMaxScale = -999, gtsMinAlpha = 999, gtsMaxAlpha = -999;
        int fuelTotal = 0, fuelMasterNull = 0, fuelMasterDead = 0, fuelMasterIdle = 0, fuelMasterActive = 0;
        var pbMonDead = new List<Entity>();
        var pbMonAliveFar = new List<Entity>();
        var pbMonAliveNear = new List<Entity>();
        var pPosDeep = world.Player.Position;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer || !e.IsTickActive) continue;
            string n = e.Definition.Name;
            if (n.Equals("GreenTrailSparks", StringComparison.OrdinalIgnoreCase))
            {
                gtsCnt++;
                if (e.Scale.X < gtsMinScale) gtsMinScale = e.Scale.X;
                if (e.Scale.X > gtsMaxScale) gtsMaxScale = e.Scale.X;
                if (e.Alpha < gtsMinAlpha) gtsMinAlpha = e.Alpha;
                if (e.Alpha > gtsMaxAlpha) gtsMaxAlpha = e.Alpha;
            }
            else if (n.Equals("NewFuelTankPhysics", StringComparison.OrdinalIgnoreCase))
            {
                fuelTotal++;
                var m = e.Master();
                if (m == null || m.IsDisposed) fuelMasterNull++;
                else if (m.IsDead()) fuelMasterDead++;
                else if (m.IsInIdleLookSleep) fuelMasterIdle++;
                else fuelMasterActive++;
            }
            if (e.Definition.HasScriptTickOverride && !e.ScriptTickQuiescent)
            {
                bool isStat = e.Velocity.X == 0 && e.Velocity.Y == 0 && e.Velocity.Z == 0;
                if (!probeSamples.ContainsKey(n) && isStat)
                    probeSamples[n] = e;
                if (e.Definition.IsType("PB_Monster"))
                {
                    if (e.IsDead()) pbMonDead.Add(e);
                    else
                    {
                        double dx = e.Position.X - pPosDeep.X, dy = e.Position.Y - pPosDeep.Y;
                        if (dx * dx + dy * dy > 2500.0 * 2500.0) pbMonAliveFar.Add(e);
                        else pbMonAliveNear.Add(e);
                    }
                }
            }
        }
        Console.WriteLine($"    GreenTrailSparks: cnt={gtsCnt} scale=[{gtsMinScale:F5}..{gtsMaxScale:F5}] alpha=[{gtsMinAlpha:F3}..{gtsMaxAlpha:F3}]");
        Console.WriteLine($"    NewFuelTankPhysics: tot={fuelTotal} masterNull={fuelMasterNull} masterDead={fuelMasterDead} masterIdleLook={fuelMasterIdle} masterActive={fuelMasterActive}");
        // Inspect why NewFuelTankPhysics & PB_EmptyBrass didn't sleep/quiesce
        var fSample = Enumerable.Range(0, 1).Select(_ => { for (var e = world.EntityManager.Head; e != null; e = e.Next) if (!e.IsDisposed && e.IsTickActive && e.Definition.Name == "NewFuelTankPhysics") return e; return null; }).FirstOrDefault();
        if (fSample != null)
        {
            var mslF = typeof(Helion.World.Entities.Definition.States.EntityFrame).GetField("MasterSleepLoopState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var stF = typeof(Entity).GetField("StaticSleepTicks", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var cpb = typeof(WorldBase).GetMethod("CanParkBase", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Console.WriteLine($"    FuelSample: frame={fSample.FrameState.Frame.MasterFrameIndex} ticks={fSample.FrameState.Frame.Ticks} curT={fSample.FrameState.CurrentTick} mslState={mslF?.GetValue(fSample.FrameState.Frame)} canPark={cpb?.Invoke(null, [fSample])} prevPosEq={fSample.PrevPosition==fSample.Position} prevAngEq={fSample.PrevAngleRadians==fSample.AngleRadians} onEnt={fSample.OnEntity()!=null} hadOnEnt={fSample.HadOnEntity} sleepT={stF?.GetValue(fSample)} arg0='{fSample.FrameState.Frame.Args.GetString(0)}' eval0={fSample.FrameState.Frame.Args.EvalInt(0, null, -1)}");
        }
        var bSample = Enumerable.Range(0, 1).Select(_ => { for (var e = world.EntityManager.Head; e != null; e = e.Next) if (!e.IsDisposed && e.IsTickActive && e.Definition.Name == "PB_EmptyBrass" && e.Velocity == Vec3D.Zero) return e; return null; }).FirstOrDefault();
        if (bSample != null)
            Console.WriteLine($"    BrassSample: posZ={bSample.Position.Z:F3} highFloorZ={bSample.HighestFloorZ:F3} secFloorZ={bSample.Sector.Floor.Z:F3} onG={bSample.OnGround} noGrav={bSample.Flags.NoGravity()} noBlk={bSample.Flags.NoBlockmap()} onEnt={bSample.OnEntity()!=null} grav={bSample.Gravity} shouldGrav={bSample.ShouldApplyGravity()}");
        Console.WriteLine($"    PB_Monster active split: Dead={pbMonDead.Count} AliveFar={pbMonAliveFar.Count} AliveNear={pbMonAliveNear.Count}");

        // Measure PB_Monster dead vs aliveFar vs aliveNear ScriptTick cost
        double MeasureGroup(List<Entity> grp)
        {
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < grp.Count; i++)
                if (!grp[i].IsDisposed) rt.TickEntity(grp[i]);
            return (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }
        Console.WriteLine($"    PB_Monster 1-tick ScriptTick: Dead({pbMonDead.Count})={MeasureGroup(pbMonDead):F2}ms AliveFar({pbMonAliveFar.Count})={MeasureGroup(pbMonAliveFar):F2}ms AliveNear({pbMonAliveNear.Count})={MeasureGroup(pbMonAliveNear):F2}ms");

        // Probe JIT status + TraceImpureReason for sample classes
        Console.WriteLine("    JIT + Quiescence Probe Reasons:");
        var jitField = typeof(Helion.ZScript.Runtime.VmFunction).GetField("JitCode", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        var callsField = typeof(Helion.ZScript.Runtime.VmFunction).GetField("CallCount", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        var cdField = typeof(Entity).GetField("ScriptTickProbeCooldown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        foreach (var kv in probeSamples.Take(20))
        {
            var e = kv.Value;
            if (e.IsDisposed) continue;
            var inst = rt.GetOrWrapEntity(e);
            var tm = e.Definition.ScriptTickMethod ?? inst.Class.FindMethod("Tick");
            bool hasJit = tm?.Bytecode != null && jitField?.GetValue(tm.Bytecode) != null;
            int codeLen = tm?.Bytecode?.Code.Length ?? -1;
            int calls = tm?.Bytecode != null && callsField?.GetValue(tm.Bytecode) is int cc ? cc : -1;
            rt.Vm.TraceCaptureReason = true;
            rt.Vm.TraceImpureReason = null;
            cdField?.SetValue(e, (byte)0);
            bool wasQ = e.ScriptTickQuiescent;
            rt.TickEntity(e);
            string reason = e.ScriptTickQuiescent ? "QUIESCED!" : (rt.Vm.TraceImpureReason ?? "not-probed/ineligible");
            rt.Vm.TraceCaptureReason = false;
            Console.WriteLine($"      {kv.Key,-28}: owner={tm?.Owner.Name,-18} jit={hasJit,-5} curT={e.FrameState.CurrentTick,4} onG={e.OnGround,-5} msl={e.Flags.Missile(),-5} selfLoop={ReferenceEquals(e.FrameState.Frame.NextFrame, e.FrameState.Frame),-5} dead={e.IsDead(),-5} tgt={(e.Target()!=null),-5} -> {reason}");
        }

        // Categorize ALL entities currently in ActiveTickHead by WHY they are not sleeping / in TickWheel
        var pPosDiag = world.Player.Position;
        var reasonCounts = new Dictionary<string, int>();
        var activeClassInfo = new Dictionary<string, (int tot, int dead, int far, int scriptUnsleep, int vel, int curTick1, int missile, int other)>(StringComparer.OrdinalIgnoreCase);
        int totalActiveDiag = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer || !e.IsTickActive) continue;
            totalActiveDiag++;
            bool isDead = e.IsDead();
            double dx = e.Position.X - pPosDiag.X;
            double dy = e.Position.Y - pPosDiag.Y;
            bool isFar = dx * dx + dy * dy > 2500.0 * 2500.0;
            bool scriptActive = e.Definition.HasScriptTickOverride && !e.ScriptTickQuiescent;
            bool hasVel = e.Velocity.X != 0 || e.Velocity.Y != 0 || e.Velocity.Z != 0;
            bool cur1 = e.FrameState.CurrentTick == 1 || e.FrameState.CurrentTick == 0;
            bool isMissile = e.Flags.Missile();

            string reason =
                scriptActive ? (isDead ? "ScriptTick_DEAD" : (e.Target() != null ? (isFar ? "ScriptTick_Target_FAR" : "ScriptTick_Target_NEAR") : (hasVel ? "ScriptTick_Moving" : "ScriptTick_Stationary_NoTarget"))) :
                hasVel ? (isMissile ? "NonScript_Missile_Moving" : "NonScript_Moving") :
                cur1 ? "NonScript_CurTick1" :
                isMissile ? "NonScript_Missile_Stationary" :
                (!e.OnGround && !e.Flags.NoGravity()) ? "NonScript_Airborne" :
                (e.FrameState.CurrentTick == -1) ? "NonScript_TickMinus1_Blocked" :
                "NonScript_Other";
            reasonCounts[reason] = reasonCounts.GetValueOrDefault(reason) + 1;

            string cn = e.Definition.Name;
            var ci = activeClassInfo.GetValueOrDefault(cn);
            activeClassInfo[cn] = (ci.tot + 1, ci.dead + (isDead ? 1 : 0), ci.far + (isFar ? 1 : 0),
                ci.scriptUnsleep + (scriptActive ? 1 : 0), ci.vel + (hasVel ? 1 : 0), ci.curTick1 + (cur1 ? 1 : 0),
                ci.missile + (isMissile ? 1 : 0), ci.other + ((!scriptActive && !hasVel && !cur1 && !isMissile) ? 1 : 0));
        }
        Console.WriteLine($"\n  ACTIVE_TICK_REASONS (total={totalActiveDiag}):");
        foreach (var kv in reasonCounts.OrderByDescending(k => k.Value))
            Console.WriteLine($"    {kv.Key,-34}: {kv.Value,5}");
        Console.WriteLine("  TOP 30 ACTIVE CLASSES BY COUNT (with ScriptTick owner & traits):");
        foreach (var kv in activeClassInfo.OrderByDescending(k => k.Value.tot).Take(30))
        {
            var d = world.EntityManager.DefinitionComposer.GetByName(kv.Key);
            string tickOwner = d?.HasScriptTickOverride == true ? string.Join(">", d.ParentClassNames.Take(4)) : "-";
            var v = kv.Value;
            Console.WriteLine($"    {kv.Key,-30}: tot={v.tot,4} dead={v.dead,4} far={v.far,4} scr={v.scriptUnsleep,4} vel={v.vel,4} t1={v.curTick1,4} msl={v.missile,4} tick={tickOwner}");
        }

        // Multi-tick (10 ticks) fine-grained per-class breakdown of ScriptTick, NonScriptPhys, NonScriptFrame, ScriptInv, Events, Thinkers
        var scriptByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var physByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var frameByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var actionByName = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var invByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        double totScript = 0, totPhys = 0, totFrame = 0, totInv = 0, totEv = 0, totTh = 0;
        int cScript = 0, cPhys = 0, cFrame = 0, cInv = 0;

        // Build reverse action map
        var actionNames = new Dictionary<Helion.World.Entities.Definition.States.EntityActionFunctions.ActionFunction, string>();
        foreach (var kv in Helion.World.Entities.Definition.States.EntityActionFunctions.AllActionFunctions)
            actionNames.TryAdd(kv.Value, kv.Key);

        const int samplePasses = 10;
        for (int p = 0; p < samplePasses; p++)
        {
            SimulateVisibilityPass();
            var activeSnapshot = new List<Entity>(world.EntityManager.ActiveTickCount + 256);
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
                    rt.TickEntity(e);
                    long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                    double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    totScript += dm; cScript++;
                    var cur = scriptByClass.GetValueOrDefault(defName);
                    scriptByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                }
                else
                {
                    if (!e.CanSkipStationaryPhysics())
                    {
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        world.PhysicsManager.Move(e);
                        long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                        double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        totPhys += dm; cPhys++;
                        var cur = physByClass.GetValueOrDefault(defName);
                        physByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                    }
                    if (!e.IsDisposed)
                    {
                        var nextFn = e.FrameState.Frame.NextFrame.ActionFunction;
                        string fnName = nextFn != null && actionNames.TryGetValue(nextFn, out var n) ? n : "(none)";
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        e.FrameState.TickEntity(e);
                        long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                        double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        totFrame += dm; cFrame++;
                        var cur = frameByClass.GetValueOrDefault(defName);
                        frameByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                        var acur = actionByName.GetValueOrDefault(fnName);
                        actionByName[fnName] = (acur.cnt + 1, acur.ms + dm, acur.bytes + da);
                    }
                }
                if (!e.IsDisposed && e.TickingScriptInventoryCount > 0)
                {
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    long t0 = Stopwatch.GetTimestamp();
                    rt.TickEntityInventory(e);
                    long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                    double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    totInv += dm; cInv++;
                    var cur = invByClass.GetValueOrDefault(defName);
                    invByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                }
            }

            long te0 = Stopwatch.GetTimestamp();
            rt.Events.OnWorldTick();
            totEv += (Stopwatch.GetTimestamp() - te0) * 1000.0 / Stopwatch.Frequency;
            long tt0 = Stopwatch.GetTimestamp();
            rt.Thinkers.TickAll(rt.Vm);
            totTh += (Stopwatch.GetTimestamp() - tt0) * 1000.0 / Stopwatch.Frequency;
        }

        Console.WriteLine($"\n  AVG PER PASS ({samplePasses} passes): ScriptTick({cScript / samplePasses})={totScript / samplePasses:F2}ms | Phys({cPhys / samplePasses})={totPhys / samplePasses:F2}ms | Frame({cFrame / samplePasses})={totFrame / samplePasses:F2}ms | Inv({cInv / samplePasses})={totInv / samplePasses:F2}ms | Events={totEv / samplePasses:F2}ms | Thinkers={totTh / samplePasses:F2}ms");
        Console.WriteLine("  Top ScriptTick by ms/tic:");
        foreach (var kv in scriptByClass.OrderByDescending(k => k.Value.ms).Take(12))
            Console.WriteLine($"    {kv.Key,-30}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top NonScriptPhys by ms/tic:");
        foreach (var kv in physByClass.OrderByDescending(k => k.Value.ms).Take(12))
            Console.WriteLine($"    {kv.Key,-30}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top NonScriptFrame by ms/tic:");
        foreach (var kv in frameByClass.OrderByDescending(k => k.Value.ms).Take(12))
            Console.WriteLine($"    {kv.Key,-30}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top NonScript NextAction by ms/tic:");
        foreach (var kv in actionByName.OrderByDescending(k => k.Value.ms).Take(12))
            Console.WriteLine($"    {kv.Key,-30}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");

        // Also profile HUD (RenderOverlay + StatusBar) and DynamicPointLights
        var pPosHud = world.Player.Position;
        var camHud = new Helion.Render.OpenGL.Shared.OldCamera(
            new Vec3F((float)pPosHud.X, (float)pPosHud.Y, (float)(pPosHud.Z + world.Player.ViewZ)),
            new Vec3F((float)pPosHud.X, (float)pPosHud.Y, (float)(pPosHud.Z + world.Player.ViewZ)),
            (float)world.Player.AngleRadians, 0f);
        var swLights = Stopwatch.StartNew();
        int activeLights = 0;
        for (int k = 0; k < 50; k++)
            activeLights = Helion.Render.Renderer.GetDynamicPointLights(world.Player, camHud).Count;
        swLights.Stop();
        Console.WriteLine($"  DynLights (total={world.EntityManager.DynamicLightEntities.Count}): {swLights.Elapsed.TotalMilliseconds / 50.0:F3}ms/frame (active={activeLights})");

        var dummyDrawer = new NoopScreenDrawer();
        var viewPos = new ZScriptVec3(pPosHud.X, pPosHud.Y, pPosHud.Z + world.Player.ViewZ);
        rt.RenderOverlay(dummyDrawer, viewPos, 0, 0, 0, 1.0, world.Player, 1);
        var swHud = Stopwatch.StartNew();
        long hudA0 = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 50; k++)
            rt.RenderOverlay(dummyDrawer, viewPos, 0, 0, 0, 1.0, world.Player, 1);
        long hudA = GC.GetAllocatedBytesForCurrentThread() - hudA0;
        swHud.Stop();
        Console.WriteLine($"  HUD RenderOverlay total: {swHud.Elapsed.TotalMilliseconds / 50.0:F3}ms/frame ({hudA / (1024.0 * 50.0):F1}KB/frame)");

        rt.Vm.UiContext = dummyDrawer;
        try
        {
            foreach (var h in rt.Events.Handlers)
            {
                var m = h.Class.FindMethod("RenderOverlay");
                if (m == null || m.NativeImpl != null) continue;
                var evObj = rt.Program.FindClass("RenderEvent")?.CreateInstance(0);
                var swH = Stopwatch.StartNew();
                long ha0 = GC.GetAllocatedBytesForCurrentThread();
                if (evObj != null)
                {
                    for (int k = 0; k < 20; k++)
                        rt.Vm.InvokeMethod(m, h, [ZScriptValue.FromRef(evObj)]);
                }
                long ha = GC.GetAllocatedBytesForCurrentThread() - ha0;
                swH.Stop();
                if (swH.Elapsed.TotalMilliseconds > 1.0)
                    Console.WriteLine($"    RenderOverlay {h.Class.Name}: {swH.Elapsed.TotalMilliseconds / 20.0:F3}ms/frame ({ha / (1024.0 * 20.0):F1}KB/frame)");
            }
        }
        finally { rt.Vm.UiContext = null; }
    }

    [Fact(Skip = "Manual performance benchmark requiring local Cosmogenesis.wad, Project_Brutality-0.4.1.zip, and savegame20.hsg",
          DisplayName = "Profile Project Brutality Cosmogenesis MAP05 savegame20 dense battle hotspots")]
    public void ProfileSavegame20BattleHotspots()
    {
        string savePath = @"C:\Users\Alexander\Saved Games\Helion\savegame20.hsg";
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
        world.Player.Flags.SetInvulnerable();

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
                    if (e.VisualOnlyScriptInventoryCount > 0 && !e.IsTickActive)
                        e.WakeForTick();
                }
            }
        }

        const int warmup = 10;
        const int measure = 100;
        for (int i = 0; i < warmup; i++)
        {
            SimulateVisibilityPass();
            world.Tick();
        }

        var tickMs = new List<double>(measure);
        double sumEntity = 0, sumPlayer = 0;
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        var nextIdField = typeof(Helion.World.Entities.EntityManager).GetField("m_nextEntityId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        int idStart = nextIdField != null ? (int)nextIdField.GetValue(world.EntityManager)! : 0;
        int activeSum = 0, wheelSum = 0, idleSum = 0;
        var activeAtStart = world.EntityManager.ActiveTickCount;

        for (int i = 0; i < measure; i++)
        {
            SimulateVisibilityPass();
            profiler.ResetTimers();
            int tg0 = GC.CollectionCount(0), tg1 = GC.CollectionCount(1), tg2 = GC.CollectionCount(2);
            int ec0 = world.EntityManager.EntityCount;
            long ta0 = GC.GetTotalAllocatedBytes(true);
            var sw = Stopwatch.StartNew();
            world.Tick();
            sw.Stop();
            double tms = sw.Elapsed.TotalMilliseconds;
            if (tms > 22.0)
            {
                Console.WriteLine($"  [SPIKE t{i,2}] tot={tms:F2}ms | TickEnt={profiler.World.TickEntity.FrameMilliseconds:F2}ms TickPlr={profiler.World.TickPlayer.FrameMilliseconds:F2}ms | dGC=({GC.CollectionCount(0)-tg0},{GC.CollectionCount(1)-tg1},{GC.CollectionCount(2)-tg2}) | dEnt={world.EntityManager.EntityCount-ec0} Active={world.EntityManager.ActiveTickCount} Alloc={(GC.GetTotalAllocatedBytes(true)-ta0)/1024.0:F1}KB");
            }
            tickMs.Add(tms);
            sumEntity += profiler.World.TickEntity.FrameMilliseconds;
            sumPlayer += profiler.World.TickPlayer.FrameMilliseconds;
            activeSum += world.EntityManager.ActiveTickCount;
            wheelSum += world.EntityManager.TickWheelCount;
            idleSum += world.EntityManager.IdleLookSleepCount;
        }
        int idEnd = nextIdField != null ? (int)nextIdField.GetValue(world.EntityManager)! : 0;

        long allocAfter = GC.GetTotalAllocatedBytes(true);
        int dg0 = GC.CollectionCount(0) - g0, dg1 = GC.CollectionCount(1) - g1, dg2 = GC.CollectionCount(2) - g2;
        var sorted = tickMs.OrderBy(x => x).ToList();

        Console.WriteLine($"\n=== SAVEGAME20 ({measure} ticks UNINSTRUMENTED) ===");
        Console.WriteLine($"  Spawned/tic={(idEnd - idStart) / (double)measure:F1} | AvgActive={activeSum / (double)measure:F0} (start={activeAtStart}) AvgWheel={wheelSum / (double)measure:F0} AvgIdle={idleSum / (double)measure:F0}");
        Console.WriteLine($"  PlayerPos=({world.Player.Position.X:F1},{world.Player.Position.Y:F1},{world.Player.Position.Z:F1}) Angle={world.Player.AngleRadians * 180 / Math.PI:F1}deg");
        Console.WriteLine($"  Total={world.EntityManager.EntityCount} Active={world.EntityManager.ActiveTickCount} Wheel={world.EntityManager.TickWheelCount} IdleLook={world.EntityManager.IdleLookSleepCount} DynLights={world.EntityManager.DynamicLightEntities.Count} Decals={world.Decals?.Count ?? 0} Particles={world.Particles.Count} Thinkers={rt.Thinkers.Thinkers.Count}");
        Console.WriteLine($"  PLAYSIM: Avg={sorted.Average():F2}ms P50={sorted[measure / 2]:F2}ms P90={sorted[(int)(measure * 0.90)]:F2}ms P95={sorted[(int)(measure * 0.95)]:F2}ms Max={sorted[^1]:F2}ms (35Hz=28.57ms)");
        Console.WriteLine($"  20-tick buckets: t0-19={tickMs.Take(20).Average():F2}ms | t20-39={tickMs.Skip(20).Take(20).Average():F2}ms | t40-59={tickMs.Skip(40).Take(20).Average():F2}ms | t60-79={tickMs.Skip(60).Take(20).Average():F2}ms | t80-99={tickMs.Skip(80).Take(20).Average():F2}ms");
        Console.WriteLine($"  TickEntity={sumEntity / measure:F2}ms | TickPlayer={sumPlayer / measure:F2}ms | GC: +G0={dg0} +G1={dg1} +G2={dg2} | Alloc={(allocAfter - allocBefore) / (1024.0 * measure):F1} KB/tick");

        // Check FSpawnParticleParams pooling + FireworkSFXType2/TinyBurningPiece2 bytecode + CheckReplacement cache
        var fspp = rt.Program.FindClass("FSpawnParticleParams");
        Console.WriteLine($"  FSpawnParticleParams: IsStruct={fspp?.IsStruct} IsPoolable={fspp?.IsPoolableLocalStruct()} Parent={fspp?.Parent?.Name ?? "null"} Defs={fspp?.DefaultFieldValues.Count}");
        var crField = typeof(ZScriptEventManager).GetField("m_checkReplacementCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (crField?.GetValue(rt.Events) is System.Collections.IDictionary crDict)
        {
            int crCacheable = 0, crUncacheable = 0;
            var samples = new List<string>();
            foreach (System.Collections.DictionaryEntry de in crDict)
            {
                var tup = ((bool Cacheable, string? Replacement))de.Value!;
                if (tup.Cacheable) crCacheable++; else crUncacheable++;
                if (!tup.Cacheable && samples.Count < 8) samples.Add((string)de.Key);
            }
            Console.WriteLine($"  CheckReplacementCache: total={crDict.Count} cacheable={crCacheable} uncacheable={crUncacheable} (uncacheableSamples={string.Join(",", samples)})");
            // Probe exact TraceImpureReason for PlasmaSmoke
            rt.Events.InvalidateCheckReplacementCache();
            rt.Vm.TraceCaptureReason = true;
            rt.Vm.TraceImpureReason = null;
            rt.Events.CheckReplacement("PlasmaSmoke");
            Console.WriteLine($"  CheckReplacement('PlasmaSmoke') Reason={rt.Vm.TraceImpureReason ?? "(none - PURE!)"}");
            rt.Vm.TraceCaptureReason = false;
            rt.Vm.TraceImpureReason = null;
        }
        var tbp = rt.Program.FindClass("TinyBurningPiece");
        var sps = tbp?.FindMethod("SpawnParticleSlow");
        if (sps?.Bytecode != null)
        {
            int newObjs = 0, pooledObjs = 0;
            foreach (var ins in sps.Bytecode.Code)
                if (ins.Op == Helion.ZScript.Runtime.VmOpcode.NewObj)
                {
                    newObjs++;
                    if (ins.U16 < sps.Bytecode.RefConsts.Length && sps.Bytecode.RefConsts[ins.U16] is ZScriptPooledStructSpec) pooledObjs++;
                }
            Console.WriteLine($"  TinyBurningPiece.SpawnParticleSlow: NewObj={newObjs} Pooled={pooledObjs} HasJit={typeof(Helion.ZScript.Runtime.VmFunction).GetField("JitCode", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(sps.Bytecode) != null}");
        }

        // RenderBlockmap & StaticVisibility breakdown
        var renderer = (Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer));
        GC.SuppressFinalize(renderer);
        const System.Reflection.BindingFlags BF = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_viewClipper", BF)!.SetValue(renderer, new Helion.Render.OpenGL.Shared.World.ViewClipping.ViewClipper());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_viewClipperPrev", BF)!.SetValue(renderer, new Helion.Render.OpenGL.Shared.World.ViewClipping.ViewClipper());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_visibleSubsectorCheck", BF)!.SetValue(renderer, Array.Empty<int>());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_visibleRenderBlockCheck", BF)!.SetValue(renderer, Array.Empty<int>());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_occlude", BF)!.SetValue(renderer, true);

        var pPos = world.Player.Position;
        var cam = new Helion.Render.OpenGL.Shared.OldCamera(
            pPos.Float + new Vec3F(0, 0, (float)world.Player.ViewZ),
            pPos.Float + new Vec3F(0, 0, (float)world.Player.ViewZ),
            (float)world.Player.AngleRadians, (float)world.Player.PitchRadians);
        var renderInfo = new Helion.Render.OpenGL.Shared.RenderInfo
        {
            Camera = cam,
            Config = config.Render,
            Viewport = new Helion.Geometry.Rectangle(0, 0, 1110, 870),
            ViewerEntity = world.Player,
            ViewSector = world.Player.Sector
        };
        renderInfo.Uniforms.MvpNoPitch = Helion.Render.Renderer.CalculateMvpMatrix(renderInfo, onlyXY: true);

        var rdField = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_renderData", BF)!;
        object rd = Activator.CreateInstance(rdField.FieldType)!;
        rdField.FieldType.GetField("ViewPos3D", BF)!.SetValue(rd, cam.Position.Double);
        rdField.FieldType.GetField("ViewPosInterpolated", BF)!.SetValue(rd, cam.PositionInterpolated.XY.Double);
        rdField.FieldType.GetField("ViewPosInterpolated3D", BF)!.SetValue(rd, cam.PositionInterpolated.Double);
        rdField.FieldType.GetField("ViewDirection", BF)!.SetValue(rd, cam.Direction.XY.Double);
        rdField.SetValue(renderer, rd);

        var buildVis = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("BuildStaticVisibility", BF)!;
        var isCellVis = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("IsRenderBlockEntitiesVisible", BF)!;
        var isEntOcc = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("IsEntityOccludedByStaticVisibility", BF)!;
        var swVis = Stopwatch.StartNew();
        buildVis.Invoke(renderer, [world, renderInfo]);
        swVis.Stop();
        bool hasVis = (bool)typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_hasStaticVisibility", BF)!.GetValue(renderer)!;
        int visSecCount = 0;
        var vsc = (int[])typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_visibleSubsectorCheck", BF)!.GetValue(renderer)!;
        int visStamp = (int)typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_staticVisCheckCount", BF)!.GetValue(renderer)!;
        for (int i = 0; i < vsc.Length; i++) if (vsc[i] == visStamp) visSecCount++;

        var rb = world.RenderBlockmap;
        var maxDist = 32768.0; // matches user config render.maxdistance = 0 (unlimited)
        var it = rb.CreateBoxIteration(new Helion.Geometry.Boxes.Box2D(pPos.X, pPos.Y, maxDist));
        int cellsInBox = 0, cellsWithEnts = 0, cellsPassedVis = 0;
        int entsWalked = 0, entsInvis = 0, entsBehind = 0, entsTooFar = 0, entsStaticOcc = 0, entsRendered = 0;
        int entsRenderedTransparent = 0, entsRenderedShadow = 0, entsOutsideFov = 0, entsOutsideFovWide = 0;
        var frustumField = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_frustumPlanes", BF)!;
        var frustum = (Helion.Render.Common.Shared.FrustumPlanes)frustumField.GetValue(renderer)!;
        var walkedByClass = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var renderedByClass = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var invisByClass = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var viewDir = cam.Direction.XY.Double;
        var occludePos = pPos.XY + Vec2D.UnitCircle(world.Player.AngleRadians + Math.PI) * 32.0;

        var blockInView = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("BlockInView", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                cellsInBox++;
                if (!(bool)blockInView.Invoke(null, [bx, by, rb.Dimension, rb.Origin, occludePos, viewDir])!)
                    continue;
                int idx = by * it.Width + bx;
                var head = rb.HeadRenderEntities[idx];
                if (head == null) continue;
                cellsWithEnts++;
                if (hasVis && !(bool)isCellVis.Invoke(renderer, [idx, bx, by, rb.Dimension, rb.Origin])!)
                    continue;
                cellsPassedVis++;
                for (var e = head; e != null; e = e.RenderBlockNext)
                {
                    entsWalked++;
                    string cn = e.Definition.Name;
                    walkedByClass[cn] = walkedByClass.GetValueOrDefault(cn) + 1;
                    bool invis = e.FrameState.Frame.IsInvisible || e.Flags.Invisible() || e.Flags.NoSector() || e.RenderStyle == Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.None;
                    if (invis) { entsInvis++; invisByClass[cn] = invisByClass.GetValueOrDefault(cn) + 1; continue; }
                    double dot = (e.Position.X - occludePos.X) * viewDir.X + (e.Position.Y - occludePos.Y) * viewDir.Y;
                    if (dot < 0) { entsBehind++; continue; }
                    double ddx = e.Position.X - pPos.X, ddy = e.Position.Y - pPos.Y;
                    if (ddx * ddx + ddy * ddy > maxDist * maxDist) { entsTooFar++; continue; }
                    if (hasVis && (bool)isEntOcc.Invoke(renderer, [e])!) { entsStaticOcc++; continue; }
                    entsRendered++;
                    var ebox = new Helion.Geometry.Boxes.Box2D(e.Position.XY, Math.Max(e.Radius, 64.0));
                    if (!frustum.BoxInFront(ebox)) entsOutsideFov++;
                    double cross = Math.Abs((e.Position.X - occludePos.X) * viewDir.Y - (e.Position.Y - occludePos.Y) * viewDir.X);
                    if (cross > dot * 1.8 + 128.0) entsOutsideFovWide++;
                    renderedByClass[cn] = renderedByClass.GetValueOrDefault(cn) + 1;
                    if (e.Alpha < 1f || e.RenderStyle != Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Normal)
                        entsRenderedTransparent++;
                    if (e.Flags.IsMonster() || e.Flags.Solid() || e.Flags.Special())
                        entsRenderedShadow++;
                }
            }
        }
        Console.WriteLine($"\n  RENDER TRAVERSAL (BuildStaticVis={swVis.Elapsed.TotalMilliseconds:F2}ms hasVis={hasVis} visSectors={visSecCount}/{world.Sectors.Count}):");
        Console.WriteLine($"    Cells: inBox={cellsInBox} withEnts={cellsWithEnts} passedVis={cellsPassedVis}");
        Console.WriteLine($"    Ents: walked={entsWalked} invis={entsInvis} behind={entsBehind} far={entsTooFar} staticOcc={entsStaticOcc} RENDERED={entsRendered} (transp={entsRenderedTransparent}, shadowCand={entsRenderedShadow}, outFov={entsOutsideFov}, outFovWide={entsOutsideFovWide})");
        Console.WriteLine("    Top 15 RENDERED classes:");
        foreach (var kv in renderedByClass.OrderByDescending(k => k.Value).Take(15))
            Console.WriteLine($"      {kv.Key,-34}: {kv.Value,5}");
        Console.WriteLine("    Top 10 WALKED-BUT-INVISIBLE classes:");
        foreach (var kv in invisByClass.OrderByDescending(k => k.Value).Take(10))
            Console.WriteLine($"      {kv.Key,-34}: {kv.Value,5}");
        Console.WriteLine("    Top 10 TOTAL ENTITY classes in world:");
        var allByClass = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (!e.IsDisposed) allByClass[e.Definition.Name] = allByClass.GetValueOrDefault(e.Definition.Name) + 1;
        foreach (var kv in allByClass.OrderByDescending(k => k.Value).Take(10))
            Console.WriteLine($"      {kv.Key,-34}: {kv.Value,6}");

        // 10-pass per-class playsim breakdown
        var scriptByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var physByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var frameByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var actionByName = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var actionNames = new Dictionary<Helion.World.Entities.Definition.States.EntityActionFunctions.ActionFunction, string>();
        foreach (var kv in Helion.World.Entities.Definition.States.EntityActionFunctions.AllActionFunctions)
            actionNames.TryAdd(kv.Value, kv.Key);

        double totScript = 0, totPhys = 0, totFrame = 0, totInv = 0, totEv = 0;
        int cScript = 0, cPhys = 0, cFrame = 0, cInv = 0;
        const int samplePasses = 10;
        for (int p = 0; p < samplePasses; p++)
        {
            SimulateVisibilityPass();
            var activeSnapshot = new List<Entity>(world.EntityManager.ActiveTickCount + 256);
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
                    rt.TickEntity(e);
                    long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                    double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    totScript += dm; cScript++;
                    var cur = scriptByClass.GetValueOrDefault(defName);
                    scriptByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                }
                else
                {
                    if (!e.CanSkipStationaryPhysics())
                    {
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        world.PhysicsManager.Move(e);
                        long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                        double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        totPhys += dm; cPhys++;
                        var cur = physByClass.GetValueOrDefault(defName);
                        physByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                    }
                    if (!e.IsDisposed)
                    {
                        var nextFn = e.FrameState.Frame.NextFrame.ActionFunction;
                        string fnName = nextFn != null && actionNames.TryGetValue(nextFn, out var n) ? n : "(none)";
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        e.FrameState.TickEntity(e);
                        long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                        double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        totFrame += dm; cFrame++;
                        var cur = frameByClass.GetValueOrDefault(defName);
                        frameByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                        var acur = actionByName.GetValueOrDefault(fnName);
                        actionByName[fnName] = (acur.cnt + 1, acur.ms + dm, acur.bytes + da);
                    }
                }
                if (!e.IsDisposed && e.TickingScriptInventoryCount > 0)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    rt.TickEntityInventory(e);
                    totInv += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    cInv++;
                }
            }
            long te0 = Stopwatch.GetTimestamp();
            rt.Events.OnWorldTick();
            totEv += (Stopwatch.GetTimestamp() - te0) * 1000.0 / Stopwatch.Frequency;
        }

        Console.WriteLine($"\n  AVG PER PASS ({samplePasses} passes): ScriptTick({cScript / samplePasses})={totScript / samplePasses:F2}ms | Phys({cPhys / samplePasses})={totPhys / samplePasses:F2}ms | Frame({cFrame / samplePasses})={totFrame / samplePasses:F2}ms | Inv({cInv / samplePasses})={totInv / samplePasses:F2}ms | Events={totEv / samplePasses:F2}ms");
        Console.WriteLine("  Top 15 ScriptTick by ms/tic:");
        foreach (var kv in scriptByClass.OrderByDescending(k => k.Value.ms).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top 15 NonScriptPhys by ms/tic:");
        foreach (var kv in physByClass.OrderByDescending(k => k.Value.ms).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top 15 NonScriptFrame by ms/tic:");
        foreach (var kv in frameByClass.OrderByDescending(k => k.Value.ms).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top 12 NonScript NextAction by ms/tic:");
        foreach (var kv in actionByName.OrderByDescending(k => k.Value.ms).Take(12))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");

        // Top active classes by count
        var activeByClass = new Dictionary<string, (int tot, int vel, int msl, int scr, int dead)>(StringComparer.OrdinalIgnoreCase);
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer || !e.IsTickActive) continue;
            string cn = e.Definition.Name;
            var cur = activeByClass.GetValueOrDefault(cn);
            bool hv = e.Velocity.X != 0 || e.Velocity.Y != 0 || e.Velocity.Z != 0;
            activeByClass[cn] = (cur.tot + 1, cur.vel + (hv ? 1 : 0), cur.msl + (e.Flags.Missile() ? 1 : 0),
                cur.scr + ((e.Definition.HasScriptTickOverride && !e.ScriptTickQuiescent) ? 1 : 0), cur.dead + (e.IsDead() ? 1 : 0));
        }
        Console.WriteLine("  Top 20 Active Classes by Count:");
        foreach (var kv in activeByClass.OrderByDescending(k => k.Value.tot).Take(20))
            Console.WriteLine($"    {kv.Key,-34}: tot={kv.Value.tot,5} vel={kv.Value.vel,5} msl={kv.Value.msl,5} scr={kv.Value.scr,5} dead={kv.Value.dead,4}");
    }

    [Fact(DisplayName = "TEMP Profile savegame21 dense battle hotspots", Skip = "Manual performance benchmark requiring local WADs and user savegame21.hsg")]
    public void ProfileSavegame21BattleHotspots()
    {
        string savePath = @"C:\Users\Alexander\Saved Games\Helion\savegame21.hsg";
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
        world.Player.Flags.SetInvulnerable();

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
                    if (e.VisualOnlyScriptInventoryCount > 0 && !e.IsTickActive)
                        e.WakeForTick();
                }
            }
        }

        const int warmup = 15;
        const int measure = 100;
        for (int i = 0; i < warmup; i++)
        {
            SimulateVisibilityPass();
            world.Tick();
        }

        var tickMs = new List<double>(measure);
        double sumEntity = 0, sumPlayer = 0;
        long allocBefore = GC.GetTotalAllocatedBytes(true);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        int activeSum = 0, wheelSum = 0, idleSum = 0;
        int activeAtStart = world.EntityManager.ActiveTickCount;
        var wakeAllField = typeof(ZScriptVm).GetField("OnWakeAllTickQuiescent", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var origWakeAll = (Action?)wakeAllField.GetValue(rt.Vm);
        wakeAllField.SetValue(rt.Vm, (Action)(() =>
        {
            Console.WriteLine($"  [WAKE_ALL_QUIESCENT] gt={world.Gametick} qCnt={rt.TickQuiescentEntityCount}\n{string.Join("\n", new StackTrace(1, false).ToString().Split('\n').Take(8))}");
            origWakeAll?.Invoke();
        }));
        var cvarDictField = typeof(ZScriptWorldRuntime).GetField("m_cvars", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var cvarDict = (Dictionary<string, ZScriptCVar>)cvarDictField.GetValue(rt)!;
        Action<ZScriptCVar> cvarLogger = cv =>
            Console.WriteLine($"  [CVAR_CHANGED] gt={world.Gametick} name={cv.Name} val='{cv.StringValue}' qCnt={rt.TickQuiescentEntityCount}\n{string.Join("\n", new StackTrace(1, false).ToString().Split('\n').Take(6))}");
        foreach (var cv in cvarDict.Values)
            cv.ValueChanged += cvarLogger;

        for (int i = 0; i < measure; i++)
        {
            SimulateVisibilityPass();
            profiler.ResetTimers();
            int tg0 = GC.CollectionCount(0), tg1 = GC.CollectionCount(1), tg2 = GC.CollectionCount(2);
            int ec0 = world.EntityManager.EntityCount;
            int act0 = world.EntityManager.ActiveTickCount;
            int wh0 = world.EntityManager.TickWheelCount;
            int id0 = world.EntityManager.IdleLookSleepCount;
            int q0 = rt.TickQuiescentEntityCount;
            int cvarCnt0 = cvarDict.Count;
            bool freeze0 = rt.GlobalFreeze || world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.TimeFreezer);
            long ta0 = GC.GetTotalAllocatedBytes(true);
            HashSet<int>? inactiveBefore = null;
            if (i == 46)
            {
                const System.Reflection.BindingFlags RF = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                var getWh = typeof(Helion.World.Entities.EntityManager).GetMethod("GetTickWheelBucketHead", RF)!;
                var nextF = typeof(Entity).GetField("TickWheelNext", RF)!;
                var wakeF = typeof(Entity).GetField("ScheduledWakeTick", RF)!;
                foreach (int probeGt in new[] { world.Gametick, world.Gametick + 1 })
                {
                    int wheelBucketCnt = 0, wheelDueCnt = 0;
                    var whHead = (Entity?)getWh.Invoke(world.EntityManager, [probeGt]);
                    var wheelByCls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    for (var we = whHead; we != null; we = (Entity?)nextF.GetValue(we))
                    {
                        wheelBucketCnt++;
                        if ((int)wakeF.GetValue(we)! <= probeGt)
                        {
                            wheelDueCnt++;
                            wheelByCls[we.Definition.Name] = wheelByCls.GetValueOrDefault(we.Definition.Name) + 1;
                        }
                    }
                    Console.WriteLine($"  [t46 PRE gt={probeGt}] active={world.EntityManager.ActiveTickCount} wheel={world.EntityManager.TickWheelCount} bucketCnt={wheelBucketCnt}(due={wheelDueCnt}) idle={world.EntityManager.IdleLookSleepCount} q={rt.TickQuiescentEntityCount} topDue=[{string.Join(", ", wheelByCls.OrderByDescending(k => k.Value).Take(6).Select(k => $"{k.Key}={k.Value}"))}]");
                }
            }
            var sw = Stopwatch.StartNew();
            world.Tick();
            sw.Stop();
            double tms = sw.Elapsed.TotalMilliseconds;
            bool freeze1 = rt.GlobalFreeze || world.Player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.TimeFreezer);
            if (tms > 22.0 || world.EntityManager.ActiveTickCount - act0 > 500 || cvarDict.Count != cvarCnt0 || freeze0 != freeze1)
            {
                Console.WriteLine($"  [SPIKE t{i,2}] tot={tms:F2}ms | TickEnt={profiler.World.TickEntity.FrameMilliseconds:F2}ms TickPlr={profiler.World.TickPlayer.FrameMilliseconds:F2}ms | dGC=({GC.CollectionCount(0)-tg0},{GC.CollectionCount(1)-tg1},{GC.CollectionCount(2)-tg2}) | dEnt={world.EntityManager.EntityCount-ec0:+#;-#;0} dAct={world.EntityManager.ActiveTickCount-act0:+#;-#;0}({world.EntityManager.ActiveTickCount}) dWheel={world.EntityManager.TickWheelCount-wh0:+#;-#;0} dIdle={world.EntityManager.IdleLookSleepCount-id0:+#;-#;0} dQ={rt.TickQuiescentEntityCount-q0:+#;-#;0}({rt.TickQuiescentEntityCount}) dCvar={cvarDict.Count-cvarCnt0} freeze={freeze0}->{freeze1} Alloc={(GC.GetTotalAllocatedBytes(true)-ta0)/1024.0:F1}KB");
            }
            if (inactiveBefore != null)
            {
                var wokeByClass = new Dictionary<string, (int cnt, int dead, int msl, int scr, int vel)>(StringComparer.OrdinalIgnoreCase);
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (!e.IsDisposed && e.IsTickActive && inactiveBefore.Contains(e.Id))
                    {
                        var cur = wokeByClass.GetValueOrDefault(e.Definition.Name);
                        bool hv = e.Velocity.X != 0 || e.Velocity.Y != 0 || e.Velocity.Z != 0;
                        wokeByClass[e.Definition.Name] = (cur.cnt + 1, cur.dead + (e.IsDead() ? 1 : 0), cur.msl + (e.Flags.Missile() ? 1 : 0), cur.scr + (e.Definition.HasScriptTickOverride ? 1 : 0), cur.vel + (hv ? 1 : 0));
                    }
                }
                Console.WriteLine($"  [WOKE ON t65]: total={wokeByClass.Values.Sum(v => v.cnt)} classes={wokeByClass.Count}");
                foreach (var kv in wokeByClass.OrderByDescending(k => k.Value.cnt).Take(12))
                    Console.WriteLine($"    woke {kv.Key,-30}: cnt={kv.Value.cnt,5} dead={kv.Value.dead,5} scr={kv.Value.scr,5} vel={kv.Value.vel,5}");
            }
            tickMs.Add(tms);
            sumEntity += profiler.World.TickEntity.FrameMilliseconds;
            sumPlayer += profiler.World.TickPlayer.FrameMilliseconds;
            activeSum += world.EntityManager.ActiveTickCount;
            wheelSum += world.EntityManager.TickWheelCount;
            idleSum += world.EntityManager.IdleLookSleepCount;
        }
        wakeAllField.SetValue(rt.Vm, origWakeAll);

        long allocAfter = GC.GetTotalAllocatedBytes(true);
        int dg0 = GC.CollectionCount(0) - g0, dg1 = GC.CollectionCount(1) - g1, dg2 = GC.CollectionCount(2) - g2;
        var sorted = tickMs.OrderBy(x => x).ToList();

        Console.WriteLine($"\n=== SAVEGAME21 ({measure} ticks UNINSTRUMENTED) ===");
        Console.WriteLine($"  Map={mapName} PlayerPos=({world.Player.Position.X:F1},{world.Player.Position.Y:F1},{world.Player.Position.Z:F1}) Angle={world.Player.AngleRadians * 180 / Math.PI:F1}deg");
        Console.WriteLine($"  Total={world.EntityManager.EntityCount} Active={world.EntityManager.ActiveTickCount} (avg={activeSum / (double)measure:F0} start={activeAtStart}) Wheel={world.EntityManager.TickWheelCount} (avg={wheelSum / (double)measure:F0}) IdleLook={world.EntityManager.IdleLookSleepCount} (avg={idleSum / (double)measure:F0})");
        Console.WriteLine($"  DynLights={world.EntityManager.DynamicLightEntities.Count} Decals={world.Decals?.Count ?? 0} Particles={world.Particles.Count} (tex={world.Particles.HasTexturedParticles}, untex={world.Particles.HasUntexturedParticles}) Thinkers={rt.Thinkers.Thinkers.Count}");
        Console.WriteLine($"  PLAYSIM: Avg={sorted.Average():F2}ms P50={sorted[measure / 2]:F2}ms P90={sorted[(int)(measure * 0.90)]:F2}ms P95={sorted[(int)(measure * 0.95)]:F2}ms Max={sorted[^1]:F2}ms (35Hz=28.57ms)");
        Console.WriteLine($"  20-tick buckets: t0-19={tickMs.Take(20).Average():F2}ms | t20-39={tickMs.Skip(20).Take(20).Average():F2}ms | t40-59={tickMs.Skip(40).Take(20).Average():F2}ms | t60-79={tickMs.Skip(60).Take(20).Average():F2}ms | t80-99={tickMs.Skip(80).Take(20).Average():F2}ms");
        Console.WriteLine($"  TickEntity={sumEntity / measure:F2}ms | TickPlayer={sumPlayer / measure:F2}ms | GC: +G0={dg0} +G1={dg1} +G2={dg2} | Alloc={(allocAfter - allocBefore) / (1024.0 * measure):F1} KB/tick");

        // RenderBlockmap & StaticVisibility breakdown (warm 50-pass timing for both stationary and moving camera)
        var renderer = (Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer));
        GC.SuppressFinalize(renderer);
        const System.Reflection.BindingFlags BF = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_viewClipper", BF)!.SetValue(renderer, new Helion.Render.OpenGL.Shared.World.ViewClipping.ViewClipper());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_viewClipperPrev", BF)!.SetValue(renderer, new Helion.Render.OpenGL.Shared.World.ViewClipping.ViewClipper());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_visibleSubsectorCheck", BF)!.SetValue(renderer, Array.Empty<int>());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_visibleRenderBlockCheck", BF)!.SetValue(renderer, Array.Empty<int>());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_occlude", BF)!.SetValue(renderer, true);

        var pPos = world.Player.Position;
        var cam = new Helion.Render.OpenGL.Shared.OldCamera(
            pPos.Float + new Vec3F(0, 0, (float)world.Player.ViewZ),
            pPos.Float + new Vec3F(0, 0, (float)world.Player.ViewZ),
            (float)world.Player.AngleRadians, (float)world.Player.PitchRadians);
        var renderInfo = new Helion.Render.OpenGL.Shared.RenderInfo
        {
            Camera = cam,
            Config = config.Render,
            Viewport = new Helion.Geometry.Rectangle(0, 0, 1110, 870),
            ViewerEntity = world.Player,
            ViewSector = world.Player.Sector
        };
        renderInfo.Uniforms.MvpNoPitch = Helion.Render.Renderer.CalculateMvpMatrix(renderInfo, onlyXY: true);

        var rdField = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_renderData", BF)!;
        object rd = Activator.CreateInstance(rdField.FieldType)!;
        rdField.FieldType.GetField("ViewPos3D", BF)!.SetValue(rd, cam.Position.Double);
        rdField.FieldType.GetField("ViewPosInterpolated", BF)!.SetValue(rd, cam.PositionInterpolated.XY.Double);
        rdField.FieldType.GetField("ViewPosInterpolated3D", BF)!.SetValue(rd, cam.PositionInterpolated.Double);
        rdField.FieldType.GetField("ViewDirection", BF)!.SetValue(rd, cam.Direction.XY.Double);
        rdField.SetValue(renderer, rd);

        var buildVis = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("BuildStaticVisibility", BF)!;
        var isCellVis = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("IsRenderBlockEntitiesVisible", BF)!;
        var isEntOcc = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("IsEntityOccludedByStaticVisibility", BF)!;
        buildVis.Invoke(renderer, [world, renderInfo]); // warm
        var swVisSame = Stopwatch.StartNew();
        for (int k = 0; k < 50; k++) buildVis.Invoke(renderer, [world, renderInfo]);
        swVisSame.Stop();
        // Also time moving camera (pos2D != prevPos2D)
        rdField.FieldType.GetField("ViewPosInterpolated", BF)!.SetValue(rd, cam.PositionInterpolated.XY.Double + new Vec2D(4.0, 2.0));
        rdField.SetValue(renderer, rd);
        var swVisMove = Stopwatch.StartNew();
        for (int k = 0; k < 50; k++) buildVis.Invoke(renderer, [world, renderInfo]);
        swVisMove.Stop();
        rdField.FieldType.GetField("ViewPosInterpolated", BF)!.SetValue(rd, cam.PositionInterpolated.XY.Double);
        rdField.SetValue(renderer, rd);
        buildVis.Invoke(renderer, [world, renderInfo]);

        bool hasVis = (bool)typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_hasStaticVisibility", BF)!.GetValue(renderer)!;
        int visSecCount = 0;
        var vsc = (int[])typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_visibleSubsectorCheck", BF)!.GetValue(renderer)!;
        int visStamp = (int)typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_staticVisCheckCount", BF)!.GetValue(renderer)!;
        for (int i = 0; i < vsc.Length; i++) if (vsc[i] == visStamp) visSecCount++;

        var rb = world.RenderBlockmap;
        var maxDist = 32768.0; // matches user config render.maxdistance = 0 (unlimited)
        var it = rb.CreateBoxIteration(new Helion.Geometry.Boxes.Box2D(pPos.X, pPos.Y, maxDist));
        int cellsInBox = 0, cellsWithEnts = 0, cellsPassedVis = 0, dynSectorNodes = 0, dynSideCount = 0;
        int entsWalked = 0, entsInvis = 0, entsBehind = 0, entsTooFar = 0, entsStaticOcc = 0, entsRendered = 0;
        int entsRenderedTransparent = 0, entsRenderedShadow = 0, entsOutsideFovWide = 0;
        var renderedByClass = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var invisByClass = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var viewDir = cam.Direction.XY.Double;
        var occludePos = pPos.XY + Vec2D.UnitCircle(world.Player.AngleRadians + Math.PI) * 32.0;

        var blockInView = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("BlockInView", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                cellsInBox++;
                if (!(bool)blockInView.Invoke(null, [bx, by, rb.Dimension, rb.Origin, occludePos, viewDir])!)
                    continue;
                int idx = by * it.Width + bx;
                var secList = rb.DynamicSectors[idx];
                if (secList != null) { for (var n = secList.Head; n != null; n = n.Next) dynSectorNodes++; }
                var sideArr = rb.DynamicSides[idx];
                if (sideArr != null) dynSideCount += sideArr.Length;
                var head = rb.HeadRenderEntities[idx];
                if (head == null) continue;
                cellsWithEnts++;
                if (hasVis && !(bool)isCellVis.Invoke(renderer, [idx, bx, by, rb.Dimension, rb.Origin])!)
                    continue;
                cellsPassedVis++;
                for (var e = head; e != null; e = e.RenderBlockNext)
                {
                    entsWalked++;
                    string cn = e.Definition.Name;
                    bool invis = e.FrameState.Frame.IsInvisible || e.Flags.Invisible() || e.Flags.NoSector() || e.RenderStyle == Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.None;
                    if (invis) { entsInvis++; invisByClass[cn] = invisByClass.GetValueOrDefault(cn) + 1; continue; }
                    double dot = (e.Position.X - occludePos.X) * viewDir.X + (e.Position.Y - occludePos.Y) * viewDir.Y;
                    if (dot < 0) { entsBehind++; continue; }
                    double ddx = e.Position.X - pPos.X, ddy = e.Position.Y - pPos.Y;
                    if (ddx * ddx + ddy * ddy > maxDist * maxDist) { entsTooFar++; continue; }
                    if (hasVis && (bool)isEntOcc.Invoke(renderer, [e])!) { entsStaticOcc++; continue; }
                    entsRendered++;
                    double cross = Math.Abs((e.Position.X - occludePos.X) * viewDir.Y - (e.Position.Y - occludePos.Y) * viewDir.X);
                    if (cross > dot * 1.8 + 128.0) entsOutsideFovWide++;
                    renderedByClass[cn] = renderedByClass.GetValueOrDefault(cn) + 1;
                    if (e.Alpha < 1f || e.RenderStyle != Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Normal)
                        entsRenderedTransparent++;
                    if (e.Flags.IsMonster() || e.Flags.Solid() || e.Flags.Special())
                        entsRenderedShadow++;
                }
            }
        }
        Console.WriteLine($"\n  RENDER TRAVERSAL (BuildStaticVis same={swVisSame.Elapsed.TotalMilliseconds / 50.0:F2}ms move={swVisMove.Elapsed.TotalMilliseconds / 50.0:F2}ms hasVis={hasVis} visSectors={visSecCount}/{world.Sectors.Count}):");
        Console.WriteLine($"    Cells: inBox={cellsInBox} withEnts={cellsWithEnts} passedVis={cellsPassedVis} dynSectorNodes={dynSectorNodes} dynSides={dynSideCount}");
        Console.WriteLine($"    Ents: walked={entsWalked} invis={entsInvis} behind={entsBehind} far={entsTooFar} staticOcc={entsStaticOcc} RENDERED={entsRendered} (transp={entsRenderedTransparent}, shadowCand={entsRenderedShadow}, outFovWide={entsOutsideFovWide})");
        Console.WriteLine("    Top 15 RENDERED classes:");
        foreach (var kv in renderedByClass.OrderByDescending(k => k.Value).Take(15))
            Console.WriteLine($"      {kv.Key,-34}: {kv.Value,5}");
        Console.WriteLine("    Top 10 WALKED-BUT-INVISIBLE classes:");
        foreach (var kv in invisByClass.OrderByDescending(k => k.Value).Take(10))
            Console.WriteLine($"      {kv.Key,-34}: {kv.Value,5}");

        // Dynamic lights + HUD overlay timing
        var swLights = Stopwatch.StartNew();
        int dynLightCount = 0;
        for (int k = 0; k < 200; k++)
            dynLightCount = Helion.Render.Renderer.GetDynamicPointLights(world.Player, cam).Count;
        swLights.Stop();
        Console.WriteLine($"  DYN LIGHTS (200f): {swLights.Elapsed.TotalMilliseconds / 200.0:F4}ms/f (active={dynLightCount} total={world.EntityManager.DynamicLightEntities.Count})");

        var dummyDrawer = new NoopScreenDrawer();
        var viewPos = new ZScriptVec3(pPos.X, pPos.Y, pPos.Z + world.Player.ViewZ);
        rt.RenderOverlay(dummyDrawer, viewPos, 0, 0, 0, 1.0, world.Player, 1);
        var swHud = Stopwatch.StartNew();
        long hudAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 20; k++)
            rt.RenderOverlay(dummyDrawer, viewPos, 0, 0, 0, 1.0, world.Player, 1);
        long hudAlloc = GC.GetAllocatedBytesForCurrentThread() - hudAlloc0;
        swHud.Stop();
        Console.WriteLine($"  HUD RenderOverlay (20f): {swHud.Elapsed.TotalMilliseconds / 20.0:F3}ms/f ({hudAlloc / (1024.0 * 20.0):F1}KB/f)");

        // Inspect EVERY entity with TickingScriptInventoryCount > 0 (why Inv(4) took 1.06ms!)
        var fltd = rt.Program.FindClass("FLineTraceData");
        Console.WriteLine($"  FLineTraceData: IsStruct={fltd?.IsStruct} IsPoolable={fltd?.IsPoolableLocalStruct()}");
        var mba = rt.Program.FindClass("MonsterBeamAim");
        if (mba != null)
        {
            var jitField = typeof(Helion.ZScript.Runtime.VmFunction).GetField("JitCode", BF);
            var ccField = typeof(Helion.ZScript.Runtime.VmFunction).GetField("CallCount", BF);
            var jqField = typeof(Helion.ZScript.Runtime.VmFunction).GetField("JitQueued", BF);
            foreach (var mn in new[] { "DoEffect", "PB_DoVisualRail", "PB_DrawRailFx" })
            {
                var mm = mba.FindMethod(mn);
                if (mm?.Bytecode == null) continue;
                int newObjs = 0, pooled = 0;
                var opCounts = new Dictionary<Helion.ZScript.Runtime.VmOpcode, int>();
                foreach (var ins in mm.Bytecode.Code)
                {
                    opCounts[ins.Op] = opCounts.GetValueOrDefault(ins.Op) + 1;
                    if (ins.Op == Helion.ZScript.Runtime.VmOpcode.NewObj)
                    {
                        newObjs++;
                        if (ins.U16 < mm.Bytecode.RefConsts.Length && mm.Bytecode.RefConsts[ins.U16] is ZScriptPooledStructSpec) pooled++;
                    }
                }
                Console.WriteLine($"  MonsterBeamAim.{mn}: len={mm.Bytecode.Code.Length} HasJit={jitField?.GetValue(mm.Bytecode) != null} CallCnt={ccField?.GetValue(mm.Bytecode)} JitQueued={jqField?.GetValue(mm.Bytecode)} NewObj={newObjs}(pooled={pooled}) ops={string.Join(",", opCounts.OrderByDescending(k => k.Value).Take(12).Select(k => $"{k.Key}:{k.Value}"))}");
                if (mn == "PB_DoVisualRail")
                {
                    // Print loop tail (last 40 opcodes)
                    int startK = Math.Max(0, mm.Bytecode.Code.Length - 45);
                    for (int k = startK; k < mm.Bytecode.Code.Length; k++)
                    {
                        var ins = mm.Bytecode.Code[k];
                        string rinfo = (ins.Op is Helion.ZScript.Runtime.VmOpcode.CallStatic or Helion.ZScript.Runtime.VmOpcode.CallSuper) && ins.A < mm.Bytecode.RefConsts.Length
                            ? $" ref={mm.Bytecode.RefConsts[ins.A]}"
                            : "";
                        Console.WriteLine($"      [VR {k,3}] {ins.Op,-16} A={ins.A} B={ins.B} C={ins.C} U16={ins.U16}{rinfo}");
                    }
                    Console.WriteLine($"      NumLocalA={mm.Bytecode.NumLocalA} ParamBindings={string.Join(",", mm.Bytecode.ParamBindings.Select(p => $"{p.Kind}:{p.RegIndex}"))}");
                }
                if (mn == "PB_DrawRailFx")
                {
                    for (int k = 0; k < mm.Bytecode.Code.Length; k++)
                    {
                        var ins = mm.Bytecode.Code[k];
                        string rinfo = (ins.Op is Helion.ZScript.Runtime.VmOpcode.CallStatic or Helion.ZScript.Runtime.VmOpcode.CallSuper) && ins.A < mm.Bytecode.RefConsts.Length
                            ? $" ref={mm.Bytecode.RefConsts[ins.A]}"
                            : (ins.Op == Helion.ZScript.Runtime.VmOpcode.NewObj && ins.U16 < mm.Bytecode.RefConsts.Length ? $" ref={mm.Bytecode.RefConsts[ins.U16]}" : "");
                        Console.WriteLine($"      [{k,2}] {ins.Op,-16} A={ins.A} B={ins.B} C={ins.C} U16={ins.U16}{rinfo}");
                    }
                    bool jitOk = ZScriptVm.EnsureJitCompiled(mm.Bytecode);
                    Console.WriteLine($"      EnsureJitCompiled(PB_DrawRailFx) => {jitOk}");
                }
            }
        }
        Console.WriteLine("  TICKING SCRIPT INVENTORY ENTITIES:");
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.TickingScriptInventoryCount <= 0) continue;
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            rt.TickEntityInventory(e);
            double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            long da = GC.GetAllocatedBytesForCurrentThread() - a0;
            var items = new List<string>();
            if (e.ScriptInventory != null)
            {
                foreach (var itObj in e.ScriptInventory)
                {
                    if (itObj.IsDestroyed) continue;
                    var dmMethod = itObj.Class.FindMethod("DoEffect");
                    var tkMethod = itObj.Class.FindMethod("Tick");
                    items.Add($"{itObj.Class.Name}(do={dmMethod?.Owner.Name},tk={tkMethod?.Owner.Name})");
                }
            }
            Console.WriteLine($"    Owner={e.Definition.Name} (id={e.Id}, plr={e.IsPlayer}, cnt={e.TickingScriptInventoryCount}): {dm:F3}ms alloc={da/1024.0:F1}KB | items=[{string.Join(", ", items)}]");
        }

        // Count rendered entities that have 3D models bound
        int modelRendered = 0;
        var modelClasses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in renderedByClass)
        {
            var def = world.EntityManager.DefinitionComposer.GetByName(kv.Key);
            if (def != null && archives.Models.HasModelForEntityDef(def.Id))
            {
                modelRendered += kv.Value;
                modelClasses[kv.Key] = kv.Value;
            }
        }
        Console.WriteLine($"  RENDERED 3D-MODEL ENTITIES: {modelRendered} ({string.Join(", ", modelClasses.OrderByDescending(k => k.Value).Take(10).Select(k => $"{k.Key}={k.Value}"))})");

        // 10-pass per-class playsim breakdown
        var scriptByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var physByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var frameByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var actionByName = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var actionNames = new Dictionary<Helion.World.Entities.Definition.States.EntityActionFunctions.ActionFunction, string>();
        foreach (var kv in Helion.World.Entities.Definition.States.EntityActionFunctions.AllActionFunctions)
            actionNames.TryAdd(kv.Value, kv.Key);

        double totScript = 0, totPhys = 0, totFrame = 0, totInv = 0, totEv = 0;
        int cScript = 0, cPhys = 0, cFrame = 0, cInv = 0;
        const int samplePasses = 10;
        for (int p = 0; p < samplePasses; p++)
        {
            SimulateVisibilityPass();
            var activeSnapshot = new List<Entity>(world.EntityManager.ActiveTickCount + 256);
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
                    rt.TickEntity(e);
                    long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                    double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    totScript += dm; cScript++;
                    var cur = scriptByClass.GetValueOrDefault(defName);
                    scriptByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                }
                else
                {
                    if (!e.CanSkipStationaryPhysics())
                    {
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        world.PhysicsManager.Move(e);
                        long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                        double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        totPhys += dm; cPhys++;
                        var cur = physByClass.GetValueOrDefault(defName);
                        physByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                    }
                    if (!e.IsDisposed)
                    {
                        var nextFn = e.FrameState.Frame.NextFrame.ActionFunction;
                        string fnName = nextFn != null && actionNames.TryGetValue(nextFn, out var n) ? n : "(none)";
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        e.FrameState.TickEntity(e);
                        long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                        double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        totFrame += dm; cFrame++;
                        var cur = frameByClass.GetValueOrDefault(defName);
                        frameByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                        var acur = actionByName.GetValueOrDefault(fnName);
                        actionByName[fnName] = (acur.cnt + 1, acur.ms + dm, acur.bytes + da);
                    }
                }
                if (!e.IsDisposed && e.TickingScriptInventoryCount > 0)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    rt.TickEntityInventory(e);
                    totInv += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    cInv++;
                }
            }
            long te0 = Stopwatch.GetTimestamp();
            rt.Events.OnWorldTick();
            totEv += (Stopwatch.GetTimestamp() - te0) * 1000.0 / Stopwatch.Frequency;
        }

        Console.WriteLine($"\n  AVG PER PASS ({samplePasses} passes): ScriptTick({cScript / samplePasses})={totScript / samplePasses:F2}ms | Phys({cPhys / samplePasses})={totPhys / samplePasses:F2}ms | Frame({cFrame / samplePasses})={totFrame / samplePasses:F2}ms | Inv({cInv / samplePasses})={totInv / samplePasses:F2}ms | Events={totEv / samplePasses:F2}ms");
        Console.WriteLine("  Top 15 ScriptTick by ms/tic:");
        foreach (var kv in scriptByClass.OrderByDescending(k => k.Value.ms).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top 15 NonScriptPhys by ms/tic:");
        foreach (var kv in physByClass.OrderByDescending(k => k.Value.ms).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top 15 NonScriptFrame by ms/tic:");
        foreach (var kv in frameByClass.OrderByDescending(k => k.Value.ms).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top 12 NonScript NextAction by ms/tic:");
        foreach (var kv in actionByName.OrderByDescending(k => k.Value.ms).Take(12))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");

        var activeByClass = new Dictionary<string, (int tot, int vel, int msl, int scr, int dead)>(StringComparer.OrdinalIgnoreCase);
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer || !e.IsTickActive) continue;
            string cn = e.Definition.Name;
            var cur = activeByClass.GetValueOrDefault(cn);
            bool hv = e.Velocity.X != 0 || e.Velocity.Y != 0 || e.Velocity.Z != 0;
            activeByClass[cn] = (cur.tot + 1, cur.vel + (hv ? 1 : 0), cur.msl + (e.Flags.Missile() ? 1 : 0),
                cur.scr + ((e.Definition.HasScriptTickOverride && !e.ScriptTickQuiescent) ? 1 : 0), cur.dead + (e.IsDead() ? 1 : 0));
        }
        Console.WriteLine("  Top 20 Active Classes by Count:");
        foreach (var kv in activeByClass.OrderByDescending(k => k.Value.tot).Take(20))
            Console.WriteLine($"    {kv.Key,-34}: tot={kv.Value.tot,5} vel={kv.Value.vel,5} msl={kv.Value.msl,5} scr={kv.Value.scr,5} dead={kv.Value.dead,4}");
    }

    [Fact(Skip = "Manual performance benchmark requiring local Cosmogenesis.wad, Project_Brutality-0.4.1.zip, and savegame25.hsg",
          DisplayName = "Profile savegame25 cave switch horde hotspots")]
    public void ProfileSavegame25CaveSwitchHotspots()
    {
        string savePath = @"C:\Users\Alexander\Saved Games\Helion\savegame25.hsg";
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
        world.Player.Flags.SetInvulnerable();

        Console.WriteLine($"LOADED savegame25: Map={mapName} PlayerPos=({world.Player.Position.X:F1},{world.Player.Position.Y:F1},{world.Player.Position.Z:F1}) Ent={world.EntityManager.EntityCount} Active={world.EntityManager.ActiveTickCount} TotalMonsters={world.LevelStats.TotalMonsters} Kills={world.LevelStats.KillCount}");

        // Find the cave switch linedef nearest to the player / cave interior (-5472, -9056)
        Helion.World.Geometry.Lines.Line? bestSwitch = null;
        double bestDistSq = double.MaxValue;
        var searchCenter = new Vec2D(-5472, -9056);
        foreach (var line in world.Lines)
        {
            if (line.Special == null || line.Special.LineSpecialType == Helion.Maps.Specials.ZDoom.ZDoomLineSpecialType.None)
                continue;
            if ((line.Flags.Activations & Helion.Maps.Specials.LineActivations.UseLine) == 0)
                continue;
            var mid = (line.Segment.Start + line.Segment.End) * 0.5;
            double dx = mid.X - searchCenter.X, dy = mid.Y - searchCenter.Y;
            double d2 = dx * dx + dy * dy;
            if (d2 < 3000 * 3000)
                Console.WriteLine($"  Candidate switch line={line.Id} pos=({mid.X:F0},{mid.Y:F0}) special={line.Special.LineSpecialType} args=({line.Args.Arg0},{line.Args.Arg1},{line.Args.Arg2}) activated={line.Activated} dist={Math.Sqrt(d2):F0}");
            if (!line.Activated && d2 < bestDistSq)
            {
                bestDistSq = d2;
                bestSwitch = line;
            }
        }

        bestSwitch.Should().NotBeNull("must find unactivated cave switch near (-5472, -9056)");
        var swLine = bestSwitch!;
        var swMid = (swLine.Segment.Start + swLine.Segment.End) * 0.5;
        var swDir = (swLine.Segment.End - swLine.Segment.Start).Unit();
        // Front side normal in Doom is right-hand normal (dy, -dx)
        var swNormal = new Vec2D(swDir.Y, -swDir.X);
        var standPos2D = swMid + swNormal * 28.0;
        var standSector = world.ToSubsector(standPos2D.X, standPos2D.Y).Sector;
        world.Player.UnlinkFromWorld();
        world.Player.Position = new Vec3D(standPos2D.X, standPos2D.Y, standSector.Floor.Z);
        world.Player.PrevPosition = world.Player.Position;
        world.Player.AngleRadians = Math.Atan2(swMid.Y - standPos2D.Y, swMid.X - standPos2D.X);
        world.PhysicsManager.LinkToWorld(world.Player);
        bool usedOk = world.EntityUse(world.Player);
        Console.WriteLine($"FLIPPED CAVE SWITCH line={swLine.Id} special={swLine.Special.LineSpecialType} usedOk={usedOk} lineActivated={swLine.Activated} playerAt=({standPos2D.X:F0},{standPos2D.Y:F0},{standSector.Floor.Z:F0})");
        // Turn back around toward the cave arena so we face the incoming horde!
        world.Player.AngleRadians = Math.Atan2(standPos2D.Y - swMid.Y, standPos2D.X - swMid.X);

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
                    if (e.VisualOnlyScriptInventoryCount > 0 && !e.IsTickActive)
                        e.WakeForTick();
                }
            }
        }

        // Phase A: Track 350 ticks (10 seconds) after switch flip to catch spawn spikes AND full horde combat
        const int totalTicks = 350;
        var tickMs = new List<double>(totalTicks);
        double sumEntity = 0, sumPlayer = 0;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(true);

        for (int i = 0; i < totalTicks; i++)
        {
            world.Player.Health = 999999;
            SimulateVisibilityPass();
            profiler.ResetTimers();
            int ec0 = world.EntityManager.EntityCount;
            int act0 = world.EntityManager.ActiveTickCount;
            int tg0 = GC.CollectionCount(0), tg1 = GC.CollectionCount(1), tg2 = GC.CollectionCount(2);
            long ta0 = GC.GetTotalAllocatedBytes(true);

            var sw = Stopwatch.StartNew();
            world.Tick();
            sw.Stop();

            double tms = sw.Elapsed.TotalMilliseconds;
            tickMs.Add(tms);
            sumEntity += profiler.World.TickEntity.FrameMilliseconds;
            sumPlayer += profiler.World.TickPlayer.FrameMilliseconds;

            if (tms >= 20.0 || Math.Abs(world.EntityManager.EntityCount - ec0) >= 30 || i % 35 == 0)
            {
                Console.WriteLine($"  [t{i,3}] tot={tms,6:F2}ms | TickEnt={profiler.World.TickEntity.FrameMilliseconds,5:F2}ms Plr={profiler.World.TickPlayer.FrameMilliseconds,4:F2}ms | Ent={world.EntityManager.EntityCount}({world.EntityManager.EntityCount - ec0:+#;-#;0}) Act={world.EntityManager.ActiveTickCount}({world.EntityManager.ActiveTickCount - act0:+#;-#;0}) Wh={world.EntityManager.TickWheelCount} Idle={world.EntityManager.IdleLookSleepCount} Q={rt.TickQuiescentEntityCount} | GC=({GC.CollectionCount(0)-tg0},{GC.CollectionCount(1)-tg1},{GC.CollectionCount(2)-tg2}) Alloc={(GC.GetTotalAllocatedBytes(true)-ta0)/1024.0:F0}KB | Kills={world.LevelStats.KillCount}/{world.LevelStats.TotalMonsters}");
            }
        }

        long allocAfter = GC.GetTotalAllocatedBytes(true);
        var sorted = tickMs.OrderBy(x => x).ToList();
        var steady = tickMs.Skip(105).OrderBy(x => x).ToList();
        Console.WriteLine($"\n=== SAVEGAME25 CAVE SWITCH SUMMARY ({totalTicks} ticks) ===");
        Console.WriteLine($"  ALL 350t:    Avg={sorted.Average():F2}ms P50={sorted[sorted.Count / 2]:F2}ms P95={sorted[(int)(sorted.Count * 0.95)]:F2}ms Max={sorted[^1]:F2}ms | TickEnt={sumEntity / totalTicks:F2}ms | Alloc={(allocAfter - allocBefore) / (1024.0 * totalTicks):F1}KB/t | GC=(+{GC.CollectionCount(0)-g0}/+{GC.CollectionCount(1)-g1}/+{GC.CollectionCount(2)-g2})");
        Console.WriteLine($"  STEADY t105+:Avg={steady.Average():F2}ms P50={steady[steady.Count / 2]:F2}ms P95={steady[(int)(steady.Count * 0.95)]:F2}ms Max={steady[^1]:F2}ms (35Hz=28.57ms)");
        Console.WriteLine($"  Ent={world.EntityManager.EntityCount} Act={world.EntityManager.ActiveTickCount} Wh={world.EntityManager.TickWheelCount} Idle={world.EntityManager.IdleLookSleepCount} Q={rt.TickQuiescentEntityCount} DynLights={world.EntityManager.DynamicLightEntities.Count} Decals={world.Decals?.Count ?? 0} Particles={world.Particles.Count} Thinkers={rt.Thinkers.Thinkers.Count}");

        // Inspect TickWheel and ActiveTick composition by class
        var wheelByClass = new Dictionary<string, (int cnt, int dead, int monster, int scriptOv, int quiescent, int curNeg1, long sumCurTick)>(StringComparer.OrdinalIgnoreCase);
        var actByClass = new Dictionary<string, (int cnt, int dead, int monster, int scriptOv, int quiescent, int curNeg1)>(StringComparer.OrdinalIgnoreCase);
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.Definition == null) continue;
            string nm = e.Definition.Name;
            if (e.IsInTickWheel)
            {
                var c = wheelByClass.GetValueOrDefault(nm);
                int ct = e.FrameState.CurrentTick;
                wheelByClass[nm] = (c.cnt + 1, c.dead + (e.IsDead() ? 1 : 0), c.monster + (e.Flags.IsMonster() ? 1 : 0), c.scriptOv + (e.Definition.HasScriptTickOverride ? 1 : 0), c.quiescent + (e.ScriptTickQuiescent ? 1 : 0), c.curNeg1 + (ct == -1 ? 1 : 0), c.sumCurTick + Math.Max(0, ct));
            }
            else if (e.IsTickActive)
            {
                var c = actByClass.GetValueOrDefault(nm);
                actByClass[nm] = (c.cnt + 1, c.dead + (e.IsDead() ? 1 : 0), c.monster + (e.Flags.IsMonster() ? 1 : 0), c.scriptOv + (e.Definition.HasScriptTickOverride ? 1 : 0), c.quiescent + (e.ScriptTickQuiescent ? 1 : 0), c.curNeg1 + (e.FrameState.CurrentTick == -1 ? 1 : 0));
            }
        }
        Console.WriteLine("  Top 15 TickWheel classes:");
        foreach (var kv in wheelByClass.OrderByDescending(k => k.Value.cnt).Take(15))
            Console.WriteLine($"    WH {kv.Key,-34}: cnt={kv.Value.cnt,5} dead={kv.Value.dead,5} mon={kv.Value.monster,5} scr={kv.Value.scriptOv,5} q={kv.Value.quiescent,5} t-1={kv.Value.curNeg1,5} avgCurT={kv.Value.sumCurTick / (double)kv.Value.cnt:F1}");
        Console.WriteLine("  Top 15 ActiveTick classes:");
        foreach (var kv in actByClass.OrderByDescending(k => k.Value.cnt).Take(15))
            Console.WriteLine($"    AC {kv.Key,-34}: cnt={kv.Value.cnt,5} dead={kv.Value.dead,5} mon={kv.Value.monster,5} scr={kv.Value.scriptOv,5} q={kv.Value.quiescent,5} t-1={kv.Value.curNeg1,5}");

        // 10-pass per-class playsim breakdown at peak cave horde
        var scriptByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var physByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var frameByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var actionByName = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var actionNames = new Dictionary<Helion.World.Entities.Definition.States.EntityActionFunctions.ActionFunction, string>();
        foreach (var kv in Helion.World.Entities.Definition.States.EntityActionFunctions.AllActionFunctions)
            actionNames.TryAdd(kv.Value, kv.Key);

        double totScript = 0, totPhys = 0, totFrame = 0, totInv = 0, totEv = 0;
        int cScript = 0, cPhys = 0, cFrame = 0, cInv = 0;
        const int samplePasses = 10;
        for (int p = 0; p < samplePasses; p++)
        {
            SimulateVisibilityPass();
            var activeSnapshot = new List<Entity>(world.EntityManager.ActiveTickCount + 256);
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
                    rt.TickEntity(e);
                    long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                    double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    totScript += dm; cScript++;
                    var cur = scriptByClass.GetValueOrDefault(defName);
                    scriptByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                }
                else
                {
                    if (!e.CanSkipStationaryPhysics())
                    {
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        world.PhysicsManager.Move(e);
                        long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                        double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        totPhys += dm; cPhys++;
                        var cur = physByClass.GetValueOrDefault(defName);
                        physByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                    }
                    if (!e.IsDisposed)
                    {
                        var nextFn = e.FrameState.Frame.NextFrame.ActionFunction;
                        string fnName = nextFn != null && actionNames.TryGetValue(nextFn, out var n) ? n : "(none)";
                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        long t0 = Stopwatch.GetTimestamp();
                        e.FrameState.TickEntity(e);
                        long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                        double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        totFrame += dm; cFrame++;
                        var cur = frameByClass.GetValueOrDefault(defName);
                        frameByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                        var acur = actionByName.GetValueOrDefault(fnName);
                        actionByName[fnName] = (acur.cnt + 1, acur.ms + dm, acur.bytes + da);
                    }
                }
                if (!e.IsDisposed && e.TickingScriptInventoryCount > 0)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    rt.TickEntityInventory(e);
                    totInv += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    cInv++;
                }
            }
            long te0 = Stopwatch.GetTimestamp();
            rt.Events.OnWorldTick();
            totEv += (Stopwatch.GetTimestamp() - te0) * 1000.0 / Stopwatch.Frequency;
        }

        Console.WriteLine($"\n  AVG PER PASS ({samplePasses} passes): ScriptTick({cScript / samplePasses})={totScript / samplePasses:F2}ms | Phys({cPhys / samplePasses})={totPhys / samplePasses:F2}ms | Frame({cFrame / samplePasses})={totFrame / samplePasses:F2}ms | Inv({cInv / samplePasses})={totInv / samplePasses:F2}ms | Events={totEv / samplePasses:F2}ms");
        Console.WriteLine("  Top 15 ScriptTick by ms/tic:");
        foreach (var kv in scriptByClass.OrderByDescending(k => k.Value.ms).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top 15 NonScriptPhys by ms/tic:");
        foreach (var kv in physByClass.OrderByDescending(k => k.Value.ms).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top 15 NonScriptFrame by ms/tic:");
        foreach (var kv in frameByClass.OrderByDescending(k => k.Value.ms).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");
        Console.WriteLine("  Top 12 NonScript NextAction by ms/tic:");
        foreach (var kv in actionByName.OrderByDescending(k => k.Value.ms).Take(12))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt / (double)samplePasses,6:F1} ms={kv.Value.ms / samplePasses,6:F2} alloc={kv.Value.bytes / (1024.0 * samplePasses),6:F1}KB");

        // Also benchmark HUD ZScript RenderOverlay + ZScriptHudScreenDrawer using real CapturingHudContextProxy
        var hudProxy = new Helion.Tests.Unit.ZScript.ZDoomHudSystemTests.CapturingHudContextProxy(archives, 1110, 870);
        var hudDrawer = new Helion.ZScript.UI.ZScriptHudScreenDrawer(hudProxy, 870, rt);
        var viewPos = new ZScriptVec3(world.Player.Position.X, world.Player.Position.Y, world.Player.Position.Z + world.Player.ViewZ);
        rt.RenderOverlay(hudDrawer, viewPos, 0, 0, 0, 1.0, world.Player, 1); // warm
        var swHud = Stopwatch.StartNew();
        long ha0 = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 20; k++)
        {
            hudProxy.ImageDraws.Clear();
            hudProxy.TextDraws.Clear();
            rt.RenderOverlay(hudDrawer, viewPos, 0, 0, 0, 1.0, world.Player, 1);
        }
        long ha1 = GC.GetAllocatedBytesForCurrentThread();
        swHud.Stop();
        Console.WriteLine($"\n  HUD ZScriptHudScreenDrawer (20f): {swHud.Elapsed.TotalMilliseconds / 20.0:F3}ms/f | Alloc={(ha1 - ha0) / (1024.0 * 20.0):F1}KB/f | imgDraws={hudProxy.ImageDraws.Count} textDraws={hudProxy.TextDraws.Count}");
        var pathDraws = hudProxy.ImageDraws.Where(d => d.Image.Contains('/') || d.Image.Contains('\\')).Select(d => d.Image).Distinct().ToList();
        Console.WriteLine($"  HUD full-path image draws ({pathDraws.Count}): [{string.Join(", ", pathDraws.Take(15))}]");
    }

    [Fact(DisplayName = "Manual profile savegame29 PB041_Voxels_Addon_v1.3 hotspots", Skip = "Manual local benchmark requiring savegame29.hsg, Project Brutality, PB041_Voxels_Addon_v1.3.pk3, and Cosmogenesis")]
    public void ProfileSavegame29PbVoxelsHotspots()
    {
        string savePath = @"C:\Users\Alexander\Saved Games\Helion\savegame29.hsg";
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        string? pbVoxPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "PB041_Voxels_Addon_v1.3.pk3"));
        string? cosmoPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Cosmogenesis.wad"));
        if (!File.Exists(savePath) || doom2Path == null || pbPath == null || pbVoxPath == null || cosmoPath == null)
            return;

        var config = WorldAllocator.CreateConfig();
        config.Render.Voxels.Set(true);
        config.SlowTick.Enabled.Set(true);
        config.SlowTick.Distance.Set(2500);
        config.SlowTick.ChaseMultiplier.Set(4);
        config.SlowTick.LookMultiplier.Set(2);
        config.SlowTick.TracerMultiplier.Set(4);
        config.SlowTick.ChaseFailureSkipCount.Set(4);

        var swLoad = Stopwatch.StartNew();
        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pbPath, pbVoxPath, cosmoPath], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
        double archiveLoadMs = swLoad.Elapsed.TotalMilliseconds;

        var swWorld = Stopwatch.StartNew();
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
        double worldLoadMs = swWorld.Elapsed.TotalMilliseconds;
        var rt = world.ZScriptRuntime!;
        world.Player.Flags.SetInvulnerable();

        Console.WriteLine($"LOADED savegame29: ArchiveLoad={archiveLoadMs:F0}ms WorldLoad={worldLoadMs:F0}ms | Voxels={archives.Voxels.Voxels.Count} | Map={mapName} Pos=({world.Player.Position.X:F1},{world.Player.Position.Y:F1},{world.Player.Position.Z:F1}) Yaw={world.Player.AngleRadians * 180 / Math.PI:F1}deg");
        Console.WriteLine($"  Entities={world.EntityManager.EntityCount} Active={world.EntityManager.ActiveTickCount} Wheel={world.EntityManager.TickWheelCount} Idle={world.EntityManager.IdleLookSleepCount} Q={rt.TickQuiescentEntityCount} Thinkers={rt.Thinkers.Thinkers.Count} Kills={world.LevelStats.KillCount}/{world.LevelStats.TotalMonsters}");

        // Check PbVoxPostTicker bytecode for pure ThinkerIterator optimization (BeginPurePass call)
        var postTickerCls = rt.Program.FindClass("PbVoxPostTicker");
        var postTickerTick = postTickerCls?.FindMethod("Tick");
        bool hasPureIter = postTickerTick?.Bytecode?.RefConsts.OfType<Helion.ZScript.Runtime.ZScriptMethodInfo>()
            .Any(m => m.Name.Contains("PurePass", StringComparison.OrdinalIgnoreCase)) == true;
        Console.WriteLine($"  PbVoxPostTicker.Tick: exists={postTickerTick != null} hasPureIter={hasPureIter} codeLen={postTickerTick?.Bytecode?.Code.Length ?? 0}");

        // Check AttachedInventory buckets for PbVox tokens via reflection
        var bucketsField = typeof(ZScriptWorldRuntime).GetField("m_attachedInventoryByClass",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var isTickQField = typeof(Helion.ZScript.Runtime.ZScriptObject).GetField("IsTickQuiescent",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        void DumpBuckets(string prefix)
        {
            if (bucketsField?.GetValue(rt) is System.Collections.IDictionary dict)
            {
                foreach (System.Collections.DictionaryEntry de in dict)
                {
                    if (de.Key is Helion.ZScript.Runtime.ZScriptClass kcls &&
                        (kcls.Name.StartsWith("PbVox", StringComparison.OrdinalIgnoreCase) ||
                         kcls.Name.StartsWith("DxpVox", StringComparison.OrdinalIgnoreCase)))
                    {
                        var val = de.Value!;
                        var actList = val.GetType().GetField("Active")?.GetValue(val) as System.Collections.ICollection;
                        var qList = val.GetType().GetField("Quiescent")?.GetValue(val) as System.Collections.ICollection;
                        Console.WriteLine($"  {prefix} Bucket {kcls.Name,-28}: Active={actList?.Count ?? -1,6} Quiescent={qList?.Count ?? -1,6}");
                    }
                }
            }
        }
        DumpBuckets("INIT");

        // Check Spin/Rotate inventory entities' ticking status
        int spinTotal = 0, spinQuiescent = 0, rotTotal = 0, rotQuiescent = 0, smoothTotal = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.ScriptInventory == null) continue;
            for (int j = 0; j < e.ScriptInventory.Count; j++)
            {
                var item = e.ScriptInventory[j];
                if (item.IsDestroyed) continue;
                bool isQ = isTickQField != null && (bool)isTickQField.GetValue(item)!;
                if (item.Class.Name.Equals("PbVoxSpinPlugin", StringComparison.OrdinalIgnoreCase))
                {
                    spinTotal++;
                    if (isQ) spinQuiescent++;
                }
                else if (item.Class.Name.Equals("PbVoxRotateToCameraPlugin", StringComparison.OrdinalIgnoreCase))
                {
                    rotTotal++;
                    if (isQ) rotQuiescent++;
                }
                else if (item.Class.Name.Equals("PbVoxSmoothToken", StringComparison.OrdinalIgnoreCase))
                {
                    smoothTotal++;
                }
            }
        }
        Console.WriteLine($"  Entity ScriptInventory: PbVoxSmoothToken={smoothTotal} | PbVoxSpinPlugin={spinTotal} (Q={spinQuiescent}) | PbVoxRotateToCameraPlugin={rotTotal} (Q={rotQuiescent})");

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
                    if (e.VisualOnlyScriptInventoryCount > 0 && !e.IsTickActive)
                        e.WakeForTick();
                }
            }
        }

        // Run 140 ticks (4 seconds) profiling per-tick playsim + Thinkers.TickAll
        const int totalTicks = 140;
        var tickMs = new List<double>(totalTicks);
        double sumEnt = 0, sumPlr = 0;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(true);

        for (int i = 0; i < totalTicks; i++)
        {
            world.Player.Health = 999999;
            SimulateVisibilityPass();
            profiler.ResetTimers();
            long ta0 = GC.GetTotalAllocatedBytes(true);
            var sw = Stopwatch.StartNew();
            world.Tick();
            sw.Stop();
            double tms = sw.Elapsed.TotalMilliseconds;
            tickMs.Add(tms);
            sumEnt += profiler.World.TickEntity.FrameMilliseconds;
            sumPlr += profiler.World.TickPlayer.FrameMilliseconds;

            if (i < 5 || i % 20 == 0 || tms >= 20.0)
            {
                Console.WriteLine($"  [t{i,3}] tot={tms,6:F2}ms | TickEnt={profiler.World.TickEntity.FrameMilliseconds,5:F2}ms Plr={profiler.World.TickPlayer.FrameMilliseconds,4:F2}ms | Ent={world.EntityManager.EntityCount} Act={world.EntityManager.ActiveTickCount} Wh={world.EntityManager.TickWheelCount} Q={rt.TickQuiescentEntityCount} | Alloc={(GC.GetTotalAllocatedBytes(true)-ta0)/1024.0:F0}KB");
            }
        }
        DumpBuckets("POST140");
        var isVisOnlyField = typeof(Helion.ZScript.Runtime.ZScriptObject).GetField("IsVisualOrientationOnly",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        int postSpinVisOnly = 0, postSpinActive = 0, postRotVisOnly = 0, postRotActive = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.ScriptInventory == null) continue;
            for (int j = 0; j < e.ScriptInventory.Count; j++)
            {
                var item = e.ScriptInventory[j];
                if (item.IsDestroyed) continue;
                bool vo = isVisOnlyField != null && (bool)isVisOnlyField.GetValue(item)!;
                if (item.Class.Name.Equals("PbVoxSpinPlugin", StringComparison.OrdinalIgnoreCase))
                {
                    if (vo) postSpinVisOnly++;
                    if (e.IsTickActive) postSpinActive++;
                }
                else if (item.Class.Name.Equals("PbVoxRotateToCameraPlugin", StringComparison.OrdinalIgnoreCase))
                {
                    if (vo) postRotVisOnly++;
                    if (e.IsTickActive) postRotActive++;
                }
            }
        }
        Console.WriteLine($"  POST140 VisualOnly: Spin={postSpinVisOnly}/{spinTotal} (EntityActive={postSpinActive}) | RotateToCam={postRotVisOnly}/{rotTotal} (EntityActive={postRotActive})");
        var jitCodeField = typeof(Helion.ZScript.Runtime.VmFunction).GetField("JitCode",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        var callCntField = typeof(Helion.ZScript.Runtime.VmFunction).GetField("CallCount",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        foreach (var (cn, mn) in new[] { ("PbVoxSpinPlugin", "DoEffect"), ("PbVoxStatics", "HasCheelloPlugin"), ("PbVoxStatics", "IsActivePbvpModel"), ("PbVoxConfig", "SpinningPickups"), ("PbVoxConfig", "ShouldSyncVoxelDoom"), ("PbVoxConfig", "HasVoxelDoom"), ("PbVoxConfig", "IsPbvpModelsOn") })
        {
            var m = rt.Program.FindClass(cn)?.FindMethod(mn);
            var bc = m?.Bytecode;
            bool hasJit = bc != null && jitCodeField?.GetValue(bc) != null;
            int calls = bc != null && callCntField?.GetValue(bc) is int cc ? cc : -1;
            Console.WriteLine($"  JIT {cn}.{mn}: codeLen={bc?.Code.Length ?? -1} jit={hasJit} calls={calls}");
        }
        Console.WriteLine($"  CVars: V5_MODELS={rt.GetCVar("V5_MODELS")?.BoolValue} pbvox_sync={rt.GetCVar("pbvox_sync_voxeldoom")?.BoolValue} pbvox_spin={rt.GetCVar("pbvox_spinningpickups")?.IntValue}");
        var actByCls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
            if (!e.IsDisposed && e.IsTickActive && !e.IsPlayer)
                actByCls[e.Definition.Name] = actByCls.GetValueOrDefault(e.Definition.Name) + 1;
        Console.WriteLine("  Top Active classes: " + string.Join(", ", actByCls.OrderByDescending(k => k.Value).Take(12).Select(k => $"{k.Key}={k.Value}")));

        long allocAfter = GC.GetTotalAllocatedBytes(true);
        var sorted = tickMs.OrderBy(x => x).ToList();
        var steady = tickMs.Skip(20).OrderBy(x => x).ToList();
        Console.WriteLine($"\n=== SAVEGAME29 PLAYSIM SUMMARY ({totalTicks} ticks) ===");
        Console.WriteLine($"  ALL:    Avg={sorted.Average():F2}ms P50={sorted[sorted.Count / 2]:F2}ms P95={sorted[(int)(sorted.Count * 0.95)]:F2}ms Max={sorted[^1]:F2}ms | TickEnt={sumEnt / totalTicks:F2}ms | Alloc={(allocAfter - allocBefore) / (1024.0 * totalTicks):F1}KB/t | GC=(+{GC.CollectionCount(0)-g0}/+{GC.CollectionCount(1)-g1}/+{GC.CollectionCount(2)-g2})");
        Console.WriteLine($"  STEADY: Avg={steady.Average():F2}ms P50={steady[steady.Count / 2]:F2}ms P95={steady[(int)(steady.Count * 0.95)]:F2}ms Max={steady[^1]:F2}ms");

        // Measure Thinkers.TickAll (including PbVoxPostTicker), Events.OnWorldTick, TickEntityInventory breakdown over 10 passes
        const int passes = 10;
        double sumThinkers = 0, sumEvents = 0, sumInvTick = 0;
        long bytesThinkers = 0, bytesInv = 0;
        var invByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var thinkerByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);

        for (int p = 0; p < passes; p++)
        {
            SimulateVisibilityPass();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            rt.Events.OnWorldTick();
            sumEvents += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

            // Per-thinker timing
            for (int ti = 0; ti < rt.Thinkers.Thinkers.Count; ti++)
            {
                var th = rt.Thinkers.Thinkers[ti];
                if (th.IsDestroyed || !th.Class.HasCustomTick || th.Class.CachedTickMethod == null) continue;
                long ta = GC.GetAllocatedBytesForCurrentThread();
                long tt = Stopwatch.GetTimestamp();
                rt.Vm.InvokeMethod(th.Class.CachedTickMethod, th, ReadOnlySpan<Helion.ZScript.Runtime.ZScriptValue>.Empty);
                double dm = (Stopwatch.GetTimestamp() - tt) * 1000.0 / Stopwatch.Frequency;
                long da = GC.GetAllocatedBytesForCurrentThread() - ta;
                sumThinkers += dm;
                bytesThinkers += da;
                var cur = thinkerByClass.GetValueOrDefault(th.Class.Name);
                thinkerByClass[th.Class.Name] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
            }

            // Per-entity ticking inventory breakdown
            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || !e.IsTickActive || e.IsInTickWheel) continue;
                if (e.TickingScriptInventoryCount > 0 && e.ScriptInventory != null)
                {
                    for (int ji = 0; ji < e.ScriptInventory.Count; ji++)
                    {
                        var item = e.ScriptInventory[ji];
                        bool isQ = isTickQField != null && (bool)isTickQField.GetValue(item)!;
                        if (item.IsDestroyed || isQ) continue;
                        var doEff = item.Class.CachedDoEffectMethod;
                        var tk = item.Class.CachedTickMethod;
                        if (doEff == null && tk == null) continue;
                        long ia = GC.GetAllocatedBytesForCurrentThread();
                        long it = Stopwatch.GetTimestamp();
                        if (doEff != null) rt.Vm.InvokeMethod(doEff, item, ReadOnlySpan<Helion.ZScript.Runtime.ZScriptValue>.Empty);
                        if (!item.IsDestroyed && tk != null) rt.Vm.InvokeMethod(tk, item, ReadOnlySpan<Helion.ZScript.Runtime.ZScriptValue>.Empty);
                        double dm = (Stopwatch.GetTimestamp() - it) * 1000.0 / Stopwatch.Frequency;
                        long da = GC.GetAllocatedBytesForCurrentThread() - ia;
                        sumInvTick += dm;
                        bytesInv += da;
                        var cur = invByClass.GetValueOrDefault(item.Class.Name);
                        invByClass[item.Class.Name] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
                    }
                }
            }
        }
        Console.WriteLine($"\n  ZScript Breakdown ({passes} passes): Events={sumEvents / passes:F2}ms | Thinkers={sumThinkers / passes:F2}ms ({bytesThinkers / (1024.0 * passes):F1}KB) | InvTick={sumInvTick / passes:F2}ms ({bytesInv / (1024.0 * passes):F1}KB)");
        foreach (var kv in thinkerByClass.OrderByDescending(k => k.Value.ms).Take(10))
            Console.WriteLine($"    Thinker {kv.Key,-30}: cnt={kv.Value.cnt / (double)passes,5:F1} ms={kv.Value.ms / passes,6:F2} alloc={kv.Value.bytes / (1024.0 * passes),6:F1}KB");
        foreach (var kv in invByClass.OrderByDescending(k => k.Value.ms).Take(10))
            Console.WriteLine($"    InvItem {kv.Key,-30}: cnt={kv.Value.cnt / (double)passes,6:F1} ms={kv.Value.ms / passes,6:F2} alloc={kv.Value.bytes / (1024.0 * passes),6:F1}KB");

        // Voxel rendering workload analysis in player's current field of view
        double cosY = Math.Cos(world.Player.AngleRadians);
        double sinY = Math.Sin(world.Player.AngleRadians);
        var pPos2 = world.Player.Position;
        VoxelRenderer.ComputeLodDistances(1920, out double baseLod1, out double baseFar);
        int totalInView = 0, voxelInView = 0, voxelDeadInView = 0, voxelLiveInView = 0, voxelItemInView = 0, voxelDynamicInView = 0;
        int lod0Cnt = 0, lod1Cnt = 0, lod2Cnt = 0, lod3Cnt = 0, farFallbackCnt = 0;
        long totalLod0Tris = 0, totalSelectedTris = 0;
        var uniqueMeshesInView = new HashSet<int>();
        var voxelByClass = new Dictionary<string, (int cnt, int dead, long tris, int lod0, int lod1, int lod2, int lod3)>(StringComparer.OrdinalIgnoreCase);

        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer) continue;
            double dx = e.Position.X - pPos2.X;
            double dy = e.Position.Y - pPos2.Y;
            double distSq = dx * dx + dy * dy;
            if (distSq > 6000.0 * 6000.0) continue;
            double dot = dx * cosY + dy * sinY;
            if (dot < -64.0) continue;
            totalInView++;

            var fr = e.FrameState.Frame;
            int sprIdx = e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : fr.SpriteIndex;
            int frIdx = e.ScriptFrame >= 0 ? e.ScriptFrame : fr.Frame;
            var vdef = archives.Voxels.GetVoxel(sprIdx, frIdx);
            if (vdef == null) continue;

            voxelInView++;
            if (e.IsDead()) voxelDeadInView++;
            else if (e.Flags.IsMonster()) voxelLiveInView++;
            else voxelItemInView++;

            var cm = vdef.Data.CachedMesh;
            var lm = vdef.Data.CachedLodMesh;
            var l2m = vdef.Data.CachedLod2Mesh;
            var l3m = vdef.Data.CachedLod3Mesh;
            int t0 = cm != null ? cm.Indices.Length / 3 : 0;
            int t1 = lm != null ? lm.Indices.Length / 3 : t0;
            int t2 = l2m != null ? l2m.Indices.Length / 3 : t1;
            int t3 = l3m != null ? l3m.Indices.Length / 3 : t2;
            totalLod0Tris += t0;
            uniqueMeshesInView.Add(vdef.VoxelId);

            double actorScale = Math.Max(e.Scale.X > 0 ? e.Scale.X : 1.0, e.Scale.Y > 0 ? e.Scale.Y : 1.0) * vdef.Scale;
            VoxelRenderer.ComputeEffectiveLodDistances(1920, 1.0, actorScale, t0, Math.Max(voxelInView, 963),
                out double lod1D, out double lod2D, out double farD);
            double lod3D = lod2D * 1.55;

            int selTris;
            int c0 = 0, c1 = 0, c2 = 0, c3 = 0;
            if (distSq > farD * farD && !vdef.UseActorRoll && !vdef.PitchFromMomentum)
            {
                farFallbackCnt++;
                selTris = 0;
            }
            else if (distSq > lod3D * lod3D && l3m != null)
            {
                lod3Cnt++; c3 = 1; selTris = t3;
            }
            else if (distSq > lod2D * lod2D && l2m != null)
            {
                lod2Cnt++; c2 = 1; selTris = t2;
            }
            else if (distSq > lod1D * lod1D && lm != null)
            {
                lod1Cnt++; c1 = 1; selTris = t1;
            }
            else
            {
                lod0Cnt++; c0 = 1; selTris = t0;
            }
            totalSelectedTris += selTris;

            bool dyn = (e.Flags.Dropped() ? vdef.DroppedSpin : vdef.PlacedSpin) != 0 ||
                       vdef.PitchFromMomentum ||
                       ((e.RenderFlags & (int)ZScriptRenderFlags.InterpolateAngles) != 0 &&
                        (e.AngleRadians != e.PrevAngleRadians || e.PitchRadians != e.PrevPitchRadians || e.RollRadians != e.PrevRollRadians));
            if (dyn) voxelDynamicInView++;

            string cname = e.Definition.Name;
            var vc = voxelByClass.GetValueOrDefault(cname);
            voxelByClass[cname] = (vc.cnt + 1, vc.dead + (e.IsDead() ? 1 : 0), vc.tris + selTris, vc.lod0 + c0, vc.lod1 + c1, vc.lod2 + c2, vc.lod3 + c3);
        }

        Console.WriteLine($"\n=== SAVEGAME29 VOXEL RENDER WORKLOAD (forward hemisphere <=6000u) ===");
        Console.WriteLine($"  EntitiesInView={totalInView} | VoxelsInView={voxelInView} (liveMon={voxelLiveInView}, dead={voxelDeadInView}, items/other={voxelItemInView}, dynOrient={voxelDynamicInView})");
        Console.WriteLine($"  UniqueVoxelMeshes={uniqueMeshesInView.Count} | LOD0={lod0Cnt} LOD1={lod1Cnt} LOD2={lod2Cnt} LOD3={lod3Cnt} FarFallback={farFallbackCnt}");
        Console.WriteLine($"  Triangles: RawLOD0={totalLod0Tris:N0} | EffectiveSelected={totalSelectedTris:N0}");
        Console.WriteLine("  Top 15 Voxel Classes by Effective Triangles:");
        foreach (var kv in voxelByClass.OrderByDescending(k => k.Value.tris).Take(15))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt,4} (dead={kv.Value.dead,4}) tris={kv.Value.tris,10:N0} (L0={kv.Value.lod0},L1={kv.Value.lod1},L2={kv.Value.lod2},L3={kv.Value.lod3})");
    }

    [Fact(DisplayName = "Profile savegame31 pillar-switch dense battle hotspots", Skip = "Manual performance benchmark requiring local WADs and user savegame31.hsg")]
    public void ProfileSavegame31PillarSwitchBattle()
    {
        string savePath = @"C:\Users\Alexander\Saved Games\Helion\savegame31.hsg";
        string? doom2Path = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "doom2.wad"));
        string? pbPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Project_Brutality-0.4.1.zip"));
        string? voxPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "PB041_Voxels_Addon_v3.0.pk3"));
        string? cosmoPath = DoomExpLanguageAndDecorateTests.FindRepoFile(Path.Combine("Wads", "Cosmogenesis.wad"));
        if (!File.Exists(savePath) || doom2Path == null || pbPath == null || voxPath == null || cosmoPath == null)
        {
            Console.WriteLine($"SKIP: missing file save={File.Exists(savePath)} vox={voxPath}");
            return;
        }

        var config = WorldAllocator.CreateConfig();
        config.Render.Voxels.Set(true);
        config.SlowTick.Enabled.Set(true);
        config.SlowTick.Distance.Set(2500);
        config.SlowTick.ChaseMultiplier.Set(4);
        config.SlowTick.LookMultiplier.Set(2);
        config.SlowTick.TracerMultiplier.Set(4);
        config.SlowTick.ChaseFailureSkipCount.Set(4);

        var swLoad = Stopwatch.StartNew();
        var audio = new MockAudioSystem();
        using var archives = new ArchiveCollection(new FilesystemArchiveLocator(), config, new DataCache());
        var iwad = new Wad(new EntryPath(doom2Path), new IndexGenerator())
        {
            ArchiveType = ArchiveType.IWAD,
            IWadInfo = IWadInfo.GetIWadInfo(IWadType.Doom2),
        };
        archives.Load([pbPath, voxPath, cosmoPath], iwad: null, iwadOverride: iwad, checkGameConfArchives: false).Should().BeTrue();
        double archiveLoadMs = swLoad.Elapsed.TotalMilliseconds;

        var swWorld = Stopwatch.StartNew();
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
        double worldLoadMs = swWorld.Elapsed.TotalMilliseconds;
        var rt = world.ZScriptRuntime!;

        Console.WriteLine($"LOADED savegame31: ArchiveLoad={archiveLoadMs:F0}ms WorldLoad={worldLoadMs:F0}ms | Voxels={archives.Voxels.Voxels.Count} | Map={mapName} Pos=({world.Player.Position.X:F1},{world.Player.Position.Y:F1},{world.Player.Position.Z:F1}) Yaw={world.Player.AngleRadians * 180.0 / Math.PI:F1}deg");
        Console.WriteLine($"  Entities={world.EntityManager.EntityCount} Active={world.EntityManager.ActiveTickCount} Wheel={world.EntityManager.TickWheelCount} Kills={world.LevelStats.KillCount}/{world.LevelStats.TotalMonsters}");

        // Find all shootable or switch lines near player!
        var pPos0 = world.Player.Position;
        var nearbySpecialLines = new List<(Helion.World.Geometry.Lines.Line Line, double Dist)>();
        for (int i = 0; i < world.Lines.Count; i++)
        {
            var ln = world.Lines[i];
            if (!ln.HasSpecial) continue;
            var mid = (ln.Segment.Start + ln.Segment.End) * 0.5;
            double dx = mid.X - pPos0.X;
            double dy = mid.Y - pPos0.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist <= 1200.0)
                nearbySpecialLines.Add((ln, dist));
        }
        nearbySpecialLines.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        Console.WriteLine($"  Nearby special lines (<=1200u): {nearbySpecialLines.Count}");
        foreach (var (ln, dist) in nearbySpecialLines.Take(20))
        {
            var mid = (ln.Segment.Start + ln.Segment.End) * 0.5;
            Console.WriteLine($"    Line#{ln.Id} dist={dist:F0} mid=({mid.X:F0},{mid.Y:F0}) act={ln.Flags.Activations} spec={ln.Special.LineSpecialType} tag={ln.SectorTag} args=[{ln.Args.Arg0},{ln.Args.Arg1},{ln.Args.Arg2}] activated={ln.Activated}");
        }

        // Trigger the nearest shootable (Hitscan/ImpactLine) switch line(s) in front of the player!
        int triggered = 0;
        foreach (var (ln, dist) in nearbySpecialLines)
        {
            if ((ln.Flags.Activations & (Helion.Maps.Specials.LineActivations.Hitscan | Helion.Maps.Specials.LineActivations.ImpactLine)) != 0 && !ln.Activated && dist <= 900.0)
            {
                bool ok = world.ActivateSpecialLine(world.Player, ln, Helion.World.Physics.ActivationContext.HitscanImpactsWall, 0, 0);
                Console.WriteLine($"  >>> Triggered shootable switch Line#{ln.Id} (dist={dist:F0}, spec={ln.Special.LineSpecialType}, tag={ln.SectorTag}): ok={ok}");
                triggered++;
                break;
            }
        }
        if (triggered == 0)
        {
            foreach (var (ln, dist) in nearbySpecialLines)
            {
                if ((ln.Flags.Activations & (Helion.Maps.Specials.LineActivations.Hitscan | Helion.Maps.Specials.LineActivations.ImpactLine)) != 0)
                {
                    bool ok = world.ActivateSpecialLine(world.Player, ln, Helion.World.Physics.ActivationContext.HitscanImpactsWall, 0, 0);
                    Console.WriteLine($"  >>> Fallback triggered shootable Line#{ln.Id} (dist={dist:F0}): ok={ok}");
                    break;
                }
            }
        }

        world.Player.Flags.SetInvulnerable();
        world.Player.Health = 999999;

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
                if (distSq > 6000.0 * 6000.0) continue;
                double dot = dx * cosYaw + dy * sinYaw;
                if (dot >= -64.0)
                {
                    e.RenderDistanceSquared = distSq;
                    e.LastRenderGametick = gt;
                    if (e.VisualOnlyScriptInventoryCount > 0 && !e.IsTickActive)
                        e.WakeForTick();
                }
            }
        }

        // Fire a sound/noise alert after 20 ticks (simulating shooting the switch) so monsters wake up!
        const int totalTicks = 260;
        var tickMs = new List<double>(totalTicks);
        var seenVoxelIds = new HashSet<int>();
        int newVoxelsAfterT20 = 0;
        double sumEnt = 0;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(true);

        const System.Reflection.BindingFlags BF0 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var wheelHeadsField0 = typeof(EntityManager).GetField("m_tickWheelHeads", BF0);
        var wheelNextField0 = typeof(Entity).GetField("TickWheelNext", BF0);
        var wheelTickProp0 = typeof(EntityManager).GetProperty("WheelTick", BF0);
        for (int i = 0; i < totalTicks; i++)
        {
            world.Player.Health = 999999;
            if (i == 1 || i == 40 || i == 90)
                world.NoiseAlert(world.Player, world.Player);
            SimulateVisibilityPass();
            int preWheelBucket = 0;
            if (wheelHeadsField0?.GetValue(world.EntityManager) is Entity?[] wh0 && wheelNextField0 != null && wheelTickProp0 != null)
            {
                int nextSlot = ((int)wheelTickProp0.GetValue(world.EntityManager)! + 1) & (wh0.Length - 1);
                for (var we = wh0[nextSlot]; we != null; we = (Entity?)wheelNextField0.GetValue(we)) preWheelBucket++;
            }
            profiler.ResetTimers();
            long ta0 = GC.GetTotalAllocatedBytes(true);
            var sw = Stopwatch.StartNew();
            world.Tick();
            sw.Stop();
            double tms = sw.Elapsed.TotalMilliseconds;
            tickMs.Add(tms);
            sumEnt += profiler.World.TickEntity.FrameMilliseconds;

            // Track newly appearing voxel models during the battle! (Note: world.Tick() incremented Gametick by 1.)
            if (i == 0 || i == 20 || i == 60 || i == 120 || i == 180 || i == 240)
            {
                int newlySeen = 0;
                int expectedRenderGt = world.Gametick - 1;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.IsDisposed || e.IsPlayer || e.LastRenderGametick != expectedRenderGt) continue;
                    var fr = e.FrameState.Frame;
                    int sIdx = e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : fr.SpriteIndex;
                    int fIdx = e.ScriptFrame >= 0 ? e.ScriptFrame : fr.Frame;
                    var vd = archives.Voxels.GetVoxel(sIdx, fIdx);
                    if (vd != null && seenVoxelIds.Add(vd.VoxelId))
                    {
                        newlySeen++;
                        if (i >= 20) newVoxelsAfterT20++;
                    }
                }
                if (newlySeen > 0)
                    Console.WriteLine($"    [vox t{i,3}] newlySeenMeshes=+{newlySeen} (totalSeen={seenVoxelIds.Count})");
            }

            if (i < 5 || i % 20 == 0 || tms >= 28.0)
            {
                int awakeMon = 0, missiles = 0;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.IsDisposed || e.IsPlayer) continue;
                    if (e.Flags.Missile()) missiles++;
                    else if (e.Flags.IsMonster() && !e.IsDead() && e.Target() != null) awakeMon++;
                }
                Console.WriteLine($"  [t{i,3}] tot={tms,6:F2}ms | TickEnt={profiler.World.TickEntity.FrameMilliseconds,5:F2}ms (WhBkt={preWheelBucket,4}) | Ent={world.EntityManager.EntityCount} Act={world.EntityManager.ActiveTickCount} Wh={world.EntityManager.TickWheelCount} Idle={world.EntityManager.IdleLookSleepCount} Awake={awakeMon} Msl={missiles} Q={rt.TickQuiescentEntityCount} | Alloc={(GC.GetTotalAllocatedBytes(true)-ta0)/1024.0:F0}KB");
            }
        }

        long allocAfter = GC.GetTotalAllocatedBytes(true);
        var steady = tickMs.Skip(80).OrderBy(x => x).ToList();
        Console.WriteLine($"\n=== SAVEGAME31 POST-SWITCH BATTLE SUMMARY (t80..t{totalTicks - 1}) ===");
        Console.WriteLine($"  STEADY: Avg={steady.Average():F2}ms P50={steady[steady.Count / 2]:F2}ms P95={steady[(int)(steady.Count * 0.95)]:F2}ms Max={steady[^1]:F2}ms | Alloc={(allocAfter - allocBefore) / (1024.0 * totalTicks):F1}KB/t | GC=(+{GC.CollectionCount(0)-g0}/+{GC.CollectionCount(1)-g1}/+{GC.CollectionCount(2)-g2})");
        Console.WriteLine($"  NewVoxelMeshesAfterT20={newVoxelsAfterT20} TotalSeenVoxelMeshes={seenVoxelIds.Count}");

        // Inspect TickWheel bucket distribution & ActiveTickHead exact contents at peak battle!
        const System.Reflection.BindingFlags BF = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var wheelField = typeof(EntityManager).GetField("m_tickWheelHeads", BF);
        var wheelNextField = typeof(Entity).GetField("TickWheelNext", BF);
        var actNextField = typeof(Entity).GetField("ActiveTickNext", BF);
        if (wheelField?.GetValue(world.EntityManager) is Entity?[] wheelHeads && wheelNextField != null)
        {
            int maxBkt = 0, maxBktIdx = -1, nonEmptyBkts = 0, sumBkt = 0;
            for (int b = 0; b < wheelHeads.Length; b++)
            {
                int c = 0;
                for (var we = wheelHeads[b]; we != null; we = (Entity?)wheelNextField.GetValue(we)) c++;
                if (c > 0) nonEmptyBkts++;
                sumBkt += c;
                if (c > maxBkt) { maxBkt = c; maxBktIdx = b; }
            }
            Console.WriteLine($"  TickWheel: count={world.EntityManager.TickWheelCount} sum={sumBkt} nonEmptyBkts={nonEmptyBkts}/{wheelHeads.Length} maxBucket={maxBkt} (slot={maxBktIdx})");
            if (maxBktIdx >= 0)
            {
                var maxBktClasses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var we = wheelHeads[maxBktIdx]; we != null; we = (Entity?)wheelNextField.GetValue(we))
                    maxBktClasses[we.Definition.Name] = maxBktClasses.GetValueOrDefault(we.Definition.Name) + 1;
                Console.WriteLine("    Top classes in largest TickWheel bucket: " + string.Join(", ", maxBktClasses.OrderByDescending(k => k.Value).Take(8).Select(k => $"{k.Key}={k.Value}")));
            }
        }

        // Measure 5 real world.Tick() calls vs sub-components and count spawns/disposals/wheel drains!
        var nextIdField = typeof(EntityManager).GetField("m_id", BF);
        int id0 = nextIdField != null ? (int)nextIdField.GetValue(world.EntityManager)! : 0;
        double realTickSum = 0, realTickEntSum = 0;
        for (int k = 0; k < 10; k++)
        {
            SimulateVisibilityPass();
            profiler.ResetTimers();
            var swk = Stopwatch.StartNew();
            world.Tick();
            swk.Stop();
            realTickSum += swk.Elapsed.TotalMilliseconds;
            realTickEntSum += profiler.World.TickEntity.FrameMilliseconds;
        }
        int id1 = nextIdField != null ? (int)nextIdField.GetValue(world.EntityManager)! : 0;
        Console.WriteLine($"  10-tick real post-peak: Tot={realTickSum / 10.0:F2}ms TickEnt={realTickEntSum / 10.0:F2}ms Spawns/tic={(id1 - id0) / 10.0:F1} Active={world.EntityManager.ActiveTickCount} Wheel={world.EntityManager.TickWheelCount} DynLights={world.EntityManager.DynamicLightEntities.Count} Particles={world.Particles.Count} Decals={world.Decals?.Count ?? 0}");

        // Compare ActiveTickHead traversal vs Head scan and dump top active classes!
        var actClasses = new Dictionary<string, (int tot, int vel, int msl, int scr, int dead, int q, int inv)>(StringComparer.OrdinalIgnoreCase);
        int activeChainCount = 0;
        for (var e = world.EntityManager.ActiveTickHead; e != null; e = (Entity?)actNextField!.GetValue(e))
        {
            activeChainCount++;
            if (e.IsDisposed || e.IsPlayer) continue;
            string cn = e.Definition.Name;
            var cur = actClasses.GetValueOrDefault(cn);
            bool hv = e.Velocity.X != 0 || e.Velocity.Y != 0 || e.Velocity.Z != 0;
            actClasses[cn] = (cur.tot + 1, cur.vel + (hv ? 1 : 0), cur.msl + (e.Flags.Missile() ? 1 : 0),
                cur.scr + ((e.Definition.HasScriptTickOverride && !e.ScriptTickQuiescent) ? 1 : 0),
                cur.dead + (e.IsDead() ? 1 : 0), cur.q + (e.ScriptTickQuiescent ? 1 : 0),
                cur.inv + (e.TickingScriptInventoryCount > 0 ? 1 : 0));
        }
        Console.WriteLine($"  ActiveTickHead chain={activeChainCount} (ActiveTickCount={world.EntityManager.ActiveTickCount}) — Top 20 Active Classes:");
        foreach (var kv in actClasses.OrderByDescending(k => k.Value.tot).Take(20))
            Console.WriteLine($"    {kv.Key,-34}: tot={kv.Value.tot,5} vel={kv.Value.vel,5} msl={kv.Value.msl,5} scr={kv.Value.scr,4} dead={kv.Value.dead,4} q={kv.Value.q,4} inv={kv.Value.inv,4}");

        // Render traversal & shadow waste diagnostics using LegacyWorldRenderer's real BuildStaticVisibility!
        var renderer = (Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer));
        GC.SuppressFinalize(renderer);
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_viewClipper", BF)!.SetValue(renderer, new Helion.Render.OpenGL.Shared.World.ViewClipping.ViewClipper());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_viewClipperPrev", BF)!.SetValue(renderer, new Helion.Render.OpenGL.Shared.World.ViewClipping.ViewClipper());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_visibleSubsectorCheck", BF)!.SetValue(renderer, Array.Empty<int>());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_visibleRenderBlockCheck", BF)!.SetValue(renderer, Array.Empty<int>());
        typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_occlude", BF)!.SetValue(renderer, true);
        var pPosVis = world.Player.Position;
        var camVis = new Helion.Render.OpenGL.Shared.OldCamera(
            pPosVis.Float + new Vec3F(0, 0, (float)world.Player.ViewZ),
            pPosVis.Float + new Vec3F(0, 0, (float)world.Player.ViewZ),
            (float)world.Player.AngleRadians, (float)world.Player.PitchRadians);
        var rInfoVis = new Helion.Render.OpenGL.Shared.RenderInfo
        {
            Camera = camVis,
            Config = config.Render,
            Viewport = new Helion.Geometry.Rectangle(0, 0, 1280, 720),
            ViewerEntity = world.Player,
            ViewSector = world.Player.Sector
        };
        rInfoVis.Uniforms.MvpNoPitch = Helion.Render.Renderer.CalculateMvpMatrix(rInfoVis, onlyXY: true);
        var rdField = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_renderData", BF)!;
        object rd = Activator.CreateInstance(rdField.FieldType)!;
        rdField.FieldType.GetField("ViewPos3D", BF)!.SetValue(rd, camVis.Position.Double);
        rdField.FieldType.GetField("ViewPosInterpolated", BF)!.SetValue(rd, camVis.PositionInterpolated.XY.Double);
        rdField.FieldType.GetField("ViewPosInterpolated3D", BF)!.SetValue(rd, camVis.PositionInterpolated.Double);
        rdField.FieldType.GetField("ViewDirection", BF)!.SetValue(rd, camVis.Direction.XY.Double);
        rdField.SetValue(renderer, rd);
        var buildVis = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("BuildStaticVisibility", BF)!;
        var isCellVis = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("IsRenderBlockEntitiesVisible", BF)!;
        var isEntOcc = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("IsEntityOccludedByStaticVisibility", BF)!;
        var blockInView = typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetMethod("BlockInView", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var swVis = Stopwatch.StartNew();
        for (int r = 0; r < 10; r++) buildVis.Invoke(renderer, [world, rInfoVis]);
        swVis.Stop();
        bool hasVis = (bool)typeof(Helion.Render.OpenGL.Renderers.Legacy.World.LegacyWorldRenderer).GetField("m_hasStaticVisibility", BF)!.GetValue(renderer)!;
        var rb = world.RenderBlockmap;
        var itRb = rb.CreateBoxIteration(new Helion.Geometry.Boxes.Box2D(pPosVis.X, pPosVis.Y, 32768.0));
        var viewDir = camVis.Direction.XY.Double;
        var occludePos = pPosVis.XY + Vec2D.UnitCircle(world.Player.AngleRadians + Math.PI) * 32.0;
        int cInBox = 0, cWithEnt = 0, cPassVis = 0, eWalk = 0, eInvis = 0, eBehind = 0, eOcc = 0, eVis = 0;
        int eVisVoxel = 0, eVisSprite = 0, voxShadowEligible = 0, voxShadowWasted = 0;
        var distinctSpriteKeys = new HashSet<long>();
        var distinctVoxelShadowKeys = new HashSet<long>();
        var swIter = Stopwatch.StartNew();
        for (int by = itRb.BlockStartY; by <= itRb.BlockEndY; by++)
        {
            for (int bx = itRb.BlockStartX; bx <= itRb.BlockEndX; bx++)
            {
                cInBox++;
                if (!(bool)blockInView.Invoke(null, [bx, by, rb.Dimension, rb.Origin, occludePos, viewDir])!) continue;
                int idx = by * itRb.Width + bx;
                var head = rb.HeadRenderEntities[idx];
                if (head == null) continue;
                cWithEnt++;
                if (hasVis && !(bool)isCellVis.Invoke(renderer, [idx, bx, by, rb.Dimension, rb.Origin])!) continue;
                cPassVis++;
                for (var e = head; e != null; e = e.RenderBlockNext)
                {
                    eWalk++;
                    if (e.FrameState.Frame.IsInvisible || e.Flags.Invisible() || e.Flags.NoSector() || e.RenderStyle == Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.None)
                    { eInvis++; continue; }
                    if ((e.Position.X - occludePos.X) * viewDir.X + (e.Position.Y - occludePos.Y) * viewDir.Y < 0)
                    { eBehind++; continue; }
                    if (hasVis && (bool)isEntOcc.Invoke(renderer, [e])!)
                    { eOcc++; continue; }
                    eVis++;
                    double ddx = e.Position.X - pPosVis.X, ddy = e.Position.Y - pPosVis.Y;
                    e.RenderDistanceSquared = ddx * ddx + ddy * ddy;
                    var fr = e.FrameState.Frame;
                    int sIdx = e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : fr.SpriteIndex;
                    int fIdx = e.ScriptFrame >= 0 ? e.ScriptFrame : fr.Frame;
                    var vd = archives.Voxels.GetVoxel(sIdx, fIdx);
                    if (vd != null)
                    {
                        eVisVoxel++;
                        bool elig = Helion.Render.OpenGL.Renderers.Legacy.World.Entities.EntityRenderer.ShouldRenderSpriteShadow(
                            e, Helion.Util.Configs.Components.SpriteShadowMode.All, 1536.0 * 1536.0, false, false, true, e.RenderStyle);
                        if (elig) { voxShadowEligible++; distinctVoxelShadowKeys.Add(((long)sIdx << 8) | (uint)fIdx); }
                        else voxShadowWasted++;
                    }
                    else
                    {
                        eVisSprite++;
                        distinctSpriteKeys.Add(((long)sIdx << 8) | (uint)fIdx);
                    }
                }
            }
        }
        swIter.Stop();
        Console.WriteLine($"\n  RENDER TRAVERSAL SIM: BuildStaticVis={swVis.Elapsed.TotalMilliseconds / 10.0:F2}ms (hasVis={hasVis}) | IterBox={swIter.Elapsed.TotalMilliseconds:F2}ms (refl)");
        Console.WriteLine($"    Cells: inBox={cInBox} withEnt={cWithEnt} passVis={cPassVis} | Ents: walk={eWalk} invis={eInvis} behind={eBehind} occ={eOcc} VIS={eVis}");
        Console.WriteLine($"    VIS split: Voxels={eVisVoxel} (shadowElig={voxShadowEligible} [{distinctVoxelShadowKeys.Count} sprFrames], shadowWASTED={voxShadowWasted}) | Sprites={eVisSprite} ({distinctSpriteKeys.Count} distinct sprFrames)");

        // Detailed 1-pass playsim breakdown at peak battle!
        var swScript = new Stopwatch();
        var swInv = new Stopwatch();
        var swPhys = new Stopwatch();
        var swFrame = new Stopwatch();
        int cScript = 0, cInv = 0, cPhys = 0, cFrame = 0;
        var scriptByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var invByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
        var physByClass = new Dictionary<string, (int cnt, double ms, long bytes)>(StringComparer.OrdinalIgnoreCase);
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
                cScript++;
                var cur = scriptByClass.GetValueOrDefault(defName);
                scriptByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
            }
            else
            {
                if (!e.CanSkipStationaryPhysics())
                {
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    long t0 = Stopwatch.GetTimestamp();
                    swPhys.Start();
                    world.PhysicsManager.Move(e);
                    swPhys.Stop();
                    long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                    double dm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    cPhys++;
                    var cur = physByClass.GetValueOrDefault(defName);
                    physByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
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
                    cFrame++;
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
                cInv++;
                var cur = invByClass.GetValueOrDefault(defName);
                invByClass[defName] = (cur.cnt + 1, cur.ms + dm, cur.bytes + da);
            }
        }
        var swEv = Stopwatch.StartNew(); rt.Events.OnWorldTick(); swEv.Stop();
        var swTh = Stopwatch.StartNew(); rt.Thinkers.TickAll(rt.Vm); swTh.Stop();
        var cam = new Helion.Render.OpenGL.Shared.OldCamera(
            new Vec3F((float)world.Player.Position.X, (float)world.Player.Position.Y, (float)(world.Player.Position.Z + world.Player.ViewZ)),
            new Vec3F((float)world.Player.Position.X, (float)world.Player.Position.Y, (float)(world.Player.Position.Z + world.Player.ViewZ)),
            0f, 0f);
        var swLights = Stopwatch.StartNew();
        int activeLights = 0;
        for (int k = 0; k < 20; k++) activeLights = Helion.Render.Renderer.GetDynamicPointLights(world.Player, cam).Count;
        swLights.Stop();

        Console.WriteLine($"\n  1-PASS PEAK BREAKDOWN (Active={activeSnapshot.Count}): ScriptTick({cScript})={swScript.Elapsed.TotalMilliseconds:F2}ms | Phys({cPhys})={swPhys.Elapsed.TotalMilliseconds:F2}ms | Frame({cFrame})={swFrame.Elapsed.TotalMilliseconds:F2}ms | Inv({cInv})={swInv.Elapsed.TotalMilliseconds:F2}ms | Events={swEv.Elapsed.TotalMilliseconds:F2}ms | Thinkers={swTh.Elapsed.TotalMilliseconds:F2}ms | DynLights={swLights.Elapsed.TotalMilliseconds / 20.0:F3}ms (n={activeLights})");
        Console.WriteLine("  Top ScriptTick:");
        foreach (var kv in scriptByClass.OrderByDescending(k => k.Value.ms).Take(10))
            Console.WriteLine($"    {kv.Key,-30}: cnt={kv.Value.cnt,4} ms={kv.Value.ms,6:F2} alloc={kv.Value.bytes / 1024.0,6:F1}KB");
        Console.WriteLine("  Top NonScriptPhys:");
        foreach (var kv in physByClass.OrderByDescending(k => k.Value.ms).Take(10))
            Console.WriteLine($"    {kv.Key,-30}: cnt={kv.Value.cnt,4} ms={kv.Value.ms,6:F2} alloc={kv.Value.bytes / 1024.0,6:F1}KB");
        Console.WriteLine("  Top NonScriptFrame:");
        foreach (var kv in frameByClass.OrderByDescending(k => k.Value.ms).Take(10))
            Console.WriteLine($"    {kv.Key,-30}: cnt={kv.Value.cnt,4} ms={kv.Value.ms,6:F2} alloc={kv.Value.bytes / 1024.0,6:F1}KB");
        Console.WriteLine("  Top ScriptInv:");
        foreach (var kv in invByClass.OrderByDescending(k => k.Value.ms).Take(8))
            Console.WriteLine($"    {kv.Key,-30}: cnt={kv.Value.cnt,4} ms={kv.Value.ms,6:F2} alloc={kv.Value.bytes / 1024.0,6:F1}KB");

        // Voxel rendering workload in player's current forward hemisphere
        double cosY = Math.Cos(world.Player.AngleRadians);
        double sinY = Math.Sin(world.Player.AngleRadians);
        var pPos2 = world.Player.Position;
        int totalInView = 0, voxelInView = 0, voxelDeadInView = 0, voxelLiveInView = 0, voxelItemInView = 0, voxelDynamicInView = 0;
        int lod0Cnt = 0, lod1Cnt = 0, lod2Cnt = 0, lod3Cnt = 0, farFallbackCnt = 0;
        long totalLod0Tris = 0, totalSelectedTris = 0;
        var uniqueDrawBatches = new HashSet<(int VoxelId, byte Lod)>();
        var voxelByClass = new Dictionary<string, (int cnt, int dead, long tris, int lod0, int lod1, int lod2, int lod3)>(StringComparer.OrdinalIgnoreCase);

        // Two-pass so crowd count matches live renderer's m_prevVisibleVoxelCount
        int approxVisibleVoxels = 0;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer) continue;
            double dx = e.Position.X - pPos2.X, dy = e.Position.Y - pPos2.Y;
            if (dx * dx + dy * dy > 6000.0 * 6000.0 || dx * cosY + dy * sinY < -64.0) continue;
            var fr = e.FrameState.Frame;
            if (archives.Voxels.GetVoxel(e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : fr.SpriteIndex, e.ScriptFrame >= 0 ? e.ScriptFrame : fr.Frame) != null)
                approxVisibleVoxels++;
        }

        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer) continue;
            double dx = e.Position.X - pPos2.X, dy = e.Position.Y - pPos2.Y;
            double distSq = dx * dx + dy * dy;
            if (distSq > 6000.0 * 6000.0) continue;
            if (dx * cosY + dy * sinY < -64.0) continue;
            totalInView++;

            var fr = e.FrameState.Frame;
            int sprIdx = e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : fr.SpriteIndex;
            int frIdx = e.ScriptFrame >= 0 ? e.ScriptFrame : fr.Frame;
            var vdef = archives.Voxels.GetVoxel(sprIdx, frIdx);
            if (vdef == null) continue;

            voxelInView++;
            if (e.IsDead()) voxelDeadInView++;
            else if (e.Flags.IsMonster()) voxelLiveInView++;
            else voxelItemInView++;

            var cm = vdef.Data.CachedMesh;
            var lm = vdef.Data.CachedLodMesh;
            var l2m = vdef.Data.CachedLod2Mesh;
            var l3m = vdef.Data.CachedLod3Mesh;
            int t0 = cm != null ? cm.Indices.Length / 3 : 0;
            int t1 = lm != null ? lm.Indices.Length / 3 : t0;
            int t2 = l2m != null ? l2m.Indices.Length / 3 : t1;
            int t3 = l3m != null ? l3m.Indices.Length / 3 : t2;
            totalLod0Tris += t0;

            double actorScale = Math.Max(e.Scale.X > 0 ? e.Scale.X : 1.0, e.Scale.Y > 0 ? e.Scale.Y : 1.0) * vdef.Scale;
            double maxExtent = cm != null && cm.Indices.Length > 0
                ? Math.Max(cm.BoundsMax.X - cm.BoundsMin.X, Math.Max(cm.BoundsMax.Y - cm.BoundsMin.Y, cm.BoundsMax.Z - cm.BoundsMin.Z)) * actorScale
                : Math.Max(vdef.Data.PrimaryMip.SizeX, Math.Max(vdef.Data.PrimaryMip.SizeY, vdef.Data.PrimaryMip.SizeZ)) * actorScale;
            VoxelRenderer.ComputeEffectiveLodDistances(1920, 1.0, actorScale, t0, approxVisibleVoxels,
                out double lod1D, out double lod2D, out double farD, maxWorldExtent: maxExtent);
            double lod3D = lod2D * 1.55;

            int spin = e.Flags.Dropped() ? vdef.DroppedSpin : vdef.PlacedSpin;
            int selTris;
            int c0 = 0, c1 = 0, c2 = 0, c3 = 0;
            byte lod = 0;
            if (VoxelRenderer.CanUseFarSpriteFallback(distSq, farD, maxExtent, spin, vdef.UseActorPitch, e.PitchRadians, vdef.UseActorRoll, e.RollRadians, vdef.PitchFromMomentum))
            {
                farFallbackCnt++;
                selTris = 0;
            }
            else if (distSq > lod3D * lod3D && l3m != null)
            {
                lod3Cnt++; c3 = 1; selTris = t3; lod = 3;
                uniqueDrawBatches.Add((vdef.VoxelId, lod));
            }
            else if (distSq > lod2D * lod2D && l2m != null)
            {
                lod2Cnt++; c2 = 1; selTris = t2; lod = 2;
                uniqueDrawBatches.Add((vdef.VoxelId, lod));
            }
            else if (distSq > lod1D * lod1D && lm != null)
            {
                lod1Cnt++; c1 = 1; selTris = t1; lod = 1;
                uniqueDrawBatches.Add((vdef.VoxelId, lod));
            }
            else
            {
                lod0Cnt++; c0 = 1; selTris = t0; lod = 0;
                uniqueDrawBatches.Add((vdef.VoxelId, lod));
            }
            totalSelectedTris += selTris;

            bool dyn = (e.Flags.Dropped() ? vdef.DroppedSpin : vdef.PlacedSpin) != 0 ||
                       vdef.PitchFromMomentum ||
                       ((e.RenderFlags & (int)ZScriptRenderFlags.InterpolateAngles) != 0 &&
                        (e.AngleRadians != e.PrevAngleRadians || e.PitchRadians != e.PrevPitchRadians || e.RollRadians != e.PrevRollRadians)) ||
                       e.Position != e.PrevPosition;
            if (dyn) voxelDynamicInView++;

            string cname = e.Definition.Name;
            var vc = voxelByClass.GetValueOrDefault(cname);
            voxelByClass[cname] = (vc.cnt + 1, vc.dead + (e.IsDead() ? 1 : 0), vc.tris + selTris, vc.lod0 + c0, vc.lod1 + c1, vc.lod2 + c2, vc.lod3 + c3);
        }

        Console.WriteLine($"\n=== SAVEGAME31 PEAK VOXEL RENDER WORKLOAD (forward hemisphere <=6000u) ===");
        Console.WriteLine($"  EntitiesInView={totalInView} | VoxelsInView={voxelInView} (liveMon={voxelLiveInView}, dead={voxelDeadInView}, items/other={voxelItemInView}, dyn={voxelDynamicInView})");
        Console.WriteLine($"  DrawBatches={uniqueDrawBatches.Count} | LOD0={lod0Cnt} LOD1={lod1Cnt} LOD2={lod2Cnt} LOD3={lod3Cnt} FarFallback={farFallbackCnt}");
        Console.WriteLine($"  Triangles: RawLOD0={totalLod0Tris:N0} | EffectiveSelected={totalSelectedTris:N0}");
        Console.WriteLine("  Top 20 Voxel Classes by Effective Triangles:");
        foreach (var kv in voxelByClass.OrderByDescending(k => k.Value.tris).Take(20))
            Console.WriteLine($"    {kv.Key,-34}: cnt={kv.Value.cnt,4} (dead={kv.Value.dead,4}) tris={kv.Value.tris,10:N0} (L0={kv.Value.lod0},L1={kv.Value.lod1},L2={kv.Value.lod2},L3={kv.Value.lod3})");
    }
}
