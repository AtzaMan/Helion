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
    CheckSight = 5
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
    internal object? CachedDecorateAnonBlock;
    internal ZScriptCompiledProgram? CachedDecorateArgsProgram;
    internal ZScriptValue[]? CachedDecorateScriptArgs;
    internal bool CachedDecorateArgsDynamic;
    private sbyte m_pureIdleLookCycleCache;
    private int m_pureIdleLookDefId = -1;
    private sbyte m_pureIdleLookDefCache;
    private sbyte m_pureVisualCycleCache;
    internal GldefsDefinition? CachedFrameLightGldefs;

    public bool IsPureIdleLookCycle() => IsPureIdleLookCycle(null);

    public bool IsPureIdleLookCycle(EntityDefinition? def)
    {
        sbyte cached = m_pureIdleLookCycleCache;
        if (cached != 0)
            return cached > 0;

        if (def != null && m_pureIdleLookDefId == def.Id && m_pureIdleLookDefCache != 0)
            return m_pureIdleLookDefCache > 0;

        bool result = ComputePureIdleLookCycle(def, out bool usedDef);
        if (!usedDef)
        {
            m_pureIdleLookCycleCache = result ? (sbyte)1 : (sbyte)-1;
        }
        else if (def != null)
        {
            m_pureIdleLookDefId = def.Id;
            m_pureIdleLookDefCache = result ? (sbyte)1 : (sbyte)-1;
        }
        return result;
    }

    private bool ComputePureIdleLookCycle(EntityDefinition? def, out bool usedDef)
    {
        usedDef = false;
        if (Ticks <= 0 || IsNullFrame)
            return false;

        var frames = m_table.Frames;
        Span<int> visited = stackalloc int[64];
        int visitedCount = 0;
        int qHead = 0;

        visited[visitedCount++] = MasterFrameIndex;
        bool hasPositiveLook = false;

        while (qHead < visitedCount)
        {
            int curIdx = visited[qHead++];
            var cur = frames[curIdx];

            if (cur.IsNullFrame || cur.Ticks < 0 || cur.RandomTicksMin >= 0 ||
                cur.ScriptAction != null || cur.ScriptActionMethod != null ||
                cur.BranchType is ActorStateBranch.Stop or ActorStateBranch.Fail or ActorStateBranch.Wait)
                return false;

            if (cur.Ticks == 0 && cur.NextFrameIndex == curIdx)
                return false;

            if (cur.ActionFunction != null)
            {
                if (cur.FastAction == FastActionKind.Look)
                {
                    if (cur.Ticks > 0)
                        hasPositiveLook = true;
                }
                else if (cur.FastAction == FastActionKind.CheckSight)
                {
                    usedDef = true;
                    if (def == null || !EntityActionFunctions.TryResolveStaticJumpTarget(cur, def, 0, out int jumpIdx) ||
                        (uint)jumpIdx >= (uint)frames.Count || (cur.Ticks == 0 && jumpIdx == curIdx))
                        return false;

                    bool seenJump = false;
                    for (int i = 0; i < visitedCount; i++)
                    {
                        if (visited[i] == jumpIdx) { seenJump = true; break; }
                    }
                    if (!seenJump)
                    {
                        if (visitedCount >= 64)
                            return false;
                        visited[visitedCount++] = jumpIdx;
                    }
                }
                else
                {
                    return false;
                }
            }

            int nextIdx = cur.NextFrameIndex;
            if ((uint)nextIdx >= (uint)frames.Count)
                return false;

            bool seenNext = false;
            for (int i = 0; i < visitedCount; i++)
            {
                if (visited[i] == nextIdx) { seenNext = true; break; }
            }
            if (!seenNext)
            {
                if (visitedCount >= 64)
                    return false;
                visited[visitedCount++] = nextIdx;
            }
        }

        if (!hasPositiveLook)
            return false;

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
                    return false;
                walk = walk.NextFrame;
            }
        }

        return true;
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
