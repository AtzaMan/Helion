using System;
using System.Collections.Generic;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Resources.Definitions.Zdoom;
using Helion.Util;
using Helion.ZScript.Runtime;
using static Helion.Util.Assertion.Assert;
using static Helion.World.Entities.Definition.States.EntityActionFunctions;

namespace Helion.World.Entities.Definition.States;

public enum FastActionKind : byte
{
    General = 0,
    Look = 1,
    ClosetLook = 2,
    JumpIf = 3,
    JumpIfInventory = 4,
    CheckSight = 5,
    Jump = 6
}

public sealed class IdleLookCycleInfo
{
    public static readonly IdleLookCycleInfo NotIdle = new(false, false, null, null);
    public static readonly IdleLookCycleInfo Pure = new(true, false, null, null);

    public readonly bool IsIdleLookCycle;
    public readonly bool NeedsDryWater;
    public readonly (string ItemName, int MinAmount)[]? RequiredAbsentInventory;
    public readonly EntityFrame[]? IdempotentScriptFrames;

    public bool IsUnconditionallyPure =>
        IsIdleLookCycle && !NeedsDryWater && RequiredAbsentInventory == null && IdempotentScriptFrames == null;

    public IdleLookCycleInfo(bool isIdleLookCycle, bool needsDryWater,
        (string ItemName, int MinAmount)[]? requiredAbsentInventory, EntityFrame[]? idempotentScriptFrames)
    {
        IsIdleLookCycle = isIdleLookCycle;
        NeedsDryWater = needsDryWater;
        RequiredAbsentInventory = requiredAbsentInventory;
        IdempotentScriptFrames = idempotentScriptFrames;
    }
}

public class EntityFrame
{
    public string VanillaActorName;
    public string Sprite;
    public int SpriteIndex;
    public string OriginalSprite;
    public int Frame;
    public int Ticks;
    public int RandomTicksMin = -1;
    public int RandomTicksMax = -1;
    public bool KeepSprite;
    public bool KeepFrame;
    public bool IsInvisible;
    public EntityFrameProperties Properties;
    private ActionFunction? m_actionFunction;
    public FastActionKind FastAction;
    public ActionFunction? ActionFunction
    {
        get => m_actionFunction;
        set
        {
            m_actionFunction = value;
            FastAction = EntityActionFunctions.ClassifyFastAction(value);
        }
    }
    public VmFunction? ScriptAction;
    public ZScriptMethodInfo? ScriptActionMethod;
    public int NextFrameIndex;
    public ActorStateBranch BranchType;

    public int DehackedMisc1;
    public int DehackedMisc2;
    public int DehackedArgs1;
    public int DehackedArgs2;
    public int DehackedArgs3;
    public int DehackedArgs4;
    public int DehackedArgs5;
    public int DehackedArgs6;
    public int DehackedArgs7;
    public int DehackedArgs8;
    public int MasterFrameIndex;
    public int VanillaIndex;
    public FrameArgs Args = FrameArgs.Default;
    public EntityFrame NextFrame => m_table.Frames[NextFrameIndex];
    public bool IsNullFrame => MasterFrameIndex == Constants.NullFrameIndex;
    public bool IsSlowTickChase;
    public bool IsSlowTickLook;
    public bool IsSlowTickTracer;
    internal byte MasterSleepLoopState;
    internal object? CachedDecorateAnonBlock;
    internal ZScriptCompiledProgram? CachedDecorateArgsProgram;
    internal ZScriptValue[]? CachedDecorateScriptArgs;
    internal bool CachedDecorateArgsDynamic;
    private IdleLookCycleInfo? m_idleLookCycleCache;
    private int m_idleLookDefId = -1;
    private IdleLookCycleInfo? m_idleLookDefCache;
    private sbyte m_pureVisualCycleCache;
    internal GldefsDefinition? CachedFrameLightGldefs;

    public bool IsPureIdleLookCycle() => GetIdleLookCycleInfo(null).IsUnconditionallyPure;

    public bool IsPureIdleLookCycle(EntityDefinition? def) => GetIdleLookCycleInfo(def).IsUnconditionallyPure;

    public IdleLookCycleInfo GetIdleLookCycleInfo(EntityDefinition? def)
    {
        if (m_idleLookCycleCache != null)
            return m_idleLookCycleCache;

        if (def != null && m_idleLookDefId == def.Id && m_idleLookDefCache != null)
            return m_idleLookDefCache;

        var info = ComputeIdleLookCycleInfo(def, out bool usedDef);
        if (!usedDef)
        {
            m_idleLookCycleCache = info;
        }
        else if (def != null)
        {
            m_idleLookDefId = def.Id;
            m_idleLookDefCache = info;
        }
        return info;
    }

    private static bool IsShortLoopFreeScript(VmFunction? fn)
    {
        if (fn == null || fn.Code.Length == 0 || fn.Code.Length > 24)
            return false;
        var code = fn.Code;
        for (int i = 0; i < code.Length; i++)
        {
            var op = code[i].Op;
            if (op == VmOpcode.Jmp && code[i].S24 <= 0)
                return false;
            if ((op == VmOpcode.JmpIfFalse || op == VmOpcode.JmpIfTrue) && code[i].S16 <= 0)
                return false;
        }
        return true;
    }

    private IdleLookCycleInfo ComputeIdleLookCycleInfo(EntityDefinition? def, out bool usedDef)
    {
        usedDef = false;
        if (Ticks <= 0 || IsNullFrame)
            return IdleLookCycleInfo.NotIdle;

        var frames = m_table.Frames;
        Span<int> visited = stackalloc int[64];
        int visitedCount = 0;
        int qHead = 0;

        visited[visitedCount++] = MasterFrameIndex;
        bool hasPositiveLook = false;
        bool needsDryWater = false;
        List<(string ItemName, int MinAmount)>? requiredAbsentInv = null;
        List<EntityFrame>? scriptFrames = null;

        while (qHead < visitedCount)
        {
            int curIdx = visited[qHead++];
            var cur = frames[curIdx];

            if (cur.IsNullFrame || cur.Ticks < 0 || cur.RandomTicksMin >= 0 ||
                cur.BranchType is ActorStateBranch.Stop or ActorStateBranch.Fail or ActorStateBranch.Wait)
                return IdleLookCycleInfo.NotIdle;

            if (cur.Ticks == 0 && cur.NextFrameIndex == curIdx)
                return IdleLookCycleInfo.NotIdle;

            if (cur.ScriptAction != null || cur.ScriptActionMethod != null)
            {
                if (cur.Ticks != 0 || cur.ActionFunction != null)
                    return IdleLookCycleInfo.NotIdle;
                var fn = cur.ScriptAction ?? cur.ScriptActionMethod?.Bytecode;
                if (!IsShortLoopFreeScript(fn))
                    return IdleLookCycleInfo.NotIdle;
                scriptFrames ??= new List<EntityFrame>(2);
                if (!scriptFrames.Contains(cur))
                    scriptFrames.Add(cur);
            }
            else if (cur.ActionFunction != null)
            {
                if (cur.FastAction == FastActionKind.Look)
                {
                    if (cur.Ticks > 0)
                        hasPositiveLook = true;
                }
                else if (cur.FastAction == FastActionKind.CheckSight)
                {
                    usedDef = true;
                    if (def == null)
                        return IdleLookCycleInfo.NotIdle;

                    // If the target label does not exist on this actor (e.g. typoed state label),
                    // A_CheckSight safely falls through to NextFrameIndex.
                    if (EntityActionFunctions.TryResolveStaticJumpTarget(cur, def, 0, out int jumpIdx))
                    {
                        if ((uint)jumpIdx >= (uint)frames.Count || (cur.Ticks == 0 && jumpIdx == curIdx))
                            return IdleLookCycleInfo.NotIdle;

                        bool seenJump = false;
                        for (int i = 0; i < visitedCount; i++)
                        {
                            if (visited[i] == jumpIdx) { seenJump = true; break; }
                        }
                        if (!seenJump)
                        {
                            if (visitedCount >= 64)
                                return IdleLookCycleInfo.NotIdle;
                            visited[visitedCount++] = jumpIdx;
                        }
                    }
                }
                else if (cur.FastAction == FastActionKind.Jump)
                {
                    usedDef = true;
                    if (def == null || cur.Args.Count < 2)
                        return IdleLookCycleInfo.NotIdle;

                    for (int a = 1; a < cur.Args.Count; a++)
                    {
                        if (!EntityActionFunctions.TryResolveStaticJumpTarget(cur, def, a, out int jumpIdx) ||
                            (uint)jumpIdx >= (uint)frames.Count || (cur.Ticks == 0 && jumpIdx == curIdx))
                            return IdleLookCycleInfo.NotIdle;

                        bool seenJump = false;
                        for (int i = 0; i < visitedCount; i++)
                        {
                            if (visited[i] == jumpIdx) { seenJump = true; break; }
                        }
                        if (!seenJump)
                        {
                            if (visitedCount >= 64)
                                return IdleLookCycleInfo.NotIdle;
                            visited[visitedCount++] = jumpIdx;
                        }
                    }
                }
                else if (cur.FastAction == FastActionKind.JumpIfInventory && EntityActionFunctions.IsClosetSafeConditionalJump(cur))
                {
                    string itemName = cur.Args.GetString(0);
                    int reqAmt = cur.Args.Values[1] is int ri ? ri : (int)(double)cur.Args.Values[1];
                    if (string.IsNullOrEmpty(itemName) || reqAmt <= 0)
                        return IdleLookCycleInfo.NotIdle;
                    requiredAbsentInv ??= new List<(string, int)>(2);
                    bool dup = false;
                    for (int i = 0; i < requiredAbsentInv.Count; i++)
                    {
                        if (requiredAbsentInv[i].ItemName.Equals(itemName, StringComparison.OrdinalIgnoreCase))
                        {
                            if (reqAmt < requiredAbsentInv[i].MinAmount)
                                requiredAbsentInv[i] = (itemName, reqAmt);
                            dup = true;
                            break;
                        }
                    }
                    if (!dup)
                        requiredAbsentInv.Add((itemName, reqAmt));
                }
                else if (cur.FastAction == FastActionKind.JumpIf)
                {
                    if (EntityActionFunctions.IsClosetSafeConditionalJump(cur))
                    {
                        // Constant false or zero-args-only expression: always falls through when Args == 0.
                    }
                    else if (EntityActionFunctions.IsDryWaterOnlyJumpIf(cur))
                    {
                        needsDryWater = true;
                    }
                    else
                    {
                        return IdleLookCycleInfo.NotIdle;
                    }
                }
                else
                {
                    return IdleLookCycleInfo.NotIdle;
                }
            }

            int nextIdx = cur.NextFrameIndex;
            if ((uint)nextIdx >= (uint)frames.Count)
                return IdleLookCycleInfo.NotIdle;

            bool seenNext = false;
            for (int i = 0; i < visitedCount; i++)
            {
                if (visited[i] == nextIdx) { seenNext = true; break; }
            }
            if (!seenNext)
            {
                if (visitedCount >= 64)
                    return IdleLookCycleInfo.NotIdle;
                visited[visitedCount++] = nextIdx;
            }
        }

        if (!hasPositiveLook)
            return IdleLookCycleInfo.NotIdle;

        // Verify no zero-tick cycle exists along NextFrame edges
        for (int i = 0; i < visitedCount; i++)
        {
            var cur = frames[visited[i]];
            if (cur.Ticks > 0)
                continue;
            int step = 0;
            var walk = cur;
            while (walk.Ticks == 0)
            {
                if (++step > 16)
                    return IdleLookCycleInfo.NotIdle;
                walk = walk.NextFrame;
            }
        }

        if (!needsDryWater && requiredAbsentInv == null && scriptFrames == null)
            return IdleLookCycleInfo.Pure;

        return new IdleLookCycleInfo(
            true,
            needsDryWater,
            requiredAbsentInv?.ToArray(),
            scriptFrames?.ToArray());
    }

    public bool IsPureVisualCycle()
    {
        sbyte cached = m_pureVisualCycleCache;
        if (cached != 0)
            return cached > 0;

        bool result = ComputePureVisualCycle();
        m_pureVisualCycleCache = result ? (sbyte)1 : (sbyte)-1;
        return result;
    }

    private bool ComputePureVisualCycle()
    {
        var cur = this;
        for (int step = 0; step < 32; step++)
        {
            if (cur.IsNullFrame || cur.Ticks <= 0 || cur.RandomTicksMin >= 0 ||
                cur.ActionFunction != null || cur.ScriptAction != null || cur.ScriptActionMethod != null ||
                cur.BranchType is ActorStateBranch.Stop or ActorStateBranch.Fail or ActorStateBranch.Wait)
                return false;

            cur = cur.NextFrame;
            if (ReferenceEquals(cur, this))
                return step >= 1;
        }
        return false;
    }
    internal DynamicLightDefinition? CachedFrameLightDef;

    private EntityFrameTable m_table;
    private int m_sequenceEndFrameIndex = -1;

    public EntityFrame(EntityFrameTable table, string sprite, int frame, int ticks, in EntityFrameProperties properties,
        ActionFunction? actionFunction, int nextFrameIndex, string vanillaActorName, IList<object>? frameArgs = null)
    {
        Precondition(nextFrameIndex >= 0, "Cannot have a negative 'next frame index' for an entity frame");
        m_table = table;
        VanillaActorName = vanillaActorName;
        Sprite = sprite;
        OriginalSprite = sprite;
        Frame = frame;
        Ticks = ticks;
        Properties = properties;
        ActionFunction = actionFunction;
        NextFrameIndex = nextFrameIndex;
        BranchType = ActorStateBranch.None;

        if (frameArgs != null)
            Args = new FrameArgs(frameArgs);

        IsSlowTickChase = ActionFunction == EntityActionFunctions.A_Chase || ActionFunction == EntityActionFunctions.A_VileChase ||
            ActionFunction == EntityActionFunctions.A_HealChase || ActionFunction == EntityActionFunctions.ZD_Wander;
        IsSlowTickLook = ActionFunction == EntityActionFunctions.A_Look || ActionFunction == EntityActionFunctions.ZD_LookEx ||
            ActionFunction == EntityActionFunctions.ZD_Look2 || ActionFunction == EntityActionFunctions.ZD_TurretLook;
        IsSlowTickTracer = ActionFunction == EntityActionFunctions.A_Tracer || ActionFunction == EntityActionFunctions.A_SeekTracer;

        CheckSetInvisible();
    }

    internal void ResetSynthetic(EntityFrameTable table, EntityFrame origFrame, ActionFunction actionFunction, FrameArgs args)
    {
        m_table = table;
        VanillaActorName = origFrame.VanillaActorName;
        Sprite = origFrame.Sprite;
        OriginalSprite = origFrame.Sprite;
        SpriteIndex = origFrame.SpriteIndex;
        Frame = origFrame.Frame;
        Ticks = origFrame.Ticks;
        Properties = origFrame.Properties;
        m_actionFunction = actionFunction;
        NextFrameIndex = origFrame.NextFrameIndex;
        MasterFrameIndex = origFrame.MasterFrameIndex;
        BranchType = ActorStateBranch.None;
        Args = args;
        IsInvisible = origFrame.IsInvisible;
    }

    public void SetSprite(string sprite)
    {
        Sprite = sprite;
        SpriteIndex = m_table.GetSpriteIndex(sprite);
        CheckSetInvisible();
    }

    public override string ToString() => $"{Sprite} {Frame} {Ticks} action={ActionString} flow={BranchType} next={NextFrameIndex}]";

    private string ActionString =>
        ActionFunction == null ? "none" : ActionFunction.Method.Name;

    public int GetSequenceEndFrameIndex(IList<EntityFrame> frames)
    {
        int cached = m_sequenceEndFrameIndex;
        if (cached >= 0)
            return cached;

        int idx = MasterFrameIndex;
        int end = idx;
        for (int guard = 0; guard < 128 && (uint)idx < (uint)frames.Count; guard++)
        {
            var f = frames[idx];
            end = f.MasterFrameIndex;
            if (f.IsNullFrame || f.BranchType != ActorStateBranch.None)
                break;
            int next = f.NextFrameIndex;
            if (next != idx + 1)
                break;
            idx = next;
        }
        m_sequenceEndFrameIndex = end;
        return end;
    }

    public bool ContainsInSequence(EntityFrame candidate, IList<EntityFrame> frames)
    {
        int curIdx = candidate.MasterFrameIndex;
        int baseIdx = MasterFrameIndex;
        return curIdx >= baseIdx && curIdx <= GetSequenceEndFrameIndex(frames);
    }

    private void CheckSetInvisible() =>
        IsInvisible = Sprite.Equals(Constants.InvisibleSprite, StringComparison.OrdinalIgnoreCase);
}
