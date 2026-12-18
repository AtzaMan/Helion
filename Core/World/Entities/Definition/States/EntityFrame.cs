using System;
using System.Collections.Generic;
using Helion.Resources.Definitions.Decorate.States;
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
    JumpIfInventory = 4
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
    public readonly bool IsSlowTickChase;
    public readonly bool IsSlowTickLook;
    public readonly bool IsSlowTickTracer;

    private readonly EntityFrameTable m_table;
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
