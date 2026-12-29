using System;
using System.Collections.Generic;
using System.Text.Json;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Maps.Specials;
using Helion.Maps.Specials.ZDoom;
using Helion.Resources;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.IWad;
using Helion.Util;
using Helion.Util.Loggers;
using Helion.World;
using Helion.World.Blockmap;
using Helion.World.Entities;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Sectors;
using Helion.World.Geometry.Sides;
using Helion.World.Geometry.Walls;
using Helion.World.Physics;
using Helion.World.Physics.Blockmap;
using Helion.ZScript.Compiler.Ast;
using Helion.ZScript.Runtime;
using NLog;

namespace Helion.ZScript.Bindings;

public static partial class ZScriptNativeRegistry
{
    private static void RegisterConstants(ZScriptCompiledProgram program)
    {
        var g = program.GlobalConstants;
        RegisterStatNumConstants(g);

        // RenderFlags
        g["RF_XFLIP"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.XFlip);
        g["RF_YFLIP"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.YFlip);
        g["RF_FORCEXYBILLBOARD"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.ForceXyBillboard);
        g["RF_FORCEYBILLBOARD"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.ForceYBillboard);
        g["RF_FLATSPRITE"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.FlatSprite);
        g["RF_WALLSPRITE"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.WallSprite);
        g["RF_ROLLSPRITE"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.RollSprite);
        g["RF_ROLLCENTER"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.RollCenter);
        g["RF_INTERPOLATEANGLES"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.InterpolateAngles);
        g["RF_INVISIBLE"] = ZScriptValue.FromInt((int)ZScriptRenderFlags.Invisible);

        // RenderStyle
        g["STYLE_None"] = ZScriptValue.FromInt((int)RenderStyle.None);
        g["STYLE_Normal"] = ZScriptValue.FromInt((int)RenderStyle.Normal);
        g["STYLE_Fuzzy"] = ZScriptValue.FromInt((int)RenderStyle.Fuzzy);
        g["STYLE_SoulTrans"] = ZScriptValue.FromInt((int)RenderStyle.Translucent);
        g["STYLE_OptFuzzy"] = ZScriptValue.FromInt((int)RenderStyle.Fuzzy);
        g["STYLE_Stencil"] = ZScriptValue.FromInt((int)RenderStyle.Stencil);
        g["STYLE_Translucent"] = ZScriptValue.FromInt((int)RenderStyle.Translucent);
        g["STYLE_Add"] = ZScriptValue.FromInt((int)RenderStyle.Add);
        g["STYLE_Shaded"] = ZScriptValue.FromInt((int)RenderStyle.Shaded);
        g["STYLE_TranslucentStencil"] = ZScriptValue.FromInt((int)RenderStyle.Stencil);
        g["STYLE_Shadow"] = ZScriptValue.FromInt((int)RenderStyle.Fuzzy);
        g["STYLE_Subtract"] = ZScriptValue.FromInt((int)RenderStyle.Subtract);
        g["STYLE_AddStencil"] = ZScriptValue.FromInt((int)RenderStyle.AddStencil);
        g["STYLE_AddShaded"] = ZScriptValue.FromInt((int)RenderStyle.AddShaded);
        g["STYLE_ColorAdd"] = ZScriptValue.FromInt((int)RenderStyle.ColorAdd);

        // Game types
        g["GAME_Doom"] = ZScriptValue.FromInt(1);
        g["GAME_Heretic"] = ZScriptValue.FromInt(2);
        g["GAME_Hexen"] = ZScriptValue.FromInt(4);
        g["GAME_Raven"] = ZScriptValue.FromInt(6);
        g["GAME_Strife"] = ZScriptValue.FromInt(8);
        g["GAME_Chex"] = ZScriptValue.FromInt(16);
        g["GAME_Any"] = ZScriptValue.FromInt(-1);

        // Sound channels
        g["CHAN_AUTO"] = ZScriptValue.FromInt(0);
        g["CHAN_WEAPON"] = ZScriptValue.FromInt(1);
        g["CHAN_VOICE"] = ZScriptValue.FromInt(2);
        g["CHAN_ITEM"] = ZScriptValue.FromInt(3);
        g["CHAN_BODY"] = ZScriptValue.FromInt(4);
        g["CHAN_5"] = ZScriptValue.FromInt(5);
        g["CHAN_6"] = ZScriptValue.FromInt(6);
        g["CHAN_7"] = ZScriptValue.FromInt(7);
        g["CHAN_UI"] = ZScriptValue.FromInt(8);
        g["CHAN_LOOP"] = ZScriptValue.FromInt(4096);
        g["CHAN_OVERLAP"] = ZScriptValue.FromInt(8192);
        g["CHAN_NOSTOP"] = ZScriptValue.FromInt(16384);
        g["CHANF_LOOP"] = ZScriptValue.FromInt(256);
        g["CHANF_OVERLAP"] = ZScriptValue.FromInt(512);
        g["CHANF_LOCAL"] = ZScriptValue.FromInt(1024);
        g["CHANF_UI"] = ZScriptValue.FromInt(2048);
        g["CHANF_NOSTOP"] = ZScriptValue.FromInt(16384);
        g["CHANF_LOOPING"] = ZScriptValue.FromInt(256 | 16384);

        // Spawn / Replacement / SetAngle-Pitch / Particle flags
        g["NO_REPLACE"] = ZScriptValue.FromInt(0);
        g["ALLOW_REPLACE"] = ZScriptValue.FromInt(1);
        g["SPF_FORCECLAMP"] = ZScriptValue.FromInt(1);
        g["SPF_INTERPOLATE"] = ZScriptValue.FromInt(2);
        g["SPF_SCALEDNOLERP"] = ZScriptValue.FromInt(4);
        g["SPF_FULLBRIGHT"] = ZScriptValue.FromInt(1);
        g["SPF_RELPOS"] = ZScriptValue.FromInt(2);
        g["SPF_RELVEL"] = ZScriptValue.FromInt(4);
        g["SPF_RELACCEL"] = ZScriptValue.FromInt(8);
        g["SPF_RELANG"] = ZScriptValue.FromInt(16);
        g["SPF_NOTIMEFREEZE"] = ZScriptValue.FromInt(32);

        // SpawnItemEx flags (SXF_*)
        g["SXF_TRANSFERTRANSLATION"] = ZScriptValue.FromInt(1);
        g["SXF_ABSOLUTEPOSITION"] = ZScriptValue.FromInt(2);
        g["SXF_ABSOLUTEANGLE"] = ZScriptValue.FromInt(4);
        g["SXF_ABSOLUTEVELOCITY"] = ZScriptValue.FromInt(8);
        g["SXF_SETMASTER"] = ZScriptValue.FromInt(16);
        g["SXF_NOCHECKPOSITION"] = ZScriptValue.FromInt(32);
        g["SXF_TELEFRAG"] = ZScriptValue.FromInt(64);
        g["SXF_CLIENTSIDE"] = ZScriptValue.FromInt(128);
        g["SXF_TRANSFERAMBUSHFLAG"] = ZScriptValue.FromInt(256);
        g["SXF_TRANSFERPITCH"] = ZScriptValue.FromInt(512);
        g["SXF_TRANSFERPOINTERS"] = ZScriptValue.FromInt(1024);
        g["SXF_USEBLOODCOLOR"] = ZScriptValue.FromInt(2048);
        g["SXF_CLEARCALLERTID"] = ZScriptValue.FromInt(4096);
        g["SXF_MULTIPLYSPEED"] = ZScriptValue.FromInt(8192);
        g["SXF_TRANSFERSCALE"] = ZScriptValue.FromInt(16384);
        g["SXF_TRANSFERSPECIAL"] = ZScriptValue.FromInt(32768);
        g["SXF_CLEARCALLERSPECIAL"] = ZScriptValue.FromInt(65536);
        g["SXF_TRANSFERSTENCILCOL"] = ZScriptValue.FromInt(131072);
        g["SXF_TRANSFERALPHA"] = ZScriptValue.FromInt(262144);
        g["SXF_TRANSFERRENDERSTYLE"] = ZScriptValue.FromInt(524288);
        g["SXF_SETTARGET"] = ZScriptValue.FromInt(1048576);
        g["SXF_SETTRACER"] = ZScriptValue.FromInt(2097152);
        g["SXF_NOPOINTERS"] = ZScriptValue.FromInt(4194304);
        g["SXF_ORIGINATOR"] = ZScriptValue.FromInt(8388608);
        g["SXF_ISTARGET"] = ZScriptValue.FromInt(16777216);
        g["SXF_ISMASTER"] = ZScriptValue.FromInt(1 << 25);
        g["SXF_ISTRACER"] = ZScriptValue.FromInt(67108864);

        // Explosion flags (XF_*)
        g["XF_HURTSOURCE"] = ZScriptValue.FromInt(1);
        g["XF_NOTMISSILE"] = ZScriptValue.FromInt(4);
        g["XF_EXPLICITDAMAGETYPE"] = ZScriptValue.FromInt(8);
        g["XF_NOSPLASH"] = ZScriptValue.FromInt(16);
        g["XF_THRUSTZ"] = ZScriptValue.FromInt(32);
        g["XF_THRUSTLESS"] = ZScriptValue.FromInt(64);
        g["XF_NOALLIES"] = ZScriptValue.FromInt(128);
        g["XF_CIRCULAR"] = ZScriptValue.FromInt(256);
        g["XF_CIRCULARTHRUST"] = ZScriptValue.FromInt(512);

        // Cheat flags (CF_*)
        g["CF_NOCLIP"] = ZScriptValue.FromInt(1);
        g["CF_GODMODE"] = ZScriptValue.FromInt(2);
        g["CF_NOMOMENTUM"] = ZScriptValue.FromInt(4);
        g["CF_NOTARGET"] = ZScriptValue.FromInt(8);
        g["CF_FLY"] = ZScriptValue.FromInt(16);
        g["CF_CHASECAM"] = ZScriptValue.FromInt(32);
        g["CF_FROZEN"] = ZScriptValue.FromInt(64);
        g["CF_REVERTPLEASE"] = ZScriptValue.FromInt(128);
        g["CF_STEPLEFT"] = ZScriptValue.FromInt(256);
        g["CF_FRIGHTENING"] = ZScriptValue.FromInt(512);
        g["CF_INSTANTWEAPSWITCH"] = ZScriptValue.FromInt(1024);
        g["CF_TOTALLYFROZEN"] = ZScriptValue.FromInt(2048);
        g["CF_PREDICTING"] = ZScriptValue.FromInt(4096);
        g["CF_INTERPVIEW"] = ZScriptValue.FromInt(8192);
        g["CF_EXTREMELYDEAD"] = ZScriptValue.FromInt(16384);
        g["CF_BUDDHA"] = ZScriptValue.FromInt(32768);
        g["CF_NOCLIP2"] = ZScriptValue.FromInt(65536);
        g["CF_GODMODE2"] = ZScriptValue.FromInt(131072);
        g["CF_BUDDHA2"] = ZScriptValue.FromInt(262144);
        g["CF_DOUBLEFIRINGSPEED"] = ZScriptValue.FromInt(524288);
        g["CF_INFINITEAMMO"] = ZScriptValue.FromInt(1048576);

        // Weapon, PSprite, Input, Quake, Thrust, Zoom, Bullet, Trace flags
        g["PSP_WEAPON"] = ZScriptValue.FromInt(1);
        g["PSP_FLASH"] = ZScriptValue.FromInt(1000);
        g["WEAPONTOP"] = ZScriptValue.FromInt(32);
        g["WEAPONBOTTOM"] = ZScriptValue.FromInt(128);

        g["WF_WEAPONREADY"] = ZScriptValue.FromInt(1);
        g["WF_WEAPONBOBBING"] = ZScriptValue.FromInt(2);
        g["WF_WEAPONREADYALT"] = ZScriptValue.FromInt(4);
        g["WF_WEAPONSWITCHOK"] = ZScriptValue.FromInt(8);
        g["WF_DISABLESWITCH"] = ZScriptValue.FromInt(16);
        g["WF_WEAPONRELOADOK"] = ZScriptValue.FromInt(32);
        g["WF_WEAPONZOOMOK"] = ZScriptValue.FromInt(64);
        g["WF_REFIRESWITCHOK"] = ZScriptValue.FromInt(128);
        g["WF_USER1OK"] = ZScriptValue.FromInt(256);
        g["WF_USER2OK"] = ZScriptValue.FromInt(512);
        g["WF_USER3OK"] = ZScriptValue.FromInt(1024);
        g["WF_USER4OK"] = ZScriptValue.FromInt(2048);

        g["WOF_KEEPX"] = ZScriptValue.FromInt(1);
        g["WOF_KEEPY"] = ZScriptValue.FromInt(2);
        g["WOF_ADD"] = ZScriptValue.FromInt(4);
        g["WOF_INTERPOLATE"] = ZScriptValue.FromInt(8);

        // GZDoom EInputFlags (zscript/constants.zs & zdefs.acs): INPUT_* (0..7) and MODINPUT_* (8..15)
        g["INPUT_OLDBUTTONS"] = ZScriptValue.FromInt(0);
        g["INPUT_BUTTONS"] = ZScriptValue.FromInt(1);
        g["INPUT_PITCH"] = ZScriptValue.FromInt(2);
        g["INPUT_YAW"] = ZScriptValue.FromInt(3);
        g["INPUT_ROLL"] = ZScriptValue.FromInt(4);
        g["INPUT_FORWARDMOVE"] = ZScriptValue.FromInt(5);
        g["INPUT_SIDEMOVE"] = ZScriptValue.FromInt(6);
        g["INPUT_UPMOVE"] = ZScriptValue.FromInt(7);
        g["MODINPUT_OLDBUTTONS"] = ZScriptValue.FromInt(8);
        g["MODINPUT_BUTTONS"] = ZScriptValue.FromInt(9);
        g["MODINPUT_PITCH"] = ZScriptValue.FromInt(10);
        g["MODINPUT_YAW"] = ZScriptValue.FromInt(11);
        g["MODINPUT_ROLL"] = ZScriptValue.FromInt(12);
        g["MODINPUT_FORWARDMOVE"] = ZScriptValue.FromInt(13);
        g["MODINPUT_SIDEMOVE"] = ZScriptValue.FromInt(14);
        g["MODINPUT_UPMOVE"] = ZScriptValue.FromInt(15);

        g["BT_ATTACK"] = ZScriptValue.FromInt(1);
        g["BT_USE"] = ZScriptValue.FromInt(2);
        g["BT_JUMP"] = ZScriptValue.FromInt(4);
        g["BT_CROUCH"] = ZScriptValue.FromInt(8);
        g["BT_TURN180"] = ZScriptValue.FromInt(16);
        g["BT_ALTATTACK"] = ZScriptValue.FromInt(32);
        g["BT_RELOAD"] = ZScriptValue.FromInt(64);
        g["BT_ZOOM"] = ZScriptValue.FromInt(128);
        g["BT_SPEED"] = ZScriptValue.FromInt(256);
        g["BT_STRAFE"] = ZScriptValue.FromInt(512);
        g["BT_MOVERIGHT"] = ZScriptValue.FromInt(1024);
        g["BT_MOVELEFT"] = ZScriptValue.FromInt(2048);
        g["BT_BACK"] = ZScriptValue.FromInt(4096);
        g["BT_FORWARD"] = ZScriptValue.FromInt(8192);
        g["BT_RIGHT"] = ZScriptValue.FromInt(16384);
        g["BT_LEFT"] = ZScriptValue.FromInt(32768);
        g["BT_LOOKUP"] = ZScriptValue.FromInt(65536);
        g["BT_LOOKDOWN"] = ZScriptValue.FromInt(131072);
        g["BT_MOVEUP"] = ZScriptValue.FromInt(262144);
        g["BT_MOVEDOWN"] = ZScriptValue.FromInt(524288);
        g["BT_SHOWSCORES"] = ZScriptValue.FromInt(1048576);
        g["BT_USER1"] = ZScriptValue.FromInt(0x200000);
        g["BT_USER2"] = ZScriptValue.FromInt(0x400000);
        g["BT_USER3"] = ZScriptValue.FromInt(0x800000);
        g["BT_USER4"] = ZScriptValue.FromInt(0x1000000);

        RegisterTraceConstants(g);

        // LineTrace flags (TRF_*)
        RegisterLineTraceFlagConstants(g);

        g["QF_RELATIVE"] = ZScriptValue.FromInt(1);
        g["QF_SCALEDOWN"] = ZScriptValue.FromInt(2);
        g["QF_SCALEUP"] = ZScriptValue.FromInt(4);
        g["QF_MAX"] = ZScriptValue.FromInt(8);
        g["QF_FULLINTENSITY"] = ZScriptValue.FromInt(16);
        g["QF_WAVE"] = ZScriptValue.FromInt(32);

        g["RTF_AFFECTSOURCE"] = ZScriptValue.FromInt(1);
        g["RTF_NOIMPACTDAMAGE"] = ZScriptValue.FromInt(2);
        g["RTF_NOTMISSILE"] = ZScriptValue.FromInt(4);
        g["RTF_THRUSTZ"] = ZScriptValue.FromInt(8);

        g["ZOOM_INSTANT"] = ZScriptValue.FromInt(1);
        g["ZOOM_NOSCALETURNING"] = ZScriptValue.FromInt(2);

        g["CBAF_AIMFACING"] = ZScriptValue.FromInt(1);
        g["CBAF_NORANDOM"] = ZScriptValue.FromInt(2);
        g["CBAF_EXPLICITANGLE"] = ZScriptValue.FromInt(4);
        g["CBAF_NOPITCH"] = ZScriptValue.FromInt(8);
        g["CBAF_NORANDOMPUFFZ"] = ZScriptValue.FromInt(16);
        g["CBAF_PUFFTARGET"] = ZScriptValue.FromInt(32);

        // DrawTexture / DrawText tags (DTA_*)
        g["DTA_DestWidth"] = ZScriptValue.FromInt(DtaDestWidth);
        g["DTA_DestHeight"] = ZScriptValue.FromInt(DtaDestHeight);
        g["DTA_Alpha"] = ZScriptValue.FromInt(DtaAlpha);
        g["DTA_VirtualWidth"] = ZScriptValue.FromInt(DtaVirtualWidth);
        g["DTA_VirtualHeight"] = ZScriptValue.FromInt(DtaVirtualHeight);
        g["DTA_KeepRatio"] = ZScriptValue.FromInt(DtaKeepRatio);
        g["DTA_CleanNoMove_1"] = ZScriptValue.FromInt(DtaCleanNoMove1);
        g["DTA_Clean"] = ZScriptValue.FromInt(DtaClean);
        g["DTA_CleanNoMove"] = ZScriptValue.FromInt(DtaCleanNoMove);
        g["DTA_Color"] = ZScriptValue.FromInt(DtaColor);
        g["DTA_ColorOverlay"] = ZScriptValue.FromInt(DtaColorOverlay);
        g["DTA_FillColor"] = ZScriptValue.FromInt(DtaFillColor);
        g["DTA_ScaleX"] = ZScriptValue.FromInt(DtaScaleX);
        g["DTA_ScaleY"] = ZScriptValue.FromInt(DtaScaleY);
        g["DTA_CenterOffset"] = ZScriptValue.FromInt(DtaCenterOffset);
        g["DTA_TopOffset"] = ZScriptValue.FromInt(DtaTopOffset);
        g["DTA_LeftOffset"] = ZScriptValue.FromInt(DtaLeftOffset);
        g["DTA_FlipX"] = ZScriptValue.FromInt(DtaFlipX);
        g["DTA_FlipY"] = ZScriptValue.FromInt(DtaFlipY);
        g["DTA_LegacyRenderStyle"] = ZScriptValue.FromInt(DtaLegacyRenderStyle);
        g["DTA_CenterBottomOffset"] = ZScriptValue.FromInt(DtaCenterBottomOffset);
        g["DTA_ClipLeft"] = ZScriptValue.FromInt(DtaClipLeft);
        g["DTA_ClipTop"] = ZScriptValue.FromInt(DtaClipTop);
        g["DTA_ClipRight"] = ZScriptValue.FromInt(DtaClipRight);
        g["DTA_ClipBottom"] = ZScriptValue.FromInt(DtaClipBottom);
        g["DTA_Fullscreen"] = ZScriptValue.FromInt(DtaFullscreen);
        g["DTA_TranslationIndex"] = ZScriptValue.FromInt(DtaTranslationIndex);
        g["DTA_VirtualWidthF"] = ZScriptValue.FromInt(DtaVirtualWidthF);
        g["DTA_VirtualHeightF"] = ZScriptValue.FromInt(DtaVirtualHeightF);

        // StatusBar HUD states & DI_* alignment flags (matching GZDoom base_sbar.h semantics)
        g["HUD_StatusBar"] = ZScriptValue.FromInt(0);
        g["HUD_Fullscreen"] = ZScriptValue.FromInt(1);
        g["HUD_None"] = ZScriptValue.FromInt(2);
        g["HUD_AltHud"] = ZScriptValue.FromInt(3);

        const int DiScreenManual = 0x00080000;
        g["DI_SCREEN_AUTO"] = ZScriptValue.FromInt(0x00000000);
        g["DI_SCREEN_MANUAL_ALIGN"] = ZScriptValue.FromInt(DiScreenManual);
        g["DI_SCREEN_TOP"] = ZScriptValue.FromInt(DiScreenManual | 0x0000);
        g["DI_SCREEN_VCENTER"] = ZScriptValue.FromInt(DiScreenManual | 0x0100);
        g["DI_SCREEN_BOTTOM"] = ZScriptValue.FromInt(DiScreenManual | 0x0200);
        g["DI_SCREEN_LEFT"] = ZScriptValue.FromInt(DiScreenManual | 0x0000);
        g["DI_SCREEN_HCENTER"] = ZScriptValue.FromInt(DiScreenManual | 0x0400);
        g["DI_SCREEN_RIGHT"] = ZScriptValue.FromInt(DiScreenManual | 0x0800);
        g["DI_SCREEN_CENTER"] = ZScriptValue.FromInt(DiScreenManual | 0x0500);
        g["DI_SCREEN_LEFT_TOP"] = ZScriptValue.FromInt(DiScreenManual | 0x0000);
        g["DI_SCREEN_RIGHT_TOP"] = ZScriptValue.FromInt(DiScreenManual | 0x0800);
        g["DI_SCREEN_LEFT_BOTTOM"] = ZScriptValue.FromInt(DiScreenManual | 0x0200);
        g["DI_SCREEN_RIGHT_BOTTOM"] = ZScriptValue.FromInt(DiScreenManual | 0x0A00);
        g["DI_SCREEN_CENTER_TOP"] = ZScriptValue.FromInt(DiScreenManual | 0x0400);
        g["DI_SCREEN_CENTER_BOTTOM"] = ZScriptValue.FromInt(DiScreenManual | 0x0600);
        g["DI_SCREEN_HMASK"] = ZScriptValue.FromInt(DiScreenManual | 0x0C00);
        g["DI_SCREEN_VMASK"] = ZScriptValue.FromInt(DiScreenManual | 0x0300);

        g["DI_ITEM_BOTTOM"] = ZScriptValue.FromInt(0x00000000);
        g["DI_ITEM_TOP"] = ZScriptValue.FromInt(0x00100000);
        g["DI_ITEM_VCENTER"] = ZScriptValue.FromInt(0x00200000);
        g["DI_ITEM_VOFFSET"] = ZScriptValue.FromInt(0x00300000);
        g["DI_ITEM_VMASK"] = ZScriptValue.FromInt(0x00300000);
        g["DI_ITEM_HCENTER"] = ZScriptValue.FromInt(0x00000000);
        g["DI_ITEM_LEFT"] = ZScriptValue.FromInt(0x00400000);
        g["DI_ITEM_RIGHT"] = ZScriptValue.FromInt(0x00800000);
        g["DI_ITEM_HOFFSET"] = ZScriptValue.FromInt(0x00C00000);
        g["DI_ITEM_HMASK"] = ZScriptValue.FromInt(0x00C00000);
        g["DI_ITEM_OFFSETS"] = ZScriptValue.FromInt(0x00F00000);
        g["DI_ITEM_CENTER"] = ZScriptValue.FromInt(0x00200000);
        g["DI_ITEM_CENTER_BOTTOM"] = ZScriptValue.FromInt(0x00000000);
        g["DI_ITEM_CENTER_TOP"] = ZScriptValue.FromInt(0x00100000);
        g["DI_ITEM_LEFT_TOP"] = ZScriptValue.FromInt(0x00500000);
        g["DI_ITEM_RIGHT_TOP"] = ZScriptValue.FromInt(0x00900000);
        g["DI_ITEM_LEFT_BOTTOM"] = ZScriptValue.FromInt(0x00400000);
        g["DI_ITEM_RIGHT_BOTTOM"] = ZScriptValue.FromInt(0x00800000);
        g["DI_TEXT_ALIGN_LEFT"] = ZScriptValue.FromInt(0);
        g["DI_TEXT_ALIGN_RIGHT"] = ZScriptValue.FromInt(0x1000);
        g["DI_TEXT_ALIGN_CENTER"] = ZScriptValue.FromInt(0x2000);
        g["DI_MIRROR"] = ZScriptValue.FromInt(0x4000);
        g["DI_FORCEFILL"] = ZScriptValue.FromInt(0x8000);

        // Game state & Line flags
        g["GS_LEVEL"] = ZScriptValue.FromInt(0);
        g["GS_INTERMISSION"] = ZScriptValue.FromInt(1);
        g["GS_FINALE"] = ZScriptValue.FromInt(2);
        g["GS_DEMOSCREEN"] = ZScriptValue.FromInt(3);
        g["GS_TITLELEVEL"] = ZScriptValue.FromInt(7);

        g["SPAC_None"] = ZScriptValue.FromInt(0);
        g["SPAC_Cross"] = ZScriptValue.FromInt(1);
        g["SPAC_Use"] = ZScriptValue.FromInt(2);
        g["SPAC_MCross"] = ZScriptValue.FromInt(4);
        g["SPAC_Impact"] = ZScriptValue.FromInt(8);
        g["SPAC_Push"] = ZScriptValue.FromInt(16);
        g["SPAC_PCross"] = ZScriptValue.FromInt(32);

        // Misc globals
        g["CVF_RELATIVE"] = ZScriptValue.FromInt(1);
        g["CVF_REPLACE"] = ZScriptValue.FromInt(2);
        g["TICRATE"] = ZScriptValue.FromInt(35);
        g["MAXPLAYERS"] = ZScriptValue.FromInt(8);
        g["M_PI"] = ZScriptValue.FromFloat(Math.PI);
        g["DI_NODIR"] = ZScriptValue.FromInt(8);
        g["CHF_FASTCHASE"] = ZScriptValue.FromInt(1);
        g["CHF_NOPLAYACTIVE"] = ZScriptValue.FromInt(2);
        g["CHF_NIGHTMAREFAST"] = ZScriptValue.FromInt(4);
        g["CHF_RESURRECT"] = ZScriptValue.FromInt(8);
        g["CHF_DONTMOVE"] = ZScriptValue.FromInt(16);
        g["CHF_NORANDOMTURN"] = ZScriptValue.FromInt(32);
        g["CHF_NODIRECTIONTURN"] = ZScriptValue.FromInt(64);
        g["CHF_NOPOSTATTACKTURN"] = ZScriptValue.FromInt(128);
        g["CHF_STOPIFBLOCKED"] = ZScriptValue.FromInt(256);
        g["CHF_DONTIDLE"] = ZScriptValue.FromInt(512);
        g["CHF_DONTTURN"] = ZScriptValue.FromInt(1024);
    }

    private static void RegisterStatNumConstants(Dictionary<string, ZScriptValue> target)
    {
        target["STAT_TRAVELLING"] = ZScriptValue.FromInt(ZScriptThinker.StatTravelling);
        target["STAT_STATIC"] = ZScriptValue.FromInt(ZScriptThinker.StatStatic);
        target["STAT_FIRST_THINKING"] = ZScriptValue.FromInt(ZScriptThinker.StatFirstThinking);
        target["STAT_SCROLLER"] = ZScriptValue.FromInt(ZScriptThinker.StatScroller);
        target["STAT_INFO"] = ZScriptValue.FromInt(ZScriptThinker.StatInfo);
        target["STAT_PLAYER"] = ZScriptValue.FromInt(ZScriptThinker.StatPlayer);
        target["STAT_BOSSTARGET"] = ZScriptValue.FromInt(ZScriptThinker.StatBossTarget);
        target["STAT_LIGHTNING"] = ZScriptValue.FromInt(ZScriptThinker.StatLightning);
        target["STAT_LIGHT"] = ZScriptValue.FromInt(ZScriptThinker.StatLight);
        target["STAT_FLASH"] = ZScriptValue.FromInt(ZScriptThinker.StatFlash);
        target["STAT_LIGHTTRANSFER"] = ZScriptValue.FromInt(ZScriptThinker.StatLightTransfer);
        target["STAT_EARTHQUAKE"] = ZScriptValue.FromInt(ZScriptThinker.StatEarthquake);
        target["STAT_MAPMARKER"] = ZScriptValue.FromInt(ZScriptThinker.StatMapMarker);
        target["STAT_DLIGHT"] = ZScriptValue.FromInt(ZScriptThinker.StatDLight);
        target["STAT_USER"] = ZScriptValue.FromInt(ZScriptThinker.StatUser);
        target["STAT_USER_MAX"] = ZScriptValue.FromInt(ZScriptThinker.StatUserMax);
        target["STAT_DEFAULT"] = ZScriptValue.FromInt(ZScriptThinker.StatDefault);
        target["STAT_SECTOREFFECT"] = ZScriptValue.FromInt(ZScriptThinker.StatSectorEffect);
        target["STAT_ACTORMOVER"] = ZScriptValue.FromInt(ZScriptThinker.StatActorMover);
        target["STAT_SCRIPTS"] = ZScriptValue.FromInt(ZScriptThinker.StatScripts);
        target["STAT_BOT"] = ZScriptValue.FromInt(ZScriptThinker.StatBot);
        target["STAT_INVENTORY"] = ZScriptValue.FromInt(ZScriptThinker.StatInventory);
        target["MAX_STATNUM"] = ZScriptValue.FromInt(ZScriptThinker.MaxStatNum);
    }

    private static void RegisterTraceConstants(Dictionary<string, ZScriptValue> target)
    {
        target["TRACE_HitNone"] = ZScriptValue.FromInt(0);
        target["TRACE_HitFloor"] = ZScriptValue.FromInt(1);
        target["TRACE_HitCeiling"] = ZScriptValue.FromInt(2);
        target["TRACE_HitWall"] = ZScriptValue.FromInt(3);
        target["TRACE_HitActor"] = ZScriptValue.FromInt(4);
        target["TRACE_CrossingPortal"] = ZScriptValue.FromInt(5);
        target["TRACE_HasHitSky"] = ZScriptValue.FromInt(6);
        target["TRACE_Continue"] = ZScriptValue.FromInt(0);
        target["TRACE_Stop"] = ZScriptValue.FromInt(1);
        target["TRACE_Skip"] = ZScriptValue.FromInt(2);
        target["TRACE_Abort"] = ZScriptValue.FromInt(3);
        target["TRACE_NoSky"] = ZScriptValue.FromInt(1);
        target["TRACE_PortalRestrict"] = ZScriptValue.FromInt(2);
        target["TRACE_PCross"] = ZScriptValue.FromInt(4);
        target["TRACE_Impact"] = ZScriptValue.FromInt(8);
        target["TRACE_ReportPortals"] = ZScriptValue.FromInt(16);
        target["TIER_Middle"] = ZScriptValue.FromInt(0);
        target["TIER_Upper"] = ZScriptValue.FromInt(1);
        target["TIER_Lower"] = ZScriptValue.FromInt(2);
        target["TIER_FFloor"] = ZScriptValue.FromInt(3);
    }

    private static void RegisterLineTraceFlagConstants(Dictionary<string, ZScriptValue> target)
    {
        target["TRF_ALLACTORS"] = ZScriptValue.FromInt(1);
        target["TRF_THRUACTORS"] = ZScriptValue.FromInt(2);
        target["TRF_THRUSPECIES"] = ZScriptValue.FromInt(4);
        target["TRF_THRUHITSCAN"] = ZScriptValue.FromInt(8);
        target["TRF_SOLIDACTORS"] = ZScriptValue.FromInt(16);
        target["TRF_NOSKY"] = ZScriptValue.FromInt(32);
        target["TRF_ABSPOSITION"] = ZScriptValue.FromInt(64);
        target["TRF_ABSOFFSET"] = ZScriptValue.FromInt(128);
        target["TRF_ABSANGLE"] = ZScriptValue.FromInt(256);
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

        // FadeTo / FadeOut / FaceTarget / FireProjectile / FireBullets / JumpIfTargetInLOS / Warp / TakeInventory / Damage / Trace flags
        g["FTF_REMOVE"] = ZScriptValue.FromInt(1);
        g["FTF_CLAMP"] = ZScriptValue.FromInt(2);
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
        g["WARPF_USETID"] = ZScriptValue.FromInt(8192);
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
        g["SPAC_PlayerActivate"] = ZScriptValue.FromInt(0x001F);
        g["GS_FullConsole"] = ZScriptValue.FromInt(5);
        g["Line_Horizon"] = ZScriptValue.FromInt(9);
        g["WP_NOCHANGE"] = ZScriptValue.Null;
    }


    private static void RegisterExtendedConstants2(ZScriptCompiledProgram program)
    {
        var g = program.GlobalConstants;
        // Additional GZDoom global constants
        g["AMF_TARGETEMITTER"] = ZScriptValue.FromInt(1);
        g["BFGF_MISSILEORIGIN"] = ZScriptValue.FromInt(1);
        g["BFGF_HURTSOURCE"] = ZScriptValue.FromInt(2);
        g["CLOFF_NOAIM"] = ZScriptValue.FromInt(1);
        g["CLOFF_SKIPOBSTACLES"] = ZScriptValue.FromInt(2);
        g["CLOFF_SKIPENEMY"] = ZScriptValue.FromInt(4);
        g["CLOFF_SKIPFRIEND"] = ZScriptValue.FromInt(8);
        g["CLOFF_SKIPOBJECT"] = ZScriptValue.FromInt(16);
        g["CLOFF_SKIPNONSHOOTABLE"] = ZScriptValue.FromInt(32);
        g["CLOFF_CULLEDGE"] = ZScriptValue.FromInt(64);
        g["CLOFF_MUSTBESOLID"] = ZScriptValue.FromInt(128);
        g["CLOFF_IGNOREGHOST"] = ZScriptValue.FromInt(256);
        g["CLOFF_ALLOWNULL"] = ZScriptValue.FromInt(512);
        g["CLOFF_CHECKPARTIAL"] = ZScriptValue.FromInt(1024);
        g["CLOFF_MUSTBEGHOST"] = ZScriptValue.FromInt(2048);
        g["CLOFF_SKIPTARGET"] = ZScriptValue.FromInt(4096);
        g["CLOFF_MUSTBESHOOTABLE"] = ZScriptValue.FromInt(8192);
        g["CLOFF_AIM_VERT_NOOFFSET"] = ZScriptValue.FromInt(16384);
        g["CLOFF_JUMP_ON_MISS"] = ZScriptValue.FromInt(32768);
        g["CLOFF_SETTARGET"] = ZScriptValue.FromInt(65536);
        g["CLOFF_SETMASTER"] = ZScriptValue.FromInt(131072);
        g["CLOFF_SETTRACER"] = ZScriptValue.FromInt(262144);
        g["CLOFF_FROMBASE"] = ZScriptValue.FromInt(524288);
        g["CLOFF_MUL_HEIGHT"] = ZScriptValue.FromInt(1048576);
        g["CLOFF_JUMPOBJECT"] = ZScriptValue.FromInt(2097152);
        g["CLOFF_JUMPNONHOSTILE"] = ZScriptValue.FromInt(4194304);
        g["CLOFF_JUMPENEMY"] = ZScriptValue.FromInt(8388608);
        g["CLOFF_JUMPFRIEND"] = ZScriptValue.FromInt(16777216);
        g["CLOFF_NOAIM_VERT"] = ZScriptValue.FromInt(33554432);
        g["CLOFF_NOAIM_HORZ"] = ZScriptValue.FromInt(67108864);
        g["COMPATF_LIMITPAIN"] = ZScriptValue.FromInt(1 << 9);
        g["DEFSKULLSPEED"] = ZScriptValue.FromInt(20);
        g["FBF_USEAMMO"] = ZScriptValue.FromInt(1);
        g["FBF_NORANDOM"] = ZScriptValue.FromInt(2);
        g["FBF_EXPLICITANGLE"] = ZScriptValue.FromInt(4);
        g["FBF_NOPITCH"] = ZScriptValue.FromInt(8);
        g["FBF_NOFLASH"] = ZScriptValue.FromInt(16);
        g["FBF_NORANDOMPUFFZ"] = ZScriptValue.FromInt(32);
        g["FBF_PUFFTARGET"] = ZScriptValue.FromInt(64);
        g["FBF_PUFFMASTER"] = ZScriptValue.FromInt(128);
        g["FBF_PUFFTRACER"] = ZScriptValue.FromInt(256);
        g["LOF_NOSIGHTCHECK"] = ZScriptValue.FromInt(1);
        g["LOF_NOSOUNDCHECK"] = ZScriptValue.FromInt(2);
        g["LOF_DONTCHASEGOAL"] = ZScriptValue.FromInt(4);
        g["LOF_NOSEESOUND"] = ZScriptValue.FromInt(8);
        g["LOF_FULLVOLSEESOUND"] = ZScriptValue.FromInt(16);
        g["LOF_NOJUMP"] = ZScriptValue.FromInt(32);
        g["MHIT_DEFAULT"] = ZScriptValue.FromInt(-1);
        g["MHIT_DESTROY"] = ZScriptValue.FromInt(0);
        g["MHIT_PASS"] = ZScriptValue.FromInt(1);
        g["PAF_NOSKULLATTACK"] = ZScriptValue.FromInt(1);
        g["PAF_AIMFACING"] = ZScriptValue.FromInt(2);
        g["PAF_NOTARGET"] = ZScriptValue.FromInt(4);
        g["PRINT_TYPES"] = ZScriptValue.FromInt(0x1F);
        g["QF_RELATIVE"] = ZScriptValue.FromInt(1);
        g["QF_SCALEDOWN"] = ZScriptValue.FromInt(2);
        g["QF_SCALEUP"] = ZScriptValue.FromInt(4);
        g["QF_MAX"] = ZScriptValue.FromInt(8);
        g["QF_FULLINTENSITY"] = ZScriptValue.FromInt(16);
        g["QF_WAVE"] = ZScriptValue.FromInt(32);
        g["QF_3D"] = ZScriptValue.FromInt(64);
        g["QF_GROUNDONLY"] = ZScriptValue.FromInt(128);
        g["QF_AFFECTACTORS"] = ZScriptValue.FromInt(256);
        g["QF_SHAKEONLY"] = ZScriptValue.FromInt(512);
        g["QF_DAMAGEFALLOFF"] = ZScriptValue.FromInt(1024);
        g["RGF_PLAYERS"] = ZScriptValue.FromInt(1);
        g["RGF_MONSTERS"] = ZScriptValue.FromInt(2);
        g["RGF_OBJECTS"] = ZScriptValue.FromInt(4);
        g["RGF_VOODOO"] = ZScriptValue.FromInt(8);
        g["RGF_CORPSES"] = ZScriptValue.FromInt(16);
        g["RGF_NOTARGET"] = ZScriptValue.FromInt(32);
        g["RGF_NOTRACER"] = ZScriptValue.FromInt(64);
        g["RGF_NOMASTER"] = ZScriptValue.FromInt(128);
        g["RGF_CUBE"] = ZScriptValue.FromInt(256);
        g["RGF_NOSIGHT"] = ZScriptValue.FromInt(512);
        g["RGF_MISSILES"] = ZScriptValue.FromInt(1024);
        g["RGF_GIVESELF"] = ZScriptValue.FromInt(2048);
        g["RGF_INCLUSIVE"] = ZScriptValue.FromInt(4096);
        g["RGF_EXFILTER"] = ZScriptValue.FromInt(8192);
        g["RGF_EXSPECIES"] = ZScriptValue.FromInt(16384);
        g["CBF_NOLINES"] = ZScriptValue.FromInt(1);
        g["CBF_SETTARGET"] = ZScriptValue.FromInt(2);
        g["CBF_SETMASTER"] = ZScriptValue.FromInt(4);
        g["CBF_SETTRACER"] = ZScriptValue.FromInt(8);
        g["CBF_SETONPTR"] = ZScriptValue.FromInt(16);
        g["CBF_DROPOFF"] = ZScriptValue.FromInt(32);
        g["CBF_NOACTORS"] = ZScriptValue.FromInt(64);
        g["CBF_ABSOLUTEANGLE"] = ZScriptValue.FromInt(128);
        g["CBF_ABSOLUTEPOS"] = ZScriptValue.FromInt(256);
        g["CBF_REPLACETARGET"] = ZScriptValue.FromInt(512);
        g["CBF_REPLACEMASTER"] = ZScriptValue.FromInt(1024);
        g["CBF_REPLACETRACER"] = ZScriptValue.FromInt(2048);
        g["RGF_KILLED"] = ZScriptValue.FromInt(32768);
        g["RGF_NOPIERCE"] = ZScriptValue.FromInt(65536);
        g["TELEFRAG_DAMAGE"] = ZScriptValue.FromInt(1000000);
        g["c_up"] = ZScriptValue.FromInt(0);
        g["c_down"] = ZScriptValue.FromInt(1);
        g["c_rising"] = ZScriptValue.FromInt(2);
        g["c_falling"] = ZScriptValue.FromInt(3);
    }
}
