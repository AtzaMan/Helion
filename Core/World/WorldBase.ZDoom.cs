using System;
using System.Collections.Generic;
using Helion.ACS;
using Helion.Audio;
using Helion.Geometry.Vectors;
using Helion.Maps.Specials.ZDoom;
using Helion.Models;
using Helion.Util;
using Helion.World.Entities;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Sectors;
using Helion.World.Sound;
using Helion.ZScript.Serialization;

namespace Helion.World;

/// <summary>
/// ZDoom / ZScript / DECORATE extension helpers isolated from upstream WorldBase.cs
/// to reduce merge friction with Helion-Engine/Helion.
/// </summary>
public abstract partial class WorldBase
{
    protected void LoadZScriptState(WorldModel worldModel)
    {
        if (ZScriptRuntime != null && worldModel.ZScriptState.Length > 0)
            ZScriptSerializer.Load(ZScriptRuntime, worldModel.ZScriptState);

        RecoverLegacyGlobalStatsProgression();
        RecoverLegacyScriptSprites();
        ReconcileLegacyDualWieldWeapons();
        RecoverLegacyWeaponOverlays(worldModel);
    }

    /// <summary>
    /// Recovers PB_GlobalStats progression counters in legacy savegames created across map
    /// transitions before STAT_STATIC thinkers persisted in GlobalData: when VisitedMaps has
    /// multiple maps but PB_GlobalStats.ProgressedMaps is empty and Counter_LevelsCompleted == 0,
    /// reconstructs ProgressedMaps and Counter_LevelsCompleted from GlobalData.VisitedMaps.
    /// </summary>
    private void RecoverLegacyGlobalStatsProgression()
    {
        if (ZScriptRuntime == null || GlobalData.VisitedMaps.Count <= 1)
            return;

        Helion.ZScript.Runtime.ZScriptThinker? stats = null;
        foreach (var t in ZScriptRuntime.Thinkers.Thinkers)
        {
            if (!t.IsDestroyed && t.StatNum == Helion.ZScript.Runtime.ZScriptThinker.StatStatic &&
                t.Class.Name.Equals("PB_GlobalStats", StringComparison.OrdinalIgnoreCase))
            {
                stats = t;
                break;
            }
        }
        if (stats == null)
            return;

        var countersField = stats.Class.FindField("Counters");
        var progressedField = stats.Class.FindField("ProgressedMaps");
        if (countersField == null || progressedField == null || countersField.SlotIndex < 0 || progressedField.SlotIndex < 0)
            return;

        var countersArr = stats.RefFields[countersField.SlotIndex] as Helion.ZScript.Runtime.ZScriptArray;
        var progressedArr = stats.GetScriptField(progressedField).RefVal as Helion.ZScript.Runtime.ZScriptArray;
        if (countersArr == null || countersArr.Size <= 0 || progressedArr == null)
            return;

        if (progressedArr.Size > 0 || countersArr.Items[0].AsInt() > 0)
            return;

        int completedCount = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < GlobalData.VisitedMaps.Count; i++)
        {
            string visited = GlobalData.VisitedMaps[i].MapName;
            if (string.IsNullOrWhiteSpace(visited) ||
                visited.Equals(MapName, StringComparison.OrdinalIgnoreCase) ||
                !seen.Add(visited))
            {
                continue;
            }

            progressedArr.Push(Helion.ZScript.Runtime.ZScriptValue.FromString(visited));
            if (!visited.Equals("HUBMAP", StringComparison.OrdinalIgnoreCase))
                completedCount++;
        }

        if (completedCount > 0)
            countersArr.Items[0] = Helion.ZScript.Runtime.ZScriptValue.FromInt(completedCount + 1);
    }

    /// <summary>
    /// Reconciles weapons in legacy savegames created across prior map transitions before
    /// Weapon.ScriptInstance fields were copied: if the player carries multiple copies of a
    /// dual-wieldable weapon along with its DualWieldToken while akimboMode was reset to false,
    /// restores akimboMode and revives missing dual-wield PSprite overlays (layers 10/11).
    /// </summary>
    private void ReconcileLegacyDualWieldWeapons()
    {
        if (ZScriptRuntime == null || EntityManager.Players.Count == 0)
            return;

        for (int pIdx = 0; pIdx < EntityManager.Players.Count; pIdx++)
        {
            var player = EntityManager.Players[pIdx];
            if (player.IsVooDooDoll)
                continue;

            foreach (var wep in player.Inventory.Weapons.GetWeaponsInSelectionOrder())
            {
                if (wep.Amount <= 1)
                    continue;

                var cls = wep.ScriptInstance?.Class ?? wep.Definition.ScriptClass;
                if (cls == null)
                    continue;

                var akimboField = cls.FindField("akimboMode");
                var tokenField = cls.FindField("dualwieldToken");
                if (akimboField is not { Type.Kind: Helion.ZScript.Runtime.ZScriptTypeKind.Bool, IsNative: false, SlotIndex: >= 0 } ||
                    tokenField is not { Type.Kind: Helion.ZScript.Runtime.ZScriptTypeKind.String, IsNative: false, SlotIndex: >= 0 })
                    continue;

                string? token = wep.ScriptInstance != null
                    ? wep.ScriptInstance.GetScriptField(tokenField).AsString()
                    : (cls.TryFindDefaultFieldValue("dualwieldToken", out var dv) ? dv.AsString() : null);
                if (string.IsNullOrEmpty(token) || player.Inventory.CheckInventory(token) <= 0)
                    continue;

                var inst = ZScriptRuntime.WrapWeapon(wep);
                if (inst == null)
                    continue;

                if (!inst.GetScriptField(akimboField).AsBool())
                    inst.SetScriptField(akimboField, Helion.ZScript.Runtime.ZScriptValue.FromBool(true));

                // If the active weapon was saved stuck on ReadyToFireDualWield / DualFireCheck (TNT1)
                // without its left/right dual-wield overlays (layers 10 & 11), re-enter ReadyDualWield.
                if (ReferenceEquals(wep, player.AnimationWeapon) &&
                    wep.Definition.States.Labels.TryGetValue("ReadyDualWield", out int readyDualIdx))
                {
                    bool hasDualOverlay = wep.Overlays != null &&
                        (wep.Overlays.ContainsKey(10) || wep.Overlays.ContainsKey(11));

                    if (!hasDualOverlay)
                    {
                        int curIdx = wep.FrameState.FrameIndex;
                        var labels = wep.Definition.States.Labels;
                        bool inDualWait =
                            (labels.TryGetValue("ReadyToFireDualWield", out int rtfIdx) && curIdx >= rtfIdx && curIdx <= rtfIdx + 2) ||
                            (labels.TryGetValue("DualFireCheck", out int dfcIdx) && curIdx >= dfcIdx && curIdx <= dfcIdx + 2);
                        if (inDualWait)
                            wep.FrameState.SetFrameIndex(player, readyDualIdx);
                    }
                }
            }
        }
    }

    private void RecoverLegacyScriptSprites()
    {
        var frameTable = ArchiveCollection.EntityFrameTable;
        var frames = frameTable.Frames;
        var textureManager = ArchiveCollection.TextureManager;
        int invisibleSpriteIndex = frameTable.InvisibleSpriteIndex;

        for (var ent = EntityManager.Head; ent != null; ent = ent.Next)
        {
            if (ent.IsDisposed)
                continue;

            var curFrame = ent.FrameState.Frame;
            if ((ent.IsDead() || ent.Flags.Corpse()) && curFrame.ActionFunction == null && curFrame.ScriptAction == null)
            {
                if (!curFrame.KeepSprite && ent.ScriptSpriteIndex >= 0)
                    ent.ScriptSpriteIndex = -1;
                if (!curFrame.KeepFrame && ent.ScriptFrame >= 0)
                    ent.ScriptFrame = -1;
            }

            if (ent.ScriptSpriteIndex < 0 && curFrame.KeepSprite)
            {
                // 1. Legacy saves created before EntityModel.ScriptSprite was serialized may have
                // ZScript entities (e.g. PB_Ammo subclasses on `#### A -1`) whose dynamic sprite name
                // was saved in their ZScript fields (e.g. `name s = "SB0X"`).
                if (ent.ScriptInstance != null && ZScriptRuntime != null)
                {
                    int recovered = TryRecoverSpriteIndexFromScriptFields(ent.ScriptInstance, ZScriptRuntime, frameTable, textureManager);
                    if (recovered >= 0)
                        ent.ScriptSpriteIndex = recovered;
                }

                // 2. Fallback for any DECORATE/ZScript entity saved on a `####` KeepSprite frame:
                // walk backwards along contiguous frames in the same state block to recover the prior visible sprite.
                if (ent.ScriptSpriteIndex < 0)
                {
                    int idx = ent.FrameState.FrameIndex - 1;
                    for (int step = 0; step < 16 && idx > 0 && idx < frames.Count; step++, idx--)
                    {
                        var prev = frames[idx];
                        if (prev.NextFrameIndex != idx + 1)
                            break;
                        if (!prev.IsNullFrame && !prev.KeepSprite && prev.SpriteIndex >= 0 && prev.SpriteIndex != invisibleSpriteIndex)
                        {
                            ent.ScriptSpriteIndex = prev.SpriteIndex;
                            break;
                        }
                    }
                }
            }

            if (ent.ScriptFrame < 0 && ent.FrameState.Frame.KeepFrame)
            {
                int idx = ent.FrameState.FrameIndex - 1;
                for (int step = 0; step < 16 && idx > 0 && idx < frames.Count; step++, idx--)
                {
                    var prev = frames[idx];
                    if (prev.NextFrameIndex != idx + 1)
                        break;
                    if (!prev.IsNullFrame && !prev.KeepFrame)
                    {
                        ent.ScriptFrame = prev.Frame;
                        break;
                    }
                }
            }
        }
    }

    private static int TryRecoverSpriteIndexFromScriptFields(
        Helion.ZScript.Runtime.ZScriptObject inst,
        Helion.ZScript.Runtime.ZScriptWorldRuntime runtime,
        EntityFrameTable frameTable,
        Helion.Resources.TextureManager textureManager)
    {
        // Prefer an explicit sprite-name field (`s`, `skinSprite`, etc.) before scanning other fields.
        var sField = inst.Class.FindField("s");
        if (sField != null && TryResolveSpriteField(inst, sField, runtime, frameTable, textureManager, out int sIdx))
            return sIdx;

        var fields = inst.Class.AllFields;
        for (int i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            if (ReferenceEquals(f, sField) || f.IsNative || f.IsStatic || f.SlotIndex < 0)
                continue;
            if (f.Name.Contains("type", StringComparison.OrdinalIgnoreCase))
                continue;
            if (TryResolveSpriteField(inst, f, runtime, frameTable, textureManager, out int idx))
                return idx;
        }
        return -1;
    }

    private static bool TryResolveSpriteField(
        Helion.ZScript.Runtime.ZScriptObject inst,
        Helion.ZScript.Runtime.ZScriptFieldInfo field,
        Helion.ZScript.Runtime.ZScriptWorldRuntime runtime,
        EntityFrameTable frameTable,
        Helion.Resources.TextureManager textureManager,
        out int spriteIndex)
    {
        spriteIndex = -1;
        string? candidate = null;
        if (field.Type.Kind == Helion.ZScript.Runtime.ZScriptTypeKind.Name)
        {
            int nameId = inst.GetScriptField(field).AsInt();
            if (nameId > 0)
                runtime.Program.Names.TryGetName(nameId, out candidate);
        }
        else if (field.Type.Kind == Helion.ZScript.Runtime.ZScriptTypeKind.String)
        {
            candidate = inst.GetScriptField(field).AsString();
        }

        if (string.IsNullOrEmpty(candidate) || candidate.Length != 4)
            return false;
        if (candidate.Equals(Constants.InvisibleSprite, StringComparison.OrdinalIgnoreCase) ||
            candidate.Equals("####", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!frameTable.TryGetSpriteIndex(candidate, out int idx) || !textureManager.HasSprite(idx))
            return false;

        spriteIndex = idx;
        return true;
    }

    private void RecoverLegacyWeaponOverlays(WorldModel worldModel)
    {
        if (worldModel.Players == null || EntityManager.Players.Count == 0)
            return;

        for (int i = 0; i < worldModel.Players.Count; i++)
        {
            var pm = worldModel.Players[i];
            if (pm.WeaponOverlays != null)
                continue;

            var player = EntityManager.GetRealPlayer(pm.Number);
            var wep = player?.AnimationWeapon;
            if (player == null || wep == null || (wep.Overlays != null && wep.Overlays.Count > 0))
                continue;

            // Pre-overlay-serialization saves restored PB weapons directly onto ReadyToFire / LockOn
            // without layer -99 (LockOn_Overlay) or -16 (LaserOverlay). Re-running Ready3's 0-tic
            // setup after ZScriptState restores invoker.rocketLauncherMode revives those overlays.
            var labels = wep.Definition.States.Labels;
            if (!labels.TryGetValue("Ready3", out int ready3Idx))
                continue;

            int curIdx = wep.FrameState.FrameIndex;
            bool inReadyToFire = (labels.TryGetValue("ReadyToFire", out int rtfIdx) && curIdx == rtfIdx) ||
                curIdx == ready3Idx + 2;
            bool inLockOn = labels.TryGetValue("LockOn", out int lockIdx) &&
                curIdx >= lockIdx && curIdx <= lockIdx + 4;
            if (inReadyToFire || inLockOn)
                wep.FrameState.SetFrameIndex(player, ready3Idx);
        }
    }

    private void LoadSavedServerCVars(WorldModel worldModel)
    {
        GlobalData.SessionServerCVars.Clear();
        if (worldModel.ServerCVars == null || worldModel.ServerCVars.Count == 0)
            return;

        var cvarEntries = ArchiveCollection.Definitions.CVarInfo.Entries;
        var menuDef = ArchiveCollection.Definitions.MenuDef;
        foreach (var (name, value) in worldModel.ServerCVars)
        {
            if (cvarEntries.TryGetValue(name, out var entry) &&
                entry.IsServerScope &&
                !menuDef.IsMenuCVar(entry.Name))
            {
                GlobalData.SessionServerCVars[entry.Name] = value ?? string.Empty;
            }
        }
    }

    public static string ResolveCVarInfoValue(IWorld world, Helion.Resources.Definitions.ZDoom.CVarInfoEntry entry)
    {
        if (world.ZScriptRuntime != null && world.ZScriptRuntime.TryGetCVar(entry.Name, out var cv))
            return cv.StringValue;

        bool isMenuCVar = world.ArchiveCollection.Definitions.MenuDef.IsMenuCVar(entry.Name);
        if (entry.IsServerScope && !isMenuCVar &&
            world.GlobalData.SessionServerCVars.TryGetValue(entry.Name, out string? sessionVal))
        {
            return sessionVal;
        }

        if ((entry.SaveToUserConfig || isMenuCVar) &&
            world.Config.TryGetSavedCVarValue(entry.Name, out string savedVal))
        {
            return savedVal;
        }

        return entry.DefaultValue;
    }

    public static bool TryGetBuiltInCVarDefault(ReadOnlySpan<char> name, out string defaultValue)
    {
        if (name.Equals("sv_corpsequeuesize", StringComparison.OrdinalIgnoreCase))
        {
            defaultValue = EntityManager.DefaultCorpseQueueLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }

        if (name.Equals("cl_maxdecals", StringComparison.OrdinalIgnoreCase))
        {
            defaultValue = Helion.World.Decals.WorldDecalManager.MaxDecals.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }

        defaultValue = string.Empty;
        return false;
    }

    public void OnModCVarChanged(string name)
    {
        if (string.IsNullOrEmpty(name))
            return;

        if (ZScriptRuntime != null &&
            Config.TryGetSavedCVarValue(name, out string savedVal) &&
            ZScriptRuntime.TryGetCVar(name, out var existingCvar) &&
            !string.Equals(existingCvar.StringValue, savedVal, StringComparison.Ordinal))
        {
            existingCvar.SetString(savedVal);
            return;
        }

        if (name.Equals("sv_corpsequeuesize", StringComparison.OrdinalIgnoreCase))
            EntityManager.TrimCorpseQueue();
        else if (name.Equals("cl_maxdecals", StringComparison.OrdinalIgnoreCase))
            Decals.TrimDecals(this);
        else if (name.Equals("bd_infinitecasings", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("zdoombrutaljanitor", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("bd_lowgraphicsmode", StringComparison.OrdinalIgnoreCase))
            EntityManager.SweepPermanentCasingsIfDisabled();
    }

    private void RecoverOrphanedFlashlightAcsState()
    {
        if (!m_hasAcsModules || ZScriptRuntime == null || Player == null)
            return;

        if (ZScriptRuntime.Program.FindClass("ActorHeadLight") == null)
            return;

        if (EntityManager.Spotlights.Count > 0)
            return;

        // If a savegame was recorded when Steve's Flashlight ACS library held a stale playersFlashID[pN]
        // without a corresponding ActorHeadLight entity in the world, toggleflashlight would otherwise keep
        // calling Thing_Activate/Thing_Deactivate on a missing TID forever without spawning any light.
        var disconnectInfo = WorldExecutor.CreateThreadInfoData(null, null, true);
        var enterInfo = WorldExecutor.CreateThreadInfoData(Player, null, true);
        AcsExecutor.ScriptStartResult("lib-flashlight-disconnect", [(uint)Player.PlayerNumber], disconnectInfo);
        AcsExecutor.ScriptStartResult("lib-flashlight-enter", [], enterInfo);
    }

    private bool TryUseNearbySpecialActor(Entity user)
    {
        double range = user.Properties.Player.UseRange > 0 ? user.Properties.Player.UseRange : 64.0;
        double lookX = Math.Cos(user.AngleRadians);
        double lookY = Math.Sin(user.AngleRadians);
        Entity? best = null;
        double bestDistSq = double.MaxValue;

        double searchRadius = range + user.Radius + 128.0;
        var it = Blockmap.CreateBoxIteration(user.Position.X, user.Position.Y, searchRadius);
        var entities = DataCache.Entities;
        int checkCounter = ++WorldStatic.CheckCounter;

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOffset = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref Blockmap.Entities[rowOffset + bx];
                var indices = block.EntityIndices;
                for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                {
                    var e = entities[indices[i]];
                    if (e.BlockmapCount == checkCounter)
                        continue;
                    e.BlockmapCount = checkCounter;

                    if (ReferenceEquals(e, user) || e.IsDisposed)
                        continue;
                    bool isScriptUsed = e.Definition.HasScriptUsed && ZScriptRuntime != null;
                    if (!isScriptUsed && !e.Flags.UseSpecial())
                        continue;
                    if (!isScriptUsed && e.Special == ZDoomLineSpecialType.None && !e.Definition.States.Labels.ContainsKey("Active"))
                        continue;

                    double dx = e.Position.X - user.Position.X;
                    double dy = e.Position.Y - user.Position.Y;
                    double maxDist = range + e.Radius + user.Radius;
                    double distSq = dx * dx + dy * dy;
                    if (distSq > maxDist * maxDist)
                        continue;
                    if (user.Position.Z + user.Height < e.Position.Z - 16 || user.Position.Z > e.Position.Z + e.Height + 16)
                        continue;

                    double dist = Math.Sqrt(distSq);
                    if (dist > 0.001)
                    {
                        double dot = (dx * lookX + dy * lookY) / dist;
                        if (dot < 0.5)
                            continue;
                    }

                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        best = e;
                    }
                }
            }
        }

        if (best == null)
            return false;

        if (best.Definition.HasScriptUsed && ZScriptRuntime != null && ZScriptRuntime.InvokeUsed(best, user))
            return true;

        best.SetTarget(user);
        if (best.Special != ZDoomLineSpecialType.None)
            ActivateEntitySpecial(user, best);
        if (best.Definition.IsType("SwitchableDecoration"))
        {
            bool toggle = best.Definition.Properties.Activation.HasFlag(Resources.Definitions.Decorate.Properties.Enums.DecorateSpecialActivationType.Switch);
            bool wantDeactivate = best.Definition.Properties.Activation.HasFlag(Resources.Definitions.Decorate.Properties.Enums.DecorateSpecialActivationType.Deactivate) ||
                                  (toggle && best.IsSwitchableActive);
            if (wantDeactivate)
            {
                best.IsSwitchableActive = false;
                if (best.Definition.States.Labels.ContainsKey("Inactive"))
                    best.FrameState.SetState(best, best.Definition, "Inactive", warn: false);
            }
            else
            {
                best.IsSwitchableActive = true;
                if (best.Definition.States.Labels.ContainsKey("Active"))
                    best.FrameState.SetState(best, best.Definition, "Active", warn: false);
            }
        }
        else if (best.Definition.States.Labels.ContainsKey("Active"))
        {
            best.FrameState.SetState(best, best.Definition, "Active", warn: false);
        }
        return true;
    }

    private static int FindStateLabelIndex(EntityDefinition def, string label)
    {
        if (def.States.Labels.TryGetValue(label, out int idx))
            return idx;
        foreach (var kv in def.States.Labels)
        {
            if (kv.Key.Equals(label, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return -1;
    }

    private bool ExecuteCustomInventoryState(Entity recipient, EntityDefinition def, int startIdx)
    {
        var frames = WorldStatic.Frames;
        int idx = startIdx;
        bool succeeded = true;
        bool sawResultAction = false;
        bool anyResultActionSucceeded = false;
        bool sawOtherAction = false;
        for (int guard = 0; guard < 256 && (uint)idx < (uint)frames.Count && !recipient.IsDisposed; guard++)
        {
            var f = frames[idx];
            if (f.IsNullFrame)
                break;

            if (f.ActionFunction != null)
            {
                var prevFrame = FrameState.CurrentActionFrame;
                var prevDef = FrameState.CurrentActionDefinition;
                int prevJump = FrameState.PendingJumpFrameIndex;
                bool? prevResult = FrameState.LastCustomInventoryActionResult;
                FrameState.CurrentActionFrame = f;
                FrameState.CurrentActionDefinition = def;
                FrameState.PendingJumpFrameIndex = -1;
                FrameState.LastCustomInventoryActionResult = null;
                int jumpIdx;
                bool? actionResult;
                try
                {
                    f.ActionFunction.Invoke(recipient);
                    jumpIdx = FrameState.PendingJumpFrameIndex;
                    actionResult = FrameState.LastCustomInventoryActionResult;
                }
                finally
                {
                    FrameState.CurrentActionFrame = prevFrame;
                    FrameState.CurrentActionDefinition = prevDef;
                    FrameState.PendingJumpFrameIndex = prevJump;
                    FrameState.LastCustomInventoryActionResult = prevResult;
                }

                if (actionResult.HasValue)
                {
                    sawResultAction = true;
                    if (actionResult.Value)
                        anyResultActionSucceeded = true;
                }
                else if (jumpIdx < 0 && !EntityActionFunctions.IsCustomInventoryConditionalAction(f.ActionFunction))
                {
                    sawOtherAction = true;
                }

                if (jumpIdx >= 0 && jumpIdx < frames.Count && !recipient.IsDisposed)
                {
                    idx = jumpIdx;
                    continue;
                }
            }

            if (f.ScriptAction != null && ZScriptRuntime != null && !recipient.IsDisposed)
            {
                sawOtherAction = true;
                var jumpTarget = ZScriptRuntime.ExecuteStateAction(recipient, f.ScriptAction, null, stateFrameIndex: idx);
                if (jumpTarget != null && !recipient.IsDisposed)
                {
                    idx = jumpTarget.MasterFrameIndex;
                    continue;
                }
            }

            if (f.BranchType == Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Fail)
            {
                succeeded = false;
                break;
            }

            if (f.BranchType == Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop)
                break;

            idx = f.NextFrameIndex;
        }

        if (succeeded && !def.Flags.InventoryAlwaysPickup() && sawResultAction && !sawOtherAction && !anyResultActionSucceeded)
            return false;

        return succeeded;
    }

    public bool ExecuteCustomInventoryPickup(Entity recipient, EntityDefinition def)
    {
        if (recipient.IsDisposed || !def.IsType("CustomInventory"))
            return false;

        if (ZScriptRuntime != null && def.ScriptClass != null && def.ScriptClass.IsCustomInventory)
            return ZScriptRuntime.GiveScriptInventory(recipient, def.Name, 1);

        int pickupIdx = FindStateLabelIndex(def, Constants.FrameStates.Pickup);
        int useIdx = FindStateLabelIndex(def, "Use");
        if (pickupIdx < 0)
        {
            if (useIdx >= 0 && (def.ZDoomFlags & ZDoomEntityFlags.InventoryAutoActivate) != 0)
                return ExecuteCustomInventoryState(recipient, def, useIdx);
            if (recipient.PlayerObj != null)
                return recipient.PlayerObj.Inventory.Add(def, 1);
            return false;
        }

        bool succeeded = ExecuteCustomInventoryState(recipient, def, pickupIdx);
        if (succeeded && recipient.PlayerObj != null && (useIdx >= 0 || def.IsType("Berserk")))
            recipient.PlayerObj.Inventory.Add(def, 1);

        return succeeded;
    }

    public bool ExecuteCustomInventoryUse(Entity recipient, EntityDefinition def)
    {
        if (recipient.IsDisposed || !def.IsType("CustomInventory"))
            return false;

        int useIdx = FindStateLabelIndex(def, "Use");
        if (useIdx < 0)
            useIdx = FindStateLabelIndex(def, Constants.FrameStates.Pickup);
        if (useIdx < 0)
            return false;

        return ExecuteCustomInventoryState(recipient, def, useIdx);
    }

    public bool TriggerTerrainSplash(Entity entity, Sector sector, double floorZ)
    {
        if (entity.IsDisposed ||
            (entity.ZDoomFlags & (ZDoomEntityFlags.DontSplash | ZDoomEntityFlags.NoInteraction)) != 0)
            return false;

        var terrainDefs = ArchiveCollection.Definitions.Terrain;
        if (!terrainDefs.HasAnyTerrains)
            return false;

        string flatName = TextureManager.GetTexture(sector.Floor.TextureHandle).Name;
        if (!terrainDefs.TryGetTerrainForFlat(flatName, out var terrain))
            return false;

        if (!terrainDefs.TryGetSplash(terrain.SplashName, out var splash))
            return terrain.Liquid;

        bool isSmall = entity.Properties.Mass < 10;
        Vec3D spawnPos = new(entity.Position.X, entity.Position.Y, floorZ);
        string? splashClass = isSmall ? splash.SmallClass : splash.BaseClass;
        string? splashSound = isSmall ? (splash.SmallSound ?? splash.Sound) : splash.Sound;

        if (!string.IsNullOrEmpty(splashClass))
        {
            var splashEnt = EntityManager.Create(splashClass, spawnPos);
            if (splashEnt != null)
            {
                splashEnt.ZDoomFlags |= ZDoomEntityFlags.DontSplash;
                if (isSmall && splash.SmallClip != 0)
                    splashEnt.Position.Z -= splash.SmallClip;
            }
        }

        if (!isSmall && !string.IsNullOrEmpty(splash.ChunkClass))
        {
            var chunkEnt = EntityManager.Create(splash.ChunkClass, spawnPos);
            if (chunkEnt != null)
            {
                chunkEnt.ZDoomFlags |= ZDoomEntityFlags.DontSplash;
                double vx = (Decals.NextVisualDiff() << Math.Clamp(splash.ChunkXVelShift, 0, 12)) / 65536.0;
                double vy = (Decals.NextVisualDiff() << Math.Clamp(splash.ChunkYVelShift, 0, 12)) / 65536.0;
                double vz = splash.ChunkBaseZVel + ((Decals.NextVisualByte() << Math.Clamp(splash.ChunkZVelShift, 0, 12)) / 65536.0);
                chunkEnt.Velocity = new Vec3D(vx, vy, vz);
            }
        }

        if (!string.IsNullOrEmpty(splashSound))
            SoundManager.CreateSoundOn(entity, splashSound, new SoundParams(entity));

        return true;
    }

    public bool CheckProximity(Entity origin, string className, double distance, int reqCount, int flags, out Entity? closest)
    {
        closest = null;
        if (origin.IsDisposed)
            return false;

        bool ancestor = (flags & 8) != 0;       // CPXF_ANCESTOR
        bool deadOnly = (flags & 16) != 0;      // CPXF_DEADONLY
        bool exact = (flags & 32) != 0;         // CPXF_EXACT
        bool lessOrEqual = (flags & 64) != 0;   // CPXF_LESSOREQUAL
        bool noZ = (flags & 256) != 0;          // CPXF_NOZ
        bool checkSight = (flags & 512) != 0;   // CPXF_CHECKSIGHT
        bool needClosest = (flags & (1024 | 2048 | 4096)) != 0; // CPXF_SETTARGET | CPXF_SETMASTER | CPXF_SETTRACER

        bool hasClassFilter = !string.IsNullOrEmpty(className);
        EntityDefinition? exactDef = null;
        int exactDefId = -1;
        if (hasClassFilter)
        {
            var candidateDef = EntityManager.DefinitionComposer.GetByExactName(className);
            if (candidateDef != null && candidateDef.Name.Equals(className, StringComparison.OrdinalIgnoreCase))
            {
                exactDef = candidateDef;
                exactDefId = candidateDef.Id;
            }
        }

        double distSq = distance * distance;
        int found = 0;
        double closestDistSq = double.MaxValue;
        Entity? best = null;
        double ox = origin.Position.X;
        double oy = origin.Position.Y;
        double oz = origin.Position.Z;

        bool EvaluateCandidate(Entity other, bool doSightCheck)
        {
            if (other.IsDisposed || ReferenceEquals(other, origin))
                return false;

            bool isDead = other.Flags.Corpse() || (other.Flags.IsMonster() && other.IsDead());
            if (deadOnly ? !isDead : isDead)
                return false;

            if (hasClassFilter)
            {
                bool matches = ancestor
                    ? other.Definition.IsType(className)
                    : (exactDefId >= 0
                        ? other.Definition.Id == exactDefId
                        : other.Definition.Name.Equals(className, StringComparison.OrdinalIgnoreCase));
                if (!matches)
                    return false;
            }

            double dx = other.Position.X - ox;
            double dy = other.Position.Y - oy;
            double dz = noZ ? 0.0 : (other.Position.Z - oz);
            double d2 = dx * dx + dy * dy + dz * dz;
            if (d2 > distSq)
                return false;

            if (doSightCheck && !CheckLineOfSight(origin, other))
                return false;

            found++;
            if (d2 < closestDistSq)
            {
                closestDistSq = d2;
                best = other;
            }

            if (!needClosest)
            {
                if (!exact && !lessOrEqual && found >= reqCount)
                    return true;
                if ((exact || lessOrEqual) && found > reqCount)
                    return true;
            }

            return false;
        }

        // Fast path 1: PlayerPawn (or subclass) query — check only Players, VoodooDolls, NonPlayerPawns
        // (e.g. map DeadMarine/GibbedMarineExtra decorations), and RemovedPlayers if deadOnly.
        // Avoids scanning tens of thousands of map actors or wide blockmap boxes on every drop tick.
        if (exactDef != null && exactDef.IsPlayerPawn)
        {
            bool stopped = false;
            var players = EntityManager.Players;
            for (int i = 0; i < players.Count && !stopped; i++)
                stopped = EvaluateCandidate(players[i], checkSight);
            var dolls = EntityManager.VoodooDolls;
            for (int i = 0; i < dolls.Count && !stopped; i++)
                stopped = EvaluateCandidate(dolls[i], checkSight);
            var nonPlayers = EntityManager.NonPlayerPawns;
            for (int i = 0; i < nonPlayers.Count && !stopped; i++)
                stopped = EvaluateCandidate(nonPlayers[i], checkSight);
            if (deadOnly)
            {
                var removed = EntityManager.RemovedPlayers;
                for (int i = 0; i < removed.Count && !stopped; i++)
                    stopped = EvaluateCandidate(removed[i], checkSight);
            }

            closest = best;
            return exact ? found == reqCount : (lessOrEqual ? found <= reqCount : found >= reqCount);
        }

        // Fast path 2: Bounded Blockmap query for blockmap-linked actors.
        // Because CheckLineOfSight increments WorldStatic.CheckCounter, checkSight uses a 2-pass pooled candidate list.
        bool canUseBlockmap = distance > 0.0 && distance <= 4096.0 &&
            EntityManager.EntityCount > 64 &&
            (exactDef == null || !exactDef.Flags.NoBlockmap());
        if (canUseBlockmap)
        {
            var it = Blockmap.CreateBoxIteration(ox, oy, distance);
            int cellsX = it.BlockEndX - it.BlockStartX + 1;
            int cellsY = it.BlockEndY - it.BlockStartY + 1;
            if (cellsX > 0 && cellsY > 0 && (long)cellsX * cellsY <= Blockmap.TotalBlocks / 2)
            {
                var entities = DataCache.Entities;
                int checkCounter = ++WorldStatic.CheckCounter;

                if (!checkSight)
                {
                    bool stopped = false;
                    for (int by = it.BlockStartY; by <= it.BlockEndY && !stopped; by++)
                    {
                        int rowOffset = by * it.Width;
                        for (int bx = it.BlockStartX; bx <= it.BlockEndX && !stopped; bx++)
                        {
                            ref var block = ref Blockmap.Entities[rowOffset + bx];
                            var indices = block.EntityIndices;
                            for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                            {
                                var other = entities[indices[i]];
                                if (other.BlockmapCount == checkCounter)
                                    continue;
                                other.BlockmapCount = checkCounter;
                                if (EvaluateCandidate(other, doSightCheck: false))
                                {
                                    stopped = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                else
                {
                    var candidates = DataCache.GetEntityList();
                    try
                    {
                        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
                        {
                            int rowOffset = by * it.Width;
                            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
                            {
                                ref var block = ref Blockmap.Entities[rowOffset + bx];
                                var indices = block.EntityIndices;
                                for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                                {
                                    var other = entities[indices[i]];
                                    if (other.BlockmapCount == checkCounter)
                                        continue;
                                    other.BlockmapCount = checkCounter;
                                    if (other.IsDisposed || ReferenceEquals(other, origin))
                                        continue;
                                    bool isDead = other.Flags.Corpse() || (other.Flags.IsMonster() && other.IsDead());
                                    if (deadOnly ? !isDead : isDead)
                                        continue;
                                    if (hasClassFilter)
                                    {
                                        bool matches = ancestor
                                            ? other.Definition.IsType(className)
                                            : (exactDefId >= 0
                                                ? other.Definition.Id == exactDefId
                                                : other.Definition.Name.Equals(className, StringComparison.OrdinalIgnoreCase));
                                        if (!matches)
                                            continue;
                                    }
                                    double dx = other.Position.X - ox;
                                    double dy = other.Position.Y - oy;
                                    double dz = noZ ? 0.0 : (other.Position.Z - oz);
                                    if (dx * dx + dy * dy + dz * dz > distSq)
                                        continue;
                                    candidates.Add(other);
                                }
                            }
                        }

                        for (int i = 0; i < candidates.Length; i++)
                        {
                            var cand = candidates.Data[i];
                            if (cand.IsDisposed || !CheckLineOfSight(origin, cand))
                                continue;
                            double dx = cand.Position.X - ox;
                            double dy = cand.Position.Y - oy;
                            double dz = noZ ? 0.0 : (cand.Position.Z - oz);
                            double d2 = dx * dx + dy * dy + dz * dz;
                            found++;
                            if (d2 < closestDistSq)
                            {
                                closestDistSq = d2;
                                best = cand;
                            }
                            if (!needClosest)
                            {
                                if (!exact && !lessOrEqual && found >= reqCount)
                                    break;
                                if ((exact || lessOrEqual) && found > reqCount)
                                    break;
                            }
                        }
                    }
                    finally
                    {
                        DataCache.FreeEntityList(candidates);
                    }
                }

                closest = best;
                return exact ? found == reqCount : (lessOrEqual ? found <= reqCount : found >= reqCount);
            }
        }

        // Fallback: full list scan (unbounded distance, +NOBLOCKMAP target class, or small entity count)
        for (var other = EntityManager.Head; other != null; other = other.Next)
        {
            if (EvaluateCandidate(other, checkSight))
                break;
        }

        closest = best;
        return exact ? found == reqCount : (lessOrEqual ? found <= reqCount : found >= reqCount);
    }

    public bool TryClipSegmentToBlockmap(in Vec2D start, in Vec2D end, out Vec2D clippedStart, out Vec2D clippedEnd)
    {
        const double Eps = 1e-4;
        double minX = Blockmap.Origin.X + Eps;
        double minY = Blockmap.Origin.Y + Eps;
        double maxX = Blockmap.Origin.X + (double)Blockmap.Width * Blockmap.Dimension - Eps;
        double maxY = Blockmap.Origin.Y + (double)Blockmap.Height * Blockmap.Dimension - Eps;

        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double tMin = 0.0;
        double tMax = 1.0;

        if (!ClipRaySlab(start.X, dx, minX, maxX, ref tMin, ref tMax) ||
            !ClipRaySlab(start.Y, dy, minY, maxY, ref tMin, ref tMax))
        {
            clippedStart = default;
            clippedEnd = default;
            return false;
        }

        clippedStart = new Vec2D(
            Math.Clamp(start.X + dx * tMin, minX, maxX),
            Math.Clamp(start.Y + dy * tMin, minY, maxY));
        clippedEnd = new Vec2D(
            Math.Clamp(start.X + dx * tMax, minX, maxX),
            Math.Clamp(start.Y + dy * tMax, minY, maxY));
        return true;
    }

    private static bool ClipRaySlab(double origin, double delta, double minVal, double maxVal, ref double tMin, ref double tMax)
    {
        if (Math.Abs(delta) < 1e-12)
            return origin >= minVal && origin <= maxVal;

        double inv = 1.0 / delta;
        double t1 = (minVal - origin) * inv;
        double t2 = (maxVal - origin) * inv;
        if (t1 > t2)
            (t1, t2) = (t2, t1);
        if (t1 > tMin) tMin = t1;
        if (t2 < tMax) tMax = t2;
        return tMin <= tMax;
    }

    /// <summary>
    /// Discovers transient action-lock tokens (MaxAmount &lt;= 1, non-persistent, non-undroppable,
    /// non-weapon-ammo) whose release (<c>A_TakeInventory</c>) resides on unslotted action weapons
    /// (<c>Slot &lt; 0</c>). Because unslotted action weapons are not restored across respawn, copying
    /// their lock tokens onto a respawned player would permanently deadlock quick-melee, ability,
    /// or glory-kill scripts if the player died mid-action.
    /// </summary>
    private HashSet<string> GetTransientRespawnLockTokens(Player player)
    {
        if (m_transientRespawnLockTokens != null)
            return m_transientRespawnLockTokens;

        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var composer = EntityManager.DefinitionComposer;
        var allDefs = composer.GetEntityDefinitions();

        var weaponAmmoTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < allDefs.Count; i++)
        {
            var def = allDefs[i];
            if (!def.IsType(Inventory.WeaponClassName))
                continue;
            if (!string.IsNullOrEmpty(def.Properties.Weapons.AmmoType))
                weaponAmmoTypes.Add(def.Properties.Weapons.AmmoType);
            if (!string.IsNullOrEmpty(def.Properties.Weapons.AmmoType2))
                weaponAmmoTypes.Add(def.Properties.Weapons.AmmoType2);
        }

        void ConsiderToken(string rawName)
        {
            if (string.IsNullOrEmpty(rawName))
                return;

            var tokenDef = composer.GetByName(rawName);
            if (tokenDef == null)
                return;
            if (tokenDef.IsType(Inventory.WeaponClassName) ||
                tokenDef.IsType(Inventory.KeyClassName) ||
                Inventory.IsPowerup(tokenDef))
                return;
            if ((tokenDef.ZDoomFlags & (ZDoomEntityFlags.InventoryPersistentPower | ZDoomEntityFlags.InventoryUndroppable)) != 0)
                return;

            string baseName = Inventory.GetBaseInventoryName(tokenDef);
            if (weaponAmmoTypes.Contains(tokenDef.Name) || weaponAmmoTypes.Contains(baseName))
                return;

            int maxAmount = tokenDef.Properties.Inventory.MaxAmount;
            if (maxAmount > 1)
                return;

            tokens.Add(tokenDef.Name);
            tokens.Add(baseName);
        }

        var frames = WorldStatic.Frames;
        var visitedFrames = new HashSet<int>();

        for (int i = 0; i < allDefs.Count; i++)
        {
            var def = allDefs[i];
            if (!def.IsType(Inventory.WeaponClassName))
                continue;
            if (player.Inventory.Weapons.GetWeaponSlot(def).Slot >= 0)
                continue;

            visitedFrames.Clear();
            foreach (int startIdx in def.States.Labels.Values)
            {
                int idx = startIdx;
                while ((uint)idx < (uint)frames.Count && visitedFrames.Add(idx))
                {
                    var frame = frames[idx];
                    if (frame.IsNullFrame)
                        break;

                    EntityActionFunctions.CollectTakeInventoryTargets(frame, def.ScriptClass, ConsiderToken);

                    if (frame.BranchType == Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop)
                        break;
                    idx = frame.NextFrameIndex;
                }
            }

            if (def.ScriptClass != null)
            {
                foreach (var fn in def.ScriptClass.StateActionFunctions)
                    EntityActionFunctions.CollectTakeInventoryTargetsFromBytecode(fn, def.ScriptClass, ConsiderToken);
                foreach (var method in def.ScriptClass.MethodsByName.Values)
                {
                    if (method.Bytecode != null)
                        EntityActionFunctions.CollectTakeInventoryTargetsFromBytecode(method.Bytecode, def.ScriptClass, ConsiderToken);
                }
            }
        }

        m_transientRespawnLockTokens = tokens;
        return tokens;
    }

    private readonly Dictionary<int, int> m_bossReplaceeIdCache = [];

    public EntityDefinition ResolveBossReplaceeDefinition(EntityDefinition definition)
    {
        var composer = EntityManager.DefinitionComposer;
        var staticReplacee = composer.GetStaticReplacee(definition);

        if (ZScriptRuntime?.Events.HasCheckReplaceeHandlers == true)
        {
            string? dynamicReplaceeName = ZScriptRuntime.Events.CheckReplacee(definition.Name, staticReplacee?.Name);
            if (!string.IsNullOrEmpty(dynamicReplaceeName))
            {
                var dynamicReplacee = composer.GetByExactName(dynamicReplaceeName);
                if (dynamicReplacee != null)
                    return dynamicReplacee;
            }
        }

        return staticReplacee ?? definition;
    }

    public bool AnyBossEntityAlive(int bossDefinitionId, Entity? ignoreEntity = null)
    {
        bool hasDynamicReplacee = ZScriptRuntime?.Events.HasCheckReplaceeHandlers == true;
        m_bossReplaceeIdCache.Clear();

        for (var entity = EntityManager.Head; entity != null; entity = entity.Next)
        {
            if (entity == ignoreEntity || entity.IsDead())
                continue;

            var def = entity.Definition;
            if (def.Id == bossDefinitionId)
                return true;

            if (!hasDynamicReplacee && string.IsNullOrEmpty(def.ReplacesName))
                continue;

            if (!m_bossReplaceeIdCache.TryGetValue(def.Id, out int resolvedId))
            {
                resolvedId = ResolveBossReplaceeDefinition(def).Id;
                m_bossReplaceeIdCache[def.Id] = resolvedId;
            }

            if (resolvedId == bossDefinitionId)
                return true;
        }

        return false;
    }
}
