using System;
using System.Collections.Generic;
using Helion.Geometry.Vectors;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Util;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Sectors;
using Helion.ZScript.Compiler.Ast;
using Helion.ZScript.Runtime;

namespace Helion.ZScript.Bindings;

public static partial class ZScriptNativeRegistry
{
    internal sealed class DynamicValueInterpolatorState(int startVal, double changeFactor, int minChange, int maxChange)
    {
        public int Value = startVal;
        public readonly double ChangeFactor = Math.Max(0.001, changeFactor);
        public readonly int MinChange = Math.Max(1, minChange);
        public readonly int MaxChange = Math.Max(1, maxChange);

        public void Reset(int val) => Value = val;

        public void Update(int dest)
        {
            int diff = dest - Value;
            if (diff == 0)
                return;
            int step = (int)Math.Round(Math.Abs(diff) * ChangeFactor);
            step = Math.Clamp(step, MinChange, MaxChange);
            if (Math.Abs(diff) <= step)
                Value = dest;
            else
                Value += diff > 0 ? step : -step;
        }
    }

    private sealed class BrokenLinesState(List<string> lines, string fontName)
    {
        public readonly List<string> Lines = lines;
        public readonly string FontName = fontName;
    }

    private static void RegisterProjectBrutalityExtensions(ZScriptCompiledProgram program)
    {
        RegisterExtendedConstants(program);

        var objCls = program.FindClass("Object")!;
        var thinkerCls = program.FindClass("Thinker")!;
        var actorCls = program.FindClass("Actor")!;
        var invCls = program.FindClass("Inventory")!;
        var weaponCls = program.FindClass("Weapon")!;
        var ammoCls = program.FindClass("Ammo")!;
        var basicArmorCls = program.FindClass("BasicArmor")!;
        var basicArmorPickupCls = program.FindClass("BasicArmorPickup")!;
        var basicArmorBonusCls = program.FindClass("BasicArmorBonus")!;
        var playerInfoCls = program.FindClass("PlayerInfo")!;
        var pSpriteCls = program.FindClass("PSprite")!;
        var levelCls = program.FindClass("LevelLocals")!;
        var sectorCls = program.FindClass("Sector")!;
        var lineCls = program.FindClass("Line")!;
        var texIdCls = program.FindClass("TextureId")!;
        var thinkerIterCls = program.FindClass("ThinkerIterator")!;
        var actorIterCls = program.FindClass("ActorIterator")!;
        var consoleCls = program.FindClass("Console")!;
        var fontCls = program.FindClass("Font")!;
        var hudFontCls = program.FindClass("HUDFont")!;
        var brokenLinesCls = program.FindClass("BrokenLines")!;
        var dynValInterpCls = program.FindClass("DynamicValueInterpolator")!;
        var bindingsCls = program.FindClass("Bindings")!;
        var shaderCls = program.FindClass("Shader")!;
        var ppShaderCls = program.FindClass("PPShader")!;
        var netCmdCls = program.FindClass("NetworkCommand")!;
        var handlerCls = program.FindClass("EventHandler")!;
        var screenCls = program.FindClass("Screen")!;
        var statusBarCls = program.FindClass("BaseStatusBar")!;
        var statusScreenCls = program.FindClass("StatusScreen")!;

        RegisterExtendedObjectAndGlobalBindings(objCls, actorCls, texIdCls, thinkerCls, consoleCls);
        RegisterExtendedActorBindings(actorCls, invCls, weaponCls, ammoCls, basicArmorCls, basicArmorPickupCls, basicArmorBonusCls, sectorCls, lineCls, texIdCls);
        RegisterExtendedPlayerAndIteratorBindings(playerInfoCls, pSpriteCls, levelCls, actorCls, actorIterCls, thinkerIterCls, texIdCls);
        RegisterExtendedUiAndUtilityBindings(program, fontCls, hudFontCls, brokenLinesCls, dynValInterpCls, bindingsCls, shaderCls, ppShaderCls, netCmdCls, handlerCls, screenCls, statusBarCls, statusScreenCls, playerInfoCls, texIdCls);
    }

    private static void RegisterExtendedConstants(ZScriptCompiledProgram program)
    {
        var g = program.GlobalConstants;

        // CustomMissile / SpawnProjectile flags (CMF_*)
        g["CMF_AIMOFFSET"] = ZScriptValue.FromInt(1);
        g["CMF_AIMDIRECTION"] = ZScriptValue.FromInt(2);
        g["CMF_TRACKOWNER"] = ZScriptValue.FromInt(4);
        g["CMF_CHECKTARGETDEAD"] = ZScriptValue.FromInt(8);
        g["CMF_ABSOLUTEPITCH"] = ZScriptValue.FromInt(16);
        g["CMF_OFFSETPITCH"] = ZScriptValue.FromInt(32);
        g["CMF_SAVEPITCH"] = ZScriptValue.FromInt(64);
        g["CMF_ABSOLUTEANGLE"] = ZScriptValue.FromInt(128);
        g["CMF_BADPITCH"] = ZScriptValue.FromInt(256);

        // Particle / SetAngle flags (SPF_*)
        g["SPF_ROLL"] = ZScriptValue.FromInt(64);
        g["SPF_REPLACE"] = ZScriptValue.FromInt(128);
        g["SPF_NO_XY_SCALING"] = ZScriptValue.FromInt(256);

        // Actor pointer selectors (AAPTR_*)
        g["AAPTR_DEFAULT"] = ZScriptValue.FromInt(0);
        g["AAPTR_NULL"] = ZScriptValue.FromInt(1);
        g["AAPTR_TARGET"] = ZScriptValue.FromInt(2);
        g["AAPTR_MASTER"] = ZScriptValue.FromInt(4);
        g["AAPTR_TRACER"] = ZScriptValue.FromInt(8);
        g["AAPTR_PLAYER_GETTARGET"] = ZScriptValue.FromInt(16);
        g["AAPTR_PLAYER_GETCONVERSATION"] = ZScriptValue.FromInt(32);
        g["AAPTR_PLAYER1"] = ZScriptValue.FromInt(64);
        g["AAPTR_PLAYER2"] = ZScriptValue.FromInt(128);
        g["AAPTR_PLAYER3"] = ZScriptValue.FromInt(256);
        g["AAPTR_PLAYER4"] = ZScriptValue.FromInt(512);
        g["AAPTR_FRIENDPLAYER"] = ZScriptValue.FromInt(1024);
        g["AAPTR_LINETARGET"] = ZScriptValue.FromInt(2048);

        // PSprite flags & alignment (PSPF_*, PSPA_*)
        g["PSPF_ADDWEAPON"] = ZScriptValue.FromInt(1);
        g["PSPF_ADDBOB"] = ZScriptValue.FromInt(2);
        g["PSPF_POWDOUBLE"] = ZScriptValue.FromInt(4);
        g["PSPF_CVARFAST"] = ZScriptValue.FromInt(8);
        g["PSPF_FLIP"] = ZScriptValue.FromInt(16);
        g["PSPF_MIRROR"] = ZScriptValue.FromInt(32);
        g["PSPF_ALPHA"] = ZScriptValue.FromInt(64);
        g["PSPF_RENDERSTYLE"] = ZScriptValue.FromInt(128);
        g["PSPF_FORCESTYLE"] = ZScriptValue.FromInt(256);
        g["PSPF_FORCEALPHA"] = ZScriptValue.FromInt(512);
        g["PSPF_INTERPOLATE"] = ZScriptValue.FromInt(1024);
        g["PSPF_PLAYERTRANSLATED"] = ZScriptValue.FromInt(2048);
        g["PSPF_PIVOTPERCENT"] = ZScriptValue.FromInt(4096);
        g["PSPA_TOP"] = ZScriptValue.FromInt(0);
        g["PSPA_LEFT"] = ZScriptValue.FromInt(0);
        g["PSPA_CENTER"] = ZScriptValue.FromInt(1);
        g["PSPA_BOTTOM"] = ZScriptValue.FromInt(2);
        g["PSPA_RIGHT"] = ZScriptValue.FromInt(2);

        // WeaponReady flags (WRF_*) — exact GZDoom weapon.zs bit layout
        g["WRF_NOBOB"] = ZScriptValue.FromInt(1);
        g["WRF_NOSWITCH"] = ZScriptValue.FromInt(2);
        g["WRF_NOPRIMARY"] = ZScriptValue.FromInt(4);
        g["WRF_NOSECONDARY"] = ZScriptValue.FromInt(8);
        g["WRF_NOFIRE"] = ZScriptValue.FromInt(12); // WRF_NOPRIMARY | WRF_NOSECONDARY
        g["WRF_ALLOWRELOAD"] = ZScriptValue.FromInt(16);
        g["WRF_ALLOWZOOM"] = ZScriptValue.FromInt(32);
        g["WRF_DISABLESWITCH"] = ZScriptValue.FromInt(64);
        g["WRF_ALLOWUSER1"] = ZScriptValue.FromInt(128);
        g["WRF_ALLOWUSER2"] = ZScriptValue.FromInt(256);
        g["WRF_ALLOWUSER3"] = ZScriptValue.FromInt(512);
        g["WRF_ALLOWUSER4"] = ZScriptValue.FromInt(1024);

        // Sound attenuation & channel flags (ATTN_*, CHANF_*)
        g["ATTN_NONE"] = ZScriptValue.FromFloat(0.0);
        g["ATTN_NORM"] = ZScriptValue.FromFloat(1.0);
        g["ATTN_IDLE"] = ZScriptValue.FromFloat(1.001);
        g["ATTN_STATIC"] = ZScriptValue.FromFloat(3.0);
        g["CHANF_DEFAULT"] = ZScriptValue.FromInt(0);
        g["CHANF_LISTENERZ"] = ZScriptValue.FromInt(8);
        g["CHANF_MAYBE_LOCAL"] = ZScriptValue.FromInt(16);
        g["CHANF_IS3D"] = ZScriptValue.FromInt(32);
        g["CHANF_NOPAUSE"] = ZScriptValue.FromInt(64);
        g["CHANF_TRANSIENT"] = ZScriptValue.FromInt(128);

        // FaceTarget / FireProjectile / FireBullets / JumpIfTargetInLOS / Warp / TakeInventory / Damage / Trace flags
        g["FTF_CLAMP"] = ZScriptValue.FromInt(1);
        g["FTF_REMOVE"] = ZScriptValue.FromInt(2);
        g["FPF_AIMATANGLE"] = ZScriptValue.FromInt(1);
        g["FPF_TRANSFERTRANSLATION"] = ZScriptValue.FromInt(2);
        g["FPF_NOAUTOAIM"] = ZScriptValue.FromInt(4);
        g["FAF_BOTTOM"] = ZScriptValue.FromInt(1);
        g["FAF_MIDDLE"] = ZScriptValue.FromInt(2);
        g["FAF_TOP"] = ZScriptValue.FromInt(4);
        g["FAF_NODISTFACTOR"] = ZScriptValue.FromInt(8);

        // AimLineAttack / LineAttack / GetZAt / SpawnPuff / Sector / StatusBar flags
        g["ALF_FORCENOSMART"] = ZScriptValue.FromInt(1);
        g["ALF_CHECK3D"] = ZScriptValue.FromInt(2);
        g["ALF_CHECKNONSHOOTABLE"] = ZScriptValue.FromInt(4);
        g["ALF_CHECKCONVERSATION"] = ZScriptValue.FromInt(8);
        g["ALF_NOFRIENDS"] = ZScriptValue.FromInt(16);
        g["ALF_PORTALRESTRICT"] = ZScriptValue.FromInt(32);
        g["ALF_NOWEAPONCHECK"] = ZScriptValue.FromInt(64);

        g["LAF_ISMELEEATTACK"] = ZScriptValue.FromInt(1);
        g["LAF_NORANDOMPUFFZ"] = ZScriptValue.FromInt(2);
        g["LAF_NOIMPACTDECAL"] = ZScriptValue.FromInt(4);
        g["LAF_NOINTERACT"] = ZScriptValue.FromInt(8);
        g["LAF_TARGETISSOURCE"] = ZScriptValue.FromInt(16);
        g["LAF_OVERRIDEZ"] = ZScriptValue.FromInt(32);
        g["LAF_ABSOFFSET"] = ZScriptValue.FromInt(64);
        g["LAF_ABSPOSITION"] = ZScriptValue.FromInt(128);

        g["GZF_ABSOLUTEPOS"] = ZScriptValue.FromInt(1);
        g["GZF_CEILING"] = ZScriptValue.FromInt(2);
        g["GZF_NO3DFLOOR"] = ZScriptValue.FromInt(4);
        g["GZF_3DRESTRICT"] = ZScriptValue.FromInt(8);
        g["GZF_NOPORTALS"] = ZScriptValue.FromInt(16);

        g["PF_HITTHING"] = ZScriptValue.FromInt(1);
        g["PF_MELEERANGE"] = ZScriptValue.FromInt(2);
        g["PF_TEMPORARY"] = ZScriptValue.FromInt(4);
        g["PF_HITSKY"] = ZScriptValue.FromInt(8);
        g["PF_NORANDOMZ"] = ZScriptValue.FromInt(16);
        g["PF_HITTHINGBLEED"] = ZScriptValue.FromInt(32);

        g["SECPART_Floor"] = ZScriptValue.FromInt(0);
        g["SECPART_Ceiling"] = ZScriptValue.FromInt(1);
        g["HX_SHADOW"] = ZScriptValue.FromInt(0x00100000);

        g["JLOSF_PROJECTILE"] = ZScriptValue.FromInt(1);
        g["JLOSF_NOSIGHT"] = ZScriptValue.FromInt(2);
        g["JLOSF_CLOSENOFOV"] = ZScriptValue.FromInt(4);
        g["JLOSF_CLOSENOSIGHT"] = ZScriptValue.FromInt(8);
        g["JLOSF_CLOSENOJUMP"] = ZScriptValue.FromInt(16);
        g["JLOSF_DEADNOJUMP"] = ZScriptValue.FromInt(32);
        g["JLOSF_CHECKMASTER"] = ZScriptValue.FromInt(64);
        g["JLOSF_TARGETLOS"] = ZScriptValue.FromInt(128);
        g["JLOSF_FLIPFOV"] = ZScriptValue.FromInt(256);
        g["JLOSF_ALLYNOJUMP"] = ZScriptValue.FromInt(512);
        g["JLOSF_COMBATANTONLY"] = ZScriptValue.FromInt(1024);
        g["JLOSF_NOAUTOAIM"] = ZScriptValue.FromInt(2048);
        g["JLOSF_CHECKTRACER"] = ZScriptValue.FromInt(4096);

        g["WARPF_ABSOLUTEOFFSET"] = ZScriptValue.FromInt(1);
        g["WARPF_ABSOLUTEANGLE"] = ZScriptValue.FromInt(2);
        g["WARPF_USECALLERANGLE"] = ZScriptValue.FromInt(4);
        g["WARPF_NOCHECKPOSITION"] = ZScriptValue.FromInt(8);
        g["WARPF_INTERPOLATE"] = ZScriptValue.FromInt(16);
        g["WARPF_WARPINTERPOLATION"] = ZScriptValue.FromInt(32);
        g["WARPF_COPYINTERPOLATION"] = ZScriptValue.FromInt(64);
        g["WARPF_STOP"] = ZScriptValue.FromInt(128);
        g["WARPF_TOFLOOR"] = ZScriptValue.FromInt(256);
        g["WARPF_TESTONLY"] = ZScriptValue.FromInt(512);
        g["WARPF_ABSOLUTEPOSITION"] = ZScriptValue.FromInt(1024);
        g["WARPF_BOB"] = ZScriptValue.FromInt(2048);
        g["WARPF_MOVEPTR"] = ZScriptValue.FromInt(4096);
        g["WARPF_USEPTR"] = ZScriptValue.FromInt(8192);
        g["WARPF_COPYVELOCITY"] = ZScriptValue.FromInt(16384);
        g["WARPF_COPYPITCH"] = ZScriptValue.FromInt(32768);

        g["TIF_NOTAKEINFINITE"] = ZScriptValue.FromInt(1);

        g["DMG_NO_ARMOR"] = ZScriptValue.FromInt(1);
        g["DMG_NO_PROTECT"] = ZScriptValue.FromInt(2);
        g["DMG_NO_FACTOR"] = ZScriptValue.FromInt(4);
        g["DMG_FORCED"] = ZScriptValue.FromInt(8);
        g["DMG_EXPLOSION"] = ZScriptValue.FromInt(16);
        g["DMG_THRUSTLESS"] = ZScriptValue.FromInt(32);
        g["DMG_NO_PAIN"] = ZScriptValue.FromInt(64);
        g["DMG_INFLICTOR_IS_PUFF"] = ZScriptValue.FromInt(128);
        g["DMG_PLAYERFRIENDLY"] = ZScriptValue.FromInt(256);
        g["DMG_USEANGLE"] = ZScriptValue.FromInt(512);
        g["DMG_NO_ENHANCE"] = ZScriptValue.FromInt(1024);
        g["DMG_FOILINVUL"] = ZScriptValue.FromInt(2048);
        g["DMG_FOILBUDDHA"] = ZScriptValue.FromInt(4096);

        g["TRF_BLOCKSELF"] = ZScriptValue.FromInt(512);
        g["TRF_BLOCKUSE"] = ZScriptValue.FromInt(1024);
        g["TRF_BLOCKACTORS"] = ZScriptValue.FromInt(2048);

        // Player properties (PROP_*), MapThing flags (MTF_*), PlayerState (PST_*), Print levels
        g["PROP_FROZEN"] = ZScriptValue.FromInt(0);
        g["PROP_NOTARGET"] = ZScriptValue.FromInt(1);
        g["PROP_INSTANTWEAPONSWITCH"] = ZScriptValue.FromInt(2);
        g["PROP_FLY"] = ZScriptValue.FromInt(3);
        g["PROP_TOTALLYFROZEN"] = ZScriptValue.FromInt(4);
        g["PROP_INVULNERABILITY"] = ZScriptValue.FromInt(5);
        g["PROP_STRENGTH"] = ZScriptValue.FromInt(6);
        g["PROP_INVISIBILITY"] = ZScriptValue.FromInt(7);
        g["PROP_RADIATIONSUIT"] = ZScriptValue.FromInt(8);
        g["PROP_ALLMAP"] = ZScriptValue.FromInt(9);
        g["PROP_INFRARED"] = ZScriptValue.FromInt(10);
        g["PROP_WEAPONLEVEL2"] = ZScriptValue.FromInt(11);
        g["PROP_FLIGHT"] = ZScriptValue.FromInt(12);
        g["PROP_SPEED"] = ZScriptValue.FromInt(15);
        g["PROP_BUDDHA"] = ZScriptValue.FromInt(16);

        g["MTF_EASY"] = ZScriptValue.FromInt(1);
        g["MTF_NORMAL"] = ZScriptValue.FromInt(2);
        g["MTF_HARD"] = ZScriptValue.FromInt(4);
        g["MTF_AMBUSH"] = ZScriptValue.FromInt(8);
        g["MTF_DORMANT"] = ZScriptValue.FromInt(16);
        g["MTF_SINGLE"] = ZScriptValue.FromInt(256);
        g["MTF_COOPERATIVE"] = ZScriptValue.FromInt(512);
        g["MTF_DEATHMATCH"] = ZScriptValue.FromInt(1024);
        g["MTF_SHADOW"] = ZScriptValue.FromInt(2048);
        g["MTF_ALTSHADOW"] = ZScriptValue.FromInt(4096);
        g["MTF_FRIENDLY"] = ZScriptValue.FromInt(8192);
        g["MTF_STANDSTILL"] = ZScriptValue.FromInt(16384);
        g["MTF_SECRET"] = ZScriptValue.FromInt(0x400000);

        g["PST_LIVE"] = ZScriptValue.FromInt(0);
        g["PST_DEAD"] = ZScriptValue.FromInt(1);
        g["PST_REBORN"] = ZScriptValue.FromInt(2);
        g["PST_ENTER"] = ZScriptValue.FromInt(3);

        g["PRINT_LOW"] = ZScriptValue.FromInt(0);
        g["PRINT_MEDIUM"] = ZScriptValue.FromInt(1);
        g["PRINT_HIGH"] = ZScriptValue.FromInt(2);
        g["PRINT_CHAT"] = ZScriptValue.FromInt(3);
        g["PRINT_TEAMCHAT"] = ZScriptValue.FromInt(4);
        g["PRINT_LOG"] = ZScriptValue.FromInt(5);
        g["PRINT_BOLD"] = ZScriptValue.FromInt(6);
        g["PRINT_NONOTIFY"] = ZScriptValue.FromInt(128);

        g["GameTicRate"] = ZScriptValue.FromInt(35);
        g["TICRATE"] = ZScriptValue.FromInt(35);

        // Skill property IDs (SKILLP_*)
        g["SKILLP_AmmoFactor"] = ZScriptValue.FromInt(0);
        g["SKILLP_DropAmmoFactor"] = ZScriptValue.FromInt(1);
        g["SKILLP_ArmorFactor"] = ZScriptValue.FromInt(2);
        g["SKILLP_HealthFactor"] = ZScriptValue.FromInt(3);
        g["SKILLP_DamageFactor"] = ZScriptValue.FromInt(4);
        g["SKILLP_Aggressiveness"] = ZScriptValue.FromInt(5);
        g["SKILLP_MonsterHealth"] = ZScriptValue.FromInt(6);
        g["SKILLP_FriendlyHealth"] = ZScriptValue.FromInt(7);
        g["SKILLP_Respawn"] = ZScriptValue.FromInt(8);
        g["SKILLP_RespawnLimit"] = ZScriptValue.FromInt(9);
        g["SKILLP_FastMonsters"] = ZScriptValue.FromInt(10);
        g["SKILLP_SlowMonsters"] = ZScriptValue.FromInt(11);
        g["SKILLP_SpawnFilter"] = ZScriptValue.FromInt(12);
        g["SKILLP_ACSReturn"] = ZScriptValue.FromInt(13);

        // Additional HUD DI_* & DTA_* tags (aligned with ZScriptNativeRegistry DI_* layout)
        g["DI_MIRRORX"] = ZScriptValue.FromInt(0x4000);
        g["DI_MIRRORY"] = ZScriptValue.FromInt(0x10000);
        g["DI_ALPHASCALE"] = ZScriptValue.FromInt(0x20000);
        g["DI_NOSHADOW"] = ZScriptValue.FromInt(0x40000);

        g["DTA_AlphaChannel"] = ZScriptValue.FromInt(DtaBase + 30);
        g["DTA_Rotate"] = ZScriptValue.FromInt(DtaBase + 31);
        g["DTA_DestWidthF"] = ZScriptValue.FromInt(DtaBase + 32);
        g["DTA_DestHeightF"] = ZScriptValue.FromInt(DtaBase + 33);
        g["DTA_PivotPercent"] = ZScriptValue.FromInt(DtaBase + 34);
        g["DTA_CenterOffsetRel"] = ZScriptValue.FromInt(DtaBase + 35);
        g["DTA_Masked"] = ZScriptValue.FromInt(DtaBase + 36);
        g["DTA_Desaturate"] = ZScriptValue.FromInt(DtaBase + 37);
        g["DTA_HUDRules"] = ZScriptValue.FromInt(DtaBase + 38);
        g["DTA_FullscreenScale"] = ZScriptValue.FromInt(DtaBase + 39);
        g["DTA_FullscreenEx"] = ZScriptValue.FromInt(DtaBase + 40);
        g["DTA_Spacing"] = ZScriptValue.FromInt(DtaBase + 41);
        g["DTA_Monospace"] = ZScriptValue.FromInt(DtaBase + 42);
        g["DTA_Scale"] = ZScriptValue.FromInt(DtaBase + 43);
        g["DTA_FlipOffsets"] = ZScriptValue.FromInt(DtaBase + 44);
        g["DTA_LeftOffsetF"] = ZScriptValue.FromInt(DtaBase + 45);
        g["DTA_TopOffsetF"] = ZScriptValue.FromInt(DtaBase + 46);
        g["FSMode_ScaleToFit43"] = ZScriptValue.FromInt(1);
        g["SF_NOPULLIN"] = ZScriptValue.FromInt(1);
        g["SF_NOTURN"] = ZScriptValue.FromInt(2);
        g["SF_NOUSEAMMOMISS"] = ZScriptValue.FromInt(4);
        g["SF_NOUSEAMMO"] = ZScriptValue.FromInt(8);
        g["FFCF_3DRESTRICT"] = ZScriptValue.FromInt(1);
        g["CLOFF_SKIPOBJECT"] = ZScriptValue.FromInt(1);
        g["FLAG_NO_CHANGE"] = ZScriptValue.FromInt(-1);
        g["TOK_SkipEmpty"] = ZScriptValue.FromInt(0);
        g["TOK_KeepEmpty"] = ZScriptValue.FromInt(1);
        g["BT_RUN"] = ZScriptValue.FromInt(256);
        g["CF_NOVELOCITY"] = ZScriptValue.FromInt(4);
        g["TURN180_TICKS"] = ZScriptValue.FromInt(10);
        g["CROUCHSPEED"] = ZScriptValue.FromFloat(1.0 / 12.0);
        g["MODINPUT_FORWARDMOVE"] = ZScriptValue.FromInt(4);
        g["MODINPUT_SIDEMOVE"] = ZScriptValue.FromInt(5);
        g["MODINPUT_UPMOVE"] = ZScriptValue.FromInt(6);
        g["SPAC_PlayerActivate"] = ZScriptValue.FromInt(0x001F);
        g["GS_FullConsole"] = ZScriptValue.FromInt(5);
        g["Line_Horizon"] = ZScriptValue.FromInt(9);
        g["WP_NOCHANGE"] = ZScriptValue.Null;
    }

    private static void RegisterExtendedObjectAndGlobalBindings(
        ZScriptClass objCls, ZScriptClass actorCls, ZScriptClass texIdCls, ZScriptClass thinkerCls, ZScriptClass consoleCls)
    {
        // Global singletons/properties
        AddField(objCls, "skyflatnum", ZScriptType.ForClass(texIdCls), ZScriptScope.Data,
            (vm, _) =>
            {
                var rt = GetRuntime(vm);
                int idx = rt != null ? rt.ResolveTextureHandle(rt.World.GameInfo.SkyFlatName) : 0;
                return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, readOnly: true);

        AddField(objCls, "intermissioncounter", ZScriptType.Bool, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.World.GameInfo.IntermissionCounter ?? true), readOnly: true);
        AddField(objCls, "teamplay", ZScriptType.Bool, ZScriptScope.Data, (_, _) => ZScriptValue.FromBool(false), readOnly: true);
        AddField(objCls, "CleanWidth", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetScreenWidth(vm) / Math.Max(1, GetScreenWidth(vm) / 320)), readOnly: true);
        AddField(objCls, "CleanHeight", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetScreenHeight(vm) / Math.Max(1, GetScreenHeight(vm) / 200)), readOnly: true);
        AddField(objCls, "CleanWidth_1", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetScreenWidth(vm) / Math.Max(1, Math.Min(GetScreenWidth(vm) / 320, GetScreenHeight(vm) / 200))), readOnly: true);
        AddField(objCls, "CleanHeight_1", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetScreenHeight(vm) / Math.Max(1, Math.Min(GetScreenWidth(vm) / 320, GetScreenHeight(vm) / 200))), readOnly: true);

        AddField(objCls, "AllClasses", ZScriptType.ForArray(ZScriptType.ForClassRef(objCls)), ZScriptScope.Data,
            (vm, _) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClassRef(objCls));
                foreach (var c in vm.Program.OrderedClasses)
                    arr.Push(ZScriptValue.FromRef(c));
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);

        AddField(objCls, "AllActorClasses", ZScriptType.ForArray(ZScriptType.ForClassRef(actorCls)), ZScriptScope.Data,
            (vm, _) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClassRef(actorCls));
                foreach (var c in vm.Program.OrderedClasses)
                    if (c.IsActor)
                        arr.Push(ZScriptValue.FromRef(c));
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);

        // RandomPick / FRandomPick / CRandom / CFRandom / CRandomPick / CFRandomPick
        static void DoRandomPick(ZScriptVm vm, ZScriptObject? _, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> res, out int rc)
        {
            rc = 1;
            if (args.Length == 0) { res[0] = ZScriptValue.Zero; return; }
            int idx = Random.Shared.Next(args.Length);
            res[0] = args[idx];
        }

        static void DoCRandom(ZScriptVm vm, ZScriptObject? _, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> res, out int rc)
        {
            rc = 1;
            int min = args.Length > 0 ? args[0].AsInt() : 0;
            int max = args.Length > 1 ? args[1].AsInt() : 255;
            if (max < min) (min, max) = (max, min);
            res[0] = ZScriptValue.FromInt(Random.Shared.Next(min, max + 1));
        }

        static void DoCFRandom(ZScriptVm vm, ZScriptObject? _, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> res, out int rc)
        {
            rc = 1;
            double min = args.Length > 0 ? args[0].AsDouble() : 0.0;
            double max = args.Length > 1 ? args[1].AsDouble() : 1.0;
            res[0] = ZScriptValue.FromFloat(min + Random.Shared.NextDouble() * (max - min));
        }

        AddMethod(objCls, "RandomPick", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg, DoRandomPick);
        AddMethod(objCls, "FRandomPick", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg, DoRandomPick);
        AddMethod(objCls, "CRandom", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static, DoCRandom,
            ("min", ZScriptType.Int, ZScriptValue.FromInt(0)), ("max", ZScriptType.Int, ZScriptValue.FromInt(255)));
        AddMethod(objCls, "CFRandom", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static, DoCFRandom,
            ("min", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("max", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));
        AddMethod(objCls, "CRandomPick", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg, DoRandomPick);
        AddMethod(objCls, "CFRandomPick", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg, DoRandomPick);

        // Global sound, music, and skill property helpers
        AddMethod(objCls, "S_StartSound", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length == 0) return;
                var rt = GetRuntime(vm);
                string snd = ReadStringOrName(vm, args[0]);
                if (rt == null || string.IsNullOrEmpty(snd)) return;
                int channel = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 0;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                float vol = args.Length > 3 ? (float)Math.Clamp(args[3].AsDouble(), 0.0, 1.0) : 1.0f;
                float pitch = args.Length > 5 ? (float)args[5].AsDouble() : 0.0f;
                bool looping = (flags & (256 | 4096)) != 0;
                bool overlap = channel == 0 || (flags & (512 | 8192)) != 0;
                bool noStop = (flags & 16384) != 0;
                if (!looping && vol <= 0f)
                    return;

                var src = Helion.World.Sound.DefaultSoundSource.Default;
                if (noStop && rt.World.SoundManager.IsSourcePlayingSound(src, channel))
                    return;

                var created = rt.World.SoundManager.CreateSoundOn(src, snd,
                    new Helion.Audio.SoundParams(src, loop: looping, attenuation: Helion.Audio.Attenuation.None, volume: vol,
                        channel: Helion.Audio.SoundParams.ChannelForId(channel), overlap: overlap, channelId: channel));
                if (created != null && pitch > 0f && Math.Abs(pitch - 1.0f) > 0.001f)
                {
                    float clampedPitch = Math.Clamp(pitch, 0.05f, 8.0f);
                    created.Pitch = clampedPitch;
                    created.SetPitch(clampedPitch);
                }
            },
            ("sound_id", ZScriptType.Null, null),
            ("channel", ZScriptType.Int, ZScriptValue.Zero),
            ("flags", ZScriptType.Int, ZScriptValue.Zero),
            ("volume", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("attenuation", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("startTime", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(objCls, "SetMusicVolume", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static, NoOpNative,
            ("vol", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(objCls, "G_SkillPropertyFloat", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var sd = GetRuntime(vm)?.World.SkillDefinition;
                int prop = args.Length > 0 ? args[0].AsInt() : 0;
                double val = prop switch
                {
                    0 => sd?.AmmoFactor ?? 1.0,
                    1 => sd?.DropAmmoFactor ?? 0.5,
                    2 => sd?.ArmorFactor ?? 1.0,
                    3 => sd?.HealthFactor ?? 1.0,
                    4 => sd?.DamageFator ?? 1.0,
                    5 => sd?.MonsterAggressiveness ?? 0.0,
                    6 => sd?.MonsterHealthFactor ?? 1.0,
                    7 => sd?.FriendlyHealthFactor ?? 1.0,
                    _ => 1.0
                };
                res[0] = ZScriptValue.FromFloat(val);
            }, ("prop", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(objCls, "G_SkillPropertyInt", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var sd = GetRuntime(vm)?.World.SkillDefinition;
                int prop = args.Length > 0 ? args[0].AsInt() : 0;
                int val = prop switch
                {
                    9 => sd?.RespawnLimit ?? 0,
                    10 => sd?.FastMonsters == true ? 1 : 0,
                    11 => sd?.SlowMonsters == true ? 1 : 0,
                    12 => sd?.SpawnFilter ?? 2,
                    _ => 0
                };
                res[0] = ZScriptValue.FromInt(val);
            }, ("prop", ZScriptType.Int, ZScriptValue.Zero));

        // Thinker static constants & helpers
        thinkerCls.Constants["TICRATE"] = ZScriptValue.FromInt(35);
        AddMethod(thinkerCls, "Tics2Seconds", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat((args.Length > 0 ? args[0].AsInt() : 0) / 35.0);
            }, ("tics", ZScriptType.Int, ZScriptValue.Zero));

        // Console.PrintfEx
        AddMethod(consoleCls, "PrintfEx", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length < 2) return;
                string fmt = args[1].AsString();
                if (!string.IsNullOrEmpty(fmt))
                    Log.Debug("[ZScript] {0}", fmt);
            }, ("printlevel", ZScriptType.Int, ZScriptValue.Zero), ("fmt", ZScriptType.String, ZScriptValue.FromString(string.Empty)));
    }

    private static void RegisterExtendedActorBindings(
        ZScriptClass actorCls, ZScriptClass invCls, ZScriptClass weaponCls, ZScriptClass ammoCls,
        ZScriptClass basicArmorCls, ZScriptClass basicArmorPickupCls, ZScriptClass basicArmorBonusCls,
        ZScriptClass sectorCls, ZScriptClass lineCls, ZScriptClass texIdCls)
    {
        // Actor fields
        AddField(actorCls, "CeilingPic", ZScriptType.ForClass(texIdCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                int idx = GetEntity(self)?.Sector.Ceiling.TextureHandle ?? 0;
                return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, readOnly: true);

        AddField(actorCls, "FloorPic", ZScriptType.ForClass(texIdCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                int idx = GetEntity(self)?.Sector.Floor.TextureHandle ?? 0;
                return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, readOnly: true);

        AddField(actorCls, "FloorSector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? GetRuntime(vm)?.WrapSector(e.Sector) : null), readOnly: true);

        AddField(actorCls, "CeilingSector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? GetRuntime(vm)?.WrapSector(e.Sector) : null), readOnly: true);

        AddField(actorCls, "BlockingMobj", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.BlockingEntity is Entity b && !b.IsDisposed ? GetRuntime(vm)?.GetOrWrapEntity(b) : null),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.BlockingEntity = GetEntity(val.RefVal as ZScriptObject); });

        AddField(actorCls, "BlockingLine", ZScriptType.ForClass(lineCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e)
                    return ZScriptValue.Null;
                if (e.ScriptBlockingLine != null)
                    return ZScriptValue.FromRef(rt.WrapLine(e.ScriptBlockingLine));
                if (e.BlockingBlockLineIndex < 0)
                    return ZScriptValue.Null;
                var blockLines = rt.World.Blockmap.BlockLines;
                if ((uint)e.BlockingBlockLineIndex < (uint)blockLines.Length)
                {
                    int lineId = blockLines[e.BlockingBlockLineIndex].LineId;
                    if ((uint)lineId < (uint)rt.World.Lines.Count)
                        return ZScriptValue.FromRef(rt.WrapLine(rt.World.Lines[lineId]));
                }
                return ZScriptValue.Null;
            },
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                    e.ScriptBlockingLine = val.RefVal is ZScriptObject obj ? obj.NativeHost as Helion.World.Geometry.Lines.Line : null;
            });

        AddField(actorCls, "bloodcolor", ZScriptType.Color, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(0), (_, _, _) => { });
        AddField(actorCls, "bouncefactor", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.BounceFactor ?? 0.7),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.BounceFactor = val.AsDouble(); });
        AddField(actorCls, "MaxStepHeight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.MaxStepHeight ?? 24.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.MaxStepHeight = val.AsDouble(); });
        AddField(actorCls, "maxDropOffHeight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.MaxDropOffHeight ?? 24.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.MaxDropOffHeight = val.AsDouble(); });
        AddField(actorCls, "SpawnPoint", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec3.FromVec3D(e.SpawnPoint) : new ZScriptVec3()),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec3 v) e.SpawnPoint = v.ToVec3D(); });
        AddField(actorCls, "ripperlevel", ZScriptType.Int, ZScriptScope.Play, (_, _) => ZScriptValue.Zero, (_, _, _) => { });
        AddField(actorCls, "Inv", ZScriptType.ForClass(invCls), ZScriptScope.Play, (_, _) => ZScriptValue.Null, readOnly: true);
        AddField(actorCls, "bRIPPER", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Flags.Ripper() ?? false),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Flags.SetRipper(val.AsBool()); });
        AddField(actorCls, "bSkyExplode", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.ZDoomFlags & ZDoomEntityFlags.SkyExplode) != 0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (val.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.SkyExplode;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.SkyExplode;
                }
            });
        AddField(actorCls, "bTHRUACTORS", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Flags.ThruActors() ?? false),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Flags.SetThruActors(val.AsBool()); });
        AddField(actorCls, "bBounceOnActors", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.ZDoomFlags & ZDoomEntityFlags.BounceOnActors) != 0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (val.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.BounceOnActors;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.BounceOnActors;
                }
            });
        AddField(actorCls, "bONMOBJ", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.OnEntity() != null), (_, _, _) => { });
        AddField(actorCls, "bMBFBOUNCER", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Flags.MbfBouncer() ?? false),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Flags.SetMbfBouncer(val.AsBool()); });
        AddField(actorCls, "bSTEALTH", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Flags.Stealth() ?? false),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Flags.SetStealth(val.AsBool()); });

        AddField(actorCls, "Floorclip", ZScriptType.Double, ZScriptScope.Play,
            (_, _) => ZScriptValue.FromFloat(0.0), (_, _, _) => { });

        AddField(actorCls, "bloodtranslation", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.ColormapIndex ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.ColormapIndex = val.AsInt(); });

        AddField(actorCls, "spawnFlags", ZScriptType.Int, ZScriptScope.Play,
            (_, _) => ZScriptValue.Zero, (_, _, _) => { });

        AddField(actorCls, "DamageType", ZScriptType.Name, ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromInt(vm.Program.Names.Intern(GetEntity(self)?.Properties.DamageType ?? "Normal")),
            (vm, self, val) => { if (GetEntity(self) is Entity e) e.Properties.DamageType = ReadStringOrName(vm, val); });

        AddField(actorCls, "bNoAttenPickupSound", ZScriptType.Bool, ZScriptScope.Play,
            (_, _) => ZScriptValue.FromBool(false), (_, _, _) => { });
        AddField(actorCls, "bSpriteFlip", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.RenderFlags & (int)ZScriptRenderFlags.XFlip) != 0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (val.AsBool()) e.RenderFlags |= (int)ZScriptRenderFlags.XFlip;
                    else e.RenderFlags &= ~(int)ZScriptRenderFlags.XFlip;
                }
            });
        AddField(actorCls, "bFloorHugger", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Definition.FloorHugger ?? false), (_, _, _) => { });
        AddField(actorCls, "bCeilingHugger", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self)?.Definition.CeilingHugger ?? false), (_, _, _) => { });

        // Actor methods
        AddMethod(actorCls, "SetInventory", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length < 2) return;
                string type = ReadStringOrName(vm, args[0]);
                int desired = Math.Max(0, args[1].AsInt());
                int cur = ZScriptWorldRuntime.CountScriptInventory(e, type);
                if (desired > cur)
                    rt.GiveScriptInventory(e, type, desired - cur);
                else if (desired < cur)
                    rt.TakeScriptInventory(e, type, cur - desired);
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.Zero), ("createTossable", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "CopyBloodColor", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity dst || args.Length == 0 || GetEntity(args[0].RefVal as ZScriptObject) is not Entity src)
                    return;
                dst.Properties.BloodColor = src.Properties.BloodColor;
                dst.Properties.BloodPaletteColor = src.Properties.BloodPaletteColor;
                dst.Properties.ColormapIndex = src.Properties.ColormapIndex;
            }, ("other", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "Vel3DFromAngle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length < 3) return;
                double speed = args[0].AsDouble();
                double angRad = args[1].AsDouble() * ZScriptMath.DegToRad;
                double pitchRad = args[2].AsDouble() * ZScriptMath.DegToRad;
                double cosP = Math.Cos(pitchRad);
                e.Velocity = new Vec3D(speed * cosP * Math.Cos(angRad), speed * cosP * Math.Sin(angRad), -speed * Math.Sin(pitchRad));
                e.WakeForTick();
            }, ("speed", ZScriptType.Double, null), ("angle", ZScriptType.Double, null), ("pitch", ZScriptType.Double, null));

        AddMethod(actorCls, "SetZ", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    e.Position.Z = args[0].AsDouble();
                    e.WakeForTick();
                }
            }, ("z", ZScriptType.Double, null));

        AddMethod(actorCls, "Thrust", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double speed = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double angRad = args.Length > 1 ? args[1].AsDouble() * ZScriptMath.DegToRad : e.AngleRadians;
                e.Velocity.X += speed * Math.Cos(angRad);
                e.Velocity.Y += speed * Math.Sin(angRad);
                e.WakeForTick();
            }, ("speed", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("angle", ZScriptType.Double, null));

        AddMethod(actorCls, "ExplodeMissile", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && e.Definition.DeathState.HasValue)
                {
                    e.Velocity = Vec3D.Zero;
                    e.Flags.ClearMissile();
                    e.FrameState.SetFrameIndex(e, e.Definition.DeathState.Value);
                }
            }, ("lin", ZScriptType.ForClass(lineCls), ZScriptValue.Null), ("target", ZScriptType.ForClass(actorCls), ZScriptValue.Null), ("onsky", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_SetBlend", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Player || args.Length < 3 || GetRuntime(vm) is not { } rt) return;
                ParseZScriptColor(args[0], out byte r1, out byte g1, out byte b1);
                float a1 = (float)Math.Clamp(args[1].AsDouble(), 0.0, 1.0);
                int tics = Math.Max(0, args[2].AsInt());
                byte r2 = r1, g2 = g1, b2 = b1;
                if (args.Length > 3 && (args[3].Kind == ZScriptRegKind.String || args[3].AsInt() != 0))
                    ParseZScriptColor(args[3], out r2, out g2, out b2);
                float a2 = args.Length > 4 ? (float)Math.Clamp(args[4].AsDouble(), 0.0, 1.0) : 0f;
                double durationSec = tics / Constants.TicksPerSecond;
                rt.World.AcsExecutor.Hud.SetFadeRange(r1, g1, b1, a1, r2, g2, b2, a2, durationSec);
            }, ("color1", ZScriptType.Color, ZScriptValue.Zero), ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("tics", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_SpriteOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                {
                    double x = args.Length > 0 ? args[0].AsDouble() : 0.0;
                    double y = args.Length > 1 ? args[1].AsDouble() : 0.0;
                    e.SpriteOffset = new Vec2D(x, y);
                }
            }, ("x", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("y", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "A_SetTranslation", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                string transName = ReadStringOrName(vm, args[0]);
                e.ScriptTranslation = transName;
                if (string.IsNullOrEmpty(transName))
                    e.Properties.ColormapIndex = null;
                else if (e.World.ArchiveCollection.Definitions.NamedTranslations.TryGetValue(transName, out int cmapIdx))
                    e.Properties.ColormapIndex = cmapIdx;
            }, ("transname", ZScriptType.Null, null));

        AddMethod(actorCls, "A_AttachLightDef", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length < 2) return;
                string lightId = ReadStringOrName(vm, args[0]);
                string lightDefName = ReadStringOrName(vm, args[1]);
                if (string.IsNullOrEmpty(lightId) || string.IsNullOrEmpty(lightDefName)) return;
                if (!e.World.ArchiveCollection.Definitions.GldefsDefinition.DynamicLights.TryGetValue(lightDefName, out var def))
                    return;
                e.AttachDynamicLight(new Entity.AttachedDynamicLight
                {
                    Id = lightId,
                    Type = def.Type,
                    Color = def.Color,
                    Size = def.Size,
                    SecondarySize = def.SecondarySize,
                    Interval = def.Interval,
                    Chance = def.Chance,
                    Offset = def.Offset,
                    Subtractive = def.Subtractive,
                    DontLightSelf = def.DontLightSelf,
                    IsWorldOffset = false,
                    SpawnTick = e.World.Gametick
                });
            }, ("lightid", ZScriptType.Null, null), ("lightdef", ZScriptType.Null, null));
        AddMethod(actorCls, "A_RemoveLight", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;
                e.RemoveDynamicLight(ReadStringOrName(vm, args[0]));
            }, ("lightid", ZScriptType.Null, null));

        AddMethod(actorCls, "A_Log", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length > 0)
                    Log.Debug("[ZScript A_Log] {0}", args[0].AsString());
            }, ("text", ZScriptType.String, ZScriptValue.FromString(string.Empty)), ("local", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMethod(actorCls, "A_LogInt", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action, NoOpNative, ("v", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(actorCls, "A_LogFloat", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action, NoOpNative, ("v", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "GetAge", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetEntity(self) is Entity e ? Math.Max(0, e.World.Gametick - e.SpawnGametick) : 0);
            });

        AddMethod(actorCls, "Warp", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                var dest = GetEntity(args[0].RefVal as ZScriptObject);
                if (dest == null) return;
                double xofs = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double yofs = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double zofs = args.Length > 3 ? args[3].AsDouble() : 0.0;
                double angDeg = args.Length > 4 ? args[4].AsDouble() : 0.0;
                int flags = args.Length > 5 ? args[5].AsInt() : 0;
                double baseAng = (flags & 4) != 0 ? e.AngleRadians : dest.AngleRadians; // WARPF_USECALLERANGLE
                double finalAng = (flags & 2) != 0 ? angDeg * ZScriptMath.DegToRad : baseAng + angDeg * ZScriptMath.DegToRad;
                Vec3D newPos;
                if ((flags & 1024) != 0) // WARPF_ABSOLUTEPOSITION
                    newPos = new Vec3D(xofs, yofs, zofs);
                else if ((flags & 1) != 0) // WARPF_ABSOLUTEOFFSET
                    newPos = dest.Position + new Vec3D(xofs, yofs, zofs);
                else
                {
                    double c = Math.Cos(finalAng), s = Math.Sin(finalAng);
                    newPos = dest.Position + new Vec3D(xofs * c - yofs * s, xofs * s + yofs * c, zofs);
                }
                if ((flags & 256) != 0) // WARPF_TOFLOOR
                    newPos.Z = dest.HighestFloorZ + zofs;
                if ((flags & 512) == 0) // !WARPF_TESTONLY
                {
                    e.Position = newPos;
                    e.AngleRadians = finalAng;
                    if ((flags & 128) != 0) // WARPF_STOP
                        e.Velocity = Vec3D.Zero;
                    e.WakeForTick();
                }
                res[0] = ZScriptValue.FromBool(true);
            }, ("dest", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "GiveBody", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                int num = args[0].AsInt();
                int max = args.Length > 1 ? args[1].AsInt() : 0;
                int cap = max > 0 ? max : (e.PlayerObj != null ? e.Definition.Properties.Health : e.Definition.Properties.Health);
                if (cap <= 0) cap = 100;
                if (num > 0 && e.Health < cap)
                {
                    e.Health = Math.Min(cap, e.Health + num);
                    res[0] = ZScriptValue.FromBool(true);
                }
            }, ("num", ZScriptType.Int, ZScriptValue.Zero), ("max", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "AddInventory", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) return;
                if (args[0].RefVal is ZScriptObject itemObj)
                    rt.GiveScriptInventory(e, itemObj.Class.Name, 1);
            }, ("item", ZScriptType.ForClass(invCls), null));

        AddMethod(actorCls, "SpawnBlood", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 3 || args[0].RefVal is not ZScriptVec3 pos) return;
                var selfEnt = GetEntity(self);
                string bloodClass = selfEnt?.Definition.Properties.BloodType ?? "Blood";
                if (string.IsNullOrEmpty(bloodClass)) bloodClass = "Blood";
                double dirRad = args[1].AsDouble() * (Math.PI / 180.0);
                int damage = args[2].AsInt();
                int stateOffset = damage <= 12 ? (damage >= 9 ? 1 : 2) : 0;
                var blood = rt.World.EntityManager.Create(
                    bloodClass,
                    pos.ToVec3D(),
                    beforeInit: b =>
                    {
                        b.AngleRadians = dirRad;
                        b.PrevAngleRadians = dirRad;
                        if (selfEnt != null)
                        {
                            b.SetTarget(selfEnt);
                            b.SetOwner(selfEnt);
                        }
                    },
                    skipNoDelay: stateOffset > 0);
                if (blood != null && !blood.IsDisposed)
                {
                    if (stateOffset > 0 && blood.Definition.SpawnState.HasValue)
                        blood.FrameState.SetFrameIndex(blood, blood.Definition.SpawnState.Value + stateOffset);
                    if (!blood.IsDisposed)
                        res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(blood));
                }
            }, ("pos1", ZScriptType.Vector3, null), ("dir", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("damage", ZScriptType.Int, ZScriptValue.FromInt(1)));

        AddMethod(actorCls, "IsInvulnerable", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.Flags.Invulnerable() || (e is Player p && p.IsInvulnerable)));
            });

        AddMethod(actorCls, "PlayerNumber", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetEntity(self) is Player p ? p.PlayerNumber : -1);
            });

        AddMethod(actorCls, "PlayIdle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(actorCls, "PlayRunning", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(actorCls, "PlayAttacking", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(actorCls, "PlayAttacking2", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);

        AddMethod(actorCls, "A_OverlayPivotAlign", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 3) return;
                var w = p.AnimationWeapon ?? p.Weapon;
                w?.SetOverlayPivotAlign(args[0].AsInt(), args[1].AsInt(), args[2].AsInt());
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("halign", ZScriptType.Int, ZScriptValue.Zero), ("valign", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_OverlayRotate", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 1) return;
                var w = p.AnimationWeapon ?? p.Weapon;
                w?.SetOverlayRotate(args[0].AsInt(), args.Length > 1 ? args[1].AsDouble() : 0.0, args.Length > 2 ? args[2].AsInt() : 0);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("degrees", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_SetOverlaySprite", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 2 || GetRuntime(vm) is not { } rt) return;
                var w = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (w == null) return;
                int layer = args[0].AsInt();
                string spriteName = ReadStringOrName(vm, args[1]);
                if (!string.IsNullOrEmpty(spriteName))
                {
                    int spriteIdx = rt.World.ArchiveCollection.EntityFrameTable.GetSpriteIndex(spriteName);
                    w.SetOverlaySprite(layer, spriteIdx);
                }
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("sprite", ZScriptType.String, ZScriptValue.FromString(string.Empty)));

        AddMethod(actorCls, "SetPlayerProperty", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 3) return;
                bool set = args[1].AsInt() != 0;
                int which = args[2].AsInt();
                int mask = which switch
                {
                    0 => 64,   // CF_FROZEN
                    1 => 8,    // CF_NOTARGET
                    2 => 1024, // CF_INSTANTWEAPSWITCH
                    3 => 16,   // CF_FLY
                    4 => 2048, // CF_TOTALLYFROZEN
                    _ => 0
                };
                if (mask != 0)
                    p.ScriptCheatsMask = set ? (p.ScriptCheatsMask | mask) : (p.ScriptCheatsMask & ~mask);
            }, ("allplayers", ZScriptType.Int, ZScriptValue.Zero), ("set", ZScriptType.Int, ZScriptValue.Zero), ("which", ZScriptType.Int, ZScriptValue.Zero));

        // Inventory / Weapon / Armor fields
        AddField(invCls, "PickupSound", ZScriptType.Sound, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromString(GetEntity(self)?.Definition.Properties.Inventory.PickupSound ?? string.Empty),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Inventory.PickupSound = val.AsString(); });

        AddField(invCls, "UseSound", ZScriptType.Sound, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromString(GetEntity(self)?.Definition.Properties.Inventory.UseSound ?? string.Empty),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Inventory.UseSound = val.AsString(); });

        AddField(invCls, "Icon", ZScriptType.ForClass(texIdCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                string icon = GetEntity(self)?.Definition.Properties.Inventory.Icon ?? string.Empty;
                int idx = rt != null && !string.IsNullOrEmpty(icon) ? rt.ResolveTextureHandle(icon) : 0;
                return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, (_, _, _) => { });

        AddField(weaponCls, "AmmoType1", ZScriptType.ForClassRef(ammoCls), ZScriptScope.Play,
            (vm, self) =>
            {
                string name = self?.NativeHost is Weapon w ? (w.Definition.Properties.Weapons.AmmoType1 ?? w.Definition.Properties.Weapons.AmmoType ?? string.Empty)
                    : (GetEntity(self)?.Definition.Properties.Weapons.AmmoType1 ?? GetEntity(self)?.Definition.Properties.Weapons.AmmoType ?? string.Empty);
                return ZScriptValue.FromRef(!string.IsNullOrEmpty(name) ? vm.Program.FindClass(name) : null);
            }, (_, _, _) => { });

        AddField(weaponCls, "AmmoType2", ZScriptType.ForClassRef(ammoCls), ZScriptScope.Play,
            (vm, self) =>
            {
                string name = self?.NativeHost is Weapon w ? (w.Definition.Properties.Weapons.AmmoType2 ?? string.Empty)
                    : (GetEntity(self)?.Definition.Properties.Weapons.AmmoType2 ?? string.Empty);
                return ZScriptValue.FromRef(!string.IsNullOrEmpty(name) ? vm.Program.FindClass(name) : null);
            }, (_, _, _) => { });

        AddField(weaponCls, "AmmoUse1", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.AmmoUse : (GetEntity(self)?.Definition.Properties.Weapons.AmmoUse ?? 0)),
            (_, _, _) => { });

        AddField(weaponCls, "AmmoUse2", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.AmmoUse2 : (GetEntity(self)?.Definition.Properties.Weapons.AmmoUse2 ?? 0)),
            (_, _, _) => { });
        AddField(weaponCls, "AmmoGive1", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.AmmoGive : (GetEntity(self)?.Definition.Properties.Weapons.AmmoGive ?? 0)),
            (_, _, _) => { });
        AddField(weaponCls, "AmmoGive2", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.AmmoGive2 : (GetEntity(self)?.Definition.Properties.Weapons.AmmoGive2 ?? 0)),
            (_, _, _) => { });

        AddField(weaponCls, "SlotNumber", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.SlotNumber : (GetEntity(self)?.Definition.Properties.Weapons.SlotNumber ?? -1)),
            (_, _, _) => { });

        AddField(weaponCls, "SlotPriority", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Weapon w ? w.Definition.Properties.Weapons.SlotPriority : (GetEntity(self)?.Definition.Properties.Weapons.SlotPriority ?? 0.0)),
            (_, _, _) => { });

        AddField(basicArmorCls, "SavePercent", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.Armor.SavePercent ?? 0.33335),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SavePercent = val.AsDouble(); });
        AddField(basicArmorCls, "ActualSaveAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Armor.SaveAmount ?? 0), (_, _, _) => { });

        AddField(basicArmorPickupCls, "SavePercent", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.Armor.SavePercent ?? 0.33335),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SavePercent = val.AsDouble(); });
        AddField(basicArmorPickupCls, "SaveAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Armor.SaveAmount ?? 100),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SaveAmount = val.AsInt(); });

        AddField(basicArmorBonusCls, "SavePercent", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.Armor.SavePercent ?? 0.33335),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SavePercent = val.AsDouble(); });
        AddField(basicArmorBonusCls, "SaveAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Armor.SaveAmount ?? 1),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.SaveAmount = val.AsInt(); });
        AddField(basicArmorBonusCls, "MaxSaveAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Armor.MaxSaveAmount ?? 200),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Armor.MaxSaveAmount = val.AsInt(); });
    }

    private static void RegisterExtendedPlayerAndIteratorBindings(
        ZScriptClass playerInfoCls, ZScriptClass pSpriteCls, ZScriptClass levelCls,
        ZScriptClass actorCls, ZScriptClass actorIterCls, ZScriptClass thinkerIterCls, ZScriptClass texIdCls)
    {
        // PlayerInfo.FindPSprite & playerstate
        AddField(playerInfoCls, "playerstate", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p && p.IsDead() ? 1 : 0),
            (_, _, _) => { });

        AddMethod(playerInfoCls, "FindPSprite", ZScriptType.ForClass(pSpriteCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (self?.NativeHost is not Player p) return;
                int layer = args.Length > 0 ? args[0].AsInt() : 1;
                var fs = GetPSpriteFrameState(p, layer);
                if (fs.HasValue && !fs.Value.Frame.IsNullFrame)
                    res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.WrapPSprite(p, layer));
            }, ("id", ZScriptType.Int, ZScriptValue.FromInt(1)));

        // ThinkerIterator.Reinit & ActorIterator.Reinit
        AddMethod(thinkerIterCls, "Reinit", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptObjectEnumerator en)
                    en.Reset();
            });

        AddMethod(actorIterCls, "Reinit", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptObjectEnumerator en)
                    en.Reset();
            });

        // LevelLocals.CreateActorIterator & map info fields
        AddMethod(levelCls, "CreateActorIterator", ZScriptType.ForClass(actorIterCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int tid = args.Length > 0 ? args[0].AsInt() : 0;
                string filter = args.Length > 1 ? ReadStringOrName(vm, args[1]) : string.Empty;
                bool matchAll = string.IsNullOrEmpty(filter) || filter.Equals("Actor", StringComparison.OrdinalIgnoreCase);
                var rt = GetRuntime(vm);
                var list = new List<ZScriptObject>();
                if (rt != null)
                {
                    if (tid != 0)
                    {
                        var tidList = rt.World.EntityManager.FindByTid(tid);
                        for (var node = tidList.Head; node != null; node = node.Next)
                        {
                            var e = node.Value;
                            if (e.IsDisposed || !EntityMatchesTypeFilter(vm, e, filter, matchAll)) continue;
                            list.Add(rt.GetOrWrapEntity(e));
                        }
                    }
                    else
                    {
                        for (var e = rt.World.EntityManager.Head; e != null; e = e.Next)
                        {
                            if (e.IsDisposed || !EntityMatchesTypeFilter(vm, e, filter, matchAll)) continue;
                            list.Add(rt.GetOrWrapEntity(e));
                        }
                    }
                }
                res[0] = ZScriptValue.FromRef(actorIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list)));
            }, ("tid", ZScriptType.Int, ZScriptValue.Zero), ("type", ZScriptType.Null, ZScriptValue.FromString("Actor")));

        if (!levelCls.FieldsByName.ContainsKey("mapname"))
        {
            AddField(levelCls, "mapname", ZScriptType.String, ZScriptScope.Data,
                (vm, _) => ZScriptValue.FromString(GetRuntime(vm)?.World.MapInfo.MapName ?? string.Empty), readOnly: true);
        }
        if (!levelCls.FieldsByName.ContainsKey("SkyFlatNum"))
        {
            AddField(levelCls, "SkyFlatNum", ZScriptType.ForClass(texIdCls), ZScriptScope.Data,
                (vm, _) =>
                {
                    var rt = GetRuntime(vm);
                    int idx = rt != null ? rt.ResolveTextureHandle(rt.World.GameInfo.SkyFlatName) : 0;
                    return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
                }, readOnly: true);
        }
    }

    private static void RegisterExtendedUiAndUtilityBindings(
        ZScriptCompiledProgram program,
        ZScriptClass fontCls, ZScriptClass hudFontCls, ZScriptClass brokenLinesCls,
        ZScriptClass dynValInterpCls, ZScriptClass bindingsCls, ZScriptClass shaderCls, ZScriptClass ppShaderCls,
        ZScriptClass netCmdCls, ZScriptClass handlerCls, ZScriptClass screenCls, ZScriptClass statusBarCls,
        ZScriptClass statusScreenCls, ZScriptClass playerInfoCls, ZScriptClass texIdCls)
    {
        // DynamicValueInterpolator
        AddMethod(dynValInterpCls, "Create", ZScriptType.ForClass(dynValInterpCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int start = args.Length > 0 ? args[0].AsInt() : 0;
                double factor = args.Length > 1 ? args[1].AsDouble() : 0.25;
                int min = args.Length > 2 ? args[2].AsInt() : 1;
                int max = args.Length > 3 ? args[3].AsInt() : 8;
                var state = new DynamicValueInterpolatorState(start, factor, min, max);
                res[0] = ZScriptValue.FromRef(dynValInterpCls.CreateInstance(vm.Thinkers.AllocateObjectId(), state));
            }, ("startval", ZScriptType.Int, ZScriptValue.Zero), ("changefactor", ZScriptType.Double, ZScriptValue.FromFloat(0.25)),
               ("minchange", ZScriptType.Int, ZScriptValue.FromInt(1)), ("maxchange", ZScriptType.Int, ZScriptValue.FromInt(8)));

        AddMethod(dynValInterpCls, "Reset", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is DynamicValueInterpolatorState s && args.Length > 0)
                    s.Reset(args[0].AsInt());
            }, ("value", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(dynValInterpCls, "Update", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is DynamicValueInterpolatorState s && args.Length > 0)
                    s.Update(args[0].AsInt());
            }, ("destvalue", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(dynValInterpCls, "GetValue", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(self?.NativeHost is DynamicValueInterpolatorState s ? s.Value : 0);
            });

        // Font.GetFont & Font.BreakLines & BrokenLines & HUDFont
        AddMethod(fontCls, "GetFont", ZScriptType.ForClass(fontCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : Constants.Fonts.Small;
                if (string.IsNullOrEmpty(name)) name = Constants.Fonts.Small;
                res[0] = ZScriptValue.FromRef(fontCls.CreateInstance(0, name));
            }, ("fontname", ZScriptType.Null, null));

        AddMethod(fontCls, "BreakLines", ZScriptType.ForClass(brokenLinesCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                string text = args.Length > 0 ? args[0].AsString() : string.Empty;
                int maxWidth = args.Length > 1 ? Math.Max(16, args[1].AsInt()) : 320;
                string fontName = self?.NativeHost as string ?? Constants.Fonts.Small;
                int approxCharsPerLine = Math.Max(8, maxWidth / 8);
                var lines = new List<string>();
                foreach (string rawLine in text.Split('\n'))
                {
                    if (rawLine.Length <= approxCharsPerLine)
                    {
                        lines.Add(rawLine);
                        continue;
                    }
                    int start = 0;
                    while (start < rawLine.Length)
                    {
                        int len = Math.Min(approxCharsPerLine, rawLine.Length - start);
                        lines.Add(rawLine.Substring(start, len));
                        start += len;
                    }
                }
                res[0] = ZScriptValue.FromRef(brokenLinesCls.CreateInstance(0, new BrokenLinesState(lines, fontName)));
            }, ("text", ZScriptType.String, ZScriptValue.FromString(string.Empty)), ("maxlen", ZScriptType.Int, ZScriptValue.FromInt(320)));

        AddMethod(brokenLinesCls, "Count", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(self?.NativeHost is BrokenLinesState b ? b.Lines.Count : 0);
            });
        AddMethod(brokenLinesCls, "StringAt", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                int idx = args.Length > 0 ? args[0].AsInt() : 0;
                res[0] = ZScriptValue.FromString(self?.NativeHost is BrokenLinesState b && idx >= 0 && idx < b.Lines.Count ? b.Lines[idx] : string.Empty);
            }, ("line", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(brokenLinesCls, "StringWidth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                int idx = args.Length > 0 ? args[0].AsInt() : 0;
                int w = self?.NativeHost is BrokenLinesState b && idx >= 0 && idx < b.Lines.Count ? b.Lines[idx].Length * 8 : 0;
                res[0] = ZScriptValue.FromInt(w);
            }, ("line", ZScriptType.Int, ZScriptValue.Zero));

        AddField(hudFontCls, "mFont", ZScriptType.ForClass(fontCls), ZScriptScope.Ui,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost as ZScriptObject),
            (_, self, val) => { if (self != null) self.NativeHost = val.RefVal; });

        AddMethod(hudFontCls, "Create", ZScriptType.ForClass(hudFontCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                ZScriptObject? fontObj = null;
                if (args.Length > 0)
                {
                    if (args[0].RefVal is ZScriptObject existingFont)
                    {
                        fontObj = existingFont;
                    }
                    else if (args[0].Kind is ZScriptRegKind.String or ZScriptRegKind.Int)
                    {
                        string fontName = ReadStringOrName(vm, args[0]);
                        if (!string.IsNullOrEmpty(fontName))
                            fontObj = fontCls.CreateInstance(0, fontName);
                    }
                }
                fontObj ??= GetRuntime(vm)?.SmallFontObject;
                res[0] = ZScriptValue.FromRef(hudFontCls.CreateInstance(0, fontObj));
            }, ("font", ZScriptType.Null, null), ("spacing", ZScriptType.Int, ZScriptValue.Zero),
               ("monospacing", ZScriptType.Int, ZScriptValue.Zero), ("shadowx", ZScriptType.Int, ZScriptValue.Zero), ("shadowy", ZScriptType.Int, ZScriptValue.Zero));

        // Screen.GetAspectRatio
        AddMethod(screenCls, "GetAspectRatio", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                int w = GetScreenWidth(vm);
                int h = Math.Max(1, GetScreenHeight(vm));
                res[0] = ZScriptValue.FromFloat((double)w / h);
            });

        // BaseStatusBar.GetHUDScale & MugShot helper
        AddMethod(statusBarCls, "GetHUDScale", ZScriptType.Vector2, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                double baseH = rt != null && rt.StatusBarHudHeight > 0 ? rt.StatusBarHudHeight : 200.0;
                double s = Math.Max(0.25, GetScreenHeight(vm) / baseH);
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(s, s));
            });

        var mugShotCls = EnsureClass(program, "MugShot", null, ZScriptScope.Ui, isStruct: true);
        mugShotCls.Constants["STANDARD"] = ZScriptValue.FromInt(0);
        mugShotCls.Constants["XDEATHFACE"] = ZScriptValue.FromInt(1);
        mugShotCls.Constants["ANIMATEDGODMODE"] = ZScriptValue.FromInt(2);
        mugShotCls.Constants["DISABLEGRIN"] = ZScriptValue.FromInt(4);
        mugShotCls.Constants["DISABLEOUCH"] = ZScriptValue.FromInt(8);
        mugShotCls.Constants["DISABLEPAIN"] = ZScriptValue.FromInt(16);
        mugShotCls.Constants["DISABLERAMPAGE"] = ZScriptValue.FromInt(32);
        mugShotCls.Constants["CUSTOM"] = ZScriptValue.FromInt(64);
        AddMethod(statusBarCls, "GetMugShot", ZScriptType.ForClass(texIdCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int accuracy = args.Length > 0 ? Math.Clamp(args[0].AsInt(), 1, 9) : 5;
                string face = args.Length > 2 ? args[2].AsString() : "STF";
                if (string.IsNullOrEmpty(face)) face = "STF";
                int idx = 0;
                if (rt != null)
                {
                    var p = rt.World.Player;
                    if (p != null && p.Health <= 0)
                    {
                        idx = rt.ResolveTextureHandle(face + "DEAD0");
                    }
                    else if (p != null && (p.IsInvulnerable || p.Flags.Invulnerable()))
                    {
                        idx = rt.ResolveTextureHandle(face + "GOD0");
                    }
                    if (idx <= 0)
                    {
                        int hp = p?.Health ?? 100;
                        int maxHp = Math.Max(1, p?.Definition.Properties.Health ?? 100);
                        int dmgLevel = hp >= maxHp ? 0 : Math.Clamp((int)((1.0 - Math.Clamp(hp / (double)maxHp, 0.0, 1.0)) * accuracy), 0, accuracy - 1);
                        int lookDir = (int)((rt.World.Gametick / 35) % 3); // 0=left, 1=straight, 2=right
                        idx = rt.ResolveTextureHandle($"{face}ST{dmgLevel}{lookDir}");
                        if (idx <= 0) idx = rt.ResolveTextureHandle($"{face}ST{dmgLevel}1");
                        if (idx <= 0) idx = rt.ResolveTextureHandle($"{face}ST01");
                        if (idx <= 0) idx = rt.ResolveTextureHandle("STFST01");
                    }
                }
                res[0] = ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, ("accuracy", ZScriptType.Int, ZScriptValue.FromInt(5)), ("stateflags", ZScriptType.Int, ZScriptValue.Zero),
               ("default_face", ZScriptType.String, ZScriptValue.FromString("STF")));

        // Bindings helper (backed by live Helion Config.Keys with GZDoom command translation for Gearbox & PB)
        AddMethod(bindingsCls, "GetAllKeysForCommand", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 2 || args[0].RefVal is not ZScriptArray arr) return;
                string cmd = args[1].AsString();
                arr.Clear();
                foreach (var key in FindKeysForZDoomCommand(rt, cmd))
                    arr.Push(ZScriptValue.FromInt((int)key));
            }, ("keys", ZScriptType.ForArray(ZScriptType.Int), null), ("cmd", ZScriptType.String, ZScriptValue.FromString(string.Empty)));
        AddMethod(bindingsCls, "NameAllKeys", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length == 0 || args[0].RefVal is not ZScriptArray arr || arr.Size == 0)
                {
                    res[0] = ZScriptValue.FromString(string.Empty);
                    return;
                }
                var names = new List<string>(arr.Size);
                for (int i = 0; i < arr.Size; i++)
                {
                    var key = (Helion.Window.Input.Key)arr.Get(i).AsInt();
                    names.Add(FormatKeyDisplayName(key));
                }
                res[0] = ZScriptValue.FromString(string.Join(", ", names));
            }, ("keys", ZScriptType.ForArray(ZScriptType.Int), null), ("colored", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMultiReturnMethod(bindingsCls, "GetKeysForCommand", [ZScriptType.Int, ZScriptType.Int], ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 2;
                var rt = GetRuntime(vm);
                string cmd = args.Length > 0 ? args[0].AsString() : string.Empty;
                var keys = rt != null ? FindKeysForZDoomCommand(rt, cmd) : [];
                res[0] = keys.Count > 0 ? ZScriptValue.FromInt((int)keys[0]) : ZScriptValue.Zero;
                res[1] = keys.Count > 1 ? ZScriptValue.FromInt((int)keys[1]) : ZScriptValue.Zero;
            }, ("cmd", ZScriptType.String, ZScriptValue.FromString(string.Empty)));

        // EventHandler.SendInterfaceEvent & SendNetworkBuffer
        AddMethod(handlerCls, "SendInterfaceEvent", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 2) return;
                int plr = args[0].AsInt();
                string name = ReadStringOrName(vm, args[1]);
                int a1 = args.Length > 2 ? args[2].AsInt() : 0;
                int a2 = args.Length > 3 ? args[3].AsInt() : 0;
                int a3 = args.Length > 4 ? args[4].AsInt() : 0;
                rt.Events.OnInterfaceEvent(plr, name, a1, a2, a3);
            }, ("playerNum", ZScriptType.Int, ZScriptValue.Zero), ("name", ZScriptType.String, null),
               ("arg1", ZScriptType.Int, ZScriptValue.Zero), ("arg2", ZScriptType.Int, ZScriptValue.Zero), ("arg3", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(handlerCls, "SendNetworkBuffer", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string cmd = ReadStringOrName(vm, args[0]);
                List<ZScriptValue> payload;
                if (args.Length == 2 && args[1].RefVal is ZScriptObject bufObj && bufObj.NativeHost is List<ZScriptValue> bufItems)
                {
                    payload = [.. bufItems];
                }
                else
                {
                    payload = new List<ZScriptValue>(Math.Max(0, args.Length - 1));
                    for (int i = 1; i < args.Length; i++)
                        payload.Add(args[i]);
                }
                rt.Events.OnNetworkCommand(rt.World.Player?.PlayerNumber ?? 0, cmd, payload);
            }, ("command", ZScriptType.Null, null));

        // NetworkCommand reader
        AddField(netCmdCls, "Command", ZScriptType.Name, ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromInt(vm.Program.Names.Intern(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.Command : string.Empty)), readOnly: true);
        AddField(netCmdCls, "Player", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.Player : 0), readOnly: true);
        AddMethod(netCmdCls, "ReadString", ZScriptType.String, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromString(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.ReadNext().AsString() : string.Empty); });
        AddMethod(netCmdCls, "ReadInt", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.ReadNext().AsInt() : 0); });
        AddMethod(netCmdCls, "ReadFloat", ZScriptType.Double, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(self?.NativeHost is ZScriptNetworkCommandBuffer b ? b.ReadNext().AsDouble() : 0.0); });
        AddMethod(netCmdCls, "ReadBool", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(self?.NativeHost is ZScriptNetworkCommandBuffer b && b.ReadNext().AsBool()); });
        AddMethod(netCmdCls, "ReadName", ZScriptType.Name, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(self?.NativeHost is ZScriptNetworkCommandBuffer b ? ReadStringOrName(vm, b.ReadNext()) : string.Empty)); });
        AddMethod(netCmdCls, "EndOfStream", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(self?.NativeHost is not ZScriptNetworkCommandBuffer b || b.EndOfStream); });

        // Shader & PPShader runtime bindings (GLDEFS HardwareShader PostProcess)
        static bool IsLocalPlayerInfo(ZScriptVm vm, ZScriptValue playerVal)
        {
            if (playerVal.RefVal is not ZScriptObject pObj || pObj.NativeHost is not Player p)
                return true;
            var players = GetRuntime(vm)?.World.EntityManager.Players;
            if (players == null || players.Count == 0)
                return true;
            return ReferenceEquals(p, players[0]) || p.PlayerNumber == 0;
        }

        AddMethod(shaderCls, "SetEnabled", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3 && IsLocalPlayerInfo(vm, args[0]))
                    GetRuntime(vm)?.PostProcessShaders.SetEnabled(ReadStringOrName(vm, args[1]), args[2].AsBool());
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("enable", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMethod(shaderCls, "SetUniform1f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 4 && IsLocalPlayerInfo(vm, args[0]))
                    GetRuntime(vm)?.PostProcessShaders.SetUniform1f(ReadStringOrName(vm, args[1]), ReadStringOrName(vm, args[2]), (float)args[3].AsDouble());
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));
        AddMethod(shaderCls, "SetUniform2f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 4 && IsLocalPlayerInfo(vm, args[0]) && args[3].RefVal is ZScriptVec2 v2)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform2f(ReadStringOrName(vm, args[1]), ReadStringOrName(vm, args[2]), (float)v2.X, (float)v2.Y);
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Vector2, null));
        AddMethod(shaderCls, "SetUniform3f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 4 && IsLocalPlayerInfo(vm, args[0]) && args[3].RefVal is ZScriptVec3 v3)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform3f(ReadStringOrName(vm, args[1]), ReadStringOrName(vm, args[2]), (float)v3.X, (float)v3.Y, (float)v3.Z);
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Vector3, null));
        AddMethod(shaderCls, "SetUniform1i", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 4 && IsLocalPlayerInfo(vm, args[0]))
                    GetRuntime(vm)?.PostProcessShaders.SetUniform1i(ReadStringOrName(vm, args[1]), ReadStringOrName(vm, args[2]), args[3].AsInt());
            },
            ("player", ZScriptType.ForClass(playerInfoCls), null), ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(ppShaderCls, "SetEnabled", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 2)
                    GetRuntime(vm)?.PostProcessShaders.SetEnabled(ReadStringOrName(vm, args[0]), args[1].AsBool());
            },
            ("shaderName", ZScriptType.String, null), ("enable", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMethod(ppShaderCls, "SetUniform1f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform1f(ReadStringOrName(vm, args[0]), ReadStringOrName(vm, args[1]), (float)args[2].AsDouble());
            },
            ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));
        AddMethod(ppShaderCls, "SetUniform2f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3 && args[2].RefVal is ZScriptVec2 v2)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform2f(ReadStringOrName(vm, args[0]), ReadStringOrName(vm, args[1]), (float)v2.X, (float)v2.Y);
            },
            ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Vector2, null));
        AddMethod(ppShaderCls, "SetUniform3f", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3 && args[2].RefVal is ZScriptVec3 v3)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform3f(ReadStringOrName(vm, args[0]), ReadStringOrName(vm, args[1]), (float)v3.X, (float)v3.Y, (float)v3.Z);
            },
            ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Vector3, null));
        AddMethod(ppShaderCls, "SetUniform1i", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length >= 3)
                    GetRuntime(vm)?.PostProcessShaders.SetUniform1i(ReadStringOrName(vm, args[0]), ReadStringOrName(vm, args[1]), args[2].AsInt());
            },
            ("shaderName", ZScriptType.String, null), ("uniformName", ZScriptType.String, null), ("value", ZScriptType.Int, ZScriptValue.Zero));

        // SystemTime utility + Object.MsTimeF()
        AddMethod(program.FindClass("Object")!, "MsTimeF", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency); });

        var sysTimeCls = EnsureClass(program, "SystemTime", null, ZScriptScope.Data, isStruct: true);
        AddMethod(sysTimeCls, "Now", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()); });
        AddMethod(sysTimeCls, "Format", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromString(DateTime.Now.ToString("HH:mm:ss")); },
            ("fmt", ZScriptType.String, ZScriptValue.FromString("%H:%M:%S")), ("time", ZScriptType.Int, ZScriptValue.Zero));

        // StatusScreen / DoomStatusScreen / wbstartstruct / wbplayerstruct
        var wbPlayerCls = EnsureClass(program, "wbplayerstruct", null, ZScriptScope.Ui, isStruct: true);
        AddScriptStructField(wbPlayerCls, "in", ZScriptType.Bool);
        AddScriptStructField(wbPlayerCls, "skills", ZScriptType.Int);
        AddScriptStructField(wbPlayerCls, "sitems", ZScriptType.Int);
        AddScriptStructField(wbPlayerCls, "ssecret", ZScriptType.Int);
        AddScriptStructField(wbPlayerCls, "stime", ZScriptType.Int);
        AddScriptStructField(wbPlayerCls, "fragcount", ZScriptType.Int);

        var wbStartCls = EnsureClass(program, "wbstartstruct", null, ZScriptScope.Ui, isStruct: true);
        AddScriptStructField(wbStartCls, "epsd", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "pnum", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "maxkills", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "maxitems", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "maxsecret", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "maxfrags", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "partime", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "totaltime", ZScriptType.Int);
        AddScriptStructField(wbStartCls, "LName0", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(wbStartCls, "LName1", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(wbStartCls, "last", ZScriptType.String);
        AddScriptStructField(wbStartCls, "next", ZScriptType.String);
        AddScriptStructField(wbStartCls, "plyr", ZScriptType.ForArray(ZScriptType.ForClass(wbPlayerCls)));

        AddScriptStructField(statusScreenCls, "bcnt", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "sp_state", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "me", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "cnt_kills", ZScriptType.ForArray(ZScriptType.Int));
        AddScriptStructField(statusScreenCls, "cnt_items", ZScriptType.ForArray(ZScriptType.Int));
        AddScriptStructField(statusScreenCls, "cnt_secret", ZScriptType.ForArray(ZScriptType.Int));
        AddScriptStructField(statusScreenCls, "cnt_time", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "cnt_par", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "cnt_total_time", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "wbs", ZScriptType.ForClass(wbStartCls));
        AddScriptStructField(statusScreenCls, "Plrs", ZScriptType.ForArray(ZScriptType.ForClass(wbPlayerCls)));

        AddMethod(statusScreenCls, "Start", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;

                if (args.Length > 0 && args[0].RefVal is ZScriptObject wbsObj)
                {
                    SetStructField(self, "wbs", ZScriptValue.FromRef(wbsObj));
                    if (wbsObj.Class.FindField("plyr") is { } plyrField && wbsObj.GetScriptField(plyrField).RefVal is ZScriptArray plyrArr)
                        SetStructField(self, "Plrs", ZScriptValue.FromRef(plyrArr));
                    if (wbsObj.Class.FindField("pnum") is { } pnumField)
                        SetStructField(self, "me", wbsObj.GetScriptField(pnumField));
                }

                SetStructField(self, "bcnt", ZScriptValue.Zero);
                SetStructField(self, "sp_state", ZScriptValue.FromInt(1));
                SetStructField(self, "CurState", ZScriptValue.Zero); // StatCount
                SetStructField(self, "cnt_pause", ZScriptValue.FromInt(35));
                SetStructField(self, "acceleratestage", ZScriptValue.Zero);
                SetStructField(self, "cnt_time", ZScriptValue.Zero);
                SetStructField(self, "cnt_par", ZScriptValue.Zero);
                SetStructField(self, "cnt_total_time", ZScriptValue.Zero);
                SetStructField(self, "scaleFactorX", ZScriptValue.FromFloat(1.0));
                SetStructField(self, "scaleFactorY", ZScriptValue.FromFloat(1.0));
                SetStructField(self, "wrapwidth", ZScriptValue.FromInt(320));

                var killsArr = new ZScriptArray(ZScriptType.Int);
                killsArr.Resize(8);
                SetStructField(self, "cnt_kills", ZScriptValue.FromRef(killsArr));

                var itemsArr = new ZScriptArray(ZScriptType.Int);
                itemsArr.Resize(8);
                SetStructField(self, "cnt_items", ZScriptValue.FromRef(itemsArr));

                var secretsArr = new ZScriptArray(ZScriptType.Int);
                secretsArr.Resize(8);
                SetStructField(self, "cnt_secret", ZScriptValue.FromRef(secretsArr));
            }, ("wbstartstruct", ZScriptType.ForClass(wbStartCls), null));

        AddMethod(statusScreenCls, "Ticker", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(statusScreenCls, "Drawer", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;

                int curState = self.Class.FindField("CurState") is { } f ? self.GetScriptField(f).AsInt() : 0;
                string methodName = curState == 0 ? "drawStats" : "drawEL";
                var method = self.Class.FindMethod(methodName);
                if (method != null && method.NativeImpl == null)
                    vm.InvokeMethod(method, self, ReadOnlySpan<ZScriptValue>.Empty);
            });
        AddMethod(statusScreenCls, "OnEvent", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(statusScreenCls, "updateStats", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(statusScreenCls, "drawStats", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(statusScreenCls, "DrawName", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, args, res, out rc) => { rc = 1; res[0] = args.Length > 0 ? args[0] : ZScriptValue.Zero; });
        AddMethod(statusScreenCls, "DrawLF", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(statusScreenCls, "DrawEL", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, NoOpNative);
    }

    private static void ParseZScriptColor(ZScriptValue val, out byte r, out byte g, out byte b)
    {
        if (val.Kind == ZScriptRegKind.String)
        {
            uint argb = ZScriptColor.Parse(val.AsString());
            r = (byte)((argb >> 16) & 0xFF);
            g = (byte)((argb >> 8) & 0xFF);
            b = (byte)(argb & 0xFF);
            return;
        }
        int c = val.AsInt();
        r = (byte)((c >> 16) & 0xFF);
        g = (byte)((c >> 8) & 0xFF);
        b = (byte)(c & 0xFF);
    }

    private static string? MapZDoomCommandToHelion(string zdoomCmd)
    {
        return zdoomCmd.Trim().ToLowerInvariant() switch
        {
            "+attack" => Constants.Input.Attack,
            "+altattack" => Constants.Input.AltAttack,
            "+use" => Constants.Input.Use,
            "+jump" => Constants.Input.Jump,
            "+crouch" => Constants.Input.Crouch,
            "+forward" => Constants.Input.Forward,
            "+back" => Constants.Input.Backward,
            "+moveleft" => Constants.Input.Left,
            "+moveright" => Constants.Input.Right,
            "+left" => Constants.Input.TurnLeft,
            "+right" => Constants.Input.TurnRight,
            "+speed" => Constants.Input.Run,
            "+strafe" => Constants.Input.Strafe,
            "weapnext" => Constants.Input.NextWeapon,
            "weapprev" => Constants.Input.PreviousWeapon,
            "slot 0" => Constants.Input.WeaponSlot0,
            "slot 1" => Constants.Input.WeaponSlot1,
            "slot 2" => Constants.Input.WeaponSlot2,
            "slot 3" => Constants.Input.WeaponSlot3,
            "slot 4" => Constants.Input.WeaponSlot4,
            "slot 5" => Constants.Input.WeaponSlot5,
            "slot 6" => Constants.Input.WeaponSlot6,
            "slot 7" => Constants.Input.WeaponSlot7,
            "slot 8" => Constants.Input.WeaponSlot8,
            "slot 9" => Constants.Input.WeaponSlot9,
            "togglemap" => Constants.Input.Automap,
            _ => null
        };
    }

    private static string MapHelionCommandToZDoom(string helionCmd)
    {
        if (string.IsNullOrEmpty(helionCmd))
            return string.Empty;
        return helionCmd switch
        {
            Constants.Input.Attack => "+attack",
            Constants.Input.AltAttack => "+altattack",
            Constants.Input.Use => "+use",
            Constants.Input.Jump => "+jump",
            Constants.Input.Crouch => "+crouch",
            Constants.Input.Forward => "+forward",
            Constants.Input.Backward => "+back",
            Constants.Input.Left => "+moveleft",
            Constants.Input.Right => "+moveright",
            Constants.Input.TurnLeft => "+left",
            Constants.Input.TurnRight => "+right",
            Constants.Input.Run => "+speed",
            Constants.Input.Strafe => "+strafe",
            Constants.Input.NextWeapon => "weapnext",
            Constants.Input.PreviousWeapon => "weapprev",
            Constants.Input.WeaponSlot0 => "slot 0",
            Constants.Input.WeaponSlot1 => "slot 1",
            Constants.Input.WeaponSlot2 => "slot 2",
            Constants.Input.WeaponSlot3 => "slot 3",
            Constants.Input.WeaponSlot4 => "slot 4",
            Constants.Input.WeaponSlot5 => "slot 5",
            Constants.Input.WeaponSlot6 => "slot 6",
            Constants.Input.WeaponSlot7 => "slot 7",
            Constants.Input.WeaponSlot8 => "slot 8",
            Constants.Input.WeaponSlot9 => "slot 9",
            Constants.Input.Automap => "togglemap",
            _ => helionCmd
        };
    }

    private static List<Helion.Window.Input.Key> FindKeysForZDoomCommand(ZScriptWorldRuntime rt, string zdoomCmd)
    {
        var results = new List<Helion.Window.Input.Key>();
        if (string.IsNullOrWhiteSpace(zdoomCmd))
            return results;

        string target = zdoomCmd.Trim();
        string? mappedHelion = MapZDoomCommandToHelion(target);
        var mappings = rt.World.Config.Keys.GetEffectiveKeyMapping();
        var keyConf = rt.World.ArchiveCollection.Definitions.KeyConf;

        for (int i = 0; i < mappings.Count; i++)
        {
            var item = mappings[i];
            if (item.Key == Helion.Window.Input.Key.Unknown)
                continue;

            bool match = item.Command.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                (mappedHelion != null && item.Command.Equals(mappedHelion, StringComparison.OrdinalIgnoreCase));

            if (!match && keyConf.Aliases.TryGetValue(item.Command.Trim(), out string? expansion) &&
                expansion.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                match = true;
            }

            if (match && !results.Contains(item.Key))
                results.Add(item.Key);
        }

        return results;
    }

    private static string FormatKeyDisplayName(Helion.Window.Input.Key key) => key switch
    {
        Helion.Window.Input.Key.Zero => "0",
        Helion.Window.Input.Key.One => "1",
        Helion.Window.Input.Key.Two => "2",
        Helion.Window.Input.Key.Three => "3",
        Helion.Window.Input.Key.Four => "4",
        Helion.Window.Input.Key.Five => "5",
        Helion.Window.Input.Key.Six => "6",
        Helion.Window.Input.Key.Seven => "7",
        Helion.Window.Input.Key.Eight => "8",
        Helion.Window.Input.Key.Nine => "9",
        Helion.Window.Input.Key.MouseLeft => "Mouse1",
        Helion.Window.Input.Key.MouseRight => "Mouse2",
        Helion.Window.Input.Key.MouseMiddle => "Mouse3",
        Helion.Window.Input.Key.MouseWheelUp => "MWheelUp",
        Helion.Window.Input.Key.MouseWheelDown => "MWheelDown",
        Helion.Window.Input.Key.AltLeft => "Alt",
        Helion.Window.Input.Key.AltRight => "RAlt",
        Helion.Window.Input.Key.ShiftLeft => "Shift",
        Helion.Window.Input.Key.ShiftRight => "RShift",
        Helion.Window.Input.Key.ControlLeft => "Ctrl",
        Helion.Window.Input.Key.ControlRight => "RCtrl",
        _ => key.ToString()
    };
}
