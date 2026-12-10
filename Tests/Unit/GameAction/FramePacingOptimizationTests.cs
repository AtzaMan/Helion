using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FluentAssertions;
using Helion.ACS;
using Helion.Audio;
using Helion.Geometry.Vectors;
using Helion.Models;
using Helion.Resources;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Entries;
using Helion.Resources.IWad;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Geometry.Sectors;
using Helion.World.Impl.SinglePlayer;
using Helion.World.Sound;
using Helion.World.Special.SectorMovement;
using Helion.World.Special.Specials;
using HelionACS;
using Xunit;

namespace Helion.Tests.Unit.GameAction;

[Collection("GameActions")]
public class FramePacingOptimizationTests : IDisposable
{
    private readonly SinglePlayerWorld m_world;

    public FramePacingOptimizationTests()
    {
        m_world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            Guid.NewGuid().ToString(),
            _ => { },
            IWadType.Doom2);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        m_world.ArchiveCollection.Dispose();
        m_world.Dispose();
    }

    [Fact(DisplayName = "ArchiveCollection.GetFont negative-caches missing fonts without repeated allocations")]
    public void ArchiveCollectionGetFontNegativeCachesMissingFont()
    {
        const string missingFont = "NONEXISTENT_MISSING_ACS_FONT_XYZ";

        // First lookup populates negative cache
        m_world.ArchiveCollection.GetFont(missingFont).Should().BeNull();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++)
        {
            if (m_world.ArchiveCollection.GetFont(missingFont) != null)
                throw new InvalidOperationException("Expected missing font to return null");
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        (allocAfter - allocBefore).Should().BeLessThan(1024,
            "repeated GetFont misses should hit the negative cache without reopening archive entries");
    }

    [Fact(DisplayName = "EntityManager.FindById supports huge sparse EntityIds from savegames without LOH explosion")]
    public void EntityManagerFindByIdHandlesHugeSparseIdsWithoutLohAllocation()
    {
        WorldModel model = m_world.ToWorldModel();
        model.Entities.Count.Should().BeGreaterThan(0);

        const int hugeSparseId = 56_000_000;
        model.Entities[0].Id = hugeSparseId;

        // Release acs-scripts.wad file lock held by the fixture ArchiveCollection before WorldAllocator extracts it
        m_world.ArchiveCollection.Dispose();

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long lohBefore = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;

        using var reloaded = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            Guid.NewGuid().ToString(),
            _ => { },
            IWadType.Doom2,
            worldModel: model,
            disposeExistingWorld: false);
        try
        {
            var found = reloaded.EntityManager.FindById(hugeSparseId);
            found.Should().NotBeNull();
            found!.Id.Should().Be(hugeSparseId);

            GC.Collect(2, GCCollectionMode.Forced, true, true);
            long lohAfter = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;
            (lohAfter - lohBefore).Should().BeLessThan(50 * 1024 * 1024,
                "sparse Dictionary lookup must not allocate a dense 400+ MB array for high EntityIds");

            reloaded.EntityManager.Destroy(found);
            reloaded.EntityManager.FindById(hugeSparseId).Should().BeNull();
        }
        finally
        {
            reloaded.ArchiveCollection.Dispose();
        }
    }

    [Fact(DisplayName = "Static corpses, no-gravity entities, and motionless missiles sleep and wake on state/velocity/sector changes")]
    public void StaticEntitiesSleepAndWakeCorrectly()
    {
        var zombiemanDef = m_world.EntityManager.DefinitionComposer.GetByName("Zombieman")!;
        var cacoDef = m_world.EntityManager.DefinitionComposer.GetByName("Cacodemon")!;
        var pos = m_world.Player.Position + new Vec3D(128, 0, 0);

        var corpse = m_world.EntityManager.Create(zombiemanDef, pos, 0, 0, 0, default)!;
        corpse.Kill(null);
        for (int i = 0; i < 60 && corpse.FrameState.CurrentTick != -1; i++)
            m_world.Tick();
        corpse.FrameState.CurrentTick.Should().Be(-1);

        // Dead Cacodemon (+FLOAT) must NOT satisfy CanEnemyFloatMove()
        var deadCaco = m_world.EntityManager.Create(cacoDef, pos + new Vec3D(64, 0, 32), 0, 0, 0, default)!;
        deadCaco.CheckOnGround();
        deadCaco.OnGround.Should().BeFalse();
        deadCaco.SetTarget(m_world.Player);
        deadCaco.CanEnemyFloatMove().Should().BeTrue();
        deadCaco.Kill(null);
        deadCaco.CanEnemyFloatMove().Should().BeFalse("dead floating monsters must early-out in MoveZ");
        for (int i = 0; i < 80 && deadCaco.FrameState.CurrentTick != -1; i++)
            m_world.Tick();

        // Motionless +NOGRAVITY mid-air non-bouncing missile debris with terminal -1 frame should also sleep
        var noGrav = m_world.EntityManager.Create(zombiemanDef, pos + new Vec3D(0, 64, 48), 0, 0, 0, default)!;
        noGrav.Kill(null);
        noGrav.Flags.SetNoGravity(true);
        noGrav.Flags.SetMissile(true);
        for (int i = 0; i < 60 && noGrav.FrameState.CurrentTick != -1; i++)
            m_world.Tick();
        noGrav.Velocity = Vec3D.Zero;
        noGrav.Position = new Vec3D(noGrav.Position.X, noGrav.Position.Y, noGrav.Sector.Floor.Z + 48);
        noGrav.CheckOnGround();
        noGrav.OnGround.Should().BeFalse();

        for (int i = 0; i < 10; i++)
            m_world.Tick();

        corpse.IsTickActive.Should().BeFalse("resting corpse should sleep");
        deadCaco.IsTickActive.Should().BeFalse("resting dead floater should sleep");
        noGrav.IsTickActive.Should().BeFalse("motionless mid-air +NOGRAVITY non-bouncing missile debris should sleep");

        // Waking via velocity must immediately put corpse back into active tick list and move it
        double zBefore = corpse.Position.Z;
        corpse.Velocity = new Vec3D(0, 0, 8);
        corpse.WakeForTick();
        corpse.IsTickActive.Should().BeTrue();
        m_world.Tick();
        corpse.Position.Z.Should().BeGreaterThan(zBefore);

        // Waking via FrameState change must reactivate sleeping entity
        noGrav.FrameState.SetState(noGrav, noGrav.Definition, "Spawn");
        noGrav.IsTickActive.Should().BeTrue("changing FrameState must wake sleeping entity");
    }

    [Fact(DisplayName = "SoundManager O(1) source tracking handles active and waiting looping sounds accurately")]
    public void SoundManagerSourceIndexTracksActiveAndWaitingLoopSounds()
    {
        var def = m_world.EntityManager.DefinitionComposer.GetByName("Zombieman")!;
        var entities = new List<Entity>();
        for (int i = 0; i < 16; i++)
        {
            var e = m_world.EntityManager.Create(def, m_world.Player.Position + new Vec3D(i * 32, 0, 0), 0, 0, 0, default)!;
            entities.Add(e);
            m_world.SoundManager.CreateSoundOn(e, "weapons/pistol", new SoundParams(e, loop: true));
        }

        foreach (var e in entities)
            m_world.SoundManager.FindBySource(e).Should().NotBeNull();

        // Stop half of them and verify remaining half stay tracked cleanly
        for (int i = 0; i < 8; i++)
        {
            m_world.SoundManager.StopSoundBySource(entities[i], SoundChannel.Default, "weapons/pistol");
            m_world.SoundManager.FindBySource(entities[i]).Should().BeNull();
        }
        for (int i = 8; i < 16; i++)
            m_world.SoundManager.FindBySource(entities[i]).Should().NotBeNull();

        m_world.SoundManager.ClearSounds();
        foreach (var e in entities)
            m_world.SoundManager.FindBySource(e).Should().BeNull();
    }

    [Fact(DisplayName = "AcsHudBytecodeRewriter rewrites Print/HudMessage/Log to C# print ops while preserving nested StrParam")]
    public void AcsPrintRewriterPreservesNestedStrParamAndHandlesBranching()
    {
        var code = new List<byte>();
        int outerBegin = 8 + code.Count; code.Add(85);
        code.Add(167); code.Add(0);
        int outerPrint1 = 8 + code.Count; code.Add(87);
        int innerBegin = 8 + code.Count; code.Add(85);
        code.Add(167); code.Add(42);
        int innerPrintNum = 8 + code.Count; code.Add(88);
        int innerSaveStr = 8 + code.Count; code.Add(240); code.Add(112); // 352 = PCD_SAVESTRING
        int outerPrint2 = 8 + code.Count; code.Add(87);
        code.Add(167); code.Add(1);
        code.Add(79); // IFNOTGOTO
        int branchPatch = code.Count; code.AddRange([0, 0, 0, 0]);
        code.Add(167); code.Add(1);
        code.Add(52); // GOTO
        int mergePatch = code.Count; code.AddRange([0, 0, 0, 0]);
        int altPc = 8 + code.Count;
        code.Add(167); code.Add(2);
        int mergePc = 8 + code.Count;
        int outerPrint3 = 8 + code.Count; code.Add(87);
        int outerEnd = 8 + code.Count; code.Add(86);
        code.Add(1); // TERMINATE

        WriteInt32(code, branchPatch, altPc);
        WriteInt32(code, mergePatch, mergePc);

        byte[] raw = BuildAcseModule(code.ToArray(), ["Prefix:", "A", "B"], [(1, 0, 0, 8)]);
        byte[] rewritten = AcsHudBytecodeRewriter.Rewrite(raw, out _, out _);

        rewritten.Length.Should().Be(raw.Length, "print rewriting must be strictly in-place with zero byte shifts");
        rewritten[outerBegin].Should().Be((byte)AcsHudBytecodeRewriter.OpCsBeginPrint);
        rewritten[outerPrint1].Should().Be((byte)AcsHudBytecodeRewriter.OpCsPrintString);
        rewritten[outerPrint2].Should().Be((byte)AcsHudBytecodeRewriter.OpCsPrintString);
        rewritten[outerPrint3].Should().Be((byte)AcsHudBytecodeRewriter.OpCsPrintString);
        rewritten[outerEnd].Should().Be((byte)AcsHudBytecodeRewriter.OpCsEndPrint);

        // Nested StrParam must remain untouched native opcodes
        rewritten[innerBegin].Should().Be(85);
        rewritten[innerPrintNum].Should().Be(88);
        rewritten[innerSaveStr].Should().Be(240);
        rewritten[innerSaveStr + 1].Should().Be(112);
    }

    [Fact(DisplayName = "Looping ACS HudMessage/Print/Log with nested StrParam has zero PrintBuf leak and matches native formatting")]
    public void LoopingAcsPrintAndHudMessageHasZeroPrintBufLeakAndMatchesNativeFormatting()
    {
        var code = new List<byte>();

        // --- Script 1: Loops forever (Delay(1)) emitting HudMessage + Log with nested StrParam ---
        int s1Addr = 8 + code.Count;
        int loopStart = 8 + code.Count;
        code.Add(85); // BEGINPRINT
        code.Add(167); code.Add(0); // "XP:"
        code.Add(87); // PRINTSTRING
        code.Add(85); // nested StrParam BEGINPRINT
        code.Add(3); code.AddRange(BitConverter.GetBytes(12345));
        code.Add(88); // PRINTNUMBER
        code.Add(240); code.Add(112); // SAVESTRING (352)
        code.Add(87); // PRINTSTRING
        code.Add(167); code.Add((byte)'!');
        code.Add(89); // PRINTCHARACTER
        code.Add(159); // MOREHUDMESSAGE
        EmitHudArgs(code, id: 77);
        code.Add(161); // ENDHUDMESSAGE

        // Log(s:"tick")
        code.Add(85);
        code.Add(167); code.Add(1); // "tick"
        code.Add(87);
        code.Add(240); code.Add(30); // 270 = PCD_ENDLOG

        // Delay(1); goto loopStart
        code.Add(173); code.Add(1);
        code.Add(52); code.AddRange(BitConverter.GetBytes(loopStart));

        // --- Script 2: Formatting parity check vs native StrParam ---
        int s2Addr = 8 + code.Count;
        int[] fixedVals = [0, 65536, -65536, 32768, -32768, 98304, -163840, 123456];
        // Native StrParam -> HudMessage ID 80
        code.Add(85);
        code.Add(85);
        EmitFormatSequence(code, fixedVals);
        code.Add(240); code.Add(112); // SAVESTRING (352)
        code.Add(87);
        code.Add(159);
        EmitHudArgs(code, id: 80);
        code.Add(161);

        // Rewritten direct C# PrintBuf -> HudMessage ID 81
        code.Add(85);
        EmitFormatSequence(code, fixedVals);
        code.Add(159);
        EmitHudArgs(code, id: 81);
        code.Add(161);
        code.Add(1); // TERMINATE

        byte[] moduleBytes = BuildAcseModule(
            code.ToArray(),
            ["XP:", "tick", "|"],
            [(1, 0, 0, s1Addr), (2, 0, 0, s2Addr)]);

        using var exec = new TestModuleWorldExecutor(m_world, moduleBytes);
        exec.LoadHubMap(0, 1, ["TEST:MOD"]);

        var threadInfo = WorldExecutor.CreateThreadInfoData(m_world.Player, null, true);
        exec.ScriptStart(2u, 0, 1, [], threadInfo).Should().BeTrue();
        exec.Exec();

        string? nativeFormatted = null;
        string? csFormatted = null;
        foreach (var msg in exec.Hud.KeyedMessages)
        {
            if (msg.Id == 80) nativeFormatted = msg.Text;
            if (msg.Id == 81) csFormatted = msg.Text;
        }
        nativeFormatted.Should().NotBeNullOrEmpty();
        csFormatted.Should().Be(nativeFormatted,
            "rewritten C# print ops (f:, b:, x:, d:, c:) must format identically to native ACSVM");

        exec.ScriptStart(1u, 0, 1, [], threadInfo).Should().BeTrue();
        for (int i = 0; i < 10; i++)
            exec.Exec();

        int sizeAfter10 = exec.GetSaveState().Length;
        for (int i = 0; i < 500; i++)
            exec.Exec();
        int sizeAfter510 = exec.GetSaveState().Length;

        sizeAfter510.Should().Be(sizeAfter10,
            "500 iterations of looping HudMessage + Log + nested StrParam must not grow ACSVM save state by a single byte");

        string? xpText = null;
        foreach (var msg in exec.Hud.KeyedMessages)
        {
            if (msg.Id == 77) xpText = msg.Text;
        }
        xpText.Should().Be("XP:12345!");
    }

    [Fact(DisplayName = "AcsStateCompactor strips leaked PrintBuf payloads cleanly and rejects malformed buffers")]
    public void AcsStateCompactorStripsLeakedPrintBufAndReloadsCleanly()
    {
        AcsStateCompactor.TryStripLeakedPrintBuffers([], out _, out _).Should().BeFalse();
        AcsStateCompactor.TryStripLeakedPrintBuffers("NOTACSVM"u8, out _, out _).Should().BeFalse();
        AcsStateCompactor.TryStripLeakedPrintBuffers("ACSVM\0\x01\x00\x01"u8, out _, out _).Should().BeFalse();

        var code = new List<byte>();
        int loopStart = 8 + code.Count;
        code.Add(173); code.Add(5); // DELAYDIRECTB 5
        code.Add(85);
        code.Add(167); code.Add(0); // "ALIVE"
        code.Add(87);
        code.Add(159);
        EmitHudArgs(code, id: 99);
        code.Add(161);
        code.Add(52); code.AddRange(BitConverter.GetBytes(loopStart));

        byte[] moduleBytes = BuildAcseModule(code.ToArray(), ["ALIVE"], [(1, 0, 0, 8)]);
        using var exec = new TestModuleWorldExecutor(m_world, moduleBytes);
        exec.LoadHubMap(0, 1, ["TEST:MOD"]);
        var info = WorldExecutor.CreateThreadInfoData(m_world.Player, null, true);
        exec.ScriptStart(1u, 0, 1, [], info).Should().BeTrue();
        exec.Exec();

        byte[] cleanState = exec.GetSaveState().ToArray();
        AcsStateCompactor.TryStripLeakedPrintBuffers(cleanState, out _, out _).Should().BeFalse();

        // Inject a synthetic 100 KB leaked PrintBuf right before ThreadInfo (`01 00 00 04`)
        int tiMarker = FindPattern(cleanState, [0x01, 0x00, 0x00, 0x04]);
        tiMarker.Should().BeGreaterThan(2);
        cleanState[tiMarker - 2].Should().Be(0);
        cleanState[tiMarker - 1].Should().Be(0);

        const int leakBytes = 100_000;
        byte[] leakLenVln = EncodeVln(leakBytes);
        byte[] bloated = new byte[cleanState.Length - 2 + leakLenVln.Length + 1 + leakBytes];
        int p = 0;
        Buffer.BlockCopy(cleanState, 0, bloated, p, tiMarker - 2); p += tiMarker - 2;
        Buffer.BlockCopy(leakLenVln, 0, bloated, p, leakLenVln.Length); p += leakLenVln.Length;
        bloated[p++] = 1; // topFrameSize = 1
        Array.Fill(bloated, (byte)'A', p, leakBytes); p += leakBytes;
        Buffer.BlockCopy(cleanState, tiMarker, bloated, p, cleanState.Length - tiMarker);

        // Also verify compaction with populated global vars, global arrays, world vars, and world arrays!
        var codeWithScopes = new List<byte>
        {
            167, 99, 181, 3,          // global var 3 = 99
            167, 2, 167, 77, 236, 5,  // global arr 5[2] = 77
            167, 88, 27, 2,           // world var 2 = 88
            167, 2, 167, 66, 227, 4,  // world arr 4[2] = 66
        };
        codeWithScopes.AddRange(code);
        byte[] scopedModule = BuildAcseModule(codeWithScopes.ToArray(), ["ALIVE"], [(1, 0, 0, 8)]);
        using var scopedExec = new TestModuleWorldExecutor(m_world, scopedModule);
        scopedExec.LoadHubMap(0, 1, ["TEST:MOD"]);
        scopedExec.ScriptStart(1u, 0, 1, [], WorldExecutor.CreateThreadInfoData(m_world.Player, null, true)).Should().BeTrue();
        scopedExec.Exec();
        byte[] scopedClean = scopedExec.GetSaveState().ToArray();
        int scopedTi = FindPattern(scopedClean, [0x01, 0x00, 0x00, 0x04]);
        scopedTi.Should().BeGreaterThan(2);
        byte[] scopedBloated = new byte[scopedClean.Length - 2 + leakLenVln.Length + 1 + leakBytes];
        int sp = 0;
        Buffer.BlockCopy(scopedClean, 0, scopedBloated, sp, scopedTi - 2); sp += scopedTi - 2;
        Buffer.BlockCopy(leakLenVln, 0, scopedBloated, sp, leakLenVln.Length); sp += leakLenVln.Length;
        scopedBloated[sp++] = 1;
        Array.Fill(scopedBloated, (byte)'B', sp, leakBytes); sp += leakBytes;
        Buffer.BlockCopy(scopedClean, scopedTi, scopedBloated, sp, scopedClean.Length - scopedTi);

        AcsStateCompactor.TryStripLeakedPrintBuffers(scopedBloated, out byte[] scopedCompacted, out long scopedStripped).Should().BeTrue();
        scopedStripped.Should().Be(leakBytes);
        scopedCompacted.Should().Equal(scopedClean);

        AcsStateCompactor.TryStripLeakedPrintBuffers(bloated, out byte[] compacted, out long stripped).Should().BeTrue();
        stripped.Should().Be(leakBytes);
        compacted.Should().Equal(cleanState);

        // Reload compacted state into a fresh executor and verify the paused thread resumes and posts HUD[99]
        using var reloadedExec = new TestModuleWorldExecutor(m_world, moduleBytes);
        reloadedExec.LoadStateFromBuffer(0, 1, compacted).Should().BeTrue();
        for (int i = 0; i < 6; i++)
            reloadedExec.Exec();

        string? resumedText = null;
        foreach (var msg in reloadedExec.Hud.KeyedMessages)
        {
            if (msg.Id == 99) resumedText = msg.Text;
        }
        resumedText.Should().Be("ALIVE");
    }

    [Fact(DisplayName = "Scheduled tick wheel parks stationary multi-tick entities with exact wake timing, early wake, and model serialization parity")]
    public void ScheduledTickWheelExactTimingEarlyWakeAndSerializationParity()
    {
        var impDef = m_world.EntityManager.DefinitionComposer.GetByName("DoomImp")!;
        // Face imp away from player so A_Look doesn't wake it into See state immediately
        var pos = m_world.Player.Position + new Vec3D(256, 0, 0);
        int origThreshold = m_world.EntityManager.TickWheelEntityThreshold;
        try
        {
            m_world.EntityManager.TickWheelEntityThreshold = 0;

            var imp = m_world.EntityManager.Create(impDef, pos, 0, 0.0, 0, default)!;
            imp.Flags.SetAmbush(true);
            imp.FrameState.SetTics(10);
            int initialFrame = imp.FrameState.FrameIndex;

            // Tick 1: 10 -> 9, imp is stationary and grounded so it parks in the tick wheel for 9 ticks
            m_world.Tick();
            imp.IsInTickWheel.Should().BeTrue("stationary multi-tick entity should park in the timing wheel");
            imp.IsTickActive.Should().BeFalse();
            imp.GetEffectiveCurrentTick().Should().Be(9);
            imp.ToEntityModel(new EntityModel()).Frame.Tics.Should().Be(9);

            // Tick 4 more times (total 5 ticks elapsed -> 5 tics remaining, still on initialFrame)
            for (int i = 0; i < 4; i++)
                m_world.Tick();
            imp.IsInTickWheel.Should().BeTrue();
            imp.FrameState.FrameIndex.Should().Be(initialFrame);
            imp.GetEffectiveCurrentTick().Should().Be(5);
            imp.ToEntityModel(new EntityModel()).Frame.Tics.Should().Be(5);

            // Tick 5 more times (total 10 ticks elapsed -> must wake and transition to NextFrameIndex on tick 10!)
            for (int i = 0; i < 5; i++)
                m_world.Tick();
            imp.FrameState.FrameIndex.Should().Be(WorldStatic.Frames[initialFrame].NextFrameIndex,
                "entity parked in timing wheel must transition frames on the exact tick its duration expires");

            // Test early wake preserves exact remaining tics (e.g. damage / velocity impulse mid-sleep)
            imp.WakeForTick();
            imp.FrameState.SetTics(10);
            m_world.Tick(); // 10 -> 9, parked
            m_world.Tick(); // 9 -> 8
            m_world.Tick(); // 8 -> 7
            imp.IsInTickWheel.Should().BeTrue();
            imp.GetEffectiveCurrentTick().Should().Be(7);

            imp.WakeForTick();
            imp.IsInTickWheel.Should().BeFalse();
            imp.IsTickActive.Should().BeTrue();
            imp.FrameState.CurrentTick.Should().Be(7, "early WakeForTick must restore exact remaining tics");
        }
        finally
        {
            m_world.EntityManager.TickWheelEntityThreshold = origThreshold;
        }
    }

    [Fact(DisplayName = "IdleLookSleep parks single-frame 1-tic lookers safely, rejects dynamic JumpIf expressions, and wakes immediately on world/player/inventory changes")]
    public void IdleLookSleepAndConditionalMonsterClosetSafety()
    {
        string dec = """
            actor TestIdleLookSafe : DoomImp
            {
                States
                {
                Spawn:
                    TROO A 0 A_JumpIf(args[0] > 0, "Alerted")
                    TROO A 0 A_JumpIfInventory("Clip", 1, "Alerted")
                    TROO A 1 A_Look
                    Loop
                Alerted:
                    TROO G 10
                    Loop
                }
            }
            actor TestIdleLookRandomUnsafe : DoomImp
            {
                States
                {
                Spawn:
                    TROO A 0 A_JumpIf(random(0, 1) == 0, "Alerted")
                    TROO A 1 A_Look
                    Loop
                Alerted:
                    TROO G 10
                    Loop
                }
            }
            """;

        m_world.ArchiveCollection.Definitions.Decorate.AddDecorateDefinitions(
            new InMemoryTextEntry("decorate_idle_look_test.txt", dec));

        var safeDef = m_world.EntityManager.DefinitionComposer.GetByName("TestIdleLookSafe")!;
        var unsafeDef = m_world.EntityManager.DefinitionComposer.GetByName("TestIdleLookRandomUnsafe")!;
        safeDef.Should().NotBeNull();
        unsafeDef.Should().NotBeNull();

        safeDef.ValidForConditionalMonsterCloset.Should().BeTrue();
        safeDef.ValidForSingleFrameIdleLook.Should().BeTrue();
        unsafeDef.ValidForConditionalMonsterCloset.Should().BeFalse(
            "non-args dynamic expressions like random() must never qualify for conditional monster closet");
        unsafeDef.ValidForSingleFrameIdleLook.Should().BeFalse(
            "non-args dynamic expressions like random() must never qualify for IdleLookSleep");

        int origThreshold = m_world.EntityManager.TickWheelEntityThreshold;
        bool origNoTarget = m_world.Player.Flags.NoTarget();
        try
        {
            m_world.EntityManager.TickWheelEntityThreshold = 0;

            // Monster 1: faces away from player (+X), should park in IdleLookSleep
            var pos = m_world.Player.Position + new Vec3D(256, 0, 0);
            var looker = m_world.EntityManager.Create(safeDef, pos, 0, 0.0, 0, default)!;

            // Monster 2: ambush monster facing away, tests GiveActorInventory wake
            var invLooker = m_world.EntityManager.Create(safeDef, pos + new Vec3D(64, 0, 0), 0, 0.0, 0, default)!;
            invLooker.Flags.SetAmbush(true);

            // Tick 1: runs A_Look, sees nothing, parks in IdleLookSleep
            m_world.Tick();
            looker.IsInIdleLookSleep.Should().BeTrue("stationary single-frame 1-tic A_Look actor should park in IdleLookSleep");
            looker.IsTickActive.Should().BeFalse();
            looker.GetEffectiveCurrentTick().Should().Be(1);
            looker.ToEntityModel(new EntityModel()).Frame.Tics.Should().Be(1);
            invLooker.IsInIdleLookSleep.Should().BeTrue();

            // Ticks 2-3: stationary world -> stays asleep
            m_world.Tick();
            m_world.Tick();
            looker.IsInIdleLookSleep.Should().BeTrue();

            // Monster 3: facing the player in clear LOS while NoTarget is on -> parks, then wakes immediately when NoTarget turns off
            m_world.Player.Flags.SetNoTarget(true);
            var noTargetLooker = m_world.EntityManager.Create(safeDef, m_world.Player.Position + new Vec3D(64, 0, 0), 0, Math.PI, 0, default)!;
            noTargetLooker.Flags.SetAmbush(true);
            m_world.CheckLineOfSight(noTargetLooker, m_world.Player).Should().BeTrue();
            m_world.Tick();
            noTargetLooker.IsInIdleLookSleep.Should().BeTrue();
            noTargetLooker.Target().Should().BeNull();

            m_world.Player.Flags.SetNoTarget(false);
            m_world.Tick();
            noTargetLooker.Target().Should().Be(m_world.Player,
                "disabling Player NoTarget must wake IdleLookSleep actors on the exact same tick");

            // GiveActorInventory wakes ambush looker so A_JumpIfInventory triggers immediately!
            invLooker.IsInIdleLookSleep.Should().BeTrue();
            invLooker.GiveActorInventory(null, "Clip", 1);
            invLooker.IsInIdleLookSleep.Should().BeFalse("GiveActorInventory must wake an IdleLookSleep actor");
            m_world.Tick();
            invLooker.FrameState.FrameIndex.Should().Be(safeDef.States.Labels["Alerted"],
                "woken actor must evaluate A_JumpIfInventory and jump to Alerted state");

            // NoiseAlert wakes non-ambush looker on the exact tick!
            looker.IsInIdleLookSleep.Should().BeTrue();
            m_world.NoiseAlert(m_world.Player, m_world.Player);
            m_world.Tick();
            looker.Target().Should().Be(m_world.Player, "NoiseAlert must wake IdleLookSleep actors on the exact same tick");
            looker.IsInIdleLookSleep.Should().BeFalse();
        }
        finally
        {
            m_world.Player.Flags.SetNoTarget(origNoTarget);
            m_world.EntityManager.TickWheelEntityThreshold = origThreshold;
        }
    }

    private sealed class InMemoryTextEntry(string path, string content)
        : Entry(new EntryPath(path), ResourceNamespace.Global, 0)
    {
        private readonly byte[] m_bytes = Encoding.UTF8.GetBytes(content);
        public override Archive Parent => null!;
        public override byte[] ReadData() => m_bytes;
        public override byte[] ReadDataAsync() => m_bytes;
        public override Stream GetStream() => new MemoryStream(m_bytes, writable: false);
        public override void ExtractToFile(string path) => File.WriteAllBytes(path, m_bytes);
    }

    private sealed class TestModuleWorldExecutor(IWorld world, byte[] rawModule) : WorldExecutor(world)
    {
        public override byte[] LoadModule(string moduleName)
        {
            if (moduleName == "TEST:MOD")
                return AcsHudBytecodeRewriter.Rewrite(rawModule, out _, out _);
            return base.LoadModule(moduleName);
        }
    }

    private static void EmitFormatSequence(List<byte> code, int[] fixedVals)
    {
        for (int i = 0; i < fixedVals.Length; i++)
        {
            if (i > 0)
            {
                code.Add(167); code.Add(2); // "|"
                code.Add(87);
            }
            code.Add(3); code.AddRange(BitConverter.GetBytes(fixedVals[i]));
            code.Add(157); // PCD_PRINTFIXED
        }
        code.Add(167); code.Add(2); code.Add(87);
        code.Add(3); code.AddRange(BitConverter.GetBytes(0xDEAD));
        code.Add(240); code.Add(109); // 349 = PCD_PRINTBINARY
        code.Add(167); code.Add(2); code.Add(87);
        code.Add(3); code.AddRange(BitConverter.GetBytes(0xBEEF05));
        code.Add(240); code.Add(110); // 350 = PCD_PRINTHEX
        code.Add(167); code.Add(2); code.Add(87);
        code.Add(3); code.AddRange(BitConverter.GetBytes(-98765));
        code.Add(88); // PCD_PRINTNUMBER
        code.Add(167); code.Add((byte)'Z');
        code.Add(89); // PCD_PRINTCHARACTER
    }

    private static void EmitHudArgs(List<byte> code, byte id)
    {
        code.Add(167); code.Add(0);
        code.Add(167); code.Add(id);
        code.Add(167); code.Add(0);
        code.Add(3); code.AddRange(BitConverter.GetBytes(32768));
        code.Add(3); code.AddRange(BitConverter.GetBytes(32768));
        code.Add(3); code.AddRange(BitConverter.GetBytes(65536));
    }

    private static void WriteInt32(List<byte> buf, int offset, int value)
    {
        byte[] b = BitConverter.GetBytes(value);
        for (int i = 0; i < 4; i++)
            buf[offset + i] = b[i];
    }

    private static byte[] EncodeVln(int value)
    {
        var bytes = new List<byte>();
        uint v = (uint)value;
        bytes.Add((byte)(v & 0x7F));
        v >>= 7;
        while (v > 0)
        {
            bytes.Add((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        bytes.Reverse();
        return bytes.ToArray();
    }

    private static int FindPattern(byte[] data, byte[] pattern)
    {
        for (int i = 0; i <= data.Length - pattern.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                if (data[i + j] != pattern[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    private static byte[] BuildAcseModule(byte[] code, string[] strings, (short num, byte type, byte argc, int addr)[] scripts)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        int paddedCodeLen = (code.Length + 3) & ~3;
        int chunkStart = 8 + paddedCodeLen;

        // Standard ACC-compatible ACS0-wrapped ACSe header:
        //   [0..3]  "ACS\0"
        //   [4..7]  dirOfs (points to 8-byte empty ACS0 directory after chunks + [chunkStart][ACSe])
        //   [8..]   bytecode (padded to 4 bytes)
        //   [chunkStart..] SPTR + STRL chunks
        //   [dirOfs-8..dirOfs-5] chunkStart
        //   [dirOfs-4..dirOfs-1] "ACSe"
        //   [dirOfs..dirOfs+7]   0, 0 (0 scripts, 0 strings in legacy ACS0 directory)
        int sptrTotal = 8 + scripts.Length * 8;

        byte[][] utf8 = new byte[strings.Length][];
        int strDataBytes = 0;
        for (int i = 0; i < strings.Length; i++)
        {
            utf8[i] = Encoding.UTF8.GetBytes(strings[i]);
            strDataBytes += utf8[i].Length + 1;
        }
        int strlBody = 12 + strings.Length * 4 + strDataBytes;
        int strlPadded = (strlBody + 3) & ~3;
        int strlTotal = 8 + strlPadded;
        int dirOfs = chunkStart + sptrTotal + strlTotal + 8;

        bw.Write((byte)'A');
        bw.Write((byte)'C');
        bw.Write((byte)'S');
        bw.Write((byte)0);
        bw.Write(dirOfs);

        bw.Write(code);
        for (int i = code.Length; i < paddedCodeLen; i++)
            bw.Write((byte)0);

        bw.Write((byte)'S');
        bw.Write((byte)'P');
        bw.Write((byte)'T');
        bw.Write((byte)'R');
        bw.Write(scripts.Length * 8);
        foreach (var (num, type, argc, addr) in scripts)
        {
            bw.Write(num);
            bw.Write(type);
            bw.Write(argc);
            bw.Write(addr);
        }

        bw.Write((byte)'S');
        bw.Write((byte)'T');
        bw.Write((byte)'R');
        bw.Write((byte)'L');
        bw.Write(strlPadded);
        bw.Write(0);
        bw.Write(strings.Length);
        bw.Write(0);
        int rel = 12 + strings.Length * 4;
        for (int i = 0; i < strings.Length; i++)
        {
            bw.Write(rel);
            rel += utf8[i].Length + 1;
        }
        for (int i = 0; i < strings.Length; i++)
        {
            bw.Write(utf8[i]);
            bw.Write((byte)0);
        }
        for (int i = strlBody; i < strlPadded; i++)
            bw.Write((byte)0);

        // ACSe trailer + empty ACS0 directory
        bw.Write(chunkStart);
        bw.Write((byte)'A');
        bw.Write((byte)'C');
        bw.Write((byte)'S');
        bw.Write((byte)'e');
        bw.Write(0);
        bw.Write(0);

        return ms.ToArray();
    }

    [Fact(DisplayName = "Ceiling MoveSectorZ fast path keeps grounded floor entities asleep while updating LowestCeilingZ and still crushes when reached")]
    public void CeilingMoveSectorZFastPathKeepsFloorEntitiesAsleepAndCrushesWhenReached()
    {
        var clipDef = m_world.EntityManager.DefinitionComposer.GetByName("Clip")!;
        var pos = m_world.Player.Position + new Vec3D(256, 0, 0);
        var droppedItem = m_world.EntityManager.Create(clipDef, pos, 0, 0, 0, default)!;
        var sector = droppedItem.Sector;
        double floorZ = sector.Floor.Z;
        sector.Ceiling.SetZ(floorZ + 256);
        droppedItem.Flags.SetDropped(true);
        droppedItem.MoveLinked = true;
        droppedItem.Position.Z = floorZ;
        droppedItem.HighestFloorZ = floorZ;
        droppedItem.LowestCeilingZ = sector.Ceiling.Z;
        droppedItem.LowestCeilingSector = sector;
        droppedItem.LowestCeilingObject = sector;
        droppedItem.CheckOnGround();

        // Let the dropped item settle to sleep (CurrentTick == -1, StaticSleepTicks >= 2)
        for (int i = 0; i < 4; i++)
            m_world.Tick();
        droppedItem.IsTickActive.Should().BeFalse("stationary grounded item should sleep before ceiling moves");

        // Move ceiling down from +256 to +128 (well above the item's height)
        var moveData = new SectorMoveData(SectorPlaneFace.Ceiling, MoveDirection.Down, MoveRepetition.None, 8, 0);
        var special = new SectorMoveSpecial(m_world, sector, sector.Ceiling.Z, floorZ + 128, moveData, new SectorSoundData());
        m_world.SpecialManager.AddSpecial(special);

        for (int i = 0; i < 10; i++)
            m_world.Tick();

        droppedItem.IsDisposed.Should().BeFalse();
        droppedItem.IsTickActive.Should().BeFalse("floor item well below moving ceiling must stay asleep");
        droppedItem.LowestCeilingZ.Should().Be(sector.Ceiling.Z, "skipped floor entity must keep exact LowestCeilingZ");
        droppedItem.LowestCeilingSector.Should().BeSameAs(sector);

        // Now move ceiling all the way down to floorZ: must enter full path and crush/destroy the dropped item!
        var crushData = new SectorMoveData(SectorPlaneFace.Ceiling, MoveDirection.Down, MoveRepetition.None, 16, 0,
            crush: new CrushData(Helion.Maps.Specials.ZDoom.ZDoomCrushMode.DoomNoSlowDown, 10));
        var crushSpecial = new SectorMoveSpecial(m_world, sector, sector.Ceiling.Z, floorZ, crushData, new SectorSoundData());
        m_world.SpecialManager.AddSpecial(crushSpecial);

        for (int i = 0; i < 16; i++)
            m_world.Tick();

        droppedItem.IsDisposed.Should().BeTrue("dropped item must still be crushed and destroyed once descending ceiling reaches it");
    }

    [Fact(DisplayName = "CanSkipStationaryPhysics skips floating NoGravity actors, static 1-frame loops sleep cleanly, and Stop frames still self-destruct")]
    public void StationaryNoGravityPhysicsAndStaticSelfLoopSleepSafety()
    {
        const string dec = """
            actor TestFloatingNoGrav
            {
                +NOGRAVITY
                States
                {
                Spawn:
                    PLAY A 10
                    Loop
                }
            }
            actor TestStaticCorpseLoop
            {
                States
                {
                Spawn:
                    PLAY A 1
                    Loop
                }
            }
            actor TestShortStopFlare
            {
                +NOGRAVITY
                +NOBLOCKMAP
                States
                {
                Spawn:
                    TNT1 A 0
                    PLAY A 4
                    Stop
                }
            }
            """;

        m_world.ArchiveCollection.Definitions.Decorate.AddDecorateDefinitions(
            new InMemoryTextEntry("decorate_perf_sleep_test.txt", dec));

        var floatDef = m_world.EntityManager.DefinitionComposer.GetByName("TestFloatingNoGrav")!;
        var loopDef = m_world.EntityManager.DefinitionComposer.GetByName("TestStaticCorpseLoop")!;
        var flareDef = m_world.EntityManager.DefinitionComposer.GetByName("TestShortStopFlare")!;

        var basePos = m_world.Player.Position + new Vec3D(128, 0, 0);
        var floater = m_world.EntityManager.Create(floatDef, basePos + new Vec3D(0, 0, 48), 0, 0, 0, default)!;
        floater.OnGround.Should().BeFalse();
        floater.CanSkipStationaryPhysics().Should().BeTrue("stationary floating +NOGRAVITY actor must skip Move()");

        var loopEnt = m_world.EntityManager.Create(loopDef, basePos + new Vec3D(32, 0, 0), 0, 0, 0, default)!;
        var flareEnt = m_world.EntityManager.Create(flareDef, basePos + new Vec3D(64, 0, 24), 0, 0, 0, default)!;

        // Tick 6 times: static 1-frame loop sleeps, Stop flare destroys itself!
        for (int i = 0; i < 6; i++)
            m_world.Tick();

        loopEnt.IsDisposed.Should().BeFalse();
        loopEnt.IsTickActive.Should().BeFalse("static 1-frame no-action self-loop should sleep cleanly");
        loopEnt.IsInTickWheel.Should().BeFalse();
        flareEnt.IsDisposed.Should().BeTrue("self-referencing Stop frame must NEVER sleep and must still destroy itself");

        // Waking the static loop entity (e.g. via velocity/damage) restores active ticking
        loopEnt.WakeForTick();
        loopEnt.IsTickActive.Should().BeTrue();
    }

    [Fact(DisplayName = "Monster closet validates A_ChangeFlag(SOLID, TRUE), upgrades awake closet monsters in A_Chase, and resets backoff on ClearMonsterCloset")]
    public void MonsterClosetFlagSetupValidationAndChaseUpgrade()
    {
        const string dec = """
            actor TestClosetFlagZombie : ZombieMan
            {
                States
                {
                Spawn:
                    TNT1 A 0 A_ChangeFlag("SOLID", TRUE)
                Idle:
                    POSS AB 10 A_Look
                    Loop
                }
            }
            """;

        m_world.ArchiveCollection.Definitions.Decorate.AddDecorateDefinitions(
            new InMemoryTextEntry("decorate_closet_flag_test.txt", dec));

        var def = m_world.EntityManager.DefinitionComposer.GetByName("TestClosetFlagZombie")!;
        def.ValidForMonsterCloset.Should().BeTrue("A_ChangeFlag(\"SOLID\", TRUE) preamble before A_Look must qualify for monster closet");

        var zombie = m_world.EntityManager.Create(def, m_world.Player.Position + new Vec3D(256, 0, 0), 0, 0, 0, default)!;
        zombie.ClosetFlags = ClosetFlags.MonsterCloset;
        zombie.SetTarget(m_world.Player);
        zombie.SetSeeState();

        // A_ChaseCore should immediately upgrade an awake monster inside a sealed monster closet to ClosetChase
        Helion.World.Entities.Definition.States.EntityActionFunctions.A_Chase(zombie);
        (zombie.ClosetFlags & ClosetFlags.ClosetChase).Should().Be(ClosetFlags.ClosetChase);
        zombie.FrameState.FrameIndex.Should().Be(m_world.ArchiveCollection.EntityFrameTable.ClosetChaseFrameIndex);

        // Clearing the monster closet must reset any stuck chase backoff immediately
        zombie.ChaseFailureSkipCount = 3;
        zombie.ClearMonsterCloset();
        zombie.ClosetFlags.Should().Be(ClosetFlags.None);
        zombie.ChaseFailureSkipCount.Should().Be(0);
    }

    [Fact(DisplayName = "SoundManager deduplicates waiting loop sounds per source/channel and resumes them promptly when entering range")]
    public void SoundManagerDeduplicatesAndResumesWaitingLoopSounds()
    {
        var clipDef = m_world.EntityManager.DefinitionComposer.GetByName("Clip")!;
        var farPos = m_world.Player.Position + new Vec3D(Helion.Util.Constants.MaxSoundDistance + 500, 0, 0);
        var emitter = m_world.EntityManager.Create(clipDef, farPos, 0, 0, 0, default)!;

        // Repeatedly creating a looping sound on the same out-of-range source/channel must not accumulate duplicate waiting nodes
        var soundParams = new SoundParams(emitter, loop: true, channel: SoundChannel.Default);
        m_world.SoundManager.CreateSoundOn(emitter, "weapons/pistol", soundParams);
        m_world.SoundManager.CreateSoundOn(emitter, "weapons/pistol", soundParams);
        m_world.SoundManager.CreateSoundOn(emitter, "weapons/pistol", soundParams);

        int waitingCountForEmitter = 0;
        foreach (var w in m_world.SoundManager.GetWaitingSounds())
            if (ReferenceEquals(w.SoundSource, emitter))
                waitingCountForEmitter++;

        waitingCountForEmitter.Should().Be(1, "CreateWaitingLoopSound must deduplicate existing waiting sounds on the same source/channel");
        m_world.SoundManager.IsSourcePlayingSound(emitter, SoundChannel.Default, "weapons/pistol").Should().BeTrue();

        // Move emitter within hearing range and tick: UpdateWaitingSounds must resume playback!
        emitter.Position = m_world.Player.Position + new Vec3D(64, 0, 0);
        m_world.SoundManager.Tick();

        bool resumedPlaying = false;
        foreach (var s in m_world.SoundManager.GetPlayingSounds())
        {
            if (ReferenceEquals(s.AudioDataRef().SoundSource, emitter))
            {
                resumedPlaying = true;
                break;
            }
        }
        resumedPlaying.Should().BeTrue("waiting loop sound must resume playing once emitter enters range");
    }
}
