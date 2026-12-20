using System;
using System.Collections.Generic;
using System.Linq;
using Helion.Resources.Definitions.Decorate;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Util;
using Helion.Util.Extensions;
using Helion.World.Entities.Definition.States;
using NLog;
using static Helion.World.Entities.Definition.States.EntityActionFunctions;

namespace Helion.World.Entities.Definition.Composer;

public class DefinitionStateApplier
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly Dictionary<string, EntityFrame> ProcessedFrames = new();
    private readonly List<UnresolvedGotoFrame> UnresolvedGotoFrames = new();
    private readonly List<string> ModifiedLabels = new();

    private sealed class FrameLabel
    {
        public FrameLabel(int index, int localIndex)
        {
            Index = index;
            LocalIndex = localIndex;
        }

        public int Index { get; set; }
        public int LocalIndex { get; set; }
        public bool Resolved { get; set; }
    }

    public void Apply(EntityFrameTable entityFrameTable, EntityDefinition definition, IList<ActorDefinition> actorDefinitions, EntityDefinition? zscriptBase = null)
    {
        if (zscriptBase == null && (actorDefinitions.Count < 2 || actorDefinitions[0] == null))
        {
            Log.Error("Missing actor base class and/or actor definition for {0} (report to a developer!)", definition.Name);
            return;
        }
        if (actorDefinitions.Count == 0 || actorDefinitions[0] == null)
        {
            Log.Error("Missing actor definition for {0} (report to a developer!)", definition.Name);
            return;
        }

        // We need a table that remembers both the current and previous
        // label locations. We will store everything in the name of:
        //
        //    ACTORNAME::LABEL
        //
        // and we will also store the labels as well like:
        //
        //    LABEL
        //
        // which are eligible to be overwritten.
        Dictionary<string, FrameLabel> masterLabelTable = new(StringComparer.OrdinalIgnoreCase);
        string vanillaActorName = GetVanillaActorName(actorDefinitions);

        HashSet<ActorDefinition> skipActors = new();
        for (int s = 0; s < actorDefinitions.Count; s++)
        {
            if (actorDefinitions[s].FlagProperties.SkipSuper == true)
            {
                for (int prev = 0; prev < s; prev++)
                    skipActors.Add(actorDefinitions[prev]);
            }
        }

        int offset = 0;
        if (zscriptBase != null)
        {
            // Seed masterLabelTable with already-resolved frames from the ZScript base class
            bool skipZScriptGeneric = actorDefinitions.Any(d => d.FlagProperties.SkipSuper == true);
            foreach (var kv in zscriptBase.States.Labels)
            {
                var lbl = new FrameLabel(kv.Value, kv.Value) { Resolved = true };
                if (!skipZScriptGeneric)
                    masterLabelTable[kv.Key] = lbl;
                if (!kv.Key.Contains("::", StringComparison.Ordinal))
                {
                    masterLabelTable[string.Intern($"{zscriptBase.Name}::{kv.Key}")] = lbl;
                    for (int p = 0; p < zscriptBase.ParentClassNames.Count; p++)
                    {
                        string ancKey = $"{zscriptBase.ParentClassNames[p]}::{kv.Key}";
                        masterLabelTable.TryAdd(ancKey, lbl);
                    }
                }
            }

            for (int i = 0; i < actorDefinitions.Count; i++)
            {
                ActorDefinition current = actorDefinitions[i];
                string parentName = i == 0 ? zscriptBase.Name : actorDefinitions[i - 1].Name;
                bool includeGenericLabels = !skipActors.Contains(current);

                ApplyActorDefinition(entityFrameTable, definition, current, parentName, masterLabelTable, offset, vanillaActorName,
                    includeGenericLabels, actorDefinitions, i, zscriptBase);

                offset += current.States.Frames.Count;
            }
        }
        else
        {
            // We always have to apply the first definition to it, which should
            // be the Actor class. However to reduce code duplication, we'll be
            // passing itself as the parent. There should be no recursion nor
            // should there be any Super::Label goto's, so this is okay unless
            // the user has done something critically wrong.
            ActorDefinition baseActor = actorDefinitions[0];
            ApplyActorDefinition(entityFrameTable, definition, baseActor, baseActor.Name, masterLabelTable, offset, vanillaActorName, true, actorDefinitions, 0, null);
            offset += baseActor.States.Frames.Count;

            for (int i = 0; i < actorDefinitions.Count - 1; i++)
            {
                ActorDefinition parent = actorDefinitions[i];
                ActorDefinition current = actorDefinitions[i + 1];
                bool includeGenericLabels = !skipActors.Contains(current);

                ApplyActorDefinition(entityFrameTable, definition, current, parent.Name, masterLabelTable, offset, vanillaActorName,
                    includeGenericLabels, actorDefinitions, i + 1, null);

                offset += current.States.Frames.Count;
            }
        }

        // Now that all the labels have been handled/added/pruned/linked,
        // we can add them in safely at the end.
        ApplyAllLabels(entityFrameTable, definition, masterLabelTable);
    }

    private static string GetVanillaActorName(IList<ActorDefinition> actorDefinitions)
    {
        for (int i = actorDefinitions.Count - 1; i >= 0; i--)
        {
            ActorDefinition current = actorDefinitions[i];
            if (!current.FlagProperties.SkipSuper.HasValue || !current.FlagProperties.SkipSuper.Value)
                return current.Name;
        }

        return actorDefinitions.Last().Name;
    }

    public static void SetDefinitionStateIndices(EntityFrameTable entityFrameTable, EntityDefinition definition)
    {
        definition.SpawnState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.Spawn);
        definition.MissileState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.Missile);
        definition.MeleeState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.Melee);
        definition.DeathState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.Death);
        definition.XDeathState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.XDeath);
        definition.RaiseState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.Raise);
        definition.SeeState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.See);
        definition.PainState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.Pain);
        definition.HealState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.Heal);
        definition.CrashState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.Crash);
        definition.XCrashState = GetEntityFrame(entityFrameTable, definition, Constants.FrameStates.XCrash);
        definition.HasTypedCrashStates = false;
        foreach (var label in definition.States.Labels.Keys)
        {
            if (label.StartsWith("Crash.", StringComparison.OrdinalIgnoreCase) ||
                label.StartsWith("XCrash.", StringComparison.OrdinalIgnoreCase))
            {
                definition.HasTypedCrashStates = true;
                break;
            }
        }

        ScanReachableStateActions(entityFrameTable, definition);

        if (definition.SpawnState.HasValue)
            ValidateSpawnStateForMonsterCloset(entityFrameTable, entityFrameTable.Frames[definition.SpawnState.Value], definition);

        if (definition.HealState.HasValue && definition.HealState.Value < entityFrameTable.Frames.Count)
            definition.HealFrame = entityFrameTable.Frames[definition.HealState.Value];
    }

    private static void ScanReachableStateActions(EntityFrameTable entityFrameTable, EntityDefinition definition)
    {
        definition.HasQueueCorpseState = false;
        definition.HasCasingCleanupState = false;
        definition.HasExplodeState = false;

        if (definition.States.Labels.Count == 0)
            return;

        int frameCount = entityFrameTable.Frames.Count;
        bool hasQueueCorpse = false;
        bool hasCasingCleanup = false;
        bool hasExplode = false;
        HashSet<int>? visited = null;
        foreach (int startIdx in definition.States.Labels.Values)
        {
            int idx = startIdx;
            int steps = 0;
            while (idx >= 0 && idx < frameCount && steps < 256)
            {
                if (visited != null && !visited.Add(idx))
                    break;

                var frame = entityFrameTable.Frames[idx];
                if (frame.IsNullFrame)
                    break;

                if (!hasQueueCorpse && EntityActionFunctions.IsQueueCorpseAction(frame.ActionFunction))
                    hasQueueCorpse = true;

                if (!hasCasingCleanup &&
                    EntityActionFunctions.IsAcsNamedExecuteAction(frame.ActionFunction) &&
                    frame.Args.Count > 0 &&
                    frame.Args.GetString(0).Equals("BDCheckJanitor2", StringComparison.OrdinalIgnoreCase))
                {
                    hasCasingCleanup = true;
                }

                if (!hasExplode && EntityActionFunctions.IsExplodeAction(frame.ActionFunction))
                    hasExplode = true;

                if (hasQueueCorpse && hasCasingCleanup && hasExplode)
                    break;

                if (frame.BranchType is ActorStateBranch.Stop or ActorStateBranch.Fail or ActorStateBranch.Wait)
                    break;

                int next = frame.NextFrameIndex;
                if (next == idx)
                    break;

                visited ??= [idx];
                idx = next;
                steps++;
            }

            if (hasQueueCorpse && hasCasingCleanup && hasExplode)
                break;
        }

        definition.HasQueueCorpseState = hasQueueCorpse;
        definition.HasCasingCleanupState = hasCasingCleanup;
        definition.HasExplodeState = hasExplode;
    }

    private static void ValidateSpawnStateForMonsterCloset(EntityFrameTable entityFrameTable, EntityFrame entityFrame, EntityDefinition definition)
    {
        // If the monster does anything other than A_Look (or read-only conditional JumpIf wrappers around A_Look)
        // then it cannot use A_ClosetLook.
        Span<int> visited = stackalloc int[20];
        var frame = entityFrame;
        int count = 0;
        bool hasLook = false;
        bool hasConditionalJump = false;
        bool hasFlagSetup = false;

        while (count < visited.Length)
        {
            if (frame.ScriptAction != null)
                return;

            if (frame.ActionFunction != null)
            {
                if (frame.ActionFunction == A_Look)
                    hasLook = true;
                else if (EntityActionFunctions.IsClosetSafeConditionalJump(frame))
                    hasConditionalJump = true;
                else if (EntityActionFunctions.IsClosetSafeFlagSetup(frame))
                    hasFlagSetup = true;
                else
                    return;
            }

            visited[count++] = frame.MasterFrameIndex;
            frame = frame.NextFrame;
            if (frame == entityFrame)
            {
                if (!hasConditionalJump && (!hasFlagSetup || hasLook))
                    definition.ValidForMonsterCloset = true;
                else if (hasLook)
                    definition.ValidForConditionalMonsterCloset = true;
                if (hasLook && !hasFlagSetup && IsSingleVisualFrameCycle(entityFrameTable, visited, 0, count))
                    definition.ValidForSingleFrameIdleLook = true;
                return;
            }

            int nextIdx = frame.MasterFrameIndex;
            for (int i = 0; i < count; i++)
            {
                if (visited[i] == nextIdx)
                {
                    if (hasLook)
                    {
                        if (!hasConditionalJump)
                            definition.ValidForMonsterCloset = true;
                        else
                            definition.ValidForConditionalMonsterCloset = true;
                        if (IsSingleVisualFrameCycle(entityFrameTable, visited, i, count))
                            definition.ValidForSingleFrameIdleLook = true;
                    }
                    return;
                }
            }
        }
    }

    private static bool IsSingleVisualFrameCycle(EntityFrameTable table, Span<int> visited, int cycleStart, int count)
    {
        int totalTicks = 0;
        var first = table.Frames[visited[cycleStart]];
        for (int i = cycleStart; i < count; i++)
        {
            var f = table.Frames[visited[i]];
            if (f.SpriteIndex != first.SpriteIndex || f.Frame != first.Frame || f.Ticks < 0 || f.RandomTicksMin >= 0)
                return false;
            totalTicks += f.Ticks;
        }
        return totalTicks == 1;
    }

    private static void ApplyAllLabels(EntityFrameTable entityFrameTable, EntityDefinition definition, Dictionary<string, FrameLabel> masterLabelTable)
    {
        foreach (var pair in masterLabelTable)
            definition.States.Labels[pair.Key] = pair.Value.Index;
        SetDefinitionStateIndices(entityFrameTable, definition);
    }

    public static int? GetEntityFrame(EntityFrameTable entityFrameTable, EntityDefinition definition, string label)
    {
        if (definition.States.Labels.TryGetValue(label, out int index))
            return index;

        return null;
    }

    // Note: this frame index is the LOCAL index to the definition
    private static string GetProcessedFrameKey(string name, int frame) => $"{name}::{frame}";

    private void AddFrameAndNonGotoFlowControl(EntityFrameTable entityFrameTable, ActorDefinition current, EntityDefinition definition,
        IList<UnresolvedGotoFrame> unresolvedGotoFrames, Dictionary<string, FrameLabel> masterLabelTable, int offset,
        string vanillaActorName)
    {
        // The following are used for knowing where to jump back to if we
        // encounter the `loop` control flow.
        int lastLabelIndex = 0;
        HashSet<int> indicesWithLabels = new HashSet<int>();
        foreach (var index in current.States.Labels.Values)
            indicesWithLabels.Add(index + offset);

        int startingFrameOffset = entityFrameTable.Frames.Count;
        FrameSet? currentFrameSet = null;

        for (int localFrameOffset = 0; localFrameOffset < current.States.Frames.Count; localFrameOffset++)
        {
            int currentFrameOffset = localFrameOffset + offset;
            string key = GetProcessedFrameKey(current.Name, currentFrameOffset);
            if (ProcessedFrames.TryGetValue(key, out EntityFrame? existingFrame))
            {
                if (indicesWithLabels.Contains(currentFrameOffset))
                    UpdateMasterLabelTable(currentFrameOffset, existingFrame, masterLabelTable, out _);
                continue;
            }

            int absoluteFrameOffset = startingFrameOffset + localFrameOffset;
            ActorFrame frame = current.States.Frames[localFrameOffset];
            if (indicesWithLabels.Contains(currentFrameOffset))
                lastLabelIndex = absoluteFrameOffset;

            EntityFrameProperties properties = new(frame.Properties);
            string? actionFuncName = frame.ActionFunction?.FunctionName;
            ActionFunction? actionFunction = Find(actionFuncName, warnIfMissing: false);
            Helion.ZScript.Runtime.ZScriptMethodInfo? scriptActionMethod = null;
            if (actionFunction == null && !string.IsNullOrEmpty(actionFuncName))
            {
                if (definition.ScriptClass != null)
                    scriptActionMethod = definition.ScriptClass.FindMethod(actionFuncName);
                if (scriptActionMethod == null)
                    Log.Warn("Unable to find action function: {0}", actionFuncName);
            }
            EntityFrame entityFrame = new(entityFrameTable, frame.Sprite, frame.Frame, frame.Ticks, properties,
                actionFunction, entityFrameTable.Frames.Count + 1, vanillaActorName, frame.ActionFunction?.Args)
            {
                ScriptActionMethod = scriptActionMethod,
                RandomTicksMin = frame.RandomTicksMin,
                RandomTicksMax = frame.RandomTicksMax,
                KeepSprite = frame.KeepSprite,
                KeepFrame = frame.KeepFrame
            };
            if (scriptActionMethod?.Bytecode != null)
            {
                Helion.ZScript.Bindings.ZScriptEntityBridge.ClassifyZScriptSlowTick(
                    scriptActionMethod.Bytecode, out bool slowLook, out bool slowChase, out bool slowTracer);
                if (slowLook) entityFrame.IsSlowTickLook = true;
                if (slowChase) entityFrame.IsSlowTickChase = true;
                if (slowTracer) entityFrame.IsSlowTickTracer = true;
            }

            HandleNonGotoFlowControl(frame, entityFrame, absoluteFrameOffset, lastLabelIndex, unresolvedGotoFrames);

            ProcessedFrames[key] = entityFrame;
            entityFrameTable.AddFrame(entityFrame);
            definition.States.FrameCount++;

            if (indicesWithLabels.Contains(currentFrameOffset))
            {
                UpdateMasterLabelTable(currentFrameOffset, entityFrame, masterLabelTable, out List<string> modifiedLabels);
                foreach (var label in modifiedLabels)
                {
                    currentFrameSet = new FrameSet() { VanillActorName = vanillaActorName, StartFrameIndex = entityFrame.MasterFrameIndex, Count = 1 };
                    entityFrameTable.FrameSets[label] = currentFrameSet;
                }
            }
            else if (currentFrameSet != null)
            {
                currentFrameSet.Count++;
            }
        }
    }

    private void UpdateMasterLabelTable(int frameOffset, EntityFrame frame, Dictionary<string, FrameLabel> masterLabelTable,
        out List<string> modifiedLabels)
    {
        ModifiedLabels.Clear();
        modifiedLabels = ModifiedLabels;

        foreach (var pair in masterLabelTable)
        {
            if (pair.Value.Resolved || pair.Value.Index != frameOffset)
                continue;

            pair.Value.Index = frame.MasterFrameIndex;
            pair.Value.Resolved = true;
            modifiedLabels.Add(pair.Key);
        }
    }

    private static void HandleNonGotoFlowControl(ActorFrame frame, EntityFrame entityFrame,
        int absoluteFrameOffset, int lastLabelIndex, IList<UnresolvedGotoFrame> unresolvedGotoFrames)
    {
        if (frame.FlowControl == null)
            return;

        ActorFlowControl flowControl = frame.FlowControl.Value;
        if (flowControl.FlowType == ActorStateBranch.Goto)
        {
            unresolvedGotoFrames.Add(new UnresolvedGotoFrame(entityFrame, frame));
            return;
        }

        entityFrame.BranchType = flowControl.FlowType;

        switch (flowControl.FlowType)
        {
            case ActorStateBranch.Loop:
                entityFrame.NextFrameIndex = lastLabelIndex;
                break;
            case ActorStateBranch.Fail:
            case ActorStateBranch.Stop:
            case ActorStateBranch.Wait:
                entityFrame.NextFrameIndex = absoluteFrameOffset;
                break;
        }
    }

    private static void AddLabelsToMasterTable(ActorDefinition definition, IDictionary<string, FrameLabel> masterLabelTable,
        string upperActorName, int offset, bool includeGenericLabels)
    {
        foreach (var pair in definition.States.Labels)
        {
            int frameOffset = pair.Value + offset;
            if (includeGenericLabels)
                masterLabelTable[pair.Key] = new FrameLabel(frameOffset, frameOffset);
            string key = string.Intern($"{upperActorName}::{pair.Key}");
            masterLabelTable[key] = new FrameLabel(frameOffset, frameOffset);
        }
    }

    private static void PurgeAnyControlFlowStopOverride(ActorDefinition current, IDictionary<string, FrameLabel> masterLabelTable)
    {
        foreach (var pair in current.States.FlowOverrides)
        {
            if (pair.Value.BranchType == ActorStateBranch.Stop)
                RemoveAllEndingMatchKeys(pair.Key);
        }

        void RemoveAllEndingMatchKeys(string? suffix)
        {
            if (string.IsNullOrEmpty(suffix))
                return;

            string qualifiedSuffix = $"::{suffix}";
            HashSet<string> keysToRemove = new(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in masterLabelTable)
            {
                if (pair.Key.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.EndsWith(qualifiedSuffix, StringComparison.OrdinalIgnoreCase))
                    keysToRemove.Add(pair.Key);
            }

            foreach (var key in keysToRemove)
                masterLabelTable.Remove(key);
        }
    }

    private int FindGotoOverrideOffset(IDictionary<string, FrameLabel> masterLabelTable, ActorFlowOverride flowOverride,
        string immediateParentName, IList<ActorDefinition> actorDefinitions, int currentIndex, EntityDefinition? zscriptBase)
    {
        if (flowOverride.Label == null)
        {
            Log.Error("Malformed flow override offset label (report this to a developer!)");
            return 0;
        }

        string key;
        int offset = flowOverride.Offset ?? 0;
        if (flowOverride.Parent == null)
        {
            if (!masterLabelTable.TryGetValue(flowOverride.Label, out var target))
                return 0;
            if (target.Resolved)
                return target.Index + offset;
            key = GetProcessedFrameKey(immediateParentName, target.LocalIndex);
            return GetProcessedFrameMasterIndex(key) + offset;
        }

        if (flowOverride.Parent.Equals("SUPER", StringComparison.OrdinalIgnoreCase))
        {
            for (int a = currentIndex - 1; a >= 0; a--)
            {
                string ancestorName = actorDefinitions[a].Name;
                if (masterLabelTable.TryGetValue($"{ancestorName}::{flowOverride.Label}", out var superTarget))
                {
                    if (superTarget.Resolved)
                        return superTarget.Index + offset;
                    key = GetProcessedFrameKey(ancestorName, superTarget.LocalIndex);
                    return GetProcessedFrameMasterIndex(key) + offset;
                }
            }
            if (zscriptBase != null && masterLabelTable.TryGetValue($"{zscriptBase.Name}::{flowOverride.Label}", out var zsSuper) && zsSuper.Resolved)
                return zsSuper.Index + offset;
            return 0;
        }

        string ownerName = flowOverride.Parent;
        string label = $"{ownerName}::{flowOverride.Label}";
        if (!masterLabelTable.TryGetValue(label, out var qualifiedTarget))
            return 0;
        if (qualifiedTarget.Resolved)
            return qualifiedTarget.Index + offset;

        key = GetProcessedFrameKey(ownerName, qualifiedTarget.LocalIndex);
        return GetProcessedFrameMasterIndex(key) + offset;
    }

    private int GetProcessedFrameMasterIndex(string key)
    {
        if (!ProcessedFrames.TryGetValue(key, out EntityFrame? entityFrame))
        {
            Log.Error($"Bad processed frame key: {key}");
            return 0;
        }

        return entityFrame.MasterFrameIndex;
    }

    private void HandleGotoFlowOverrides(ActorDefinition current, string upperImmediateParentName,
        IDictionary<string, FrameLabel> masterLabelTable, IList<ActorDefinition> actorDefinitions, int currentIndex, EntityDefinition? zscriptBase)
    {
        foreach ((string label, ActorFlowOverride flowOverride) in current.States.FlowOverrides)
        {
            if (flowOverride.BranchType != ActorStateBranch.Goto)
                continue;

            int index = FindGotoOverrideOffset(masterLabelTable, flowOverride, upperImmediateParentName, actorDefinitions, currentIndex, zscriptBase);
            if (masterLabelTable.TryGetValue(label, out var genericEntry))
            {
                genericEntry.Index = index;
                genericEntry.Resolved = true;
            }
            if (masterLabelTable.TryGetValue($"{current.Name}::{label}", out var qualifiedEntry))
            {
                qualifiedEntry.Index = index;
                qualifiedEntry.Resolved = true;
            }
        }
    }

    private static void ApplyGotoOffsets(EntityFrameTable entityFrameTable, IEnumerable<UnresolvedGotoFrame> unresolvedGotoFrames,
        Dictionary<string, FrameLabel> masterLabelTable, string upperImmediateParentName, EntityDefinition definition,
        IList<ActorDefinition> actorDefinitions, int currentIndex, EntityDefinition? zscriptBase)
    {
        foreach (UnresolvedGotoFrame unresolved in unresolvedGotoFrames)
        {
            ActorFrame actorFrame = unresolved.ActorFrame;
            if (actorFrame.FlowControl == null)
            {
                Log.Error("Unexpected 'unresolved' flow control handling (contact a developer with the current files!)");
                continue;
            }

            EntityFrame entityFrame = unresolved.EntityFrame;
            ActorFlowControl flowControl = actorFrame.FlowControl.Value;

            if (flowControl.Parent.Empty())
            {
                if (masterLabelTable.TryGetValue(flowControl.Label, out FrameLabel? frameLabel))
                {
                    entityFrame.NextFrameIndex = frameLabel.Index + flowControl.Offset;
                    if (entityFrame.NextFrameIndex < 0 || entityFrame.NextFrameIndex >= entityFrameTable.Frames.Count)
                        Log.Error($"Invalid goto offset '{flowControl.Label}' in actor '{definition.Name}'");
                }
                else
                {
                    Log.Error($"Unable to resolve goto label '{flowControl.Label}' in actor '{definition.Name}'");
                }

                continue;
            }

            if (flowControl.Parent.Equals("SUPER", StringComparison.OrdinalIgnoreCase))
            {
                FrameLabel? foundSuper = null;
                for (int a = currentIndex - 1; a >= 0; a--)
                {
                    if (masterLabelTable.TryGetValue($"{actorDefinitions[a].Name}::{flowControl.Label}", out foundSuper))
                        break;
                }
                if (foundSuper == null && zscriptBase != null)
                    masterLabelTable.TryGetValue($"{zscriptBase.Name}::{flowControl.Label}", out foundSuper);
                if (foundSuper != null)
                    entityFrame.NextFrameIndex = foundSuper.Index + flowControl.Offset;
                else
                    Log.Error("Unable to resolve inheritance goto label '{0}::{1}' in actor '{2}', actor is likely malformed", upperImmediateParentName, flowControl.Label, definition.Name);
                continue;
            }

            string targetLabel = $"{flowControl.Parent}::{flowControl.Label}";
            if (masterLabelTable.TryGetValue(targetLabel, out FrameLabel? parentFrameLabel))
                entityFrame.NextFrameIndex = parentFrameLabel.Index + flowControl.Offset;
            else
                Log.Error("Unable to resolve inheritance goto label '{0}' in actor '{1}', actor is likely malformed", targetLabel, definition.Name);
        }
    }

    private void ApplyActorDefinition(EntityFrameTable entityFrameTable, EntityDefinition definition, ActorDefinition current,
        string parentName, Dictionary<string, FrameLabel> masterLabelTable, int offset, string vanillaActorName, bool includeGenericLabels,
        IList<ActorDefinition> actorDefinitions, int currentIndex, EntityDefinition? zscriptBase)
    {
        UnresolvedGotoFrames.Clear();

        Dictionary<string, FrameLabel> offsetMasterTable;
        if (includeGenericLabels)
        {
            offsetMasterTable = masterLabelTable;
            AddLabelsToMasterTable(current, masterLabelTable, current.Name, offset, true);
        }
        else
        {
            // If generic labels aren't included then a table still has to be built with them
            // The master label table is duplicated from the master so goto's can still work
            // Skip_Super causes this to happen where it can access parent labels but shouldn't include the generic label
            offsetMasterTable = new(masterLabelTable);
            AddLabelsToMasterTable(current, masterLabelTable, current.Name, offset, false);
            AddLabelsToMasterTable(current, offsetMasterTable, current.Name, offset, true);
        }

        // FrameLabel pointer will exist in both masterLabelTable and offsetMasterTable
        // Any modifications to offsetMasterTable will be automatically applied to masterLabelTable
        AddFrameAndNonGotoFlowControl(entityFrameTable, current, definition, UnresolvedGotoFrames, offsetMasterTable, offset, vanillaActorName);
        PurgeAnyControlFlowStopOverride(current, offsetMasterTable);
        HandleGotoFlowOverrides(current, parentName, offsetMasterTable, actorDefinitions, currentIndex, zscriptBase);
        ApplyGotoOffsets(entityFrameTable, UnresolvedGotoFrames, offsetMasterTable, parentName, definition, actorDefinitions, currentIndex, zscriptBase);
    }
}
