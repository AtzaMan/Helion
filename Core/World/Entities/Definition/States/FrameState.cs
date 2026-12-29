using Helion.Resources.Definitions.Decorate.States;
using Helion.Models;
using Helion.Util;
using Helion.World.Entities.Inventories;
using NLog;
using static Helion.Util.Assertion.Assert;
using System;
using System.Runtime.CompilerServices;
using System.Diagnostics;

namespace Helion.World.Entities.Definition.States;

[Flags]
public enum FrameStateOptions
{
    None,
    DestroyOnStop = 1,
    PlayerSprite = 2
}

/// <summary>
/// A simple state wrapper that allows us to advance the state.
/// </summary>
public struct FrameState
{
    private enum TickStatus
    {
        Continue,
        Stop
    }

    private const int InfiniteLoopLimit = 10000;
    private const int PlayerSpriteLoopLimit = 512;
    private const int MaxSetFrameRecursionDepth = 128;
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private static int SlowTickOffsetChase;
    private static int SlowTickOffsetLook;
    private static int SlowTickOffsetTracer;

    internal static EntityFrame? CurrentActionFrame;
    internal static EntityDefinition? CurrentActionDefinition;
    internal static int ActivePlayerSpriteLayer = 1;
    internal static int PendingJumpFrameIndex;
    internal static bool? LastCustomInventoryActionResult;
    private static int s_setFrameRecursionDepth;
    private static bool s_setFrameRecursionAborted;

    public EntityFrame Frame;
    public readonly FrameStateOptions Options;

    public int CurrentTick;
    public int FrameIndex;

    public FrameState(FrameStateOptions options)
    {
        Options = options;
        Frame = WorldStatic.Frames[FrameIndex];
    }

    public FrameState(Entity entity, FrameStateModel frameStateModel)
    {
        FrameIndex = frameStateModel.FrameIndex;
        CurrentTick = frameStateModel.Tics;

        if (frameStateModel.Destroy)
            Options |= FrameStateOptions.DestroyOnStop;
        if (frameStateModel.PlayerSprite)
            Options |= FrameStateOptions.PlayerSprite;

        Frame = WorldStatic.Frames[FrameIndex];
        if (Frame.MasterFrameIndex == WorldStatic.ClosetLookFrameIndex)
            entity.ClosetFlags |= ClosetFlags.ClosetLook;
        if (Frame.MasterFrameIndex == WorldStatic.ClosetChaseFrameIndex)
            entity.ClosetFlags |= ClosetFlags.ClosetChase;

        if ((entity.ClosetFlags & (ClosetFlags.ClosetLook | ClosetFlags.ClosetChase)) != 0)
            entity.ClosetFlags |= ClosetFlags.MonsterCloset;
    }

    public static EntityFrame? GetStateFrame(EntityDefinition def, string label)
    {
        if (def.States.Labels.TryGetValue(label, out int index))
            return WorldStatic.Frames[index];

        return null;
    }

    // Only for end game cast - really shouldn't be used.
    public void SetFrameIndexByLabel(Entity entity, string label)
    {
        if (entity.Definition.States.Labels.TryGetValue(label, out int index))
            SetFrameIndexMember(entity, index);
    }

    public void SetFrameIndex(Entity entity, int index)
    {
        if (index < 0 || index >= WorldStatic.Frames.Count)
            return;

        SetFrameIndexInternal(entity, index);
    }

    public void SetFrameIndexNoAction(Entity entity, int index)
    {
        if (index < 0 || index >= WorldStatic.Frames.Count)
            return;

        SetFrameIndexMember(entity, index);
        CurrentTick = Frame.Ticks;
    }

    public bool SetState(Entity entity, EntityDefinition def, string label, int offset = 0, bool warn = true, bool executeStateFunctions = true)
    {
        if (!executeStateFunctions)
            return SetStateNoAction(entity, label, offset, warn);

        if (def.States.Labels.TryGetValue(label, out int index))
        {
            if (index + offset >= 0 && index + offset < WorldStatic.Frames.Count)
                SetFrameIndexInternal(entity, index + offset);
            else
                SetFrameIndexInternal(entity, index);

            return true;
        }

        if (warn)
            Log.Warn("Unable to find state label {0} for actor {1}", label, def.Name);

        return false;
    }

    public bool SetStateNoAction(Entity entity, string label, int offset = 0, bool warn = true)
    {
        if (entity.Definition.States.Labels.TryGetValue(label, out int index))
        {
            if (index + offset >= 0 && index + offset < WorldStatic.Frames.Count)
                SetFrameIndexMember(entity, index + offset);
            else
                SetFrameIndexMember(entity, FrameIndex = index);

            CurrentTick = Frame.Ticks;
            return true;
        }

        if (warn)
            Log.Warn("Unable to find state label {0} for actor {1}", label, entity.Definition.Name);

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetState(Entity entity, EntityFrame entityFrame) =>
        SetFrameIndexInternal(entity, entityFrame.MasterFrameIndex);

    public bool IsState(EntityDefinition def, string label)
    {
        if (def.States.Labels.TryGetValue(label, out int index))
            return FrameIndex == index;

        return false;
    }

    public void SetTics(int tics)
    {
        if (tics < 1)
            tics = 1;
        CurrentTick = tics;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetCoalescedOffscreenFrame(EntityFrame targetFrame, int totalTics)
    {
        FrameIndex = targetFrame.MasterFrameIndex;
        Frame = targetFrame;
        CurrentTick = totalTics;
    }

    private void SetFrameIndexMember(Entity entity, int index)
    {
        var prevFrame = Frame;
        FrameIndex = index;
        Frame = WorldStatic.Frames[FrameIndex];
        if (entity != null)
        {
            if (prevFrame != null &&
                (Frame.MasterFrameIndex != prevFrame.NextFrameIndex ||
                 prevFrame.BranchType == Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Goto))
            {
                entity.ScriptTickProbeCooldown = 0;
                bool wakeScript = entity.ScriptTickQuiescent && entity.ScriptTickReadsCurState;
                bool wakeInv = entity.HasTickQuiescentInventory && entity.InvTickReadsCurState;
                if (wakeScript || wakeInv)
                    entity.World?.ZScriptRuntime?.WakeEntityTickQuiescence(entity, wakeForTick: false, wakeScript: wakeScript, wakeInv: wakeInv);
            }
            if (!entity.IsTickActive)
                entity.WakeForTick();
        }

        if (entity == null || entity.ClosetFlags == ClosetFlags.None)
            return;

        if (Frame.MasterFrameIndex == WorldStatic.ClosetLookFrameIndex)
            entity.ClosetFlags |= ClosetFlags.ClosetLook;
        if (Frame.MasterFrameIndex == WorldStatic.ClosetChaseFrameIndex)
            entity.ClosetFlags |= ClosetFlags.ClosetChase;
    }

    private void SetFrameIndexInternal(Entity entity, int index)
    {
        if (s_setFrameRecursionDepth >= MaxSetFrameRecursionDepth)
        {
            LogStackError(entity.Definition);
            SetFrameIndexMember(entity, index);
            CurrentTick = Frame.Ticks == 0 ? 1 : Frame.Ticks;
            s_setFrameRecursionAborted = true;
            return;
        }

        bool isOutermost = s_setFrameRecursionDepth == 0;
        if (isOutermost)
            s_setFrameRecursionAborted = false;

        s_setFrameRecursionDepth++;
        bool isPlayerSprite = (Options & FrameStateOptions.PlayerSprite) != 0;
        int loopLimit = isPlayerSprite ? PlayerSpriteLoopLimit : InfiniteLoopLimit;
        int loopCount = 0;
        while (true)
        {
            var prevFrame = Frame;
            SetFrameIndexMember(entity, index);
            var curFrame = Frame;

            if ((Options & FrameStateOptions.PlayerSprite) == 0)
            {
                if (curFrame.KeepSprite)
                {
                    if (entity.ScriptSpriteIndex < 0 && !prevFrame.IsNullFrame && !prevFrame.KeepSprite)
                        entity.ScriptSpriteIndex = prevFrame.SpriteIndex;
                }
                else if (entity.ScriptSpriteIndex >= 0)
                {
                    entity.ScriptSpriteIndex = -1;
                }

                if (curFrame.KeepFrame)
                {
                    if (entity.ScriptFrame < 0 && !prevFrame.IsNullFrame && !prevFrame.KeepFrame)
                        entity.ScriptFrame = prevFrame.Frame;
                }
                else if (entity.ScriptFrame >= 0)
                {
                    entity.ScriptFrame = -1;
                }
            }

            if (curFrame.RandomTicksMin >= 0 && curFrame.RandomTicksMax >= curFrame.RandomTicksMin)
            {
                int span = curFrame.RandomTicksMax - curFrame.RandomTicksMin + 1;
                CurrentTick = span > 1 ? curFrame.RandomTicksMin + (WorldStatic.Random.NextByte() % span) : curFrame.RandomTicksMin;
            }
            else
            {
                CurrentTick = curFrame.Ticks;
            }

            if (WorldStatic.IsFastMonsters && curFrame.Properties.Fast)
                CurrentTick /= 2;

            if (WorldStatic.IsSlowMonsters && curFrame.Properties.Slow)
                CurrentTick *= 2;

            if (WorldStatic.SlowTickEnabled)
                CheckSlowTickDistance(entity);
            else if (entity.SlowTickMultiplier != 1 || entity.SlowTickMoveMultiplier != 1)
            {
                entity.SlowTickMultiplier = 1;
                entity.SlowTickMoveMultiplier = 1;
            }
            int postSlowTick = CurrentTick;

            // Doom set the offsets only if misc1 wasn't zero; DECORATE Offset(x, y) applies on PlayerSprite frames.
            if ((Options & FrameStateOptions.PlayerSprite) != 0 && entity.PlayerObj != null)
            {
                if (ActivePlayerSpriteLayer == 1)
                {
                    if (curFrame.DehackedMisc1 != 0)
                    {
                        entity.PlayerObj.WeaponOffset.X = curFrame.DehackedMisc1;
                        entity.PlayerObj.WeaponOffset.Y = curFrame.DehackedMisc2;
                        entity.PlayerObj.PrevWeaponOffset.X = curFrame.DehackedMisc1;
                        entity.PlayerObj.PrevWeaponOffset.Y = curFrame.DehackedMisc2;
                    }
                    else if (curFrame.Properties.Offset.X != 0 || curFrame.Properties.Offset.Y != 0)
                    {
                        entity.PlayerObj.WeaponOffset.X = curFrame.Properties.Offset.X;
                        entity.PlayerObj.WeaponOffset.Y = curFrame.Properties.Offset.Y;
                    }
                }
                else if (curFrame.Properties.Offset.X != 0 || curFrame.Properties.Offset.Y != 0)
                {
                    var activeWep = entity.PlayerObj.AnimationWeapon ?? entity.PlayerObj.Weapon;
                    activeWep?.SetOverlayOffset(ActivePlayerSpriteLayer, curFrame.Properties.Offset.X, curFrame.Properties.Offset.Y, flags: 0);
                }
            }

            if ((Options & FrameStateOptions.DestroyOnStop) != 0 && curFrame.IsNullFrame)
            {
                WorldStatic.EntityManager.Destroy(entity);
                break;
            }

            loopCount++;
            if (loopCount > loopLimit)
            {
                if (isPlayerSprite && ActivePlayerSpriteLayer == 1 && entity.PlayerObj is { } plr &&
                    plr.PendingWeapon != null && !plr.WeaponDisableSwitch &&
                    plr.Weapon != null && ReferenceEquals(plr.AnimationWeapon, plr.Weapon) &&
                    !IsState(plr.Weapon.Definition, Constants.FrameStates.Deselect))
                {
                    // Allow a queued weapon switch to break out of a 0-tic weapon state loop cleanly.
                    plr.ForceLowerWeapon(setTop: true);
                    goto Exit;
                }

                LogStackError(entity.Definition);
                break;
            }

            var actionFunc = curFrame.ActionFunction;
            if (actionFunc != null)
            {
                switch (curFrame.FastAction)
                {
                    case FastActionKind.Look:
                    {
                        int beforeLookIndex = FrameIndex;
                        EntityActionFunctions.A_Look(entity);
                        if (entity == null || entity.IsDisposed || s_setFrameRecursionAborted || FrameIndex != beforeLookIndex)
                            goto Exit;
                        break;
                    }
                    case FastActionKind.ClosetLook:
                    {
                        int beforeClosetIndex = FrameIndex;
                        EntityActionFunctions.A_ClosetLook(entity);
                        if (entity == null || entity.IsDisposed || s_setFrameRecursionAborted || FrameIndex != beforeClosetIndex)
                            goto Exit;
                        break;
                    }
                    case FastActionKind.JumpIf:
                    {
                        // Weapon/PSprite states resolve jump labels against the active weapon definition
                        // and need weapon-transition guards, so route PlayerSprite frames through InvokeGeneralAction.
                        if ((Options & FrameStateOptions.PlayerSprite) == 0)
                        {
                            if (EntityActionFunctions.TryFastJumpIf(entity, curFrame, entity.Definition, out int jumpIdx))
                            {
                                index = jumpIdx;
                                continue;
                            }
                        }
                        else
                        {
                            int res = InvokeGeneralAction(entity, curFrame, actionFunc, isOutermost, out int jumpIdx);
                            if (res == 0)
                                goto Exit;
                            if (res == 2)
                            {
                                index = jumpIdx;
                                continue;
                            }
                        }
                        break;
                    }
                    case FastActionKind.JumpIfInventory:
                    {
                        if (EntityActionFunctions.FastJumpIfInventoryNeedsGeneral(entity, curFrame))
                        {
                            int res = InvokeGeneralAction(entity, curFrame, actionFunc, isOutermost, out int jumpIdx);
                            if (res == 0)
                                goto Exit;
                            if (res == 2)
                            {
                                index = jumpIdx;
                                continue;
                            }
                        }
                        break;
                    }
                    default:
                    {
                        int res = InvokeGeneralAction(entity, curFrame, actionFunc, isOutermost, out int jumpIdx);
                        if (res == 0)
                            goto Exit;
                        if (res == 2)
                        {
                            index = jumpIdx;
                            continue;
                        }
                        break;
                    }
                }
            }

            if ((curFrame.ScriptAction != null || curFrame.ScriptActionMethod != null) && entity != null && !entity.IsDisposed)
            {
                int res = InvokeScriptAction(entity, curFrame, isOutermost, out int jumpIdx);
                if (res == 0)
                    goto Exit;
                if (res == 2)
                {
                    index = jumpIdx;
                    continue;
                }
                if (WorldStatic.SlowTickEnabled && CurrentTick != postSlowTick && CurrentTick > 0 && FrameIndex == curFrame.MasterFrameIndex)
                    CheckSlowTickDistance(entity);
                else if (!WorldStatic.SlowTickEnabled && (entity.SlowTickMultiplier != 1 || entity.SlowTickMoveMultiplier != 1))
                {
                    entity.SlowTickMultiplier = 1;
                    entity.SlowTickMoveMultiplier = 1;
                }
            }

            if (entity == null || entity.IsDisposed || FrameIndex == Constants.NullFrameIndex)
                break;

            if (curFrame.BranchType == ActorStateBranch.Stop && curFrame.Ticks >= 0)
            {
                if (curFrame.Ticks == 0)
                {
                    if ((Options & FrameStateOptions.PlayerSprite) != 0)
                        SetFrameIndexMember(entity, Constants.NullFrameIndex);
                    else if ((Options & FrameStateOptions.DestroyOnStop) != 0)
                        WorldStatic.EntityManager.Destroy(entity);
                }
                break;
            }

            if (curFrame.BranchType == ActorStateBranch.Wait && curFrame.Ticks == 0)
                break;

            if (curFrame.Ticks != 0)
                break;

            index = curFrame.NextFrameIndex;
        }

    Exit:
        s_setFrameRecursionDepth--;
        if (isOutermost)
            s_setFrameRecursionAborted = false;
    }

    // Returns: 0 = return/abort, 1 = continue frame, 2 = jump to jumpIdx
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int InvokeGeneralAction(Entity entity, EntityFrame frame, EntityActionFunctions.ActionFunction actionFunc, bool isOutermost, out int jumpIdx)
    {
        jumpIdx = -1;
        var prevActionFrame = CurrentActionFrame;
        var prevActionDef = CurrentActionDefinition;
        int prevJump = PendingJumpFrameIndex;
        int beforeIndex = FrameIndex;
        bool isPlayerSprite = (Options & FrameStateOptions.PlayerSprite) != 0;
        var beforeAnimWeapon = isPlayerSprite ? (entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon) : null;
        int activeLayer = isPlayerSprite ? ActivePlayerSpriteLayer : 0;
        int beforeLayerVersion = beforeAnimWeapon?.GetOverlayVersion(activeLayer) ?? 0;

        CurrentActionFrame = frame;
        CurrentActionDefinition = isPlayerSprite
            ? (beforeAnimWeapon?.Definition ?? entity.Definition)
            : entity.Definition;
        PendingJumpFrameIndex = -1;

        try
        {
            actionFunc.Invoke(entity);
            jumpIdx = PendingJumpFrameIndex;
        }
        catch
        {
            s_setFrameRecursionDepth--;
            if (isOutermost)
                s_setFrameRecursionAborted = false;
            throw;
        }
        finally
        {
            CurrentActionFrame = prevActionFrame;
            CurrentActionDefinition = prevActionDef;
            PendingJumpFrameIndex = prevJump;
        }

        if (entity == null || entity.IsDisposed || s_setFrameRecursionAborted)
            return 0;

        if (isPlayerSprite)
        {
            var afterAnimWeapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
            if (!ReferenceEquals(afterAnimWeapon, beforeAnimWeapon) ||
                (beforeAnimWeapon != null && beforeAnimWeapon.GetOverlayVersion(activeLayer) != beforeLayerVersion))
            {
                return 0;
            }
        }

        if (jumpIdx >= 0 && jumpIdx < WorldStatic.Frames.Count)
            return 2;

        // If the action function directly transitioned this FrameState (e.g. A_Raise -> SetReadyState,
        // A_Lower -> BringupWeapon, A_ReFire -> SetFireState), do not overwrite the new state by
        // continuing a 0-tic loop on the old frame.
        if (FrameIndex != beforeIndex)
        {
            return 0;
        }

        return 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int InvokeScriptAction(Entity entity, EntityFrame frame, bool isOutermost, out int jumpIdx)
    {
        jumpIdx = -1;
        int beforeScriptIndex = FrameIndex;
        bool isPlayerSprite = (Options & FrameStateOptions.PlayerSprite) != 0;
        Weapon? beforeAnimWeapon = null;
        int activeLayer = isPlayerSprite ? ActivePlayerSpriteLayer : 0;
        int beforeLayerVersion = 0;
        Helion.ZScript.Runtime.ZScriptObject? invoker = null;
        if (isPlayerSprite && entity.PlayerObj is { } plr)
        {
            beforeAnimWeapon = plr.AnimationWeapon ?? plr.Weapon;
            if (beforeAnimWeapon != null)
            {
                beforeLayerVersion = beforeAnimWeapon.GetOverlayVersion(activeLayer);
                invoker = WorldStatic.World.ZScriptRuntime?.WrapWeapon(beforeAnimWeapon);
                if (invoker is { IsDestroyed: true })
                    return 0;
            }
        }

        EntityFrame? jumpTarget;
        try
        {
            jumpTarget = frame.ScriptAction != null
                ? WorldStatic.World.ZScriptRuntime?.ExecuteStateAction(entity, frame.ScriptAction, invoker, stateFrameIndex: FrameIndex)
                : WorldStatic.World.ZScriptRuntime?.ExecuteDecorateScriptMethod(entity, frame.ScriptActionMethod!, frame.Args, invoker, stateFrameIndex: FrameIndex);
        }
        catch
        {
            s_setFrameRecursionDepth--;
            if (isOutermost)
                s_setFrameRecursionAborted = false;
            throw;
        }

        if (entity.IsDisposed || s_setFrameRecursionAborted)
            return 0;
        if (isPlayerSprite)
        {
            var afterAnimWeapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
            if (!ReferenceEquals(afterAnimWeapon, beforeAnimWeapon) ||
                (beforeAnimWeapon != null && beforeAnimWeapon.GetOverlayVersion(activeLayer) != beforeLayerVersion))
            {
                return 0;
            }
        }
        if (FrameIndex != beforeScriptIndex)
            return 0;
        if (jumpTarget != null && !entity.IsDisposed)
        {
            jumpIdx = jumpTarget.MasterFrameIndex;
            return 2;
        }
        return 1;
    }

    private void CheckSlowTickDistance(Entity entity)
    {
        entity.SlowTickMultiplier = 1;
        entity.SlowTickMoveMultiplier = 1;
        if (!WorldStatic.SlowTickEnabled || WorldStatic.SlowTickDistance <= 0)
            return;

        // Only skip SlowTick for entities actively running dedicated ClosetLook/ClosetChase frames.
        // Mod monsters tagged MonsterCloset that do not qualify for vanilla closet frames still need SlowTick.
        if ((entity.ClosetFlags & (ClosetFlags.ClosetLook | ClosetFlags.ClosetChase)) != 0 || entity.IsPlayer)
            return;

        double slowDistSq = (double)WorldStatic.SlowTickDistance * WorldStatic.SlowTickDistance;
        if (CurrentTick > 0 &&
            (Frame.IsSlowTickTracer || Frame.IsSlowTickChase || Frame.IsSlowTickLook) &&
            (entity.RenderDistanceSquared > slowDistSq ||
            entity.LastRenderGametick != WorldStatic.World.Gametick))
        {
            // Stagger distant/off-screen frame ticks with prime per-tic spreads so monsters that share
            // identical frame lengths (e.g. 10-tic A_Look or 3-tic A_Chase) do not stay phase-locked
            // into periodic thundering-herd spikes.
            int baseTicks = CurrentTick;
            int stagger = 0;
            bool preferIdleLook = Frame.IsSlowTickLook && WorldStatic.SlowTickLookMultiplier > 0 &&
                entity.Target() == null && !entity.IsDead();
            if (preferIdleLook)
            {
                entity.SlowTickMultiplier = WorldStatic.SlowTickLookMultiplier;
                // Distant/off-screen idle monsters with 1-4 tic mod A_Look loops (e.g. 1-tic look frames)
                // use vanilla Doom's standard 10-tic base look cadence when off-screen/distant, and a longer
                // cadence when far beyond 2x SlowTickDistance and completely off-screen without a SoundTarget
                // (NoiseAlert wakes monsters in sound-flooded sectors immediately).
                int minBaseTicks = 10;
                if (entity.LastRenderGametick != WorldStatic.World.Gametick &&
                    entity.Sector.SoundTarget.Get() == null &&
                    WorldStatic.World.Player is { } plr)
                {
                    double dx = entity.Position.X - plr.Position.X;
                    double dy = entity.Position.Y - plr.Position.Y;
                    if (dx * dx + dy * dy > slowDistSq * 4.0)
                        minBaseTicks = 24;
                }
                int effectiveTicks = Math.Max(CurrentTick, minBaseTicks);
                baseTicks = effectiveTicks * WorldStatic.SlowTickLookMultiplier;
                int spread = baseTicks >= 23 ? 23 : baseTicks >= 19 ? 19 : baseTicks >= 13 ? 13 : baseTicks >= 7 ? 7 : 5;
                stagger = (int)(unchecked((uint)SlowTickOffsetLook++) % (uint)spread) - (spread / 4);
            }
            else if (Frame.IsSlowTickChase && WorldStatic.SlowTickChaseMultiplier > 0)
            {
                entity.SlowTickMultiplier = WorldStatic.SlowTickChaseMultiplier;
                int effectiveTicks = CurrentTick;
                int moveScale = 1;
                // 1-tic smooth-chase mod loops (e.g. 1-tic A_Chase/A_SmartChase frames) already inside
                // SlowTick (> SlowTickDistance or off-screen) normalize to vanilla Doom's 3-tic base chase
                // cadence, scaling movement step via SlowTickMoveMultiplier so movement speed and
                // CheckMissileRange attack cadence both stay exact.
                if (CurrentTick == 1 &&
                    entity.MonsterMovementSpeed > 0.0 &&
                    entity.MonsterMovementSpeed <= 12.0)
                {
                    effectiveTicks = 3;
                    moveScale = 3;
                }
                entity.SlowTickMoveMultiplier = (short)(WorldStatic.SlowTickChaseMultiplier * moveScale);
                baseTicks = effectiveTicks * WorldStatic.SlowTickChaseMultiplier;
                int spread = baseTicks >= 13 ? 13 : baseTicks >= 7 ? 7 : baseTicks >= 5 ? 5 : 3;
                stagger = (int)(unchecked((uint)SlowTickOffsetChase++) % (uint)spread) - (spread / 4);
            }
            else if (Frame.IsSlowTickLook && WorldStatic.SlowTickLookMultiplier > 0)
            {
                entity.SlowTickMultiplier = WorldStatic.SlowTickLookMultiplier;
                baseTicks = CurrentTick * WorldStatic.SlowTickLookMultiplier;
                int spread = baseTicks >= 23 ? 23 : baseTicks >= 19 ? 19 : baseTicks >= 13 ? 13 : baseTicks >= 7 ? 7 : 5;
                stagger = (int)(unchecked((uint)SlowTickOffsetLook++) % (uint)spread) - (spread / 4);
            }
            else if (Frame.IsSlowTickTracer && WorldStatic.SlowTickTracerMultiplier > 0)
            {
                entity.SlowTickMultiplier = WorldStatic.SlowTickTracerMultiplier;
                baseTicks = CurrentTick * WorldStatic.SlowTickTracerMultiplier;
                int spread = baseTicks >= 7 ? 7 : baseTicks >= 5 ? 5 : 3;
                stagger = (int)(unchecked((uint)SlowTickOffsetTracer++) % (uint)spread) - (spread / 4);
            }

            CurrentTick = Math.Max(CurrentTick, baseTicks + stagger);
        }
    }

    private readonly void LogStackError(EntityDefinition def)
    {
        string method = string.Empty;
        if (Frame.ActionFunction != null)
            method = $"function '{Frame.ActionFunction.Method.Name}'";

        Log.Error($"Stack limit reached for '{def.Name}' {method}");
    }

    public void TickEntity(Entity entity)
    {
        FrameIndexCheck();
        if (CurrentTick == -1)
            return;

        // Preserve vanilla Doom/Dehacked behavior where a 0-tic self-looping spawn frame decrements to -1,
        // while allowing DECORATE/ZDoom 0-tic initial Spawn frames (e.g. TNT1 A 0 -> next state or Stop) to advance.
        if (CurrentTick == 0 && (Frame.NextFrameIndex != Frame.MasterFrameIndex || Frame.BranchType == ActorStateBranch.Stop))
        {
            ExecuteTick(entity);
            return;
        }

        CurrentTick--;
        if (CurrentTick == 0)
        {
            if (ExecuteTick(entity) == TickStatus.Stop)
                return;
        }
    }

    public void TickPlayerSprite(Entity entity, bool doubleSpeed = false)
    {
        FrameIndexCheck();
        if (CurrentTick == -1)
            return;

        if (CurrentTick == 0)
        {
            if (Frame.IsNullFrame)
                return;
            if (Frame.BranchType == ActorStateBranch.Wait)
            {
                ExecuteTick(entity);
                return;
            }

            // A non-null PSprite sitting at 0 tics (e.g. from ZScript `psprite.tics = 0`, an aborted
            // 0-tic state loop yielding across tics, or a savegame captured in that state) must resume
            // instead of remaining permanently frozen and blocking weapon switching.
            if (Frame.Ticks == 0)
                SetFrameIndexInternal(entity, FrameIndex);
            else
                ExecuteTick(entity);
            return;
        }

        CurrentTick--;
        // Match GZDoom PSprite::Tick (bPowDouble): only apply the extra decrement when
        // CurrentTick is still > 0, so 1-tic frames are never skipped and N-tic frames
        // last ceil(N / 2) tics rather than carrying the extra tick into the next state.
        if (doubleSpeed && CurrentTick > 0)
            CurrentTick--;

        if (CurrentTick <= 0)
        {
            if (ExecuteTick(entity) == TickStatus.Stop)
                return;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TickStatus ExecuteTick(Entity entity)
    {
        if (Frame.BranchType == ActorStateBranch.Stop)
        {
            if ((Options & FrameStateOptions.PlayerSprite) != 0)
            {
                SetFrameIndexMember(entity, Constants.NullFrameIndex);
                return TickStatus.Stop;
            }
            if ((Options & FrameStateOptions.DestroyOnStop) != 0)
            {
                WorldStatic.EntityManager.Destroy(entity);
                return TickStatus.Stop;
            }
        }

        SetFrameIndexInternal(entity, Frame.NextFrameIndex);
        return TickStatus.Continue;
    }


    [Conditional("DEBUG")]
    private readonly void FrameIndexCheck()
    {
        Precondition(FrameIndex >= 0 && FrameIndex < WorldStatic.Frames.Count, "Out of range frame index for entity");
    }

    public FrameStateModel ToFrameStateModel()
    {
        return new FrameStateModel()
        {
            FrameIndex = FrameIndex,
            Tics = CurrentTick,
            Destroy = (Options & FrameStateOptions.DestroyOnStop) != 0,
            PlayerSprite = (Options & FrameStateOptions.PlayerSprite) != 0
        };
    }

    public override bool Equals(object? obj)
    {
        if (obj is not FrameState frameState)
            return false;

        return
            frameState.FrameIndex == FrameIndex &&
            frameState.CurrentTick == CurrentTick &&
            frameState.Options == Options;
    }

    public override int GetHashCode()
    {
        return base.GetHashCode();
    }

    public static bool operator ==(FrameState left, FrameState right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(FrameState left, FrameState right)
    {
        return !(left == right);
    }
}
