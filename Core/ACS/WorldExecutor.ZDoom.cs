using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Resources.Definitions.ZDoom;
using Helion.Util;
using Helion.World;
using Helion.World.Blockmap;
using Helion.World.Entities;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Players;
using Helion.World.Sound;
using Helion.ZScript.Runtime;
using HelionACS;

namespace Helion.ACS;

public partial class WorldExecutor
{
    public const string SyntheticStringsModuleName = "ACS:__HELION_STRINGS";

    private sealed class ThreadHudContext
    {
        public int InvocationId = -1;
        public string CurrentFont = string.Empty;
        public int HudWidth;
        public int HudHeight;
        public bool StatusBar;
        public int ClipX;
        public int ClipY;
        public int ClipW;
        public int ClipH;
        public int WrapWidth;
        public bool SawOpt;
        public int Type;
        public int Id;
        public int Color;
        public double X;
        public double Y;
        public double Hold;
        public int CsPrintDepth;
        public string? PendingCsHudText;
        private StringBuilder? m_csPrintPrimary;
        private List<StringBuilder>? m_csPrintNested;

        public void BeginCsPrint()
        {
            int depth = CsPrintDepth++;
            if (depth == 0)
            {
                m_csPrintPrimary ??= new StringBuilder(64);
                m_csPrintPrimary.Clear();
            }
            else
            {
                m_csPrintNested ??= new List<StringBuilder>(2);
                int idx = depth - 1;
                while (m_csPrintNested.Count <= idx)
                    m_csPrintNested.Add(new StringBuilder(64));
                m_csPrintNested[idx].Clear();
            }
        }

        public StringBuilder GetActiveCsPrintBuilder()
        {
            if (CsPrintDepth <= 1)
            {
                m_csPrintPrimary ??= new StringBuilder(64);
                return m_csPrintPrimary;
            }
            return m_csPrintNested![CsPrintDepth - 2];
        }

        public string EndCsPrint()
        {
            if (CsPrintDepth <= 0)
                return string.Empty;
            var sb = GetActiveCsPrintBuilder();
            string text = sb.Length == 0 ? string.Empty : sb.ToString();
            sb.Clear();
            if (sb.Capacity > 4096)
                sb.Capacity = 256;
            CsPrintDepth--;
            return text;
        }

        public void Reset(int invocationId)
        {
            InvocationId = invocationId;
            CurrentFont = string.Empty;
            HudWidth = 0;
            HudHeight = 0;
            StatusBar = false;
            ClipX = 0;
            ClipY = 0;
            ClipW = 0;
            ClipH = 0;
            WrapWidth = 0;
            SawOpt = false;
            Type = 0;
            Id = 0;
            Color = 0;
            X = 0;
            Y = 0;
            Hold = 0;
            CsPrintDepth = 0;
            PendingCsHudText = null;
            m_csPrintPrimary?.Clear();
            if (m_csPrintNested != null)
            {
                for (int i = 0; i < m_csPrintNested.Count; i++)
                    m_csPrintNested[i].Clear();
            }
        }
    }

    private readonly struct ThreadActivatorOverride(int invocationId, int nativeActivatorId, int overrideActivatorId)
    {
        public readonly int InvocationId = invocationId;
        public readonly int NativeActivatorId = nativeActivatorId;
        public readonly int OverrideActivatorId = overrideActivatorId;
    }

    private readonly Dictionary<ulong, ThreadHudContext> m_threadHud = [];
    private readonly Dictionary<ulong, ThreadActivatorOverride> m_threadActivators = [];
    private readonly Dictionary<int, ThreadHudContext> m_restoredInvocationHud = [];
    private readonly Dictionary<int, ThreadActivatorOverride> m_restoredInvocationActivators = [];
    private readonly Dictionary<int, int> m_respawnedPlayerMap = [];
    private readonly HashSet<int> m_respawnLineageInvocations = [];
    private readonly Dictionary<(int PlayerNumber, string ScriptKey), int> m_playerExecuteAlwaysInvocations = [];
    private readonly HashSet<int> m_supersededRespawnInvocations = [];
    private int m_currentCallParentInvocationId;
    private readonly Dictionary<string, int> m_acsStringIndexCache = new(StringComparer.OrdinalIgnoreCase);
    private uint m_indexedTableLength;
    private bool m_hasRestoredAcsState;
    private readonly HashSet<int> m_checkedRestoredActivators = [];

    public void NotifyAcsStateRestored()
    {
        m_hasRestoredAcsState = true;
        m_checkedRestoredActivators.Clear();
    }

    /// <summary>
    /// Records that a dead player entity was replaced by a respawned player so long-running
    /// ENTER/global ACS threads bound to the old entity ID seamlessly follow the live player.
    /// </summary>
    public void NotifyPlayerRespawned(int oldPlayerEntityId, int playerNumber)
    {
        if (oldPlayerEntityId >= 0)
            m_respawnedPlayerMap[oldPlayerEntityId] = playerNumber;
    }

    private void PropagateRespawnLineage(int childInvocationId)
    {
        if (m_currentCallParentInvocationId != 0 && m_respawnLineageInvocations.Contains(m_currentCallParentInvocationId))
            m_respawnLineageInvocations.Add(childInvocationId);
    }

    /// <summary>
    /// Tracks ExecuteAlways scripts launched per player. When a RESPAWN script (or a script
    /// transitively launched by one) starts a fresh ExecuteAlways worker for a player, any prior-life
    /// invocation of that same script is marked superseded so it stops rebinding to the respawned
    /// player and cannot stack duplicate per-tic effects (e.g., SpectreLatch air acceleration).
    /// </summary>
    private void TrackPlayerExecuteAlwaysInvocation(string scriptKey, ThreadInfoData childThreadInfo)
    {
        if (string.IsNullOrEmpty(scriptKey))
            return;

        int childInvocationId = childThreadInfo.PolyObj;
        bool fromRespawn = m_currentCallParentInvocationId != 0 &&
                           m_respawnLineageInvocations.Contains(m_currentCallParentInvocationId);
        if (fromRespawn)
            m_respawnLineageInvocations.Add(childInvocationId);

        var act = ResolveEntityOrRespawnedPlayer(childThreadInfo.Activator);
        if (act?.PlayerObj is not { IsVooDooDoll: false } player)
            return;

        var key = (player.PlayerNumber, scriptKey.ToUpperInvariant());
        if (fromRespawn && m_playerExecuteAlwaysInvocations.TryGetValue(key, out int prevInvocationId) && prevInvocationId != childInvocationId)
            m_supersededRespawnInvocations.Add(prevInvocationId);

        m_playerExecuteAlwaysInvocations[key] = childInvocationId;
    }

    private Entity? ResolveEntityOrRespawnedPlayer(int entityId, bool allowRespawnRebind = true, bool allowFullScan = false)
    {
        if (entityId < 0)
            return null;
        if (allowRespawnRebind && m_respawnedPlayerMap.TryGetValue(entityId, out int playerNumber))
            return m_world.EntityManager.GetRealPlayer(playerNumber) ?? m_world.Player;

        var entity = m_world.EntityManager.FindByActivatorId(entityId);
        if (entity != null)
            return entity;

        if (allowFullScan || (m_hasRestoredAcsState && m_checkedRestoredActivators.Add(entityId)))
        {
            entity = m_world.EntityManager.FindById(entityId);
            if (entity != null)
                m_world.EntityManager.SetActivator(entity);
            return entity;
        }

        return null;
    }

    private static ulong GetThreadKey(ThreadHandle thread)
    {
        var bytes = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<ThreadHandle, byte>(ref thread),
            Unsafe.SizeOf<ThreadHandle>());
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < bytes.Length; i++)
            hash = (hash ^ bytes[i]) * 1099511628211UL;
        return hash;
    }

    private ThreadHudContext GetThreadHud(ThreadHandle thread)
    {
        int invocationId = thread.GetThreadInfo().PolyObj;
        ulong key = GetThreadKey(thread);

        if (invocationId > 0 && m_restoredInvocationHud.Count > 0 &&
            m_restoredInvocationHud.Remove(invocationId, out var restored))
        {
            if (m_threadHud.Count > 512)
                m_threadHud.Clear();
            m_threadHud[key] = restored;
            return restored;
        }

        if (!m_threadHud.TryGetValue(key, out var ctx))
        {
            if (m_threadHud.Count > 512)
                m_threadHud.Clear();
            ctx = new ThreadHudContext { InvocationId = invocationId };
            m_threadHud[key] = ctx;
        }
        else if (ctx.InvocationId != invocationId)
        {
            ctx.Reset(invocationId);
        }
        return ctx;
    }

    public Entity? ResolveActivator(ThreadHandle thread)
    {
        var info = thread.GetThreadInfo();
        int invocationId = info.PolyObj;
        int nativeId = info.Activator;
        ulong key = GetThreadKey(thread);
        bool allowRespawnRebind = !m_supersededRespawnInvocations.Contains(invocationId);

        if (invocationId > 0 && m_restoredInvocationActivators.Count > 0 &&
            m_restoredInvocationActivators.Remove(invocationId, out var restoredOv))
        {
            if (restoredOv.NativeActivatorId == nativeId)
            {
                if (m_threadActivators.Count > 512)
                    m_threadActivators.Clear();
                m_threadActivators[key] = restoredOv;
                return ResolveEntityOrRespawnedPlayer(restoredOv.OverrideActivatorId, allowRespawnRebind);
            }
        }

        if (m_threadActivators.TryGetValue(key, out var ov))
        {
            if (ov.InvocationId == invocationId && ov.NativeActivatorId == nativeId)
                return ResolveEntityOrRespawnedPlayer(ov.OverrideActivatorId, allowRespawnRebind);
            m_threadActivators.Remove(key);
        }

        return ResolveEntityOrRespawnedPlayer(nativeId, allowRespawnRebind);
    }

    private void SetThreadActivator(ThreadHandle thread, Entity? newActivator)
    {
        if (newActivator != null)
            m_world.EntityManager.SetActivator(newActivator);
        var info = thread.GetThreadInfo();
        int invocationId = info.PolyObj;
        ulong key = GetThreadKey(thread);
        if (invocationId > 0 && m_restoredInvocationActivators.Count > 0)
            m_restoredInvocationActivators.Remove(invocationId);
        if (m_threadActivators.Count > 512)
            m_threadActivators.Clear();
        m_threadActivators[key] = new ThreadActivatorOverride(invocationId, info.Activator, newActivator?.Id ?? -1);
    }

    public void ResetHudContexts()
    {
        m_threadHud.Clear();
        m_threadActivators.Clear();
        m_restoredInvocationHud.Clear();
        m_restoredInvocationActivators.Clear();
        m_respawnedPlayerMap.Clear();
        m_respawnLineageInvocations.Clear();
        m_playerExecuteAlwaysInvocations.Clear();
        m_supersededRespawnInvocations.Clear();
        m_acsStringIndexCache.Clear();
        m_indexedTableLength = 0;
        m_hasRestoredAcsState = false;
        m_checkedRestoredActivators.Clear();
        Hud.Clear();
    }

    private void RegisterZDoomFunctions()
    {
        // Fixed-arity HudMessage endings rewritten by AcsHudBytecodeRewriter (zero stack leak)
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpHudEndNoOpt, "", 6, CF_PrintHudEndNoOpt);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpHudEndOpt1, "", 1, CF_PrintHudEndWithOpt);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpHudEndOpt2, "", 2, CF_PrintHudEndWithOpt);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpHudEndOpt3, "", 3, CF_PrintHudEndWithOpt);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpHudEndOpt4, "", 4, CF_PrintHudEndWithOpt);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpHudEndOpt0, "", 0, CF_PrintHudEndWithOpt);
        AddCodeDataACS0I(AcsHudBytecodeRewriter.OpGameTypeSoloNet, "", 0, CF_GameTypeSoloNet);
        AddCodeDataACS0I(AcsHudBytecodeRewriter.OpSinglePlayerSoloNet, "", 0, CF_SinglePlayerSoloNet);

        // Zero-leak C# print buffer opcodes rewritten by AcsHudBytecodeRewriter
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsBeginPrint, "", 0, CF_CsBeginPrint);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintString, "", 1, CF_CsPrintString);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintNumber, "", 1, CF_CsPrintNumber);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintChar, "", 1, CF_CsPrintChar);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintFixed, "", 1, CF_CsPrintFixed);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintName, "", 1, CF_CsPrintName);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintLocale, "", 1, CF_CsPrintLocale);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsEndPrint, "", 0, CF_CsEndPrint);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsEndPrintBold, "", 0, CF_CsEndPrintBold);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintHudMore, "", 0, CF_CsPrintHudMore);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintBinary, "", 1, CF_CsPrintBinary);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintHex, "", 1, CF_CsPrintHex);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsPrintBind, "", 1, CF_CsPrintBind);
        AddCodeDataACS0V(AcsHudBytecodeRewriter.OpCsEndLog, "", 0, CF_CsEndLog);

        // Player & game queries
        AddCodeDataACS0I(120, "", 0, CF_PlayerHealth);
        AddCodeDataACS0I(121, "", 0, CF_PlayerArmorPoints);
        AddCodeDataACS0I(122, "", 0, CF_PlayerFrags);
        AddCodeDataACS0I(135, "", 0, CF_SinglePlayer);
        AddCodeDataACS0V(140, "", 1, CF_SetAirControl);
        AddCodeDataACS0V(141, "W", 0, CF_SetAirControl);

        // HudMessage & Font & HudSize
        AddCodeDataACS0V(158, "", 1, CF_PrintLocale);
        AddCodeDataACS0V(159, "", 0, CF_PrintHudMore);
        AddCodeDataACS0V(160, "", 6, CF_PrintHudOpt);
        AddCodeDataACS0V(161, "", 0, CF_PrintHudEndWithOpt);
        AddCodeDataACS0V(162, "", 0, CF_PrintHudEndWithOpt);
        AddCodeDataACS0V(165, "", 1, CF_SetFont);
        AddCodeDataACS0V(166, "WS", 0, CF_SetFont);

        // Screen fades
        AddCodeDataACS0V(190, "", 5, CF_FadeTo);
        AddCodeDataACS0V(191, "", 9, CF_FadeRange);
        AddCodeDataACS0V(192, "", 0, CF_FadeCancel);
        AddCodeDataACS0I(193, "", 1, CF_NoOpInt);
        AddCodeDataACS0V(194, "", 8, CF_NoOpVoid);
        AddCodeDataACS0V(195, "", 8, CF_NoOpVoid);
        AddCodeDataACS0V(199, "", 1, CF_NoOpVoid);
        AddCodeDataACS0V(200, "", 4, CF_NoOpVoid);
        AddCodeDataACS0V(201, "", 8, CF_NoOpVoid);
        AddCodeDataACS0V(202, "", 0, CF_NoOpVoid);

        // Weapons
        AddCodeDataACS0I(223, "", 1, CF_CheckWeapon);
        AddCodeDataACS0I(224, "", 1, CF_SetWeapon);

        // Actor properties
        AddCodeDataACS0V(244, "", 2, CF_NoOpVoid);
        AddCodeDataACS0V(245, "", 3, CF_SetActorProperty);
        AddCodeDataACS0I(246, "", 2, CF_GetActorProperty);
        AddCodeDataACS0V(249, "", 2, CF_NoOpVoid);

        // Screen, HudSize, CVars, LevelInfo
        AddCodeDataACS0I(250, "", 0, CF_GetScreenW);
        AddCodeDataACS0I(251, "", 0, CF_GetScreenH);
        AddCodeDataACS0V(252, "", 7, CF_Thing_Projectile2);
        AddCodeDataACS0V(254, "", 3, CF_SetHudSize);
        AddCodeDataACS0I(255, "", 1, CF_GetCVar);
        AddCodeDataACS0I(258, "", 0, CF_GetLineRowOffset);
        AddCodeDataACS0I(264, "", 0, CF_NoOpInt);
        AddCodeDataACS0I(265, "", 1, CF_GetLevelInfo);
        AddCodeDataACS0V(266, "", 2, CF_ChangeSky);
        AddCodeDataACS0I(267, "", 1, CF_PlayerInGame);
        AddCodeDataACS0I(268, "", 1, CF_PlayerIsBot);
        AddCodeDataACS0V(269, "", 3, CF_NoOpVoid);
        AddCodeDataACS0V(270, "", 0, CF_EndLog);
        AddCodeDataACS0I(271, "", 1, CF_GetAmmoCap);
        AddCodeDataACS0V(272, "", 2, CF_SetAmmoCap);
        AddCodeDataACS0V(276, "", 2, CF_SetActorAngle);
        AddCodeDataACS0V(280, "", 7, CF_SpawnProjectile);
        AddCodeDataACS0I(281, "", 1, CF_GetSectorLightLevel);

        // Thing inventory
        AddCodeDataACS0V(284, "", 1, CF_ClrThingInv);
        AddCodeDataACS0V(285, "", 3, CF_AddThingInv);
        AddCodeDataACS0V(286, "", 3, CF_SubThingInv);
        AddCodeDataACS0I(287, "", 2, CF_GetThingInv);
        AddCodeDataACS0I(290, "", 1, CF_PlayerClass);
        AddCodeDataACS0I(326, "", 2, CF_GetPlayerProp);
        AddCodeDataACS0V(328, "", 5, CF_SectorDamage);
        AddCodeDataACS0V(329, "", 3, CF_ReplaceTextures);

        // Pitch, state, inventory use, mugshot, player input, classify, morph
        AddCodeDataACS0F(331, "", 1, CF_GetActorPitch);
        AddCodeDataACS0V(332, "", 2, CF_SetActorPitch);
        AddCodeDataACS0V(333, "", 1, CF_PrintBind);
        AddCodeDataACS0I(334, "", 3, CF_SetActorState);
        AddCodeDataACS0I(335, "", 3, CF_Thing_Damage2);
        AddCodeDataACS0I(336, "", 1, CF_UseInventory);
        AddCodeDataACS0I(337, "", 2, CF_UseThingInv);
        AddCodeDataACS0I(338, "", 2, CF_CheckActorCeilingTexture);
        AddCodeDataACS0I(339, "", 2, CF_CheckActorFloorTexture);
        AddCodeDataACS0I(340, "", 1, CF_GetActorLightLevel);
        AddCodeDataACS0V(341, "", 1, CF_SetMugState);
        AddCodeDataACS0I(344, "", 1, CF_NoOpInt);
        AddCodeDataACS0I(345, "", 7, CF_MorphActor);
        AddCodeDataACS0I(346, "", 2, CF_UnMorphActor);
        AddCodeDataACS0I(347, "", 2, CF_GetPlayerInput);
        AddCodeDataACS0I(348, "", 1, CF_ClassifyActor);
        AddCodeDataACS0V(362, "", 8, CF_NoOpVoid);

        // ACSF extension functions
        AddFuncDataACS0B(12, CF_SetActivator);
        AddFuncDataACS0B(13, CF_SetActivatorToTarget);
        AddFuncDataACS0F(14, CF_GetThingViewHeight);
        AddFuncDataACS0I(16, CF_GetPlayerAir);
        AddFuncDataACS0I(17, CF_SetPlayerAir);
        AddFuncDataACS0V(18, CF_NoOpVoid);
        AddFuncDataACS0I(19, CF_GetPlayerArmor);
        AddFuncDataACS0I(22, CF_CheckActorProperty);
        AddFuncDataACS0I(24, CF_SetThingUserVar);
        AddFuncDataACS0I(25, CF_GetThingUserVar);
        AddFuncDataACS0I(26, CF_RadiusQuake2);
        AddFuncDataACS0I(27, CF_CheckActorClass);
        AddFuncDataACS0V(28, CF_SetThingUserArr);
        AddFuncDataACS0I(29, CF_GetThingUserArr);
        AddFuncDataACS0V(30, CF_NoOpVoid);
        AddFuncDataACS0V(31, CF_NoOpVoid);
        AddFuncDataACS0V(32, CF_NoOpVoid);
        AddFuncDataACS0F(33, CF_NoOpDouble);
        AddFuncDataACS0F(34, CF_NoOpDouble);
        AddFuncDataACS0I(35, CF_CheckSight);
        AddFuncDataACS0V(37, CF_NoOpVoid);
        AddFuncDataACS0B(38, CF_SetPointer);
        AddFuncDataACS0I(39, CF_AcsNamedExecute);
        AddFuncDataACS0I(40, CF_AcsNamedSuspend);
        AddFuncDataACS0I(41, CF_AcsNamedTerminate);
        AddFuncDataACS0I(44, CF_AcsNamedExecuteWithResult);
        AddFuncDataACS0I(45, CF_AcsNamedExecuteAlways);
        AddFuncDataACS0V(51, CF_SetHudClipRect);
        AddFuncDataACS0V(52, CF_SetHudWrapWidth);
        AddFuncDataACS0V(53, CF_SetCVar);
        AddFuncDataACS0I(54, CF_GetUserCVar);
        AddFuncDataACS0V(55, CF_SetUserCVar);
        AddFuncDataACS0I(56, CF_GetCVarStringIndex);
        AddFuncDataACS0V(57, CF_SetCVarString);
        AddFuncDataACS0I(58, CF_GetUserCVarStringIndex);
        AddFuncDataACS0V(59, CF_SetUserCVarString);
        AddFuncDataACS0V(60, CF_LineAttack);
        AddFuncDataACS0V(61, CF_PlaySound);
        AddFuncDataACS0V(62, CF_StopSound);
        AddFuncDataACS0I(68, CF_GetThingTypeIndex);
        AddFuncDataACS0I(69, CF_GetWeaponIndex);
        AddFuncDataACS0I(70, CF_SoundVolume);
        AddFuncDataACS0V(71, CF_PlaySound);
        AddFuncDataACS0I(72, CF_SpawnDecal);
        AddFuncDataACS0B(73, CF_CheckFont);
        AddFuncDataACS0I(74, CF_DropItem);
        AddFuncDataACS0B(75, CF_CheckFlag);
        AddFuncDataACS0V(76, CF_SetLineActivation);
        AddFuncDataACS0I(77, CF_GetLineActivation);
        AddFuncDataACS0I(78, CF_GetThingPowerupTics);
        AddFuncDataACS0V(79, CF_ChangeActorAngle);
        AddFuncDataACS0V(80, CF_ChangeActorPitch);
        AddFuncDataACS0I(81, CF_GetArmorInfo);
        AddFuncDataACS0V(82, CF_DropInventory);
        AddFuncDataACS0I(83, CF_PickThing);
        AddFuncDataACS0B(84, CF_IsPointerEqual);
        AddFuncDataACS0B(85, CF_CanRaiseThing);
        AddFuncDataACS0V(86, CF_SetThingTeleFog);
        AddFuncDataACS0I(87, CF_SwapThingTeleFog);
        AddFuncDataACS0V(88, CF_SetThingRoll);
        AddFuncDataACS0V(89, CF_SetThingRoll);
        AddFuncDataACS0F(90, CF_GetThingRoll);
        AddFuncDataACS0B(91, CF_QuakeEx);
        AddFuncDataACS0B(92, CF_Warp);
        AddFuncDataACS0I(93, CF_GetMaxInventory);
        AddFuncDataACS0V(94, CF_SetSectorDamage);
        AddFuncDataACS0V(95, CF_NoOpVoid);
        AddFuncDataACS0V(96, CF_SpawnParticle);
        AddFuncDataACS0V(97, CF_SetMusicVolume);
        AddFuncDataACS0B(98, CF_CheckProximity);
        AddFuncDataACS0B(99, CF_CheckActorState);
        AddFuncDataACS0B(200, CF_CheckClass);
        AddFuncDataACS0I(201, CF_DamageActor);
        AddFuncDataACS0I(202, CF_SetActorFlag);
        AddFuncDataACS0V(203, CF_SetTranslation);
        AddFuncDataACS0I(204, CF_GetActorFloorTextureIndex);
        AddFuncDataACS0I(205, CF_NoOpInt);
        AddFuncDataACS0I(206, CF_StrArg);
        AddFuncDataACS0I(210, CF_ScriptCall);
        AddFuncDataACS0V(211, CF_NoOpVoid);
        AddFuncDataACS0I(212, CF_GetSectorHealth);
        AddFuncDataACS0I(213, CF_GetLineHealth);
        AddFuncDataACS0V(214, CF_NoOpVoid);
        AddFuncDataACS0I(215, CF_GetNetID);
        AddFuncDataACS0B(216, CF_SetActivatorByNetID);
        AddFuncDataACS0V(302, CF_SetAirFriction);
        AddFuncDataACS0V(303, CF_NoOpVoid);
        AddFuncDataACS0V(400, CF_NoOpVoid);
    }

    private const int LastWeaponStringSentinel = -0x7FFF0001;
    private const int UnknownStringSentinel = -0x7FFF0002;
    private string m_lastQueriedWeapon = string.Empty;

    private byte[] BuildSyntheticStringsModule()
    {
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(256);

        void AddStr(string? s)
        {
            if (string.IsNullOrEmpty(s))
                return;
            if (s.IndexOf('\0') >= 0)
                s = s.Replace("\0", string.Empty);
            if (s.Length > 0 && unique.Add(s))
                list.Add(s);
        }

        AddStr("None");

        var lang = m_world.ArchiveCollection.Language;
        var defs = m_world.EntityManager.DefinitionComposer.GetEntityDefinitions();
        for (int i = 0; i < defs.Count; i++)
        {
            var d = defs[i];
            AddStr(d.Name);
            if (!string.IsNullOrEmpty(d.Properties.Tag))
            {
                string tag = d.Properties.Tag;
                AddStr(tag);
                if (tag[0] == '$')
                    AddStr(lang.GetMessage(tag));
            }
        }

        var sectors = m_world.Sectors;
        var texMgr = m_world.TextureManager;
        for (int i = 0; i < sectors.Count; i++)
        {
            var s = sectors[i];
            AddStr(texMgr.GetTexture(s.Floor.TextureHandle).Name);
            AddStr(texMgr.GetTexture(s.Ceiling.TextureHandle).Name);
        }

        foreach (string pc in m_world.GameInfo.PlayerClasses)
            AddStr(pc);

        foreach (string pc in m_world.ArchiveCollection.Definitions.KeyConf.PlayerClasses)
            AddStr(pc);

        foreach (var kv in m_world.ArchiveCollection.Definitions.CVarInfo.Entries)
        {
            if (kv.Value.Type == CVarInfoType.String)
                AddStr(kv.Value.DefaultValue);
        }

        int count = list.Count;
        var utf8List = new byte[count][];
        int strDataSize = 0;
        for (int i = 0; i < count; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(list[i]);
            utf8List[i] = bytes;
            strDataSize += bytes.Length + 1;
        }

        int bodySize = 12 + count * 4 + strDataSize;
        int paddedBodySize = (bodySize + 3) & ~3;
        byte[] result = new byte[8 + 8 + paddedBodySize];

        using var ms = new MemoryStream(result);
        using var bw = new BinaryWriter(ms);
        // ACSE header
        bw.Write((byte)'A');
        bw.Write((byte)'C');
        bw.Write((byte)'S');
        bw.Write((byte)'E');
        bw.Write(8); // chunkStart

        // STRL chunk header
        bw.Write((byte)'S');
        bw.Write((byte)'T');
        bw.Write((byte)'R');
        bw.Write((byte)'L');
        bw.Write(paddedBodySize);

        // STRL body
        bw.Write(0);
        bw.Write(count);
        bw.Write(0);

        int relOffset = 12 + count * 4;
        for (int i = 0; i < count; i++)
        {
            bw.Write(relOffset);
            relOffset += utf8List[i].Length + 1;
        }

        for (int i = 0; i < count; i++)
        {
            bw.Write(utf8List[i]);
            bw.Write((byte)0);
        }

        return result;
    }

    private static int GetPlayerPropCheatsMask(int prop) => prop switch
    {
        0 => 64,       // PROP_FROZEN -> CF_FROZEN
        1 => 8,        // PROP_NOTARGET -> CF_NOTARGET
        2 => 1024,     // PROP_INSTANTWEAPONSWITCH -> CF_INSTANTWEAPSWITCH
        4 => 2048,     // PROP_TOTALLYFROZEN -> CF_TOTALLYFROZEN
        5 => 2,        // PROP_INVULNERABILITY -> CF_GODMODE
        16 => 32768,   // PROP_BUDDHA -> CF_BUDDHA
        17 => 262144,  // PROP_BUDDHA2 -> CF_BUDDHA2
        21 => 2,       // PROP_GODMODE -> CF_GODMODE
        22 => 131072,  // PROP_GODMODE2 -> CF_GODMODE2
        _ => 0
    };

    private void ApplyPlayerProperty(Player player, int set, int prop)
    {
        int mask = GetPlayerPropCheatsMask(prop);
        if (mask != 0)
        {
            if (set != 0)
                player.ScriptCheatsMask |= mask;
            else
                player.ScriptCheatsMask &= ~mask;
        }
        switch (prop)
        {
            case 3: // PROP_FLY
                player.Flags.SetNoGravity(set != 0);
                break;
            case 5: // PROP_INVULNERABILITY (ZDoom sets CF_GODMODE / CF_GODMODE2 without a screen colormap)
                if (set == 2)
                    player.ScriptCheatsMask = (player.ScriptCheatsMask & ~2) | 131072;
                else if (set != 0)
                    player.ScriptCheatsMask = (player.ScriptCheatsMask & ~131072) | 2;
                else
                    player.ScriptCheatsMask &= ~(2 | 131072);
                break;
            case 6: // PROP_STRENGTH
                ApplyPowerupProperty(player, m_world, "Berserk", set);
                break;
            case 7: // PROP_INVISIBILITY
                ApplyPowerupProperty(player, m_world, "BlurSphere", set);
                break;
            case 8: // PROP_RADIATIONSUIT
                ApplyPowerupProperty(player, m_world, "RadSuit", set);
                break;
            case 9: // PROP_ALLMAP
                if (set != 0 && m_world.EntityManager.DefinitionComposer.GetByName("Allmap") is { } allmapDef)
                    player.GiveItem(allmapDef, null, pickupFlash: false);
                break;
            case 10: // PROP_INFRARED
                ApplyPowerupProperty(player, m_world, "Infrared", set);
                break;
            case 12: // PROP_FLIGHT
                player.Flags.SetNoGravity(set != 0);
                break;
            case 15: // PROP_SPEED
                player.ScriptSpeedMultiplier = set != 0 ? Math.Max(player.ScriptSpeedMultiplier, 1.5) : 1.0;
                break;
        }
    }

    internal void HandleSetPlayerProperty(Entity? activator, int allPlayers, int set, int prop)
    {
        if (allPlayers != 0)
        {
            var players = m_world.EntityManager.Players;
            for (int i = 0; i < players.Count; i++)
                ApplyPlayerProperty(players[i], set, prop);
            return;
        }

        var player = activator?.PlayerObj ?? m_world.Player;
        if (player != null)
            ApplyPlayerProperty(player, set, prop);
    }

    private int CF_PlayerHealth(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        (thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player)?.Health ?? 0;

    private int CF_PlayerArmorPoints(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        (thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player)?.Armor ?? 0;

    private static int CF_PlayerFrags(ThreadHandle thread, ReadOnlySpan<uint> args) => 0;

    private int CF_SinglePlayer(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        m_world.WorldType == Helion.World.WorldType.SinglePlayer ? 1 : 0;

    private int CF_GameTypeSoloNet(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (m_world.Config.Game.SoloNet && m_world.EntityManager.GetRealPlayerCount() <= 1)
            return (int)ZGameType.SinglePlayer;
        return CF_GameType(thread, args);
    }

    private int CF_SinglePlayerSoloNet(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (m_world.Config.Game.SoloNet && m_world.EntityManager.GetRealPlayerCount() <= 1)
            return 1;
        return CF_SinglePlayer(thread, args);
    }

    private void CF_SetAirControl(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        m_world.ScriptAirControl = Math.Clamp(args.GetDouble(0), 0.0, 10.0);
    }
    private static void CF_NoOpVoid(ThreadHandle thread, ReadOnlySpan<uint> args) { }
    private static int CF_NoOpInt(ThreadHandle thread, ReadOnlySpan<uint> args) => 0;
    private static bool CF_NoOpBool(ThreadHandle thread, ReadOnlySpan<uint> args) => false;
    private static double CF_NoOpDouble(ThreadHandle thread, ReadOnlySpan<uint> args) => 0.0;

    private string? ResolvePrintLocale(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string key = args.GetString(thread, 0);
        if (string.IsNullOrEmpty(key))
            return null;
        string lookup = key[0] == '$' ? key : "$" + key;
        string resolved = m_world.ArchiveCollection.Language.GetMessage(lookup);
        return string.IsNullOrEmpty(resolved) ? key : resolved;
    }

    private string? ResolvePrintBind(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string cmd = args.GetString(thread, 0);
        if (string.IsNullOrEmpty(cmd))
            return null;
        string? bound = null;
        var keys = m_world.Config.Keys.GetEffectiveKeyMapping();
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i].Command.Equals(cmd, StringComparison.OrdinalIgnoreCase))
            {
                bound = keys[i].Key.ToString();
                break;
            }
        }
        return bound ?? cmd;
    }

    private void CF_PrintLocale(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (ResolvePrintLocale(thread, args) is { Length: > 0 } text)
            thread.AppendToPrintBuf(text);
    }

    private void CF_PrintBind(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (ResolvePrintBind(thread, args) is { Length: > 0 } text)
            thread.AppendToPrintBuf(text);
    }

    private void CF_CsBeginPrint(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        GetThreadHud(thread).BeginCsPrint();
    }

    private void CF_CsPrintString(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var span = args.GetStringSpan(thread, 0);
        if (span.Length > 0)
            GetThreadHud(thread).GetActiveCsPrintBuilder().Append(span);
    }

    private void CF_CsPrintNumber(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        Span<char> buf = stackalloc char[16];
        if (args.Get(0).TryFormat(buf, out int written, default, CultureInfo.InvariantCulture))
            GetThreadHud(thread).GetActiveCsPrintBuilder().Append(buf[..written]);
    }

    private void CF_CsPrintChar(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        char c = (char)(args.GetU(0) & 0xFF);
        if (c != '\0')
            GetThreadHud(thread).GetActiveCsPrintBuilder().Append(c);
    }

    private void CF_CsPrintFixed(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        FormatAcsFixed(GetThreadHud(thread).GetActiveCsPrintBuilder(), args.Get(0));
    }

    internal static void FormatAcsFixed(StringBuilder sb, int raw)
    {
        // Matches ACSVM/ZDoom fixed-point printing (16.16 signed fixed formatted as decimal).
        if (raw == 0)
        {
            sb.Append('0');
            return;
        }

        uint mag;
        if (raw < 0)
        {
            sb.Append('-');
            mag = unchecked((uint)(-(long)raw));
        }
        else
        {
            mag = (uint)raw;
        }

        uint intPart = mag >> 16;
        uint fracPart = mag & 0xFFFF;
        Span<char> buf = stackalloc char[16];
        if (intPart.TryFormat(buf, out int written, default, CultureInfo.InvariantCulture))
            sb.Append(buf[..written]);

        if (fracPart == 0)
            return;

        // Compute 5 rounded decimal fractional digits matching ACSVM PrintBuf::format("%g"/fixed)
        uint scaled = (uint)(((ulong)fracPart * 100000 + 32768) >> 16);
        if (scaled >= 100000)
        {
            // Carry into integer part
            sb.Length -= written;
            if ((intPart + 1).TryFormat(buf, out written, default, CultureInfo.InvariantCulture))
                sb.Append(buf[..written]);
            return;
        }

        if (scaled == 0)
            return;

        sb.Append('.');
        Span<char> fracBuf = stackalloc char[5];
        for (int i = 4; i >= 0; i--)
        {
            fracBuf[i] = (char)('0' + (scaled % 10));
            scaled /= 10;
        }
        int end = 5;
        while (end > 1 && fracBuf[end - 1] == '0')
            end--;
        sb.Append(fracBuf[..end]);
    }

    private void CF_CsPrintBinary(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        uint v = args.GetU(0);
        Span<char> buf = stackalloc char[32];
        int pos = 32;
        do
        {
            buf[--pos] = (char)('0' + (v & 1));
            v >>= 1;
        } while (v != 0);
        GetThreadHud(thread).GetActiveCsPrintBuilder().Append(buf[pos..]);
    }

    private void CF_CsPrintHex(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        Span<char> buf = stackalloc char[8];
        if (args.GetU(0).TryFormat(buf, out int written, "X", CultureInfo.InvariantCulture))
            GetThreadHud(thread).GetActiveCsPrintBuilder().Append(buf[..written]);
    }

    private void CF_CsPrintName(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (ResolvePrintName(args.Get(0)) is { Length: > 0 } print)
            GetThreadHud(thread).GetActiveCsPrintBuilder().Append(print);
    }

    private void CF_CsPrintLocale(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (ResolvePrintLocale(thread, args) is { Length: > 0 } text)
            GetThreadHud(thread).GetActiveCsPrintBuilder().Append(text);
    }

    private void CF_CsPrintBind(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (ResolvePrintBind(thread, args) is { Length: > 0 } text)
            GetThreadHud(thread).GetActiveCsPrintBuilder().Append(text);
    }

    private void CF_CsEndPrint(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        DoPrintText(thread, ctx, ctx.EndCsPrint());
    }

    private void CF_CsEndPrintBold(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        DoPrintText(thread, ctx, ctx.EndCsPrint());
    }

    private void CF_CsPrintHudMore(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        ctx.PendingCsHudText = ctx.EndCsPrint();
        ctx.SawOpt = false;
    }

    private void CF_CsEndLog(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string text = GetThreadHud(thread).EndCsPrint();
        if (!string.IsNullOrEmpty(text))
            Log.Info(text);
    }

    private double CF_GetThingViewHeight(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        return ent?.PlayerObj?.ViewHeight ?? 41.0;
    }

    private int CF_CheckActorFloorTexture(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null) return 0;
        var tex = args.GetStringSpan(thread, 1);
        int handle = ent.Sector.Floor.TextureHandle;
        var img = m_world.TextureManager.GetTexture(handle);
        return img.Name.AsSpan().Equals(tex, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    private int CF_CheckActorCeilingTexture(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null) return 0;
        var tex = args.GetStringSpan(thread, 1);
        int handle = ent.Sector.Ceiling.TextureHandle;
        var img = m_world.TextureManager.GetTexture(handle);
        return img.Name.AsSpan().Equals(tex, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    private int CF_GetActorLightLevel(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        return ent?.Sector.LightLevel ?? 160;
    }

    private int CF_GetActorFloorTextureIndex(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null) return 0;
        var img = m_world.TextureManager.GetTexture(ent.Sector.Floor.TextureHandle);
        return FindAcsStringIndex(thread, img.Name);
    }

    private void CF_PrintHudMore(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        ctx.PendingCsHudText = null;
        ctx.SawOpt = false;
    }

    private void CF_PrintHudOpt(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        ctx.Type = args.Get(0);
        ctx.Id = args.Get(1);
        ctx.Color = args.Get(2);
        ctx.X = args.GetDouble(3);
        ctx.Y = args.GetDouble(4);
        ctx.Hold = args.GetDouble(5);
        ctx.SawOpt = true;
    }

    private void CF_PrintHudEndNoOpt(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        ctx.Type = args.Get(0);
        ctx.Id = args.Get(1);
        ctx.Color = args.Get(2);
        ctx.X = args.GetDouble(3);
        ctx.Y = args.GetDouble(4);
        ctx.Hold = args.GetDouble(5);
        ctx.SawOpt = false;
        FinishHudMessage(thread, ctx, ReadOnlySpan<uint>.Empty);
    }

    private void CF_PrintHudEndWithOpt(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        FinishHudMessage(thread, ctx, args);
    }

    private void FinishHudMessage(ThreadHandle thread, ThreadHudContext ctx, ReadOnlySpan<uint> optArgs)
    {
        string text;
        if (ctx.PendingCsHudText != null)
        {
            text = ctx.PendingCsHudText;
            ctx.PendingCsHudText = null;
        }
        else
        {
            text = thread.GetPrintBuf();
        }
        int type = ctx.Type;
        int id = ctx.Id;
        int color = ctx.Color;
        double x = ctx.X;
        double y = ctx.Y;
        double holdTime = ctx.Hold;
        double fadeInTime = 0.0;
        double fadeOutTime = 0.0;
        float alpha = 1.0f;

        int baseType = type & 0xFF;
        bool hasAlpha = (unchecked((uint)type) & AcsHudState.HudMsgAlphaFlag) != 0;

        // ZDoom optArgs order matches p_acs.cpp Stack[optstart + 0, +1, +2]:
        //   Plain (0):          [alpha]
        //   FadeOut (1):        fadeTime, [alpha]
        //   TypeOn (2):         typeTime, fadeTime, [alpha]
        //   FadeInOut (3):      inTime, outTime, [alpha]
        if (baseType == AcsHudState.HudMsgFadeOut)
        {
            fadeOutTime = optArgs.Length >= 1 ? Math.Max(0.0, optArgs.GetDouble(0)) : 0.5;
            if (hasAlpha && optArgs.Length >= 2)
                alpha = (float)Math.Clamp(optArgs.GetDouble(1), 0.0, 1.0);
        }
        else if (baseType == AcsHudState.HudMsgTypeOn || baseType == AcsHudState.HudMsgFadeInOut)
        {
            fadeInTime = optArgs.Length >= 1 ? Math.Max(0.0, optArgs.GetDouble(0)) : 0.5;
            fadeOutTime = optArgs.Length >= 2 ? Math.Max(0.0, optArgs.GetDouble(1)) : 0.5;
            if (hasAlpha && optArgs.Length >= 3)
                alpha = (float)Math.Clamp(optArgs.GetDouble(2), 0.0, 1.0);
        }
        else if (hasAlpha && optArgs.Length >= 1)
        {
            alpha = (float)Math.Clamp(optArgs.GetDouble(0), 0.0, 1.0);
        }

        ctx.SawOpt = false;

        int holdTics = holdTime <= 0 ? 0 : Math.Max(1, (int)Math.Round(holdTime * Constants.TicksPerSecond));
        int fadeInTics = fadeInTime <= 0 ? 0 : Math.Max(1, (int)Math.Round(fadeInTime * Constants.TicksPerSecond));
        int fadeOutTics = fadeOutTime <= 0 ? 0 : Math.Max(1, (int)Math.Round(fadeOutTime * Constants.TicksPerSecond));
        string? colorString = (unchecked((uint)type) & AcsHudState.HudMsgColorStringFlag) != 0
            ? thread.GetStringSpan(0, unchecked((uint)color)).ToString()
            : null;

        Hud.AddOrUpdateMessage(
            id,
            type,
            color,
            text,
            ctx.CurrentFont,
            x,
            y,
            ctx.HudWidth,
            ctx.HudHeight,
            holdTics,
            fadeInTics,
            fadeOutTics,
            alpha,
            typeTimePerCharSec: baseType == AcsHudState.HudMsgTypeOn ? fadeInTime : 0.0,
            clipX: ctx.ClipX,
            clipY: ctx.ClipY,
            clipW: ctx.ClipW,
            clipH: ctx.ClipH,
            wrapWidth: ctx.WrapWidth,
            statusBar: ctx.StatusBar,
            colorString: colorString);

        if ((unchecked((uint)type) & AcsHudState.HudMsgLogFlag) != 0 && !string.IsNullOrEmpty(text))
            m_world.DisplayMessage(new Helion.World.DisplayMessageArgs(text, thread.GetActivator(m_world)?.PlayerObj, null, SuppressHudDraw: true));
    }

    private void CF_SetFont(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        var fontSpan = args.GetStringSpan(thread, 0);
        if (!ctx.CurrentFont.AsSpan().Equals(fontSpan, StringComparison.Ordinal))
            ctx.CurrentFont = fontSpan.Length == 0 ? string.Empty : fontSpan.ToString();
    }

    private void CF_FadeTo(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        byte r = (byte)Math.Clamp(args.Get(0), 0, 255);
        byte g = (byte)Math.Clamp(args.Get(1), 0, 255);
        byte b = (byte)Math.Clamp(args.Get(2), 0, 255);
        float amount = (float)Math.Clamp(args.GetDouble(3), 0.0, 1.0);
        double seconds = Math.Max(0.0, args.GetDouble(4));
        Hud.FadeTo(r, g, b, amount, Math.Min(seconds, 10.0));
    }

    private void CF_FadeRange(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        byte r1 = (byte)Math.Clamp(args.Get(0), 0, 255);
        byte g1 = (byte)Math.Clamp(args.Get(1), 0, 255);
        byte b1 = (byte)Math.Clamp(args.Get(2), 0, 255);
        float a1 = (float)Math.Clamp(args.GetDouble(3), 0.0, 1.0);
        byte r2 = (byte)Math.Clamp(args.Get(4), 0, 255);
        byte g2 = (byte)Math.Clamp(args.Get(5), 0, 255);
        byte b2 = (byte)Math.Clamp(args.Get(6), 0, 255);
        float a2 = (float)Math.Clamp(args.GetDouble(7), 0.0, 1.0);
        double seconds = Math.Max(0.05, args.GetDouble(8));
        Hud.SetFadeRange(r1, g1, b1, a1, r2, g2, b2, a2, Math.Min(seconds, 10.0));
    }

    private void CF_FadeCancel(ThreadHandle thread, ReadOnlySpan<uint> args) => Hud.CancelFade();

    private int CF_CheckWeapon(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var player = thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player;
        if (player?.Weapon == null)
            return 0;
        var name = args.GetStringSpan(thread, 0);
        return player.Weapon.Definition.Name.AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    private int CF_SetWeapon(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var player = thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player;
        if (player == null)
            return 0;

        int rawArg = args.Get(0);
        string name = rawArg == LastWeaponStringSentinel ? m_lastQueriedWeapon : args.GetString(thread, 0);
        if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(m_lastQueriedWeapon))
            name = m_lastQueriedWeapon;

        var weapon = player.Inventory.Weapons.GetWeapon(name);
        if (weapon == null)
            return 0;

        if (ReferenceEquals(player.Weapon, weapon) && ReferenceEquals(player.AnimationWeapon, weapon))
            return 1;

        return player.ChangeWeapon(weapon) ? 1 : 0;
    }

    private int FindAcsStringIndex(ThreadHandle thread, string value, int notFoundValue = 0)
    {
        if (string.IsNullOrEmpty(value))
            return notFoundValue;

        uint len = GetTableStringLength();
        if (len < m_indexedTableLength)
        {
            m_acsStringIndexCache.Clear();
            m_indexedTableLength = 0;
        }

        if (len > m_indexedTableLength)
        {
            for (uint i = m_indexedTableLength; i < len; i++)
            {
                string tableStr = GetTableString(i);
                if (string.IsNullOrEmpty(tableStr) || m_acsStringIndexCache.ContainsKey(tableStr))
                    continue;

                // ACSVM global StringTable indices are negative (~i or -i) so they don't collide with
                // module-local string indices; verify once per entry via thread.GetStringSpan.
                uint inv = ~i;
                int resolved;
                if (thread.GetStringSpan(0, inv).Equals(tableStr, StringComparison.OrdinalIgnoreCase))
                    resolved = unchecked((int)inv);
                else if (i != 0 && thread.GetStringSpan(0, unchecked(0u - i)).Equals(tableStr, StringComparison.OrdinalIgnoreCase))
                    resolved = unchecked((int)(0u - i));
                else
                    resolved = unchecked((int)i);

                m_acsStringIndexCache[tableStr] = resolved;
            }
            m_indexedTableLength = len;
        }

        return m_acsStringIndexCache.TryGetValue(value, out int cached) ? cached : notFoundValue;
    }

    private ThreadInfoData CreateInheritedThreadInfo(ThreadHandle thread)
    {
        var info = thread.GetThreadInfo();
        var activator = thread.GetActivator(m_world);
        return new ThreadInfoData(activator?.Id ?? -1, info.Line, info.Side, AllocateThreadInvocationId());
    }

    private uint ResolveAcsTargetMapId(ReadOnlySpan<uint> args, int mapArgIndex)
    {
        uint mapNum = args.Length > mapArgIndex ? args[mapArgIndex] : 0;
        return mapNum != 0 ? mapNum : (uint)m_world.MapInfo.LevelNumber;
    }

    private int CF_AcsNamedExecute(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 1)
            return 0;
        string name = args.GetString(thread, 0);
        uint mapId = ResolveAcsTargetMapId(args, 1);
        int argc = Math.Max(0, Math.Min(3, args.Length - 2));
        uint[] scriptArgs = argc == 0 ? [] : new uint[argc];
        for (int i = 0; i < argc; i++)
            scriptArgs[i] = args[i + 2];
        var tInfo = CreateInheritedThreadInfo(thread);
        int prevParentInv = m_currentCallParentInvocationId;
        m_currentCallParentInvocationId = thread.GetThreadInfo().PolyObj;
        try
        {
            return ScriptStart(name, 0, mapId, scriptArgs, tInfo) ? 1 : 0;
        }
        finally
        {
            m_currentCallParentInvocationId = prevParentInv;
        }
    }

    private int CF_AcsNamedExecuteAlways(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 1)
            return 0;
        string name = args.GetString(thread, 0);
        uint mapId = ResolveAcsTargetMapId(args, 1);
        int argc = Math.Max(0, Math.Min(3, args.Length - 2));
        uint[] scriptArgs = argc == 0 ? [] : new uint[argc];
        for (int i = 0; i < argc; i++)
            scriptArgs[i] = args[i + 2];
        var tInfo = CreateInheritedThreadInfo(thread);
        int prevParentInv = m_currentCallParentInvocationId;
        m_currentCallParentInvocationId = thread.GetThreadInfo().PolyObj;
        try
        {
            return ScriptStartForced(name, 0, mapId, scriptArgs, tInfo) ? 1 : 0;
        }
        finally
        {
            m_currentCallParentInvocationId = prevParentInv;
        }
    }

    private int CF_AcsNamedExecuteWithResult(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 1)
            return 0;
        string name = args.GetString(thread, 0);
        int argc = Math.Max(0, Math.Min(4, args.Length - 1));
        uint[] scriptArgs = argc == 0 ? [] : new uint[argc];
        for (int i = 0; i < argc; i++)
            scriptArgs[i] = args[i + 1];
        var tInfo = CreateInheritedThreadInfo(thread);
        int prevParentInv = m_currentCallParentInvocationId;
        m_currentCallParentInvocationId = thread.GetThreadInfo().PolyObj;
        try
        {
            return unchecked((int)ScriptStartResult(name, scriptArgs, tInfo));
        }
        finally
        {
            m_currentCallParentInvocationId = prevParentInv;
        }
    }

    private int CF_AcsNamedSuspend(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 1)
            return 0;
        string name = args.GetString(thread, 0);
        uint mapId = ResolveAcsTargetMapId(args, 1);
        return ScriptPause(name, 0, mapId) ? 1 : 0;
    }

    private int CF_AcsNamedTerminate(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 1)
            return 0;
        string name = args.GetString(thread, 0);
        uint mapId = ResolveAcsTargetMapId(args, 1);
        return ScriptStop(name, 0, mapId) ? 1 : 0;
    }

    private int CF_GetWeaponIndex(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var player = thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player;
        string weaponName = player?.Weapon?.Definition.Name ?? string.Empty;
        m_lastQueriedWeapon = weaponName;
        int idx = FindAcsStringIndex(thread, weaponName);
        if (idx == 0 && !string.IsNullOrEmpty(weaponName))
            return LastWeaponStringSentinel;
        return idx;
    }

    private int CF_GetCVarStringIndex(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        FindAcsStringIndex(thread, ReadCVarString(args.GetStringSpan(thread, 0)));

    private int CF_GetUserCVarStringIndex(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        FindAcsStringIndex(thread, ReadCVarString(args.GetStringSpan(thread, 1)));

    private string? GetDeclaredModPlayerClass()
    {
        if (!string.IsNullOrEmpty(m_world.Config.Game.SelectedPlayerClass))
            return m_world.Config.Game.SelectedPlayerClass;
        if (m_world.GameInfo.PlayerClasses.Count > 0)
            return m_world.GameInfo.PlayerClasses[0];
        if (m_world.ArchiveCollection.Definitions.KeyConf.PlayerClasses.Count > 0)
            return m_world.ArchiveCollection.Definitions.KeyConf.PlayerClasses[0];
        return null;
    }

    private int CF_GetThingTypeIndex(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null)
            return UnknownStringSentinel;

        if (ent.IsPlayer && ent.Definition.Name.Equals(Constants.PlayerClass, StringComparison.OrdinalIgnoreCase) &&
            GetDeclaredModPlayerClass() is { } modClass)
        {
            int modIdx = FindAcsStringIndex(thread, modClass, UnknownStringSentinel);
            if (modIdx != UnknownStringSentinel)
                return modIdx;
        }

        // Return a non-colliding sentinel when an actor class name is absent from the ACS string table
        // so equality comparisons against module string[0] (e.g. CheckList[0]) never false-match.
        return FindAcsStringIndex(thread, ent.Definition.Name, UnknownStringSentinel);
    }

    private static void ApplyActorProperty(ThreadHandle thread, Entity ent, int prop, int val, ReadOnlySpan<uint> args)
    {
        switch (prop)
        {
            case 0: ent.Health = val; break;
            case 1: // APROP_Speed
                double spd = Math.Max(0.0, MathHelper.FromFixed(val));
                if (ent.PlayerObj != null)
                    ent.PlayerObj.ScriptSpeedMultiplier = spd;
                else
                {
                    ent.ScriptSpeedOverride = spd;
                    ent.MonsterMovementSpeed = spd;
                }
                break;
            case 2: ent.Flags.SetAmbush(val != 0); break; // APROP_Ambush
            case 3: ent.Alpha = (float)Math.Clamp(MathHelper.FromFixed(val), 0.0, 1.0); break;
            case 4: ent.ScriptDamageOverride = Math.Max(0, val); break; // APROP_Damage
            case 10: // APROP_RenderStyle
                ent.RenderStyle = val switch
                {
                    0 => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.None,
                    2 or 4 or 68 => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Fuzzy,
                    5 or 67 => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Stencil,
                    64 or 3 => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Translucent,
                    65 => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Add,
                    66 => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Shaded,
                    69 => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Subtract,
                    70 => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.AddStencil,
                    71 => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.AddShaded,
                    _ => Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Normal
                };
                break;
            case 11: // APROP_Invulnerable
                ent.ScriptNoDamage = val != 0;
                ent.Flags.SetInvulnerable(val != 0);
                break;
            case 12: // APROP_JumpZ
                if (ent.PlayerObj != null)
                    ent.PlayerObj.ScriptJumpZ = MathHelper.FromFixed(val);
                break;
            case 13: ent.Flags.SetDropped(val != 0); break; // APROP_Dropped
            case 14: ent.ScriptFrightened = val != 0; SetZDoomFlag(ent, ZDoomEntityFlags.Frightened, val != 0); break;
            case 15: ent.Gravity = MathHelper.FromFixed(val); break;
            case 16: ent.SetFriendlyFlag(val != 0); break; // APROP_Friendly
            case 17: ent.ScriptSpawnHealthOverride = val; break;
            case 18: ent.Flags.SetDormant(val != 0); break; // APROP_Dormant
            case 20: // APROP_Species
                ent.ScriptSpecies = args.GetString(thread, 2);
                break;
            case 23: ent.Flags.SetNoTarget(val != 0); break; // APROP_Notarget
            case 26: ent.ScriptFrictionOverride = Math.Clamp(MathHelper.FromFixed(val), 0.0, 2.0); break; // APROP_Friction
            case 27: ent.ScriptDamageType = args.GetString(thread, 2); break; // APROP_DamageType
            case 29: ent.Scale = (MathHelper.FromFixed(val), ent.Scale.Y); break;
            case 30: ent.Scale = (ent.Scale.X, MathHelper.FromFixed(val)); break;
            case 31: ent.ScriptMassOverride = Math.Max(1, val); break; // APROP_Mass
            case 35: ent.Height = Math.Max(0.0, MathHelper.FromFixed(val)); break;
            case 36: ent.Radius = Math.Max(0.0, MathHelper.FromFixed(val)); break;
            case 37: ent.ReactionTime = val; break; // APROP_ReactionTime
            case 39: // APROP_ViewHeight
                if (ent.PlayerObj != null)
                {
                    double vh = Math.Max(1.0, MathHelper.FromFixed(val));
                    ent.PlayerObj.ScriptViewHeight = vh;
                    ent.PlayerObj.ViewHeight = vh;
                    ent.PlayerObj.DeltaViewHeight = 0;
                }
                break;
            case 41: // APROP_StencilColor
                ent.ScriptShadeColor = unchecked((uint)val);
                ent.HasStencilColor = true;
                break;
        }
    }

    private void CF_SetActorProperty(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        int prop = args.Get(1);
        int val = args.Get(2);

        if (tid != 0)
        {
            var list = m_world.FindByTid(tid);
            for (var node = list.Head; node != null; node = node.Next)
            {
                if (!node.Value.IsDisposed)
                {
                    ApplyActorProperty(thread, node.Value, prop, val, args);
                    node.Value.WakeForTick();
                }
            }
            return;
        }

        var ent = thread.GetActivator(m_world) ?? m_world.Player;
        if (ent != null)
        {
            ApplyActorProperty(thread, ent, prop, val, args);
            ent.WakeForTick();
        }
    }

    private int CF_GetActorProperty(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0) ?? m_world.Player;
        if (ent == null)
            return 0;

        int prop = args.Get(1);
        return prop switch
        {
            0 => ent.Health,
            1 => MathHelper.ToFixed(ent.PlayerObj != null
                ? ent.PlayerObj.ScriptSpeedMultiplier
                : (ent.ScriptSpeedOverride ?? ent.Properties.MonsterMovementSpeed)),
            2 => ent.Flags.Ambush() ? 1 : 0,
            3 => MathHelper.ToFixed(ent.Alpha),
            4 => ent.ScriptDamageOverride >= 0 ? ent.ScriptDamageOverride : ent.Properties.Damage.Value,
            5 => FindAcsStringIndex(thread, ent.Properties.SeeSound, UnknownStringSentinel),
            6 => FindAcsStringIndex(thread, ent.Properties.AttackSound, UnknownStringSentinel),
            7 => FindAcsStringIndex(thread, ent.Properties.PainSound, UnknownStringSentinel),
            8 => FindAcsStringIndex(thread, ent.Properties.DeathSound, UnknownStringSentinel),
            9 => FindAcsStringIndex(thread, ent.Properties.ActiveSound, UnknownStringSentinel),
            10 => ent.RenderStyle switch
            {
                Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.None => 0,
                Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Fuzzy => 2,
                Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Stencil => 5,
                Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Translucent => 64,
                Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Add => 65,
                Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Shaded => 66,
                Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Subtract => 69,
                Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.AddStencil => 70,
                Helion.Resources.Definitions.Decorate.Properties.Enums.RenderStyle.AddShaded => 71,
                _ => 1
            },
            11 => (ent.ScriptNoDamage || ent.Flags.Invulnerable()) ? 1 : 0,
            12 => MathHelper.ToFixed(ent.PlayerObj != null
                ? (ent.PlayerObj.ScriptJumpZ ?? ent.PlayerObj.Properties.Player.JumpZ)
                : 8.0),
            13 => ent.Flags.Dropped() ? 1 : 0,
            14 => ent.ScriptFrightened ? 1 : 0,
            15 => MathHelper.ToFixed(ent.Gravity),
            16 => ent.Flags.Friendly() ? 1 : 0,
            17 => ent.ScriptSpawnHealthOverride > 0 ? ent.ScriptSpawnHealthOverride : ent.Properties.Health,
            18 => ent.Flags.Dormant() ? 1 : 0,
            20 => FindAcsStringIndex(thread, ent.ScriptSpecies ?? ent.Definition.Name, UnknownStringSentinel),
            21 => GetActorNameTagIndex(thread, ent), // APROP_Nametag
            23 => ent.Flags.NoTarget() ? 1 : 0,
            24 => MathHelper.ToFixed(ent.Definition.Properties.DamageFactor),
            26 => MathHelper.ToFixed(ent.ScriptFrictionOverride ?? ent.Definition.Properties.Friction),
            27 => FindAcsStringIndex(thread, ent.ScriptDamageType ?? ent.Definition.Properties.DamageType ?? string.Empty, UnknownStringSentinel),
            28 => (int)ent.WaterSubmersionLevel,     // APROP_Waterlevel
            29 => MathHelper.ToFixed(ent.Scale.X),
            30 => MathHelper.ToFixed(ent.Scale.Y),
            31 => (int)ent.EffectiveMass,
            35 => MathHelper.ToFixed(ent.Height),
            36 => MathHelper.ToFixed(ent.Radius),
            37 => ent.ReactionTime,
            38 => MathHelper.ToFixed(ent.Properties.MeleeRange),
            39 => MathHelper.ToFixed(ent.PlayerObj != null
                ? (ent.PlayerObj.ScriptViewHeight ?? ent.PlayerObj.ViewHeight)
                : 41.0),
            41 => unchecked((int)ent.ScriptShadeColor),
            _ => 0
        };
    }

    private int GetActorNameTagIndex(ThreadHandle thread, Entity ent)
    {
        string tag = ent.Properties.Tag;
        if (!string.IsNullOrEmpty(tag))
        {
            if (tag[0] == '$')
                tag = m_world.ArchiveCollection.Language.GetMessage(tag);
            int tagIdx = FindAcsStringIndex(thread, tag, UnknownStringSentinel);
            if (tagIdx != UnknownStringSentinel)
                return tagIdx;
        }
        return FindAcsStringIndex(thread, ent.Definition.Name, UnknownStringSentinel);
    }

    private int CF_GetScreenW(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        Hud.ScreenWidth > 0 ? Hud.ScreenWidth : (m_world.ZScriptRuntime?.LastScreenWidth ?? 1920);

    private int CF_GetScreenH(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        Hud.ScreenHeight > 0 ? Hud.ScreenHeight : (m_world.ZScriptRuntime?.LastScreenHeight ?? 1080);

    private void CF_SetHudSize(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        ctx.HudWidth = Math.Max(0, args.Get(0));
        ctx.HudHeight = Math.Max(0, args.Get(1));
        ctx.StatusBar = args.Length > 2 && args.GetBool(2);
    }

    private int CF_GetCVar(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        return ReadCVarIntOrFixed(args.GetStringSpan(thread, 0));
    }

    private int CF_GetUserCVar(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        return ReadCVarIntOrFixed(args.GetStringSpan(thread, 1));
    }

    private int ReadCVarIntOrFixed(ReadOnlySpan<char> name)
    {
        var rt = m_world.ZScriptRuntime;
        if (rt != null && rt.TryGetCVar(name, out var cv))
        {
            return cv.Type == CVarInfoType.Float
                ? MathHelper.ToFixed(cv.FloatValue)
                : cv.IntValue;
        }

        if (m_world.ArchiveCollection.Definitions.CVarInfo.Entries
            .GetAlternateLookup<ReadOnlySpan<char>>()
            .TryGetValue(name, out var entry))
        {
            string val = Helion.World.WorldBase.ResolveCVarInfoValue(m_world, entry);
            if (entry.Type == CVarInfoType.Float && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                return MathHelper.ToFixed(dv);
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                return iv;
            if (bool.TryParse(val, out bool bv))
                return bv ? 1 : 0;
        }

        if (Helion.World.WorldBase.TryGetBuiltInCVarDefault(name, out string builtInDefault))
        {
            string val = m_world.Config.TryGetSavedCVarValue(name.ToString(), out string saved) ? saved : builtInDefault;
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                return iv;
        }

        return 0;
    }

    private void CF_SetCVar(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        WriteCVarInt(args.GetString(thread, 0), args.Get(1));

    private void CF_SetUserCVar(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        WriteCVarInt(args.GetString(thread, 1), args.Get(2));

    private void WriteCVarInt(string name, int val)
    {
        if (string.IsNullOrEmpty(name))
            return;

        string strVal = val.ToString(CultureInfo.InvariantCulture);
        CVarInfoType cvarType = CVarInfoType.Int;
        if (m_world.ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(name, out var entry))
        {
            cvarType = entry.Type;
            if (entry.Type == CVarInfoType.Float)
                strVal = MathHelper.FromFixed(val).ToString(CultureInfo.InvariantCulture);
        }

        var rt = m_world.ZScriptRuntime;
        if (rt != null)
        {
            var cv = rt.GetCVar(name);
            if (cv != null)
                cv.SetString(strVal);
            else
                rt.SetOrCreateCVar(name, cvarType, strVal);
            return;
        }

        if (entry != null)
        {
            bool isMenuCVar = m_world.ArchiveCollection.Definitions.MenuDef.IsMenuCVar(entry.Name);
            if (entry.IsServerScope && !isMenuCVar)
                m_world.GlobalData.SessionServerCVars[entry.Name] = strVal;
            if (entry.SaveToUserConfig || isMenuCVar)
                m_world.Config.SetSavedCVarValue(entry.Name, strVal);
            m_world.OnModCVarChanged(entry.Name);
        }
        else if (Helion.World.WorldBase.TryGetBuiltInCVarDefault(name, out _))
        {
            m_world.Config.SetSavedCVarValue(name, strVal);
            m_world.OnModCVarChanged(name);
        }
    }

    private string CF_GetCVarString(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        ReadCVarString(args.GetStringSpan(thread, 0));

    private string CF_GetUserCVarString(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        ReadCVarString(args.GetStringSpan(thread, 1));

    private string ReadCVarString(ReadOnlySpan<char> name)
    {
        if (m_world.ZScriptRuntime != null && m_world.ZScriptRuntime.TryGetCVar(name, out var cv))
            return cv.StringValue;
        if (m_world.ArchiveCollection.Definitions.CVarInfo.Entries
            .GetAlternateLookup<ReadOnlySpan<char>>()
            .TryGetValue(name, out var entry))
            return Helion.World.WorldBase.ResolveCVarInfoValue(m_world, entry);
        if (Helion.World.WorldBase.TryGetBuiltInCVarDefault(name, out string builtInDefault))
            return m_world.Config.TryGetSavedCVarValue(name.ToString(), out string saved) ? saved : builtInDefault;
        return string.Empty;
    }

    private void CF_SetCVarString(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        WriteCVarString(args.GetString(thread, 0), args.GetString(thread, 1));

    private void CF_SetUserCVarString(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        WriteCVarString(args.GetString(thread, 1), args.GetString(thread, 2));

    private void WriteCVarString(string name, string value)
    {
        if (string.IsNullOrEmpty(name))
            return;

        CVarInfoType cvarType = CVarInfoType.String;
        if (m_world.ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(name, out var entry))
            cvarType = entry.Type;

        var rt = m_world.ZScriptRuntime;
        if (rt != null)
        {
            var cv = rt.GetCVar(name);
            if (cv != null)
                cv.SetString(value);
            else
                rt.SetOrCreateCVar(name, cvarType, value);
            return;
        }

        if (entry != null)
        {
            bool isMenuCVar = m_world.ArchiveCollection.Definitions.MenuDef.IsMenuCVar(entry.Name);
            if (entry.IsServerScope && !isMenuCVar)
                m_world.GlobalData.SessionServerCVars[entry.Name] = value;
            if (entry.SaveToUserConfig || isMenuCVar)
                m_world.Config.SetSavedCVarValue(entry.Name, value);
            m_world.OnModCVarChanged(entry.Name);
        }
        else if (Helion.World.WorldBase.TryGetBuiltInCVarDefault(name, out _))
        {
            m_world.Config.SetSavedCVarValue(name, value);
            m_world.OnModCVarChanged(name);
        }
    }

    private int CF_GetLevelInfo(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int type = args.Get(0);
        return type switch
        {
            0 => m_world.MapInfo.ParTime,
            1 => m_world.MapInfo.Cluster,
            2 => m_world.MapInfo.LevelNumber,
            3 => m_world.LevelStats.TotalSecrets,
            4 => m_world.LevelStats.SecretCount,
            5 => m_world.LevelStats.TotalItems,
            6 => m_world.LevelStats.ItemCount,
            7 => m_world.LevelStats.TotalMonsters,
            8 => m_world.LevelStats.KillCount,
            9 => m_world.MapInfo.SuckTime,
            10 => 0, // LEVELINFO_COMPATFLAGS
            11 => 0, // LEVELINFO_COMPATFLAGS2
            _ => 0
        };
    }

    private int CF_PlayerInGame(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        args.Get(0) == 0 && m_world.Player != null ? 1 : 0;

    private static int CF_PlayerIsBot(ThreadHandle thread, ReadOnlySpan<uint> args) => 0;

    private void CF_EndLog(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string text = thread.GetPrintBuf();
        if (!string.IsNullOrEmpty(text))
            Log.Info(text);
    }

    private int CF_GetAmmoCap(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var player = thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player;
        if (player == null)
            return 0;
        var def = m_world.EntityManager.DefinitionComposer.GetAmmoDefinition(args.GetStringSpan(thread, 0));
        return def != null ? player.GetAmmoCapacity(def) : 0;
    }

    private void CF_SetAmmoCap(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var player = thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player;
        if (player == null)
            return;
        var def = m_world.EntityManager.DefinitionComposer.GetAmmoDefinition(args.GetStringSpan(thread, 0));
        if (def != null)
            player.SetAmmoCapacity(def, Math.Max(0, args.Get(1)));
    }

    private void CF_SetActorAngle(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        double rad = MathHelper.GetPositiveAngle(args.GetDouble(1) * 2.0 * Math.PI);
        ForEachTidOrActivator(thread, tid, e => e.SetInterpolatedAngle(rad, interpolate: true));
    }

    private void CF_SpawnProjectile(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        var typeName = args.GetStringSpan(thread, 1);
        var def = m_world.EntityManager.DefinitionComposer.GetByName(typeName);
        if (def == null)
            return;

        double angle = (args.Get(2) & 255) * (2.0 * Math.PI / 256.0);
        double speed = args.Get(3) / 8.0;
        double vspeed = args.Get(4) / 8.0;
        bool gravity = args.Get(5) != 0;
        int newTid = args.Get(6);

        void SpawnFrom(Entity spot)
        {
            if (spot.IsDisposed)
                return;
            // MapSpot/zero-height spawners fire from Position.Z; standard actors fire at default ProjectileAttackPos (Z+32).
            double zOffset = spot.Height <= 0 ? -32.0 : 0.0;
            var proj = m_world.FireProjectile(spot, angle, 0.0, 0.0, false, def, out _, zOffset: zOffset);
            if (proj == null || proj.IsDisposed)
                return;

            proj.Velocity.X = Math.Cos(angle) * speed;
            proj.Velocity.Y = Math.Sin(angle) * speed;
            proj.Velocity.Z = vspeed;
            if (gravity)
            {
                proj.Flags.ClearNoGravity();
                proj.Gravity = 0.125;
            }
            else
            {
                proj.Flags.SetNoGravity();
            }

            if (newTid != 0)
                m_world.EntityManager.SetThingId(proj, newTid);
        }

        if (tid == 0)
        {
            var act = thread.GetActivator(m_world);
            if (act != null)
                SpawnFrom(act);
            return;
        }

        var spots = m_world.FindByTid(tid);
        for (var node = spots.Head; node != null; node = node.Next)
            SpawnFrom(node.Value);
    }

    private void CF_ClrThingInv(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        ForEachTidOrActivator(thread, args.Get(0), ent =>
        {
            if (ent.PlayerObj != null)
                m_world.ClearInventory(ent.PlayerObj);
            else
                ent.ClearActorInventory();
            ent.ScriptInventory?.Clear();
        });
    }

    private void CF_AddThingInv(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string item = args.GetString(thread, 1);
        int amount = args.Get(2);
        var def = m_world.EntityManager.DefinitionComposer.ResolveInventoryDefinition(item);
        ForEachTidOrActivator(thread, args.Get(0), ent =>
        {
            if (ent.PlayerObj != null)
            {
                m_world.GiveInventory(ent.PlayerObj, item, amount);
                m_world.ZScriptRuntime?.GiveScriptInventory(ent, item, amount, includeNativePlayerInventory: false);
                return;
            }
            if (def != null && def.IsType("CustomInventory"))
            {
                for (int i = 0; i < amount; i++)
                    m_world.ExecuteCustomInventoryPickup(ent, def);
                return;
            }
            if (m_world.ZScriptRuntime?.GiveScriptInventory(ent, item, amount, includeNativePlayerInventory: false) == true)
                return;
            ent.GiveActorInventory(def, item, amount);
        });
    }

    private void CF_SubThingInv(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string item = args.GetString(thread, 1);
        int amount = args.Get(2);
        ForEachTidOrActivator(thread, args.Get(0), ent =>
        {
            if (ent.PlayerObj != null)
                m_world.TakeInventory(ent.PlayerObj, item, amount);
            else
                ent.TakeActorInventory(item, amount);
            m_world.ZScriptRuntime?.TakeScriptInventory(ent, item, amount, includeNativePlayerInventory: false);
        });
    }

    private int CF_GetThingInv(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null) return 0;
        var item = args.GetStringSpan(thread, 1);
        int count = ent.PlayerObj != null ? ent.PlayerObj.Inventory.CheckInventory(item) : ent.GetActorInventoryCount(item);
        if (count > 0) return count;
        if (ent.ScriptInventory == null || ent.ScriptInventory.Count == 0)
            return 0;
        return ZScriptWorldRuntime.CountScriptInventory(ent, item);
    }

    private int CF_PlayerClass(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int playerNum = args.Get(0);
        Player? player = playerNum < 0
            ? (thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player)
            : (m_world.EntityManager.GetRealPlayer(playerNum) ?? (playerNum == 0 ? m_world.Player : null));
        if (player == null)
            return -1;

        var classes = m_world.GameInfo.PlayerClasses.Count > 0
            ? m_world.GameInfo.PlayerClasses
            : m_world.ArchiveCollection.Definitions.KeyConf.PlayerClasses;
        for (int i = 0; i < classes.Count; i++)
        {
            if (player.Definition.Name.Equals(classes[i], StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return 0;
    }

    private int CF_GetPlayerProp(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int playerNum = args.Get(0);
        int prop = args.Get(1);
        Player? player = playerNum < 0
            ? (thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player)
            : (m_world.EntityManager.GetRealPlayer(playerNum) ?? (playerNum == 0 ? m_world.Player : null));
        if (player == null)
            return 0;

        switch (prop)
        {
            case 3: // PROP_FLY
            case 12: // PROP_FLIGHT
                return (player.Flags.NoGravity() || player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Flight)) ? 1 : 0;
            case 5: // PROP_INVULNERABILITY
                return ((player.ScriptCheatsMask & (2 | 131072)) != 0 || player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Invulnerable)) ? 1 : 0;
            case 6: // PROP_STRENGTH
                return player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Strength) ? 1 : 0;
            case 7: // PROP_INVISIBILITY
                return player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Invisibility) ? 1 : 0;
            case 8: // PROP_RADIATIONSUIT
                return player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.IronFeet) ? 1 : 0;
            case 9: // PROP_ALLMAP
                return player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.ComputerAreaMap) ? 1 : 0;
            case 10: // PROP_INFRARED
                return player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.LightAmp) ? 1 : 0;
            case 15: // PROP_SPEED
                return (player.ScriptSpeedMultiplier > 1.05 || player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Speed)) ? 1 : 0;
            case 16: // PROP_BUDDHA
                return ((player.ScriptCheatsMask & 32768) != 0 || player.Inventory.IsPowerupActive(Helion.World.Entities.Inventories.Powerups.PowerupType.Buddha)) ? 1 : 0;
        }

        int mask = GetPlayerPropCheatsMask(prop);
        return mask != 0 && (player.ScriptCheatsMask & mask) != 0 ? 1 : 0;
    }

    private double CF_GetActorPitch(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        return -(ent?.PitchRadians ?? 0.0) / (2.0 * Math.PI);
    }

    private void CF_SetActorPitch(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        double rad = Math.Clamp(-args.GetDouble(1) * 2.0 * Math.PI, -1.45, 1.45);
        ForEachTidOrActivator(thread, args.Get(0), ent => ent.SetInterpolatedPitch(rad, interpolate: true));
    }

    private int CF_SetActorState(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string state = args.GetString(thread, 1);
        int count = 0;
        ForEachTidOrActivator(thread, args.Get(0), ent =>
        {
            if (ent.FrameState.SetState(ent, ent.Definition, state, warn: false))
                count++;
        });
        return count;
    }

    private int CF_UseInventory(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var player = thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player;
        if (player == null || player.IsDisposed)
            return 0;

        string itemName = args.GetString(thread, 0);
        if (string.IsNullOrEmpty(itemName))
            return 0;

        if (player.Inventory.CheckInventory(itemName) <= 0)
            return 0;

        var def = m_world.EntityManager.DefinitionComposer.GetByName(itemName);
        if (def == null)
            return 0;

        if (def.IsType("CustomInventory"))
        {
            bool used = m_world.ExecuteCustomInventoryUse(player, def);
            if (used)
                player.Inventory.Remove(itemName, 1);
            return used ? 1 : 0;
        }

        if (Helion.World.Entities.Inventories.Inventory.IsPowerup(def) ||
            def.IsType(Helion.World.Entities.Inventories.Inventory.HealthClassName) ||
            def.IsType(Helion.World.Entities.Inventories.Inventory.ArmorClassName))
        {
            if (player.GiveItem(def, null, pickupFlash: false))
            {
                player.Inventory.Remove(itemName, 1);
                return 1;
            }
        }
        return 0;
    }

    private int CF_MorphActor(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null || ent.IsDisposed)
            return 0;

        if (ent.PlayerObj != null)
        {
            string playerClassName = args.Length > 1 ? args.GetString(thread, 1) : string.Empty;
            if (!string.IsNullOrEmpty(playerClassName) &&
                !playerClassName.Equals(ent.Definition.Name, StringComparison.OrdinalIgnoreCase))
            {
                var morphDef = m_world.EntityManager.DefinitionComposer.GetByName(playerClassName);
                if (morphDef != null)
                {
                    int durationTics = args.Length > 3 ? (int)args[3] : 0;
                    if (durationTics <= 0)
                        durationTics = 40 * (int)Constants.TicksPerSecond;
                    var morphStyle = args.Length > 4 ? (Helion.Resources.Definitions.Decorate.Properties.Enums.MorphStyle)(int)args[4] : Helion.Resources.Definitions.Decorate.Properties.Enums.MorphStyle.None;
                    string morphFlash = args.Length > 5 ? args.GetString(thread, 5) : string.Empty;
                    string unmorphFlash = args.Length > 6 ? args.GetString(thread, 6) : string.Empty;
                    return ent.PlayerObj.MorphFromScript(morphDef, durationTics, morphStyle, morphFlash, unmorphFlash) ? 1 : 0;
                }
            }

            // Reset physical dimensions and view height cleanly (e.g. Doom EXP Height_Check morphing to PerkDPlayer).
            ent.Height = ent.Definition.Properties.Height;
            ent.Radius = ent.Definition.Properties.Radius;
            ent.PlayerObj.ScriptViewHeight = null;
            ent.PlayerObj.ViewHeight = ent.Definition.Properties.Player.ViewHeight;
            ent.PlayerObj.DeltaViewHeight = 0;
            return 1;
        }

        ent.Height = ent.Definition.Properties.Height;
        ent.Radius = ent.Definition.Properties.Radius;
        return 1;
    }

    private int CF_UnMorphActor(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null || ent.IsDisposed)
            return 0;

        bool force = args.Length > 1 && args[1] != 0;
        if (ent.PlayerObj != null && ent.PlayerObj.IsMorphed)
            return ent.PlayerObj.Unmorph(force) ? 1 : 0;

        ent.Height = ent.Definition.Properties.Height;
        ent.Radius = ent.Definition.Properties.Radius;
        if (ent.PlayerObj != null)
        {
            ent.PlayerObj.ScriptViewHeight = null;
            ent.PlayerObj.ViewHeight = ent.Definition.Properties.Player.ViewHeight;
            ent.PlayerObj.DeltaViewHeight = 0;
        }
        return 1;
    }

    private void CF_SetMugState(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var player = thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player;
        if (player == null)
            return;
        string state = args.GetString(thread, 0);
        if (!string.IsNullOrEmpty(state))
            player.StatusBar.SetMugshotState(state);
    }

    private int CF_GetPlayerInput(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int playerNum = args.Get(0);
        Player? player = playerNum < 0
            ? (thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player)
            : (m_world.EntityManager.GetRealPlayer(playerNum) ?? (playerNum == 0 ? m_world.Player : null));
        if (player == null)
            return 0;

        // ZDoom zdefs.acs INPUT_* (0..7) and MODINPUT_* (8..15):
        // 0/8=OLDBUTTONS, 1/9=BUTTONS, 2/10=PITCH, 3/11=YAW, 4/12=ROLL, 5/13=FORWARDMOVE, 6/14=SIDEMOVE, 7/15=UPMOVE
        int rawInput = args.Get(1);
        bool isModInput = rawInput >= 8;
        int input = rawInput & 7;
        bool totallyFrozen = (player.ScriptCheatsMask & 2048) != 0;
        bool frozen = (player.ScriptCheatsMask & 64) != 0;
        if (isModInput && (totallyFrozen || (frozen && input is 5 or 6 or 7)))
            return 0;

        return input switch
        {
            0 => player.PrevScriptButtons,
            1 => player.ScriptButtons,
            2 => (int)(-player.ScriptLastPitchInput / (2.0 * Math.PI) * 65536.0),
            3 => (int)(player.ScriptLastYawInput / (2.0 * Math.PI) * 65536.0),
            4 => 0,
            5 => player.ScriptForwardMove,
            6 => player.ScriptSideMove,
            7 => (player.ScriptButtons & 4) != 0 ? 12800 : 0,
            _ => 0
        };
    }

    private int CF_ClassifyActor(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        // UZDoom zdefs.acs / p_acs.cpp DoClassifyActor bitmasks:
        // ACTOR_NONE=0, ACTOR_WORLD=1, ACTOR_PLAYER=2, ACTOR_BOT=4, ACTOR_VOODOODOLL=8,
        // ACTOR_MONSTER=16, ACTOR_ALIVE=32, ACTOR_DEAD=64, ACTOR_MISSILE=128, ACTOR_GENERIC=256
        int tid = args.Get(0);
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null)
            return tid == 0 ? 1 : 0; // ACTOR_WORLD if tid==0 and no activator, else ACTOR_NONE

        int flags = 0;
        if (ent.IsPlayer)
        {
            flags |= 0x0002; // ACTOR_PLAYER
            flags |= ent.IsDead() ? 0x0040 : 0x0020; // ACTOR_DEAD : ACTOR_ALIVE
        }
        else if (ent.Flags.CountKill())
        {
            flags |= 0x0010; // ACTOR_MONSTER
            flags |= ent.IsDead() ? 0x0040 : 0x0020; // ACTOR_DEAD : ACTOR_ALIVE
        }
        else if (ent.Flags.Missile())
        {
            flags |= 0x0080; // ACTOR_MISSILE
        }
        else
        {
            flags |= 0x0100; // ACTOR_GENERIC
        }
        return flags;
    }

    // UZDoom actorptrselect.h AAPTR selector constants
    private const int AaptrDefault = 0;
    private const int AaptrNull = 0x1;
    private const int AaptrTarget = 0x2;
    private const int AaptrMaster = 0x4;
    private const int AaptrTracer = 0x8;
    private const int AaptrPlayerGetTarget = 0x10;
    private const int AaptrPlayerGetConversation = 0x20;
    private const int AaptrPlayer1 = 0x40;
    private const int AaptrPlayer2 = 0x80;
    private const int AaptrPlayer3 = 0x100;
    private const int AaptrPlayer4 = 0x200;
    private const int AaptrPlayer5 = 0x400;
    private const int AaptrPlayer6 = 0x800;
    private const int AaptrPlayer7 = 0x1000;
    private const int AaptrPlayer8 = 0x2000;
    private const int AaptrFriendPlayer = 0x4000;
    private const int AaptrGetLineTarget = 0x8000;
    private const int AaptrPlayerSelectors = AaptrPlayerGetTarget | AaptrPlayerGetConversation;
    private const int AaptrGeneralSelectors = AaptrTarget | AaptrMaster | AaptrTracer | AaptrFriendPlayer | AaptrGetLineTarget;
    private const int AaptrStaticSelectors = AaptrPlayer1 | AaptrPlayer2 | AaptrPlayer3 | AaptrPlayer4 |
        AaptrPlayer5 | AaptrPlayer6 | AaptrPlayer7 | AaptrPlayer8 | AaptrNull;

    private Entity? ResolvePointerSelector(Entity? origin, int selector)
    {
        if (selector == AaptrDefault)
            return origin;

        if (origin != null)
        {
            if (origin.PlayerObj != null)
            {
                switch (selector & AaptrPlayerSelectors)
                {
                    case AaptrPlayerGetTarget:
                        var lt = origin.PlayerObj.CrosshairTarget.Get();
                        return lt != null && !lt.IsDisposed && !lt.IsDead() && lt.Flags.Shootable() ? lt : null;
                    case AaptrPlayerGetConversation:
                        return null;
                }
            }

            switch (selector & AaptrGeneralSelectors)
            {
                case AaptrTarget:
                    return origin.Flags.Missile()
                        ? (origin.Owner() ?? origin.Target())
                        : (origin.Target() ?? origin.Owner());
                case AaptrMaster:
                    return origin.Master();
                case AaptrTracer:
                    return origin.Tracer();
                case AaptrFriendPlayer:
                    return origin.Flags.Friendly() ? m_world.Player : null;
                case AaptrGetLineTarget:
                    var glt = origin.PlayerObj?.CrosshairTarget.Get();
                    return glt != null && !glt.IsDisposed && !glt.IsDead() && glt.Flags.Shootable() ? glt : null;
            }
        }

        return (selector & AaptrStaticSelectors) switch
        {
            AaptrPlayer1 => m_world.EntityManager.GetRealPlayer(0) ?? m_world.Player,
            AaptrPlayer2 => m_world.EntityManager.GetRealPlayer(1),
            AaptrPlayer3 => m_world.EntityManager.GetRealPlayer(2),
            AaptrPlayer4 => m_world.EntityManager.GetRealPlayer(3),
            AaptrPlayer5 => m_world.EntityManager.GetRealPlayer(4),
            AaptrPlayer6 => m_world.EntityManager.GetRealPlayer(5),
            AaptrPlayer7 => m_world.EntityManager.GetRealPlayer(6),
            AaptrPlayer8 => m_world.EntityManager.GetRealPlayer(7),
            AaptrNull => null,
            _ => origin
        };
    }

    private bool CF_SetActivator(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 1)
            return false;

        int tid = args.Get(0);
        int selector = args.Length > 1 ? args.Get(1) : AaptrDefault;
        Entity? newActivator;
        if (selector != AaptrDefault)
        {
            Entity? origin = tid == 0 ? thread.GetActivator(m_world) : m_world.FindByTid(tid).Head?.Value;
            newActivator = ResolvePointerSelector(origin, selector);
        }
        else
        {
            newActivator = tid == 0 ? null : m_world.FindByTid(tid).Head?.Value;
        }

        SetThreadActivator(thread, newActivator);
        return newActivator != null;
    }

    private bool CF_SetActivatorToTarget(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 1)
            return false;

        Entity? actor = args.GetTidOrActivator(thread, m_world, 0);
        if (actor == null)
            return false;

        Entity? target;
        if (actor.PlayerObj != null && !actor.IsDead())
        {
            var lt = actor.PlayerObj.CrosshairTarget.Get();
            target = lt != null && !lt.IsDisposed && !lt.IsDead() && lt.Flags.Shootable() ? lt : null;
        }
        else
        {
            target = actor.Flags.Missile() ? (actor.Owner() ?? actor.Target()) : (actor.Target() ?? actor.Owner());
        }

        if (target != null && !target.IsDisposed)
        {
            SetThreadActivator(thread, target);
            return true;
        }

        return false;
    }
    private int CF_GetPlayerAir(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int playerNum = args.Length > 0 ? args.Get(0) : 0;
        Player? player = playerNum < 0
            ? (thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player)
            : (m_world.EntityManager.GetRealPlayer(playerNum) ?? (playerNum == 0 ? m_world.Player : null));
        return player?.AirTicks ?? 0;
    }

    private int CF_SetPlayerAir(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int playerNum = args.Length > 0 ? args.Get(0) : 0;
        int tics = args.Length > 1 ? args.Get(1) : 0;
        Player? player = playerNum < 0
            ? (thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player)
            : (m_world.EntityManager.GetRealPlayer(playerNum) ?? (playerNum == 0 ? m_world.Player : null));
        if (player == null)
            return 0;
        player.AirTicks = tics;
        return 1;
    }

    private int CF_RadiusQuake2(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null)
            return 0;
        int intensity = args.Length > 1 ? args.Get(1) : 0;
        int duration = args.Length > 2 ? args.Get(2) : 0;
        int damrad = args.Length > 3 ? args.Get(3) : 0;
        int tremrad = args.Length > 4 ? args.Get(4) : 0;
        string sound = args.Length > 5 ? args.GetString(thread, 5) : "world/quake";
        m_world.SpecialManager.AddSpecial(new Helion.World.Special.Specials.QuakeSpecial(
            m_world, intensity, duration, damrad, tremrad, ent, string.IsNullOrEmpty(sound) ? "world/quake" : sound));
        return 1;
    }

    private int CF_CheckSight(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var src = args.GetTidOrActivator(thread, m_world, 0);
        var dst = args.GetTidOrActivator(thread, m_world, 1);
        if (src == null || dst == null || src.IsDisposed || dst.IsDisposed)
            return 0;
        return m_world.CheckLineOfSight(src, dst) ? 1 : 0;
    }

    private bool CF_SetPointer(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var activator = thread.GetActivator(m_world);
        if (activator == null || activator.IsDisposed || args.Length < 2)
            return false;

        int assignSlot = args.Get(0);
        int tid = args.Get(1);
        int selector = args.Length > 2 ? args.Get(2) : AaptrDefault;

        Entity? source = tid == 0 ? activator : m_world.FindByTid(tid).Head?.Value;
        Entity? resolved = ResolvePointerSelector(source, selector);

        switch (assignSlot)
        {
            case AaptrTarget:
                activator.SetTarget(resolved);
                if (activator.Flags.Missile() || activator.Definition.Flags.Missile())
                    activator.SetOwner(resolved);
                return resolved != null;
            case AaptrMaster:
                activator.SetMaster(resolved);
                return resolved != null;
            case AaptrTracer:
                activator.SetTracer(resolved);
                return resolved != null;
            default:
                return false;
        }
    }

    private int CF_GetPlayerArmor(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        m_world.Player?.Armor ?? 0;

    private int CF_CheckActorProperty(ThreadHandle thread, ReadOnlySpan<uint> args) =>
        CF_GetActorProperty(thread, args) == args.Get(2) ? 1 : 0;

    private int CF_CheckActorClass(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null) return 0;
        var targetName = args.GetStringSpan(thread, 1);
        if (ent.Definition.Name.AsSpan().Equals(targetName, StringComparison.OrdinalIgnoreCase))
            return 1;
        if (ent.IsPlayer && ent.Definition.Name.Equals(Constants.PlayerClass, StringComparison.OrdinalIgnoreCase) &&
            GetDeclaredModPlayerClass() is { } modClass &&
            modClass.AsSpan().Equals(targetName, StringComparison.OrdinalIgnoreCase))
            return 1;
        return 0;
    }

    private void CF_SetHudClipRect(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ctx = GetThreadHud(thread);
        ctx.ClipX = args.Length > 0 ? args.Get(0) : 0;
        ctx.ClipY = args.Length > 1 ? args.Get(1) : 0;
        ctx.ClipW = args.Length > 2 ? Math.Max(0, args.Get(2)) : 0;
        ctx.ClipH = args.Length > 3 ? Math.Max(0, args.Get(3)) : 0;
    }

    private void CF_SetHudWrapWidth(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        GetThreadHud(thread).WrapWidth = args.Length > 0 ? Math.Max(0, args.Get(0)) : 0;
    }

    private void CF_PlaySound(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        string sound = args.GetString(thread, 1);
        if (string.IsNullOrEmpty(sound))
            return;
        int channel = args.Length > 2 ? args.Get(2) : 4;
        float vol = args.Length > 3 ? (float)Math.Clamp(args.GetDouble(3), 0.0, 1.0) : 1.0f;
        bool looping = args.Length > 4 && args.GetBool(4);
        double attn = args.Length > 5 ? args.GetDouble(5) : 1.0;
        const int flagMask = 256 | 512 | 1024 | 2048 | 4096 | 8192 | 16384;
        int channelId = Math.Max(0, channel & ~flagMask);
        var soundChannel = Helion.Audio.SoundParams.ChannelForId(channelId);
        bool loop = looping || (channel & (256 | 4096)) != 0;
        bool overlap = (channel & (512 | 8192)) != 0;
        bool noStop = (channel & 16384) != 0;
        if (!loop && vol <= 0f)
            return;
        var attenMode = attn <= 0.0001 ? Helion.Audio.Attenuation.None : Helion.Audio.Attenuation.Default;
        float attenFactor = (float)Math.Max(0.01, attn);

        void PlayOnEntity(Entity e)
        {
            if (noStop && m_world.SoundManager.IsSourcePlayingSound(e, channelId))
                return;
            if (loop && m_world.SoundManager.IsSourcePlayingSound(e, channelId, sound))
            {
                float infoVol = m_world.ArchiveCollection.Definitions.SoundInfo.GetSound(sound, out var si) && si != null ? si.Volume : 1.0f;
                m_world.SoundManager.SetSoundVolumeBySource(e, channelId, Math.Clamp(vol * infoVol, 0f, 1f));
                return;
            }
            m_world.SoundManager.CreateSoundOn(e, sound,
                new Helion.Audio.SoundParams(e, loop: loop, attenuation: attenMode, volume: vol, channel: soundChannel, attenuationFactor: attenFactor, overlap: overlap, channelId: channelId));
        }

        if (tid != 0)
        {
            ForEachTidOrActivator(thread, tid, PlayOnEntity);
            return;
        }
        var act = thread.GetActivator(m_world);
        if (act != null && !act.IsDisposed)
            PlayOnEntity(act);
        else
            m_world.PlayStaticSound(null, sound, vol);
    }

    private void CF_StopSound(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        int channel = args.Length > 1 ? Math.Max(0, args.Get(1)) : 4;
        ForEachTidOrActivator(thread, tid, ent =>
        {
            m_world.SoundManager.StopSoundBySource(ent, channel, string.Empty);
        });
    }

    private string CF_GetThingType(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null)
            return string.Empty;
        if (ent.IsPlayer && ent.Definition.Name.Equals(Constants.PlayerClass, StringComparison.OrdinalIgnoreCase) &&
            GetDeclaredModPlayerClass() is { } modClass)
            return modClass;
        return ent.Definition.Name;
    }

    private int CF_SoundVolume(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 3) return 0;
        int tid = args.Get(0);
        int channelId = Math.Max(0, args.Get(1));
        float vol = (float)Math.Clamp(args.GetDouble(2), 0.0, 1.0);
        int count = 0;
        ForEachTidOrActivator(thread, tid, ent =>
        {
            m_world.SoundManager.SetSoundVolumeBySource(ent, channelId, vol);
            count++;
        });
        return count;
    }

    private static int CF_SpawnDecal(ThreadHandle thread, ReadOnlySpan<uint> args) => 0;

    private bool CF_CheckFont(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string name = args.GetString(thread, 0);
        if (string.IsNullOrEmpty(name))
            return false;
        return AcsHudState.IsStandardFontName(name) ||
               m_world.ArchiveCollection.GetFont(name) != null ||
               m_world.ArchiveCollection.Definitions.Fonts.Get(name) != null;
    }

    private int CF_DropItem(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 2)
            return 0;

        int tid = args.Get(0);
        var itemName = args.GetStringSpan(thread, 1);
        int dropAmount = args.Length > 2 ? args.Get(2) : -1;
        int chance = args.Length > 3 ? args.Get(3) : 256;

        var def = m_world.EntityManager.DefinitionComposer.GetByName(itemName);
        if (def == null)
            return 0;

        int dropped = 0;
        void DropFrom(Entity actor)
        {
            if (actor.IsDisposed)
                return;
            if (chance < 256 && (chance <= 0 || m_world.Random.NextByte() >= chance))
                return;

            var pos = actor.Position;
            if (!def.Flags.IsMonster())
                pos.Z += Math.Min(16.0, actor.Height * 0.5);

            var spawned = m_world.EntityManager.Create(def, pos, 0, actor.AngleRadians, 0, default);
            if (spawned == null)
                return;

            if (dropAmount > 0)
                spawned.ScriptDropAmount = dropAmount;
            if (!def.Flags.IsMonster())
                spawned.Flags.SetDropped();
            spawned.SetOwner(actor);
            spawned.SetMaster(actor);
            dropped++;
        }

        if (tid == 0)
        {
            var act = thread.GetActivator(m_world) ?? m_world.Player;
            if (act != null)
                DropFrom(act);
            return dropped;
        }

        var list = m_world.FindByTid(tid);
        for (var node = list.Head; node != null; node = node.Next)
            DropFrom(node.Value);
        return dropped;
    }

    private bool CF_CheckFlag(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null) return false;
        var flag = args.GetStringSpan(thread, 1);
        if (flag.Equals("SOLID", StringComparison.OrdinalIgnoreCase)) return ent.Flags.Solid();
        if (flag.Equals("SHOOTABLE", StringComparison.OrdinalIgnoreCase)) return ent.Flags.Shootable();
        if (flag.Equals("NONSHOOTABLE", StringComparison.OrdinalIgnoreCase)) return !ent.Flags.Shootable();
        if (flag.Equals("COUNTKILL", StringComparison.OrdinalIgnoreCase)) return ent.Flags.CountKill();
        if (flag.Equals("ISMONSTER", StringComparison.OrdinalIgnoreCase)) return ent.Flags.IsMonster();
        if (flag.Equals("BOSS", StringComparison.OrdinalIgnoreCase)) return ent.Flags.Boss();
        if (flag.Equals("CORPSE", StringComparison.OrdinalIgnoreCase)) return ent.Flags.Corpse();
        if (flag.Equals("DONTCORPSE", StringComparison.OrdinalIgnoreCase)) return ent.DontCorpse;
        if (flag.Equals("NOEXPLODEFLOOR", StringComparison.OrdinalIgnoreCase)) return ent.NoExplodeFloor;
        if (flag.Equals("CEILINGHUGGER", StringComparison.OrdinalIgnoreCase)) return ent.CeilingHugger;
        if (flag.Equals("FLOORHUGGER", StringComparison.OrdinalIgnoreCase)) return ent.FloorHugger;
        if (flag.Equals("BOUNCEONCEILINGS", StringComparison.OrdinalIgnoreCase)) return ent.BounceOnCeilings;
        if (flag.Equals("INVULNERABLE", StringComparison.OrdinalIgnoreCase)) return ent.Flags.Invulnerable() || ent.ScriptNoDamage;
        if (flag.Equals("NODAMAGE", StringComparison.OrdinalIgnoreCase)) return ent.ScriptNoDamage;
        if (flag.Equals("NOPAIN", StringComparison.OrdinalIgnoreCase)) return ent.ScriptNoPain;
        if (flag.Equals("FRIGHTENED", StringComparison.OrdinalIgnoreCase)) return ent.ScriptFrightened;
        if (flag.Equals("NOGRAVITY", StringComparison.OrdinalIgnoreCase)) return ent.Flags.NoGravity();
        if (flag.Equals("NOBLOCKMAP", StringComparison.OrdinalIgnoreCase)) return ent.Flags.NoBlockmap();
        if (flag.Equals("NOCLIP", StringComparison.OrdinalIgnoreCase)) return ent.Flags.NoClip();
        if (flag.Equals("NORADIUSDMG", StringComparison.OrdinalIgnoreCase)) return ent.Flags.NoRadiusDmg();
        if (flag.Equals("NOTELEPORT", StringComparison.OrdinalIgnoreCase)) return ent.Flags.NoTeleport();
        if (flag.Equals("THRUACTORS", StringComparison.OrdinalIgnoreCase)) return ent.Flags.ThruActors();
        if (flag.Equals("ALLOWTHRUFLAGS", StringComparison.OrdinalIgnoreCase)) return (ent.ZDoomFlags & ZDoomEntityFlags.AllowThruFlags) != 0;
        if (flag.Equals("DONTTHRUST", StringComparison.OrdinalIgnoreCase)) return (ent.ZDoomFlags & ZDoomEntityFlags.DontThrust) != 0;
        if (flag.Equals("NODAMAGETHRUST", StringComparison.OrdinalIgnoreCase)) return (ent.ZDoomFlags & ZDoomEntityFlags.NoDamageThrust) != 0;
        if (flag.Equals("FLOORCLIP", StringComparison.OrdinalIgnoreCase)) return (ent.ZDoomFlags & ZDoomEntityFlags.FloorClip) != 0;
        if (flag.Equals("MOVEWITHSECTOR", StringComparison.OrdinalIgnoreCase)) return (ent.ZDoomFlags & ZDoomEntityFlags.MoveWithSector) != 0;
        if (flag.Equals("NOBLOCKMONST", StringComparison.OrdinalIgnoreCase)) return (ent.ZDoomFlags & ZDoomEntityFlags.NoBlockMonst) != 0;
        if (flag.Equals("NOTIMEFREEZE", StringComparison.OrdinalIgnoreCase)) return (ent.ZDoomFlags & ZDoomEntityFlags.NoTimeFreeze) != 0;
        if (flag.Equals("ICEDAMAGE", StringComparison.OrdinalIgnoreCase)) return (ent.ZDoomFlags & ZDoomEntityFlags.IceDamage) != 0;
        if (flag.Equals("MISSILE", StringComparison.OrdinalIgnoreCase)) return ent.Flags.Missile();
        if (flag.Equals("DORMANT", StringComparison.OrdinalIgnoreCase)) return ent.Flags.Dormant();
        if (flag.Equals("FRIENDLY", StringComparison.OrdinalIgnoreCase)) return ent.Flags.Friendly();
        if (flag.Equals("NOTARGET", StringComparison.OrdinalIgnoreCase)) return ent.Flags.NoTarget();
        if (flag.Equals("INVISIBLE", StringComparison.OrdinalIgnoreCase)) return ent.Flags.Invisible();
        if (flag.Equals("USEKILLSCRIPTS", StringComparison.OrdinalIgnoreCase)) return ent.Flags.UseKillScripts();
        if (flag.Equals("NOKILLSCRIPTS", StringComparison.OrdinalIgnoreCase)) return ent.Flags.NoKillScripts();
        return false;
    }

    private int CF_GetThingPowerupTics(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        var player = ent?.PlayerObj ?? m_world.Player;
        if (player == null)
            return 0;
        var name = args.GetStringSpan(thread, 1);
        if (name.Length == 0)
            return 0;
        var powerups = player.Inventory.Powerups;
        if (powerups.Count == 0)
            return 0;
        string? nameStr = null;
        for (int i = 0; i < powerups.Count; i++)
        {
            var powerup = powerups[i];
            if (powerup.PowerupDefinition.Name.AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase))
                return Math.Max(0, powerup.Ticks);
            nameStr ??= name.ToString();
            if (powerup.PowerupDefinition.IsType(nameStr))
                return Math.Max(0, powerup.Ticks);
        }
        return 0;
    }

    private int CF_PickThing(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int sourceTid = args.Length > 0 ? args.Get(0) : 0;
        Entity? origin = sourceTid == 0
            ? (thread.GetActivator(m_world) ?? m_world.Player)
            : m_world.FindByTid(sourceTid).Head?.Value;
        if (origin == null || origin.IsDisposed)
            return 0;

        double angleRad = args.Length > 1 ? args.GetDouble(1) * 2.0 * Math.PI : origin.AngleRadians;
        double pitchRad = args.Length > 2 ? -args.GetDouble(2) * 2.0 * Math.PI : origin.PitchRadians;
        double distance = args.Length > 3 ? Math.Max(0.0, args.GetDouble(3)) : 8192.0;
        int assignTid = args.Length > 4 ? args.Get(4) : 0;
        int actorMask = args.Length > 5 ? args.Get(5) : 0;
        int flags = args.Length > 7 ? args.Get(7) : 0;

        const int PickafForceTid = 1;
        const int PickafReturnTid = 2;

        Entity? target = RaycastPickActor(origin, angleRad, pitchRad, distance, actorMask);
        if (target == null || target.IsDisposed)
            return 0;

        // Match UZDoom ACSF_PickActor semantics:
        if ((flags & PickafForceTid) == 0 && assignTid == 0 && target.ThingId == 0)
            return 0;
        if (target.ThingId == 0 || (flags & PickafForceTid) != 0)
            m_world.EntityManager.SetThingId(target, assignTid);
        if ((flags & PickafReturnTid) != 0)
            return target.ThingId;
        return 1;
    }

    private Entity? RaycastPickActor(Entity origin, double angleRad, double pitchRad, double distance, int actorMask)
    {
        if (distance <= 0.0)
            return null;

        Vec3D start = origin.PlayerObj != null
            ? origin.PlayerObj.GetViewPosition()
            : new Vec3D(origin.Position.X, origin.Position.Y, origin.Position.Z + origin.Height * 0.5);

        Vec3D dir = Vec3D.UnitSphere(angleRad, pitchRad);
        Vec3D end = start + dir * distance;

        double maxDist = distance;
        Vec3D wallHit = Vec3D.Zero;
        double tanPitch = Math.Tan(Math.Clamp(pitchRad, -1.5, 1.5));
        var bi = m_world.FireHitScan(origin, start, end, angleRad, pitchRad, distance, Constants.HitscanTestDamage,
            Helion.World.HitScanOptions.PassThroughEntities | Helion.World.HitScanOptions.NoIgnoreSky,
            tanPitch, ref wallHit, out var hitSector, out var hitPlane3D);
        if ((bi.HasValue && bi.Value.GetIndex(out _) == Helion.World.Physics.Blockmap.IntersectType.Line) ||
            hitSector != null || hitPlane3D != null)
        {
            double hitD = start.Distance(wallHit);
            if (hitD >= 0 && hitD < maxDist)
                maxDist = hitD;
        }

        // Default mask if 0: MF_SHOOTABLE (4)
        bool reqSolid = (actorMask & 2) != 0;
        bool reqShootable = actorMask == 0 || (actorMask & 4) != 0;
        bool reqMonster = (actorMask & 0x2000000) != 0;

        double invDx = Math.Abs(dir.X) > 1e-9 ? 1.0 / dir.X : double.PositiveInfinity;
        double invDy = Math.Abs(dir.Y) > 1e-9 ? 1.0 / dir.Y : double.PositiveInfinity;
        double invDz = Math.Abs(dir.Z) > 1e-9 ? 1.0 / dir.Z : double.PositiveInfinity;

        Entity? best = null;
        double bestT = maxDist;

        Vec3D rayEnd = start + dir * bestT;
        if (m_world.TryClipSegmentToBlockmap(start.XY, rayEnd.XY, out var clipStart, out var clipEnd))
        {
            var bm = m_world.Blockmap;
            var entities = m_world.DataCache.Entities;
            int checkCounter = ++WorldStatic.CheckCounter;
            var segIt = new BlockmapSegIterator(bm, new Seg2D(clipStart, clipEnd));
            int blockIndex;
            while ((blockIndex = segIt.NextIndex()) != -1)
            {
                ref var block = ref bm.Entities[blockIndex];
                var indices = block.EntityIndices;
                for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                {
                    var ent = entities[indices[i]];
                    if (ent.BlockmapCount == checkCounter)
                        continue;
                    ent.BlockmapCount = checkCounter;

                    if (ent.IsDisposed || ReferenceEquals(ent, origin))
                        continue;
                    if (reqShootable && !ent.Flags.Shootable())
                        continue;
                    if (reqSolid && !ent.Flags.Solid())
                        continue;
                    if (reqMonster && !ent.Flags.IsMonster())
                        continue;

                    double minX = ent.Position.X - ent.Radius;
                    double maxX = ent.Position.X + ent.Radius;
                    double minY = ent.Position.Y - ent.Radius;
                    double maxY = ent.Position.Y + ent.Radius;
                    double minZ = ent.Position.Z;
                    double maxZ = ent.Position.Z + Math.Max(1.0, ent.Height);

                    double tMin = 0.0;
                    double tMax = bestT;

                    if (!RayAxisSlab(start.X, invDx, minX, maxX, ref tMin, ref tMax))
                        continue;
                    if (!RayAxisSlab(start.Y, invDy, minY, maxY, ref tMin, ref tMax))
                        continue;
                    if (!RayAxisSlab(start.Z, invDz, minZ, maxZ, ref tMin, ref tMax))
                        continue;

                    if (tMin >= 0.0 && tMin < bestT)
                    {
                        bestT = tMin;
                        best = ent;
                    }
                }
            }
        }

        return best;
    }

    private static bool RayAxisSlab(double origin, double invDir, double minVal, double maxVal, ref double tMin, ref double tMax)
    {
        if (double.IsInfinity(invDir))
            return origin >= minVal && origin <= maxVal;

        double t1 = (minVal - origin) * invDir;
        double t2 = (maxVal - origin) * invDir;
        if (t1 > t2)
            (t1, t2) = (t2, t1);
        if (t1 > tMin) tMin = t1;
        if (t2 < tMax) tMax = t2;
        return tMin <= tMax;
    }
    private bool CF_IsPointerEqual(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 2)
            return false;
        int ptr1 = args.Get(0);
        int ptr2 = args.Get(1);
        int tid1 = args.Length > 2 ? args.Get(2) : 0;
        int tid2 = args.Length > 3 ? args.Get(3) : 0;

        Entity? act = thread.GetActivator(m_world);
        Entity? src1 = tid1 == 0 ? act : m_world.FindByTid(tid1).Head?.Value;
        Entity? src2 = tid2 == 0 ? act : m_world.FindByTid(tid2).Head?.Value;
        return ReferenceEquals(ResolvePointerSelector(src1, ptr1), ResolvePointerSelector(src2, ptr2));
    }

    private void CF_SetThingRoll(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        double rad = args.GetDouble(1) * 2.0 * Math.PI;
        bool interpolate = args.Length > 2 && args.GetBool(2);
        ForEachTidOrActivator(thread, args.Get(0), ent => ent.SetInterpolatedRoll(rad, interpolate));
    }

    private double CF_GetThingRoll(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        return (ent?.RollRadians ?? 0.0) / (2.0 * Math.PI);
    }

    private int CF_GetMaxInventory(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        var itemSpan = args.GetStringSpan(thread, 1);
        var ammoDef = m_world.EntityManager.DefinitionComposer.GetAmmoDefinition(itemSpan);
        if (ammoDef != null)
            return ent?.PlayerObj != null ? ent.PlayerObj.GetAmmoCapacity(ammoDef) : ammoDef.Properties.Inventory.MaxAmount;
        var def = m_world.EntityManager.DefinitionComposer.GetByName(itemSpan);
        return def?.Properties.Inventory.MaxAmount ?? 0;
    }

    private void CF_SetMusicVolume(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length > 0)
            m_world.SetMusicVolume((float)Math.Clamp(args.GetDouble(0), 0.0, 1.0));
    }

    private bool CF_CheckProximity(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 3)
            return false;

        int tid = args.Get(0);
        string className = args.GetString(thread, 1);
        double distance = Math.Max(0.0, args.GetDouble(2));
        int reqCount = args.Length > 3 ? args.Get(3) : 1;
        int flags = args.Length > 4 ? args.Get(4) : 0;
        int ptr = args.Length > 5 ? args.Get(5) : AaptrDefault;

        Entity? origin = tid == 0 ? thread.GetActivator(m_world) : m_world.FindByTid(tid).Head?.Value;
        if (ptr != AaptrDefault)
            origin = ResolvePointerSelector(origin, ptr);
        if (origin == null || origin.IsDisposed)
            return false;

        bool setTarget = (flags & 1024) != 0;   // CPXF_SETTARGET
        bool setMaster = (flags & 2048) != 0;   // CPXF_SETMASTER
        bool setTracer = (flags & 4096) != 0;   // CPXF_SETTRACER

        bool matched = m_world.CheckProximity(origin, className, distance, reqCount, flags, out var closest);
        if (closest != null)
        {
            if (setTarget) origin.SetTarget(closest);
            if (setMaster) origin.SetMaster(closest);
            if (setTracer) origin.SetTracer(closest);
        }

        return matched;
    }

    private bool CF_CheckClass(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 1) return false;
        var origin = thread.GetActivator(m_world);
        int ptrSelect = args.Length > 1 ? args.Get(1) : AaptrDefault;
        bool matchSuperclass = args.Length > 2 && args.Get(2) != 0;
        var ent = ptrSelect != AaptrDefault ? ResolvePointerSelector(origin, ptrSelect) : origin;
        if (ent == null) return false;

        var targetName = args.GetStringSpan(thread, 0);
        if (ent.Definition.Name.AsSpan().Equals(targetName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (matchSuperclass && ent.Definition.IsType(targetName.ToString()))
            return true;

        if (ent.IsPlayer && ent.Definition.Name.Equals(Constants.PlayerClass, StringComparison.OrdinalIgnoreCase) &&
            GetDeclaredModPlayerClass() is { } modClass)
        {
            if (modClass.AsSpan().Equals(targetName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (matchSuperclass && m_world.EntityManager.DefinitionComposer.GetByName(modClass) is { } modDef &&
                modDef.IsType(targetName.ToString()))
                return true;
        }
        return false;
    }

    private static bool ApplyEntityFlagByName(Entity ent, string flag, bool set)
    {
        switch (flag.ToUpperInvariant())
        {
            case "SOLID": ent.World.PhysicsManager.SetSolidDynamic(ent, set); return true;
            case "SHOOTABLE": ent.Flags.SetShootable(set); ent.SyncBlockmapPhysicsState(); return true;
            case "NONSHOOTABLE": ent.Flags.SetShootable(!set); ent.SyncBlockmapPhysicsState(); return true;
            case "SPECIAL": ent.Flags.SetSpecial(set); ent.SyncBlockmapPhysicsState(); return true;
            case "TOUCHY": ent.Flags.SetTouchy(set); ent.SyncBlockmapPhysicsState(); return true;
            case "INVULNERABLE": ent.Flags.SetInvulnerable(set); ent.ScriptNoDamage = set; return true;
            case "NODAMAGE": ent.ScriptNoDamage = set; return true;
            case "NOPAIN":
                ent.ScriptNoPain = set;
                SetZDoomFlag(ent, ZDoomEntityFlags.NoPain, set);
                return true;
            case "NOGRAVITY": ent.Flags.SetNoGravity(set); return true;
            case "NOBLOCKMAP": ent.Flags.SetNoBlockmap(set); return true;
            case "NOCLIP": ent.Flags.SetNoClip(set); return true;
            case "NORADIUSDMG": ent.Flags.SetNoRadiusDmg(set); return true;
            case "NOTELEPORT": ent.Flags.SetNoTeleport(set); return true;
            case "THRUACTORS": ent.Flags.SetThruActors(set); return true;
            case "ALLOWTHRUFLAGS": SetZDoomFlag(ent, ZDoomEntityFlags.AllowThruFlags, set); return true;
            case "DONTTHRUST": SetZDoomFlag(ent, ZDoomEntityFlags.DontThrust, set); return true;
            case "NODAMAGETHRUST": SetZDoomFlag(ent, ZDoomEntityFlags.NoDamageThrust, set); return true;
            case "FLOORCLIP": SetZDoomFlag(ent, ZDoomEntityFlags.FloorClip, set); return true;
            case "MOVEWITHSECTOR": SetZDoomFlag(ent, ZDoomEntityFlags.MoveWithSector, set); return true;
            case "NOBLOCKMONST": SetZDoomFlag(ent, ZDoomEntityFlags.NoBlockMonst, set); return true;
            case "NOTIMEFREEZE": SetZDoomFlag(ent, ZDoomEntityFlags.NoTimeFreeze, set); return true;
            case "ICEDAMAGE": SetZDoomFlag(ent, ZDoomEntityFlags.IceDamage, set); return true;
            case "FRIGHTENED": ent.ScriptFrightened = set; SetZDoomFlag(ent, ZDoomEntityFlags.Frightened, set); return true;
            case "INVISIBLE": ent.Flags.SetInvisible(set); return true;
            case "CORPSE": ent.Flags.SetCorpse(set); return true;
            case "DONTCORPSE": ent.DontCorpse = set; return true;
            case "NOEXPLODEFLOOR": ent.NoExplodeFloor = set; return true;
            case "CEILINGHUGGER": ent.CeilingHugger = set; return true;
            case "FLOORHUGGER": ent.FloorHugger = set; return true;
            case "BOUNCEONCEILINGS": ent.BounceOnCeilings = set; return true;
            case "COUNTKILL": ent.SetCountKillFlag(set); return true;
            case "COUNTITEM": ent.SetCountItemFlag(set); return true;
            case "ISMONSTER": ent.Flags.SetIsMonster(set); return true;
            case "DORMANT": ent.Flags.SetDormant(set); return true;
            case "FRIENDLY": ent.SetFriendlyFlag(set); return true;
            case "NOTARGET": ent.Flags.SetNoTarget(set); return true;
            case "FLOAT": ent.Flags.SetFloat(set); return true;
            case "DROPOFF": ent.Flags.SetDropoff(set); return true;
            case "MISSILE": ent.Flags.SetMissile(set); return true;
            default: return false;
        }
    }

    private static void SetZDoomFlag(Entity ent, ZDoomEntityFlags flag, bool set)
    {
        if (set) ent.ZDoomFlags |= flag;
        else ent.ZDoomFlags &= ~flag;
    }

    private int CF_SetActorFlag(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        string flag = args.GetString(thread, 1);
        bool set = args.GetBool(2);

        if (tid != 0)
        {
            int count = 0;
            var list = m_world.FindByTid(tid);
            for (var node = list.Head; node != null; node = node.Next)
            {
                if (!node.Value.IsDisposed && ApplyEntityFlagByName(node.Value, flag, set))
                {
                    node.Value.WakeForTick();
                    count++;
                }
            }
            return count > 0 ? 1 : 0;
        }

        var ent = thread.GetActivator(m_world);
        if (ent == null || ent.IsDisposed)
            return 0;
        if (ApplyEntityFlagByName(ent, flag, set))
        {
            ent.WakeForTick();
            return 1;
        }
        return 0;
    }

    private int CF_ScriptCall(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var rt = m_world.ZScriptRuntime;
        if (rt == null || args.Length < 2)
            return 0;

        string className = args.GetString(thread, 0);
        string methodName = args.GetString(thread, 1);
        var cls = rt.Program.FindClass(className);
        var method = cls?.FindMethod(methodName);
        if (method == null)
            return 0;

        var callArgs = new ZScriptValue[Math.Max(0, args.Length - 2)];
        for (int i = 0; i < callArgs.Length; i++)
        {
            int idx = i + 2;
            uint uIdx = (uint)idx;
            if (i < method.Parameters.Count)
            {
                var pType = method.Parameters[i].Type;
                if (pType.Kind == ZScriptTypeKind.Double)
                    callArgs[i] = ZScriptValue.FromFloat(args.GetDouble(uIdx));
                else if (pType.Kind == ZScriptTypeKind.String)
                    callArgs[i] = ZScriptValue.FromString(args.GetString(thread, uIdx));
                else if (pType.Kind == ZScriptTypeKind.Name)
                    callArgs[i] = ZScriptValue.FromInt(rt.Program.Names.Intern(args.GetString(thread, uIdx)));
                else if (pType.Kind == ZScriptTypeKind.Bool)
                    callArgs[i] = ZScriptValue.FromBool(args.Get(idx) != 0);
                else
                    callArgs[i] = ZScriptValue.FromInt(args.Get(idx));
            }
            else
            {
                callArgs[i] = ZScriptValue.FromInt(args.Get(idx));
            }
        }

        try
        {
            var activator = thread.GetActivator(m_world);
            var selfObj = method.IsStatic ? null : (activator != null ? rt.GetOrWrapEntity(activator) : null);
            var res = rt.Vm.InvokeMethod(method, selfObj, callArgs);
            if (res.Kind == ZScriptRegKind.Float)
                return MathHelper.ToFixed(res.FloatVal);
            if (res.Kind == ZScriptRegKind.String)
                return FindAcsStringIndex(thread, res.AsString());
            return res.AsInt();
        }
        catch
        {
            return 0;
        }
    }
}
