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
}
