using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Audio;
using Helion.Geometry.Vectors;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Util;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Players;
using Helion.World.Physics;
using Helion.World.Sound;
using Helion.World.Special.Specials;
using Helion.ZScript.Runtime;

namespace Helion.World.Entities.Definition.States;

public static partial class EntityActionFunctions
{
    private const double DegToRad = Math.PI / 180.0;

    private static EntityFrame GetActionFrame(Entity entity) =>
        FrameState.CurrentActionFrame ?? entity.FrameState.Frame;

    private static EntityDefinition GetActionDefinition(Entity entity) =>
        FrameState.CurrentActionDefinition ?? entity.Definition;

    private static FrameArgs GetActionArgs(Entity entity) =>
        GetActionFrame(entity).Args;

    private sealed class SyntheticInvokeSlot
    {
        public EntityFrame? Frame;
        public readonly FrameArgs FrameArgs = new();
        public readonly List<object> ArgList = new(8);
    }

    private const int SmallIntCacheMin = -16;
    private const int SmallIntCacheMax = 256;
    private static readonly object[] s_boxedSmallInts = CreateBoxedSmallInts();
    private static readonly object s_boxedDoubleZero = 0.0;
    private static readonly object s_boxedDoubleOne = 1.0;

    [ThreadStatic]
    private static SyntheticInvokeSlot[]? s_syntheticInvokePool;
    [ThreadStatic]
    private static int s_syntheticInvokeDepth;

    private static object[] CreateBoxedSmallInts()
    {
        var arr = new object[SmallIntCacheMax - SmallIntCacheMin + 1];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = SmallIntCacheMin + i;
        return arr;
    }

    private static object BoxIntFast(int v) =>
        (uint)(v - SmallIntCacheMin) <= (uint)(SmallIntCacheMax - SmallIntCacheMin)
            ? s_boxedSmallInts[v - SmallIntCacheMin]
            : v;

    private static object BoxDoubleFast(double v) =>
        v == 0.0 ? s_boxedDoubleZero : (v == 1.0 ? s_boxedDoubleOne : v);

    private static SyntheticInvokeSlot AcquireSyntheticInvokeSlot(out bool pooled)
    {
        int depth = s_syntheticInvokeDepth;
        if (depth < 8)
        {
            var pool = s_syntheticInvokePool ??= new SyntheticInvokeSlot[8];
            var slot = pool[depth] ??= new SyntheticInvokeSlot();
            s_syntheticInvokeDepth = depth + 1;
            pooled = true;
            return slot;
        }
        pooled = false;
        return new SyntheticInvokeSlot();
    }

    private static int InvokeWithSyntheticSlot(Entity entity, ActionFunction actionFunc, SyntheticInvokeSlot slot, IList<object> args)
    {
        var origFrame = GetActionFrame(entity);
        var table = entity.World.ArchiveCollection.EntityFrameTable;
        slot.FrameArgs.ResetValues(args);
        var syntheticFrame = slot.Frame;
        if (syntheticFrame == null)
        {
            syntheticFrame = new EntityFrame(
                table,
                origFrame.Sprite,
                origFrame.Frame,
                origFrame.Ticks,
                origFrame.Properties,
                actionFunc,
                origFrame.NextFrameIndex,
                origFrame.VanillaActorName)
            {
                MasterFrameIndex = origFrame.MasterFrameIndex,
                Args = slot.FrameArgs
            };
            slot.Frame = syntheticFrame;
        }
        else
        {
            syntheticFrame.ResetSynthetic(table, origFrame, actionFunc, slot.FrameArgs);
        }

        var prevFrame = FrameState.CurrentActionFrame;
        var prevDef = FrameState.CurrentActionDefinition;
        int prevJump = FrameState.PendingJumpFrameIndex;
        FrameState.CurrentActionFrame = syntheticFrame;
        FrameState.CurrentActionDefinition = entity.Definition;
        FrameState.PendingJumpFrameIndex = -1;
        try
        {
            actionFunc(entity);
            return FrameState.PendingJumpFrameIndex;
        }
        finally
        {
            FrameState.CurrentActionFrame = prevFrame;
            FrameState.CurrentActionDefinition = prevDef;
            FrameState.PendingJumpFrameIndex = prevJump;
        }
    }

    public static int InvokeWithArgs(Entity entity, string actionName, List<object> args)
    {
        if (!ActionFunctions.TryGetValue(actionName, out var actionFunc))
            return -1;

        var slot = AcquireSyntheticInvokeSlot(out bool pooled);
        try
        {
            return InvokeWithSyntheticSlot(entity, actionFunc, slot, args);
        }
        finally
        {
            if (pooled)
                s_syntheticInvokeDepth--;
        }
    }

    public static int InvokeWithZScriptArgs(Entity entity, ActionFunction actionFunc, ReadOnlySpan<ZScriptValue> args, ZScriptNameTable names)
    {
        var slot = AcquireSyntheticInvokeSlot(out bool pooled);
        var argList = slot.ArgList;
        argList.Clear();
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i];
                switch (a.Kind)
                {
                    case ZScriptRegKind.String:
                        argList.Add(a.StringVal ?? string.Empty);
                        break;
                    case ZScriptRegKind.Float:
                        argList.Add(BoxDoubleFast(a.FloatVal));
                        break;
                    case ZScriptRegKind.Int:
                        if (a.IntVal >= ZScriptNameTable.NameIdBase &&
                            names.TryGetName((int)a.IntVal, out string nameStr))
                            argList.Add(nameStr);
                        else
                            argList.Add(BoxIntFast((int)a.IntVal));
                        break;
                    case ZScriptRegKind.Ref:
                        if (a.RefVal is ZScriptClass zc)
                            argList.Add(zc.Name);
                        else
                            argList.Add(a.AsString());
                        break;
                    default:
                        argList.Add(s_boxedSmallInts[-SmallIntCacheMin]);
                        break;
                }
            }

            return InvokeWithSyntheticSlot(entity, actionFunc, slot, argList);
        }
        finally
        {
            argList.Clear();
            if (pooled)
                s_syntheticInvokeDepth--;
        }
    }

    private static Player? ResolveActionPlayer(Entity entity)
    {
        if (entity.PlayerObj != null)
            return entity.PlayerObj;
        return entity.World.GetPickupPlayer(entity, out var pickupPlayer) ? pickupPlayer : null;
    }

    internal static int CountActorInventory(Entity entity, string itemName)
    {
        if (string.IsNullOrEmpty(itemName))
            return 0;
        var player = ResolveActionPlayer(entity);
        if (player != null)
        {
            int count = player.Inventory.CheckInventory(itemName);
            if (count > 0)
                return count;
            return player.ScriptInventory != null && player.ScriptInventory.Count > 0
                ? ZScriptWorldRuntime.CountScriptInventory(player, itemName)
                : 0;
        }

        if (entity.ActorInventory != null && entity.ActorInventory.Count > 0)
        {
            int count = entity.GetActorInventoryCount(itemName);
            if (count > 0)
                return count;
        }

        return entity.ScriptInventory != null && entity.ScriptInventory.Count > 0
            ? ZScriptWorldRuntime.CountScriptInventory(entity, itemName)
            : 0;
    }

    internal static bool IsCustomInventoryConditionalAction(ActionFunction func) =>
        func == ZD_JumpIfInventory ||
        func == ZD_Jump ||
        func == ZD_JumpIf ||
        func == ZD_JumpIfInTargetInventory ||
        func == ZD_JumpIfNoAmmo ||
        func == ZD_JumpIfCloser ||
        func == ZD_JumpIfHealthLower ||
        func == ZD_JumpIfTargetInLOS ||
        func == ZD_JumpIfTargetInsideMeleeRange ||
        func == ZD_JumpIfTargetOutsideMeleeRange ||
        func == ZD_JumpIfMasterCloser ||
        func == ZD_JumpIfTracerCloser ||
        func == ZD_JumpIfArmorType ||
        func == ZD_JumpIfHigherOrLower ||
        func == ZD_JumpIfInTargetLOS;

    internal static bool IsMasterPointerAction(ActionFunction? func) =>
        func == ZD_JumpIfMasterCloser ||
        func == ZD_FaceMaster ||
        func == ZD_DamageMaster ||
        func == ZD_KillMaster ||
        func == ZD_RaiseMaster ||
        func == ZD_RemoveMaster;

    internal static bool IsMasterSleepSafeFrame(EntityFrame frame)
    {
        if (frame.ScriptAction != null || frame.ScriptActionMethod != null)
            return false;
        var func = frame.ActionFunction;
        if (func == null)
            return true;
        if (func != ZD_JumpIf &&
            func != ZD_JumpIfHealthLower &&
            func != ZD_JumpIfInventory &&
            func != ZD_JumpIfMasterCloser &&
            func != ZD_Warp &&
            func != ZD_FaceMaster)
            return false;

        var args = frame.Args;
        for (int i = 0; i < args.Count; i++)
        {
            string raw = args.GetString(i);
            if (string.IsNullOrEmpty(raw))
                continue;
            if (raw.Contains("random", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("acs_", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("callacs", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("gametic", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("leveltime", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (func == ZD_Warp)
        {
            if (args.Count == 0 || args.EvalInt(0, null, 0) != 4) // AAPTR_MASTER == 4
                return false;
        }
        return true;
    }

    private static bool GiveActorInventory(Entity entity, string itemName, int amount)
    {
        if (string.IsNullOrEmpty(itemName) || amount <= 0)
            return false;

        var player = ResolveActionPlayer(entity);
        var def = WorldStatic.EntityManager.DefinitionComposer.ResolveInventoryDefinition(itemName);
        if (player != null)
        {
            bool gave = false;
            if (def != null)
            {
                if (def.IsType("CustomInventory"))
                {
                    for (int i = 0; i < amount; i++)
                    {
                        if (WorldStatic.World.ExecuteCustomInventoryPickup(player, def))
                            gave = true;
                    }
                    return gave;
                }
                if (def.IsType(Inventory.WeaponClassName))
                {
                    gave = player.GiveWeapon(def, null, giveDefaultAmmo: true, autoSwitch: false, amount: amount);
                    if (!gave)
                        gave = player.GiveWeaponAmmo(def, null, autoSwitchWeapon: false);
                }
                else if (def.IsType(Inventory.HealthClassName) || def.IsType(Inventory.ArmorClassName) || Inventory.IsPowerup(def))
                {
                    for (int i = 0; i < amount; i++)
                    {
                        if (player.GiveItem(def, null, pickupFlash: false))
                            gave = true;
                    }
                }
                else
                {
                    gave = player.GiveItem(def, null, pickupFlash: false, amount: amount, allowWhenDead: true);
                }
            }

            bool gaveScript = WorldStatic.World.ZScriptRuntime?.GiveScriptInventory(player, itemName, amount, includeNativePlayerInventory: false) == true;
            if (def == null || def.ScriptClass != null)
                gave |= gaveScript;
            return gave;
        }

        if (def != null && def.IsType("CustomInventory"))
        {
            bool gave = false;
            for (int i = 0; i < amount; i++)
            {
                if (WorldStatic.World.ExecuteCustomInventoryPickup(entity, def))
                    gave = true;
            }
            return gave;
        }

        if (WorldStatic.World.ZScriptRuntime?.GiveScriptInventory(entity, itemName, amount, includeNativePlayerInventory: false) == true)
            return true;

        entity.GiveActorInventory(def, itemName, amount);
        if (entity.MasterChildHead != null)
            entity.WakeSleepingMasterChildren();
        return true;
    }

    private static void TakeActorInventory(Entity entity, string itemName, int amount)
    {
        if (string.IsNullOrEmpty(itemName))
            return;

        // In ZDoom, A_TakeInventory(item, 0) removes all of the item.
        int takeAmount = amount <= 0 ? int.MaxValue : amount;

        var player = ResolveActionPlayer(entity);
        var zrt = WorldStatic.World.ZScriptRuntime;
        if (zrt != null)
        {
            // Decrement ZScript inventory before native Player.Inventory.Remove so stacked weapon
            // ScriptInstances compare against the pre-decrement Weapon.Amount (e.g. throwing 1 of 2 PB_Axe copies).
            zrt.TakeScriptInventory(player ?? entity, itemName, takeAmount, includeNativePlayerInventory: true);
        }
        else if (player != null)
        {
            player.Inventory.Remove(itemName, takeAmount);
        }
        else
        {
            entity.TakeActorInventory(itemName, takeAmount);
        }

        var targetEnt = player ?? entity;
        if (targetEnt.MasterChildHead != null)
            targetEnt.WakeSleepingMasterChildren();
    }

    private static bool RequestStateJump(Entity entity, FrameArgs args, int stateArgIndex)
    {
        if ((uint)stateArgIndex >= (uint)args.Count)
            return false;

        var frame = GetActionFrame(entity);
        var def = GetActionDefinition(entity);

        object raw = args.Values[stateArgIndex];
        if (raw is int relOffset)
        {
            int target = frame.MasterFrameIndex + relOffset;
            if (target >= 0 && target < WorldStatic.Frames.Count)
            {
                FrameState.PendingJumpFrameIndex = target;
                return true;
            }
            return false;
        }

        string str = args.GetString(stateArgIndex).Trim();
        if (string.IsNullOrEmpty(str))
            return false;

        if (int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedOffset))
        {
            int target = frame.MasterFrameIndex + parsedOffset;
            if (target >= 0 && target < WorldStatic.Frames.Count)
            {
                FrameState.PendingJumpFrameIndex = target;
                return true;
            }
            return false;
        }

        return RequestStateJumpByLabel(def, str);
    }

    internal static bool TryResolveStaticJumpTarget(EntityFrame frame, EntityDefinition def, int stateArgIndex, out int targetIndex)
    {
        targetIndex = -1;
        var args = frame.Args;
        if ((uint)stateArgIndex >= (uint)args.Count)
            return false;

        object raw = args.Values[stateArgIndex];
        if (raw is int relOffset)
        {
            int target = frame.MasterFrameIndex + relOffset;
            if ((uint)target < (uint)WorldStatic.Frames.Count)
            {
                targetIndex = target;
                return true;
            }
            return false;
        }

        string str = args.GetString(stateArgIndex).Trim();
        if (string.IsNullOrEmpty(str))
            return false;

        if (int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedOffset))
        {
            int target = frame.MasterFrameIndex + parsedOffset;
            if ((uint)target < (uint)WorldStatic.Frames.Count)
            {
                targetIndex = target;
                return true;
            }
            return false;
        }

        return TryResolveStateLabelIndex(def, str, out targetIndex) && (uint)targetIndex < (uint)WorldStatic.Frames.Count;
    }

    private static bool TryResolveStateLabelIndex(EntityDefinition def, string label, out int idx)
    {
        if (label.Equals("Null", StringComparison.OrdinalIgnoreCase))
        {
            idx = Constants.NullFrameIndex;
            return true;
        }

        if (def.States.Labels.TryGetValue(label, out idx))
            return true;

        foreach (var kv in def.States.Labels)
        {
            if (kv.Key.Equals(label, StringComparison.OrdinalIgnoreCase))
            {
                idx = kv.Value;
                return true;
            }
        }

        idx = -1;
        return false;
    }

    private static bool RequestStateJumpByLabel(EntityDefinition def, string label)
    {
        if (TryResolveStateLabelIndex(def, label, out int idx))
        {
            FrameState.PendingJumpFrameIndex = idx;
            return true;
        }

        return false;
    }

    private static bool TryRequestWeaponActionState(Weapon weapon, string label)
    {
        if (!TryResolveStateLabelIndex(weapon.Definition, label, out int idx))
            return false;

        weapon.RequestActionState(idx);
        return true;
    }

    private const int LegacyChannelFlagMask = 256 | 512 | 1024 | 2048 | 4096 | 8192 | 16384;

    private static int NormalizeChannelId(int channel, bool stripFlags)
    {
        int id = stripFlags ? (channel & ~LegacyChannelFlagMask) : channel;
        return id < 0 ? 0 : id;
    }

    private static bool IsLoopFlags(int flags) => (flags & (256 | 4096)) != 0; // CHANF_LOOP (256) or ZDoom CHAN_LOOP (4096)
    private static bool IsOverlapFlags(int flags) => (flags & (512 | 8192)) != 0; // CHANF_OVERLAP (512) or ZDoom CHAN_OVERLAP (8192)
    private static bool IsNoStopFlags(int flags) => (flags & 16384) != 0; // CHAN_NOSTOP / CHANF_NOSTOP (16384)

    public static void PlaySoundByName(Entity entity, string sound, int channel = 0, float volume = 1.0f, Attenuation attenuation = Attenuation.Default,
        bool loop = false, float attenuationFactor = 1.0f, float pitch = 1.0f, bool noStop = false, bool overlap = false, bool stripChannelFlags = true)
    {
        if (string.IsNullOrEmpty(sound))
            return;
        bool shouldLoop = loop || (stripChannelFlags && IsLoopFlags(channel));
        bool shouldOverlap = overlap || (stripChannelFlags && IsOverlapFlags(channel));
        bool shouldNoStop = noStop || (stripChannelFlags && IsNoStopFlags(channel));
        int channelId = NormalizeChannelId(channel, stripChannelFlags);
        var chan = SoundParams.ChannelForId(channelId);
        float clampedVol = Math.Clamp(volume, 0f, 1f);
        if (!shouldLoop && clampedVol <= 0f)
            return;

        if (shouldNoStop && WorldStatic.SoundManager.IsSourcePlayingSound(entity, channelId))
            return;

        if (shouldLoop && WorldStatic.SoundManager.IsSourcePlayingSound(entity, channelId, sound))
        {
            float infoVol = WorldStatic.World.ArchiveCollection.Definitions.SoundInfo.GetSound(sound, out var si) && si != null ? si.Volume : 1.0f;
            WorldStatic.SoundManager.SetSoundVolumeBySource(entity, channelId, Math.Clamp(clampedVol * infoVol, 0f, 1f));
            if (Math.Abs(pitch - 1.0f) > 0.001f)
                WorldStatic.SoundManager.SetSoundPitchBySource(entity, channelId, pitch);
            return;
        }

        var soundParams = new SoundParams(entity, loop: shouldLoop, attenuation: attenuation, volume: clampedVol,
            channel: chan, attenuationFactor: attenuationFactor > 0f ? attenuationFactor : 1f, overlap: shouldOverlap, channelId: channelId);
        var created = WorldStatic.SoundManager.CreateSoundOn(entity, sound, soundParams);
        if (created != null && Math.Abs(pitch - 1.0f) > 0.001f)
        {
            float clampedPitch = Math.Clamp(pitch, 0.05f, 8.0f);
            created.Pitch = clampedPitch;
            created.SetPitch(clampedPitch);
        }
    }

    private static EntityDefinition? ResolveOptionalPuff(string puffName)
    {
        if (string.IsNullOrEmpty(puffName))
            return null;
        return WorldStatic.EntityManager.DefinitionComposer.GetByName(puffName);
    }

    private static Vec3F? ParseRailColor(string colorStr)
    {
        if (string.IsNullOrWhiteSpace(colorStr))
            return null;
        string s = colorStr.Trim().Trim('#');
        if (s.Equals("none", StringComparison.OrdinalIgnoreCase) || s == "0")
            return null;
        return s.ToUpperInvariant() switch
        {
            "RED" => (1f, 0.15f, 0.15f),
            "GREEN" => (0.15f, 1f, 0.15f),
            "BLUE" => (0.2f, 0.4f, 1f),
            "WHITE" => (1f, 1f, 1f),
            "YELLOW" => (1f, 1f, 0.15f),
            "ORANGE" => (1f, 0.55f, 0.1f),
            "CYAN" => (0.15f, 1f, 1f),
            "PURPLE" or "MAGENTA" => (0.85f, 0.2f, 1f),
            "GOLD" => (1f, 0.84f, 0f),
            "BLACK" => (0.05f, 0.05f, 0.05f),
            _ => ParseHexRailColor(s)
        };
    }

    private static Vec3F? ParseHexRailColor(string s)
    {
        string compact = s.Replace(" ", string.Empty);
        if (compact.Length == 6 && uint.TryParse(compact, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            return (((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f);
        return null;
    }

    // --- Inventory & ACS ---

    private static Entity? ResolveDecoratePointer(Entity entity, int selector)
    {
        if (selector == 0)
            return entity;
        if ((selector & 1) != 0) // AAPTR_NULL
            return null;
        if ((selector & 2) != 0) // AAPTR_TARGET
            return entity.Target() ?? entity.Owner();
        if ((selector & 4) != 0) // AAPTR_MASTER
            return entity.Master();
        if ((selector & 8) != 0) // AAPTR_TRACER
            return entity.Tracer();
        if ((selector & (16 | 32768)) != 0) // AAPTR_PLAYER_GETTARGET | AAPTR_GETLINETARGET
        {
            var lt = entity.PlayerObj?.CrosshairTarget.Get();
            return lt != null && !lt.IsDisposed && !lt.IsDead() ? lt : null;
        }
        if ((selector & 16384) != 0) // AAPTR_FRIENDPLAYER
            return entity.Flags.Friendly() ? WorldStatic.World.Player : null;
        if ((selector & 64) != 0) // AAPTR_PLAYER1
            return WorldStatic.EntityManager.GetRealPlayer(0) ?? WorldStatic.World.Player;
        return entity;
    }

    private static void ZD_GiveInventory(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;

        string itemName = args.GetString(0);
        int amount = args.Count > 1 ? args.EvalInt(1, entity, 1) : 1;
        if (amount <= 0)
            amount = 1;

        Entity? recipient = args.Count > 2 ? ResolveDecoratePointer(entity, args.EvalInt(2, entity, 0)) : entity;
        if (recipient == null || recipient.IsDisposed)
            return;

        FrameState.LastCustomInventoryActionResult = GiveActorInventory(recipient, itemName, amount);
    }

    private static void ZD_TakeInventory(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;

        string itemName = args.GetString(0);
        int amount = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        // Official ZDoom signature: A_TakeInventory(item, amount=0, flags=0, ptr=AAPTR_DEFAULT)
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        int ptr = args.Count > 3 ? args.EvalInt(3, entity, 0) : 0;
        Entity? recipient = ptr != 0 ? ResolveDecoratePointer(entity, ptr) : entity;
        if (recipient == null || recipient.IsDisposed)
            return;

        // TIF_NOTAKEINFINITE (1): do not take ammo when recipient has infinite ammo
        if ((flags & 1) != 0 && recipient.PlayerObj is { } p && p.HasInfiniteAmmo())
        {
            var itemDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(itemName);
            if (itemDef != null && itemDef.IsType("Ammo"))
                return;
        }

        TakeActorInventory(recipient, itemName, amount);
    }

    private static void ZD_GiveToTarget(Entity entity)
    {
        var target = entity.Target();
        var args = GetActionArgs(entity);
        if (target == null || args.Count == 0)
            return;

        string itemName = args.GetString(0);
        int amount = args.Count > 1 ? args.EvalInt(1, entity, 1) : 1;
        GiveActorInventory(target, itemName, amount);
    }

    private static void ZD_TakeFromTarget(Entity entity)
    {
        var target = entity.Target();
        var args = GetActionArgs(entity);
        if (target == null || args.Count == 0)
            return;

        string itemName = args.GetString(0);
        int amount = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        TakeActorInventory(target, itemName, amount);
    }

    private static void ZD_AcsNamedExecute(Entity entity, bool always)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;

        string scriptName = args.GetString(0);
        if (string.IsNullOrEmpty(scriptName))
            return;

        uint mapNum = (uint)Math.Max(0, args.Count > 1 ? args.EvalInt(1, entity, 0) : 0);
        if (mapNum == 0)
            mapNum = (uint)WorldStatic.World.MapInfo.LevelNumber;

        uint[] scriptArgs = new uint[Math.Max(0, args.Count - 2)];
        for (int i = 0; i < scriptArgs.Length; i++)
            scriptArgs[i] = unchecked((uint)args.EvalInt(i + 2, entity, 0));

        var threadInfo = ACS.WorldExecutor.CreateThreadInfoData(entity, null, true);
        if (always)
            WorldStatic.World.AcsExecutor.ScriptStartForced(scriptName, 0, mapNum, scriptArgs, threadInfo);
        else
            WorldStatic.World.AcsExecutor.ScriptStart(scriptName, 0, mapNum, scriptArgs, threadInfo);
    }

    private static void ZD_AcsExecute(Entity entity, bool always)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;

        uint scriptNum = unchecked((uint)args.EvalInt(0, entity, 0));
        uint mapNum = (uint)Math.Max(0, args.Count > 1 ? args.EvalInt(1, entity, 0) : 0);
        if (mapNum == 0)
            mapNum = (uint)WorldStatic.World.MapInfo.LevelNumber;

        uint[] scriptArgs = new uint[Math.Max(0, args.Count - 2)];
        for (int i = 0; i < scriptArgs.Length; i++)
            scriptArgs[i] = unchecked((uint)args.EvalInt(i + 2, entity, 0));

        var threadInfo = ACS.WorldExecutor.CreateThreadInfoData(entity, null, true);
        if (always)
            WorldStatic.World.AcsExecutor.ScriptStartForced(scriptNum, 0, mapNum, scriptArgs, threadInfo);
        else
            WorldStatic.World.AcsExecutor.ScriptStart(scriptNum, 0, mapNum, scriptArgs, threadInfo);
    }

    // --- Player Weapon Combat ---

    private static void ConsumeWeaponAmmoIfRequested(Player player, bool useAmmo)
    {
        if (!useAmmo || player.Weapon == null)
            return;
        var props = player.Weapon.Definition.Properties.Weapons;
        if (player.Weapon.IsAltFire)
        {
            if (props.AmmoUse2 > 0 && !string.IsNullOrEmpty(props.AmmoType2))
                player.DecreaseAltAmmo(props.AmmoUse2);
            return;
        }
        int ammoUse = props.AmmoUse;
        if (ammoUse > 0)
            player.DecreaseAmmo(ammoUse);
    }

    private static void ZD_FireBullets(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;

        var args = GetActionArgs(entity);
        double spreadHorz = args.Count > 0 ? Math.Abs(args.EvalDouble(0, entity, 0.0)) : 0.0;
        double spreadVert = args.Count > 1 ? Math.Abs(args.EvalDouble(1, entity, 0.0)) : 0.0;
        int rawBullets = args.Count > 2 ? args.EvalInt(2, entity, 1) : 1;
        string puffName = args.Count > 4 ? args.GetString(4) : string.Empty;
        int flags = args.Count > 5 ? args.EvalInt(5, entity, 1) : 1; // Default FBF_USEAMMO (1)
        double range = args.Count > 6 && args.EvalDouble(6, entity, 0.0) > 0
            ? args.EvalDouble(6, entity, Constants.ZDoomPlayerShootDistance)
            : Constants.ZDoomPlayerShootDistance;

        bool useAmmo = (flags & 1) != 0;          // FBF_USEAMMO
        bool noRandom = (flags & 2) != 0;         // FBF_NORANDOM
        bool explicitAngle = (flags & 4) != 0;    // FBF_EXPLICITANGLE
        bool noPitch = (flags & 8) != 0;          // FBF_NOPITCH
        bool noFlash = (flags & 16) != 0;         // FBF_NOFLASH
        bool noRandomPuffZ = (flags & 32) != 0;   // FBF_NORANDOMPUFFZ

        if (useAmmo && !player.CheckAmmo(player.Weapon?.IsAltFire == true))
            return;
        ConsumeWeaponAmmoIfRequested(player, useAmmo);
        if (!noFlash && player.Weapon != null && player.Weapon.Definition.States.Labels.ContainsKey(Constants.FrameStates.Flash) &&
            player.Weapon.FlashState.Frame.IsNullFrame)
        {
            player.Weapon.SetFlashState();
        }

        var customPuff = ResolveOptionalPuff(puffName);

        double basePitch = player.PitchRadians;
        double baseAngle = player.AngleRadians;
        if (!noPitch && WorldStatic.World.Config.Game.AutoAim &&
            WorldStatic.World.GetAutoAimEntity(player, player.HitscanAttackPos, baseAngle, range, out double autoAimPitch, out _))
        {
            basePitch = autoAimPitch;
        }

        // Negative numbullets means 1 bullet that is always accurate on first shot (no refire)
        bool accurateFirstShot = rawBullets < 0 || (rawBullets == 1 && !player.Refire && !explicitAngle);
        int numBullets = rawBullets == 0 ? 1 : Math.Abs(rawBullets);

        for (int i = 0; i < numBullets; i++)
        {
            int baseDmg = args.Count > 3 ? args.EvalInt(3, entity, 5) : 5;
            int dmg = baseDmg <= 0 ? 0 : (noRandom ? baseDmg : baseDmg * ((WorldStatic.Random.NextByte() % 3) + 1));

            double ang = baseAngle;
            double pitch = basePitch;
            if (!accurateFirstShot || player.Refire || numBullets > 1)
            {
                if (explicitAngle)
                {
                    ang += args.EvalDouble(0, entity, 0.0) * DegToRad;
                    pitch -= args.EvalDouble(1, entity, 0.0) * DegToRad;
                }
                else
                {
                    if (spreadHorz > 0)
                        ang += (WorldStatic.Random.NextDiff() / 255.0) * spreadHorz * DegToRad;
                    if (spreadVert > 0)
                        pitch += (WorldStatic.Random.NextDiff() / 255.0) * spreadVert * DegToRad;
                }
            }

            WorldStatic.World.FireHitscan(player, ang, pitch, range, dmg, customPuff: customPuff, noRandomPuffZ: noRandomPuffZ);
        }
    }

    private static void ZD_CustomPunch(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;

        var args = GetActionArgs(entity);
        int baseDmg = args.Count > 0 ? args.EvalInt(0, entity, 2) : 2;
        bool noRandom = args.Count > 1 && args.EvalBool(1, entity, false);
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 1) : 1; // CPF_USEAMMO default
        string puffName = args.Count > 3 ? args.GetString(3) : string.Empty;
        double range = args.Count > 4 && args.EvalDouble(4, entity, 0.0) > 0
            ? args.EvalDouble(4, entity, Constants.EntityMeleeDistance)
            : Constants.EntityMeleeDistance;
        double lifesteal = args.Count > 5 ? args.EvalDouble(5, entity, 0.0) : 0.0;
        int lifestealMax = args.Count > 6 ? args.EvalInt(6, entity, 0) : 0;
        string armorBonusType = args.Count > 7 ? args.GetString(7) : string.Empty;
        string meleeSound = args.Count > 8 ? args.GetString(8) : string.Empty;
        string missSound = args.Count > 9 ? args.GetString(9) : string.Empty;

        int dmg = noRandom ? baseDmg : baseDmg * ((WorldStatic.Random.NextByte() % 8) + 1);
        if (dmg <= 0)
            dmg = 1;

        bool pullIn = (flags & 4) != 0;         // CPF_PULLIN
        bool noRandomPuffZ = (flags & 8) != 0;  // CPF_NORANDOMPUFFZ
        bool noTurn = (flags & 16) != 0;        // CPF_NOTURN
        bool stealArmor = (flags & 32) != 0;    // CPF_STEALARMOR

        var customPuff = ResolveOptionalPuff(puffName);
        double pitch = player.PitchRadians;
        if (WorldStatic.World.GetAutoAimEntity(player, player.HitscanAttackPos, player.AngleRadians, range, out double autoAimPitch, out _))
            pitch = autoAimPitch;

        var hit = WorldStatic.World.FireHitscan(player, player.AngleRadians, pitch, range, dmg, customPuff: customPuff, noRandomPuffZ: noRandomPuffZ);
        if (hit != null)
        {
            if ((flags & 1) != 0)
                ConsumeWeaponAmmoIfRequested(player, true);
            if (!noTurn)
                player.AngleRadians = player.Position.Angle(hit.Position);
            if (pullIn)
                player.Flags.SetJustAttacked();
            if (lifesteal > 0 && dmg > 0)
            {
                int heal = Math.Max(1, (int)(dmg * lifesteal));
                if (stealArmor)
                {
                    if (!string.IsNullOrEmpty(armorBonusType))
                        GiveActorInventory(player, armorBonusType, heal);
                    else
                        player.Armor = Math.Min(lifestealMax > 0 ? lifestealMax : 200, player.Armor + heal);
                }
                else
                {
                    int maxHp = lifestealMax > 0 ? lifestealMax : player.GetEffectiveMaxHealth();
                    if (player.Health < maxHp)
                        player.Health = Math.Min(maxHp, player.Health + heal);
                }
            }
            if (!string.IsNullOrEmpty(meleeSound))
                PlaySoundByName(player, meleeSound, channel: 1);
        }
        else if (!string.IsNullOrEmpty(missSound))
        {
            PlaySoundByName(player, missSound, channel: 1);
        }
    }

    private static void ZD_FireCustomMissile(Entity entity) =>
        FireCustomMissileFromArgs(entity, legacyPitchSign: true);

    private static void ZD_FireProjectile(Entity entity) =>
        FireCustomMissileFromArgs(entity, legacyPitchSign: false);

    private static void FireCustomMissileFromArgs(Entity entity, bool legacyPitchSign)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;

        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;

        string missileType = args.GetString(0);
        double angleDeg = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        bool useAmmo = args.Count <= 2 || args.EvalBool(2, entity, true);
        double spawnOfsXy = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        double spawnHeight = args.Count > 4 ? args.EvalDouble(4, entity, 0.0) : 0.0;
        int flags = args.Count > 5 ? args.EvalInt(5, entity, 0) : 0;
        double pitchDeg = args.Count > 6 ? args.EvalDouble(6, entity, 0.0) : 0.0;

        FirePlayerProjectile(player, missileType, angleDeg, useAmmo, spawnOfsXy, spawnHeight, flags, pitchDeg, legacyPitchSign, out _);
    }

    public static Entity? FirePlayerProjectile(
        Player player,
        string missileType,
        double angleDeg,
        bool useAmmo,
        double spawnOfsXy,
        double spawnHeight,
        int flags,
        double pitchDeg,
        bool legacyPitchSign,
        out Entity? autoAimEntity)
    {
        autoAimEntity = null;
        if (string.IsNullOrEmpty(missileType))
            return null;

        var projDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(missileType);
        if (projDef == null)
            return null;

        if (useAmmo && !player.CheckAmmo(player.Weapon?.IsAltFire == true))
            return null;
        ConsumeWeaponAmmoIfRequested(player, useAmmo);

        bool aimAtAngle = (flags & 1) != 0;   // FPF_AIMATANGLE
        bool autoAim = (flags & 4) == 0 && WorldStatic.World.Config.Game.AutoAim; // FPF_NOAUTOAIM = 4
        double baseAngle = aimAtAngle ? player.AngleRadians + angleDeg * DegToRad : player.AngleRadians;
        double addAngle = aimAtAngle ? 0.0 : angleDeg * DegToRad;
        // Legacy DECORATE A_FireCustomMissile uses +pitch = up; modern ZDoom A_FireProjectile uses +pitch = down.
        double addPitchRad = (legacyPitchSign ? pitchDeg : -pitchDeg) * DegToRad;
        var proj = WorldStatic.World.FireProjectile(
            player,
            baseAngle,
            player.PitchRadians,
            Constants.EntityShootDistance,
            autoAim,
            projDef,
            out autoAimEntity,
            addAngle: addAngle,
            addPitch: addPitchRad,
            zOffset: spawnHeight);
        if (proj != null && !proj.IsDisposed)
        {
            if ((flags & 2) != 0) // FPF_TRANSFERTRANSLATION
            {
                proj.Properties.ColormapIndex = player.Properties.ColormapIndex;
                proj.ScriptTranslation = player.ScriptTranslation;
            }
            if (spawnOfsXy != 0.0)
            {
                double rightAngle = player.AngleRadians - MathHelper.HalfPi;
                proj.Position.X += Math.Cos(rightAngle) * spawnOfsXy;
                proj.Position.Y += Math.Sin(rightAngle) * spawnOfsXy;
                proj.PrevPosition = proj.Position;
            }
        }
        return proj;
    }

    private static void ZD_RailAttack(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;

        var args = GetActionArgs(entity);
        int dmg = args.Count > 0 ? args.EvalInt(0, entity, 50) : 50;
        double spawnOfsXy = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        bool useAmmo = args.Count <= 2 || args.EvalBool(2, entity, true);
        string color1 = args.Count > 3 ? args.GetString(3) : string.Empty;
        string color2 = args.Count > 4 ? args.GetString(4) : string.Empty;
        int flags = args.Count > 5 ? args.EvalInt(5, entity, 0) : 0;
        double maxDiff = args.Count > 6 ? args.EvalDouble(6, entity, 0.0) : 0.0;
        string puffName = args.Count > 7 ? args.GetString(7) : string.Empty;
        double spreadHorz = args.Count > 8 ? args.EvalDouble(8, entity, 0.0) : 0.0;
        double spreadVert = args.Count > 9 ? args.EvalDouble(9, entity, 0.0) : 0.0;
        double range = args.Count > 10 && args.EvalDouble(10, entity, 0.0) > 0
            ? args.EvalDouble(10, entity, Constants.ZDoomPlayerShootDistance)
            : Constants.ZDoomPlayerShootDistance;
        int duration = args.Count > 11 ? args.EvalInt(11, entity, 0) : 0;
        double sparsity = args.Count > 12 ? args.EvalDouble(12, entity, 1.0) : 1.0;
        string spawnClass = args.Count > 14 ? args.GetString(14) : string.Empty;
        double spawnOfsZ = args.Count > 15 ? args.EvalDouble(15, entity, 0.0) : 0.0;

        bool silent = (flags & 1) != 0;          // RGF_SILENT
        bool noPiercing = (flags & 2) != 0;      // RGF_NOPIERCING
        bool explicitAngle = (flags & 4) != 0;   // RGF_EXPLICITANGLE
        bool fullbright = (flags & 8) != 0;      // RGF_FULLBRIGHT
        bool centerZ = (flags & 16) != 0;        // RGF_CENTERZ
        bool noRandomPuffZ = (flags & 32) != 0;  // RGF_NORANDOMPUFFZ

        if (useAmmo && !player.CheckAmmo(player.Weapon?.IsAltFire == true))
            return;
        ConsumeWeaponAmmoIfRequested(player, useAmmo);
        if (!silent)
            PlaySoundByName(player, "weapons/railgf", channel: 1);

        double pitch = player.PitchRadians;
        if (WorldStatic.World.Config.Game.AutoAim &&
            WorldStatic.World.GetAutoAimEntity(player, player.HitscanAttackPos, player.AngleRadians, range, out double autoAimPitch, out _))
            pitch = autoAimPitch;

        double ang = explicitAngle
            ? player.AngleRadians + spreadHorz * DegToRad
            : player.AngleRadians + (WorldStatic.Random.NextDiff() / 255.0) * spreadHorz * DegToRad;
        pitch = explicitAngle
            ? pitch - spreadVert * DegToRad
            : pitch + (WorldStatic.Random.NextDiff() / 255.0) * spreadVert * DegToRad;

        // Match GZDoom P_RailAttack: shootz = Center() - FloatSpeed + offset_z (+ AttackOffset if !RGF_CENTERZ).
        double floatSpeed = player.Properties.FloatSpeed > 0 ? player.Properties.FloatSpeed : 4.0;
        double effectiveOfsZ = spawnOfsZ - floatSpeed - (centerZ ? (player.HitscanAttackPos.Z - player.CenterPoint.Z) : 0.0);

        var railColor = ParseRailColor(color2) ?? ParseRailColor(color1);
        bool hasSpawnClass = !string.IsNullOrEmpty(spawnClass) && !spawnClass.Equals("none", StringComparison.OrdinalIgnoreCase);
        var opts = HitScanOptions.DrawRail | (noPiercing ? HitScanOptions.Default : HitScanOptions.PassThroughEntities);
        var customPuff = ResolveOptionalPuff(puffName);
        WorldStatic.World.FireHitscan(player, ang, pitch, range, Math.Max(0, dmg), opts,
            customPuff: customPuff, noRandomPuffZ: noRandomPuffZ, railColor: railColor,
            spawnOffsetXY: spawnOfsXy, spawnOffsetZ: effectiveOfsZ,
            railDuration: duration, railSpawnClass: hasSpawnClass ? spawnClass : null,
            railSparsity: sparsity, railMaxDiff: maxDiff, railFullbright: fullbright,
            suppressDefaultRailColor: !railColor.HasValue);
    }

    private static void ZD_AlertMonsters(Entity entity)
    {
        WorldStatic.World.NoiseAlert(entity, entity);
    }

    private static void ZD_SelectWeapon(Entity entity)
    {
        var player = ResolveActionPlayer(entity);
        if (player == null)
            return;
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;

        int flags = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        var weapon = player.Inventory.Weapons.GetWeapon(args.GetString(0));
        if (weapon != null)
            player.ChangeWeapon(weapon);
        else if ((flags & 1) != 0) // SWF_SELECTPRIORITY: fallback to highest-priority usable weapon
            player.TrySwitchWeapon();
    }

    private static void ZD_ZoomFactor(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;
        var args = GetActionArgs(entity);
        double zoom = args.Count > 0 ? args.EvalDouble(0, entity, 1.0) : 1.0;
        player.ScriptZoomFactor = Math.Clamp(zoom, 0.1, 50.0);
    }

    private static void ZD_WeaponOffset(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;
        var args = GetActionArgs(entity);
        double wx = args.Count > 0 ? args.EvalDouble(0, entity, 0.0) : 0.0;
        double wy = args.Count > 1 ? args.EvalDouble(1, entity, 32.0) : 32.0;
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        bool keepX = (flags & 1) != 0;
        bool keepY = (flags & 2) != 0;
        bool add = (flags & 4) != 0;
        bool interp = (flags & 8) != 0;

        if (!keepX) player.WeaponOffset.X = add ? player.WeaponOffset.X + wx : wx;
        if (!keepY) player.WeaponOffset.Y = add ? player.WeaponOffset.Y + wy : wy;
        if (!interp) player.PrevWeaponOffset = player.WeaponOffset;
    }

    private static void ZD_Recoil(Entity entity)
    {
        var args = GetActionArgs(entity);
        double force = args.Count > 0 ? args.EvalDouble(0, entity, 0.0) : 0.0;
        if (force == 0.0)
            return;
        double backAngle = entity.AngleRadians + Math.PI;
        entity.Velocity.X += Math.Cos(backAngle) * force;
        entity.Velocity.Y += Math.Sin(backAngle) * force;
    }

    // --- Monster Combat & AI ---

    private static void ZD_CustomBulletAttack(Entity entity)
    {
        var args = GetActionArgs(entity);
        double spreadHorz = args.Count > 0 ? Math.Abs(args.EvalDouble(0, entity, 0.0)) : 22.5;
        double spreadVert = args.Count > 1 ? Math.Abs(args.EvalDouble(1, entity, 0.0)) : 0.0;
        int numBullets = args.Count > 2 ? Math.Max(1, args.EvalInt(2, entity, 1)) : 1;
        string puffName = args.Count > 4 ? args.GetString(4) : string.Empty;
        double range = args.Count > 5 && args.EvalDouble(5, entity, 0.0) > 0
            ? args.EvalDouble(5, entity, Constants.EntityShootDistance)
            : Constants.EntityShootDistance;
        int flags = args.Count > 6 ? args.EvalInt(6, entity, 0) : 0;

        bool aimFacing = (flags & 1) != 0;       // CBAF_AIMFACING
        bool noRandom = (flags & 2) != 0;        // CBAF_NORANDOM
        bool explicitAngle = (flags & 4) != 0;   // CBAF_EXPLICITANGLE
        bool noPitch = (flags & 8) != 0;         // CBAF_NOPITCH
        bool noRandomPuffZ = (flags & 16) != 0;  // CBAF_NORANDOMPUFFZ

        if (!aimFacing)
            A_FaceTarget(entity);

        var customPuff = ResolveOptionalPuff(puffName);
        var target = entity.Target();
        double basePitch = 0.0;
        if (!noPitch)
        {
            if (target != null)
                basePitch = entity.PitchTo(target);
            else
                WorldStatic.World.GetAutoAimEntity(entity, entity.HitscanAttackPos, entity.AngleRadians, range, out basePitch, out _);
        }

        for (int i = 0; i < numBullets; i++)
        {
            int baseDmg = args.Count > 3 ? args.EvalInt(3, entity, 3) : 3;
            int dmg = noRandom ? baseDmg : baseDmg * ((WorldStatic.Random.NextByte() % 5) + 1);
            if (dmg <= 0)
                dmg = 1;

            double ang = explicitAngle
                ? entity.AngleRadians + args.EvalDouble(0, entity, 0.0) * DegToRad
                : entity.AngleRadians + (WorldStatic.Random.NextDiff() / 255.0) * spreadHorz * DegToRad;
            double pitch = explicitAngle
                ? basePitch - args.EvalDouble(1, entity, 0.0) * DegToRad
                : basePitch + (WorldStatic.Random.NextDiff() / 255.0) * spreadVert * DegToRad;
            WorldStatic.World.FireHitscan(entity, ang, pitch, range, dmg, customPuff: customPuff, noRandomPuffZ: noRandomPuffZ);
        }
    }

    private const int CmfBadPitch = 256;

    private static void ZD_CustomMissile(Entity entity)
    {
        // Match GZDoom's DECORATE A_CustomMissile wrapper, which always sets CMF_BADPITCH (256)
        // so legacy positive pitch aims upward and negative pitch aims downward.
        InvokeCustomMissileAction(entity, CmfBadPitch);
    }

    private static void ZD_SpawnProjectile(Entity entity)
    {
        InvokeCustomMissileAction(entity, 0);
    }

    private static void InvokeCustomMissileAction(Entity entity, int extraFlags)
    {
        var args = GetActionArgs(entity);
        EntityDefinition? projDef = args.Count > 0
            ? args.GetCachedEntityDefinition(0, WorldStatic.EntityManager.DefinitionComposer)
            : (!string.IsNullOrEmpty(entity.Definition.Properties.MissileType)
                ? WorldStatic.EntityManager.DefinitionComposer.GetByName(entity.Definition.Properties.MissileType)
                : null);
        if (projDef == null)
            return;

        double defaultMissileHeight = entity.Definition.Properties.MissileHeight > 0 ? entity.Definition.Properties.MissileHeight : 32.0;
        double spawnHeight = args.Count > 1 ? args.EvalDouble(1, entity, defaultMissileHeight) : defaultMissileHeight;
        double spawnOfsXy = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) : 0.0;
        double angleDeg = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        int flags = (args.Count > 4 ? args.EvalInt(4, entity, 0) : 0) | extraFlags;
        double pitchDeg = args.Count > 5 ? args.EvalDouble(5, entity, 0.0) : 0.0;

        SpawnCustomMissile(entity, projDef, spawnHeight, spawnOfsXy, angleDeg, flags, pitchDeg);
    }

    public static Entity? SpawnCustomMissile(
        Entity entity,
        string missileType,
        double spawnHeight,
        double spawnOfsXy,
        double angleDeg,
        int flags,
        double pitchDeg)
    {
        if (entity == null || entity.IsDisposed || entity.Definition == null || string.IsNullOrEmpty(missileType))
            return null;

        var projDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(missileType);
        if (projDef == null)
            return null;

        return SpawnCustomMissile(entity, projDef, spawnHeight, spawnOfsXy, angleDeg, flags, pitchDeg);
    }

    private static Entity? SpawnCustomMissile(
        Entity entity,
        EntityDefinition projDef,
        double spawnHeight,
        double spawnOfsXy,
        double angleDeg,
        int flags,
        double pitchDeg)
    {
        if (entity == null || entity.IsDisposed || entity.Definition == null)
            return null;

        double defaultMissileHeight = entity.Definition.Properties.MissileHeight > 0 ? entity.Definition.Properties.MissileHeight : 32.0;

        bool aimOffset = (flags & 1) != 0;       // CMF_AIMOFFSET (parallel to standard center aim)
        bool aimDirection = (flags & 2) != 0;    // CMF_AIMDIRECTION
        bool trackOwner = (flags & 4) != 0;      // CMF_TRACKOWNER
        bool checkTargetDead = (flags & 8) != 0; // CMF_CHECKTARGETDEAD
        bool absPitch = (flags & 16) != 0;       // CMF_ABSOLUTEPITCH
        bool offsetPitch = (flags & 32) != 0;    // CMF_OFFSETPITCH
        bool savePitch = (flags & 64) != 0;      // CMF_SAVEPITCH
        bool absoluteAngle = (flags & 128) != 0; // CMF_ABSOLUTEANGLE
        bool badPitch = (flags & CmfBadPitch) != 0; // CMF_BADPITCH (legacy A_CustomMissile: +pitch aims up)

        var target = entity.Target();
        if (target == null && !aimDirection)
            return null;
        if (checkTargetDead && (target == null || target.IsDead()))
            return null;

        if (!aimDirection && !absoluteAngle && target != null)
            FaceTarget(entity);

        // Positive spawnofs_xy shifts to the shooter's right (angle - 90 deg), negative to the left.
        double rightAngle = entity.AngleRadians - MathHelper.HalfPi;
        Vec3D spawnPos = new(
            entity.Position.X + Math.Cos(rightAngle) * spawnOfsXy,
            entity.Position.Y + Math.Sin(rightAngle) * spawnOfsXy,
            entity.Position.Z + spawnHeight);

        double ang;
        if (absoluteAngle)
        {
            ang = angleDeg * DegToRad;
        }
        else if (aimDirection || target == null || aimOffset)
        {
            // CMF_AIMOFFSET aims parallel to a shot fired from the shooter's center (does not converge inward).
            ang = entity.AngleRadians + angleDeg * DegToRad;
        }
        else
        {
            // Default GZDoom A_CustomMissile / A_SpawnProjectile (flags == 0): converge horizontally from spawnPos onto target.
            double shadowSpread = target.Flags.Shadow()
                ? MathHelper.GetNormalAngle(entity.AngleRadians - entity.Position.Angle(target.Position))
                : 0.0;
            ang = spawnPos.Angle(target.Position) + shadowSpread + angleDeg * DegToRad;
        }

        double projHalfHeight = projDef.Properties.Height * 0.5;
        // Helion FireProjectile pitch uses +rad = upward, -rad = downward.
        // GZDoom A_SpawnProjectile uses +deg = downward unless CMF_BADPITCH (set by A_CustomMissile) is active.
        double pitchArgRad = (badPitch ? pitchDeg : -pitchDeg) * DegToRad;
        double pitch;
        if (absPitch || aimDirection)
        {
            pitch = pitchArgRad;
        }
        else if (target != null)
        {
            double targetAimZ = target.Position.Z + target.Height * 0.5;
            if (aimOffset)
            {
                // Parallel vertical aim computed from standard center missile height.
                double refDist = Math.Max(1.0, entity.Position.XY.Distance(target.Position.XY));
                pitch = Math.Atan2(targetAimZ - (entity.Position.Z + defaultMissileHeight + projHalfHeight), refDist);
            }
            else
            {
                // Default GZDoom behavior: aim vertically from the actual offset spawn position onto target center.
                double dist2D = Math.Max(1.0, spawnPos.XY.Distance(target.Position.XY));
                pitch = Math.Atan2(targetAimZ - (spawnPos.Z + projHalfHeight), dist2D);
            }

            if (offsetPitch)
                pitch += pitchArgRad;
        }
        else
        {
            pitch = offsetPitch ? pitchArgRad : 0.0;
        }

        var proj = WorldStatic.World.FireProjectile(entity, ang, pitch, 0.0, false, projDef, out _, spawnPosOverride: spawnPos);
        if (proj == null || proj.IsDisposed || proj.Definition == null)
            return null;

        if (savePitch)
            proj.PitchRadians = pitch;
        if (trackOwner && !entity.IsDisposed && entity.Owner() != null)
        {
            proj.SetOwner(entity.Owner());
            proj.SetTarget(entity.Owner());
        }
        if ((projDef.ZDoomFlags & ZDoomEntityFlags.SeekerMissile) != 0 && target != null && !target.IsDisposed)
            proj.SetTracer(target);
        if (!entity.IsDisposed)
            proj.SetFriendlyFlag(entity.Flags.Friendly());
        return proj;
    }

    public static void ExecuteCustomMeleeAttack(Entity entity, int damage, string? meleeSound, string? missSound, string? damageType, bool bleed = true)
    {
        var target = entity.Target();
        if (target == null || target.IsDisposed)
            return;

        A_FaceTarget(entity);

        if (damageType != null && (string.IsNullOrWhiteSpace(damageType) || damageType.Equals("none", StringComparison.OrdinalIgnoreCase)))
            damageType = null;

        if (entity.InMeleeRange(target))
        {
            if (!string.IsNullOrEmpty(meleeSound))
                PlaySoundByName(entity, meleeSound);
            if (damage > 0)
            {
                bool dealt = WorldStatic.World.DamageEntity(target, entity, damage, DamageType.AlwaysApply, Thrust.Horizontal, customDamageType: damageType);
                if (dealt && bleed && !target.IsDisposed && !target.Flags.NoBlood() && WorldStatic.World is WorldBase wb)
                {
                    Vec3D hitPos = target.CenterPoint;
                    wb.CreateBloodOrPulletPuff(target, hitPos, entity.AngleRadians, 0, damage, true, shooter: entity);
                }
            }
        }
        else if (!string.IsNullOrEmpty(missSound))
        {
            PlaySoundByName(entity, missSound);
        }
    }

    private static void ZD_MeleeAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null || target.IsDisposed)
            return;

        A_FaceTarget(entity);
        if (!entity.InMeleeRange(target))
            return;

        int baseDmg = entity.Properties.MeleeDamage;
        if (baseDmg <= 0)
            return;

        int dmg = baseDmg * ((WorldStatic.Random.NextByte() % 8) + 1);
        if (!string.IsNullOrEmpty(entity.Properties.MeleeSound))
            PlaySoundByName(entity, entity.Properties.MeleeSound);
        WorldStatic.World.DamageEntity(target, entity, dmg, DamageType.AlwaysApply, Thrust.Horizontal,
            customDamageType: entity.Definition.Properties.DamageType);
    }

    private static void ZD_MissileAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null || target.IsDisposed)
            return;

        A_FaceTarget(entity);
        string? missileType = entity.Definition.Properties.MissileType;
        if (string.IsNullOrEmpty(missileType))
            return;

        double missileHeight = entity.Definition.Properties.MissileHeight > 0 ? entity.Definition.Properties.MissileHeight : 32.0;
        SpawnCustomMissile(entity, missileType, missileHeight, 0.0, 0.0, 0, 0.0);
    }

    private static void ZD_ComboAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null || target.IsDisposed)
            return;

        A_FaceTarget(entity);
        if (entity.InMeleeRange(target))
        {
            int baseDmg = entity.Properties.MeleeDamage;
            if (baseDmg <= 0)
                return;

            int dmg = baseDmg * ((WorldStatic.Random.NextByte() % 8) + 1);
            if (!string.IsNullOrEmpty(entity.Properties.MeleeSound))
                PlaySoundByName(entity, entity.Properties.MeleeSound);
            WorldStatic.World.DamageEntity(target, entity, dmg, DamageType.AlwaysApply, Thrust.Horizontal,
                customDamageType: entity.Definition.Properties.DamageType);
            return;
        }

        string? missileType = entity.Definition.Properties.MissileType;
        if (!string.IsNullOrEmpty(missileType))
        {
            double missileHeight = entity.Definition.Properties.MissileHeight > 0 ? entity.Definition.Properties.MissileHeight : 32.0;
            SpawnCustomMissile(entity, missileType, missileHeight, 0.0, 0.0, 0, 0.0);
        }
    }

    private static void ZD_CustomMeleeAttack(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
        {
            ZD_MeleeAttack(entity);
            return;
        }

        int dmg = args.EvalInt(0, entity, 0);
        string meleeSound = args.Count > 1 ? args.GetString(1) : string.Empty;
        string missSound = args.Count > 2 ? args.GetString(2) : string.Empty;
        string? dmgType = args.Count > 3 ? args.GetString(3) : null;
        bool bleed = args.Count <= 4 || args.EvalBool(4, entity, true);
        ExecuteCustomMeleeAttack(entity, dmg, meleeSound, missSound, dmgType, bleed);
    }

    private static void ZD_CustomComboAttack(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
        {
            ZD_ComboAttack(entity);
            return;
        }

        var target = entity.Target();
        if (target == null || target.IsDisposed)
            return;

        A_FaceTarget(entity);
        if (entity.InMeleeRange(target))
        {
            int dmg = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
            string meleeSound = args.Count > 3 ? args.GetString(3) : string.Empty;
            string? dmgType = args.Count > 4 ? args.GetString(4) : null;
            bool bleed = args.Count <= 5 || args.EvalBool(5, entity, true);
            ExecuteCustomMeleeAttack(entity, dmg, meleeSound, null, dmgType, bleed);
            return;
        }

        double defaultMissileHeight = entity.Definition.Properties.MissileHeight > 0 ? entity.Definition.Properties.MissileHeight : 32.0;
        double spawnHeight = args.Count > 1 ? args.EvalDouble(1, entity, defaultMissileHeight) : defaultMissileHeight;
        SpawnCustomMissile(entity, args.GetString(0), spawnHeight, 0.0, 0.0, 0, 0.0);
    }

    private static void ZD_CustomRailgun(Entity entity)
    {
        var target = entity.Target();
        var args = GetActionArgs(entity);
        int dmg = args.Count > 0 ? args.EvalInt(0, entity, 25) : 25;
        double spawnOfsXy = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        string color1 = args.Count > 2 ? args.GetString(2) : string.Empty;
        string color2 = args.Count > 3 ? args.GetString(3) : string.Empty;
        int flags = args.Count > 4 ? args.EvalInt(4, entity, 0) : 0;
        bool aim = args.Count > 5 && args.EvalBool(5, entity, false);
        double maxDiff = args.Count > 6 ? args.EvalDouble(6, entity, 0.0) : 0.0;
        string puffName = args.Count > 7 ? args.GetString(7) : string.Empty;
        double spreadHorz = args.Count > 8 ? args.EvalDouble(8, entity, 0.0) : 0.0;
        double spreadVert = args.Count > 9 ? args.EvalDouble(9, entity, 0.0) : 0.0;
        double range = args.Count > 10 && args.EvalDouble(10, entity, 0.0) > 0
            ? args.EvalDouble(10, entity, Constants.ZDoomPlayerShootDistance)
            : Constants.ZDoomPlayerShootDistance;
        int duration = args.Count > 11 ? args.EvalInt(11, entity, 0) : 0;
        double sparsity = args.Count > 12 ? args.EvalDouble(12, entity, 1.0) : 1.0;
        string spawnClass = args.Count > 14 ? args.GetString(14) : string.Empty;
        double spawnOfsZ = args.Count > 15 ? args.EvalDouble(15, entity, 0.0) : 0.0;

        bool silent = (flags & 1) != 0;
        bool noPiercing = (flags & 2) != 0;
        bool explicitAngle = (flags & 4) != 0;
        bool fullbright = (flags & 8) != 0;
        bool centerZ = (flags & 16) != 0;
        bool noRandomPuffZ = (flags & 32) != 0;

        if (aim || target != null)
            A_FaceTarget(entity);
        if (!silent)
            PlaySoundByName(entity, "weapons/railgf");

        double pitch = target != null ? entity.PitchTo(target) : entity.PitchRadians;
        double ang = explicitAngle
            ? entity.AngleRadians + spreadHorz * DegToRad
            : entity.AngleRadians + (WorldStatic.Random.NextDiff() / 255.0) * spreadHorz * DegToRad;
        pitch = explicitAngle
            ? pitch - spreadVert * DegToRad
            : pitch + (WorldStatic.Random.NextDiff() / 255.0) * spreadVert * DegToRad;

        double floatSpeed = entity.Properties.FloatSpeed > 0 ? entity.Properties.FloatSpeed : 4.0;
        double effectiveOfsZ = spawnOfsZ - floatSpeed - (centerZ ? (entity.HitscanAttackPos.Z - entity.CenterPoint.Z) : 0.0);

        var railColor = ParseRailColor(color2) ?? ParseRailColor(color1);
        bool hasSpawnClass = !string.IsNullOrEmpty(spawnClass) && !spawnClass.Equals("none", StringComparison.OrdinalIgnoreCase);
        var opts = HitScanOptions.DrawRail | (noPiercing ? HitScanOptions.Default : HitScanOptions.PassThroughEntities);
        var customPuff = ResolveOptionalPuff(puffName);
        WorldStatic.World.FireHitscan(entity, ang, pitch, range, Math.Max(0, dmg), opts,
            customPuff: customPuff, noRandomPuffZ: noRandomPuffZ, railColor: railColor,
            spawnOffsetXY: spawnOfsXy, spawnOffsetZ: effectiveOfsZ,
            railDuration: duration, railSpawnClass: hasSpawnClass ? spawnClass : null,
            railSparsity: sparsity, railMaxDiff: maxDiff, railFullbright: fullbright,
            suppressDefaultRailColor: !railColor.HasValue);
    }

    private static void ZD_MonsterRefire(Entity entity)
    {
        var args = GetActionArgs(entity);
        int chance = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        var target = entity.Target();
        if (target == null || target.IsDead() || !WorldStatic.World.CheckLineOfSight(entity, target) ||
            WorldStatic.Random.NextByte() < chance)
        {
            RequestStateJump(entity, args, 1);
        }
    }

    private static void ZD_DamageSelf(Entity entity)
    {
        var args = GetActionArgs(entity);
        int dmg = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        if (dmg > 0)
            WorldStatic.World.DamageEntity(entity, entity, dmg, DamageType.AlwaysApply, Thrust.None);
    }

    private static void ZD_DamageTarget(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;
        var args = GetActionArgs(entity);
        int dmg = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        if (dmg > 0)
            WorldStatic.World.DamageEntity(target, entity, dmg, DamageType.AlwaysApply, Thrust.Horizontal);
    }

    // --- State Jumps ---

    private static void ZD_Jump(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;

        int chance = args.EvalInt(0, entity, 256);
        if (chance >= 256 || (chance > 0 && WorldStatic.Random.NextByte() < chance))
        {
            int choiceCount = args.Count - 1;
            int chosen = 1 + (choiceCount > 1 ? WorldStatic.Random.NextByte() % choiceCount : 0);
            RequestStateJump(entity, args, chosen);
        }
    }

    internal static bool IsClosetSafeConditionalJump(EntityFrame frame)
    {
        var func = frame.ActionFunction;
        var args = frame.Args;
        if (func == ZD_JumpIfInventory)
        {
            return args.Count == 3 &&
                ((args.Values[1] is int reqInt && reqInt > 0) ||
                 (args.Values[1] is double reqDbl && reqDbl > 0));
        }

        if (func == ZD_JumpIf)
        {
            if (args.Count < 2)
                return false;

            object cond = args.Values[0];
            if (cond is int iv)
                return iv == 0;
            if (cond is double dv)
                return dv == 0.0;
            if (cond is string expr)
                return IsArgsOnlyZeroFalseExpression(expr, args);
        }

        return false;
    }

    internal static bool IsClosetSafeFlagSetup(EntityFrame frame)
    {
        if (frame.ActionFunction != ZD_ChangeFlag)
            return false;

        var args = frame.Args;
        if (args.Count < 2)
            return false;

        string flag = args.GetString(0);
        if (!flag.Equals("SOLID", StringComparison.OrdinalIgnoreCase) &&
            !flag.Equals("SHOOTABLE", StringComparison.OrdinalIgnoreCase))
            return false;

        object val = args.Values[1];
        if (val is int iv)
            return iv != 0;
        if (val is double dv)
            return dv != 0.0;
        if (val is string sv)
            return sv.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || sv == "1";

        return false;
    }

    internal static bool IsDryWaterOnlyJumpIf(EntityFrame frame)
    {
        if (frame.ActionFunction != ZD_JumpIf || frame.Args.Count < 2)
            return false;
        if (frame.Args.Values[0] is not string expr || string.IsNullOrWhiteSpace(expr))
            return false;
        string s = expr.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        return s is "waterlevel==1" or "waterlevel==2" or "waterlevel==3"
            or "waterlevel>=1" or "waterlevel>=2" or "waterlevel>=3"
            or "waterlevel>0" or "waterlevel>1" or "waterlevel>2"
            or "waterlevel!=0";
    }

    private static bool IsArgsOnlyZeroFalseExpression(string expr, FrameArgs args)
    {
        if (string.IsNullOrWhiteSpace(expr))
            return true;

        int i = 0;
        int len = expr.Length;
        while (i < len)
        {
            char c = expr[i];
            if (char.IsWhiteSpace(c) || (c >= '0' && c <= '9') || c == '.' ||
                c == '[' || c == ']' || c == '(' || c == ')' ||
                c == '=' || c == '!' || c == '<' || c == '>' ||
                c == '&' || c == '|' || c == '+' || c == '-' || c == '*' || c == '/' || c == '%')
            {
                i++;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < len && (char.IsLetterOrDigit(expr[i]) || expr[i] == '_'))
                    i++;
                var ident = expr.AsSpan(start, i - start);
                if (!ident.Equals("args", StringComparison.OrdinalIgnoreCase) &&
                    !ident.Equals("true", StringComparison.OrdinalIgnoreCase) &&
                    !ident.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                continue;
            }

            return false;
        }

        return !args.EvalBool(0, null, true);
    }

    internal static FastActionKind ClassifyFastAction(ActionFunction? func)
    {
        if (func == null)
            return FastActionKind.General;
        if (func == A_Look)
            return FastActionKind.Look;
        if (func == A_ClosetLook)
            return FastActionKind.ClosetLook;
        if (func == ZD_JumpIf)
            return FastActionKind.JumpIf;
        if (func == ZD_JumpIfInventory)
            return FastActionKind.JumpIfInventory;
        if (func == ZD_CheckSight)
            return FastActionKind.CheckSight;
        if (func == ZD_Jump)
            return FastActionKind.Jump;
        return FastActionKind.General;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool TryFastJumpIf(Entity entity, EntityFrame frame, EntityDefinition actionDefinition, out int jumpIndex)
    {
        var args = frame.Args;
        if (args.Count < 2 || !args.EvalBool(0, entity, false))
        {
            jumpIndex = -1;
            return false;
        }

        return ResolveFastJumpTarget(entity, frame, actionDefinition, args, 1, out jumpIndex);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool ResolveFastJumpTarget(Entity entity, EntityFrame frame, EntityDefinition actionDefinition, FrameArgs args, int stateArgIndex, out int jumpIndex)
    {
        var prevFrame = FrameState.CurrentActionFrame;
        var prevDef = FrameState.CurrentActionDefinition;
        int prevJump = FrameState.PendingJumpFrameIndex;
        FrameState.CurrentActionFrame = frame;
        FrameState.CurrentActionDefinition = actionDefinition;
        FrameState.PendingJumpFrameIndex = -1;
        try
        {
            bool jumped = RequestStateJump(entity, args, stateArgIndex);
            jumpIndex = FrameState.PendingJumpFrameIndex;
            return jumped && jumpIndex >= 0;
        }
        finally
        {
            FrameState.CurrentActionFrame = prevFrame;
            FrameState.CurrentActionDefinition = prevDef;
            FrameState.PendingJumpFrameIndex = prevJump;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool FastJumpIfInventoryNeedsGeneral(Entity entity, EntityFrame frame)
    {
        var args = frame.Args;
        if (args.Count < 3)
            return false;

        if (args.Count == 3 &&
            entity.PlayerObj == null &&
            (entity.ActorInventory == null || entity.ActorInventory.Count == 0) &&
            (entity.ScriptInventory == null || entity.ScriptInventory.Count == 0) &&
            !WorldStatic.World.HasActivePickupPlayers &&
            args.Values[1] is int reqInt && reqInt > 0)
        {
            return false;
        }

        return true;
    }

    private static void ZD_JumpIf(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;

        if (args.EvalBool(0, entity, false))
            RequestStateJump(entity, args, 1);
    }

    private static void ZD_JumpIfInventory(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 3)
            return;

        Entity? target;
        if (args.Count == 3)
        {
            target = entity;
            if (target.PlayerObj == null &&
                (target.ActorInventory == null || target.ActorInventory.Count == 0) &&
                (target.ScriptInventory == null || target.ScriptInventory.Count == 0) &&
                !WorldStatic.World.HasActivePickupPlayers)
            {
                if (args.EvalInt(1, entity, 1) > 0)
                    return;
            }
        }
        else
        {
            target = ResolveDecoratePointer(entity, args.EvalInt(3, entity, 0));
            if (target == null || target.IsDisposed)
                return;
        }

        string itemName = args.GetString(0);
        int reqAmount = args.EvalInt(1, entity, 1);
        int owned = CountActorInventory(target, itemName);

        bool match;
        if (reqAmount == 0)
        {
            var def = WorldStatic.EntityManager.DefinitionComposer.GetAmmoDefinition(itemName)
                ?? WorldStatic.EntityManager.DefinitionComposer.GetByName(itemName);
            int max = def != null && target.PlayerObj != null && def.IsType(Inventory.AmmoClassName)
                ? target.PlayerObj.GetAmmoCapacity(def)
                : (def?.Properties.Inventory.MaxAmount ?? 1);
            match = owned >= Math.Max(1, max);
        }
        else
        {
            match = owned >= reqAmount;
        }

        if (match)
            RequestStateJump(entity, args, 2);
    }

    private static void ZD_JumpIfInTargetInventory(Entity entity)
    {
        var target = entity.Target();
        var args = GetActionArgs(entity);
        if (target == null || args.Count < 3)
            return;

        string itemName = args.GetString(0);
        int reqAmount = args.EvalInt(1, entity, 1);
        int owned = CountActorInventory(target, itemName);
        if (owned >= Math.Max(1, reqAmount))
            RequestStateJump(entity, args, 2);
    }

    private static void ZD_JumpIfNoAmmo(Entity entity)
    {
        var player = entity.PlayerObj;
        var args = GetActionArgs(entity);
        if (player == null || args.Count == 0)
            return;

        if (!player.CheckAmmo())
            RequestStateJump(entity, args, 0);
    }

    private static void ZD_JumpIfCloser(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;

        double maxDist = args.EvalDouble(0, entity, 0.0);
        if (maxDist <= 0)
            return;

        bool noz = args.Count > 2 && args.EvalInt(2, entity, 0) != 0;
        Entity? target;
        if (entity.PlayerObj != null &&
            FrameState.CurrentActionDefinition != null &&
            FrameState.CurrentActionDefinition.Id != entity.Definition.Id)
        {
            // Weapon / PlayerSprite context (GZDoom A_JumpIfCloser): trace P_AimLineAttack along the player's aim.
            if (!WorldStatic.World.GetAutoAimEntity(entity, entity.HitscanAttackPos, entity.AngleRadians, maxDist + 64.0, out _, out target))
                return;
        }
        else
        {
            target = entity.Target();
        }

        if (target == null || target.IsDisposed)
            return;

        double dist = noz
            ? entity.Position.XY.Distance(target.Position.XY)
            : entity.Position.Distance(target.Position);
        if (dist <= maxDist)
            RequestStateJump(entity, args, 1);
    }

    private static void ZD_JumpIfHealthLower(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;

        Entity? target = args.Count > 2 ? ResolveDecoratePointer(entity, args.EvalInt(2, entity, 0)) : entity;
        if (target == null || target.IsDisposed)
            return;

        int threshold = args.EvalInt(0, entity, 0);
        if (target.Health < threshold)
            RequestStateJump(entity, args, 1);
    }

    // --- Sounds, Spawning, Flags & Visuals ---

    private static void ZD_PlaySound(Entity entity)
    {
        var frame = GetActionFrame(entity);
        var args = frame.Args;
        if (args.Count > 0)
        {
            string sound = args.GetString(0);
            int channel = args.Count > 1 ? args.EvalInt(1, entity, 4) : 4; // CHAN_BODY default
            float vol = args.Count > 2 ? (float)args.EvalDouble(2, entity, 1.0) : 1.0f;
            bool looping = args.Count > 3 && args.EvalBool(3, entity, false);
            double attn = args.Count > 4 ? args.EvalDouble(4, entity, 1.0) : 1.0;
            PlaySoundByName(entity, sound, channel, vol,
                attn <= 0.0001 ? Attenuation.None : Attenuation.Default,
                loop: looping, attenuationFactor: (float)Math.Max(0.01, attn));
            return;
        }

        // Fall back to Helion's Dehacked/MBF21 A_PlaySound when no DECORATE args are present
        A_PlaySound(entity);
    }

    private static void ZD_StartSound(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string sound = args.GetString(0);
        int channel = args.Count > 1 ? args.EvalInt(1, entity, 4) : 4;
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        float vol = args.Count > 3 ? (float)args.EvalDouble(3, entity, 1.0) : 1.0f;
        double attn = args.Count > 4 ? args.EvalDouble(4, entity, 1.0) : 1.0;
        float pitch = args.Count > 5 ? (float)args.EvalDouble(5, entity, 0.0) : 0.0f;
        bool looping = IsLoopFlags(flags);
        bool overlap = IsOverlapFlags(flags);
        bool noStop = IsNoStopFlags(flags);
        PlaySoundByName(entity, sound, channel, vol,
            attn <= 0.0001 ? Attenuation.None : Attenuation.Default,
            loop: looping, attenuationFactor: (float)Math.Max(0.01, attn), pitch: pitch > 0f ? pitch : 1.0f,
            noStop: noStop, overlap: overlap, stripChannelFlags: false);
    }

    private static void ZD_PlaySoundEx(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string sound = args.GetString(0);
        string chanName = args.Count > 1 ? args.GetString(1).Trim() : string.Empty;
        int attn = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        int chan = chanName.ToUpperInvariant() switch
        {
            "AUTO" or "CHAN_AUTO" or "0" => 0,
            "WEAPON" or "CHAN_WEAPON" or "1" => 1,
            "VOICE" or "CHAN_VOICE" or "2" => 2,
            "ITEM" or "CHAN_ITEM" or "3" => 3,
            "BODY" or "CHAN_BODY" or "4" => 4,
            "SOUNDCHANNEL5" or "SOUNDSLOT5" or "CHAN_5" or "5" => 5,
            "SOUNDCHANNEL6" or "SOUNDSLOT6" or "CHAN_6" or "6" => 6,
            "SOUNDCHANNEL7" or "SOUNDSLOT7" or "CHAN_7" or "7" => 7,
            _ => int.TryParse(chanName, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedChan) ? parsedChan : 4
        };
        PlaySoundByName(entity, sound, chan, 1.0f, attn == 2 ? Attenuation.None : Attenuation.Default, stripChannelFlags: false);
    }

    private static void ZD_PlayWeaponSound(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        PlaySoundByName(entity, args.GetString(0), channel: 1);
    }

    private static void ZD_SpawnItem(Entity entity)
    {
        if (entity.IsDisposed)
            return;

        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;

        var def = args.GetCachedEntityDefinition(0, WorldStatic.EntityManager.DefinitionComposer);
        if (def == null)
            return;
        double dist = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        double zheight = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) : 0.0;

        var owner = ResolveOriginator(entity.Owner()) ?? entity;
        var pos = new Vec3D(
            entity.Position.X + Math.Cos(entity.AngleRadians) * dist,
            entity.Position.Y + Math.Sin(entity.AngleRadians) * dist,
            entity.Position.Z + zheight);
        bool shouldSetDropped = !def.Flags.IsMonster() &&
            (entity.Flags.IsMonster() || entity.Flags.Corpse() || entity.IsDead() || entity.Flags.Dropped() ||
             (def.IsInventory && !def.IsMapPlaceable));
        var spawned = WorldStatic.EntityManager.Create(def, pos, 0, entity.AngleRadians, 0, default, beforeInit: s =>
        {
            ClampZDoomSpawnZ(s);
            if (shouldSetDropped)
                s.Flags.SetDropped();
            if (!owner.IsDisposed)
                s.SetOwner(owner);
        });
        if (spawned != null && !spawned.IsDisposed)
            WorldStatic.EntityManager.QueueFreshSpawn(spawned);
    }

    private static void ZD_SpawnItemEx(Entity entity)
    {
        if (entity.IsDisposed)
            return;

        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;

        int failChance = args.Count > 9 ? args.EvalInt(9, entity, 0) : 0;
        if (failChance > 0 && WorldStatic.Random.NextByte() < failChance)
            return;

        var def = args.GetCachedEntityDefinition(0, WorldStatic.EntityManager.DefinitionComposer);
        if (def == null)
            return;

        double xofs = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        double yofs = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) : 0.0;
        double zofs = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        double xvel = args.Count > 4 ? args.EvalDouble(4, entity, 0.0) : 0.0;
        double yvel = args.Count > 5 ? args.EvalDouble(5, entity, 0.0) : 0.0;
        double zvel = args.Count > 6 ? args.EvalDouble(6, entity, 0.0) : 0.0;
        double angleDeg = args.Count > 7 ? args.EvalDouble(7, entity, 0.0) : 0.0;
        int flags = args.Count > 8 ? args.EvalInt(8, entity, 0) : 0;
        int tid = args.Count > 10 ? args.EvalInt(10, entity, 0) : 0;

        bool absPos = (flags & 2) != 0;                 // SXF_ABSOLUTEPOSITION (unrotated offset from caller)
        bool absAngle = (flags & 4) != 0;               // SXF_ABSOLUTEANGLE
        bool absVel = (flags & 8) != 0;                 // SXF_ABSOLUTEVELOCITY / SXF_ABSOLUTEMOMENTUM
        bool setMaster = (flags & 16) != 0;             // SXF_SETMASTER
        bool transferAmbush = (flags & 256) != 0;       // SXF_TRANSFERAMBUSHFLAG
        bool transferPitch = (flags & 512) != 0;        // SXF_TRANSFERPITCH
        bool transferPointers = (flags & 1024) != 0;    // SXF_TRANSFERPOINTERS
        bool clearCallerTid = (flags & 4096) != 0;      // SXF_CLEARCALLERTID
        bool multiplySpeed = (flags & 8192) != 0;       // SXF_MULTIPLYSPEED
        bool transferScale = (flags & 16384) != 0;      // SXF_TRANSFERSCALE
        bool transferSpecial = (flags & 32768) != 0;    // SXF_TRANSFERSPECIAL
        bool clearCallerSpec = (flags & 65536) != 0;    // SXF_CLEARCALLERSPECIAL
        bool transferStencil = (flags & 131072) != 0;   // SXF_TRANSFERSTENCILCOL
        bool transferAlpha = (flags & 262144) != 0;     // SXF_TRANSFERALPHA
        bool setTarget = (flags & 524288) != 0;         // SXF_SETTARGET
        bool setTracer = (flags & 1048576) != 0;        // SXF_SETTRACER
        bool noPointers = (flags & 2097152) != 0;       // SXF_NOPOINTERS
        bool transferRoll = (flags & 4194304) != 0;     // SXF_TRANSFERROLL
        bool isTarget = (flags & 8388608) != 0;         // SXF_ISTARGET
        bool isMaster = (flags & 16777216) != 0;        // SXF_ISMASTER
        bool isTracer = (flags & 33554432) != 0;        // SXF_ISTRACER
        bool originator = (flags & 67108864) != 0;      // SXF_ORIGINATOR

        double ang = absAngle ? angleDeg * DegToRad : entity.AngleRadians + angleDeg * DegToRad;
        bool needTrig = (!absPos && (xofs != 0 || yofs != 0)) || (!absVel && (xvel != 0 || yvel != 0));
        double ca = 0, sa = 0;
        if (needTrig)
            (sa, ca) = Math.SinCos(ang);

        // In ZDoom, SXF_ABSOLUTEPOSITION adds (xofs, yofs, zofs) directly to caller's position without angle rotation.
        Vec3D pos = (absPos || (xofs == 0 && yofs == 0))
            ? new Vec3D(entity.Position.X + xofs, entity.Position.Y + yofs, entity.Position.Z + zofs)
            : new Vec3D(entity.Position.X + ca * xofs + sa * yofs, entity.Position.Y + sa * xofs - ca * yofs, entity.Position.Z + zofs);

        var spawned = WorldStatic.EntityManager.Create(def, pos, 0, ang, tid, default, beforeInit: s =>
        {
            ClampZDoomSpawnZ(s);

            if (!entity.IsDisposed)
            {
                if (!def.Flags.IsMonster() &&
                    (entity.Flags.IsMonster() || entity.Flags.Corpse() || entity.IsDead() || entity.Flags.Dropped()))
                {
                    s.Flags.SetDropped();
                }

                if (!noPointers)
                {
                    // In ZDoom A_SpawnItemEx, missiles/sub-actors inherit their shooter (originator) as Owner
                    // by default; SXF_ORIGINATOR forces the caller itself to be treated as the originator.
                    Entity resolvedOwner = originator ? entity : (ResolveOriginator(entity.Owner()) ?? entity);
                    s.SetOwner(resolvedOwner);
                    if (transferPointers)
                    {
                        s.SetTarget(entity.Target());
                        s.SetMaster(entity.Master());
                        s.SetTracer(entity.Tracer());
                    }
                    else if (s.Flags.Missile())
                    {
                        // In GZDoom, a missile's Target pointer holds its originator when spawned via A_SpawnItemEx.
                        s.SetTarget(resolvedOwner);
                    }
                    if (setMaster) s.SetMaster(entity);
                    if (setTarget) s.SetTarget(entity);
                    if (setTracer) s.SetTracer(entity);
                    if (isTarget) entity.SetTarget(s);
                    if (isMaster) entity.SetMaster(s);
                    if (isTracer) entity.SetTracer(s);
                }

                if (transferAmbush && entity.Flags.Ambush())
                    s.Flags.SetAmbush();
                if (transferPitch)
                    s.PitchRadians = entity.PitchRadians;
                if (transferRoll)
                    s.RollRadians = entity.RollRadians;
                if (transferScale)
                    s.Scale = entity.Scale;
                if (transferAlpha)
                    s.Alpha = entity.Alpha;
                if (transferStencil)
                {
                    s.ScriptShadeColor = entity.ScriptShadeColor;
                    s.HasStencilColor = entity.HasStencilColor;
                }
                if (transferSpecial)
                {
                    s.Special = entity.Special;
                    s.Args = entity.Args;
                }
                if (clearCallerSpec)
                {
                    entity.Special = Helion.Maps.Specials.ZDoom.ZDoomLineSpecialType.None;
                    entity.Args = default;
                }
                if (clearCallerTid)
                    WorldStatic.EntityManager.SetThingId(entity, EntityManager.NoTid);
            }

            if (xvel != 0 || yvel != 0 || zvel != 0)
            {
                double mult = multiplySpeed ? Math.Max(1.0, s.Properties.MissileMovementSpeed) : 1.0;
                s.Velocity = absVel
                    ? new Vec3D(xvel * mult, yvel * mult, zvel * mult)
                    : new Vec3D((ca * xvel + sa * yvel) * mult, (sa * xvel - ca * yvel) * mult, zvel * mult);
            }
        });
        if (spawned == null || spawned.IsDisposed)
            return;

        WorldStatic.EntityManager.QueueFreshSpawn(spawned);
    }

    private static void ClampZDoomSpawnZ(Entity spawned)
    {
        // Match GZDoom P_SpawnMobj / A_SpawnItemEx: actors without +NOINTERACTION always clamp
        // their spawn Z within [floorz, ceilingz - height] even when both +NOCLIP and +NOGRAVITY
        // are set (e.g. Brutal Doom LightShaft spawned at zofs = 999 to anchor to the ceiling).
        if ((spawned.ZDoomFlags & ZDoomEntityFlags.NoInteraction) != 0)
            return;
        if (!(spawned.Flags.NoClip() && spawned.Flags.NoGravity()))
            return;

        double floorZ = spawned.Sector.ToFloorZ(spawned.Position);
        double ceilZ = spawned.Sector.ToCeilingZ(spawned.Position);
        spawned.HighestFloorZ = floorZ;
        spawned.LowestCeilingZ = ceilZ;
        spawned.HighestFloorSector = spawned.Sector;
        spawned.LowestCeilingSector = spawned.Sector;

        double maxZ = ceilZ - spawned.GetClampHeight();
        double clampedZ = spawned.Position.Z;
        if (clampedZ > maxZ)
            clampedZ = maxZ;
        if (clampedZ < floorZ)
            clampedZ = floorZ;

        if (clampedZ != spawned.Position.Z)
        {
            spawned.Position.Z = clampedZ;
            spawned.PrevPosition.Z = clampedZ;
            spawned.SpawnPoint.Z = clampedZ;
        }
    }

    private static void SetZDFlag(Entity entity, ZDoomEntityFlags flag, bool set)
    {
        if (set) entity.ZDoomFlags |= flag;
        else entity.ZDoomFlags &= ~flag;
    }

    private static bool CheckDecorateFlag(Entity entity, string flag) => flag.ToUpperInvariant() switch
    {
        "SOLID" => entity.Flags.Solid(),
        "SHOOTABLE" => entity.Flags.Shootable(),
        "NONSHOOTABLE" => !entity.Flags.Shootable(),
        "NOGRAVITY" => entity.Flags.NoGravity(),
        "NOBLOCKMAP" => entity.Flags.NoBlockmap(),
        "NOCLIP" => entity.Flags.NoClip(),
        "INVULNERABLE" => entity.Flags.Invulnerable() || entity.ScriptNoDamage,
        "NODAMAGE" => entity.ScriptNoDamage,
        "NOPAIN" => entity.ScriptNoPain || (entity.ZDoomFlags & ZDoomEntityFlags.NoPain) != 0,
        "FRIGHTENED" => entity.ScriptFrightened || (entity.ZDoomFlags & ZDoomEntityFlags.Frightened) != 0,
        "MISSILEMORE" => entity.Flags.MissileMore(),
        "MISSILEEVENMORE" => entity.Flags.MissileEvenMore(),
        "FLOAT" => entity.Flags.Float(),
        "INVISIBLE" => entity.Flags.Invisible(),
        "SHADOW" => entity.Flags.Shadow(),
        "CORPSE" => entity.Flags.Corpse(),
        "DONTCORPSE" => entity.DontCorpse,
        "NOEXPLODEFLOOR" => entity.NoExplodeFloor,
        "CEILINGHUGGER" => entity.CeilingHugger,
        "FLOORHUGGER" => entity.FloorHugger,
        "DROPOFF" => entity.Flags.Dropoff(),
        "COUNTKILL" => entity.Flags.CountKill(),
        "COUNTITEM" => entity.Flags.CountItem(),
        "ISMONSTER" => entity.Flags.IsMonster(),
        "BOSS" => entity.Flags.Boss(),
        "FRIENDLY" => entity.Flags.Friendly(),
        "DORMANT" => entity.Flags.Dormant(),
        "MISSILE" => entity.Flags.Missile(),
        "THRUACTORS" => entity.Flags.ThruActors(),
        "NORADIUSDMG" => entity.Flags.NoRadiusDmg(),
        "NOTELEPORT" => entity.Flags.NoTeleport(),
        "NOTARGET" => entity.Flags.NoTarget(),
        "AMBUSH" => entity.Flags.Ambush(),
        "JUSTHIT" => entity.Flags.JustHit(),
        "JUSTATTACKED" => entity.Flags.JustAttacked(),
        "PICKUP" => entity.Flags.Pickup(),
        "DROPPED" => entity.Flags.Dropped(),
        "SPECIAL" => entity.Flags.Special(),
        "NOBLOOD" => entity.Flags.NoBlood(),
        "DONTFALL" => entity.Flags.DontFall(),
        "RANDOMIZE" => entity.Flags.RandomizeProjectile(),
        "RIPPER" => entity.Flags.Ripper(),
        "FULLVOLSEE" => entity.Flags.FullVolSee(),
        "FULLVOLDEATH" => entity.Flags.FullVolDeath(),
        "FLOATBOB" => (entity.ZDoomFlags & ZDoomEntityFlags.FloatBob) != 0,
        "ACTLIKEBRIDGE" => entity.Flags.ActLikeBridge(),
        "SPAWNCEILING" => entity.Flags.SpawnCeiling(),
        "NOTONAUTOMAP" => (entity.ZDoomFlags & ZDoomEntityFlags.NoAutomap) != 0,
        "DONTGIB" => entity.Flags.DontGib(),
        "QUICKTORETALIATE" => entity.Flags.QuickToRetaliate(),
        "NOINFIGHTING" => (entity.ZDoomFlags & ZDoomEntityFlags.NoInfighting) != 0,
        "NODROPOFF" => (entity.ZDoomFlags & ZDoomEntityFlags.NoDropoff) != 0,
        "SLIDESONWALLS" => entity.Flags.SlidesOnWalls(),
        "WINDTHRUST" => entity.Flags.WindThrust(),
        "STEPMISSILE" => entity.Flags.StepMissile(),
        "SKULLFLY" => entity.Flags.Skullfly(),
        "BRIGHT" => entity.Flags.Bright(),
        "NOSECTOR" => entity.Flags.NoSector(),
        "ALLOWTHRUFLAGS" => (entity.ZDoomFlags & ZDoomEntityFlags.AllowThruFlags) != 0,
        "DONTTHRUST" => (entity.ZDoomFlags & ZDoomEntityFlags.DontThrust) != 0,
        "NODAMAGETHRUST" => (entity.ZDoomFlags & ZDoomEntityFlags.NoDamageThrust) != 0,
        "FLOORCLIP" => (entity.ZDoomFlags & ZDoomEntityFlags.FloorClip) != 0,
        "ICEDAMAGE" => (entity.ZDoomFlags & ZDoomEntityFlags.IceDamage) != 0,
        "NOTIMEFREEZE" => (entity.ZDoomFlags & ZDoomEntityFlags.NoTimeFreeze) != 0,
        "SEEKERMISSILE" => (entity.ZDoomFlags & ZDoomEntityFlags.SeekerMissile) != 0,
        "LOWGRAVITY" => (entity.ZDoomFlags & ZDoomEntityFlags.LowGravity) != 0,
        "QUARTERGRAVITY" => (entity.ZDoomFlags & ZDoomEntityFlags.QuarterGravity) != 0,
        "REFLECTIVE" => (entity.ZDoomFlags & ZDoomEntityFlags.Reflective) != 0,
        "MIRRORREFLECT" => (entity.ZDoomFlags & ZDoomEntityFlags.MirrorReflect) != 0,
        "AIMREFLECT" => (entity.ZDoomFlags & ZDoomEntityFlags.AimReflect) != 0,
        "EXTREMEDEATH" => (entity.ZDoomFlags & ZDoomEntityFlags.ExtremeDeath) != 0,
        "NOEXTREMEDEATH" => (entity.ZDoomFlags & ZDoomEntityFlags.NoExtremeDeath) != 0,
        "DONTHARMCLASS" => (entity.ZDoomFlags & ZDoomEntityFlags.DontHarmClass) != 0,
        "DONTHARMSPECIES" => (entity.ZDoomFlags & ZDoomEntityFlags.DontHarmSpecies) != 0,
        "THRUSPECIES" => (entity.ZDoomFlags & ZDoomEntityFlags.ThruSpecies) != 0,
        "MTHRUSPECIES" => (entity.ZDoomFlags & ZDoomEntityFlags.MThruSpecies) != 0,
        "GHOST" => (entity.ZDoomFlags & ZDoomEntityFlags.Ghost) != 0,
        "THRUGHOST" => (entity.ZDoomFlags & ZDoomEntityFlags.ThruGhost) != 0,
        "SKYEXPLODE" => (entity.ZDoomFlags & ZDoomEntityFlags.SkyExplode) != 0,
        "BLOODLESSIMPACT" => (entity.ZDoomFlags & ZDoomEntityFlags.BloodlessImpact) != 0,
        "FORCEPAIN" => (entity.ZDoomFlags & ZDoomEntityFlags.ForcePain) != 0,
        "PAINLESS" => (entity.ZDoomFlags & ZDoomEntityFlags.Painless) != 0,
        "LOOKALLAROUND" => (entity.ZDoomFlags & ZDoomEntityFlags.LookAllAround) != 0,
        "NOINTERACTION" => (entity.ZDoomFlags & ZDoomEntityFlags.NoInteraction) != 0,
        "CANNOTPUSH" => (entity.ZDoomFlags & ZDoomEntityFlags.CannotPush) != 0,
        "HITTRACER" => (entity.ZDoomFlags & ZDoomEntityFlags.HitTracer) != 0,
        "HITMASTER" => (entity.ZDoomFlags & ZDoomEntityFlags.HitMaster) != 0,
        "HITTARGET" => (entity.ZDoomFlags & ZDoomEntityFlags.HitTarget) != 0,
        "BOUNCEONWALLS" => (entity.ZDoomFlags & ZDoomEntityFlags.BounceOnWalls) != 0,
        "BOUNCEONFLOORS" => (entity.ZDoomFlags & ZDoomEntityFlags.BounceOnFloors) != 0,
        "BOUNCEONCEILINGS" => entity.BounceOnCeilings,
        "BOUNCEONACTORS" or "ALLOWBOUNCEONACTORS" => (entity.ZDoomFlags & ZDoomEntityFlags.BounceOnActors) != 0,
        "FOILINVUL" => (entity.ZDoomFlags & ZDoomEntityFlags.FoilInvul) != 0,
        "FOILBUDDHA" => (entity.ZDoomFlags & ZDoomEntityFlags.FoilBuddha) != 0,
        "NOICEDEATH" => (entity.ZDoomFlags & ZDoomEntityFlags.NoIceDeath) != 0,
        "MOVEWITHSECTOR" => (entity.ZDoomFlags & ZDoomEntityFlags.MoveWithSector) != 0,
        "NOBLOCKMONST" => (entity.ZDoomFlags & ZDoomEntityFlags.NoBlockMonst) != 0,
        "FORCERADIUSDMG" => entity.Flags.ForceRadiusDmg() || (entity.ZDoomFlags & ZDoomEntityFlags.ForceRadiusDmg) != 0,
        _ => false
    };

    private static void ZD_ChangeFlag(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;

        string flag = args.GetString(0).ToUpperInvariant();
        bool set = args.EvalBool(1, entity, false);
        ApplyEntityFlag(entity, flag, set);
    }

    internal static bool IsKnownEntityFlag(string flagUpper) => flagUpper switch
    {
        "SOLID" or "SHOOTABLE" or "NONSHOOTABLE" or "NOGRAVITY" or "NOBLOCKMAP" or "NOCLIP" or
        "INVULNERABLE" or "NODAMAGE" or "NOPAIN" or "FRIGHTENED" or "MISSILEMORE" or "MISSILEEVENMORE" or
        "FLOAT" or "INVISIBLE" or "SHADOW" or "CORPSE" or "DONTCORPSE" or "NOEXPLODEFLOOR" or
        "CEILINGHUGGER" or "FLOORHUGGER" or "DROPOFF" or "COUNTKILL" or "COUNTITEM" or "ISMONSTER" or
        "BOSS" or "FRIENDLY" or "DORMANT" or "MISSILE" or "THRUACTORS" or "NORADIUSDMG" or
        "NOTELEPORT" or "NOTARGET" or "AMBUSH" or "JUSTHIT" or "JUSTATTACKED" or "PICKUP" or
        "DROPPED" or "SPECIAL" or "TOUCHY" or "NOBLOOD" or "DONTFALL" or "RANDOMIZE" or "RIPPER" or
        "FULLVOLSEE" or "FULLVOLDEATH" or "FLOATBOB" or "ACTLIKEBRIDGE" or "SPAWNCEILING" or
        "DONTGIB" or "QUICKTORETALIATE" or "NOINFIGHTING" or "NODROPOFF" or "SLIDESONWALLS" or
        "WINDTHRUST" or "STEPMISSILE" or "SKULLFLY" or "BRIGHT" or "NOSECTOR" or "NOTONAUTOMAP" or
        "ALLOWTHRUFLAGS" or "DONTTHRUST" or "NODAMAGETHRUST" or "FLOORCLIP" or "ICEDAMAGE" or
        "NOTIMEFREEZE" or "FLATSPRITE" or "WALLSPRITE" or "ROLLSPRITE" or "ROLLCENTER" or
        "FORCEXYBILLBOARD" or "FORCEYBILLBOARD" or "INTERPOLATEANGLES" or "SPRITEFLIP" or
        "XFLIP" or "YFLIP" or "SEEKERMISSILE" or "LOWGRAVITY" or "QUARTERGRAVITY" or
        "REFLECTIVE" or "MIRRORREFLECT" or "AIMREFLECT" or "EXTREMEDEATH" or "NOEXTREMEDEATH" or
        "DONTHARMCLASS" or "DONTHARMSPECIES" or "THRUSPECIES" or "MTHRUSPECIES" or "GHOST" or
        "THRUGHOST" or "SKYEXPLODE" or "BLOODLESSIMPACT" or "FORCEPAIN" or "PAINLESS" or
        "LOOKALLAROUND" or "NOINTERACTION" or "CANNOTPUSH" or "HITTRACER" or "HITMASTER" or
        "HITTARGET" or "BOUNCEONWALLS" or "BOUNCEONFLOORS" or "BOUNCEONCEILINGS" or
        "BOUNCEONACTORS" or "ALLOWBOUNCEONACTORS" or "FOILINVUL" or "FOILBUDDHA" or "NOICEDEATH" or "MOVEWITHSECTOR" or
        "NOBLOCKMONST" or "FORCERADIUSDMG" or "USEBOUNCESTATE" or "NOHATEPLAYERS" => true,
        _ => false
    };

    internal static bool ApplyEntityFlag(Entity entity, string flagUpper, bool set)
    {
        switch (flagUpper)
        {
            case "SOLID": entity.World.PhysicsManager.SetSolidDynamic(entity, set); return true;
            case "SHOOTABLE": entity.Flags.SetShootable(set); entity.SyncBlockmapPhysicsState(); return true;
            case "NONSHOOTABLE": entity.Flags.SetShootable(!set); entity.SyncBlockmapPhysicsState(); return true;
            case "NOGRAVITY": entity.Flags.SetNoGravity(set); if (!set) entity.WakeForTick(); return true;
            case "NOBLOCKMAP": entity.Flags.SetNoBlockmap(set); return true;
            case "NOCLIP": entity.Flags.SetNoClip(set); return true;
            case "INVULNERABLE": entity.Flags.SetInvulnerable(set); return true;
            case "NODAMAGE": entity.ScriptNoDamage = set; SetZDFlag(entity, ZDoomEntityFlags.NoDamage, set); return true;
            case "NOPAIN": entity.ScriptNoPain = set; SetZDFlag(entity, ZDoomEntityFlags.NoPain, set); return true;
            case "FRIGHTENED": entity.ScriptFrightened = set; SetZDFlag(entity, ZDoomEntityFlags.Frightened, set); return true;
            case "MISSILEMORE": entity.Flags.SetMissileMore(set); return true;
            case "MISSILEEVENMORE": entity.Flags.SetMissileEvenMore(set); return true;
            case "FLOAT": entity.Flags.SetFloat(set); entity.WakeForTick(); return true;
            case "INVISIBLE": entity.Flags.SetInvisible(set); return true;
            case "SHADOW": entity.Flags.SetShadow(set); return true;
            case "CORPSE": entity.Flags.SetCorpse(set); return true;
            case "DONTCORPSE": entity.DontCorpse = set; return true;
            case "NOEXPLODEFLOOR": entity.NoExplodeFloor = set; return true;
            case "CEILINGHUGGER": entity.CeilingHugger = set; return true;
            case "FLOORHUGGER": entity.FloorHugger = set; return true;
            case "DROPOFF": entity.Flags.SetDropoff(set); return true;
            case "COUNTKILL": entity.SetCountKillFlag(set); return true;
            case "COUNTITEM": entity.SetCountItemFlag(set); return true;
            case "ISMONSTER": entity.Flags.SetIsMonster(set); return true;
            case "BOSS": entity.Flags.SetBoss(set); return true;
            case "FRIENDLY": entity.SetFriendlyFlag(set); return true;
            case "DORMANT": entity.Flags.SetDormant(set); return true;
            case "MISSILE": entity.Flags.SetMissile(set); return true;
            case "THRUACTORS": entity.Flags.SetThruActors(set); return true;
            case "NORADIUSDMG": entity.Flags.SetNoRadiusDmg(set); return true;
            case "NOTELEPORT": entity.Flags.SetNoTeleport(set); return true;
            case "NOTARGET": entity.Flags.SetNoTarget(set); return true;
            case "AMBUSH": entity.Flags.SetAmbush(set); return true;
            case "JUSTHIT": entity.Flags.SetJustHit(set); return true;
            case "JUSTATTACKED": entity.Flags.SetJustAttacked(set); return true;
            case "PICKUP": entity.Flags.SetPickup(set); return true;
            case "DROPPED": entity.Flags.SetDropped(set); return true;
            case "SPECIAL": entity.Flags.SetSpecial(set); entity.SyncBlockmapPhysicsState(); return true;
            case "TOUCHY": entity.Flags.SetTouchy(set); entity.SyncBlockmapPhysicsState(); return true;
            case "NOBLOOD": entity.Flags.SetNoBlood(set); return true;
            case "DONTFALL": entity.Flags.SetDontFall(set); return true;
            case "RANDOMIZE": entity.Flags.SetRandomizeProjectile(set); return true;
            case "RIPPER": entity.Flags.SetRipper(set); return true;
            case "FULLVOLSEE": entity.Flags.SetFullVolSee(set); return true;
            case "FULLVOLDEATH": entity.Flags.SetFullVolDeath(set); return true;
            case "FLOATBOB": SetZDFlag(entity, ZDoomEntityFlags.FloatBob, set); return true;
            case "ACTLIKEBRIDGE": entity.Flags.SetActLikeBridge(set); return true;
            case "SPAWNCEILING": entity.Flags.SetSpawnCeiling(set); return true;
            case "DONTGIB": entity.Flags.SetDontGib(set); return true;
            case "QUICKTORETALIATE": entity.Flags.SetQuickToRetaliate(set); return true;
            case "NOINFIGHTING": SetZDFlag(entity, ZDoomEntityFlags.NoInfighting, set); return true;
            case "NODROPOFF": SetZDFlag(entity, ZDoomEntityFlags.NoDropoff, set); return true;
            case "SLIDESONWALLS": entity.Flags.SetSlidesOnWalls(set); return true;
            case "WINDTHRUST": entity.Flags.SetWindThrust(set); return true;
            case "STEPMISSILE": entity.Flags.SetStepMissile(set); return true;
            case "SKULLFLY": entity.Flags.SetSkullfly(set); return true;
            case "BRIGHT": entity.Flags.SetBright(set); return true;
            case "NOSECTOR": entity.Flags.SetNoSector(set); return true;
            case "NOTONAUTOMAP": SetZDFlag(entity, ZDoomEntityFlags.NoAutomap, set); return true;
            case "ALLOWTHRUFLAGS": SetZDFlag(entity, ZDoomEntityFlags.AllowThruFlags, set); return true;
            case "DONTTHRUST": SetZDFlag(entity, ZDoomEntityFlags.DontThrust, set); return true;
            case "NODAMAGETHRUST": SetZDFlag(entity, ZDoomEntityFlags.NoDamageThrust, set); return true;
            case "FLOORCLIP": SetZDFlag(entity, ZDoomEntityFlags.FloorClip, set); return true;
            case "ICEDAMAGE": SetZDFlag(entity, ZDoomEntityFlags.IceDamage, set); return true;
            case "NOTIMEFREEZE": SetZDFlag(entity, ZDoomEntityFlags.NoTimeFreeze, set); return true;
            case "FLATSPRITE": SetRenderFlag(entity, Helion.ZScript.Runtime.ZScriptRenderFlags.FlatSprite, set); return true;
            case "WALLSPRITE": SetRenderFlag(entity, Helion.ZScript.Runtime.ZScriptRenderFlags.WallSprite, set); return true;
            case "ROLLSPRITE": SetRenderFlag(entity, Helion.ZScript.Runtime.ZScriptRenderFlags.RollSprite, set); return true;
            case "ROLLCENTER": SetRenderFlag(entity, Helion.ZScript.Runtime.ZScriptRenderFlags.RollCenter, set); return true;
            case "FORCEXYBILLBOARD": SetRenderFlag(entity, Helion.ZScript.Runtime.ZScriptRenderFlags.ForceXyBillboard, set); return true;
            case "FORCEYBILLBOARD": SetRenderFlag(entity, Helion.ZScript.Runtime.ZScriptRenderFlags.ForceYBillboard, set); return true;
            case "INTERPOLATEANGLES": SetRenderFlag(entity, Helion.ZScript.Runtime.ZScriptRenderFlags.InterpolateAngles, set); return true;
            case "SPRITEFLIP":
            case "XFLIP": SetRenderFlag(entity, Helion.ZScript.Runtime.ZScriptRenderFlags.XFlip, set); return true;
            case "YFLIP": SetRenderFlag(entity, Helion.ZScript.Runtime.ZScriptRenderFlags.YFlip, set); return true;
            case "SEEKERMISSILE": SetZDFlag(entity, ZDoomEntityFlags.SeekerMissile, set); return true;
            case "LOWGRAVITY": SetZDFlag(entity, ZDoomEntityFlags.LowGravity, set); entity.Gravity = set ? 0.125 : 1.0; return true;
            case "QUARTERGRAVITY": SetZDFlag(entity, ZDoomEntityFlags.QuarterGravity, set); entity.Gravity = set ? 0.25 : 1.0; return true;
            case "REFLECTIVE": SetZDFlag(entity, ZDoomEntityFlags.Reflective, set); return true;
            case "MIRRORREFLECT": SetZDFlag(entity, ZDoomEntityFlags.MirrorReflect, set); return true;
            case "AIMREFLECT": SetZDFlag(entity, ZDoomEntityFlags.AimReflect, set); return true;
            case "EXTREMEDEATH": SetZDFlag(entity, ZDoomEntityFlags.ExtremeDeath, set); return true;
            case "NOEXTREMEDEATH": SetZDFlag(entity, ZDoomEntityFlags.NoExtremeDeath, set); return true;
            case "DONTHARMCLASS": SetZDFlag(entity, ZDoomEntityFlags.DontHarmClass, set); return true;
            case "DONTHARMSPECIES": SetZDFlag(entity, ZDoomEntityFlags.DontHarmSpecies, set); return true;
            case "THRUSPECIES": SetZDFlag(entity, ZDoomEntityFlags.ThruSpecies, set); return true;
            case "MTHRUSPECIES": SetZDFlag(entity, ZDoomEntityFlags.MThruSpecies, set); return true;
            case "GHOST": SetZDFlag(entity, ZDoomEntityFlags.Ghost, set); return true;
            case "THRUGHOST": SetZDFlag(entity, ZDoomEntityFlags.ThruGhost, set); return true;
            case "SKYEXPLODE": SetZDFlag(entity, ZDoomEntityFlags.SkyExplode, set); return true;
            case "BLOODLESSIMPACT": SetZDFlag(entity, ZDoomEntityFlags.BloodlessImpact, set); return true;
            case "FORCEPAIN": SetZDFlag(entity, ZDoomEntityFlags.ForcePain, set); return true;
            case "PAINLESS": SetZDFlag(entity, ZDoomEntityFlags.Painless, set); return true;
            case "LOOKALLAROUND": SetZDFlag(entity, ZDoomEntityFlags.LookAllAround, set); return true;
            case "NOINTERACTION": SetZDFlag(entity, ZDoomEntityFlags.NoInteraction, set); if (set) { entity.Flags.SetNoClip(true); entity.Flags.SetNoGravity(true); } return true;
            case "CANNOTPUSH": SetZDFlag(entity, ZDoomEntityFlags.CannotPush, set); return true;
            case "HITTRACER": SetZDFlag(entity, ZDoomEntityFlags.HitTracer, set); return true;
            case "HITMASTER": SetZDFlag(entity, ZDoomEntityFlags.HitMaster, set); return true;
            case "HITTARGET": SetZDFlag(entity, ZDoomEntityFlags.HitTarget, set); return true;
            case "BOUNCEONWALLS": SetZDFlag(entity, ZDoomEntityFlags.BounceOnWalls, set); entity.RefreshZDoomBounceActive(); return true;
            case "BOUNCEONFLOORS": SetZDFlag(entity, ZDoomEntityFlags.BounceOnFloors, set); entity.RefreshZDoomBounceActive(); return true;
            case "BOUNCEONCEILINGS": entity.BounceOnCeilings = set; entity.RefreshZDoomBounceActive(); return true;
            case "BOUNCEONACTORS":
            case "ALLOWBOUNCEONACTORS": SetZDFlag(entity, ZDoomEntityFlags.BounceOnActors, set); entity.RefreshZDoomBounceActive(); return true;
            case "FOILINVUL": SetZDFlag(entity, ZDoomEntityFlags.FoilInvul, set); return true;
            case "FOILBUDDHA": SetZDFlag(entity, ZDoomEntityFlags.FoilBuddha, set); return true;
            case "NOICEDEATH": SetZDFlag(entity, ZDoomEntityFlags.NoIceDeath, set); return true;
            case "MOVEWITHSECTOR": SetZDFlag(entity, ZDoomEntityFlags.MoveWithSector, set); return true;
            case "NOBLOCKMONST": SetZDFlag(entity, ZDoomEntityFlags.NoBlockMonst, set); return true;
            case "FORCERADIUSDMG": entity.Flags.SetForceRadiusDmg(set); SetZDFlag(entity, ZDoomEntityFlags.ForceRadiusDmg, set); return true;
            case "USEBOUNCESTATE": entity.UseBounceState = set; return true;
            case "NOHATEPLAYERS": return true;
            default: return false;
        }
    }

    private static void ZD_SetHealth(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        entity.Health = Math.Max(0, args.EvalInt(0, entity, entity.Health));
    }

    private static void SetRenderFlag(Entity entity, Helion.ZScript.Runtime.ZScriptRenderFlags flag, bool set)
    {
        if (set)
            entity.RenderFlags |= (int)flag;
        else
            entity.RenderFlags &= ~(int)flag;
    }

    internal static void ApplyFadeOut(Entity entity, double reduce, int flags)
    {
        const int FtfRemove = 1;
        const int FtfClamp = 2;
        const double MinRepresentableAlpha = 1.0 / 65536.0;

        if (!double.IsFinite(reduce) || entity.IsDisposed)
            return;

        if (reduce > 0.0)
        {
            double next = entity.Alpha - reduce;
            // Flush sub-16-bit-fixed alpha (< 1/65536) to 0 when fading down so exponential
            // decay like A_FadeOut(alpha * k, FTF_REMOVE) terminates instead of stalling forever
            // at float subnormal (~3e-45) and leaking immortal scaling particles (e.g. PB_BarrelHeatSmoke).
            if (next < MinRepresentableAlpha)
                next = 0.0;
            entity.Alpha = (flags & FtfClamp) != 0
                ? (float)Math.Clamp(next, 0.0, 1.0)
                : (float)Math.Max(0.0, next);
        }
        else if (reduce < 0.0)
        {
            double next = entity.Alpha - reduce;
            entity.Alpha = (flags & FtfClamp) != 0
                ? (float)Math.Clamp(next, 0.0, 1.0)
                : (float)next;
        }

        if (entity.RenderStyle == Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Normal && entity.Alpha < 1f)
            entity.RenderStyle = Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Translucent;

        if (entity.Alpha <= 0f && (flags & FtfRemove) != 0)
            entity.World.EntityManager.Destroy(entity);
    }

    private static void ZD_FadeOut(Entity entity)
    {
        var args = GetActionArgs(entity);
        double step = args.Count > 0 ? args.EvalDouble(0, entity, 0.1) : 0.1;
        int flags = args.Count > 1 ? args.EvalInt(1, entity, 1) : 1; // FTF_REMOVE default
        ApplyFadeOut(entity, step, flags);
    }

    private static void ZD_SetScale(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        double sx = args.EvalDouble(0, entity, 1.0);
        double sy = args.Count > 1 ? args.EvalDouble(1, entity, sx) : sx;
        entity.Scale = (sx, sy);
    }

    private static void ZD_SetTranslucent(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.Alpha = (float)Math.Clamp(args.EvalDouble(0, entity, 1.0), 0.0, 1.0);
        int style = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        entity.RenderStyle = style switch
        {
            1 => RenderStyle.Add,
            2 => RenderStyle.Fuzzy,
            _ => entity.Alpha < 1f ? RenderStyle.Translucent : RenderStyle.Normal
        };
    }

    private static void ZD_RadiusQuake(Entity entity)
    {
        var args = GetActionArgs(entity);
        int intensity = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        int duration = args.Count > 1 ? args.EvalInt(1, entity, 10) : 10;
        int damrad = args.Count > 2 ? args.EvalInt(2, entity, 0) * 64 : 0;
        int tremrad = args.Count > 3 ? args.EvalInt(3, entity, 8) * 64 : 512;
        if (duration > 0)
            WorldStatic.World.SpecialManager.AddSpecial(new QuakeSpecial(WorldStatic.World, intensity, duration, damrad, tremrad, entity, "world/quake"));
    }

    private static void ZD_Quake(Entity entity)
    {
        var args = GetActionArgs(entity);
        int intensity = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        int duration = args.Count > 1 ? args.EvalInt(1, entity, 10) : 10;
        int damrad = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        int tremrad = args.Count > 3 ? args.EvalInt(3, entity, 512) : 512;
        string sound = args.Count > 4 ? NormalizeOptionalSound(args.GetString(4)) : "world/quake";
        if (duration > 0)
            WorldStatic.World.SpecialManager.AddSpecial(new QuakeSpecial(WorldStatic.World, intensity, duration, damrad, tremrad, entity, sound));
    }

    private static void ZD_QuakeEx(Entity entity)
    {
        var args = GetActionArgs(entity);
        int ix = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        int iy = args.Count > 1 ? args.EvalInt(1, entity, ix) : ix;
        int iz = args.Count > 2 ? args.EvalInt(2, entity, ix) : ix;
        int duration = args.Count > 3 ? args.EvalInt(3, entity, 10) : 10;
        int damrad = args.Count > 4 ? args.EvalInt(4, entity, 0) : 0;
        int tremrad = args.Count > 5 ? args.EvalInt(5, entity, 512) : 512;
        string sound = args.Count > 6 ? NormalizeOptionalSound(args.GetString(6)) : "world/quake";
        int intensity = Math.Max(ix, Math.Max(iy, iz));
        if (duration > 0 && intensity > 0)
            WorldStatic.World.SpecialManager.AddSpecial(new QuakeSpecial(WorldStatic.World, intensity, duration, damrad, tremrad, entity, sound));
    }

    private static void ZD_RadiusThrust(Entity entity)
    {
        var args = GetActionArgs(entity);
        int force = args.Count > 0 ? args.EvalInt(0, entity, 128) : 128;
        int distance = args.Count > 1 ? args.EvalInt(1, entity, force) : force;
        if (distance <= 0)
            distance = Math.Max(1, Math.Abs(force));
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 1) : 1; // RTF_AFFECTSOURCE default
        int fullDist = args.Count > 3 ? args.EvalInt(3, entity, 0) : 0;

        bool affectSource = (flags & 1) != 0;
        bool notMissile = (flags & 4) != 0;
        bool thrustZ = (flags & 8) != 0;

        Entity? source = (!notMissile && entity.Flags.Missile()) ? (entity.Owner() ?? entity) : entity;

        var world = WorldStatic.World;
        var bm = world.Blockmap;
        var entities = WorldStatic.DataCache.Entities;
        var candidates = WorldStatic.DataCache.GetEntityList();
        try
        {
            double distSq = (double)distance * distance;
            var it = bm.CreateBoxIteration(entity.Position.X, entity.Position.Y, distance);
            int checkCounter = ++WorldStatic.CheckCounter;
            for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
            {
                int rowOffset = by * it.Width;
                for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
                {
                    ref var block = ref bm.Entities[rowOffset + bx];
                    var indices = block.EntityIndices;
                    for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                    {
                        var target = entities[indices[i]];
                        if (target.BlockmapCount == checkCounter)
                            continue;
                        target.BlockmapCount = checkCounter;
                        if (target.IsDisposed || !target.Flags.Shootable() || (target.ZDoomFlags & ZDoomEntityFlags.DontThrust) != 0)
                            continue;
                        if (!affectSource && (ReferenceEquals(target, entity) || ReferenceEquals(target, source)))
                            continue;
                        double dx = target.Position.X - entity.Position.X;
                        double dy = target.Position.Y - entity.Position.Y;
                        if (dx * dx + dy * dy >= distSq)
                            continue;
                        candidates.Add(target);
                    }
                }
            }

            for (int i = 0; i < candidates.Length; i++)
            {
                var target = candidates.Data[i];
                if (target.IsDisposed)
                    continue;
                double dx = target.Position.X - entity.Position.X;
                double dy = target.Position.Y - entity.Position.Y;
                double dz = (target.Position.Z + target.Height * 0.5) - (entity.Position.Z + entity.Height * 0.5);
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist >= distance)
                    continue;

                if (!world.CheckLineOfSight(entity, target))
                    continue;

                double scale = dist <= fullDist ? 1.0 : (1.0 - (dist - fullDist) / Math.Max(1.0, distance - fullDist));
                double mass = Math.Max(1.0, target.Properties.Mass);
                double thrust = force * scale * 12.5 / mass;
                double ang = dist > 0.001 ? Math.Atan2(dy, dx) : entity.AngleRadians;
                target.Velocity.X += Math.Cos(ang) * thrust;
                target.Velocity.Y += Math.Sin(ang) * thrust;
                if (thrustZ)
                {
                    double dist3d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (dist3d > 0.001)
                        target.Velocity.Z += (dz / dist3d) * thrust;
                }
            }
        }
        finally
        {
            WorldStatic.DataCache.FreeEntityList(candidates);
        }
    }

    private static void ZD_ChangeVelocity(Entity entity)
    {
        var args = GetActionArgs(entity);
        double vx = args.Count > 0 ? args.EvalDouble(0, entity, 0.0) : 0.0;
        double vy = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        double vz = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) : 0.0;
        int flags = args.Count > 3 ? args.EvalInt(3, entity, 0) : 0;
        Entity? target = args.Count > 4 ? ResolveDecoratePointer(entity, args.EvalInt(4, entity, 0)) : entity;
        if (target == null || target.IsDisposed)
            return;

        bool relative = (flags & 1) != 0; // CVF_RELATIVE
        bool replace = (flags & 2) != 0;  // CVF_REPLACE

        double nx = vx, ny = vy;
        if (relative)
        {
            double ca = Math.Cos(target.AngleRadians), sa = Math.Sin(target.AngleRadians);
            nx = ca * vx + sa * vy;
            ny = sa * vx - ca * vy;
        }

        if (replace)
            target.Velocity = new Vec3D(nx, ny, vz);
        else
            target.Velocity += new Vec3D(nx, ny, vz);
    }

    private static void ZD_ScaleVelocity(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        double scale = args.EvalDouble(0, entity, 1.0);
        Entity? target = args.Count > 1 ? ResolveDecoratePointer(entity, args.EvalInt(1, entity, 0)) : entity;
        if (target != null && !target.IsDisposed)
            target.Velocity *= scale;
    }

    private static void ZD_SeekerMissile(Entity entity)
    {
        var args = GetActionArgs(entity);
        double threshold = (args.Count > 0 ? args.EvalDouble(0, entity, 90.0) : 90.0) * DegToRad;
        double maxTurn = (args.Count > 1 ? args.EvalDouble(1, entity, 90.0) : 90.0) * DegToRad;
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        int chance = args.Count > 3 ? args.EvalInt(3, entity, 50) : 50;
        double maxBlocks = args.Count > 4 ? args.EvalDouble(4, entity, 10.0) : 10.0;

        var tracer = entity.Tracer();
        if ((tracer == null || tracer.IsDisposed || tracer.IsDead()) && (flags & 1) != 0) // SMF_LOOK
        {
            if (WorldStatic.Random.NextByte() < chance)
            {
                double maxDist = maxBlocks * 128.0;
                double bestDist = maxDist * maxDist;
                Entity? best = null;
                var owner = entity.Owner();
                var world = WorldStatic.World;
                var bm = world.Blockmap;
                var entities = WorldStatic.DataCache.Entities;
                var candidates = WorldStatic.DataCache.GetEntityList();
                try
                {
                    var it = bm.CreateBoxIteration(entity.Position.X, entity.Position.Y, maxDist);
                    int checkCounter = ++WorldStatic.CheckCounter;
                    for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
                    {
                        int rowOffset = by * it.Width;
                        for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
                        {
                            ref var block = ref bm.Entities[rowOffset + bx];
                            var indices = block.EntityIndices;
                            for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                            {
                                var cand = entities[indices[i]];
                                if (cand.BlockmapCount == checkCounter)
                                    continue;
                                cand.BlockmapCount = checkCounter;
                                if (cand.IsDisposed || cand.IsDead() || !cand.Flags.Shootable() || (!cand.Flags.IsMonster() && !cand.IsPlayer))
                                    continue;
                                if (ReferenceEquals(cand, owner) || ReferenceEquals(cand, entity))
                                    continue;
                                if (owner != null && owner.IsFriend(cand))
                                    continue;
                                double dx = cand.Position.X - entity.Position.X;
                                double dy = cand.Position.Y - entity.Position.Y;
                                if (dx * dx + dy * dy < bestDist)
                                    candidates.Add(cand);
                            }
                        }
                    }

                    for (int i = 0; i < candidates.Length; i++)
                    {
                        var cand = candidates.Data[i];
                        if (cand.IsDisposed)
                            continue;
                        double dx = cand.Position.X - entity.Position.X;
                        double dy = cand.Position.Y - entity.Position.Y;
                        double d2 = dx * dx + dy * dy;
                        if (d2 < bestDist && world.CheckLineOfSight(entity, cand))
                        {
                            bestDist = d2;
                            best = cand;
                        }
                    }
                }
                finally
                {
                    WorldStatic.DataCache.FreeEntityList(candidates);
                }
                if (best != null)
                {
                    entity.SetTracer(best);
                    tracer = best;
                }
            }
        }

        if (tracer == null || tracer.IsDisposed || tracer.IsDead())
            return;

        double targetAngle = entity.Position.Angle(tracer.Position);
        double diff = targetAngle - entity.AngleRadians;
        while (diff > Math.PI) diff -= MathHelper.TwoPi;
        while (diff < -Math.PI) diff += MathHelper.TwoPi;

        if (Math.Abs(diff) <= threshold)
            entity.AngleRadians = MathHelper.GetPositiveAngle(targetAngle);
        else
            entity.AngleRadians = MathHelper.GetPositiveAngle(entity.AngleRadians + Math.Clamp(diff, -maxTurn, maxTurn));

        double speed = (flags & 4) != 0 // SMF_CURSPEED
            ? entity.Velocity.Length()
            : Math.Max(entity.Properties.MissileMovementSpeed, entity.Velocity.XY.Length());
        if (speed <= 0)
            return;

        double distXY = Math.Max(1.0, entity.Position.XY.Distance(tracer.Position.XY));
        double targetZ = tracer.Position.Z + tracer.Height * 0.5;
        double dz = targetZ - (entity.Position.Z + entity.Height * 0.5);
        if ((flags & 2) != 0) // SMF_PRECISE
        {
            double pitch = Math.Atan2(dz, distXY);
            entity.Velocity = Vec3D.UnitSphere(entity.AngleRadians, pitch) * speed;
        }
        else
        {
            entity.Velocity.X = Math.Cos(entity.AngleRadians) * speed;
            entity.Velocity.Y = Math.Sin(entity.AngleRadians) * speed;
            double slope = dz / (distXY / speed);
            entity.Velocity.Z = Math.Clamp(slope, -speed * 0.5, speed * 0.5);
        }
    }

    private static void ZD_DropItem(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string itemName = args.GetString(0);
        int amount = args.Count > 1 ? args.EvalInt(1, entity, -1) : -1;
        int chance = args.Count > 2 ? args.EvalInt(2, entity, 256) : 256;
        if (chance < 256 && (chance <= 0 || WorldStatic.Random.NextByte() >= chance))
            return;

        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(itemName);
        if (def == null)
            return;

        var pos = entity.Position;
        if (!def.Flags.IsMonster())
            pos.Z += Math.Min(16.0, entity.Height * 0.5);

        var spawned = WorldStatic.EntityManager.Create(def, pos, 0, entity.AngleRadians, 0, default);
        if (spawned == null)
            return;
        if (amount > 0)
            spawned.ScriptDropAmount = amount;
        if (!def.Flags.IsMonster())
        {
            spawned.Flags.SetDropped();
            spawned.Velocity.X = (WorldStatic.Random.NextByte() - 128) / 128.0;
            spawned.Velocity.Y = (WorldStatic.Random.NextByte() - 128) / 128.0;
            spawned.Velocity.Z = 5.0 + (WorldStatic.Random.NextByte() % 4);
        }
        spawned.SetOwner(entity);
    }

    private static void ZD_StopSound(Entity entity)
    {
        var args = GetActionArgs(entity);
        int slot = args.Count > 0 ? args.EvalInt(0, entity, 2) : 2; // CHAN_VOICE default per ZDoom/GZDoom
        WorldStatic.SoundManager.StopSoundBySource(entity, NormalizeChannelId(slot, stripFlags: false), string.Empty);
    }

    private static void ZD_StopAllSounds(Entity entity)
    {
        WorldStatic.SoundManager.StopAllSoundsBySource(entity);
    }

    private static void ZD_Stop(Entity entity)
    {
        entity.Velocity = Vec3D.Zero;
    }

    internal static bool IsHazardousMissileAction(ActionFunction? action) =>
        action == A_Explode || action == ZD_RadiusThrust || action == ZD_Blast;

    private static void ZD_CheckProximity(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 3)
            return;

        string className = args.GetString(1);
        double distance = Math.Max(0.0, args.EvalDouble(2, entity, 0.0));
        int reqCount = args.Count > 3 ? args.EvalInt(3, entity, 1) : 1;
        int flags = args.Count > 4 ? args.EvalInt(4, entity, 0) : 0;
        Entity? origin = args.Count > 5 ? ResolveDecoratePointer(entity, args.EvalInt(5, entity, 0)) : entity;
        if (origin == null || origin.IsDisposed)
            return;

        bool setTarget = (flags & 1024) != 0;
        bool setMaster = (flags & 2048) != 0;
        bool setTracer = (flags & 4096) != 0;

        if (WorldStatic.World.CheckProximity(origin, className, distance, reqCount, flags, out var closest))
        {
            if (closest != null)
            {
                if (setTarget) entity.SetTarget(closest);
                if (setMaster) entity.SetMaster(closest);
                if (setTracer) entity.SetTracer(closest);
            }
            RequestStateJump(entity, args, 0);
        }
    }

    private static void ZD_CheckSight(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        var player = WorldStatic.World.Player;
        if (player == null || player.IsDisposed || !WorldStatic.World.CheckLineOfSight(entity, player))
            RequestStateJump(entity, args, 0);
    }

    private static void ZD_CheckFlag(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        string flag = args.GetString(0);
        Entity? target = args.Count > 2 ? ResolveDecoratePointer(entity, args.EvalInt(2, entity, 0)) : entity;
        if (target != null && !target.IsDisposed && CheckDecorateFlag(target, flag))
            RequestStateJump(entity, args, 1);
    }

    internal static bool EvalCheckFloor(Entity entity) =>
        entity.OnGround || entity.Position.Z <= entity.HighestFloorZ + 0.5;

    private static void ZD_CheckFloor(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        if (EvalCheckFloor(entity))
            RequestStateJump(entity, args, 0);
    }

    internal static bool EvalCheckCeiling(Entity entity) =>
        entity.Position.Z + entity.Height >= entity.LowestCeilingZ - 0.5;

    private static void ZD_CheckCeiling(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        if (EvalCheckCeiling(entity))
            RequestStateJump(entity, args, 0);
    }

    internal static bool EvalCheckRange(Entity entity, FrameArgs args)
    {
        if (args.Count < 1)
            return false;
        double dist = args.EvalDouble(0, entity, 0.0);
        var player = WorldStatic.World.Player;
        return player != null && entity.Position.Distance(player.Position) > dist;
    }

    private static void ZD_CheckRange(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        if (EvalCheckRange(entity, args))
            RequestStateJump(entity, args, 1);
    }

    private static void ZD_LowGravity(Entity entity)
    {
        entity.Flags.SetNoGravity(false);
        entity.Gravity = entity.Properties.Gravity > 0 ? 0.125 / entity.Properties.Gravity : 0.125;
    }
    private static void ZD_NoGravity(Entity entity) => entity.Flags.SetNoGravity(true);
    private static void ZD_Gravity(Entity entity)
    {
        entity.Flags.SetNoGravity(false);
        entity.Gravity = entity.Properties.Gravity > 0 ? 1.0 / entity.Properties.Gravity : 1.0;
    }
    private static void ZD_SetGravity(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.Gravity = args.EvalDouble(0, entity, 1.0);
    }
    private static void ZD_SetSolid(Entity entity) => entity.World.PhysicsManager.SetSolidDynamic(entity, true);
    private static void ZD_UnSetSolid(Entity entity) { entity.Flags.SetSolid(false); entity.SyncBlockmapPhysicsState(); }
    private static void ZD_SetShootable(Entity entity) { entity.Flags.SetShootable(true); entity.SyncBlockmapPhysicsState(); }
    private static void ZD_UnSetShootable(Entity entity) { entity.Flags.SetShootable(false); entity.SyncBlockmapPhysicsState(); }
    private static void ZD_SetInvulnerable(Entity entity) => entity.Flags.SetInvulnerable(true);
    private static void ZD_UnSetInvulnerable(Entity entity) => entity.Flags.SetInvulnerable(false);
    private static void ZD_SetFloat(Entity entity) => entity.Flags.SetFloat(true);
    private static void ZD_UnSetFloat(Entity entity) => entity.Flags.SetFloat(false);
    private static void ZD_HideThing(Entity entity) => entity.Flags.SetInvisible(true);
    private static void ZD_UnHideThing(Entity entity) => entity.Flags.SetInvisible(false);
    private static void ZD_ClearTarget(Entity entity) => entity.SetTarget(null);

    private static void ZD_ScreamAndUnblock(Entity entity)
    {
        A_Scream(entity);
        A_NoBlocking(entity);
    }

    private static void ZD_ActiveAndUnblock(Entity entity)
    {
        if (!string.IsNullOrEmpty(entity.Properties.ActiveSound))
            WorldStatic.SoundManager.CreateSoundOn(entity, entity.Properties.ActiveSound, new SoundParams(entity));
        A_NoBlocking(entity);
    }

    internal static void ZD_Wander(Entity entity)
    {
        var args = GetActionArgs(entity);
        int flags = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        A_Wander(entity, flags);
    }

    private static void ZD_Countdown(Entity entity)
    {
        if (--entity.ReactionTime <= 0)
            entity.Kill(null);
    }

    private static void ZD_SetRenderStyle(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.Alpha = (float)Math.Clamp(args.EvalDouble(0, entity, 1.0), 0.0, 1.0);
        if (args.Count > 1)
        {
            int style = args.EvalInt(1, entity, 1);
            entity.RenderStyle = style switch
            {
                0 => RenderStyle.None,
                2 or 4 or 68 => RenderStyle.Fuzzy,
                5 or 67 => RenderStyle.Stencil,
                64 or 3 => RenderStyle.Translucent,
                65 => RenderStyle.Add,
                66 => RenderStyle.Shaded,
                69 => RenderStyle.Subtract,
                70 => RenderStyle.AddStencil,
                71 => RenderStyle.AddShaded,
                _ => RenderStyle.Normal
            };
        }
    }

    private static void ZD_FadeTo(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        float targetAlpha = (float)Math.Clamp(args.EvalDouble(0, entity, 0.0), 0.0, 1.0);
        float amount = (float)Math.Max(0.001, args.EvalDouble(1, entity, 0.1));
        bool remove = args.Count > 2 && args.EvalBool(2, entity, false);

        if (entity.Alpha > targetAlpha)
            entity.Alpha = Math.Max(targetAlpha, entity.Alpha - amount);
        else if (entity.Alpha < targetAlpha)
            entity.Alpha = Math.Min(targetAlpha, entity.Alpha + amount);

        if (entity.RenderStyle == RenderStyle.Normal && entity.Alpha < 1f)
            entity.RenderStyle = RenderStyle.Translucent;

        if (remove && Math.Abs(entity.Alpha - targetAlpha) < 0.001f)
            WorldStatic.EntityManager.Destroy(entity);
    }

    private static void ZD_FadeIn(Entity entity)
    {
        var args = GetActionArgs(entity);
        float step = args.Count > 0 ? (float)args.EvalDouble(0, entity, 0.1) : 0.1f;
        if (step > 0f)
            entity.Alpha = Math.Min(1f, entity.Alpha + step);
        if (entity.RenderStyle == RenderStyle.Normal && entity.Alpha < 1f)
            entity.RenderStyle = RenderStyle.Translucent;
    }

    private static void ZD_RadiusGive(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 3)
            return;
        string itemName = args.GetString(0);
        double dist = Math.Max(0.0, args.EvalDouble(1, entity, 0.0));
        int flags = args.EvalInt(2, entity, 0);
        int amount = args.Count > 3 ? args.EvalInt(3, entity, 1) : 1;
        if (amount <= 0)
            amount = 1;

        bool giveSelf = (flags & 1) != 0;
        bool players = (flags & 2) != 0;
        bool monsters = (flags & 4) != 0;
        bool objects = (flags & 8) != 0;
        bool corpses = (flags & 32) != 0;
        bool noTarget = (flags & 64) != 0;
        bool noTracer = (flags & 128) != 0;
        bool noMaster = (flags & 256) != 0;
        bool cube = (flags & 512) != 0;
        bool noSight = (flags & 1024) != 0;
        bool missiles = (flags & 2048) != 0;

        double distSq = dist * dist;
        var world = WorldStatic.World;
        var targetRef = noTarget ? entity.Target() : null;
        var tracerRef = noTracer ? entity.Tracer() : null;
        var masterRef = noMaster ? entity.Master() : null;

        bool MatchesRadiusGive(Entity other)
        {
            if (other.IsDisposed)
                return false;
            if (!giveSelf && ReferenceEquals(other, entity))
                return false;
            if (noTarget && ReferenceEquals(other, targetRef)) return false;
            if (noTracer && ReferenceEquals(other, tracerRef)) return false;
            if (noMaster && ReferenceEquals(other, masterRef)) return false;

            bool kindOk = (players && other.IsPlayer) ||
                          (monsters && other.Flags.IsMonster() && !other.IsDead()) ||
                          (corpses && other.Flags.Corpse()) ||
                          (missiles && other.Flags.Missile()) ||
                          (objects && !other.IsPlayer && !other.Flags.IsMonster() && !other.Flags.Missile());
            if (!kindOk)
                return false;

            double dx = Math.Abs(other.Position.X - entity.Position.X);
            double dy = Math.Abs(other.Position.Y - entity.Position.Y);
            if (cube)
                return dx <= dist && dy <= dist;
            return dx * dx + dy * dy <= distSq;
        }

        var recipients = WorldStatic.DataCache.GetEntityList();
        try
        {
            if (players && !monsters && !corpses && !missiles && !objects)
            {
                var playerList = WorldStatic.EntityManager.Players;
                for (int i = 0; i < playerList.Count; i++)
                {
                    if (MatchesRadiusGive(playerList[i]))
                        recipients.Add(playerList[i]);
                }
                var dolls = WorldStatic.EntityManager.VoodooDolls;
                for (int i = 0; i < dolls.Count; i++)
                {
                    if (MatchesRadiusGive(dolls[i]))
                        recipients.Add(dolls[i]);
                }
            }
            else if (dist > 0.0 && dist <= 4096.0 && WorldStatic.EntityManager.EntityCount > 64)
            {
                var bm = world.Blockmap;
                var entities = WorldStatic.DataCache.Entities;
                var it = bm.CreateBoxIteration(entity.Position.X, entity.Position.Y, dist);
                int checkCounter = ++WorldStatic.CheckCounter;

                if (giveSelf && entity.Flags.NoBlockmap() && MatchesRadiusGive(entity))
                {
                    entity.BlockmapCount = checkCounter;
                    recipients.Add(entity);
                }

                if (players)
                {
                    var playerList = WorldStatic.EntityManager.Players;
                    for (int i = 0; i < playerList.Count; i++)
                    {
                        var pl = playerList[i];
                        if (pl.Flags.NoBlockmap() && pl.BlockmapCount != checkCounter && MatchesRadiusGive(pl))
                        {
                            pl.BlockmapCount = checkCounter;
                            recipients.Add(pl);
                        }
                    }
                }

                for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
                {
                    int rowOffset = by * it.Width;
                    for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
                    {
                        ref var block = ref bm.Entities[rowOffset + bx];
                        var indices = block.EntityIndices;
                        for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                        {
                            var other = entities[indices[i]];
                            if (other.BlockmapCount == checkCounter)
                                continue;
                            other.BlockmapCount = checkCounter;
                            if (MatchesRadiusGive(other))
                                recipients.Add(other);
                        }
                    }
                }
            }
            else
            {
                for (var other = WorldStatic.EntityManager.Head; other != null; other = other.Next)
                {
                    if (MatchesRadiusGive(other))
                        recipients.Add(other);
                }
            }

            for (int i = 0; i < recipients.Length; i++)
            {
                var other = recipients.Data[i];
                if (other.IsDisposed)
                    continue;
                if (!noSight && !world.CheckLineOfSight(entity, other))
                    continue;
                GiveActorInventory(other, itemName, amount);
            }
        }
        finally
        {
            WorldStatic.DataCache.FreeEntityList(recipients);
        }
    }

    private static void ZD_SetSpeed(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        double spd = Math.Max(0.0, args.EvalDouble(0, entity, 0.0));
        if (entity.PlayerObj != null)
            entity.PlayerObj.ScriptSpeedMultiplier = spd;
        else
        {
            entity.ScriptSpeedOverride = spd;
            entity.MonsterMovementSpeed = spd;
        }
    }

    private static void ZD_SetSpecies(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.ScriptSpecies = args.GetString(0);
    }

    private static void ZD_SetMugshotState(Entity entity)
    {
        var player = ResolveActionPlayer(entity);
        var args = GetActionArgs(entity);
        if (player != null && args.Count > 0)
            player.StatusBar.SetMugshotState(args.GetString(0));
    }

    private static void ZD_SetAngle(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        double deg = args.EvalDouble(0, entity, 0.0);
        int flags = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        Entity? target = args.Count > 2 ? ResolveDecoratePointer(entity, args.EvalInt(2, entity, 0)) : entity;
        if (target != null && !target.IsDisposed)
            target.SetInterpolatedAngle(MathHelper.GetPositiveAngle(deg * DegToRad), interpolate: (flags & 2) != 0);
    }

    private static void ZD_SetPitch(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        double deg = args.EvalDouble(0, entity, 0.0);
        int flags = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        Entity? target = args.Count > 2 ? ResolveDecoratePointer(entity, args.EvalInt(2, entity, 0)) : entity;
        if (target != null && !target.IsDisposed)
            target.SetInterpolatedPitch(Math.Clamp(-deg * DegToRad, -1.45, 1.45), interpolate: (flags & 2) != 0);
    }

    private static void ZD_SetRoll(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        double deg = args.EvalDouble(0, entity, 0.0);
        int flags = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        Entity? target = args.Count > 2 ? ResolveDecoratePointer(entity, args.EvalInt(2, entity, 0)) : entity;
        if (target != null && !target.IsDisposed)
            target.SetInterpolatedRoll(deg * DegToRad, interpolate: (flags & 2) != 0);
    }

    private static void ZD_SetSize(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
        {
            double r = args.EvalDouble(0, entity, -1.0);
            if (r >= 0) entity.Radius = r;
        }
        if (args.Count > 1)
        {
            double h = args.EvalDouble(1, entity, -1.0);
            if (h >= 0) entity.Height = h;
        }
    }

    private static void ZD_SetInventory(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        string itemName = args.GetString(0);
        int amount = Math.Max(0, args.EvalInt(1, entity, 0));
        Entity? target = args.Count > 2 ? ResolveDecoratePointer(entity, args.EvalInt(2, entity, 0)) : entity;
        if (target == null || target.IsDisposed)
            return;
        int cur = CountActorInventory(target, itemName);
        if (amount > cur)
            GiveActorInventory(target, itemName, amount - cur);
        else if (amount < cur)
            TakeActorInventory(target, itemName, cur - amount);
    }

    private static void ZD_SetAmmoCapacity(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        string ammoName = args.GetString(0);
        int amount = Math.Max(0, args.EvalInt(1, entity, 0));
        Entity? target = args.Count > 2 ? ResolveDecoratePointer(entity, args.EvalInt(2, entity, 0)) : entity;
        if (target?.PlayerObj is not Player player || player.IsDisposed)
            return;
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(ammoName);
        if (def != null)
            player.SetAmmoCapacity(def, amount);
    }

    internal static bool EvalJumpIfTargetInLOS(Entity entity, FrameArgs args)
    {
        if (args.Count == 0)
            return false;
        double fov = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        double maxDist = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        double closeDist = args.Count > 4 ? args.EvalDouble(4, entity, 0.0) : 0.0;

        bool noSight = (flags & 2) != 0;          // JLOSF_NOSIGHT
        bool closeNoFov = (flags & 4) != 0;       // JLOSF_CLOSENOFOV
        bool closeNoSight = (flags & 8) != 0;     // JLOSF_CLOSENOSIGHT
        bool closeNoJump = (flags & 16) != 0;     // JLOSF_CLOSENOJUMP
        bool deadNoJump = (flags & 32) != 0;      // JLOSF_DEADNOJUMP
        bool checkMaster = (flags & 64) != 0;     // JLOSF_CHECKMASTER
        bool targetLos = (flags & 128) != 0;      // JLOSF_TARGETLOS
        bool flipFov = (flags & 256) != 0;        // JLOSF_FLIPFOV
        bool allyNoJump = (flags & 512) != 0;     // JLOSF_ALLYNOJUMP
        bool combatantOnly = (flags & 1024) != 0; // JLOSF_COMBATANTONLY
        bool noAutoAim = (flags & 2048) != 0;     // JLOSF_NOAUTOAIM
        bool checkTracer = (flags & 4096) != 0;   // JLOSF_CHECKTRACER

        Entity? target;
        if (checkMaster)
        {
            target = entity.Master();
        }
        else if (checkTracer)
        {
            target = entity.Tracer();
        }
        else if (entity.PlayerObj != null)
        {
            double traceDist = maxDist > 0 ? maxDist : Constants.ZDoomPlayerShootDistance;
            if (noAutoAim || !WorldStatic.World.Config.Game.AutoAim)
            {
                target = WorldStatic.World.FireHitscan(
                    entity, entity.AngleRadians, entity.PitchRadians, traceDist, Constants.HitscanTestDamage);
            }
            else
            {
                target = entity.PlayerObj.CrosshairTarget.Get()
                    ?? WorldStatic.World.FireHitscan(
                        entity, entity.AngleRadians, entity.PitchRadians, traceDist, Constants.HitscanTestDamage);
            }
            if (target != null && (target.IsDisposed || !target.Flags.Shootable()))
                target = null;
        }
        else
        {
            target = entity.Target();
        }

        if (target == null || target.IsDisposed)
            return false;
        if (deadNoJump && target.IsDead())
            return false;
        if (allyNoJump && entity.IsFriend(target))
            return false;
        if (combatantOnly && !target.IsPlayer && !target.Flags.IsMonster())
            return false;

        double dist = entity.Position.Distance(target.Position);
        if (maxDist > 0 && dist > maxDist)
            return false;

        bool isClose = closeDist > 0 && dist <= closeDist;
        if (isClose && closeNoJump)
            return false;

        Entity observer = targetLos ? target : entity;
        Entity observed = targetLos ? entity : target;

        if (fov > 0 && fov < 360.0 && !(isClose && closeNoFov))
        {
            double angTo = observer.Position.Angle(observed.Position);
            double diff = Math.Abs(MathHelper.GetNormalAngle(angTo - observer.AngleRadians)) * (180.0 / Math.PI);
            bool inFov = diff <= fov * 0.5;
            if (flipFov ? inFov : !inFov)
                return false;
        }

        if (!(noSight || (isClose && closeNoSight)) && !WorldStatic.World.CheckLineOfSight(observer, observed))
            return false;

        return true;
    }

    private static void ZD_JumpIfTargetInLOS(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (EvalJumpIfTargetInLOS(entity, args))
            RequestStateJump(entity, args, 0);
    }

    private static void ZD_JumpIfTargetInsideMeleeRange(Entity entity)
    {
        var args = GetActionArgs(entity);
        var target = entity.Target();
        if (args.Count > 0 && target != null && !target.IsDisposed && entity.InMeleeRange(target))
            RequestStateJump(entity, args, 0);
    }

    private static void ZD_JumpIfTargetOutsideMeleeRange(Entity entity)
    {
        var args = GetActionArgs(entity);
        var target = entity.Target();
        if (args.Count > 0 && (target == null || target.IsDisposed || !entity.InMeleeRange(target)))
            RequestStateJump(entity, args, 0);
    }

    internal static bool EvalJumpIfMasterCloser(Entity entity, FrameArgs args)
    {
        var master = entity.Master();
        return args.Count >= 1 && master != null && !master.IsDisposed &&
            entity.Position.Distance(master.Position) <= args.EvalDouble(0, entity, 0.0);
    }

    private static void ZD_JumpIfMasterCloser(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count >= 2 && EvalJumpIfMasterCloser(entity, args))
            RequestStateJump(entity, args, 1);
    }

    internal static bool EvalJumpIfTracerCloser(Entity entity, FrameArgs args)
    {
        var tracer = entity.Tracer();
        return args.Count >= 1 && tracer != null && !tracer.IsDisposed &&
            entity.Position.Distance(tracer.Position) <= args.EvalDouble(0, entity, 0.0);
    }

    private static void ZD_JumpIfTracerCloser(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count >= 2 && EvalJumpIfTracerCloser(entity, args))
            RequestStateJump(entity, args, 1);
    }

    private static void ZD_FaceMaster(Entity entity)
    {
        var master = entity.Master();
        if (master != null && !master.IsDisposed)
            entity.AngleRadians = entity.Position.Angle(master.Position);
    }

    private static void ZD_FaceTracer(Entity entity)
    {
        var tracer = entity.Tracer();
        if (tracer != null && !tracer.IsDisposed)
            entity.AngleRadians = entity.Position.Angle(tracer.Position);
    }

    private static void ZD_KillTarget(Entity entity)
    {
        var target = entity.Target();
        if (target != null && !target.IsDisposed && !target.IsDead())
            target.Kill(entity);
    }

    private static void ZD_RemoveTarget(Entity entity)
    {
        var target = entity.Target();
        if (target != null && !target.IsDisposed && !target.IsPlayer)
            WorldStatic.EntityManager.Destroy(target);
    }

    private static void ZD_Remove(Entity entity)
    {
        var args = GetActionArgs(entity);
        Entity? target = args.Count > 0 ? ResolveDecoratePointer(entity, args.EvalInt(0, entity, 0)) : entity;
        if (target != null && !target.IsDisposed && !target.IsPlayer)
            WorldStatic.EntityManager.Destroy(target);
    }

    private static void ZD_Die(Entity entity)
    {
        if (!entity.IsDisposed && !entity.IsDead())
            entity.Kill(null);
    }

    private static void ZD_Warp(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 4)
            return;
        int ptr = args.EvalInt(0, entity, 0);
        double xofs = args.EvalDouble(1, entity, 0.0);
        double yofs = args.EvalDouble(2, entity, 0.0);
        double zofs = args.EvalDouble(3, entity, 0.0);
        double angleDeg = args.Count > 4 ? args.EvalDouble(4, entity, 0.0) : 0.0;
        int flags = args.Count > 5 ? args.EvalInt(5, entity, 0) : 0;

        Entity? refActor = ResolveDecoratePointer(entity, ptr);
        if (refActor == null || refActor.IsDisposed)
            return;

        bool absOfs = (flags & 1) != 0;
        bool absAng = (flags & 2) != 0;
        bool useCallerAng = (flags & 4) != 0;
        bool noCheckPos = (flags & 8) != 0;
        bool interpolate = (flags & 16) != 0;
        bool stop = (flags & 128) != 0;
        bool toFloor = (flags & 256) != 0;
        bool testOnly = (flags & 512) != 0;
        bool absPos = (flags & 1024) != 0;
        bool movePtr = (flags & 4096) != 0;
        bool copyVelocity = (flags & 16384) != 0;
        bool copyPitch = (flags & 32768) != 0;

        double heightOffset = args.Count > 7 ? args.EvalDouble(7, entity, 0.0) : 0.0;
        double radiusOffset = args.Count > 8 ? args.EvalDouble(8, entity, 0.0) : 0.0;
        double pitchArg = args.Count > 9 ? args.EvalDouble(9, entity, 0.0) : 0.0;

        Entity mover = movePtr ? refActor : entity;
        Entity anchor = movePtr ? entity : refActor;

        double baseAng = absAng ? 0.0 : (useCallerAng ? entity.AngleRadians : anchor.AngleRadians);
        double newAng = MathHelper.GetPositiveAngle(baseAng + angleDeg * DegToRad);
        double ca = Math.Cos(newAng), sa = Math.Sin(newAng);

        double totalX = xofs + radiusOffset * anchor.Radius;
        double totalZ = zofs + heightOffset * anchor.Height;
        Vec3D newPos = absPos
            ? new Vec3D(totalX, yofs, totalZ)
            : absOfs
                ? new Vec3D(anchor.Position.X + totalX, anchor.Position.Y + yofs, anchor.Position.Z + totalZ)
                : new Vec3D(anchor.Position.X + ca * totalX + sa * yofs, anchor.Position.Y + sa * totalX - ca * yofs, anchor.Position.Z + totalZ);

        if (toFloor)
            newPos.Z = WorldStatic.World.ToSubsector(newPos.X, newPos.Y).Sector.Floor.Z + totalZ;

        if (!noCheckPos && WorldStatic.World.IsPositionBlocked(mover, newPos))
            return;

        if (!testOnly)
        {
            bool posChanged = mover.Position != newPos;
            bool angleChanged = mover.AngleRadians != newAng;
            mover.AngleRadians = newAng;
            bool pitchChanged = false;
            if (copyPitch)
            {
                double nextPitch = Math.Clamp(anchor.PitchRadians - pitchArg * DegToRad, -1.45, 1.45);
                pitchChanged = mover.PitchRadians != nextPitch;
                mover.PitchRadians = nextPitch;
            }
            else if (args.Count > 9)
            {
                double nextPitch = Math.Clamp(-pitchArg * DegToRad, -1.45, 1.45);
                pitchChanged = mover.PitchRadians != nextPitch;
                mover.PitchRadians = nextPitch;
            }
            if (stop)
                mover.Velocity = Vec3D.Zero;
            else if (copyVelocity)
                mover.Velocity = anchor.Velocity;

            if (posChanged)
            {
                if ((mover.ZDoomFlags & ZDoomEntityFlags.NoInteraction) != 0 &&
                    mover.Flags.NoBlockmap() && mover.Flags.NoClip() && mover.Flags.NoGravity() &&
                    mover.RenderBlock >= 0 && mover.Id >= 0)
                {
                    bool xyChanged = mover.Position.X != newPos.X || mover.Position.Y != newPos.Y;
                    mover.Position = newPos;
                    if (!interpolate)
                        mover.ResetInterpolation();
                    if (xyChanged)
                        WorldStatic.World.PhysicsManager.RelinkNoInteraction(mover, wake: false);
                }
                else
                {
                    mover.UnlinkFromWorld();
                    mover.Position = newPos;
                    if (!interpolate)
                        mover.ResetInterpolation();
                    WorldStatic.World.Link(mover);
                }
            }
            else if (!interpolate)
            {
                bool interpChanged = angleChanged || pitchChanged ||
                    mover.PrevPosition != mover.Position ||
                    mover.PrevAngleRadians != mover.AngleRadians ||
                    mover.PrevPitchRadians != mover.PitchRadians ||
                    mover.PrevRollRadians != mover.RollRadians;
                if (interpChanged)
                    mover.ResetInterpolation();
            }
        }

        if (args.Count > 6)
            RequestStateJump(entity, args, 6);
    }

    private static void ZD_RearrangePointers(Entity entity)
    {
        var args = GetActionArgs(entity);
        int newTargetSel = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        int newMasterSel = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        int newTracerSel = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;

        Entity? nt = newTargetSel == 0 ? entity.Target() : ResolveDecoratePointer(entity, newTargetSel);
        Entity? nm = newMasterSel == 0 ? entity.Master() : ResolveDecoratePointer(entity, newMasterSel);
        Entity? ntr = newTracerSel == 0 ? entity.Tracer() : ResolveDecoratePointer(entity, newTracerSel);
        entity.SetTarget(nt);
        entity.SetMaster(nm);
        entity.SetTracer(ntr);
    }

    private static void ZD_TransferPointer(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 4)
            return;
        Entity? src = ResolveDecoratePointer(entity, args.EvalInt(0, entity, 0));
        Entity? dst = ResolveDecoratePointer(entity, args.EvalInt(1, entity, 0));
        if (src == null || dst == null || src.IsDisposed || dst.IsDisposed)
            return;
        Entity? val = ResolveDecoratePointer(src, args.EvalInt(2, entity, 0));
        int dstField = args.EvalInt(3, entity, 2);
        if (dstField == 2) dst.SetTarget(val);
        else if (dstField == 4) dst.SetMaster(val);
        else if (dstField == 8) dst.SetTracer(val);
    }

    private static void ZD_SetBlend(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 3)
            return;
        string colorStr = args.GetString(0).Trim();
        float alpha = (float)Math.Clamp(args.EvalDouble(1, entity, 0.5), 0.0, 1.0);
        int tics = Math.Max(1, args.EvalInt(2, entity, 10));
        uint argb = Helion.ZScript.Runtime.ZScriptColor.Parse(colorStr);
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        WorldStatic.World.AcsExecutor.Hud.SetFade(r, g, b, alpha, 0f, tics / (double)Constants.TicksPerSecond);
    }

    private static void ZD_Overlay(Entity entity)
    {
        if (entity.PlayerObj == null)
            return;
        var weapon = entity.PlayerObj.AnimationWeapon ?? entity.PlayerObj.Weapon;
        if (weapon == null)
            return;
        var args = GetActionArgs(entity);
        int layer = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        string stateLabel = args.Count > 1 ? args.GetString(1) : string.Empty;
        bool noOverride = args.Count > 2 && args.EvalInt(2, entity, 0) != 0;
        weapon.SetOverlay(layer, stateLabel, noOverride);
    }

    private static void ZD_ThrustThing(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        int byteAngle = args.EvalInt(0, entity, 0);
        double force = args.EvalDouble(1, entity, 0.0);
        double rad = byteAngle * (2.0 * Math.PI / 256.0);
        entity.Velocity.X += Math.Cos(rad) * force;
        entity.Velocity.Y += Math.Sin(rad) * force;
    }

    private static void ZD_SetPlayerProperty(Entity entity)
    {
        var args = GetActionArgs(entity);
        int allPlayers = args.EvalInt(0, entity, 0);
        int set = args.EvalInt(1, entity, 0);
        int prop = args.EvalInt(2, entity, 0);
        WorldStatic.World.AcsExecutor.HandleSetPlayerProperty(entity, allPlayers, set, prop);
    }

    private static void ZD_ThingChangeTid(Entity entity)
    {
        var args = GetActionArgs(entity);
        int oldTid = args.EvalInt(0, entity, 0);
        int newTid = args.EvalInt(1, entity, 0);
        Helion.World.Special.Specials.ActionSpecials.ThingChangeTid(entity, WorldStatic.World, new Helion.Maps.Specials.SpecialArgs(oldTid, newTid, 0, 0, 0));
    }

    private static void ZD_ThingDestroy(Entity entity)
    {
        var args = GetActionArgs(entity);
        int tid = args.EvalInt(0, entity, 0);
        int extreme = args.EvalInt(1, entity, 0);
        int tag = args.EvalInt(2, entity, 0);
        if (tid == 0 && tag == 0)
        {
            int dmg = extreme != 0 ? 1000000 : Math.Max(entity.Health, 1);
            WorldStatic.World.DamageEntity(entity, entity, dmg, DamageType.Normal, Thrust.None);
            return;
        }
        Helion.World.Special.Specials.ActionSpecials.ThingDestroy(WorldStatic.World, new Helion.Maps.Specials.SpecialArgs(tid, extreme, tag, 0, 0));
    }

    private static void ZD_ThingRemove(Entity entity)
    {
        var args = GetActionArgs(entity);
        int tid = args.EvalInt(0, entity, 0);
        if (tid == 0)
        {
            if (entity.PlayerObj == null)
                WorldStatic.World.EntityManager.Destroy(entity);
            return;
        }

        List<Entity>? toRemove = null;
        for (var e = WorldStatic.World.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.ThingId == tid && e.PlayerObj == null && !e.IsDisposed)
            {
                toRemove ??= [];
                toRemove.Add(e);
            }
        }
        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++)
                WorldStatic.World.EntityManager.Destroy(toRemove[i]);
        }
    }

    private static void ZD_ThrustThingZ(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        double force = args.EvalDouble(1, entity, 0.0) * 0.25;
        bool down = args.Count > 2 && args.EvalInt(2, entity, 0) != 0;
        bool add = args.Count > 3 && args.EvalInt(3, entity, 0) != 0;
        double dz = down ? -force : force;
        entity.Velocity.Z = add ? entity.Velocity.Z + dz : dz;
    }

    // --- DECORATE Anonymous { ... } State Block Executor ---

    private enum DecorateAssignTarget : byte
    {
        UserVar = 0,
        VelX,
        VelY,
        VelZ,
        Angle,
        Pitch,
        Alpha,
        Health,
        UserArray,
        ActorFlag
    }

    private abstract class DecorateAnonNode;

    private sealed class DecorateCallNode(string fnName, ActionFunction? actionFunc, EntityFrame? syntheticFrame, FrameArgs parsedArgs) : DecorateAnonNode
    {
        public readonly string FnName = fnName;
        public readonly ActionFunction? ActionFunc = actionFunc;
        public readonly EntityFrame? SyntheticFrame = syntheticFrame;
        public readonly FrameArgs ParsedArgs = parsedArgs;
    }

    private sealed class DecorateAssignNode(DecorateAssignTarget target, string lhs, string op, string rhs, string? arrayName, string? indexExpr) : DecorateAnonNode
    {
        public readonly DecorateAssignTarget Target = target;
        public readonly string Lhs = lhs;
        public readonly string Op = op;
        public readonly string Rhs = rhs;
        public readonly string? ArrayName = arrayName;
        public readonly string? IndexExpr = indexExpr;
    }

    private sealed class DecorateReturnNode(bool isStateJump, bool isRelativeOffset, int relativeOffset, string? label, DecorateCallNode? returnCall) : DecorateAnonNode
    {
        public readonly bool IsStateJump = isStateJump;
        public readonly bool IsRelativeOffset = isRelativeOffset;
        public readonly int RelativeOffset = relativeOffset;
        public readonly string? Label = label;
        public readonly DecorateCallNode? ReturnCall = returnCall;
    }

    private sealed class DecorateIfChainNode((string? Cond, DecorateAnonNode[] Body)[] branches) : DecorateAnonNode
    {
        public readonly (string? Cond, DecorateAnonNode[] Body)[] Branches = branches;
    }

    private sealed class DecorateWhileNode(string cond, DecorateAnonNode[] body) : DecorateAnonNode
    {
        public readonly string Cond = cond;
        public readonly DecorateAnonNode[] Body = body;
    }

    private sealed class DecorateForNode(DecorateAnonNode? init, string? cond, DecorateAnonNode? step, DecorateAnonNode[] body) : DecorateAnonNode
    {
        public readonly DecorateAnonNode? Init = init;
        public readonly string? Cond = cond;
        public readonly DecorateAnonNode? Step = step;
        public readonly DecorateAnonNode[] Body = body;
    }

    private static void ExecuteDecorateAnonymousBlock(Entity entity)
    {
        var origFrame = GetActionFrame(entity);
        if (origFrame.CachedDecorateAnonBlock is not DecorateAnonNode[] nodes)
        {
            var args = origFrame.Args;
            if (args.Count == 0)
            {
                origFrame.CachedDecorateAnonBlock = Array.Empty<DecorateAnonNode>();
                return;
            }
            string code = args.GetString(0);
            if (string.IsNullOrWhiteSpace(code))
            {
                origFrame.CachedDecorateAnonBlock = Array.Empty<DecorateAnonNode>();
                return;
            }

            int pos = 0;
            nodes = ParseDecorateBlockRange(origFrame, WorldStatic.World.ArchiveCollection.EntityFrameTable, code, ref pos, code.Length);
            origFrame.CachedDecorateAnonBlock = nodes;
        }

        if (nodes.Length == 0)
            return;

        bool didReturn = false;
        ExecuteDecorateNodes(entity, nodes, ref didReturn);
    }

    private static void ExecuteDecorateNodes(Entity entity, DecorateAnonNode[] nodes, ref bool didReturn)
    {
        for (int i = 0; i < nodes.Length && !entity.IsDisposed && !didReturn; i++)
        {
            switch (nodes[i])
            {
                case DecorateCallNode call:
                    ExecuteCompiledDecorateCall(entity, call);
                    if (FrameState.PendingJumpFrameIndex >= 0)
                    {
                        didReturn = true;
                        return;
                    }
                    break;
                case DecorateAssignNode assign:
                    ExecuteCompiledDecorateAssign(entity, assign);
                    break;
                case DecorateIfChainNode ifChain:
                {
                    var branches = ifChain.Branches;
                    for (int b = 0; b < branches.Length; b++)
                    {
                        var (cond, body) = branches[b];
                        if (cond == null || FrameArgs.EvaluateExpression(cond, entity) != 0.0)
                        {
                            ExecuteDecorateNodes(entity, body, ref didReturn);
                            break;
                        }
                    }
                    break;
                }
                case DecorateWhileNode whileNode:
                {
                    int guard = 0;
                    while (guard++ < 256 && !entity.IsDisposed && !didReturn && FrameArgs.EvaluateExpression(whileNode.Cond, entity) != 0.0)
                        ExecuteDecorateNodes(entity, whileNode.Body, ref didReturn);
                    break;
                }
                case DecorateForNode forNode:
                {
                    if (forNode.Init != null)
                        ExecuteDecorateNodes(entity, [forNode.Init], ref didReturn);
                    int guard = 0;
                    while (guard++ < 256 && !entity.IsDisposed && !didReturn &&
                           (string.IsNullOrEmpty(forNode.Cond) || FrameArgs.EvaluateExpression(forNode.Cond, entity) != 0.0))
                    {
                        ExecuteDecorateNodes(entity, forNode.Body, ref didReturn);
                        if (!entity.IsDisposed && !didReturn && forNode.Step != null)
                            ExecuteDecorateNodes(entity, [forNode.Step], ref didReturn);
                    }
                    break;
                }
                case DecorateReturnNode ret:
                {
                    if (ret.IsStateJump)
                    {
                        if (ret.IsRelativeOffset)
                        {
                            int target = GetActionFrame(entity).MasterFrameIndex + ret.RelativeOffset;
                            if (target >= 0 && target < WorldStatic.Frames.Count)
                                FrameState.PendingJumpFrameIndex = target;
                        }
                        else if (!string.IsNullOrEmpty(ret.Label))
                        {
                            RequestStateJumpByLabel(GetActionDefinition(entity), ret.Label);
                        }
                    }
                    else if (ret.ReturnCall != null)
                    {
                        ExecuteCompiledDecorateCall(entity, ret.ReturnCall);
                    }
                    didReturn = true;
                    return;
                }
            }
        }
    }

    private static void ExecuteCompiledDecorateCall(Entity entity, DecorateCallNode call)
    {
        if (call.ActionFunc != null && call.SyntheticFrame != null)
        {
            var prevFrame = FrameState.CurrentActionFrame;
            FrameState.CurrentActionFrame = call.SyntheticFrame;
            try
            {
                call.ActionFunc(entity);
            }
            finally
            {
                FrameState.CurrentActionFrame = prevFrame;
            }
            return;
        }

        // Bridge DECORATE anonymous blocks calling ZScript methods inherited from ZScript base classes (e.g. PB_WeaponBase)
        var actionDef = GetActionDefinition(entity);
        var zsMethod = actionDef.ScriptClass?.FindMethod(call.FnName);
        if (zsMethod != null && WorldStatic.World.ZScriptRuntime != null)
        {
            Helion.ZScript.Runtime.ZScriptObject? invoker = null;
            if (entity.PlayerObj is { } plr && (plr.AnimationWeapon ?? plr.Weapon) is { } activeWep &&
                ReferenceEquals(activeWep.Definition, actionDef))
                invoker = WorldStatic.World.ZScriptRuntime.WrapWeapon(activeWep);

            var jump = WorldStatic.World.ZScriptRuntime.ExecuteDecorateScriptMethod(
                entity, zsMethod, call.ParsedArgs, invoker, GetActionFrame(entity).MasterFrameIndex);
            if (jump != null)
                FrameState.PendingJumpFrameIndex = jump.MasterFrameIndex;
        }
    }

    private static void ExecuteCompiledDecorateAssign(Entity entity, DecorateAssignNode assign)
    {
        double rhsVal = FrameArgs.EvaluateExpression(assign.Rhs, entity);
        static double Combine(double cur, string opStr, double v) => opStr switch
        {
            "+=" => cur + v,
            "-=" => cur - v,
            "*=" => cur * v,
            "/=" => Math.Abs(v) > 1e-12 ? cur / v : cur,
            _ => v
        };

        switch (assign.Target)
        {
            case DecorateAssignTarget.UserArray:
            {
                int idx = (int)FrameArgs.EvaluateExpression(assign.IndexExpr!, entity);
                entity.SetUserArray(assign.ArrayName!, idx, Combine(entity.GetUserArray(assign.ArrayName!, idx), assign.Op, rhsVal));
                break;
            }
            case DecorateAssignTarget.VelX: entity.Velocity.X = Combine(entity.Velocity.X, assign.Op, rhsVal); break;
            case DecorateAssignTarget.VelY: entity.Velocity.Y = Combine(entity.Velocity.Y, assign.Op, rhsVal); break;
            case DecorateAssignTarget.VelZ: entity.Velocity.Z = Combine(entity.Velocity.Z, assign.Op, rhsVal); break;
            case DecorateAssignTarget.Angle: entity.AngleRadians = Combine(entity.AngleRadians * 180.0 / Math.PI, assign.Op, rhsVal) * DegToRad; break;
            case DecorateAssignTarget.Pitch: entity.PitchRadians = -Combine(-entity.PitchRadians * 180.0 / Math.PI, assign.Op, rhsVal) * DegToRad; break;
            case DecorateAssignTarget.Alpha: entity.Alpha = (float)Math.Clamp(Combine(entity.Alpha, assign.Op, rhsVal), 0.0, 1.0); break;
            case DecorateAssignTarget.Health: entity.Health = (int)Combine(entity.Health, assign.Op, rhsVal); break;
            case DecorateAssignTarget.ActorFlag: ApplyEntityFlag(entity, assign.Lhs, rhsVal != 0.0); break;
            default:
                entity.SetUserVar(assign.Lhs, Combine(entity.GetUserVar(assign.Lhs), assign.Op, rhsVal));
                break;
        }
    }

    private static DecorateAnonNode[] ParseDecorateBlockRange(EntityFrame origFrame, EntityFrameTable table, string code, ref int pos, int end)
    {
        var nodes = new List<DecorateAnonNode>();
        while (pos < end)
        {
            SkipBlockWs(code, ref pos, end);
            if (pos >= end)
                break;

            if (code[pos] == ';' || code[pos] == '}')
            {
                pos++;
                continue;
            }

            if (MatchKeywordAt(code, pos, end, "if"))
            {
                pos += 2;
                nodes.Add(ParseDecorateIfChain(origFrame, table, code, ref pos, end));
                continue;
            }

            if (MatchKeywordAt(code, pos, end, "while"))
            {
                pos += 5;
                string cond = ExtractParenContent(code, ref pos, end);
                var (bodyStart, bodyEnd) = ExtractStatementOrBlock(code, ref pos, end);
                int bPos = bodyStart;
                var body = ParseDecorateBlockRange(origFrame, table, code, ref bPos, bodyEnd);
                nodes.Add(new DecorateWhileNode(cond, body));
                continue;
            }

            if (MatchKeywordAt(code, pos, end, "for"))
            {
                pos += 3;
                string header = ExtractParenContent(code, ref pos, end);
                var (bodyStart, bodyEnd) = ExtractStatementOrBlock(code, ref pos, end);
                int bPos = bodyStart;
                var body = ParseDecorateBlockRange(origFrame, table, code, ref bPos, bodyEnd);
                var parts = SplitTopLevelSemicolons(header);
                DecorateAnonNode? initNode = parts.Count > 0 && !string.IsNullOrWhiteSpace(parts[0])
                    ? ParseDecorateStatement(origFrame, table, parts[0])
                    : null;
                string? condExpr = parts.Count > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : null;
                DecorateAnonNode? stepNode = parts.Count > 2 && !string.IsNullOrWhiteSpace(parts[2])
                    ? ParseDecorateStatement(origFrame, table, parts[2])
                    : null;
                nodes.Add(new DecorateForNode(initNode, condExpr, stepNode, body));
                continue;
            }

            if (MatchKeywordAt(code, pos, end, "return"))
            {
                pos += 6;
                SkipBlockWs(code, ref pos, end);
                if (MatchKeywordAt(code, pos, end, "state") || MatchKeywordAt(code, pos, end, "ResolveState"))
                {
                    pos += MatchKeywordAt(code, pos, end, "state") ? 5 : 12;
                    string argContent = ExtractParenContent(code, ref pos, end).Trim();
                    bool isQuoted = argContent.Length >= 2 && argContent[0] == '"' && argContent[^1] == '"';
                    if (!isQuoted && int.TryParse(argContent, NumberStyles.Integer, CultureInfo.InvariantCulture, out int relOffset))
                        nodes.Add(new DecorateReturnNode(isStateJump: true, isRelativeOffset: true, relativeOffset: relOffset, label: null, returnCall: null));
                    else
                        nodes.Add(new DecorateReturnNode(isStateJump: true, isRelativeOffset: false, relativeOffset: 0, label: argContent.Trim('"'), returnCall: null));
                }
                else
                {
                    int rStart = pos;
                    while (pos < end && code[pos] != ';' && code[pos] != '}')
                        pos++;
                    string retExpr = code[rStart..pos].Trim();
                    DecorateCallNode? retCall = (retExpr.Length > 0 && !retExpr.Equals("null", StringComparison.OrdinalIgnoreCase))
                        ? ParseDecorateStatement(origFrame, table, retExpr) as DecorateCallNode
                        : null;
                    nodes.Add(new DecorateReturnNode(isStateJump: false, isRelativeOffset: false, relativeOffset: 0, label: null, returnCall: retCall));
                }
                if (pos < end && code[pos] == ';')
                    pos++;
                continue;
            }

            int stmtStart = pos;
            int paren = 0;
            bool inStr = false;
            while (pos < end)
            {
                char c = code[pos];
                if (c == '"') inStr = !inStr;
                else if (!inStr)
                {
                    if (c == '(') paren++;
                    else if (c == ')' && paren > 0) paren--;
                    else if (paren == 0 && (c == ';' || c == '}'))
                        break;
                }
                pos++;
            }

            string stmt = code[stmtStart..pos].Trim();
            if (pos < end && code[pos] == ';')
                pos++;

            if (stmt.Length > 0 && ParseDecorateStatement(origFrame, table, stmt) is { } parsed)
                nodes.Add(parsed);
        }
        return nodes.Count > 0 ? nodes.ToArray() : Array.Empty<DecorateAnonNode>();
    }

    private static DecorateIfChainNode ParseDecorateIfChain(EntityFrame origFrame, EntityFrameTable table, string code, ref int pos, int end)
    {
        var branches = new List<(string? Cond, DecorateAnonNode[] Body)>();
        while (pos < end)
        {
            string cond = ExtractParenContent(code, ref pos, end);
            var (bodyStart, bodyEnd) = ExtractStatementOrBlock(code, ref pos, end);
            int bPos = bodyStart;
            var body = ParseDecorateBlockRange(origFrame, table, code, ref bPos, bodyEnd);
            branches.Add((cond, body));

            SkipBlockWs(code, ref pos, end);
            if (!MatchKeywordAt(code, pos, end, "else"))
                break;
            pos += 4;
            SkipBlockWs(code, ref pos, end);
            if (MatchKeywordAt(code, pos, end, "if"))
            {
                pos += 2;
                continue;
            }

            var (elseStart, elseEnd) = ExtractStatementOrBlock(code, ref pos, end);
            int ePos = elseStart;
            var elseBody = ParseDecorateBlockRange(origFrame, table, code, ref ePos, elseEnd);
            branches.Add((null, elseBody));
            break;
        }
        return new DecorateIfChainNode(branches.ToArray());
    }

    private static DecorateAnonNode? ParseDecorateStatement(EntityFrame origFrame, EntityFrameTable table, string stmt)
    {
        string work = stmt.Trim();
        if (work.StartsWith("int ", StringComparison.OrdinalIgnoreCase)) work = work[4..].Trim();
        else if (work.StartsWith("float ", StringComparison.OrdinalIgnoreCase)) work = work[6..].Trim();
        else if (work.StartsWith("double ", StringComparison.OrdinalIgnoreCase)) work = work[7..].Trim();
        else if (work.StartsWith("bool ", StringComparison.OrdinalIgnoreCase)) work = work[5..].Trim();

        int eqIdx = FindTopLevelAssignment(work, out string assignOp);
        if (eqIdx > 0)
        {
            string lhs = work[..eqIdx].Trim();
            string rhs = work[(eqIdx + assignOp.Length)..].Trim();
            return CreateDecorateAssignNode(lhs, assignOp, rhs);
        }

        if (work.Length > 2 && (work.EndsWith("++", StringComparison.Ordinal) || work.EndsWith("--", StringComparison.Ordinal)))
        {
            string lhs = work[..^2].Trim();
            if (lhs.Length > 0)
                return CreateDecorateAssignNode(lhs, work[^1] == '+' ? "+=" : "-=", "1");
        }
        else if (work.Length > 2 && (work.StartsWith("++", StringComparison.Ordinal) || work.StartsWith("--", StringComparison.Ordinal)))
        {
            string lhs = work[2..].Trim();
            if (lhs.Length > 0)
                return CreateDecorateAssignNode(lhs, work[0] == '+' ? "+=" : "-=", "1");
        }

        int openParen = work.IndexOf('(');
        string fnName;
        List<object> parsedArgs;
        if (openParen < 0)
        {
            fnName = work;
            parsedArgs = [];
        }
        else if (openParen > 0 && work.EndsWith(')'))
        {
            fnName = work[..openParen].Trim();
            string argBody = work[(openParen + 1)..^1];
            parsedArgs = SplitCallArguments(argBody);
        }
        else
        {
            return null;
        }

        if (ActionFunctions.TryGetValue(fnName, out var actionFunc))
        {
            var syntheticFrame = new EntityFrame(
                table,
                origFrame.Sprite,
                origFrame.Frame,
                origFrame.Ticks,
                origFrame.Properties,
                actionFunc,
                origFrame.NextFrameIndex,
                origFrame.VanillaActorName,
                parsedArgs)
            {
                MasterFrameIndex = origFrame.MasterFrameIndex
            };
            return new DecorateCallNode(fnName, actionFunc, syntheticFrame, syntheticFrame.Args);
        }

        return new DecorateCallNode(fnName, null, null, parsedArgs.Count > 0 ? new FrameArgs(parsedArgs) : FrameArgs.Default);
    }

    private static DecorateAssignNode CreateDecorateAssignNode(string lhs, string assignOp, string rhs)
    {
        int bracket = lhs.IndexOf('[');
        if (bracket > 0 && lhs.EndsWith(']'))
            return new DecorateAssignNode(DecorateAssignTarget.UserArray, lhs, assignOp, rhs, lhs[..bracket].Trim(), lhs[(bracket + 1)..^1]);

        string upper = lhs.ToUpperInvariant();
        if (upper.Length > 1 && upper[0] == 'B' && !upper.StartsWith("USER_", StringComparison.Ordinal))
        {
            string flagUpper = upper[1..];
            if (IsKnownEntityFlag(flagUpper))
                return new DecorateAssignNode(DecorateAssignTarget.ActorFlag, flagUpper, assignOp, rhs, null, null);
        }

        DecorateAssignTarget target = upper switch
        {
            "VELX" or "MOMX" => DecorateAssignTarget.VelX,
            "VELY" or "MOMY" => DecorateAssignTarget.VelY,
            "VELZ" or "MOMZ" => DecorateAssignTarget.VelZ,
            "ANGLE" => DecorateAssignTarget.Angle,
            "PITCH" => DecorateAssignTarget.Pitch,
            "ALPHA" => DecorateAssignTarget.Alpha,
            "HEALTH" => DecorateAssignTarget.Health,
            _ => DecorateAssignTarget.UserVar
        };
        return new DecorateAssignNode(target, lhs, assignOp, rhs, null, null);
    }

    private static List<string> SplitTopLevelSemicolons(string s)
    {
        var parts = new List<string>(3);
        int depth = 0;
        bool inStr = false;
        int start = 0;
        for (int i = 0; i <= s.Length; i++)
        {
            bool atEnd = i == s.Length;
            char c = atEnd ? ';' : s[i];
            if (!atEnd && c == '"')
                inStr = !inStr;
            else if (!inStr)
            {
                if (c == '(' || c == '[') depth++;
                else if ((c == ')' || c == ']') && depth > 0) depth--;
                else if (depth == 0 && (atEnd || c == ';'))
                {
                    parts.Add(s[start..i]);
                    start = i + 1;
                }
            }
        }
        return parts;
    }

    private static int FindTopLevelAssignment(string s, out string op)
    {
        op = "=";
        int depth = 0;
        bool inStr = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"') { inStr = !inStr; continue; }
            if (inStr) continue;
            if (c == '(' || c == '[') { depth++; continue; }
            if ((c == ')' || c == ']') && depth > 0) { depth--; continue; }
            if (depth != 0) continue;

            if (c == '=' && (i == 0 || s[i - 1] is not ('=' or '!' or '<' or '>')) && (i + 1 >= s.Length || s[i + 1] != '='))
            {
                if (i > 0 && s[i - 1] is '+' or '-' or '*' or '/')
                {
                    op = s[(i - 1)..(i + 1)];
                    return i - 1;
                }
                op = "=";
                return i;
            }
        }
        return -1;
    }

    private static List<object> SplitCallArguments(string argBody)
    {
        var result = new List<object>();
        if (string.IsNullOrWhiteSpace(argBody))
            return result;

        int depth = 0;
        bool inStr = false;
        int start = 0;
        for (int i = 0; i <= argBody.Length; i++)
        {
            bool atEnd = i == argBody.Length;
            char c = atEnd ? ',' : argBody[i];
            if (!atEnd && c == '"')
                inStr = !inStr;
            else if (!inStr)
            {
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
                else if (depth == 0 && (atEnd || c == ','))
                {
                    string piece = argBody[start..i].Trim();
                    if (piece.Length >= 2 && piece[0] == '"' && piece[^1] == '"')
                        result.Add(piece[1..^1]);
                    else if (int.TryParse(piece, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                        result.Add(iv);
                    else if (double.TryParse(piece, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        result.Add(dv);
                    else
                        result.Add(piece);
                    start = i + 1;
                }
            }
        }
        return result;
    }

    private static void SkipBlockWs(string code, ref int pos, int end)
    {
        while (pos < end && char.IsWhiteSpace(code[pos]))
            pos++;
    }

    private static bool MatchKeywordAt(string code, int pos, int end, string kw)
    {
        if (pos + kw.Length > end)
            return false;
        if (!code.AsSpan(pos, kw.Length).Equals(kw, StringComparison.OrdinalIgnoreCase))
            return false;
        int after = pos + kw.Length;
        return after >= end || (!char.IsLetterOrDigit(code[after]) && code[after] != '_');
    }

    private static string ExtractParenContent(string code, ref int pos, int end)
    {
        SkipBlockWs(code, ref pos, end);
        if (pos >= end || code[pos] != '(')
            return string.Empty;
        pos++;
        int start = pos;
        int depth = 1;
        bool inStr = false;
        while (pos < end && depth > 0)
        {
            char c = code[pos++];
            if (c == '"') inStr = !inStr;
            else if (!inStr)
            {
                if (c == '(') depth++;
                else if (c == ')') depth--;
            }
        }
        return code[start..Math.Max(start, pos - 1)];
    }

    private static (int Start, int End) ExtractStatementOrBlock(string code, ref int pos, int end)
    {
        SkipBlockWs(code, ref pos, end);
        if (pos >= end)
            return (end, end);

        if (code[pos] == '{')
        {
            pos++;
            int start = pos;
            int depth = 1;
            bool inStr = false;
            while (pos < end && depth > 0)
            {
                char c = code[pos++];
                if (c == '"') inStr = !inStr;
                else if (!inStr)
                {
                    if (c == '{') depth++;
                    else if (c == '}') depth--;
                }
            }
            return (start, Math.Max(start, pos - 1));
        }

        int stmtStart = pos;
        bool str = false;
        while (pos < end)
        {
            char c = code[pos++];
            if (c == '"') str = !str;
            else if (!str && c == ';')
                break;
        }
        return (stmtStart, pos);
    }

    /// <summary>
    /// Extracts inventory item class names released via <c>A_TakeInventory</c> / <c>TakeInventory</c>
    /// from a state frame (DECORATE action, anonymous DECORATE block, or compiled ZScript state action).
    /// </summary>
    public static void CollectTakeInventoryTargets(EntityFrame frame, ZScriptClass? ownerClass, Action<string> onTarget)
    {
        if (frame.ActionFunction == ZD_TakeInventory || frame.ActionFunction == A_TakeInventory)
        {
            if (frame.Args.Count > 0)
            {
                string name = frame.Args.GetString(0);
                if (!string.IsNullOrEmpty(name))
                    onTarget(name);
            }
        }
        else if (frame.ActionFunction == ExecuteDecorateAnonymousBlock && frame.Args.Count > 0)
        {
            CollectTakeInventoryTargetsFromDecorateBlock(frame.Args.GetString(0), onTarget);
        }

        if (frame.ScriptAction != null)
            CollectTakeInventoryTargetsFromBytecode(frame.ScriptAction, ownerClass, onTarget);
    }

    public static void CollectTakeInventoryTargetsFromBytecode(VmFunction fn, ZScriptClass? ownerClass, Action<string> onTarget)
    {
        var code = fn.Code;
        if (code.Length == 0 || fn.StringConsts.Length == 0)
            return;

        string?[] strRegs = fn.NumRegS > 0 ? new string?[fn.NumRegS] : [];
        string? firstStringArg = null;
        int argCount = 0;

        for (int i = 0; i < code.Length; i++)
        {
            var inst = code[i];
            switch (inst.Op)
            {
                case VmOpcode.LoadStringConst:
                    if (inst.A < strRegs.Length && inst.U16 < fn.StringConsts.Length)
                        strRegs[inst.A] = fn.StringConsts[inst.U16];
                    break;
                case VmOpcode.MoveS:
                    if (inst.A < strRegs.Length)
                        strRegs[inst.A] = inst.B < strRegs.Length ? strRegs[inst.B] : null;
                    break;
                case VmOpcode.PushParamS:
                    if (argCount == 0 && inst.A < strRegs.Length)
                        firstStringArg = strRegs[inst.A];
                    argCount++;
                    break;
                case VmOpcode.PushParamD:
                case VmOpcode.PushParamF:
                case VmOpcode.PushParamA:
                    argCount++;
                    break;
                case VmOpcode.CallStatic:
                case VmOpcode.CallSuper:
                    if (!string.IsNullOrEmpty(firstStringArg) &&
                        inst.A < fn.RefConsts.Length &&
                        fn.RefConsts[inst.A] is ZScriptMethodInfo staticMethod &&
                        IsTakeInventoryMethodName(staticMethod.Name))
                    {
                        onTarget(firstStringArg);
                    }
                    argCount = 0;
                    firstStringArg = null;
                    break;
                case VmOpcode.CallVirtual:
                    if (!string.IsNullOrEmpty(firstStringArg) &&
                        ownerClass != null &&
                        inst.A < ownerClass.VTable.Count &&
                        IsTakeInventoryMethodName(ownerClass.VTable[inst.A].Name))
                    {
                        onTarget(firstStringArg);
                    }
                    argCount = 0;
                    firstStringArg = null;
                    break;
                case VmOpcode.CallArrayMethod:
                case VmOpcode.CallMapMethod:
                case VmOpcode.CallStringMethod:
                    argCount = 0;
                    firstStringArg = null;
                    break;
            }
        }
    }

    private static bool IsTakeInventoryMethodName(string name) =>
        name.Equals("A_TakeInventory", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("TakeInventory", StringComparison.OrdinalIgnoreCase);

    private static void CollectTakeInventoryTargetsFromDecorateBlock(string code, Action<string> onTarget)
    {
        if (string.IsNullOrEmpty(code))
            return;

        const string needle = "A_TakeInventory";
        int idx = 0;
        while ((idx = code.IndexOf(needle, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool wordBoundaryBefore = idx == 0 || (!char.IsLetterOrDigit(code[idx - 1]) && code[idx - 1] != '_');
            int pos = idx + needle.Length;
            idx = pos;
            if (!wordBoundaryBefore)
                continue;

            while (pos < code.Length && char.IsWhiteSpace(code[pos]))
                pos++;
            if (pos >= code.Length || code[pos] != '(')
                continue;
            pos++;
            while (pos < code.Length && char.IsWhiteSpace(code[pos]))
                pos++;
            if (pos >= code.Length || (code[pos] != '"' && code[pos] != '\''))
                continue;

            char quote = code[pos++];
            int start = pos;
            while (pos < code.Length && code[pos] != quote)
                pos++;
            if (pos > start && pos < code.Length)
                onTarget(code[start..pos]);
        }
    }
}
