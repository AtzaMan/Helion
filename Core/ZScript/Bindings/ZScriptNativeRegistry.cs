using System;
using System.Collections.Generic;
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

/// <summary>
/// AOT-safe static native class/field/method binding registry mapping UZDoom's ZScript API
/// (Actor, Thinker, Inventory, CustomInventory, Weapon, Ammo, Powerup, FastProjectile, Spotlight,
/// PlayerPawn, PlayerInfo, UserCmd, PSprite, LevelLocals, Sector, SecPlane, Line, Side, Vertex,
/// ThinkerIterator, ActorIterator, BlockThingsIterator, BlockLinesIterator, LineTracer,
/// CVar, EventHandler, Console, Screen, BaseStatusBar, Font, TexMan, TextureId, Shape2D, Menu, Quat)
/// directly onto Helion engine types.
/// </summary>
public static partial class ZScriptNativeRegistry
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    // DrawTexture / DrawText / DrawShape vararg tag IDs (DTA_*)
    public const int DtaBase = 0x10000;
    public const int DtaDestWidth = DtaBase + 1;
    public const int DtaDestHeight = DtaBase + 2;
    public const int DtaAlpha = DtaBase + 3;
    public const int DtaVirtualWidth = DtaBase + 4;
    public const int DtaVirtualHeight = DtaBase + 5;
    public const int DtaKeepRatio = DtaBase + 6;
    public const int DtaCleanNoMove1 = DtaBase + 7;
    public const int DtaClean = DtaBase + 8;
    public const int DtaCleanNoMove = DtaBase + 9;
    public const int DtaColor = DtaBase + 10;
    public const int DtaColorOverlay = DtaBase + 11;
    public const int DtaFillColor = DtaBase + 12;
    public const int DtaScaleX = DtaBase + 13;
    public const int DtaScaleY = DtaBase + 14;
    public const int DtaCenterOffset = DtaBase + 15;
    public const int DtaTopOffset = DtaBase + 16;
    public const int DtaLeftOffset = DtaBase + 17;
    public const int DtaFlipX = DtaBase + 18;
    public const int DtaFlipY = DtaBase + 19;
    public const int DtaLegacyRenderStyle = DtaBase + 20;
    public const int DtaCenterBottomOffset = DtaBase + 21;
    public const int DtaClipLeft = DtaBase + 22;
    public const int DtaClipTop = DtaBase + 23;
    public const int DtaClipRight = DtaBase + 24;
    public const int DtaClipBottom = DtaBase + 25;
    public const int DtaFullscreen = DtaBase + 26;
    public const int DtaTranslationIndex = DtaBase + 27;
    public const int DtaVirtualWidthF = DtaBase + 28;
    public const int DtaVirtualHeightF = DtaBase + 29;
    public const int DtaRotate = DtaBase + 31;
    public const int DtaDestWidthF = DtaBase + 32;
    public const int DtaDestHeightF = DtaBase + 33;
    public const int DtaLeftOffsetF = DtaBase + 45;
    public const int DtaTopOffsetF = DtaBase + 46;

    public static void RegisterAll(ZScriptCompiledProgram program)
    {
        RegisterConstants(program);

        var objCls = EnsureClass(program, "Object", null, ZScriptScope.Virtual, isStruct: false);
        var thinkerCls = EnsureClass(program, "Thinker", "Object", ZScriptScope.Play, isStruct: false);
        var actorCls = EnsureClass(program, "Actor", "Thinker", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "FastProjectile", "Actor", ZScriptScope.Play, isStruct: false);
        var dynLightCls = EnsureClass(program, "DynamicLight", "Actor", ZScriptScope.Play, isStruct: false);
        var pointLightCls = EnsureClass(program, "PointLight", "DynamicLight", ZScriptScope.Play, isStruct: false);
        var spotLightCls = EnsureClass(program, "Spotlight", "PointLight", ZScriptScope.Play, isStruct: false);

        var invCls = EnsureClass(program, "Inventory", "Actor", ZScriptScope.Play, isStruct: false);
        var stateProviderCls = EnsureClass(program, "StateProvider", "Inventory", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "CustomInventory", "StateProvider", ZScriptScope.Play, isStruct: false);
        var weaponCls = EnsureClass(program, "Weapon", "StateProvider", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "DoomWeapon", "Weapon", ZScriptScope.Play, isStruct: false);
        var ammoCls = EnsureClass(program, "Ammo", "Inventory", ZScriptScope.Play, isStruct: false);
        var powerupCls = EnsureClass(program, "Powerup", "Inventory", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "PowerupGiver", "Inventory", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "PowerInvulnerable", "Powerup", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "PowerIronFeet", "Powerup", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "PowerInvisibility", "Powerup", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "PowerTorch", "Powerup", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "PowerStrength", "Powerup", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "PowerDamage", "Powerup", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "PowerSpeed", "Powerup", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "Health", "Inventory", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "Armor", "Inventory", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "BasicArmor", "Armor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "BasicArmorPickup", "Armor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "BasicArmorBonus", "Armor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "Key", "Inventory", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "BackpackItem", "Inventory", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "Backpack", "BackpackItem", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "MapRevealer", "Inventory", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "AllMap", "MapRevealer", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "Blood", "Actor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "BulletPuff", "Actor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "RealGibs", "Actor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "IceChunk", "Actor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "SwitchableDecoration", "Actor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "RandomSpawner", "Actor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "VisualThinker", "Thinker", ZScriptScope.Play, isStruct: false);
        var playerPawnCls = EnsureClass(program, "PlayerPawn", "Actor", ZScriptScope.Play, isStruct: false);
        EnsureClass(program, "DoomPlayer", "PlayerPawn", ZScriptScope.Play, isStruct: false);

        var playerInfoCls = EnsureClass(program, "PlayerInfo", null, ZScriptScope.Play, isStruct: true);
        var userCmdCls = EnsureClass(program, "UserCmd", null, ZScriptScope.Play, isStruct: true);
        var pSpriteCls = EnsureClass(program, "PSprite", "Object", ZScriptScope.Play, isStruct: false);
        var levelCls = EnsureClass(program, "LevelLocals", null, ZScriptScope.Play, isStruct: true);
        var gameInfoCls = EnsureClass(program, "GameInfoStruct", null, ZScriptScope.Data, isStruct: true);
        var sectorCls = EnsureClass(program, "Sector", null, ZScriptScope.Play, isStruct: true);
        var secPlaneCls = EnsureClass(program, "SecPlane", null, ZScriptScope.Play, isStruct: true);
        var f3dFloorCls = EnsureClass(program, "F3DFloor", null, ZScriptScope.Play, isStruct: true);
        var lineCls = EnsureClass(program, "Line", null, ZScriptScope.Play, isStruct: true);
        var sideCls = EnsureClass(program, "Side", null, ZScriptScope.Play, isStruct: true);
        var vertexCls = EnsureClass(program, "Vertex", null, ZScriptScope.Play, isStruct: true);

        var thinkerIterCls = EnsureClass(program, "ThinkerIterator", "Object", ZScriptScope.Data, isStruct: false);
        var actorIterCls = EnsureClass(program, "ActorIterator", "Object", ZScriptScope.Data, isStruct: false);
        var blockIterCls = EnsureClass(program, "BlockThingsIterator", "Object", ZScriptScope.Data, isStruct: false);
        var blockLinesIterCls = EnsureClass(program, "BlockLinesIterator", "Object", ZScriptScope.Data, isStruct: false);
        var sectorTagIterCls = EnsureClass(program, "SectorTagIterator", "Object", ZScriptScope.Play, isStruct: false);
        var lineIdIterCls = EnsureClass(program, "LineIdIterator", "Object", ZScriptScope.Play, isStruct: false);
        var lineTraceDataCls = EnsureClass(program, "FLineTraceData", null, ZScriptScope.Data, isStruct: true);
        var traceResultsCls = EnsureClass(program, "TraceResults", null, ZScriptScope.Play, isStruct: true);
        var lineTracerCls = EnsureClass(program, "LineTracer", "Object", ZScriptScope.Play, isStruct: false);
        var particleParamsCls = EnsureClass(program, "FSpawnParticleParams", null, ZScriptScope.Data, isStruct: true);

        var cvarCls = EnsureClass(program, "CVar", "Object", ZScriptScope.Data, isStruct: false);
        EnsureClass(program, "CustomStringCVar", "Object", ZScriptScope.Data, isStruct: false);
        var consoleCls = EnsureClass(program, "Console", null, ZScriptScope.Data, isStruct: true);
        var quatCls = EnsureClass(program, "Quat", null, ZScriptScope.Data, isStruct: true);
        var texIdCls = EnsureClass(program, "TextureId", null, ZScriptScope.Data, isStruct: true);
        var texManCls = EnsureClass(program, "TexMan", null, ZScriptScope.Data, isStruct: true);
        var canvasCls = EnsureClass(program, "Canvas", "Object", ZScriptScope.Ui, isStruct: false);
        var wadsCls = EnsureClass(program, "Wads", null, ZScriptScope.Data, isStruct: true);
        var fontCls = EnsureClass(program, "Font", "Object", ZScriptScope.Data, isStruct: false);
        var hudFontCls = EnsureClass(program, "HUDFont", "Object", ZScriptScope.Ui, isStruct: false);
        var brokenLinesCls = EnsureClass(program, "BrokenLines", "Object", ZScriptScope.Data, isStruct: false);
        var dynValInterpCls = EnsureClass(program, "DynamicValueInterpolator", "Object", ZScriptScope.Data, isStruct: false);
        var bindingsCls = EnsureClass(program, "Bindings", null, ZScriptScope.Data, isStruct: true);
        var shaderCls = EnsureClass(program, "Shader", null, ZScriptScope.Data, isStruct: true);
        var ppShaderCls = EnsureClass(program, "PPShader", null, ZScriptScope.Data, isStruct: true);
        var netCmdCls = EnsureClass(program, "NetworkCommand", null, ZScriptScope.Play, isStruct: true);
        var shape2DTransformCls = EnsureClass(program, "Shape2DTransform", "Object", ZScriptScope.Data, isStruct: false);
        var shape2DCls = EnsureClass(program, "Shape2D", "Object", ZScriptScope.Data, isStruct: false);
        var stringTableCls = EnsureClass(program, "StringTable", null, ZScriptScope.Data, isStruct: true);

        // Event & UI classes
        var worldEventCls = EnsureClass(program, "WorldEvent", null, ZScriptScope.Play, isStruct: true);
        var renderEventCls = EnsureClass(program, "RenderEvent", null, ZScriptScope.Ui, isStruct: true);
        var playerEventCls = EnsureClass(program, "PlayerEvent", null, ZScriptScope.Play, isStruct: true);
        var consoleEventCls = EnsureClass(program, "ConsoleEvent", null, ZScriptScope.Data, isStruct: true);
        var replaceEventCls = EnsureClass(program, "ReplaceEvent", null, ZScriptScope.Data, isStruct: true);
        var replacedEventCls = EnsureClass(program, "ReplacedEvent", null, ZScriptScope.Data, isStruct: true);
        var inputEventCls = EnsureClass(program, "InputEvent", null, ZScriptScope.Data, isStruct: true);
        var uiEventCls = EnsureClass(program, "UiEvent", null, ZScriptScope.Data, isStruct: true);
        var staticHandlerCls = EnsureClass(program, "StaticEventHandler", "Object", ZScriptScope.Play, isStruct: false);
        var handlerCls = EnsureClass(program, "EventHandler", "StaticEventHandler", ZScriptScope.Play, isStruct: false);
        var screenCls = EnsureClass(program, "Screen", null, ZScriptScope.Ui, isStruct: true);
        var statusBarCls = EnsureClass(program, "BaseStatusBar", "Object", ZScriptScope.Ui, isStruct: false);
        EnsureClass(program, "DoomStatusBar", "BaseStatusBar", ZScriptScope.Ui, isStruct: false);
        var statusScreenCls = EnsureClass(program, "StatusScreen", "Object", ZScriptScope.Ui, isStruct: false);
        EnsureClass(program, "DoomStatusScreen", "StatusScreen", ZScriptScope.Ui, isStruct: false);

        // Menu / OptionMenu UI classes
        var menuCls = EnsureClass(program, "Menu", "Object", ZScriptScope.Ui, isStruct: false);
        EnsureClass(program, "GenericMenu", "Menu", ZScriptScope.Ui, isStruct: false);
        EnsureClass(program, "ListMenu", "Menu", ZScriptScope.Ui, isStruct: false);
        EnsureClass(program, "MessageBoxMenu", "Menu", ZScriptScope.Ui, isStruct: false);
        EnsureClass(program, "MenuDelegateBase", "Object", ZScriptScope.Ui, isStruct: false);
        EnsureClass(program, "DoomMenuDelegate", "MenuDelegateBase", ZScriptScope.Ui, isStruct: false);
        var optMenuCls = EnsureClass(program, "OptionMenu", "Menu", ZScriptScope.Ui, isStruct: false);
        var menuDescCls = EnsureClass(program, "MenuDescriptor", "Object", ZScriptScope.Ui, isStruct: false);
        var optMenuDescCls = EnsureClass(program, "OptionMenuDescriptor", "MenuDescriptor", ZScriptScope.Ui, isStruct: false);
        var optMenuItemCls = EnsureClass(program, "OptionMenuItem", "Object", ZScriptScope.Ui, isStruct: false);
        var optMenuItemOptCls = EnsureClass(program, "OptionMenuItemOption", "OptionMenuItem", ZScriptScope.Ui, isStruct: false);
        var optMenuItemSliderCls = EnsureClass(program, "OptionMenuItemSlider", "OptionMenuItem", ZScriptScope.Ui, isStruct: false);
        var optMenuItemCtrlCls = EnsureClass(program, "OptionMenuItemControl", "OptionMenuItem", ZScriptScope.Ui, isStruct: false);
        var optMenuItemCmdCls = EnsureClass(program, "OptionMenuItemCommand", "OptionMenuItem", ZScriptScope.Ui, isStruct: false);
        var optMenuSettingsCls = EnsureClass(program, "OptionMenuSettings", null, ZScriptScope.Ui, isStruct: true);

        RegisterObjectBindings(objCls, levelCls, gameInfoCls, playerInfoCls, statusBarCls, fontCls);
        RegisterThinkerBindings(thinkerCls);
        RegisterActorBindings(actorCls, invCls, weaponCls, playerPawnCls, sectorCls, lineCls, texIdCls, playerInfoCls, lineTraceDataCls, spotLightCls);
        RegisterInventoryBindings(invCls, ammoCls, powerupCls, actorCls);
        RegisterPlayerBindings(playerInfoCls, userCmdCls, pSpriteCls, actorCls, weaponCls, playerPawnCls);
        RegisterLevelAndGeometryBindings(levelCls, gameInfoCls, sectorCls, secPlaneCls, f3dFloorCls, lineCls, sideCls, vertexCls, actorCls, texIdCls, particleParamsCls, sectorTagIterCls, lineIdIterCls);
        RegisterIteratorBindings(thinkerIterCls, actorIterCls, blockIterCls, blockLinesIterCls, lineTracerCls, traceResultsCls, actorCls, thinkerCls, lineCls, sectorCls, texIdCls);
        RegisterSystemBindings(cvarCls, consoleCls, quatCls, texIdCls, texManCls, canvasCls, wadsCls, fontCls, shape2DCls, shape2DTransformCls, stringTableCls);
        RegisterEventAndUiBindings(worldEventCls, renderEventCls, playerEventCls, consoleEventCls,
            replaceEventCls, replacedEventCls, inputEventCls, uiEventCls, staticHandlerCls, handlerCls,
            screenCls, statusBarCls, fontCls, texIdCls, shape2DCls, actorCls, lineCls, sectorCls, playerInfoCls);
        RegisterMenuBindings(menuCls, optMenuCls, menuDescCls, optMenuDescCls, optMenuItemCls,
            optMenuItemOptCls, optMenuItemSliderCls, optMenuItemCtrlCls, optMenuItemCmdCls, optMenuSettingsCls, cvarCls, fontCls);
        RegisterProjectBrutalityExtensions(program);
        RegisterProjectBrutalityExtensions2(program);

        dynLightCls.Constants["PointLight"] = ZScriptValue.FromInt((int)Helion.Resources.Definitions.Zdoom.DynamicLightType.Point);
        dynLightCls.Constants["PulseLight"] = ZScriptValue.FromInt((int)Helion.Resources.Definitions.Zdoom.DynamicLightType.Pulse);
        dynLightCls.Constants["FlickerLight"] = ZScriptValue.FromInt((int)Helion.Resources.Definitions.Zdoom.DynamicLightType.Flicker);
        dynLightCls.Constants["RandomFlickerLight"] = ZScriptValue.FromInt((int)Helion.Resources.Definitions.Zdoom.DynamicLightType.Flicker2);
        dynLightCls.Constants["SectorLight"] = ZScriptValue.FromInt((int)Helion.Resources.Definitions.Zdoom.DynamicLightType.Sector);
        dynLightCls.Constants["LF_SUBTRACTIVE"] = ZScriptValue.FromInt(1);
        dynLightCls.Constants["LF_ADDITIVE"] = ZScriptValue.FromInt(2);
        dynLightCls.Constants["LF_DONTLIGHTSELF"] = ZScriptValue.FromInt(4);
        dynLightCls.Constants["LF_ATTENUATE"] = ZScriptValue.FromInt(8);
        dynLightCls.Constants["LF_NOSHADOWMAP"] = ZScriptValue.FromInt(16);
        dynLightCls.Constants["LF_DONTLIGHTACTORS"] = ZScriptValue.FromInt(32);
        dynLightCls.Constants["LF_SPOT"] = ZScriptValue.FromInt(64);
        dynLightCls.Constants["LF_DONTLIGHTOTHERS"] = ZScriptValue.FromInt(128);

        _ = dynLightCls;
        _ = pointLightCls;
        _ = stateProviderCls;
        _ = hudFontCls;
        _ = brokenLinesCls;
        _ = dynValInterpCls;
        _ = bindingsCls;
        _ = shaderCls;
        _ = ppShaderCls;
        _ = netCmdCls;
        _ = statusScreenCls;
    }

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
        g["SPF_INTERPOLATE"] = ZScriptValue.FromInt(1);
        g["SPF_FORCECLAMP"] = ZScriptValue.FromInt(2);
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

        g["MODINPUT_BUTTONS"] = ZScriptValue.FromInt(0);
        g["MODINPUT_OLDBUTTONS"] = ZScriptValue.FromInt(1);
        g["INPUT_BUTTONS"] = ZScriptValue.FromInt(2);
        g["INPUT_OLDBUTTONS"] = ZScriptValue.FromInt(3);
        g["MODINPUT_YAW"] = ZScriptValue.FromInt(12);
        g["MODINPUT_PITCH"] = ZScriptValue.FromInt(13);
        g["INPUT_YAW"] = ZScriptValue.FromInt(14);
        g["INPUT_PITCH"] = ZScriptValue.FromInt(15);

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

        g["TRACE_HitNone"] = ZScriptValue.FromInt(0);
        g["TRACE_HitFloor"] = ZScriptValue.FromInt(1);
        g["TRACE_HitCeiling"] = ZScriptValue.FromInt(2);
        g["TRACE_HitWall"] = ZScriptValue.FromInt(3);
        g["TRACE_HitActor"] = ZScriptValue.FromInt(4);
        g["TRACE_CrossingPortal"] = ZScriptValue.FromInt(5);
        g["TRACE_HasHitSky"] = ZScriptValue.FromInt(6);
        g["TRACE_Continue"] = ZScriptValue.FromInt(0);
        g["TRACE_Stop"] = ZScriptValue.FromInt(1);
        g["TRACE_Skip"] = ZScriptValue.FromInt(2);
        g["TRACE_NoSky"] = ZScriptValue.FromInt(1);
        g["TRACE_PortalRestrict"] = ZScriptValue.FromInt(2);
        g["TRACE_PCross"] = ZScriptValue.FromInt(4);
        g["TRACE_Impact"] = ZScriptValue.FromInt(8);
        g["TRACE_ReportPortals"] = ZScriptValue.FromInt(16);
        g["TIER_Middle"] = ZScriptValue.FromInt(0);
        g["TIER_Upper"] = ZScriptValue.FromInt(1);
        g["TIER_Lower"] = ZScriptValue.FromInt(2);
        g["TIER_FFloor"] = ZScriptValue.FromInt(3);

        // LineTrace flags (TRF_*)
        g["TRF_ALLACTORS"] = ZScriptValue.FromInt(1);
        g["TRF_THRUACTORS"] = ZScriptValue.FromInt(2);
        g["TRF_THRUSPECIES"] = ZScriptValue.FromInt(4);
        g["TRF_THRUHITSCAN"] = ZScriptValue.FromInt(8);
        g["TRF_SOLIDACTORS"] = ZScriptValue.FromInt(16);
        g["TRF_NOSKY"] = ZScriptValue.FromInt(32);
        g["TRF_ABSPOSITION"] = ZScriptValue.FromInt(64);
        g["TRF_ABSOFFSET"] = ZScriptValue.FromInt(128);
        g["TRF_ABSANGLE"] = ZScriptValue.FromInt(256);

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

    public static void RegisterCVarInfoGlobals(ZScriptCompiledProgram program, CVarInfoDefinition cvarInfo)
    {
        if (cvarInfo.Entries.Count == 0)
            return;
        var objCls = program.FindClass("Object");
        if (objCls == null)
            return;

        foreach (var entry in cvarInfo.Entries.Values)
        {
            if (objCls.FieldsByName.ContainsKey(entry.Name))
                continue;

            var name = entry.Name;
            var type = entry.Type switch
            {
                CVarInfoType.Bool => ZScriptType.Bool,
                CVarInfoType.Float => ZScriptType.Double,
                CVarInfoType.String => ZScriptType.String,
                CVarInfoType.Color => ZScriptType.Color,
                _ => ZScriptType.Int
            };

            var entryType = entry.Type;
            ZScriptWorldRuntime? cachedRt = null;
            ZScriptCVar? cachedCv = null;
            var cvarField = AddField(objCls, name, type, ZScriptScope.Data, (vm, _) =>
            {
                var rt = GetRuntime(vm);
                if (rt != null)
                {
                    ZScriptCVar? cv;
                    if (ReferenceEquals(rt, cachedRt) && cachedCv != null)
                    {
                        cv = cachedCv;
                    }
                    else if (rt.TryGetCVar(name, out cv))
                    {
                        cachedRt = rt;
                        cachedCv = cv;
                    }
                    else
                    {
                        cv = null;
                    }

                    if (cv != null)
                    {
                        return entryType switch
                        {
                            CVarInfoType.Bool => ZScriptValue.FromBool(cv.BoolValue),
                            CVarInfoType.Float => ZScriptValue.FromFloat(cv.FloatValue),
                            CVarInfoType.String => ZScriptValue.FromString(cv.StringValue),
                            CVarInfoType.Color => ZScriptValue.FromInt(ZScriptColor.Parse(cv.StringValue)),
                            _ => ZScriptValue.FromInt(cv.IntValue)
                        };
                    }
                }
                return entryType switch
                {
                    CVarInfoType.Bool => ZScriptValue.FromBool(false),
                    CVarInfoType.Float => ZScriptValue.FromFloat(0.0),
                    CVarInfoType.String => ZScriptValue.FromString(string.Empty),
                    CVarInfoType.Color => ZScriptValue.FromInt(0xFFFFFFFFu),
                    _ => ZScriptValue.FromInt(0)
                };
            }, readOnly: true);
            cvarField.FastKind = entryType switch
            {
                CVarInfoType.Bool => ZScriptNativeFieldFastKind.CVarBool,
                CVarInfoType.Float => ZScriptNativeFieldFastKind.CVarFloat,
                CVarInfoType.Int => ZScriptNativeFieldFastKind.CVarInt,
                _ => ZScriptNativeFieldFastKind.None
            };
        }
    }

    private static ZScriptClass EnsureClass(ZScriptCompiledProgram program, string name, string? parent, ZScriptScope scope, bool isStruct)
    {
        if (!program.Classes.TryGetValue(name, out var cls))
        {
            cls = new ZScriptClass(name, isStruct);
            program.Classes[name] = cls;
        }
        cls.ParentName = parent;
        cls.Scope = scope;
        cls.Modifiers |= ZScriptModifiers.Native;
        return cls;
    }

    private static ZScriptFieldInfo AddField(ZScriptClass cls, string name, ZScriptType type, ZScriptScope scope, ZScriptNativeGetter getter, ZScriptNativeSetter? setter = null, bool readOnly = false)
    {
        var mods = ZScriptModifiers.Native | (readOnly ? ZScriptModifiers.ReadOnly : ZScriptModifiers.None);
        var field = new ZScriptFieldInfo(name, type, mods, scope, cls)
        {
            NativeGetter = getter,
            NativeSetter = setter
        };
        cls.FieldsByName[name] = field;
        cls.AllFields.Add(field);
        return field;
    }

    private static readonly ZScriptNativeMethod NoOpNative = static (_, _, _, _, out rc) => { rc = 0; };

    private static ZScriptMethodInfo AddMethod(ZScriptClass cls, string name, ZScriptType retType, ZScriptScope scope, ZScriptModifiers mods, ZScriptNativeMethod impl, params (string Name, ZScriptType Type, ZScriptValue? Default)[] parms)
    {
        var retList = new List<ZScriptType> { retType };
        var method = new ZScriptMethodInfo(name, cls, retList, mods | ZScriptModifiers.Native, scope)
        {
            NativeImpl = impl,
            IsNoOp = ReferenceEquals(impl, NoOpNative)
        };
        foreach (var (pName, pType, pDef) in parms)
            method.Parameters.Add(new ZScriptParamInfo(pName, pType, ZScriptModifiers.None, pDef));
        cls.MethodsByName[name] = method;
        return method;
    }

    private static void AddMultiReturnMethod(ZScriptClass cls, string name, List<ZScriptType> retTypes, ZScriptScope scope, ZScriptModifiers mods, ZScriptNativeMethod impl, params (string Name, ZScriptType Type, ZScriptValue? Default)[] parms)
    {
        var method = new ZScriptMethodInfo(name, cls, retTypes, mods | ZScriptModifiers.Native, scope)
        {
            NativeImpl = impl
        };
        foreach (var (pName, pType, pDef) in parms)
            method.Parameters.Add(new ZScriptParamInfo(pName, pType, ZScriptModifiers.None, pDef));
        cls.MethodsByName[name] = method;
    }

    private static ZScriptWorldRuntime? GetRuntime(ZScriptVm vm) => vm.WorldContext as ZScriptWorldRuntime;
    private static Entity? GetEntity(ZScriptObject? obj) =>
        obj is { IsDestroyed: false, NativeHost: Entity e } && !e.IsDisposed && e.Definition != null ? e : null;

    private static EntityDefinition? ResolveActorEntityDef(ZScriptVm vm, ZScriptObject? obj)
    {
        if (obj == null)
            return null;
        if (GetEntity(obj) is Entity e)
            return e.Definition;
        if (obj.NativeHost is Weapon w)
            return w.Definition;
        if (obj.NativeHost is EntityDefinition ed)
            return ed;
        return GetRuntime(vm)?.World.EntityManager.DefinitionComposer.GetByName(obj.Class.Name);
    }

    private static Entity? ResolveActorPointer(Entity e, int ptr) => ptr switch
    {
        0 => e,                            // AAPTR_DEFAULT
        1 => null,                         // AAPTR_NULL
        2 => e.Target(),                   // AAPTR_TARGET
        4 => e.Master() ?? e.Owner(),      // AAPTR_MASTER
        8 => e.Tracer(),                   // AAPTR_TRACER
        16 => FindAimTarget(e, 2048.0),    // AAPTR_PLAYER_GETTARGET
        64 => e.World.Player,              // AAPTR_PLAYER1
        1024 => e.World.Player,            // AAPTR_FRIENDPLAYER
        2048 => FindAimTarget(e, 2048.0),  // AAPTR_LINETARGET
        _ => e
    };
    private static string ReadStringOrName(ZScriptVm vm, in ZScriptValue val) => val.Kind switch
    {
        ZScriptRegKind.String => val.StringVal ?? string.Empty,
        ZScriptRegKind.Int => vm.Program.Names.GetString(val.AsInt()),
        ZScriptRegKind.Ref when val.RefVal is ZScriptClass zc => zc.Name,
        _ => val.AsString()
    };

    // =========================================================================
    // Object & Thinker & Global Singletons
    // =========================================================================

    private static void RegisterObjectBindings(
        ZScriptClass objCls, ZScriptClass levelCls, ZScriptClass gameInfoCls,
        ZScriptClass playerInfoCls, ZScriptClass statusBarCls, ZScriptClass fontCls)
    {
        AddField(objCls, "level", ZScriptType.ForClass(levelCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.LevelObject), readOnly: true);
        AddField(objCls, "gameinfo", ZScriptType.ForClass(gameInfoCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GameInfoObject), readOnly: true);
        AddField(objCls, "players", ZScriptType.ForArray(ZScriptType.ForClass(playerInfoCls)), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetPlayersArray()), readOnly: true);
        AddField(objCls, "playeringame", ZScriptType.ForArray(ZScriptType.Bool), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetPlayerInGameArray()), readOnly: true);
        AddField(objCls, "multiplayer", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), readOnly: true);
        AddField(objCls, "deathmatch", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), readOnly: true);
        AddField(objCls, "skill", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(0, (int)(GetRuntime(vm)?.World.SkillLevel ?? Helion.Maps.Shared.SkillLevel.Medium) - 1)), readOnly: true);
        AddField(objCls, "automapactive", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), readOnly: true);
        AddField(objCls, "menuactive", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.GetCurrentMenu() is { NativeHost: string mn } && !string.IsNullOrEmpty(mn) ? 1 : 0), readOnly: true);
        AddField(objCls, "gamestate", ZScriptType.Int, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromInt(0), readOnly: true); // GS_LEVEL
        AddField(objCls, "screenblocks", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) =>
            {
                var rt = GetRuntime(vm);
                return ZScriptValue.FromInt(rt != null && rt.TryGetCVar("screenblocks", out var cv) ? cv.IntValue : 11);
            }, readOnly: true);
        AddField(objCls, "statusbar", ZScriptType.ForClass(statusBarCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.StatusBarObject), readOnly: true);
        AddField(objCls, "gametic", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.Gametick ?? 0), readOnly: true);
        AddField(objCls, "consoleplayer", ZScriptType.Int, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromInt(0), readOnly: true);
        AddField(objCls, "globalfreeze", ZScriptType.Bool, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.GlobalFreeze ?? false), readOnly: true);

        // Global Font singletons
        AddField(objCls, "smallfont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.SmallFontObject), readOnly: true);
        AddField(objCls, "newsmallfont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.SmallFontObject), readOnly: true);
        AddField(objCls, "bigfont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.BigFontObject), readOnly: true);
        AddField(objCls, "confont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.ConFontObject), readOnly: true);
        AddField(objCls, "newconsolefont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.ConFontObject), readOnly: true);

        // Clean scaling factors
        AddField(objCls, "CleanXfac", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(1, GetScreenWidth(vm) / 320)), readOnly: true);
        AddField(objCls, "CleanYfac", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(1, GetScreenHeight(vm) / 200)), readOnly: true);
        AddField(objCls, "CleanXfac_1", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(1, Math.Min(GetScreenWidth(vm) / 320, GetScreenHeight(vm) / 200))), readOnly: true);
        AddField(objCls, "CleanYfac_1", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(Math.Max(1, Math.Min(GetScreenWidth(vm) / 320, GetScreenHeight(vm) / 200))), readOnly: true);

        AddMethod(objCls, "Destroy", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null) return;
                if (self.NativeHost is ZScriptAttachedInventory attached)
                {
                    var rt = GetRuntime(vm);
                    if (rt != null && !attached.Owner.IsDisposed)
                        rt.RemoveScriptInventory(attached.Owner, self);
                    else
                        self.IsDestroyed = true;
                }
                else if (self.NativeHost is Entity ent && !ent.IsDisposed)
                {
                    ent.World.EntityManager.Destroy(ent);
                    self.IsDestroyed = true;
                }
                else if (self is ZScriptThinker thinker)
                {
                    ZScriptThinkerManager.Destroy(thinker, vm);
                }
                else
                {
                    self.IsDestroyed = true;
                }
            });

        AddField(objCls, "bDESTROYED", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(self == null || self.IsDestroyed || (self.NativeHost is Entity e && e.IsDisposed)),
            readOnly: true).FastKind = ZScriptNativeFieldFastKind.ObjectDestroyed;

        AddMethod(objCls, "GetClass", ZScriptType.ForClassRef(objCls), ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { res[0] = ZScriptValue.FromRef(self?.Class); rc = 1; }).IsTransientSafe = true;

        var getClassNameMethod = AddMethod(objCls, "GetClassName", ZScriptType.Name, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                if (self?.NativeHost is Entity e && e.Definition != null)
                {
                    var rt = GetRuntime(vm);
                    res[0] = ZScriptValue.FromInt(rt != null ? rt.GetEntityDefNameId(e.Definition) : vm.Program.Names.Intern(e.Definition.Name));
                    return;
                }
                string name = self?.NativeHost is Weapon w && w.Definition != null
                    ? w.Definition.Name
                    : self?.NativeHost is EntityDefinition def
                        ? def.Name
                        : self?.Class.Name ?? "None";
                res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(name));
            });
        getClassNameMethod.IsTransientSafe = true;
        getClassNameMethod.FastKind = ZScriptNativeMethodFastKind.ObjectGetClassName;

        AddMethod(objCls, "GetParentClass", ZScriptType.ForClassRef(objCls), ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { res[0] = ZScriptValue.FromRef(self?.Class.Parent); rc = 1; }).IsTransientSafe = true;

        AddMethod(objCls, "GetDefaultByType", ZScriptType.ForClass(objCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (args.Length == 0) return;
                var rt = GetRuntime(vm);
                if (args[0].RefVal is ZScriptClass cls)
                {
                    res[0] = ZScriptValue.FromRef(rt != null ? rt.GetDefaultObjectForType(cls) : vm.GetDefaultObject(cls));
                    return;
                }
                string name = ReadStringOrName(vm, args[0]);
                if (!string.IsNullOrEmpty(name))
                {
                    if (rt != null)
                        res[0] = ZScriptValue.FromRef(rt.GetDefaultObjectForType(null, name));
                    else if (vm.Program.FindClass(name) is { } found)
                        res[0] = ZScriptValue.FromRef(vm.GetDefaultObject(found));
                }
            }, ("type", ZScriptType.Null, null));

        AddMethod(objCls, "DeltaAngle", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) =>
            {
                double a = args.Length > 0 ? args[0].AsDouble() : 0;
                double b = args.Length > 1 ? args[1].AsDouble() : 0;
                res[0] = ZScriptValue.FromFloat(ZScriptMath.DeltaAngle(a, b));
                rc = 1;
            }, ("a", ZScriptType.Double, null), ("b", ZScriptType.Double, null)).FastKind = ZScriptNativeMethodFastKind.DeltaAngle;

        AddMethod(objCls, "Normalize180", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                res[0] = ZScriptValue.FromFloat(ZScriptMath.Normalize180(args.Length > 0 ? args[0].AsDouble() : 0));
                rc = 1;
            }, ("angle", ZScriptType.Double, null)).FastKind = ZScriptNativeMethodFastKind.Normalize180;

        AddMethod(objCls, "AngleToVector", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) =>
            {
                double deg = args.Length > 0 ? args[0].AsDouble() : 0;
                double len = args.Length > 1 ? args[1].AsDouble() : 1.0;
                double rad = deg * ZScriptMath.DegToRad;
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(Math.Cos(rad) * len, Math.Sin(rad) * len));
                rc = 1;
            }, ("angle", ZScriptType.Double, null), ("length", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(objCls, "RotateVector", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec2 v)
                {
                    double rad = args[1].AsDouble() * ZScriptMath.DegToRad;
                    double c = Math.Cos(rad), s = Math.Sin(rad);
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2(v.X * c - v.Y * s, v.X * s + v.Y * c));
                }
                else
                {
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2());
                }
            }, ("vec", ZScriptType.Vector2, null), ("angle", ZScriptType.Double, null));

        AddMethod(objCls, "VectorAngle", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                double x = args.Length > 0 ? args[0].AsDouble() : 0;
                double y = args.Length > 1 ? args[1].AsDouble() : 0;
                res[0] = ZScriptValue.FromFloat(Math.Atan2(y, x) * ZScriptMath.RadToDeg);
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));

        AddMethod(objCls, "GetCVar", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                var rt = GetRuntime(vm);
                res[0] = rt != null && rt.TryGetCVar(name, out var cv)
                    ? ZScriptValue.FromInt(cv.IntValue)
                    : ZScriptValue.Zero;
            }, ("name", ZScriptType.String, null));

        AddMethod(objCls, "Random", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                int lo = args.Length > 0 ? args[0].AsInt() : 0;
                int hi = args.Length > 1 ? args[1].AsInt() : 255;
                if (hi < lo) (lo, hi) = (hi, lo);
                int r = GetRuntime(vm)?.World.Random.NextByte() ?? Random.Shared.Next(0, 256);
                int range = hi - lo + 1;
                res[0] = ZScriptValue.FromInt(range > 0 ? lo + (r % range) : lo);
                rc = 1;
            }, ("min", ZScriptType.Int, ZScriptValue.FromInt(0)), ("max", ZScriptType.Int, ZScriptValue.FromInt(255)));

        AddMethod(objCls, "FRandom", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                double lo = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double hi = args.Length > 1 ? args[1].AsDouble() : 1.0;
                double t = (GetRuntime(vm)?.World.Random.NextByte() ?? Random.Shared.Next(0, 256)) / 255.0;
                res[0] = ZScriptValue.FromFloat(lo + (hi - lo) * t);
                rc = 1;
            }, ("min", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("max", ZScriptType.Double, ZScriptValue.FromFloat(1)));

        AddMethod(objCls, "ThrowAbortException", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (_, _, args, _, out rc) =>
            {
                rc = 0;
                string msg = args.Length == 0
                    ? "Script aborted"
                    : args.Length == 1
                        ? args[0].AsString()
                        : ZScriptVm.FormatZScriptString(args[0].AsString(), args[1..]);
                throw new ZScriptVmAbortException(msg, ["ThrowAbortException"]);
            }, ("fmt", ZScriptType.String, null));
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

    private static void RegisterThinkerBindings(ZScriptClass thinkerCls)
    {
        RegisterStatNumConstants(thinkerCls.Constants);
        AddMethod(thinkerCls, "Tick", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(thinkerCls, "PostBeginPlay", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(thinkerCls, "BeginPlay", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(thinkerCls, "OnDestroy", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(thinkerCls, "ChangeStatNum", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (self is ZScriptThinker t && args.Length > 0)
                {
                    int newStat = args[0].AsInt();
                    if (t.StatNum != newStat)
                    {
                        t.StatNum = newStat;
                        vm.Thinkers.MarkStatOrderDirty();
                    }
                }
            }, ("stat", ZScriptType.Int, null));
    }

    // =========================================================================
    // Actor Bindings
    // =========================================================================

    private static void RegisterActorBindings(
        ZScriptClass actorCls, ZScriptClass invCls, ZScriptClass weaponCls, ZScriptClass playerPawnCls,
        ZScriptClass sectorCls, ZScriptClass lineCls, ZScriptClass texIdCls, ZScriptClass playerInfoCls,
        ZScriptClass lineTraceDataCls, ZScriptClass spotLightCls)
    {
        // Spatial & Orientation
        AddField(actorCls, "pos", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec3.FromVec3D(e.Position) : new ZScriptVec3()),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec3 v) { e.Position = v.ToVec3D(); e.WakeForTick(); } });

        AddField(actorCls, "vel", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec3.FromVec3D(e.Velocity) : new ZScriptVec3()),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec3 v) { e.Velocity = v.ToVec3D(); e.WakeForTick(); } });

        AddField(actorCls, "angle", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? e.AngleRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    double rad = ZScriptMath.Normalize360(val.AsDouble()) * ZScriptMath.DegToRad;
                    if (e.AngleRadians != rad)
                    {
                        e.EnsureAngleInterpolationCurrent();
                        e.AngleRadians = rad;
                        e.WakeForTick();
                    }
                }
            }).FastKind = ZScriptNativeFieldFastKind.ActorAngle;

        AddField(actorCls, "pitch", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? -e.PitchRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    double rad = -val.AsDouble() * ZScriptMath.DegToRad;
                    if (e.PitchRadians != rad)
                    {
                        e.EnsureAngleInterpolationCurrent();
                        e.PitchRadians = rad;
                        e.WakeForTick();
                    }
                }
            }).FastKind = ZScriptNativeFieldFastKind.ActorPitch;

        AddField(actorCls, "roll", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? e.RollRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    double rad = val.AsDouble() * ZScriptMath.DegToRad;
                    if (e.RollRadians != rad)
                    {
                        e.EnsureAngleInterpolationCurrent();
                        e.RollRadians = rad;
                        e.WakeForTick();
                    }
                }
            });

        AddField(actorCls, "spriteangle", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? e.SpriteAngleRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SpriteAngleRadians = val.AsDouble() * ZScriptMath.DegToRad; });

        AddField(actorCls, "spriterotation", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? e.SpriteRotationRadians * ZScriptMath.RadToDeg : 0.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SpriteRotationRadians = val.AsDouble() * ZScriptMath.DegToRad; });

        AddField(actorCls, "scale", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec2.FromVec2D(e.Scale) : new ZScriptVec2(1, 1)),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec2 v) e.Scale = v.ToVec2D(); });

        AddField(actorCls, "spriteoffset", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec2.FromVec2D(e.SpriteOffset) : new ZScriptVec2()),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec2 v) e.SpriteOffset = v.ToVec2D(); });

        AddField(actorCls, "worldoffset", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? ZScriptVec3.FromVec3D(e.WorldOffset) : new ZScriptVec3()),
            (_, self, val) => { if (GetEntity(self) is Entity e && val.RefVal is ZScriptVec3 v) e.WorldOffset = v.ToVec3D(); });

        AddField(actorCls, "renderflags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.RenderFlags ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.RenderFlags = val.AsInt(); });

        // Core gameplay properties
        AddField(actorCls, "health", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Health ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Health = val.AsInt(); }).FastKind = ZScriptNativeFieldFastKind.ActorHealth;

        AddField(actorCls, "radius", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Radius ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Radius = val.AsDouble(); });

        AddField(actorCls, "height", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Height ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Height = val.AsDouble(); }).FastKind = ZScriptNativeFieldFastKind.ActorHeight;

        AddField(actorCls, "viewheight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Player p ? p.ViewHeight : (GetEntity(self)?.Height ?? 41.0) * 0.75),
            (_, self, val) => { if (GetEntity(self) is Player p) p.ViewHeight = val.AsDouble(); });

        AddField(actorCls, "CameraHeight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Player p ? p.ViewHeight : (GetEntity(self)?.Height ?? 41.0) * 0.5),
            (_, self, val) => { if (GetEntity(self) is Player p) p.ViewHeight = val.AsDouble(); });

        AddField(actorCls, "speed", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.MonsterMovementSpeed ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.MonsterMovementSpeed = val.AsDouble(); });

        AddField(actorCls, "gravity", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Gravity ?? 1.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Gravity = val.AsDouble(); });

        AddField(actorCls, "friction", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Entity e ? (e.ScriptFrictionOverride ?? e.Properties.Friction) : 1.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ScriptFrictionOverride = val.AsDouble(); });

        AddField(actorCls, "waterlevel", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.WaterSubmersionLevel : 0), readOnly: true);

        AddField(actorCls, "painchance", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.PainChance ?? 0), readOnly: true);

        AddField(actorCls, "mass", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.EffectiveMass : 100),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ScriptMassOverride = Math.Max(1, val.AsInt()); });

        AddField(actorCls, "threshold", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Threshold ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Threshold = val.AsInt(); });

        AddField(actorCls, "reactiontime", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.ReactionTime ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ReactionTime = val.AsInt(); });

        AddField(actorCls, "score", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.GetUserVar("__score") : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetUserVar("__score", val.AsInt()); });

        AddField(actorCls, "stamina", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.GetUserVar("__stamina") : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetUserVar("__stamina", val.AsInt()); });

        AddField(actorCls, "accuracy", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.GetUserVar("__accuracy") : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetUserVar("__accuracy", val.AsInt()); });

        AddField(actorCls, "special", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.Special : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Special = (ZDoomLineSpecialType)val.AsInt(); });

        AddField(actorCls, "damage", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (e.ScriptDamageOverride >= 0 ? e.ScriptDamageOverride : e.Properties.Damage.Value) : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ScriptDamageOverride = val.AsInt(); });

        AddField(actorCls, "meleerange", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Properties.MeleeRange ?? 44.0), readOnly: true);

        AddField(actorCls, "maxtargetrange", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.MaxTargetRange ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.MaxTargetRange = val.AsInt(); });

        AddField(actorCls, "alpha", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Alpha ?? 1.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Alpha = (float)val.AsDouble(); });

        AddField(actorCls, "renderstyle", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt((int)(GetEntity(self)?.RenderStyle ?? RenderStyle.Normal)),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.RenderStyle = (RenderStyle)val.AsInt(); });

        AddField(actorCls, "tics", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.GetEffectiveCurrentTick() ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) { e.WakeForTick(); e.FrameState.CurrentTick = val.AsInt(); } });

        AddField(actorCls, "frame", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (e.ScriptFrame >= 0 ? e.ScriptFrame : e.FrameState.Frame.Frame) : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ScriptFrame = val.AsInt(); });

        AddField(actorCls, "sprite", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (e.ScriptSpriteIndex >= 0 ? e.ScriptSpriteIndex : e.FrameState.Frame.SpriteIndex) : 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.ScriptSpriteIndex = val.AsInt(); });

        AddField(actorCls, "movedir", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.MoveDirInt ?? 8),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.MoveDirInt = val.AsInt(); }).FastKind = ZScriptNativeFieldFastKind.ActorMoveDir;

        AddField(actorCls, "curstate", ZScriptType.State, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetEntity(self)?.FrameState.Frame), readOnly: true).FastKind = ZScriptNativeFieldFastKind.ActorCurState;
        AddField(actorCls, "spawnstate", ZScriptType.State, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(GetEntity(self)?.Definition.SpawnState is int idx ? WorldStatic.Frames[idx] : null), readOnly: true).FastKind = ZScriptNativeFieldFastKind.ActorSpawnState;
        AddField(actorCls, "seestate", ZScriptType.State, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(GetEntity(self)?.Definition.SeeState is int idx ? WorldStatic.Frames[idx] : null), readOnly: true).FastKind = ZScriptNativeFieldFastKind.ActorSeeState;
        AddField(actorCls, "meleestate", ZScriptType.State, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(GetEntity(self)?.Definition.MeleeState is int idx ? WorldStatic.Frames[idx] : null), readOnly: true);
        AddField(actorCls, "missilestate", ZScriptType.State, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(GetEntity(self)?.Definition.MissileState is int idx ? WorldStatic.Frames[idx] : null), readOnly: true);

        AddField(actorCls, "friendplayer", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Flags.Friendly() == true ? 1 : 0), readOnly: true);
        AddField(actorCls, "tid", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.ThingId ?? 0), readOnly: true);
        AddField(actorCls, "floorz", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.HighestFloorZ ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.HighestFloorZ = val.AsDouble(); });
        AddField(actorCls, "ceilingz", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.LowestCeilingZ ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.LowestCeilingZ = val.AsDouble(); });

        // Special args[5] array on Actor (used by DynamicLight / Spotlight / special actors)
        AddField(actorCls, "args", ZScriptType.ForArray(ZScriptType.Int), ZScriptScope.Play,
            (_, self) =>
            {
                var arr = new ZScriptArray(ZScriptType.Int, (index, value) =>
                {
                    if (index < 0 || index > 4 || GetEntity(self) is not Entity e)
                        return;

                    var args = e.Args;
                    switch (index)
                    {
                        case 0: args.Arg0 = value.AsInt(); break;
                        case 1: args.Arg1 = value.AsInt(); break;
                        case 2: args.Arg2 = value.AsInt(); break;
                        case 3: args.Arg3 = value.AsInt(); break;
                        case 4: args.Arg4 = value.AsInt(); break;
                    }
                    e.Args = args;
                });
                if (GetEntity(self) is Entity e)
                {
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg0));
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg1));
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg2));
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg3));
                    arr.Push(ZScriptValue.FromInt(e.Args.Arg4));
                }
                else
                {
                    arr.Resize(5);
                }
                return ZScriptValue.FromRef(arr);
            });

        AddField(actorCls, "SpotInnerAngle", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.SpotInnerAngle ?? 12.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SpotInnerAngle = val.AsDouble(); });
        AddField(actorCls, "SpotOuterAngle", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.SpotOuterAngle ?? 26.0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SpotOuterAngle = val.AsDouble(); });

        // Actor pointer references
        AddField(actorCls, "target", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.Target() is Entity t ? GetRuntime(vm)?.GetOrWrapEntity(t) : null),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetTarget(GetEntity(val.RefVal as ZScriptObject)); }).FastKind = ZScriptNativeFieldFastKind.ActorTarget;

        AddField(actorCls, "tracer", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.Tracer() is Entity t ? GetRuntime(vm)?.GetOrWrapEntity(t) : null),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetTracer(GetEntity(val.RefVal as ZScriptObject)); });

        AddField(actorCls, "master", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.Master() is Entity m ? GetRuntime(vm)?.GetOrWrapEntity(m) : null),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.SetMaster(GetEntity(val.RefVal as ZScriptObject)); });

        AddField(actorCls, "cursector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self) is Entity e ? GetRuntime(vm)?.WrapSector(e.Sector) : null), readOnly: true);

        AddField(actorCls, "player", ZScriptType.ForClass(playerInfoCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(GetEntity(self)?.PlayerObj is { } p ? GetRuntime(vm)?.WrapPlayer(p) : null),
            (_, _, _) => { });

        // Actor boolean flags (`bFLAG`)
        AddActorFlagBit(actorCls, "bSOLID", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag2, (e, v) => e.World.PhysicsManager.SetSolidDynamic(e, v));
        AddActorFlagBit(actorCls, "bSPECIAL", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag1, (e, v) => { e.Flags.SetSpecial(v); e.SyncBlockmapPhysicsState(); });
        AddActorFlagBit(actorCls, "bSHOOTABLE", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag3, (e, v) => { e.Flags.SetShootable(v); e.SyncBlockmapPhysicsState(); });
        AddActorFlagBit(actorCls, "bNOSECTOR", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag4, (e, v) => e.Flags.SetNoSector(v));
        AddActorFlagBit(actorCls, "bNOBLOCKMAP", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag5, (e, v) => e.Flags.SetNoBlockmap(v));
        AddActorFlagBit(actorCls, "bAMBUSH", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag6, (e, v) => e.Flags.SetAmbush(v));
        AddActorFlagBit(actorCls, "bNOGRAVITY", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag7, (e, v) => e.Flags.SetNoGravity(v));
        AddActorFlagBit(actorCls, "bDROPOFF", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag8, (e, v) => e.Flags.SetDropoff(v));
        AddActorFlagBit(actorCls, "bPICKUP", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag9, (e, v) => e.Flags.SetPickup(v));
        AddActorFlagBit(actorCls, "bNOCLIP", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag10, (e, v) => e.Flags.SetNoClip(v));
        AddActorFlagBit(actorCls, "bFLOAT", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag12, (e, v) => e.Flags.SetFloat(v));
        AddActorFlagBit(actorCls, "bMISSILE", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag14, (e, v) => e.Flags.SetMissile(v));
        AddActorFlagBit(actorCls, "bDROPPED", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag15, (e, v) => e.Flags.SetDropped(v));
        AddActorFlagBit(actorCls, "bSHADOW", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag16, (e, v) => e.Flags.SetShadow(v));
        AddActorFlagBit(actorCls, "bNOBLOOD", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag17, (e, v) => e.Flags.SetNoBlood(v));
        AddActorFlagBit(actorCls, "bCORPSE", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag19, (e, v) => e.Flags.SetCorpse(v));
        AddActorFlag(actorCls, "bDONTCORPSE", e => e.DontCorpse, (e, v) => e.DontCorpse = v);
        AddActorFlag(actorCls, "bNOEXPLODEFLOOR", e => e.NoExplodeFloor, (e, v) => e.NoExplodeFloor = v);
        AddActorFlag(actorCls, "bCEILINGHUGGER", e => e.CeilingHugger, (e, v) => e.CeilingHugger = v);
        AddActorFlag(actorCls, "bFLOORHUGGER", e => e.FloorHugger, (e, v) => e.FloorHugger = v);
        AddActorFlag(actorCls, "bBOUNCEONCEILINGS", e => e.BounceOnCeilings, (e, v) => { e.BounceOnCeilings = v; e.RefreshZDoomBounceActive(); });
        AddActorFlagBit(actorCls, "bCOUNTKILL", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag21, (e, v) => e.SetCountKillFlag(v));
        AddActorFlagBit(actorCls, "bSKULLFLY", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag22, (e, v) => e.Flags.SetSkullfly(v));
        AddActorFlagBit(actorCls, "bCOUNTITEM", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag20, (e, v) => e.SetCountItemFlag(v));
        AddActorFlagBit(actorCls, "bINVISIBLE", ZScriptNativeFieldFastKind.ActorFlags3Bit, FlagValue.Flag2, (e, v) => e.Flags.SetInvisible(v));
        AddActorFlagBit(actorCls, "bISMONSTER", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag13, (e, v) => e.Flags.SetIsMonster(v));
        AddActorFlagBit(actorCls, "bFRIENDLY", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag14, (e, v) => e.SetFriendlyFlag(v));
        AddActorFlagBit(actorCls, "bDORMANT", ZScriptNativeFieldFastKind.ActorFlags3Bit, FlagValue.Flag20, (e, v) => e.Flags.SetDormant(v));
        AddActorFlagBit(actorCls, "bBRIGHT", ZScriptNativeFieldFastKind.ActorFlags3Bit, FlagValue.Flag4, (e, v) => e.Flags.SetBright(v));
        AddActorFlagBit(actorCls, "bINVULNERABLE", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag12, (e, v) => e.Flags.SetInvulnerable(v));
        AddActorFlag(actorCls, "bNODAMAGE", e => e.ScriptNoDamage, (e, v) => e.ScriptNoDamage = v);
        AddActorFlag(actorCls, "bNOPAIN", e => e.ScriptNoPain, (e, v) => e.ScriptNoPain = v);
        AddActorFlag(actorCls, "bFRIGHTENED", e => e.ScriptFrightened, (e, v) => e.ScriptFrightened = v);
        AddActorFlagBit(actorCls, "bMISSILEMORE", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag28, (e, v) => e.Flags.SetMissileMore(v));
        AddActorFlagBit(actorCls, "bMISSILEEVENMORE", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag29, (e, v) => e.Flags.SetMissileEvenMore(v));
        AddActorFlagBit(actorCls, "bNORADIUSDMG", ZScriptNativeFieldFastKind.ActorFlags2Bit, FlagValue.Flag26, (e, v) => e.Flags.SetNoRadiusDmg(v));
        AddActorFlagBit(actorCls, "bNOTELEPORT", ZScriptNativeFieldFastKind.ActorFlags3Bit, FlagValue.Flag1, (e, v) => e.Flags.SetNoTeleport(v));
        AddActorFlag(actorCls, "bNOINTERACTION",
            e => (e.ZDoomFlags & ZDoomEntityFlags.NoInteraction) != 0 || (e.Flags.NoClip() && e.Flags.NoBlockmap()),
            (e, v) =>
            {
                e.Flags.SetNoClip(v);
                e.Flags.SetNoBlockmap(v);
                e.Flags.SetNoGravity(v);
                SetZDoomFlag(e, ZDoomEntityFlags.NoInteraction, v);
            });
        AddActorFlagBit(actorCls, "bBOSS", ZScriptNativeFieldFastKind.ActorFlags1Bit, FlagValue.Flag25, (e, v) => e.Flags.SetBoss(v));
        AddActorFlag(actorCls, "bNOTIMEFREEZE", e => (e.ZDoomFlags & ZDoomEntityFlags.NoTimeFreeze) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.NoTimeFreeze, v));
        if (actorCls.FieldsByName.TryGetValue("bNOTIMEFREEZE", out var noTimeFreezeField))
        {
            noTimeFreezeField.FastKind = ZScriptNativeFieldFastKind.ActorZDoomFlagBit;
            noTimeFreezeField.FastFlagMask = (int)ZDoomEntityFlags.NoTimeFreeze;
        }
        AddActorFlag(actorCls, "bZDOOMTRANS", _ => false, (_, _) => { });
        AddActorFlag(actorCls, "bMOVEWITHSECTOR", e => (e.ZDoomFlags & ZDoomEntityFlags.MoveWithSector) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.MoveWithSector, v));
        AddActorFlag(actorCls, "bNOBLOCKMONST", e => (e.ZDoomFlags & ZDoomEntityFlags.NoBlockMonst) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.NoBlockMonst, v));
        AddActorFlag(actorCls, "bNOTONAUTOMAP", e => (e.ZDoomFlags & ZDoomEntityFlags.NoAutomap) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.NoAutomap, v));
        AddActorFlag(actorCls, "bNOLIFTDROP", _ => false, (_, _) => { });
        AddActorFlag(actorCls, "bNODAMAGETHRUST", e => (e.ZDoomFlags & ZDoomEntityFlags.NoDamageThrust) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.NoDamageThrust, v));
        AddActorFlag(actorCls, "bDONTTHRUST", e => (e.ZDoomFlags & ZDoomEntityFlags.DontThrust) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.DontThrust, v));
        AddActorFlag(actorCls, "bCANNOTPUSH", e => (e.ZDoomFlags & ZDoomEntityFlags.CannotPush) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.CannotPush, v));
        AddActorFlag(actorCls, "bBLOODSPLATTER", e => (e.ZDoomFlags & ZDoomEntityFlags.BloodSplatter) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.BloodSplatter, v));
        AddActorFlag(actorCls, "bNOICEDEATH", e => (e.ZDoomFlags & ZDoomEntityFlags.NoIceDeath) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.NoIceDeath, v));
        AddActorFlag(actorCls, "bFLOORCLIP", e => (e.ZDoomFlags & ZDoomEntityFlags.FloorClip) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.FloorClip, v));
        AddActorFlag(actorCls, "bDONTRIP", e => (e.ZDoomFlags & ZDoomEntityFlags.DontRip) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.DontRip, v));
        AddActorFlag(actorCls, "bHITTRACER", e => (e.ZDoomFlags & ZDoomEntityFlags.HitTracer) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.HitTracer, v));
        AddActorFlag(actorCls, "bHITMASTER", e => (e.ZDoomFlags & ZDoomEntityFlags.HitMaster) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.HitMaster, v));
        AddActorFlag(actorCls, "bHITTARGET", e => (e.ZDoomFlags & ZDoomEntityFlags.HitTarget) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.HitTarget, v));
        AddActorFlag(actorCls, "bPAINLESS", e => (e.ZDoomFlags & ZDoomEntityFlags.Painless) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.Painless, v));
        AddActorFlag(actorCls, "bFORCEPAIN", e => (e.ZDoomFlags & ZDoomEntityFlags.ForcePain) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.ForcePain, v));
        AddActorFlag(actorCls, "bTHRUGHOST", e => (e.ZDoomFlags & ZDoomEntityFlags.ThruGhost) != 0, (e, v) => SetZDoomFlag(e, ZDoomEntityFlags.ThruGhost, v));
        AddActorFlag(actorCls, "bFLATSPRITE",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.FlatSprite) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.FlatSprite) : (e.RenderFlags & ~(int)ZScriptRenderFlags.FlatSprite),
            wakeOnChange: false);
        AddActorFlag(actorCls, "bWALLSPRITE",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.WallSprite) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.WallSprite) : (e.RenderFlags & ~(int)ZScriptRenderFlags.WallSprite),
            wakeOnChange: false);
        AddActorFlag(actorCls, "bROLLSPRITE",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.RollSprite) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.RollSprite) : (e.RenderFlags & ~(int)ZScriptRenderFlags.RollSprite),
            wakeOnChange: false);
        AddActorFlag(actorCls, "bROLLCENTER",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.RollCenter) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.RollCenter) : (e.RenderFlags & ~(int)ZScriptRenderFlags.RollCenter),
            wakeOnChange: false);
        AddActorFlag(actorCls, "bYFLIP",
            e => (e.RenderFlags & (int)ZScriptRenderFlags.YFlip) != 0,
            (e, v) => e.RenderFlags = v ? (e.RenderFlags | (int)ZScriptRenderFlags.YFlip) : (e.RenderFlags & ~(int)ZScriptRenderFlags.YFlip),
            wakeOnChange: false);
        var interpAnglesField = AddField(actorCls, "bINTERPOLATEANGLES", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.RenderFlags & (int)ZScriptRenderFlags.InterpolateAngles) != 0),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (val.AsBool())
                        e.RenderFlags |= (int)ZScriptRenderFlags.InterpolateAngles;
                    else
                        e.RenderFlags &= ~(int)ZScriptRenderFlags.InterpolateAngles;
                }
            });
        interpAnglesField.FastKind = ZScriptNativeFieldFastKind.ActorRenderFlagBit;
        interpAnglesField.FastFlagMask = (int)ZScriptRenderFlags.InterpolateAngles;

        // Static Actor.GetDefaultByType (returns Actor so Actor fields resolve directly without casts)
        AddMethod(actorCls, "GetDefaultByType", ZScriptType.ForClass(actorCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (args.Length == 0) return;
                var rt = GetRuntime(vm);
                if (args[0].RefVal is ZScriptClass cls)
                {
                    res[0] = ZScriptValue.FromRef(rt != null ? rt.GetDefaultObjectForType(cls) : vm.GetDefaultObject(cls));
                    return;
                }
                string name = ReadStringOrName(vm, args[0]);
                if (!string.IsNullOrEmpty(name))
                {
                    if (rt != null)
                        res[0] = ZScriptValue.FromRef(rt.GetDefaultObjectForType(null, name));
                    else if (vm.Program.FindClass(name) is { } found)
                        res[0] = ZScriptValue.FromRef(vm.GetDefaultObject(found));
                }
            }, ("type", ZScriptType.Null, null));

        // Static Actor.Spawn (also callable unqualified as Spawn(...) inside Actor subclasses)
        AddMethod(actorCls, "Spawn", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string clsName = ReadStringOrName(vm, args[0]);
                var pos = args.Length > 1 && args[1].RefVal is ZScriptVec3 v ? v.ToVec3D() : Vec3D.Zero;
                var entity = rt.World.EntityManager.Create(clsName, pos);
                if (entity != null)
                    res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(entity));
            },
            ("type", ZScriptType.Null, null),
            ("pos", ZScriptType.Vector3, null),
            ("replace", ZScriptType.Int, ZScriptValue.FromInt(0)));

        // Actor metadata & utility methods
        AddMethod(actorCls, "SpawnHealth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetEntity(self) is Entity e
                    ? (e.ScriptSpawnHealthOverride > 0 ? e.ScriptSpawnHealthOverride : e.Properties.Health)
                    : 100);
            });

        AddMethod(actorCls, "GetSpecies", ZScriptType.Name, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                string sp = GetEntity(self)?.GetSpeciesName() ?? "None";
                res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(sp));
            });

        AddMethod(actorCls, "GetDefaultSpeed", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                double spd = 20.0;
                var rt = GetRuntime(vm);
                if (rt != null && args.Length > 0)
                {
                    string name = ReadStringOrName(vm, args[0]);
                    var def = rt.World.EntityManager.DefinitionComposer.GetByName(name);
                    if (def != null)
                        spd = Math.Max(1.0, def.Properties.MissileMovementSpeed > 0 ? def.Properties.MissileMovementSpeed : def.Properties.MonsterMovementSpeed);
                }
                res[0] = ZScriptValue.FromFloat(spd);
            }, ("type", ZScriptType.Null, null));

        AddMethod(actorCls, "ChangeTid", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                    e.World.EntityManager.SetThingId(e, args[0].AsInt());
            }, ("newtid", ZScriptType.Int, null));

        AddMethod(actorCls, "SetShade", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    e.ScriptShadeColor = unchecked((uint)args[0].AsInt());
                    e.HasStencilColor = true;
                }
            }, ("col", ZScriptType.Color, null));

        AddMethod(actorCls, "GoAwayAndDie", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null) return;
                if (GetEntity(self) is Entity e && !e.IsDisposed)
                    e.World.EntityManager.Destroy(e);
                self.IsDestroyed = true;
            });

        AddMethod(actorCls, "Activate", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                    e.Flags.ClearDormant();
            }, ("activator", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "DeActivate", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                    e.Flags.SetDormant();
            }, ("activator", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "ApplyDamageFactors", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int damage = args.Length >= 3 ? args[2].AsInt() : 0;
                var rt = GetRuntime(vm);
                if (rt != null && args.Length >= 3 && damage > 0)
                {
                    string clsName = ReadStringOrName(vm, args[0]);
                    string dmgType = ReadStringOrName(vm, args[1]);
                    var def = !string.IsNullOrEmpty(clsName) ? rt.World.EntityManager.DefinitionComposer.GetByName(clsName) : null;
                    if (def != null)
                    {
                        if (!string.IsNullOrEmpty(dmgType) &&
                            def.Properties.DamageFactors != null &&
                            def.Properties.DamageFactors.TryGetValue(dmgType, out double typedFactor))
                            damage = (int)(damage * typedFactor);
                        if (def.Properties.DamageFactor != 1.0)
                            damage = (int)(damage * def.Properties.DamageFactor);
                    }
                }
                res[0] = ZScriptValue.FromInt(damage);
            }, ("itemcls", ZScriptType.Null, null), ("damagetype", ZScriptType.Null, null), ("damage", ZScriptType.Int, null), ("defdamage", ZScriptType.Int, ZScriptValue.Zero));

        // Position & Transform methods
        AddMethod(actorCls, "SetOrigin", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0 || args[0].RefVal is not ZScriptVec3 v) return;
                bool moving = args.Length > 1 && args[1].AsBool();
                var savedBlockingEntity = e.BlockingEntity;
                int savedBlockingLine = e.BlockingBlockLineIndex;
                var savedScriptBlockingLine = e.ScriptBlockingLine;
                var savedBlockingPlane = e.BlockingSectorPlane;
                var savedBlockingSector3D = e.BlockingSector3D;
                e.UnlinkFromWorld();
                e.Position = v.ToVec3D();
                if (!moving) e.PrevPosition = e.Position;
                e.World.Link(e);
                e.BlockingEntity = savedBlockingEntity;
                e.BlockingBlockLineIndex = savedBlockingLine;
                e.ScriptBlockingLine = savedScriptBlockingLine;
                e.BlockingSectorPlane = savedBlockingPlane;
                e.BlockingSector3D = savedBlockingSector3D;
            }, ("newpos", ZScriptType.Vector3, null), ("moving", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "SetXYZ", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0 && args[0].RefVal is ZScriptVec3 v)
                    e.Position = v.ToVec3D();
            }, ("newpos", ZScriptType.Vector3, null));

        AddMethod(actorCls, "AddZ", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    e.Position.Z += args[0].AsDouble();
                    bool moving = args.Length <= 1 || args[1].AsBool();
                    if (!moving)
                        e.PrevPosition.Z = e.Position.Z;
                }
            }, ("zadd", ZScriptType.Double, null), ("moving", ZScriptType.Bool, ZScriptValue.FromBool(true)));

        AddMethod(actorCls, "InStateSequence", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(
                    args.Length >= 2 &&
                    args[0].RefVal is EntityFrame cur &&
                    args[1].RefVal is EntityFrame baseSt &&
                    baseSt.ContainsInSequence(cur, WorldStatic.Frames));
            }, ("newstate", ZScriptType.State, null), ("basestate", ZScriptType.State, null)).FastKind = ZScriptNativeMethodFastKind.InStateSequence;

        // State control
        AddMethod(actorCls, "ResolveState", ZScriptType.State, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (args.Length == 0) return;
                var targetDef = ResolveStateOwnerDef(vm, self);
                if (targetDef == null) return;
                if (args[0].Kind == ZScriptRegKind.Ref && args[0].RefVal == null) return;
                string label = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(label) || label.Equals("None", StringComparison.OrdinalIgnoreCase)) return;
                if (label.Equals("Null", StringComparison.OrdinalIgnoreCase))
                {
                    res[0] = ZScriptValue.FromRef(WorldStatic.Frames[Constants.NullFrameIndex]);
                    return;
                }
                if (targetDef.States.Labels.TryGetValue(label, out int frameIdx))
                    res[0] = ZScriptValue.FromRef(WorldStatic.Frames[frameIdx]);
            }, ("label", ZScriptType.Null, null));

        AddMethod(actorCls, "FindState", ZScriptType.State, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var targetDef = ResolveStateOwnerDef(vm, self);
                if (targetDef == null || args.Length == 0) return;
                string label = ReadStringOrName(vm, args[0]);
                if (targetDef.States.Labels.TryGetValue(label, out int frameIdx))
                    res[0] = ZScriptValue.FromRef(WorldStatic.Frames[frameIdx]);
            }, ("label", ZScriptType.Null, null));

        AddMethod(actorCls, "SetState", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0 && args[0].RefVal is EntityFrame ef)
                {
                    e.FrameState.SetState(e, ef);
                    res[0] = ZScriptValue.FromBool(true);
                }
                else
                {
                    res[0] = ZScriptValue.FromBool(false);
                }
            }, ("st", ZScriptType.State, null), ("nofunction", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "SetStateLabel", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    string label = ReadStringOrName(vm, args[0]);
                    res[0] = ZScriptValue.FromBool(e.FrameState.SetState(e, e.Definition, label, warn: false));
                }
                else
                {
                    res[0] = ZScriptValue.FromBool(false);
                }
            }, ("label", ZScriptType.Null, null));

        // Distance & Angle math
        AddMethod(actorCls, "Distance2D", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromFloat(a.Position.XY.Distance(b.Position.XY));
                else
                    res[0] = ZScriptValue.FromFloat(0.0);
            }, ("other", ZScriptType.ForClass(actorCls), null)).IsTransientSafe = true;

        AddMethod(actorCls, "Distance3D", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromFloat(a.Position.Distance(b.Position));
                else
                    res[0] = ZScriptValue.FromFloat(0.0);
            }, ("other", ZScriptType.ForClass(actorCls), null)).IsTransientSafe = true;

        AddMethod(actorCls, "AngleTo", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromFloat(a.Position.Angle(b.Position) * ZScriptMath.RadToDeg);
                else
                    res[0] = ZScriptValue.FromFloat(0.0);
            }, ("other", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "PitchTo", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    double zOfs = args.Length > 1 ? args[1].AsDouble() : 0.0;
                    double targetZOfs = args.Length > 2 ? args[2].AsDouble() : 0.0;
                    double dx = b.Position.X - a.Position.X;
                    double dy = b.Position.Y - a.Position.Y;
                    double dz = (b.Position.Z + targetZOfs) - (a.Position.Z + zOfs);
                    double dist2D = Math.Sqrt(dx * dx + dy * dy);
                    res[0] = ZScriptValue.FromFloat(-Math.Atan2(dz, dist2D) * ZScriptMath.RadToDeg);
                }
                else
                {
                    res[0] = ZScriptValue.FromFloat(0.0);
                }
            }, ("other", ZScriptType.ForClass(actorCls), null), ("zofs", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("targetzofs", ZScriptType.Double, ZScriptValue.FromFloat(0)));

        AddMethod(actorCls, "Vec2To", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2(b.Position.X - a.Position.X, b.Position.Y - a.Position.Y));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2());
            }, ("other", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "Vec3To", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3(b.Position.X - a.Position.X, b.Position.Y - a.Position.Y, b.Position.Z - a.Position.Z));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3());
            }, ("other", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "VelFromAngle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double spd = args.Length > 0 ? args[0].AsDouble() : e.MonsterMovementSpeed;
                double angRad = args.Length > 1 ? args[1].AsDouble() * ZScriptMath.DegToRad : e.AngleRadians;
                e.Velocity.X = Math.Cos(angRad) * spd;
                e.Velocity.Y = Math.Sin(angRad) * spd;
                e.WakeForTick();
            }, ("speed", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0)));

        AddMethod(actorCls, "CheckSight", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromBool(a.World.CheckLineOfSight(a, b));
                else
                    res[0] = ZScriptValue.FromBool(false);
            }, ("other", ZScriptType.ForClass(actorCls), null)).IsTransientSafe = true;

        // FLineTraceData struct fields + Actor.LineTrace
        AddScriptStructField(lineTraceDataCls, "HitType", ZScriptType.Int);
        AddScriptStructField(lineTraceDataCls, "HitActor", ZScriptType.ForClass(actorCls));
        AddScriptStructField(lineTraceDataCls, "HitLocation", ZScriptType.Vector3);
        AddScriptStructField(lineTraceDataCls, "HitDir", ZScriptType.Vector3);
        AddScriptStructField(lineTraceDataCls, "Distance", ZScriptType.Double);
        AddScriptStructField(lineTraceDataCls, "HitLine", ZScriptType.ForClass(lineCls));
        AddScriptStructField(lineTraceDataCls, "HitSector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(lineTraceDataCls, "LineSide", ZScriptType.Int);
        AddScriptStructField(lineTraceDataCls, "LinePart", ZScriptType.Int);
        AddScriptStructField(lineTraceDataCls, "HitTexture", ZScriptType.ForClass(texIdCls));

        AddMethod(actorCls, "LineTrace", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Entity e || args.Length < 2) return;
                double angRad = args[0].AsDouble() * ZScriptMath.DegToRad;
                double dist = Math.Max(0.0, args[1].AsDouble());
                double pitchRad = args.Length > 2 ? -args[2].AsDouble() * ZScriptMath.DegToRad : 0.0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                double offsetZ = args.Length > 4 ? args[4].AsDouble() : 0.0;
                double offsetFwd = args.Length > 5 ? args[5].AsDouble() : 0.0;
                double offsetSide = args.Length > 6 ? args[6].AsDouble() : 0.0;
                var td = args.Length > 7 ? args[7].RefVal as ZScriptObject : null;

                double ca = Math.Cos(angRad), sa = Math.Sin(angRad);
                Vec3D start = (flags & 64) != 0 // TRF_ABSPOSITION
                    ? new Vec3D(offsetFwd, offsetSide, offsetZ)
                    : ((flags & 128) != 0 // TRF_ABSOFFSET
                        ? new Vec3D(e.Position.X + offsetFwd, e.Position.Y + offsetSide, e.Position.Z + offsetZ)
                        : new Vec3D(e.Position.X + ca * offsetFwd + sa * offsetSide, e.Position.Y + sa * offsetFwd - ca * offsetSide, e.Position.Z + offsetZ));
                Vec3D dir = Vec3D.UnitSphere(angRad, pitchRad);
                var trace = ExecuteWorldTrace(e.World, e, start, dir, dist, flags);

                if (td != null)
                {
                    var rt = GetRuntime(vm);
                    SetStructField(td, "HitType", ZScriptValue.FromInt(trace.HitType));
                    SetStructField(td, "HitActor", trace.HitActor != null && rt != null ? ZScriptValue.FromRef(rt.GetOrWrapEntity(trace.HitActor)) : ZScriptValue.Null);
                    SetStructField(td, "HitLocation", ZScriptValue.FromRef(ZScriptVec3.FromVec3D(trace.HitPos)));
                    SetStructField(td, "HitDir", ZScriptValue.FromRef(ZScriptVec3.FromVec3D(dir)));
                    SetStructField(td, "Distance", ZScriptValue.FromFloat(trace.Distance));
                    SetStructField(td, "HitLine", trace.HitLine != null && rt != null ? ZScriptValue.FromRef(rt.WrapLine(trace.HitLine)) : ZScriptValue.Null);
                    SetStructField(td, "HitSector", trace.HitSector != null && rt != null ? ZScriptValue.FromRef(rt.WrapSector(trace.HitSector)) : ZScriptValue.Null);
                    SetStructField(td, "LineSide", ZScriptValue.FromInt(trace.LineSide));
                    SetStructField(td, "LinePart", ZScriptValue.FromInt(trace.LinePart));
                    SetStructField(td, "Hit3DFloor", trace.Hit3DFloorObj != null && rt != null ? ZScriptValue.FromRef(rt.WrapSector3D(trace.Hit3DFloorObj)) : ZScriptValue.Null);
                    SetStructField(td, "HitTexture", rt != null ? ZScriptValue.FromRef(rt.CreateTextureId(trace.HitTexture)) : ZScriptValue.Null);
                }

                res[0] = ZScriptValue.FromBool(trace.HitType != 0);
            },
            ("angle", ZScriptType.Double, null), ("distance", ZScriptType.Double, null), ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)), ("offsetz", ZScriptType.Double, ZScriptValue.FromFloat(0)),
            ("offsetforward", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("offsetside", ZScriptType.Double, ZScriptValue.FromFloat(0)),
            ("data", ZScriptType.ForClass(lineTraceDataCls), null));

        // =====================================================================
        // Action Functions (full ZScript + Doom EXP coverage)
        // =====================================================================

        AddMethod(actorCls, "A_Look", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, _, _, out rc) => { rc = 0; if (GetEntity(self) is Entity e) EntityActionFunctions.A_Look(e); });

        AddMethod(actorCls, "A_Chase", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                if (args.Length == 0)
                {
                    EntityActionFunctions.A_Chase(e);
                    return;
                }

                string? meleeArg = ResolveStateLabelArg(vm, args[0]);
                string? missileArg = args.Length > 1 ? ResolveStateLabelArg(vm, args[1]) : "_a_chase_default";
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                EntityActionFunctions.A_Chase(e, meleeArg, missileArg, flags);
            },
            ("melee", ZScriptType.Null, ZScriptValue.FromString("_a_chase_default")),
            ("missile", ZScriptType.Null, ZScriptValue.FromString("_a_chase_default")),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_Wander", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int flags = args.Length > 0 ? args[0].AsInt() : 0;
                EntityActionFunctions.A_Wander(e, flags);
            },
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_FaceTarget", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double maxTurn = args.Length > 0 ? args[0].AsDouble() * ZScriptMath.DegToRad : 0.0;
                double maxPitch = args.Length > 1 ? args[1].AsDouble() * ZScriptMath.DegToRad : 270.0 * ZScriptMath.DegToRad;
                double angOfs = args.Length > 2 ? args[2].AsDouble() * ZScriptMath.DegToRad : 0.0;
                double pitchOfs = args.Length > 3 ? -args[3].AsDouble() * ZScriptMath.DegToRad : 0.0;
                EntityActionFunctions.FaceTarget(e, maxTurn, maxPitch, angOfs, pitchOfs);
            });

        AddMethod(actorCls, "A_SetAngle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                double rad = ZScriptMath.Normalize360(args[0].AsDouble()) * ZScriptMath.DegToRad;
                int flags = args.Length > 1 ? args[1].AsInt() : 0;
                e.SetInterpolatedAngle(rad, interpolate: (flags & 1) != 0);
            }, ("angle", ZScriptType.Double, null), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0))).FastKind = ZScriptNativeMethodFastKind.ActorSetAngle;

        AddMethod(actorCls, "A_SetPitch", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                double rad = -args[0].AsDouble() * ZScriptMath.DegToRad;
                int flags = args.Length > 1 ? args[1].AsInt() : 0;
                bool interp = (flags & 1) != 0;   // SPF_INTERPOLATE
                bool clamp = (flags & 2) != 0;    // SPF_FORCECLAMP
                if (e is Player p)
                {
                    p.SetScriptPitch(rad, interp, clamp);
                }
                else
                {
                    if (clamp) rad = Math.Clamp(rad, -1.55, 1.55);
                    e.SetInterpolatedPitch(rad, interp);
                }
            }, ("pitch", ZScriptType.Double, null), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0))).FastKind = ZScriptNativeMethodFastKind.ActorSetPitch;

        AddMethod(actorCls, "A_SetRoll", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                double rad = args[0].AsDouble() * ZScriptMath.DegToRad;
                int flags = args.Length > 1 ? args[1].AsInt() : 0;
                e.SetInterpolatedRoll(rad, interpolate: (flags & 1) != 0);
            }, ("roll", ZScriptType.Double, null), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_SetScale", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                double sx = args[0].AsDouble();
                double sy = args.Length > 1 ? args[1].AsDouble() : 0.0;
                if (sy == 0.0)
                    sy = sx;
                e.Scale = new Vec2D(sx, sy);
            }, ("scalex", ZScriptType.Double, null), ("scaley", ZScriptType.Double, ZScriptValue.FromFloat(0)));

        AddMethod(actorCls, "A_SetSize", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Entity e) return;
                if (args.Length > 0 && args[0].AsDouble() >= 0) e.Radius = args[0].AsDouble();
                if (args.Length > 1 && args[1].AsDouble() >= 0) e.Height = args[1].AsDouble();
                res[0] = ZScriptValue.FromBool(true);
            }, ("newradius", ZScriptType.Double, ZScriptValue.FromFloat(-1)), ("newheight", ZScriptType.Double, ZScriptValue.FromFloat(-1)), ("testpos", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_SetHealth", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                    e.Health = args[0].AsInt();
            }, ("health", ZScriptType.Int, null), ("ptr", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_SetTics", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                    e.FrameState.SetTics(args[0].AsInt());
            }, ("tics", ZScriptType.Int, null));

        AddMethod(actorCls, "A_SetRenderStyle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                if (args.Length > 0) e.Alpha = (float)args[0].AsDouble();
                if (args.Length > 1) e.RenderStyle = (RenderStyle)args[1].AsInt();
            }, ("alpha", ZScriptType.Double, null), ("style", ZScriptType.Int, null));

        AddMethod(actorCls, "GetRenderStyle", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)e.RenderStyle : (int)RenderStyle.Normal);
            });

        AddMethod(actorCls, "CheckLocalView", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var e = GetEntity(self);
                bool isLocal = e != null && rt != null &&
                    (ReferenceEquals(e, rt.World.GetCameraPlayer()) || ReferenceEquals(e, rt.World.Player));
                res[0] = ZScriptValue.FromBool(isLocal);
            }, ("consoleplayer", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        AddMethod(actorCls, "Vec2Offset", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double dx = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double dy = args.Length > 1 ? args[1].AsDouble() : 0.0;
                res[0] = ZScriptValue.FromRef(e != null ? new ZScriptVec2(e.Position.X + dx, e.Position.Y + dy) : new ZScriptVec2(dx, dy));
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "Vec3Offset", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double dx = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double dy = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double dz = args.Length > 2 ? args[2].AsDouble() : 0.0;
                res[0] = ZScriptValue.FromRef(e != null
                    ? new ZScriptVec3(e.Position.X + dx, e.Position.Y + dy, e.Position.Z + dz)
                    : new ZScriptVec3(dx, dy, dz));
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("z", ZScriptType.Double, null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "Vec3Angle", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double length = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double angleDeg = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double dz = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double rad = angleDeg * ZScriptMath.DegToRad;
                double ox = Math.Cos(rad) * length;
                double oy = Math.Sin(rad) * length;
                res[0] = ZScriptValue.FromRef(e != null
                    ? new ZScriptVec3(e.Position.X + ox, e.Position.Y + oy, e.Position.Z + dz)
                    : new ZScriptVec3(ox, oy, dz));
            }, ("length", ZScriptType.Double, null), ("angle", ZScriptType.Double, null), ("z", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_SetTranslucent", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                if (args.Length > 0) e.Alpha = (float)Math.Clamp(args[0].AsDouble(), 0.0, 1.0);
                int mode = args.Length > 1 ? args[1].AsInt() : 0;
                e.RenderStyle = mode == 1 ? RenderStyle.Add : mode == 2 ? RenderStyle.Fuzzy : RenderStyle.Translucent;
            }, ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(0.5)), ("mode", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_FadeIn", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                {
                    float step = args.Length > 0 ? (float)args[0].AsDouble() : 0.1f;
                    e.Alpha = Math.Min(1.0f, e.Alpha + step);
                }
            }, ("reduce", ZScriptType.Double, ZScriptValue.FromFloat(0.1)), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_FadeOut", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                {
                    float step = args.Length > 0 ? (float)args[0].AsDouble() : 0.1f;
                    e.Alpha = Math.Max(0.0f, e.Alpha - step);
                    if (e.Alpha <= 0.0f)
                        e.World.EntityManager.Destroy(e);
                }
            }, ("reduce", ZScriptType.Double, ZScriptValue.FromFloat(0.1)), ("flags", ZScriptType.Int, ZScriptValue.FromInt(1)));

        AddMethod(actorCls, "A_ChangeLinkFlags", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int blockmap = args.Length > 0 ? args[0].AsInt() : -1;
                int sector = args.Length > 1 ? args[1].AsInt() : -1;
                if (blockmap >= 0) e.Flags.SetNoBlockmap(blockmap != 0);
                if (sector >= 0) e.Flags.SetNoSector(sector != 0);
            }, ("blockmap", ZScriptType.Int, ZScriptValue.FromInt(-1)), ("sector", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        AddMethod(actorCls, "GetSpriteIndex", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int idx = -1;
                if (args.Length > 0 && GetRuntime(vm) is { } rt)
                {
                    string name = ReadStringOrName(vm, args[0]);
                    if (!string.IsNullOrEmpty(name))
                        idx = rt.World.ArchiveCollection.EntityFrameTable.GetSpriteIndex(name);
                }
                res[0] = ZScriptValue.FromInt(idx);
            }, ("name", ZScriptType.Null, null));

        AddMethod(actorCls, "IsFrozen", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(GetEntity(self)?.IsFrozen() == true); }).FastKind = ZScriptNativeMethodFastKind.ActorIsFrozen;

        AddMethod(actorCls, "InStateSequence", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(
                    args.Length >= 2 &&
                    args[0].RefVal is EntityFrame cur &&
                    args[1].RefVal is EntityFrame baseState &&
                    baseState.ContainsInSequence(cur, WorldStatic.Frames));
            }, ("newstate", ZScriptType.State, null), ("basestate", ZScriptType.State, null)).FastKind = ZScriptNativeMethodFastKind.InStateSequence;

        AddMethod(actorCls, "A_FaceMovementDirection", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && (Math.Abs(e.Velocity.X) > 1e-6 || Math.Abs(e.Velocity.Y) > 1e-6))
                    e.AngleRadians = Math.Atan2(e.Velocity.Y, e.Velocity.X);
            });

        AddMethod(actorCls, "A_SposAttackUseAtkSound", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && EntityActionFunctions.Find("A_SPosAttack") is { } fn)
                    fn(e);
            });

        AddMethod(actorCls, "A_IceGuyDie", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && !e.IsDisposed)
                {
                    EntityActionFunctions.Find("A_NoBlocking")?.Invoke(e);
                    // Spawn crisp ice shatter particles across actor bounds
                    var rng = e.World.Random;
                    Vec3F iceColor = new(0.62f, 0.88f, 1.0f);
                    for (int i = 0; i < 18; i++)
                    {
                        float ox = ((rng.NextByte() / 255f) * 2f - 1f) * (float)Math.Max(8.0, e.Radius);
                        float oy = ((rng.NextByte() / 255f) * 2f - 1f) * (float)Math.Max(8.0, e.Radius);
                        float oz = (rng.NextByte() / 255f) * (float)Math.Max(16.0, e.Height);
                        Vec3F pos = new((float)e.Position.X + ox, (float)e.Position.Y + oy, (float)e.Position.Z + oz);
                        Vec3F vel = new(ox * 0.25f, oy * 0.25f, 1.5f + (rng.NextByte() / 255f) * 4.5f);
                        e.World.Particles.Spawn(pos, vel, new Vec3F(0f, 0f, -0.35f), iceColor, 4.5f, -0.08f, 0.95f, 0.03f, 28, fullbright: true, noTimeFreeze: false);
                    }
                    e.World.EntityManager.Destroy(e);
                }
            });

        AddMethod(actorCls, "A_Die", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed) return;
                string dmgType = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                if (dmgType.Equals("none", StringComparison.OrdinalIgnoreCase))
                    dmgType = string.Empty;
                e.ScriptNoDamage = false;
                e.KillWithDamageType(e.Target() ?? e, dmgType);
            }, ("damagetype", ZScriptType.Null, ZScriptValue.FromString("none")));

        AddMethod(actorCls, "A_DamageSelf", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    string dmgType = args.Length > 1 ? ReadStringOrName(vm, args[1]) : string.Empty;
                    if (dmgType.Equals("None", StringComparison.OrdinalIgnoreCase))
                        dmgType = string.Empty;
                    e.World.DamageEntity(e, e, args[0].AsInt(), DamageType.Normal, customDamageType: dmgType);
                }
            }, ("amount", ZScriptType.Int, null), ("damagetype", ZScriptType.Null, null), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_ChangeVelocity", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double x = args.Length > 0 ? args[0].AsDouble() : 0;
                double y = args.Length > 1 ? args[1].AsDouble() : 0;
                double z = args.Length > 2 ? args[2].AsDouble() : 0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                if ((flags & 1) != 0)
                {
                    double ca = Math.Cos(e.AngleRadians), sa = Math.Sin(e.AngleRadians);
                    (x, y) = (x * ca - y * sa, x * sa + y * ca);
                }
                if ((flags & 2) != 0) e.Velocity = new Vec3D(x, y, z);
                else e.Velocity += new Vec3D(x, y, z);
                e.WakeForTick();
            }, ("x", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("y", ZScriptType.Double, ZScriptValue.FromFloat(0)),
               ("z", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_ScaleVelocity", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    e.Velocity *= args[0].AsDouble();
                    e.WakeForTick();
                }
            }, ("scale", ZScriptType.Double, null));

        AddMethod(actorCls, "A_StartSound", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                string snd = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(snd)) return;
                int channel = args.Length > 1 ? args[1].AsInt() : 4;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                float vol = args.Length > 3 ? (float)args[3].AsDouble() : 1.0f;
                double attn = args.Length > 4 ? args[4].AsDouble() : 1.0;
                float pitch = args.Length > 5 ? (float)args[5].AsDouble() : 0.0f;
                bool looping = (flags & (256 | 4096)) != 0;
                bool overlap = (flags & (512 | 8192)) != 0;
                bool noStop = (flags & 16384) != 0;
                Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                    e, snd, channel, vol,
                    attn <= 0.0001 ? Helion.Audio.Attenuation.None : Helion.Audio.Attenuation.Default,
                    loop: looping, attenuationFactor: (float)Math.Max(0.01, attn),
                    pitch: pitch > 0f ? pitch : 1.0f, noStop: noStop, overlap: overlap, stripChannelFlags: false);
            },
            ("whattoplay", ZScriptType.Null, null),
            ("slot", ZScriptType.Int, ZScriptValue.FromInt(4)),
            ("flags", ZScriptType.Int, ZScriptValue.Zero),
            ("volume", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("attenuation", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("startTime", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "A_PlaySound", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length == 0) return;
                string snd = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(snd)) return;
                int channel = args.Length > 1 ? args[1].AsInt() : 4;
                float vol = args.Length > 2 ? (float)args[2].AsDouble() : 1.0f;
                bool looping = args.Length > 3 && args[3].AsBool();
                double attn = args.Length > 4 ? args[4].AsDouble() : 1.0;
                float pitch = args.Length > 6 ? (float)args[6].AsDouble() : 0.0f;
                Helion.World.Entities.Definition.States.EntityActionFunctions.PlaySoundByName(
                    e, snd, channel, vol,
                    attn <= 0.0001 ? Helion.Audio.Attenuation.None : Helion.Audio.Attenuation.Default,
                    loop: looping, attenuationFactor: (float)Math.Max(0.01, attn),
                    pitch: pitch > 0f ? pitch : 1.0f, stripChannelFlags: true);
            },
            ("whattoplay", ZScriptType.Null, ZScriptValue.FromString("weapons/pistol")),
            ("slot", ZScriptType.Int, ZScriptValue.FromInt(4)),
            ("volume", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("looping", ZScriptType.Bool, ZScriptValue.Zero),
            ("attenuation", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
            ("local", ZScriptType.Bool, ZScriptValue.Zero),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "A_StopSound", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int slot = args.Length > 0 ? args[0].AsInt() : 2; // CHAN_VOICE default
                if (slot < 0) slot = 0;
                WorldStatic.SoundManager.StopSoundBySource(e, slot, string.Empty);
            }, ("slot", ZScriptType.Int, ZScriptValue.FromInt(2)));

        AddMethod(actorCls, "A_StopAllSounds", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                WorldStatic.SoundManager.StopAllSoundsBySource(e);
            });

        AddMethod(actorCls, "A_SoundVolume", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length < 2) return;
                int channel = Math.Max(0, args[0].AsInt());
                float vol = (float)Math.Clamp(args[1].AsDouble(), 0.0, 1.0);
                WorldStatic.SoundManager.SetSoundVolumeBySource(e, channel, vol);
            }, ("channel", ZScriptType.Int, ZScriptValue.FromInt(4)), ("volume", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(actorCls, "A_SoundPitch", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || args.Length < 2) return;
                int channel = Math.Max(0, args[0].AsInt());
                float pitch = (float)Math.Clamp(args[1].AsDouble(), 0.05, 8.0);
                WorldStatic.SoundManager.SetSoundPitchBySource(e, channel, pitch);
            }, ("channel", ZScriptType.Int, ZScriptValue.FromInt(4)), ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(actorCls, "IsActorPlayingSound", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is not Entity e)
                {
                    res[0] = ZScriptValue.Zero;
                    return;
                }
                int channel = args.Length > 0 ? Math.Max(0, args[0].AsInt()) : 0;
                string? snd = args.Length > 1 ? ReadStringOrName(vm, args[1]) : null;
                if (string.IsNullOrEmpty(snd))
                    snd = null;
                res[0] = ZScriptValue.FromBool(WorldStatic.SoundManager.IsSourcePlayingSound(e, channel, snd));
            }, ("channel", ZScriptType.Int, ZScriptValue.Zero), ("snd", ZScriptType.Null, null));

        AddMethod(actorCls, "A_Explode", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int dmg = args.Length > 0 ? args[0].AsInt() : -1;
                int dist = args.Length > 1 ? args[1].AsInt() : -1;
                int flags = args.Length > 2 ? args[2].AsInt() : 1; // XF_HURTSOURCE
                bool alert = args.Length > 3 && args[3].AsBool();
                int fullDmgDist = args.Length > 4 ? Math.Max(0, args[4].AsInt()) : 0;
                string? dmgType = args.Length > 8 ? ReadStringOrName(vm, args[8]) : null;
                if (string.IsNullOrWhiteSpace(dmgType) || dmgType.Equals("none", StringComparison.OrdinalIgnoreCase))
                    dmgType = null;
                Helion.World.Entities.Definition.States.EntityActionFunctions.ExecuteExplode(
                    e, dmg, dist, flags, alert, fullDmgDist, useZDoomFalloff: true, customDamageType: dmgType);
            },
            ("damage", ZScriptType.Int, ZScriptValue.FromInt(-1)),
            ("distance", ZScriptType.Int, ZScriptValue.FromInt(-1)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(1)),
            ("alert", ZScriptType.Bool, ZScriptValue.FromBool(false)),
            ("fulldamagedistance", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("nails", ZScriptType.Int, ZScriptValue.Zero),
            ("naildamage", ZScriptType.Int, ZScriptValue.FromInt(10)),
            ("pufftype", ZScriptType.Null, ZScriptValue.FromString("BulletPuff")),
            ("damagetype", ZScriptType.Null, ZScriptValue.FromString("none")));

        AddMethod(actorCls, "A_RadiusThrust", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double force = args.Length > 0 ? args[0].AsDouble() : 128.0;
                double dist = args.Length > 1 ? args[1].AsDouble() : 128.0;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                if (dist <= 0) return;
                double rSq = dist * dist;
                int checkCounter = ++WorldStatic.CheckCounter;
                var blockmap = e.World.Blockmap;
                var dataEntities = e.World.DataCache.Entities;
                var it = blockmap.CreateBoxIteration(e.Position.X, e.Position.Y, dist);
                for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
                {
                    for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
                    {
                        ref var block = ref blockmap.Entities[by * it.Width + bx];
                        for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                        {
                            var other = dataEntities[block.EntityIndices[i]];
                            if (other.BlockmapCount == checkCounter) continue;
                            other.BlockmapCount = checkCounter;
                            if (other == e || other.IsDisposed || !other.Flags.Shootable()) continue;
                            double dx = other.Position.X - e.Position.X;
                            double dy = other.Position.Y - e.Position.Y;
                            double dSq = dx * dx + dy * dy;
                            if (dSq > rSq || dSq < 1e-6) continue;
                            double d = Math.Sqrt(dSq);
                            double mag = Math.Min(30.0, force / Math.Max(1.0, other.Properties.Mass) * (1.0 - d / Math.Max(1.0, dist)));
                            other.Velocity.X += (dx / d) * mag;
                            other.Velocity.Y += (dy / d) * mag;
                            if ((flags & 8) != 0) // RTF_THRUSTZ
                                other.Velocity.Z += Math.Min(16.0, mag * 0.5);
                            other.WakeForTick();
                        }
                    }
                }
            });

        AddMethod(actorCls, "A_SpawnItem", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;
                string type = ReadStringOrName(vm, args[0]);
                double dist = args.Length > 1 ? args[1].AsDouble() : 0;
                double zheight = args.Length > 2 ? args[2].AsDouble() : 0;
                bool transferTranslation = args.Length > 4 && args[4].AsBool();
                var pos = new Vec3D(e.Position.X + Math.Cos(e.AngleRadians) * dist, e.Position.Y + Math.Sin(e.AngleRadians) * dist, e.Position.Z + zheight);
                var spawned = rt.World.EntityManager.Create(type, pos, beforeInit: s =>
                {
                    if (!e.IsDisposed)
                    {
                        s.AngleRadians = e.AngleRadians;
                        s.PrevAngleRadians = e.AngleRadians;
                        s.SetMaster(e);
                        s.SetOwner(Helion.World.Entities.Definition.States.EntityActionFunctions.ResolveOriginator(e.Owner()) ?? e);
                        if (transferTranslation)
                        {
                            s.Properties.ColormapIndex = e.Properties.ColormapIndex;
                            s.ScriptTranslation = e.ScriptTranslation;
                        }
                    }
                });
                if (spawned != null && !spawned.IsDisposed)
                    res[0] = ZScriptValue.FromBool(true);
            },
            ("item", ZScriptType.Null, null),
            ("distance", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("zheight", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("useammo", ZScriptType.Bool, ZScriptValue.FromBool(true)),
            ("transfer_translation", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_DropItem", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;
                int amount = args.Length > 1 ? args[1].AsInt() : -1;
                int chance = args.Length > 2 ? args[2].AsInt() : 256;
                if (chance < 256 && (chance <= 0 || rt.World.Random.NextByte() >= chance)) return;
                string type = ReadStringOrName(vm, args[0]);
                var def = rt.World.EntityManager.DefinitionComposer.GetByName(type);
                if (def == null) return;
                var pos = e.Position;
                bool toss = !def.Flags.IsMonster() && !WorldStatic.NoTossDrops;
                if (toss)
                    pos.Z += Math.Min(16.0, e.Height * 0.5);
                var spawned = rt.World.EntityManager.Create(def, pos, 0, e.AngleRadians, 0, default, beforeInit: s =>
                {
                    if (amount > 0)
                        s.ScriptDropAmount = amount;
                    if (!def.Flags.IsMonster())
                    {
                        s.Flags.SetDropped();
                        if (toss)
                        {
                            s.Velocity.X = (rt.World.Random.NextByte() - 128) / 128.0;
                            s.Velocity.Y = (rt.World.Random.NextByte() - 128) / 128.0;
                            s.Velocity.Z = 5.0 + (rt.World.Random.NextByte() % 4);
                        }
                    }
                    s.SetOwner(e);
                });
                if (spawned != null && !spawned.IsDisposed)
                    res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(spawned));
            },
            ("item", ZScriptType.Null, null),
            ("dropamount", ZScriptType.Int, ZScriptValue.FromInt(-1)),
            ("chance", ZScriptType.Int, ZScriptValue.FromInt(256)));

        AddMultiReturnMethod(actorCls, "A_SpawnItemEx", [ZScriptType.Bool, ZScriptType.ForClass(actorCls)], ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 2;
                res[0] = ZScriptValue.FromBool(false);
                res[1] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;
                int failchance = args.Length > 9 ? args[9].AsInt() : 0;
                if (failchance > 0 && rt.World.Random.NextByte() < failchance) return;
                string type = ReadStringOrName(vm, args[0]);
                double xofs = args.Length > 1 ? args[1].AsDouble() : 0;
                double yofs = args.Length > 2 ? args[2].AsDouble() : 0;
                double zofs = args.Length > 3 ? args[3].AsDouble() : 0;
                double xvel = args.Length > 4 ? args[4].AsDouble() : 0;
                double yvel = args.Length > 5 ? args[5].AsDouble() : 0;
                double zvel = args.Length > 6 ? args[6].AsDouble() : 0;
                double angDeg = args.Length > 7 ? args[7].AsDouble() : 0;
                int flags = args.Length > 8 ? args[8].AsInt() : 0;
                int tid = args.Length > 10 ? args[10].AsInt() : 0;

                double spawnAng = (flags & 4) != 0 ? angDeg * ZScriptMath.DegToRad : e.AngleRadians + angDeg * ZScriptMath.DegToRad;
                Vec3D pos;
                if ((flags & 2) != 0) // SXF_ABSOLUTEPOSITION: unrotated offset from caller
                {
                    pos = new Vec3D(e.Position.X + xofs, e.Position.Y + yofs, e.Position.Z + zofs);
                }
                else
                {
                    double ca = Math.Cos(spawnAng), sa = Math.Sin(spawnAng);
                    pos = new Vec3D(e.Position.X + xofs * ca + yofs * sa, e.Position.Y + xofs * sa - yofs * ca, e.Position.Z + zofs);
                }

                var def = rt.World.EntityManager.DefinitionComposer.GetByName(type);
                if (def == null) return;

                var spawned = rt.World.EntityManager.Create(def, pos, 0, spawnAng, tid, default, beforeInit: s =>
                {
                    s.AngleRadians = spawnAng;
                    s.PrevAngleRadians = spawnAng;
                    if (!e.IsDisposed)
                    {
                        if ((flags & 1) != 0) // SXF_TRANSFERTRANSLATION
                        {
                            s.Properties.ColormapIndex = e.Properties.ColormapIndex;
                            s.ScriptTranslation = e.ScriptTranslation;
                        }
                        if ((flags & 2048) != 0) // SXF_USEBLOODCOLOR
                        {
                            s.Properties.BloodColor = e.Properties.BloodColor;
                            s.Properties.BloodPaletteColor = e.Properties.BloodPaletteColor;
                            if (e.Properties.ColormapIndex.HasValue)
                                s.Properties.ColormapIndex = e.Properties.ColormapIndex;
                        }
                        if ((flags & 512) != 0) // SXF_TRANSFERPITCH
                            s.PitchRadians = e.PitchRadians;
                        if ((flags & 16384) != 0) // SXF_TRANSFERSCALE
                            s.Scale = e.Scale;
                        if ((flags & 131072) != 0) // SXF_TRANSFERSTENCILCOL
                        {
                            s.ScriptShadeColor = e.ScriptShadeColor;
                            s.HasStencilColor = e.HasStencilColor;
                        }
                        if ((flags & 262144) != 0) // SXF_TRANSFERALPHA
                            s.Alpha = e.Alpha;
                        if ((flags & 524288) != 0) // SXF_TRANSFERRENDERSTYLE
                            s.RenderStyle = e.RenderStyle;
                    }

                    double velMult = (flags & 8192) != 0 ? Math.Max(1.0, s.Properties.MissileMovementSpeed) : 1.0; // SXF_MULTIPLYSPEED
                    if ((flags & 8) != 0) // SXF_ABSOLUTEVELOCITY
                    {
                        s.Velocity = new Vec3D(xvel * velMult, yvel * velMult, zvel * velMult);
                    }
                    else if (xvel != 0 || yvel != 0 || zvel != 0)
                    {
                        double ca = Math.Cos(spawnAng), sa = Math.Sin(spawnAng);
                        s.Velocity = new Vec3D((xvel * ca + yvel * sa) * velMult, (xvel * sa - yvel * ca) * velMult, zvel * velMult);
                    }

                    bool noPointers = (flags & 4194304) != 0; // SXF_NOPOINTERS
                    if (!noPointers && !e.IsDisposed)
                    {
                        bool originator = (flags & 8388608) != 0; // SXF_ORIGINATOR
                        Entity? owner = originator
                            ? e
                            : (Helion.World.Entities.Definition.States.EntityActionFunctions.ResolveOriginator(e.Owner()) ?? e);
                        s.SetOwner(owner);
                        if ((flags & 1024) != 0) // SXF_TRANSFERPOINTERS
                        {
                            s.SetTarget(e.Target());
                            s.SetMaster(e.Master());
                            s.SetTracer(e.Tracer());
                        }
                        else if ((flags & (16 | 1048576 | 2097152)) == 0)
                        {
                            s.SetMaster(e);
                        }
                        // Explicit SXF_SET* flags override transferred pointers (matching GZDoom A_SpawnItemEx)
                        if ((flags & 16) != 0) // SXF_SETMASTER
                            s.SetMaster(e);
                        if ((flags & 1048576) != 0) // SXF_SETTARGET
                            s.SetTarget(e);
                        if ((flags & 2097152) != 0) // SXF_SETTRACER
                            s.SetTracer(e);
                    }

                    if (!e.IsDisposed)
                    {
                        if ((flags & 16777216) != 0) e.SetTarget(s); // SXF_ISTARGET
                        if ((flags & (1 << 25)) != 0) e.SetMaster(s); // SXF_ISMASTER
                        if ((flags & 67108864) != 0) e.SetTracer(s); // SXF_ISTRACER
                    }
                });
                if (spawned != null && !spawned.IsDisposed)
                {
                    res[0] = ZScriptValue.FromBool(true);
                    res[1] = ZScriptValue.FromRef(rt.GetOrWrapEntity(spawned));
                }
            },
            ("type", ZScriptType.Null, null),
            ("xofs", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("yofs", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("zofs", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("xvel", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("yvel", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("zvel", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("failchance", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("tid", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(actorCls, "A_SpawnProjectile", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) return;
                string type = ReadStringOrName(vm, args[0]);
                double defaultH = e.Definition.Properties.MissileHeight > 0 ? e.Definition.Properties.MissileHeight : 32.0;
                double spawnHeight = args.Length > 1 && !double.IsNaN(args[1].AsDouble()) ? args[1].AsDouble() : defaultH;
                double spawnOfsXy = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double angleOfs = args.Length > 3 ? args[3].AsDouble() : 0.0;
                int flags = args.Length > 4 ? args[4].AsInt() : 0;
                double pitchArg = args.Length > 5 ? args[5].AsDouble() : 0.0;

                var proj = EntityActionFunctions.SpawnCustomMissile(e, type, spawnHeight, spawnOfsXy, angleOfs, flags, pitchArg);
                if (proj != null && !proj.IsDisposed && proj.Definition != null)
                    res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(proj));
            },
            ("missiletype", ZScriptType.Null, null),
            ("spawnheight", ZScriptType.Double, ZScriptValue.FromFloat(double.NaN)),
            ("spawnofs_xy", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("ptr", ZScriptType.Int, ZScriptValue.FromInt(2)));

        AddMethod(actorCls, "A_CustomMissile", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) return;
                string type = ReadStringOrName(vm, args[0]);
                double defaultH = e.Definition.Properties.MissileHeight > 0 ? e.Definition.Properties.MissileHeight : 32.0;
                double spawnHeight = args.Length > 1 && !double.IsNaN(args[1].AsDouble()) ? args[1].AsDouble() : defaultH;
                double spawnOfsXy = args.Length > 2 ? args[2].AsDouble() : 0.0;
                double angleOfs = args.Length > 3 ? args[3].AsDouble() : 0.0;
                int flags = (args.Length > 4 ? args[4].AsInt() : 0) | 256; // CMF_BADPITCH
                double pitchArg = args.Length > 5 ? args[5].AsDouble() : 0.0;

                var proj = EntityActionFunctions.SpawnCustomMissile(e, type, spawnHeight, spawnOfsXy, angleOfs, flags, pitchArg);
                if (proj != null && !proj.IsDisposed && proj.Definition != null)
                    res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(proj));
            },
            ("missiletype", ZScriptType.Null, null),
            ("spawnheight", ZScriptType.Double, ZScriptValue.FromFloat(double.NaN)),
            ("spawnofs_xy", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("ptr", ZScriptType.Int, ZScriptValue.FromInt(2)));

        AddMethod(actorCls, "A_SpawnParticle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;

                uint argb = args[0].Kind == ZScriptRegKind.String
                    ? ZScriptColor.Parse(args[0].AsString())
                    : unchecked((uint)args[0].AsInt());
                // If alpha byte is 0 on a 24-bit RGB color (e.g. 0x00RRGGBB), treat RGB cleanly
                float r = ((argb >> 16) & 0xFF) / 255f;
                float g = ((argb >> 8) & 0xFF) / 255f;
                float b = (argb & 0xFF) / 255f;
                Vec3F color = new(r, g, b);

                int flags = args.Length > 1 ? args[1].AsInt() : 0;
                int lifetime = args.Length > 2 ? args[2].AsInt() : 35;
                float size = args.Length > 3 ? (float)args[3].AsDouble() : 1.0f;
                double angDeg = args.Length > 4 ? args[4].AsDouble() : 0.0;
                double xoff = args.Length > 5 ? args[5].AsDouble() : 0.0;
                double yoff = args.Length > 6 ? args[6].AsDouble() : 0.0;
                double zoff = args.Length > 7 ? args[7].AsDouble() : 0.0;
                double velx = args.Length > 8 ? args[8].AsDouble() : 0.0;
                double vely = args.Length > 9 ? args[9].AsDouble() : 0.0;
                double velz = args.Length > 10 ? args[10].AsDouble() : 0.0;
                double accx = args.Length > 11 ? args[11].AsDouble() : 0.0;
                double accy = args.Length > 12 ? args[12].AsDouble() : 0.0;
                double accz = args.Length > 13 ? args[13].AsDouble() : 0.0;
                float startAlpha = args.Length > 14 ? (float)args[14].AsDouble() : 1.0f;
                float fadeStep = args.Length > 15 ? (float)args[15].AsDouble() : -1.0f;
                float sizeStep = args.Length > 16 ? (float)args[16].AsDouble() : 0.0f;

                if (lifetime <= 0 || size <= 0f || startAlpha <= 0f)
                    return;

                bool fullbright = (flags & 1) != 0;   // SPF_FULLBRIGHT
                bool relPos = (flags & 2) != 0;       // SPF_RELPOS
                bool relVel = (flags & 4) != 0;       // SPF_RELVEL
                bool relAccel = (flags & 8) != 0;     // SPF_RELACCEL
                bool relAng = (flags & 16) != 0;      // SPF_RELANG
                bool noFreeze = (flags & 32) != 0;    // SPF_NOTIMEFREEZE

                double angRad = relAng ? e.AngleRadians + angDeg * ZScriptMath.DegToRad : angDeg * ZScriptMath.DegToRad;
                double ca = Math.Cos(angRad), sa = Math.Sin(angRad);

                if (relPos)
                    (xoff, yoff) = (xoff * ca - yoff * sa, xoff * sa + yoff * ca);
                if (relVel)
                    (velx, vely) = (velx * ca - vely * sa, velx * sa + vely * ca);
                if (relAccel)
                    (accx, accy) = (accx * ca - accy * sa, accx * sa + accy * ca);

                if (fadeStep < 0f)
                    fadeStep = startAlpha / Math.Max(1, lifetime);

                Vec3F pos = new((float)(e.Position.X + xoff), (float)(e.Position.Y + yoff), (float)(e.Position.Z + zoff));
                Vec3F vel = new((float)velx, (float)vely, (float)velz);
                Vec3F accel = new((float)accx, (float)accy, (float)accz);
                e.World.Particles.Spawn(pos, vel, accel, color, size, sizeStep, startAlpha, fadeStep, lifetime, fullbright, noFreeze);
            });

        AddMethod(actorCls, "A_SpawnParticleEx", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length == 0) return;

                uint argb = args[0].Kind == ZScriptRegKind.String
                    ? ZScriptColor.Parse(args[0].AsString())
                    : unchecked((uint)args[0].AsInt());
                if (argb == 0) argb = 0xFFFFFFFFu;
                Vec3F color = new(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f);

                // args: 0=color, 1=texture, 2=style, 3=flags, 4=lifetime, 5=size, 6=angle, 7..9=ofs, 10..12=vel, 13..15=accel, 16=startalpha, 17=fadestep, 18=sizestep, 19=startroll, 20=rollvel, 21=rollacc
                string? texName = null;
                if (args.Length > 1 && args[1].RefVal is ZScriptObject)
                {
                    int texIdx = GetTextureIndex(args[1]);
                    var rt = GetRuntime(vm);
                    if (texIdx > 0 && rt != null && rt.TryGetTextureInfo(texIdx, out string resolvedName, out int _, out int _) && !string.IsNullOrEmpty(resolvedName))
                        texName = resolvedName;
                }

                int styleRaw = args.Length > 2 ? args[2].AsInt() : 0;
                RenderStyle renderStyle = (uint)styleRaw < (uint)RenderStyle.Count && styleRaw != (int)RenderStyle.None
                    ? (RenderStyle)styleRaw
                    : RenderStyle.Translucent;

                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                int lifetime = args.Length > 4 ? args[4].AsInt() : 35;
                float size = args.Length > 5 ? (float)args[5].AsDouble() : 1.0f;
                double angDeg = args.Length > 6 ? args[6].AsDouble() : 0.0;
                double xoff = args.Length > 7 ? args[7].AsDouble() : 0.0;
                double yoff = args.Length > 8 ? args[8].AsDouble() : 0.0;
                double zoff = args.Length > 9 ? args[9].AsDouble() : 0.0;
                double velx = args.Length > 10 ? args[10].AsDouble() : 0.0;
                double vely = args.Length > 11 ? args[11].AsDouble() : 0.0;
                double velz = args.Length > 12 ? args[12].AsDouble() : 0.0;
                double accx = args.Length > 13 ? args[13].AsDouble() : 0.0;
                double accy = args.Length > 14 ? args[14].AsDouble() : 0.0;
                double accz = args.Length > 15 ? args[15].AsDouble() : 0.0;
                float startAlpha = args.Length > 16 ? (float)args[16].AsDouble() : 1.0f;
                float fadeStep = args.Length > 17 ? (float)args[17].AsDouble() : -1.0f;
                float sizeStep = args.Length > 18 ? (float)args[18].AsDouble() : 0.0f;
                float startRoll = args.Length > 19 ? (float)(args[19].AsDouble() * ZScriptMath.DegToRad) : 0f;
                float rollVel = args.Length > 20 ? (float)(args[20].AsDouble() * ZScriptMath.DegToRad) : 0f;
                float rollAcc = args.Length > 21 ? (float)(args[21].AsDouble() * ZScriptMath.DegToRad) : 0f;

                if (lifetime <= 0 || size <= 0f || startAlpha <= 0f)
                    return;

                bool fullbright = (flags & 1) != 0;
                bool relPos = (flags & 2) != 0;
                bool relVel = (flags & 4) != 0;
                bool relAccel = (flags & 8) != 0;
                bool relAng = (flags & 16) != 0;
                bool noFreeze = (flags & 32) != 0;

                double angRad = relAng ? e.AngleRadians + angDeg * ZScriptMath.DegToRad : angDeg * ZScriptMath.DegToRad;
                double ca = Math.Cos(angRad), sa = Math.Sin(angRad);
                if (relPos) (xoff, yoff) = (xoff * ca - yoff * sa, xoff * sa + yoff * ca);
                if (relVel) (velx, vely) = (velx * ca - vely * sa, velx * sa + vely * ca);
                if (relAccel) (accx, accy) = (accx * ca - accy * sa, accx * sa + accy * ca);
                if (fadeStep < 0f) fadeStep = startAlpha / Math.Max(1, lifetime);

                Vec3F pos = new((float)(e.Position.X + xoff), (float)(e.Position.Y + yoff), (float)(e.Position.Z + zoff));
                e.World.Particles.Spawn(pos, new Vec3F((float)velx, (float)vely, (float)velz), new Vec3F((float)accx, (float)accy, (float)accz),
                    color, size, sizeStep, startAlpha, fadeStep, lifetime, fullbright, noFreeze,
                    texName, renderStyle, startRoll, rollVel, rollAcc);
            });

        AddMethod(actorCls, "A_CustomPunch", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int dmg = args.Length > 0 ? args[0].AsInt() : 10;
                bool norandom = args.Length > 1 && args[1].AsBool();
                string puffType = args.Length > 3 ? ReadStringOrName(vm, args[3]) : string.Empty;
                double range = args.Length > 4 && args[4].AsDouble() > 0 ? args[4].AsDouble() : 64.0;
                if (!norandom) dmg *= (e.World.Random.NextByte() % 8) + 1;
                double pitchRad = e.PlayerObj != null ? e.PlayerObj.PitchRadians : e.PitchRadians;
                var hit = e.World.FireHitscan(e, e.AngleRadians, pitchRad, range, dmg);
                if (hit != null && !string.IsNullOrEmpty(puffType) && !puffType.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    var puffPos = new Vec3D(
                        (e.Position.X + hit.Position.X) * 0.5,
                        (e.Position.Y + hit.Position.Y) * 0.5,
                        hit.Position.Z + hit.Height * 0.5);
                    e.World.EntityManager.Create(puffType, puffPos);
                }
            });

        AddMethod(actorCls, "A_CustomBulletAttack", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                double spreadHorz = args.Length > 0 ? args[0].AsDouble() : 0;
                double spreadVert = args.Length > 1 ? args[1].AsDouble() : 0;
                int numBullets = args.Length > 2 ? Math.Max(1, args[2].AsInt()) : 1;
                int dmgPerBullet = args.Length > 3 ? args[3].AsInt() : 3;
                double range = args.Length > 5 && args[5].AsDouble() > 0 ? args[5].AsDouble() : 2048.0;
                int flags = args.Length > 6 ? args[6].AsInt() : 0;
                bool aimFacing = (flags & 1) != 0;     // CBAF_AIMFACING
                bool norandom = (flags & 2) != 0;      // CBAF_NORANDOM
                bool explicitAng = (flags & 4) != 0;   // CBAF_EXPLICITANGLE

                var target = e.Target();
                double baseAng = e.AngleRadians;
                double basePitch = e.PlayerObj != null ? e.PlayerObj.PitchRadians : e.PitchRadians;
                if (!aimFacing && e.PlayerObj == null && target != null)
                {
                    baseAng = e.Position.Angle(target.Position);
                    basePitch = e.PitchTo(target);
                }

                if (e.Definition.Properties.AttackSound.Length > 0)
                    e.World.SoundManager.CreateSoundOn(e, e.Definition.Properties.AttackSound, new(e));

                for (int i = 0; i < numBullets; i++)
                {
                    double ang = explicitAng
                        ? baseAng + spreadHorz * ZScriptMath.DegToRad
                        : baseAng + ((e.World.Random.NextDiff() / 255.0) * spreadHorz * ZScriptMath.DegToRad);
                    double pitch = explicitAng
                        ? basePitch + spreadVert * ZScriptMath.DegToRad
                        : basePitch + ((e.World.Random.NextDiff() / 255.0) * spreadVert * ZScriptMath.DegToRad);
                    int dmg = norandom ? dmgPerBullet : dmgPerBullet * ((e.World.Random.NextByte() % 3) + 1);
                    e.World.FireHitscan(e, ang, pitch, range, dmg);
                }
            });

        AddMethod(actorCls, "A_CustomMeleeAttack", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                var target = e.Target();
                if (target == null || e.Position.XY.Distance(target.Position.XY) > e.Radius + target.Radius + 44.0) return;
                int dmg = args.Length > 0 ? args[0].AsInt() : 10;
                string meleeSnd = args.Length > 1 ? ReadStringOrName(vm, args[1]) : string.Empty;
                if (!string.IsNullOrEmpty(meleeSnd))
                    e.World.SoundManager.CreateSoundOn(e, meleeSnd, new(e));
                e.World.DamageEntity(target, e, dmg, DamageType.Normal);
            });

        AddMethod(actorCls, "A_Quake", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed) return;
                int intensity = args.Length > 0 ? Math.Max(0, args[0].AsInt()) : 1;
                int duration = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 10;
                int damrad = args.Length > 2 ? Math.Max(0, args[2].AsInt()) : 0;
                int tremrad = args.Length > 3 ? Math.Max(0, args[3].AsInt()) : 512;
                string sound = args.Length > 4 ? ReadStringOrName(vm, args[4]) : "world/quake";
                if (duration > 0 && intensity > 0)
                    e.World.SpecialManager.AddSpecial(new Helion.World.Special.Specials.QuakeSpecial(
                        e.World, intensity, duration, damrad, tremrad, e, sound));
            });

        AddMethod(actorCls, "A_QuakeEx", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed) return;
                int ix = args.Length > 0 ? Math.Max(0, args[0].AsInt()) : 1;
                int iy = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : ix;
                int iz = args.Length > 2 ? Math.Max(0, args[2].AsInt()) : ix;
                int duration = args.Length > 3 ? Math.Max(0, args[3].AsInt()) : 10;
                int damrad = args.Length > 4 ? Math.Max(0, args[4].AsInt()) : 0;
                int tremrad = args.Length > 5 ? Math.Max(0, args[5].AsInt()) : 512;
                string sound = args.Length > 6 ? ReadStringOrName(vm, args[6]) : "world/quake";
                int intensity = Math.Max(ix, Math.Max(iy, iz));
                if (duration > 0 && intensity > 0)
                    e.World.SpecialManager.AddSpecial(new Helion.World.Special.Specials.QuakeSpecial(
                        e.World, intensity, duration, damrad, tremrad, e, sound));
            });

        AddMethod(actorCls, "A_SetBlend", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length < 3) return;
                uint argb = args[0].Kind == ZScriptRegKind.String
                    ? ZScriptColor.Parse(args[0].AsString())
                    : unchecked((uint)args[0].AsInt());
                byte r = (byte)((argb >> 16) & 0xFF);
                byte g = (byte)((argb >> 8) & 0xFF);
                byte b = (byte)(argb & 0xFF);
                float alpha = (float)Math.Clamp(args[1].AsDouble(), 0.0, 1.0);
                int tics = Math.Max(1, args[2].AsInt());
                e.World.AcsExecutor.Hud.SetFade(r, g, b, alpha, 0f, tics / (double)Constants.TicksPerSecond);
            });

        AddMethod(actorCls, "A_ZoomFactor", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Player p && args.Length > 0)
                    p.ScriptZoomFactor = Math.Clamp(args[0].AsDouble(), 0.1, 50.0);
            });

        AddMethod(actorCls, "A_WeaponOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Player p) return;
                double wx = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double wy = args.Length > 1 ? args[1].AsDouble() : 32.0;
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                bool keepX = (flags & 1) != 0;
                bool keepY = (flags & 2) != 0;
                bool add = (flags & 4) != 0;
                bool interp = (flags & 8) != 0;
                if (!keepX) p.WeaponOffset.X = add ? p.WeaponOffset.X + wx : wx;
                if (!keepY) p.WeaponOffset.Y = add ? p.WeaponOffset.Y + wy : wy;
                if (!interp) p.PrevWeaponOffset = p.WeaponOffset;
            });

        AddMethod(actorCls, "A_Overlay", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Player p) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int layer = args.Length > 0 ? args[0].AsInt() : 0;
                string stateLabel = args.Length > 1 ? ReadStringOrName(vm, args[1]) : string.Empty;
                bool noOverride = args.Length > 2 && args[2].AsBool();
                res[0] = ZScriptValue.FromBool(weapon.SetOverlay(layer, stateLabel, noOverride));
            });

        AddMethod(actorCls, "A_OverlayOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int layer = args.Length > 0 ? args[0].AsInt() : 1;
                double x = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double y = args.Length > 2 ? args[2].AsDouble() : 0.0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                weapon.SetOverlayOffset(layer, x, y, flags);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("wx", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("wy", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_OverlayFlags", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 3) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                weapon?.SetOverlayFlags(args[0].AsInt(), args[1].AsInt(), args[2].AsBool());
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("flags", ZScriptType.Int, ZScriptValue.Zero),
               ("set", ZScriptType.Bool, ZScriptValue.FromBool(true)));

        AddMethod(actorCls, "A_OverlayScale", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 1) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int layer = args[0].AsInt();
                double sx = args.Length > 1 ? args[1].AsDouble() : 1.0;
                double sy = args.Length > 2 ? args[2].AsDouble() : sx;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                weapon.SetOverlayScale(layer, sx, sy, flags);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("wx", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
               ("wy", ZScriptType.Double, ZScriptValue.FromFloat(1.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_OverlayAlpha", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 2) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                weapon?.SetOverlayAlpha(args[0].AsInt(), (float)args[1].AsDouble());
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(actorCls, "A_OverlayRenderStyle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 2) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int styleInt = args[1].AsInt();
                var style = Enum.IsDefined(typeof(RenderStyle), styleInt) ? (RenderStyle)styleInt : RenderStyle.Normal;
                weapon.SetOverlayRenderStyle(args[0].AsInt(), style);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("style", ZScriptType.Int, ZScriptValue.FromInt((int)RenderStyle.Normal)));

        AddMethod(actorCls, "A_OverlayPivot", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p || args.Length < 1) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int layer = args[0].AsInt();
                double px = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double py = args.Length > 2 ? args[2].AsDouble() : 0.0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                weapon.SetOverlayPivot(layer, px, py, flags);
            }, ("layer", ZScriptType.Int, ZScriptValue.FromInt(1)), ("wx", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("wy", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_ClearOverlays", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self)?.PlayerObj is not Player p) return;
                var weapon = (vm.CurrentInvoker?.NativeHost as Weapon) ?? p.AnimationWeapon ?? p.Weapon;
                if (weapon == null) return;
                int start = args.Length > 0 ? args[0].AsInt() : int.MinValue;
                int stop = args.Length > 1 ? args[1].AsInt() : int.MaxValue;
                weapon.ClearOverlays(start, stop);
            }, ("start", ZScriptType.Int, ZScriptValue.FromInt(int.MinValue)), ("stop", ZScriptType.Int, ZScriptValue.FromInt(int.MaxValue)));

        AddMethod(actorCls, "A_WeaponReady", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e) return;
                int wrfFlags = args.Length > 0 ? args[0].AsInt() : 0;
                int prevJump = FrameState.PendingJumpFrameIndex;
                FrameState.PendingJumpFrameIndex = -1;
                try
                {
                    EntityActionFunctions.A_WeaponReady(e, wrfFlags);
                    int jumpIdx = FrameState.PendingJumpFrameIndex;
                    if (jumpIdx >= 0 && jumpIdx < WorldStatic.Frames.Count)
                        vm.PendingStateJump = WorldStatic.Frames[jumpIdx];
                }
                finally
                {
                    FrameState.PendingJumpFrameIndex = prevJump;
                }
            });

        AddMethod(actorCls, "A_Lower", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Player p || p.AnimationWeapon == null) return;
                double speed = args.Length > 0 ? args[0].AsDouble() : Constants.WeaponLowerSpeed;
                if ((p.ScriptCheatsMask & 1024) != 0)
                    p.WeaponOffset.Y = Constants.WeaponBottom;
                else
                    p.WeaponOffset.Y += speed;

                if (p.WeaponOffset.Y < Constants.WeaponBottom)
                    return;

                if (p.IsDead())
                {
                    p.WeaponOffset.Y = Constants.WeaponBottom;
                    p.AnimationWeapon.FrameState.SetState(p, p.Definition, "NULL");
                    return;
                }

                p.BringupWeapon();
            });

        AddMethod(actorCls, "A_Raise", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Player p || p.AnimationWeapon == null) return;
                double speed = args.Length > 0 ? args[0].AsDouble() : Constants.WeaponRaiseSpeed;
                if ((p.ScriptCheatsMask & 1024) != 0)
                {
                    p.SetWeaponUp();
                    p.ForceWeaponTop();
                    p.AnimationWeapon.SetReadyState();
                    return;
                }

                p.WeaponOffset.Y -= speed;

                if (p.WeaponOffset.Y > Constants.WeaponTop)
                    return;

                p.SetWeaponUp();
                p.WeaponOffset.Y = Constants.WeaponTop;
                p.AnimationWeapon.SetReadyState();
            });

        AddMethod(actorCls, "A_SelectWeapon", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                if (GetEntity(self) is not Player p || args.Length == 0) return;
                string wName = ReadStringOrName(vm, args[0]);
                var w = p.Inventory.Weapons.GetWeapon(wName);
                if (w != null)
                {
                    p.ChangeWeapon(w);
                    res[0] = ZScriptValue.FromBool(true);
                }
            }, ("whichweapon", ZScriptType.Null, null), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        // State Jump Action Functions (return State & set vm.PendingStateJump)
        AddMethod(actorCls, "A_Jump", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (args.Length < 2) return;
                int chance = args[0].AsInt();
                var rt = GetRuntime(vm);
                int roll = rt?.World.Random.NextByte() ?? Random.Shared.Next(0, 256);
                if (chance < 256 && roll >= chance) return;
                int choiceIdx = args.Length == 2 ? 1 : 1 + ((rt?.World.Random.NextByte() ?? Random.Shared.Next(0, 256)) % (args.Length - 1));
                var frame = ResolveJumpTarget(vm, self, args[choiceIdx]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            });

        AddMethod(actorCls, "A_JumpIf", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (args.Length < 2 || !args[0].AsBool()) return;
                var frame = ResolveJumpTarget(vm, self, args[1]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("expression", ZScriptType.Bool, null), ("state", ZScriptType.Null, null));

        AddMethod(actorCls, "A_JumpIfCloser", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (GetEntity(self) is not Entity e || args.Length < 2) return;
                var target = e.Target();
                if (target == null || e.Position.Distance(target.Position) > args[0].AsDouble()) return;
                var frame = ResolveJumpTarget(vm, self, args[1]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("distance", ZScriptType.Double, null), ("state", ZScriptType.Null, null), ("noZ", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_JumpIfInventory", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length < 3) return;
                Entity? checkTarget = args.Length > 3 ? ResolveActorPointer(e, args[3].AsInt()) : e;
                if (checkTarget == null) return;
                string item = ReadStringOrName(vm, args[0]);
                int minAmt = Math.Max(1, args[1].AsInt());
                if (ZScriptWorldRuntime.CountScriptInventory(checkTarget, item) < minAmt) return;
                var frame = ResolveJumpTarget(vm, self, args[2]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("state", ZScriptType.Null, null), ("owner", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_JumpIfInTargetInventory", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self)?.Target() is not Entity target || args.Length < 3) return;
                string item = ReadStringOrName(vm, args[0]);
                int minAmt = Math.Max(1, args[1].AsInt());
                if (ZScriptWorldRuntime.CountScriptInventory(target, item) < minAmt) return;
                var frame = ResolveJumpTarget(vm, self, args[2]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("state", ZScriptType.Null, null), ("forward", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_MonsterRefire", ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length < 2) return;
                int chance = args[0].AsInt();
                var target = e.Target();
                bool abort = target == null || target.IsDead() || !e.World.CheckLineOfSight(e, target) || rt.World.Random.NextByte() < chance;
                if (!abort) return;
                var frame = ResolveJumpTarget(vm, self, args[1]);
                if (frame != null)
                {
                    vm.PendingStateJump = frame;
                    res[0] = ZScriptValue.FromRef(frame);
                }
            }, ("chance", ZScriptType.Int, null), ("state", ZScriptType.Null, null));

        AddMethod(actorCls, "ACS_NamedExecuteAlways", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(ExecuteAcsFromZScript(vm, self, args, named: true, always: true) ? 1 : 0);
            });

        AddMethod(actorCls, "ACS_NamedExecute", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(ExecuteAcsFromZScript(vm, self, args, named: true, always: false) ? 1 : 0);
            });

        AddMethod(actorCls, "ACS_ExecuteAlways", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(ExecuteAcsFromZScript(vm, self, args, named: false, always: true) ? 1 : 0);
            });

        AddMethod(actorCls, "ACS_Execute", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(ExecuteAcsFromZScript(vm, self, args, named: false, always: false) ? 1 : 0);
            });

        // Damage, lifecycle, collision & Inventory methods on Actor
        AddMethod(actorCls, "Tick", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                    e.TickBaseFromScript();
            });

        AddMethod(actorCls, "DamageMobj", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(0);
                if (GetEntity(self) is not Entity target || args.Length < 3) return;
                var inflictor = GetEntity(args[0].RefVal as ZScriptObject);
                var source = GetEntity(args[1].RefVal as ZScriptObject) ?? inflictor;
                int dmg = args[2].AsInt();
                string mod = args.Length > 3 ? ReadStringOrName(vm, args[3]) : string.Empty;
                if (mod.Equals("None", StringComparison.OrdinalIgnoreCase))
                    mod = string.Empty;
                if (target.World.DamageEntity(target, source, dmg, DamageType.Normal, customDamageType: mod))
                    res[0] = ZScriptValue.FromInt(dmg);
            }, ("inflictor", ZScriptType.ForClass(actorCls), null), ("source", ZScriptType.ForClass(actorCls), null),
               ("damage", ZScriptType.Int, null), ("mod", ZScriptType.Null, ZScriptValue.FromInt(0)),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMethod(actorCls, "Die", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity target) return;
                var source = args.Length > 0 ? GetEntity(args[0].RefVal as ZScriptObject) : null;
                string mod = args.Length > 3 ? ReadStringOrName(vm, args[3]) : string.Empty;
                if (mod.Equals("None", StringComparison.OrdinalIgnoreCase))
                    mod = string.Empty;
                target.ExecuteNativeDie(source, DamageType.Normal, mod);
            }, ("source", ZScriptType.ForClass(actorCls), null), ("inflictor", ZScriptType.ForClass(actorCls), null),
               ("dmgflags", ZScriptType.Int, ZScriptValue.Zero), ("MeansOfDeath", ZScriptType.Name, ZScriptValue.Zero));

        AddMethod(actorCls, "CanCollideWith", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); },
            ("other", ZScriptType.ForClass(actorCls), null), ("passive", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "SpecialMissileHit", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(-1); },
            ("victim", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "Touch", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, _, out rc) => { rc = 0; },
            ("toucher", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "Used", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); },
            ("user", ZScriptType.ForClass(actorCls), null));

        AddMethod(actorCls, "CanRaise", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); });

        AddMethod(actorCls, "GiveInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.GiveScriptInventory(e, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("givecheat", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "GiveInventoryType", ZScriptType.ForClass(invCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                string type = ReadStringOrName(vm, args[0]);
                res[0] = ZScriptValue.FromRef(rt.GiveScriptInventoryType(e, type));
            }, ("itemtype", ZScriptType.Null, null));

        AddMethod(actorCls, "A_GiveInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                Entity? giveTarget = args.Length > 2 ? ResolveActorPointer(e, args[2].AsInt()) : e;
                if (giveTarget == null) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.GiveScriptInventory(giveTarget, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("giveto", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_GiveToTarget", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self)?.Target() is not Entity target || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.GiveScriptInventory(target, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)));

        AddMethod(actorCls, "TakeInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.TakeScriptInventory(e, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("fromsource", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "A_TakeInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                Entity? takeTarget = args.Length > 3 ? ResolveActorPointer(e, args[3].AsInt()) : e;
                if (takeTarget == null) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.TakeScriptInventory(takeTarget, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)), ("flags", ZScriptType.Int, ZScriptValue.Zero), ("giveto", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "A_TakeFromTarget", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self)?.Target() is not Entity target || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string type = ReadStringOrName(vm, args[0]);
                int amt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(rt.TakeScriptInventory(target, type, amt));
            }, ("type", ZScriptType.Null, null), ("amount", ZScriptType.Int, ZScriptValue.FromInt(1)));

        AddMethod(actorCls, "FindInventory", ZScriptType.ForClass(invCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                string type = ReadStringOrName(vm, args[0]);
                res[0] = ZScriptValue.FromRef(rt.FindScriptInventory(e, type));
            }, ("type", ZScriptType.Null, null), ("subclass", ZScriptType.Bool, ZScriptValue.FromBool(false))).IsTransientSafe = true;

        AddMethod(actorCls, "RemoveInventory", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not ZScriptObject item) return;
                Entity? owner = GetEntity(self);
                if (owner == null && item.NativeHost is ZScriptAttachedInventory attached)
                    owner = attached.Owner;
                else if (owner == null && item.NativeHost is Entity itemOwner)
                    owner = itemOwner;
                if (owner != null)
                    rt.RemoveScriptInventory(owner, item);
                else
                    item.IsDestroyed = true;
            }, ("item", ZScriptType.ForClass(invCls), null));

        AddMethod(actorCls, "CountInv", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt != null && GetEntity(self) is Entity e && args.Length > 0)
                {
                    Entity? invOwner = args.Length > 1 ? ResolveActorPointer(e, args[1].AsInt()) : e;
                    res[0] = ZScriptValue.FromInt(invOwner != null
                        ? ZScriptWorldRuntime.CountScriptInventory(invOwner, ReadStringOrName(vm, args[0]))
                        : 0);
                }
                else
                {
                    res[0] = ZScriptValue.FromInt(0);
                }
            }, ("type", ZScriptType.Null, null), ("ptr_select", ZScriptType.Int, ZScriptValue.Zero)).IsTransientSafe = true;

        AddMethod(actorCls, "CheckInventory", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    Entity? invOwner = args.Length > 2 ? ResolveActorPointer(e, args[2].AsInt()) : e;
                    string type = ReadStringOrName(vm, args[0]);
                    int count = args.Length > 1 ? Math.Max(1, args[1].AsInt()) : 1;
                    res[0] = ZScriptValue.FromBool(invOwner != null && ZScriptWorldRuntime.CountScriptInventory(invOwner, type) >= count);
                }
                else
                {
                    res[0] = ZScriptValue.FromBool(false);
                }
            }, ("type", ZScriptType.Null, null), ("count", ZScriptType.Int, ZScriptValue.FromInt(1)), ("owner", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(actorCls, "ClearInventory", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e) return;
                rt.DetachAllScriptInventory(e);
                if (e is Player p)
                    rt.World.ClearInventory(p);
                else
                    e.ClearActorInventory();
            });

        // Auto-register remaining native Helion EntityActionFunctions with full argument marshaling & state jump return
        foreach (var kv in EntityActionFunctions.AllActionFunctions)
        {
            if (actorCls.MethodsByName.ContainsKey(kv.Key))
                continue;
            string actionName = kv.Key;
            var actionFn = kv.Value;
            AddMethod(actorCls, actionName, ZScriptType.State, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
                (vm, self, args, res, out rc) =>
                {
                    rc = 1;
                    res[0] = ZScriptValue.Null;
                    var e = GetEntity(self);
                    if (e == null)
                        return;

                    if (args.Length == 0)
                    {
                        actionFn(e);
                        return;
                    }

                    var argList = new List<object>(args.Length);
                    for (int i = 0; i < args.Length; i++)
                    {
                        var a = args[i];
                        switch (a.Kind)
                        {
                            case ZScriptRegKind.String:
                                argList.Add(a.StringVal ?? string.Empty);
                                break;
                            case ZScriptRegKind.Float:
                                argList.Add(a.FloatVal);
                                break;
                            case ZScriptRegKind.Int:
                                if (a.IntVal >= ZScriptNameTable.NameIdBase &&
                                    vm.Program.Names.TryGetName((int)a.IntVal, out string nameStr))
                                    argList.Add(nameStr);
                                else
                                    argList.Add((int)a.IntVal);
                                break;
                            case ZScriptRegKind.Ref:
                                if (a.RefVal is ZScriptClass zc)
                                    argList.Add(zc.Name);
                                else
                                    argList.Add(a.AsString());
                                break;
                            default:
                                argList.Add(0);
                                break;
                        }
                    }

                    int jumpIdx = EntityActionFunctions.InvokeWithArgs(e, actionName, argList);
                    if (jumpIdx >= 0 && jumpIdx < WorldStatic.Frames.Count)
                    {
                        var frame = WorldStatic.Frames[jumpIdx];
                        vm.PendingStateJump = frame;
                        res[0] = ZScriptValue.FromRef(frame);
                    }
                });
        }

        _ = weaponCls;
        _ = playerPawnCls;
        _ = spotLightCls;
    }

    private static Helion.World.Entities.Definition.EntityDefinition? ResolveStateOwnerDef(ZScriptVm vm, ZScriptObject? self)
    {
        // Explicit Weapon receiver (e.g. wp.FindState("Ready") from EventHandler or another actor)
        if (self?.NativeHost is Weapon selfWeapon)
            return selfWeapon.Definition;

        // Inside a weapon/overlay action method, self is the owning Player while CurrentInvoker is the Weapon.
        if (vm.CurrentInvoker != null)
        {
            if (vm.CurrentInvoker.NativeHost is Weapon invWeapon)
            {
                if (self == null || ReferenceEquals(self.NativeHost, invWeapon.Owner))
                    return invWeapon.Definition;
            }
            else if (self == null || ReferenceEquals(self, vm.CurrentInvoker))
            {
                var rt = GetRuntime(vm);
                var invDef = rt?.World.EntityManager.DefinitionComposer.GetByName(vm.CurrentInvoker.Class.Name);
                if (invDef != null)
                    return invDef;
            }
        }

        if (GetEntity(self) is Entity selfEntity)
            return selfEntity.Definition;

        if (self != null)
        {
            var rt = GetRuntime(vm);
            var clsDef = rt?.World.EntityManager.DefinitionComposer.GetByName(self.Class.Name);
            if (clsDef != null)
                return clsDef;
        }

        return null;
    }

    private static bool ExecuteAcsFromZScript(ZScriptVm vm, ZScriptObject? self, ReadOnlySpan<ZScriptValue> args, bool named, bool always)
    {
        var rt = GetRuntime(vm);
        if (rt == null || args.Length == 0)
            return false;

        var activator = GetEntity(self) ?? rt.World.Player;
        uint mapNum = args.Length > 1 ? unchecked((uint)args[1].AsInt()) : 0u;
        if (mapNum == 0)
            mapNum = (uint)rt.World.MapInfo.LevelNumber;

        int argCount = Math.Clamp(args.Length - 2, 0, 4);
        uint[] scriptArgs = argCount > 0 ? new uint[argCount] : [];
        for (int i = 0; i < argCount; i++)
            scriptArgs[i] = unchecked((uint)args[i + 2].AsInt());

        var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(activator, null, true);
        if (named)
        {
            string scriptName = ReadStringOrName(vm, args[0]);
            if (string.IsNullOrEmpty(scriptName))
                return false;
            return always
                ? rt.World.AcsExecutor.ScriptStartForced(scriptName, 0, mapNum, scriptArgs, threadInfo)
                : rt.World.AcsExecutor.ScriptStart(scriptName, 0, mapNum, scriptArgs, threadInfo);
        }

        uint scriptNum = unchecked((uint)args[0].AsInt());
        return always
            ? rt.World.AcsExecutor.ScriptStartForced(scriptNum, 0, mapNum, scriptArgs, threadInfo)
            : rt.World.AcsExecutor.ScriptStart(scriptNum, 0, mapNum, scriptArgs, threadInfo);
    }

    private static void SetZDoomFlag(Entity e, ZDoomEntityFlags flag, bool value)
    {
        if (value) e.ZDoomFlags |= flag;
        else e.ZDoomFlags &= ~flag;
    }

    private struct WorldTraceHit
    {
        public int HitType;
        public Vec3D HitPos;
        public double Distance;
        public double Fraction;
        public Entity? HitActor;
        public Line? HitLine;
        public Sector? HitSector;
        public int LineSide;
        public int LinePart;
        public bool Hit3DFloor;
        public Sector3D? Hit3DFloorObj;
        public int HitTexture;
    }

    private static WorldTraceHit ExecuteWorldTrace(IWorld world, Entity? shooter, Vec3D start, Vec3D dir, double maxDist, int flags)
    {
        var hit = new WorldTraceHit
        {
            HitType = 0,
            HitPos = start + dir * maxDist,
            Distance = maxDist,
            Fraction = 1.0
        };

        if (maxDist <= 0.0)
            return hit;

        double len = dir.Length();
        if (len > 1e-9 && Math.Abs(len - 1.0) > 1e-6)
            dir /= len;

        Vec3D end = start + dir * maxDist;
        double angRad = Math.Atan2(dir.Y, dir.X);
        double horizLen = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y);
        double pitchRad = Math.Atan2(dir.Z, Math.Max(1e-9, horizLen));
        double bestT = maxDist;

        var traceEntity = shooter ?? world.Player;
        if (traceEntity != null && !traceEntity.IsDisposed)
        {
            Vec3D geomHit = Vec3D.Zero;
            double tanPitch = Math.Tan(Math.Clamp(pitchRad, -1.5, 1.5));
            var hitOpts = HitScanOptions.PassThroughEntities | ((flags & 32) != 0 ? HitScanOptions.Default : HitScanOptions.NoIgnoreSky);
            var bi = world.FireHitScan(traceEntity, start, end, angRad, pitchRad, maxDist, Constants.HitscanTestDamage,
                hitOpts, tanPitch, ref geomHit, out var hitSector, out var hitPlane3D);
            bool hasLineHit = bi.HasValue && bi.Value.GetIndex(out _) == IntersectType.Line;
            if (hasLineHit || hitSector != null || hitPlane3D != null)
            {
                double geomT = start.Distance(geomHit);
                if (geomT >= 0.0 && geomT <= bestT)
                {
                    bestT = geomT;
                    hit.HitPos = geomHit;
                    if (hitPlane3D != null)
                    {
                        hit.HitType = hitPlane3D.Facing == SectorPlaneFace.Floor ? 1 : 2;
                        hit.HitSector = hitPlane3D.Sector;
                        hit.Hit3DFloor = true;
                        if (hitPlane3D.Sector.Sectors3D.Length > 0)
                        {
                            for (int s3i = 0; s3i < hitPlane3D.Sector.Sectors3D.Length; s3i++)
                            {
                                var s3 = hitPlane3D.Sector.Sectors3D[s3i];
                                if (ReferenceEquals(s3.ControlTop, hitPlane3D) || ReferenceEquals(s3.ControlBottom, hitPlane3D))
                                {
                                    hit.Hit3DFloorObj = s3;
                                    break;
                                }
                            }
                            hit.Hit3DFloorObj ??= hitPlane3D.Sector.Sectors3D[0];
                        }
                        hit.HitTexture = hitPlane3D.TextureHandle;
                    }
                    else if (hitSector != null)
                    {
                        bool isFloor = dir.Z < 0;
                        hit.HitType = isFloor ? 1 : 2;
                        hit.HitSector = hitSector;
                        hit.HitTexture = isFloor ? hitSector.Floor.TextureHandle : hitSector.Ceiling.TextureHandle;
                    }
                    else if (hasLineHit)
                    {
                        hit.HitType = 3; // TRACE_HitWall
                        if (bi!.Value.GetIndex(out int blockLineIdx) == IntersectType.Line &&
                            (uint)blockLineIdx < (uint)world.Blockmap.BlockLines.Length)
                        {
                            int lineId = world.Blockmap.BlockLines[blockLineIdx].LineId;
                            if ((uint)lineId < (uint)world.Lines.Count)
                            {
                                var line = world.Lines[lineId];
                                hit.HitLine = line;
                                bool onBack = line.Back != null && line.Segment.OnRight(start.XY);
                                hit.LineSide = onBack ? 1 : 0;
                                var side = onBack ? line.Back! : line.Front;
                                hit.HitSector = side.Sector;
                                var otherSide = onBack ? line.Front : line.Back;
                                if (otherSide == null)
                                {
                                    hit.LinePart = 0; // TIER_Middle
                                    hit.HitTexture = side.Middle.TextureHandle;
                                }
                                else if (geomHit.Z > otherSide.Sector.Ceiling.Z)
                                {
                                    hit.LinePart = 1; // TIER_Upper
                                    hit.HitTexture = side.Upper.TextureHandle;
                                }
                                else if (geomHit.Z < otherSide.Sector.Floor.Z)
                                {
                                    hit.LinePart = 2; // TIER_Lower
                                    hit.HitTexture = side.Lower.TextureHandle;
                                }
                                else
                                {
                                    hit.LinePart = 0; // TIER_Middle
                                    hit.HitTexture = side.Middle.TextureHandle;
                                }
                            }
                        }
                    }
                }
            }
        }

        bool thruActors = (flags & 2) != 0;   // TRF_THRUACTORS
        bool allActors = (flags & 1) != 0;    // TRF_ALLACTORS
        bool solidActors = (flags & 16) != 0; // TRF_SOLIDACTORS
        if (!thruActors)
        {
            double invDx = Math.Abs(dir.X) > 1e-9 ? 1.0 / dir.X : double.PositiveInfinity;
            double invDy = Math.Abs(dir.Y) > 1e-9 ? 1.0 / dir.Y : double.PositiveInfinity;
            double invDz = Math.Abs(dir.Z) > 1e-9 ? 1.0 / dir.Z : double.PositiveInfinity;

            Vec3D rayEnd = start + dir * bestT;
            if (world.TryClipSegmentToBlockmap(start.XY, rayEnd.XY, out var clipStart, out var clipEnd))
            {
                var bm = world.Blockmap;
                var entities = world.DataCache.Entities;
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

                        if (ent.IsDisposed || ReferenceEquals(ent, shooter))
                            continue;
                        if (allActors)
                        {
                            if ((ent.ZDoomFlags & ZDoomEntityFlags.NoInteraction) != 0)
                                continue;
                        }
                        else if (solidActors)
                        {
                            if (!ent.Flags.Solid())
                                continue;
                        }
                        else if (!ent.Flags.Shootable())
                        {
                            continue;
                        }

                        double tMin = 0.0;
                        double tMax = bestT;
                        if (!RayAxisSlab(start.X, invDx, ent.Position.X - ent.Radius, ent.Position.X + ent.Radius, ref tMin, ref tMax))
                            continue;
                        if (!RayAxisSlab(start.Y, invDy, ent.Position.Y - ent.Radius, ent.Position.Y + ent.Radius, ref tMin, ref tMax))
                            continue;
                        if (!RayAxisSlab(start.Z, invDz, ent.Position.Z, ent.Position.Z + Math.Max(1.0, ent.Height), ref tMin, ref tMax))
                            continue;

                        if (tMin >= 0.0 && tMin < bestT)
                        {
                            bestT = tMin;
                            hit.HitActor = ent;
                            hit.HitLine = null;
                            hit.HitSector = ent.Sector;
                            hit.HitType = 4; // TRACE_HitActor
                            hit.HitPos = start + dir * bestT;
                            hit.HitTexture = 0;
                            hit.Hit3DFloor = false;
                        }
                    }
                }
            }
        }

        hit.Distance = bestT;
        hit.Fraction = maxDist > 0.0 ? Math.Clamp(bestT / maxDist, 0.0, 1.0) : 1.0;
        if (hit.HitSector == null)
            hit.HitSector = world.ToSubsector(hit.HitPos.X, hit.HitPos.Y).Sector;
        return hit;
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

    private static string? ResolveStateLabelArg(ZScriptVm vm, in ZScriptValue arg)
    {
        return arg.Kind switch
        {
            ZScriptRegKind.String => arg.StringVal,
            ZScriptRegKind.Int when arg.IntVal >= ZScriptNameTable.NameIdBase &&
                vm.Program.Names.TryGetName((int)arg.IntVal, out string nameStr) => nameStr,
            ZScriptRegKind.Int when arg.IntVal == ZScriptNameTable.NoneId => null,
            ZScriptRegKind.Ref when arg.RefVal == null => null,
            _ => arg.AsString()
        };
    }

    private static EntityFrame? ResolveJumpTarget(ZScriptVm vm, ZScriptObject? self, in ZScriptValue arg)
    {
        var def = ResolveStateOwnerDef(vm, self);
        if (arg.Kind == ZScriptRegKind.Int)
        {
            int rawInt = arg.AsInt();
            if (rawInt >= ZScriptNameTable.NameIdBase &&
                vm.Program.Names.TryGetName(rawInt, out string maybeName))
            {
                if (maybeName.Equals("Null", StringComparison.OrdinalIgnoreCase))
                    return WorldStatic.Frames[Constants.NullFrameIndex];
                if (def != null && def.States.Labels.TryGetValue(maybeName, out int namedIdx))
                    return WorldStatic.Frames[namedIdx];
                return null;
            }

            // Integer offset from current frame: A_Jump(127, 3)
            int curIdx = -1;
            if (vm.CurrentStateFrameIndex >= 0)
                curIdx = vm.CurrentStateFrameIndex;
            else if (vm.CurrentInvoker?.NativeHost is Weapon w)
                curIdx = w.FrameState.FrameIndex;
            else if (GetEntity(self) is Entity e)
                curIdx = e.FrameState.FrameIndex;

            int targetIdx = curIdx + rawInt;
            if (curIdx >= 0 && (uint)curIdx < (uint)WorldStatic.Frames.Count &&
                (uint)targetIdx < (uint)WorldStatic.Frames.Count)
            {
                var curFrame = WorldStatic.Frames[curIdx];
                var targetFrame = WorldStatic.Frames[targetIdx];
                if (string.IsNullOrEmpty(curFrame.VanillaActorName) ||
                    curFrame.VanillaActorName.Equals(targetFrame.VanillaActorName, StringComparison.OrdinalIgnoreCase))
                {
                    return targetFrame;
                }
            }
            return null;
        }

        string label = ReadStringOrName(vm, arg);
        if (string.IsNullOrEmpty(label))
            return null;
        if (label.Equals("Null", StringComparison.OrdinalIgnoreCase))
            return WorldStatic.Frames[Constants.NullFrameIndex];
        if (def != null && def.States.Labels.TryGetValue(label, out int idx))
            return WorldStatic.Frames[idx];
        return null;
    }

    private static void AddActorFlag(ZScriptClass actorCls, string name, Func<Entity, bool> getter, Action<Entity, bool> setter, bool wakeOnChange = true)
    {
        AddField(actorCls, name, ZScriptType.Bool, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && getter(e)),
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    bool newVal = val.AsBool();
                    if (getter(e) != newVal)
                    {
                        setter(e, newVal);
                        if (wakeOnChange)
                            e.WakeForTick();
                    }
                }
            });
    }

    private static void AddActorFlagBit(ZScriptClass actorCls, string name, ZScriptNativeFieldFastKind fastKind, int mask, Action<Entity, bool> setter)
    {
        ZScriptNativeGetter getter = fastKind switch
        {
            ZScriptNativeFieldFastKind.ActorFlags1Bit => (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.Flags.Flags1 & mask) != 0),
            ZScriptNativeFieldFastKind.ActorFlags2Bit => (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.Flags.Flags2 & mask) != 0),
            _ => (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.Flags.Flags3 & mask) != 0)
        };
        var field = AddField(actorCls, name, ZScriptType.Bool, ZScriptScope.Play, getter,
            (_, self, val) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    bool oldVal = fastKind switch
                    {
                        ZScriptNativeFieldFastKind.ActorFlags1Bit => (e.Flags.Flags1 & mask) != 0,
                        ZScriptNativeFieldFastKind.ActorFlags2Bit => (e.Flags.Flags2 & mask) != 0,
                        _ => (e.Flags.Flags3 & mask) != 0
                    };
                    bool newVal = val.AsBool();
                    if (oldVal != newVal)
                    {
                        setter(e, newVal);
                        e.WakeForTick();
                    }
                }
            });
        field.FastKind = fastKind;
        field.FastFlagMask = mask;
    }

    // =========================================================================
    // Inventory, Player, Level, Geometry, Iterators, System, Events, UI, Menus
    // =========================================================================

    private static void RegisterInventoryBindings(ZScriptClass invCls, ZScriptClass ammoCls, ZScriptClass powerupCls, ZScriptClass actorCls)
    {
        AddField(invCls, "Owner", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) =>
            {
                if (self?.NativeHost is ZScriptAttachedInventory attached)
                {
                    var owner = attached.Owner;
                    if (!owner.IsDisposed)
                        return ZScriptValue.FromRef(owner.ScriptInstance ?? GetRuntime(vm)?.GetOrWrapEntity(owner));
                    return ZScriptValue.Null;
                }
                if (self?.NativeHost is Weapon w && !w.Owner.IsDisposed)
                    return ZScriptValue.FromRef(w.Owner.ScriptInstance ?? GetRuntime(vm)?.GetOrWrapEntity(w.Owner));
                if (self?.NativeHost is PowerupBase pb && !pb.Owner.IsDisposed)
                    return ZScriptValue.FromRef(pb.Owner.ScriptInstance ?? GetRuntime(vm)?.GetOrWrapEntity(pb.Owner));
                if (self?.NativeHost is Entity ent && !ent.IsDisposed)
                {
                    var owner = ent.Owner();
                    return owner != null && !owner.IsDisposed
                        ? ZScriptValue.FromRef(owner.ScriptInstance ?? GetRuntime(vm)?.GetOrWrapEntity(owner))
                        : ZScriptValue.Null;
                }
                return ZScriptValue.Null;
            }).FastKind = ZScriptNativeFieldFastKind.InventoryOwner;

        AddField(invCls, "Amount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is ZScriptPlayerAmmoProxy ammoProxy)
                    return ZScriptValue.FromInt(ammoProxy.Amount);
                if (self?.NativeHost is ZScriptAttachedInventory attached)
                    return ZScriptValue.FromInt(attached.Amount);
                if (self?.NativeHost is Weapon w)
                    return ZScriptValue.FromInt(Math.Max(1, w.Amount));
                if (self?.NativeHost is Entity ent && ent.Definition != null)
                    return ZScriptValue.FromInt(ent.ScriptDropAmount > 0 ? ent.ScriptDropAmount : Math.Max(1, ent.Definition.Properties.Inventory.Amount));
                return ZScriptValue.Zero;
            },
            (_, self, val) =>
            {
                int v = Math.Max(0, val.AsInt());
                if (self?.NativeHost is ZScriptAttachedInventory attached)
                    attached.Amount = v;
                else if (self?.NativeHost is Weapon w)
                    w.Amount = v;
                else if (self?.NativeHost is Entity ent)
                    ent.ScriptDropAmount = v;
            });

        AddField(invCls, "MaxAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is ZScriptPlayerAmmoProxy ammoProxy)
                    return ZScriptValue.FromInt(ammoProxy.MaxAmount);
                if (self?.NativeHost is ZScriptAttachedInventory attached)
                    return ZScriptValue.FromInt(attached.MaxAmount);
                if (self?.NativeHost is Weapon w)
                    return ZScriptValue.FromInt(Math.Max(1, w.Definition.Properties.Inventory.MaxAmount));
                if (self?.NativeHost is Entity ent && ent.Definition != null)
                    return ZScriptValue.FromInt(Math.Max(1, ent.Definition.Properties.Inventory.MaxAmount));
                return ZScriptValue.FromInt(1);
            },
            (_, self, val) =>
            {
                int v = Math.Max(1, val.AsInt());
                if (self?.NativeHost is ZScriptAttachedInventory attached)
                    attached.MaxAmount = v;
            });

        AddMethod(invCls, "DoEffect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(invCls, "AttachToOwner", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative, ("other", ZScriptType.ForClass(actorCls), null));
        AddMethod(invCls, "DetachFromOwner", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(invCls, "DepleteOrDestroy", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (self == null) return;
                if (self.NativeHost is ZScriptAttachedInventory attached)
                {
                    if (attached.KeepDepleted)
                    {
                        attached.Amount = 0;
                        return;
                    }
                    if (rt != null && !attached.Owner.IsDisposed)
                        rt.RemoveScriptInventory(attached.Owner, self);
                    else
                        self.IsDestroyed = true;
                }
                else if (rt != null && self.NativeHost is Entity owner)
                {
                    rt.RemoveScriptInventory(owner, self);
                }
                else
                {
                    self.IsDestroyed = true;
                }
            });
        AddMethod(invCls, "PickupMessage", ZScriptType.String, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var def = ResolveActorEntityDef(vm, self);
                string msg = def?.Properties.Inventory.PickupMessage ?? string.Empty;
                if (msg.StartsWith('$') && GetRuntime(vm) is { } rt)
                    msg = rt.World.ArchiveCollection.Definitions.Language.GetMessage(msg);
                res[0] = ZScriptValue.FromString(msg);
            });
        AddMethod(invCls, "TryPickup", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); },
            ("toucher", ZScriptType.ForClass(actorCls), null));
        AddMethod(invCls, "Use", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); },
            ("pickup", ZScriptType.Bool, ZScriptValue.FromBool(false)));
        AddMethod(invCls, "HandlePickup", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); },
            ("item", ZScriptType.ForClass(invCls), null));

        var modDmg = new ZScriptMethodInfo("ModifyDamage", invCls, [ZScriptType.Void], ZScriptModifiers.Virtual | ZScriptModifiers.Native, ZScriptScope.Play)
        {
            NativeImpl = (_, _, args, res, out rc) =>
            {
                res[0] = args.Length > 2 ? args[2] : (args.Length > 0 ? args[0] : ZScriptValue.Zero);
                rc = 1;
            }
        };
        modDmg.Parameters.Add(new ZScriptParamInfo("damage", ZScriptType.Int, ZScriptModifiers.None, null));
        modDmg.Parameters.Add(new ZScriptParamInfo("damageType", ZScriptType.Name, ZScriptModifiers.None, null));
        modDmg.Parameters.Add(new ZScriptParamInfo("newdamage", ZScriptType.Int, ZScriptModifiers.Out, null));
        modDmg.Parameters.Add(new ZScriptParamInfo("passive", ZScriptType.Bool, ZScriptModifiers.None, null));
        modDmg.Parameters.Add(new ZScriptParamInfo("inflictor", ZScriptType.ForClass(actorCls), ZScriptModifiers.None, ZScriptValue.Null));
        modDmg.Parameters.Add(new ZScriptParamInfo("source", ZScriptType.ForClass(actorCls), ZScriptModifiers.None, ZScriptValue.Null));
        modDmg.Parameters.Add(new ZScriptParamInfo("flags", ZScriptType.Int, ZScriptModifiers.None, ZScriptValue.Zero));
        invCls.MethodsByName["ModifyDamage"] = modDmg;

        var absDmg = new ZScriptMethodInfo("AbsorbDamage", invCls, [ZScriptType.Void], ZScriptModifiers.Virtual | ZScriptModifiers.Native, ZScriptScope.Play)
        {
            NativeImpl = (_, _, args, res, out rc) =>
            {
                res[0] = args.Length > 2 ? args[2] : (args.Length > 0 ? args[0] : ZScriptValue.Zero);
                rc = 1;
            }
        };
        absDmg.Parameters.Add(new ZScriptParamInfo("damage", ZScriptType.Int, ZScriptModifiers.None, null));
        absDmg.Parameters.Add(new ZScriptParamInfo("damageType", ZScriptType.Name, ZScriptModifiers.None, null));
        absDmg.Parameters.Add(new ZScriptParamInfo("newdamage", ZScriptType.Int, ZScriptModifiers.Out, null));
        absDmg.Parameters.Add(new ZScriptParamInfo("inflictor", ZScriptType.ForClass(actorCls), ZScriptModifiers.None, ZScriptValue.Null));
        absDmg.Parameters.Add(new ZScriptParamInfo("source", ZScriptType.ForClass(actorCls), ZScriptModifiers.None, ZScriptValue.Null));
        invCls.MethodsByName["AbsorbDamage"] = absDmg;

        // Ammo bindings
        AddField(ammoCls, "BackpackAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Ammo.BackpackAmount ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Ammo.BackpackAmount = val.AsInt(); });
        AddField(ammoCls, "BackpackMaxAmount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Properties.Ammo.BackpackMaxAmount ?? 0),
            (_, self, val) => { if (GetEntity(self) is Entity e) e.Properties.Ammo.BackpackMaxAmount = val.AsInt(); });

        // Powerup bindings
        AddField(powerupCls, "EffectTics", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is IPowerup p) return ZScriptValue.FromInt(p.Ticks);
                if (GetEntity(self) is Entity e) return ZScriptValue.FromInt(e.Properties.Powerup.Duration);
                return ZScriptValue.Zero;
            },
            (_, self, val) =>
            {
                if (self?.NativeHost is PowerupBase pb)
                    pb.SetEffectTics(val.AsInt());
            });
        AddField(powerupCls, "BlendColor", ZScriptType.Color, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is PowerupBase pb && pb.PowerupColor is { } dc)
                    return ZScriptValue.FromInt(ZScriptColor.Pack((int)(pb.PowerupAlpha * 255), dc.R, dc.G, dc.B));
                if (GetEntity(self)?.Properties.Powerup.Color is { } pc && !string.IsNullOrEmpty(pc.Color))
                {
                    uint rgb = ZScriptColor.Parse(pc.Color) & 0x00FFFFFFu;
                    uint a = (uint)Math.Clamp((int)(pc.Alpha * 255), 0, 255);
                    return ZScriptValue.FromInt((a << 24) | rgb);
                }
                return ZScriptValue.Zero;
            }, readOnly: true);
        AddMethod(powerupCls, "InitEffect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(powerupCls, "EndEffect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is PowerupBase pb)
                    pb.SuppressScriptVisualEffect();
            });
        AddMethod(powerupCls, "DoEffect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is PowerupBase pb)
                    pb.RestoreScriptVisualEffect();
            });
    }

    private static void RegisterPlayerBindings(ZScriptClass playerInfoCls, ZScriptClass userCmdCls, ZScriptClass pSpriteCls, ZScriptClass actorCls, ZScriptClass weaponCls, ZScriptClass playerPawnCls)
    {
        // PlayerPawn properties
        AddField(playerPawnCls, "JumpZ", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self) is Player p ? (p.ScriptJumpZ ?? p.Definition.Properties.Player.JumpZ) : 8.0),
            (_, self, val) => { if (GetEntity(self) is Player p) p.ScriptJumpZ = val.AsDouble(); });
        AddField(playerPawnCls, "AttackZOffset", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.Player.AttackZOffset ?? 8.0), readOnly: true);

        // UserCmd bindings
        AddField(userCmdCls, "buttons", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is not Player p) return ZScriptValue.Zero;
                int btns = p.ScriptButtons | p.ScriptUserButtons | p.PendingScriptUserButtons;
                if (p.TickCommand.Has(TickCommands.Attack)) btns |= 1;
                if (p.TickCommand.Has(TickCommands.Use)) btns |= 2;
                if (p.TickCommand.Has(TickCommands.Jump)) btns |= 4;
                if (p.TickCommand.Has(TickCommands.Crouch)) btns |= 8;
                if (p.TickCommand.Has(TickCommands.AltAttack)) btns |= 32;
                if (p.TickCommand.Has(TickCommands.Speed)) btns |= 256;
                if (p.TickCommand.Has(TickCommands.Strafe)) btns |= 512;
                if (p.TickCommand.Has(TickCommands.Right) || p.TickCommand.SideMoveSpeed > 0) btns |= 1024;
                if (p.TickCommand.Has(TickCommands.Left) || p.TickCommand.SideMoveSpeed < 0) btns |= 2048;
                if (p.TickCommand.Has(TickCommands.Backward) || p.TickCommand.ForwardMoveSpeed < 0) btns |= 4096;
                if (p.TickCommand.Has(TickCommands.Forward) || p.TickCommand.ForwardMoveSpeed > 0) btns |= 8192;
                if (p.TickCommand.Has(TickCommands.TurnRight)) btns |= 16384;
                if (p.TickCommand.Has(TickCommands.TurnLeft)) btns |= 32768;
                if (p.TickCommand.Has(TickCommands.LookUp)) btns |= 65536;
                if (p.TickCommand.Has(TickCommands.LookDown)) btns |= 131072;
                if (p.TickCommand.Has(TickCommands.User1)) btns |= 0x200000;
                if (p.TickCommand.Has(TickCommands.User2)) btns |= 0x400000;
                if (p.TickCommand.Has(TickCommands.User3)) btns |= 0x800000;
                if (p.TickCommand.Has(TickCommands.User4)) btns |= 0x1000000;
                return ZScriptValue.FromInt(btns);
            },
            (_, self, val) => { if (self?.NativeHost is Player p) p.ScriptUserButtons = val.AsInt(); });
        AddField(userCmdCls, "yaw", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (int)Math.Clamp(p.ScriptLastYawInput * (32768.0 / Math.PI), -32767, 32767) : 0));
        AddField(userCmdCls, "pitch", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (int)Math.Clamp(p.ScriptLastPitchInput * (32768.0 / Math.PI), -32767, 32767) : 0));
        AddField(userCmdCls, "roll", ZScriptType.Int, ZScriptScope.Play, (_, _) => ZScriptValue.Zero);
        AddField(userCmdCls, "forwardmove", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (p.ScriptForwardMove != 0 ? p.ScriptForwardMove : (int)(p.TickCommand.ForwardMoveSpeed * 12800.0)) : 0));
        AddField(userCmdCls, "sidemove", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (p.ScriptSideMove != 0 ? p.ScriptSideMove : (int)(p.TickCommand.SideMoveSpeed * 10240.0)) : 0));
        AddField(userCmdCls, "upmove", ZScriptType.Int, ZScriptScope.Play, (_, _) => ZScriptValue.Zero);

        // PlayerInfo bindings
        AddField(playerInfoCls, "mo", ZScriptType.ForClass(playerPawnCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Entity p ? GetRuntime(vm)?.GetOrWrapEntity(p) : null), readOnly: true);
        AddField(playerInfoCls, "camera", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Entity p ? GetRuntime(vm)?.GetOrWrapEntity(p) : null),
            (_, _, _) => { });
        AddField(playerInfoCls, "cmd", ZScriptType.ForClass(userCmdCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p ? GetRuntime(vm)?.WrapUserCmd(p) : null), readOnly: true);
        AddField(playerInfoCls, "original_cmd", ZScriptType.ForClass(userCmdCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p ? GetRuntime(vm)?.WrapUserCmd(p) : null), readOnly: true);
        AddField(playerInfoCls, "oldbuttons", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PrevScriptButtons : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.PrevScriptButtons = val.AsInt(); });
        AddField(playerInfoCls, "original_oldbuttons", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PrevScriptButtons : 0), readOnly: true);
        AddField(playerInfoCls, "minpitch", ZScriptType.Double, ZScriptScope.Play,
            (_, _) => ZScriptValue.FromFloat(-90.0), (_, _, _) => { });
        AddField(playerInfoCls, "maxpitch", ZScriptType.Double, ZScriptScope.Play,
            (_, _) => ZScriptValue.FromFloat(90.0), (_, _, _) => { });
        AddField(playerInfoCls, "health", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Entity p ? p.Health : 0),
            (_, self, val) => { if (self?.NativeHost is Entity p) p.Health = val.AsInt(); });
        AddField(playerInfoCls, "killcount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PlayerStats.MonsterKillCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.PlayerStats.MonsterKillCount = val.AsInt(); });
        AddField(playerInfoCls, "itemcount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PlayerStats.ItemCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.PlayerStats.ItemCount = val.AsInt(); });
        AddField(playerInfoCls, "secretcount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.PlayerStats.SecretCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.PlayerStats.SecretCount = val.AsInt(); });
        AddField(playerInfoCls, "damagecount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.DamageCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.DamageCount = Math.Max(0, val.AsInt()); });
        AddField(playerInfoCls, "bonuscount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.BonusCount : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.BonusCount = Math.Max(0, val.AsInt()); });
        AddField(playerInfoCls, "extralight", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.ExtraLight : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.ExtraLight = val.AsInt(); });
        AddField(playerInfoCls, "fixedcolormap", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p && p.Inventory.IsPowerupActive(PowerupType.Invulnerable) ? 1 : 0), readOnly: true);
        AddField(playerInfoCls, "viewz", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Entity p ? p.Position.Z + p.ViewZ : 0));
        AddField(playerInfoCls, "viewheight", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Player p ? p.ViewHeight : 41.0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.ViewHeight = val.AsDouble(); });
        AddField(playerInfoCls, "crouchfactor", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Player p
                ? Math.Clamp(p.ViewHeight / Math.Max(1.0, p.Definition.Properties.Player.ViewHeight), 0.5, 1.0)
                : 1.0),
            (_, self, val) =>
            {
                if (self?.NativeHost is Player p)
                {
                    double baseVh = Math.Max(1.0, p.Definition.Properties.Player.ViewHeight);
                    p.ViewHeight = Math.Clamp(val.AsDouble(), 0.25, 2.0) * baseVh;
                }
            });
        AddField(playerInfoCls, "cheats", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? p.ScriptCheatsMask : 0),
            (_, self, val) => { if (self?.NativeHost is Player p) p.ScriptCheatsMask = val.AsInt(); });
        AddField(playerInfoCls, "ReadyWeapon", ZScriptType.ForClass(weaponCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p && p.Weapon != null ? GetRuntime(vm)?.WrapWeapon(p.Weapon) : null),
            (_, self, val) =>
            {
                if (self?.NativeHost is not Player p)
                    return;
                if (val.RefVal is ZScriptObject wo && wo.NativeHost is Weapon w)
                {
                    p.Weapon = w;
                    p.AnimationWeapon = w;
                    p.PendingWeapon = null;
                    w.ReadyState = false;
                    w.IsAltFire = false;
                    var slot = p.Inventory.Weapons.GetWeaponSlot(w.Definition);
                    if (slot.Slot >= 0)
                    {
                        p.WeaponSlot = slot.Slot;
                        p.WeaponSubSlot = slot.SubSlot;
                    }
                }
                else if (val.RefVal == null)
                {
                    p.Weapon = null;
                    p.AnimationWeapon = null;
                }
            });
        AddField(playerInfoCls, "PendingWeapon", ZScriptType.ForClass(weaponCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p && p.PendingWeapon != null ? GetRuntime(vm)?.WrapWeapon(p.PendingWeapon) : null),
            (_, self, val) =>
            {
                if (self?.NativeHost is not Player p)
                    return;
                if (val.RefVal is ZScriptObject wo && wo.NativeHost is Weapon w)
                {
                    if (p.Weapon == null || p.Weapon.ReadyState)
                    {
                        if (!p.ChangeWeapon(w))
                            p.PendingWeapon = w;
                    }
                    else
                    {
                        p.PendingWeapon = w;
                    }
                }
                else if (val.RefVal == null)
                {
                    p.PendingWeapon = null;
                }
            });
        AddField(playerInfoCls, "psprites", ZScriptType.ForClass(pSpriteCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Player p ? GetRuntime(vm)?.WrapPSprite(p, 1) : null), readOnly: true);
        AddField(playerInfoCls, "WeaponState", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Player p ? (p.AnimationWeapon?.WeaponStateFlags ?? p.Weapon?.WeaponStateFlags ?? 0) : 0),
            (_, self, val) =>
            {
                if (self?.NativeHost is Player p && (p.AnimationWeapon ?? p.Weapon) is Weapon w)
                {
                    int mask = val.AsInt();
                    w.ReadyState = (mask & 1) != 0;
                    w.ReadyToFire = (mask & 4) != 0;
                    w.ReadyToAltFire = (mask & 8) != 0;
                }
            });

        AddMethod(playerInfoCls, "GetPSprite", ZScriptType.ForClass(pSpriteCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                int layer = args.Length > 0 ? args[0].AsInt() : 1;
                res[0] = ZScriptValue.FromRef(self?.NativeHost is Player p ? GetRuntime(vm)?.WrapPSprite(p, layer) : null);
            }, ("id", ZScriptType.Int, ZScriptValue.FromInt(1)));

        AddMethod(playerInfoCls, "SetPsprite", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is not Player p || args.Length < 2) return;
                int layer = args[0].AsInt();
                SetPSpriteState(p, layer, args[1].RefVal as EntityFrame);
            }, ("id", ZScriptType.Int, null), ("st", ZScriptType.State, null), ("pending", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(actorCls, "GetPlayerInput", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Zero;
                if (GetEntity(self) is not Player p || args.Length == 0) return;
                int inputNum = args[0].AsInt();
                if (inputNum is 12 or 14) // MODINPUT_YAW / INPUT_YAW
                {
                    int yawUnits = (int)Math.Clamp(p.ScriptLastYawInput * (32768.0 / Math.PI), -32767, 32767);
                    res[0] = ZScriptValue.FromInt(yawUnits);
                }
                else if (inputNum is 13 or 15) // MODINPUT_PITCH / INPUT_PITCH
                {
                    int pitchUnits = (int)Math.Clamp((p.TickCommand.MousePitch + p.TickCommand.PitchTurn) * (32768.0 / Math.PI), -32767, 32767);
                    res[0] = ZScriptValue.FromInt(pitchUnits);
                }
                else if (inputNum is 0 or 2) // MODINPUT_BUTTONS / INPUT_BUTTONS
                {
                    int btns = p.ScriptButtons | p.ScriptUserButtons | p.PendingScriptUserButtons;
                    if (p.TickCommand.Has(TickCommands.Attack)) btns |= 1;
                    if (p.TickCommand.Has(TickCommands.Use)) btns |= 2;
                    if (p.TickCommand.Has(TickCommands.Jump)) btns |= 4;
                    if (p.TickCommand.Has(TickCommands.Crouch)) btns |= 8;
                    if (p.TickCommand.Has(TickCommands.AltAttack)) btns |= 32;
                    res[0] = ZScriptValue.FromInt(btns);
                }
                else if (inputNum is 1 or 3) // MODINPUT_OLDBUTTONS / INPUT_OLDBUTTONS
                {
                    res[0] = ZScriptValue.FromInt(p.PrevScriptButtons);
                }
            }, ("inputnum", ZScriptType.Int, null));

        // Multi-layer PSprite bindings synced with Player.WeaponOffset (layer 1) and Weapon.OverlayMeta (overlay layers)
        static (Player? Plr, int Layer) GetPSpriteHost(ZScriptObject? self) => self?.NativeHost switch
        {
            ZScriptPSpriteHost h => (h.Player, h.Layer),
            Player p => (p, 1),
            _ => (null, 1)
        };

        AddField(pSpriteCls, "id", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetPSpriteHost(self).Layer), readOnly: true);

        AddField(pSpriteCls, "x", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromFloat(0.0);
                if (layer == 1) return ZScriptValue.FromFloat(p.WeaponOffset.X);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.Offset.X : 0.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                if (layer == 1) p.WeaponOffset.X = val.AsDouble();
                else (p.AnimationWeapon ?? p.Weapon)?.SetOverlayOffset(layer, val.AsDouble(), 0, flags: 2);
            });

        AddField(pSpriteCls, "y", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromFloat(32.0);
                if (layer == 1) return ZScriptValue.FromFloat(p.WeaponOffset.Y);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.Offset.Y : 32.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                if (layer == 1) p.WeaponOffset.Y = val.AsDouble();
                else (p.AnimationWeapon ?? p.Weapon)?.SetOverlayOffset(layer, 0, val.AsDouble(), flags: 1);
            });

        AddField(pSpriteCls, "oldx", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromFloat(0.0);
                if (layer == 1) return ZScriptValue.FromFloat(p.PrevWeaponOffset.X);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.PrevOffset.X : 0.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                (p.AnimationWeapon ?? p.Weapon)?.SetOverlayPrevOffset(layer, val.AsDouble(), null);
            });
        AddField(pSpriteCls, "oldy", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromFloat(32.0);
                if (layer == 1) return ZScriptValue.FromFloat(p.PrevWeaponOffset.Y);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.PrevOffset.Y : 0.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                (p.AnimationWeapon ?? p.Weapon)?.SetOverlayPrevOffset(layer, null, val.AsDouble());
            });

        AddField(pSpriteCls, "scale", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromRef(ZScriptVec2.FromVec2D(m.Scale));
                return ZScriptValue.FromRef(new ZScriptVec2(1, 1));
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p != null && val.RefVal is ZScriptVec2 v)
                    (p.AnimationWeapon ?? p.Weapon)?.SetOverlayScale(layer, v.X, v.Y);
            });

        AddField(pSpriteCls, "pivot", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromRef(ZScriptVec2.FromVec2D(m.Pivot));
                return ZScriptValue.FromRef(new ZScriptVec2(0, 0));
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p != null && val.RefVal is ZScriptVec2 v)
                    (p.AnimationWeapon ?? p.Weapon)?.SetOverlayPivot(layer, v.X, v.Y);
            });

        AddField(pSpriteCls, "rotation", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                return ZScriptValue.FromFloat(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) ? m.Rotation : 0.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p != null)
                    (p.AnimationWeapon ?? p.Weapon)?.SetOverlayRotate(layer, val.AsDouble());
            });

        AddField(pSpriteCls, "alpha", ZScriptType.Double, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromFloat(m.Alpha);
                return ZScriptValue.FromFloat(1.0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p != null)
                    (p.AnimationWeapon ?? p.Weapon)?.SetOverlayAlpha(layer, (float)val.AsDouble());
            });

        AddField(pSpriteCls, "bFlip", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return ZScriptValue.FromBool(false);
                if (layer == 1) return ZScriptValue.FromBool(p.WeaponFlipX);
                var w = p.AnimationWeapon ?? p.Weapon;
                return ZScriptValue.FromBool(w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) && (m.Flags & Weapon.PsprFlagFlip) != 0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                bool flip = val.AsBool();
                if (layer == 1) p.WeaponFlipX = flip;
                (p.AnimationWeapon ?? p.Weapon)?.SetOverlayFlags(layer, Weapon.PsprFlagFlip, flip);
            });

        AddField(pSpriteCls, "bAddWeapon", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromBool((m.Flags & Weapon.PsprFlagAddWeapon) != 0);
                return ZScriptValue.FromBool(layer != 1);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                (p?.AnimationWeapon ?? p?.Weapon)?.SetOverlayFlags(layer, Weapon.PsprFlagAddWeapon, val.AsBool());
            });

        AddField(pSpriteCls, "bAddBob", ZScriptType.Bool, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m))
                    return ZScriptValue.FromBool((m.Flags & Weapon.PsprFlagAddBob) != 0);
                return ZScriptValue.FromBool(true);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                (p?.AnimationWeapon ?? p?.Weapon)?.SetOverlayFlags(layer, Weapon.PsprFlagAddBob, val.AsBool());
            });

        AddField(pSpriteCls, "CurState", ZScriptType.State, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var fs = GetPSpriteFrameState(p, layer);
                return ZScriptValue.FromRef(fs?.Frame);
            }, readOnly: true);

        AddField(pSpriteCls, "tics", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var fs = GetPSpriteFrameState(p, layer);
                return ZScriptValue.FromInt(fs?.CurrentTick ?? 0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w == null) return;
                if (layer == 1) w.FrameState.CurrentTick = val.AsInt();
                else if (layer == 1000) w.FlashState.CurrentTick = val.AsInt();
                else if (w.Overlays != null && w.Overlays.TryGetValue(layer, out var ov))
                {
                    ov.CurrentTick = val.AsInt();
                    w.Overlays[layer] = ov;
                }
            });

        AddField(pSpriteCls, "frame", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) && m.FrameOverride >= 0)
                    return ZScriptValue.FromInt(m.FrameOverride);
                var fs = GetPSpriteFrameState(p, layer);
                return ZScriptValue.FromInt(fs?.Frame.Frame ?? 0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                (p?.AnimationWeapon ?? p?.Weapon)?.SetOverlayFrame(layer, val.AsInt());
            });

        AddField(pSpriteCls, "sprite", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w?.OverlayMeta != null && w.OverlayMeta.TryGetValue(layer, out var m) && m.SpriteIndexOverride >= 0)
                    return ZScriptValue.FromInt(m.SpriteIndexOverride);
                var fs = GetPSpriteFrameState(p, layer);
                return ZScriptValue.FromInt(fs?.Frame.SpriteIndex ?? 0);
            },
            (_, self, val) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                (p?.AnimationWeapon ?? p?.Weapon)?.SetOverlaySprite(layer, val.AsInt());
            });

        AddMethod(pSpriteCls, "SetState", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                var (p, layer) = GetPSpriteHost(self);
                if (p != null && args.Length > 0)
                    SetPSpriteState(p, layer, args[0].RefVal as EntityFrame);
            }, ("st", ZScriptType.State, null), ("pending", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(pSpriteCls, "ResetInterpolation", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                var (p, layer) = GetPSpriteHost(self);
                if (p == null) return;
                if (layer == 1)
                    p.PrevWeaponOffset = p.WeaponOffset;
                else
                    (p.AnimationWeapon ?? p.Weapon)?.ResetOverlayInterpolation(layer);
            });

        AddField(pSpriteCls, "Next", ZScriptType.ForClass(pSpriteCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var (p, layer) = GetPSpriteHost(self);
                var rt = GetRuntime(vm);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (p == null || rt == null || w == null)
                    return ZScriptValue.Null;

                // Walk active PSprite layers in deterministic ascending order:
                // layer 1 -> layer 1000 (if active) -> sorted active Overlays keys -> null
                bool flashActive = !w.FlashState.Frame.IsNullFrame && w.FlashState.Frame.BranchType != Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop;
                if (layer == 1)
                {
                    if (flashActive)
                        return ZScriptValue.FromRef(rt.WrapPSprite(p, 1000));
                    int? firstOv = FindNextOverlayLayer(w, int.MinValue);
                    return firstOv.HasValue ? ZScriptValue.FromRef(rt.WrapPSprite(p, firstOv.Value)) : ZScriptValue.Null;
                }
                if (layer == 1000)
                {
                    int? firstOv = FindNextOverlayLayer(w, int.MinValue);
                    return firstOv.HasValue ? ZScriptValue.FromRef(rt.WrapPSprite(p, firstOv.Value)) : ZScriptValue.Null;
                }
                int? nextOv = FindNextOverlayLayer(w, layer);
                return nextOv.HasValue ? ZScriptValue.FromRef(rt.WrapPSprite(p, nextOv.Value)) : ZScriptValue.Null;
            }, readOnly: true);

        AddMethod(pSpriteCls, "Destroy", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                var (p, layer) = GetPSpriteHost(self);
                var w = p?.AnimationWeapon ?? p?.Weapon;
                if (w == null) return;
                if (layer == 1000)
                {
                    w.FlashState.SetState(p!, w.Definition, "NULL", warn: false);
                }
                else if (layer != 1)
                {
                    w.Overlays?.Remove(layer);
                    w.OverlayMeta?.Remove(layer);
                }
            });

        _ = actorCls;
    }

    private static int? FindNextOverlayLayer(Weapon w, int afterLayer)
    {
        if (w.Overlays == null || w.Overlays.Count == 0)
            return null;
        int? best = null;
        foreach (var (layerId, ov) in w.Overlays)
        {
            if (layerId == 1 || layerId == 1000 || layerId <= afterLayer)
                continue;
            if (ov.Frame.IsNullFrame || ov.Frame.BranchType == Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop)
                continue;
            if (!best.HasValue || layerId < best.Value)
                best = layerId;
        }
        return best;
    }

    private static FrameState? GetPSpriteFrameState(Player? p, int layer)
    {
        var w = p?.AnimationWeapon ?? p?.Weapon;
        if (w == null) return null;
        if (layer == 1) return w.FrameState;
        if (layer == 1000) return w.FlashState;
        return w.Overlays != null && w.Overlays.TryGetValue(layer, out var ov) ? ov : null;
    }

    private static void SetPSpriteState(Player p, int layer, EntityFrame? frame)
    {
        var w = p.AnimationWeapon ?? p.Weapon;
        if (w == null) return;
        if (frame == null)
        {
            if (layer != 1 && layer != 1000)
                w.Overlays?.Remove(layer);
            return;
        }
        if (layer == 1)
        {
            w.FrameState.SetState(p, frame);
        }
        else if (layer == 1000)
        {
            w.SetFlashState(frame);
        }
        else
        {
            w.Overlays ??= new Dictionary<int, FrameState>();
            var ov = w.Overlays.TryGetValue(layer, out var existing) ? existing : new FrameState(FrameStateOptions.PlayerSprite);
            ov.SetState(p, frame);
            w.Overlays[layer] = ov;
        }
    }

    private static void RegisterLevelAndGeometryBindings(
        ZScriptClass levelCls, ZScriptClass gameInfoCls, ZScriptClass sectorCls, ZScriptClass secPlaneCls,
        ZScriptClass f3dFloorCls, ZScriptClass lineCls, ZScriptClass sideCls, ZScriptClass vertexCls,
        ZScriptClass actorCls, ZScriptClass texIdCls, ZScriptClass particleParamsCls,
        ZScriptClass sectorTagIterCls, ZScriptClass lineIdIterCls)
    {
        // FSpawnParticleParams struct fields
        AddScriptStructField(particleParamsCls, "color1", ZScriptType.Color);
        AddScriptStructField(particleParamsCls, "texture", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(particleParamsCls, "style", ZScriptType.Int);
        AddScriptStructField(particleParamsCls, "flags", ZScriptType.Int);
        AddScriptStructField(particleParamsCls, "lifetime", ZScriptType.Int);
        AddScriptStructField(particleParamsCls, "size", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "sizestep", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "pos", ZScriptType.Vector3);
        AddScriptStructField(particleParamsCls, "vel", ZScriptType.Vector3);
        AddScriptStructField(particleParamsCls, "accel", ZScriptType.Vector3);
        AddScriptStructField(particleParamsCls, "startalpha", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "fadestep", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "startroll", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "rollvel", ZScriptType.Double);
        AddScriptStructField(particleParamsCls, "rollacc", ZScriptType.Double);

        AddField(levelCls, "time", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelTime ?? 0), readOnly: true);
        AddField(levelCls, "maptime", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelTime ?? 0), readOnly: true);
        AddField(levelCls, "totaltime", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.GlobalData.TotalTime ?? 0), readOnly: true);
        AddField(levelCls, "mapname", ZScriptType.String, ZScriptScope.Data, (vm, _) => ZScriptValue.FromString(GetRuntime(vm)?.World.MapName ?? string.Empty), readOnly: true);
        AddField(levelCls, "levelname", ZScriptType.String, ZScriptScope.Data, (vm, _) => ZScriptValue.FromString(GetRuntime(vm)?.World.MapInfo.NiceName ?? GetRuntime(vm)?.World.MapName ?? string.Empty), readOnly: true);
        AddField(levelCls, "levelnum", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.MapInfo.LevelNumber ?? 0), readOnly: true);
        AddField(levelCls, "cluster", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.MapInfo.Cluster ?? 0), readOnly: true);
        AddField(levelCls, "frozen", ZScriptType.Bool, ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.GlobalFreeze ?? false),
            (vm, _, val) => { if (GetRuntime(vm) is { } rt) rt.GlobalFreeze = val.AsBool(); });
        AddField(levelCls, "gravity", ZScriptType.Double, ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromFloat((GetRuntime(vm)?.World.Gravity ?? 1.0) * 800.0),
            (vm, _, val) => { GetRuntime(vm)?.World.SetGravity(val.AsDouble() / 800.0); });
        AddField(levelCls, "aircontrol", ZScriptType.Double, ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromFloat(GetRuntime(vm)?.World.ScriptAirControl ?? Player.AirControl),
            (vm, _, val) => { if (GetRuntime(vm) is { } rt) rt.World.ScriptAirControl = val.AsDouble(); });
        AddField(levelCls, "Total_Monsters", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.TotalMonsters ?? 0), readOnly: true);
        AddField(levelCls, "Killed_Monsters", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.KillCount ?? 0), readOnly: true);
        AddField(levelCls, "Total_Items", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.TotalItems ?? 0), readOnly: true);
        AddField(levelCls, "Found_Items", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.ItemCount ?? 0), readOnly: true);
        AddField(levelCls, "Total_Secrets", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.TotalSecrets ?? 0), readOnly: true);
        AddField(levelCls, "Found_Secrets", ZScriptType.Int, ZScriptScope.Data, (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.World.LevelStats.SecretCount ?? 0), readOnly: true);

        AddField(levelCls, "Sectors", ZScriptType.ForArray(ZScriptType.ForClass(sectorCls)), ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetSectorsArray()), readOnly: true);
        AddField(levelCls, "Lines", ZScriptType.ForArray(ZScriptType.ForClass(lineCls)), ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetLinesArray()), readOnly: true);
        AddField(levelCls, "Sides", ZScriptType.ForArray(ZScriptType.ForClass(sideCls)), ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetSidesArray()), readOnly: true);
        AddField(levelCls, "Vertices", ZScriptType.ForArray(ZScriptType.ForClass(vertexCls)), ZScriptScope.Play,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GetVerticesArray()), readOnly: true);

        AddField(gameInfoCls, "gametype", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) =>
            {
                var iwad = GetRuntime(vm)?.World.ArchiveCollection.IWadInfo.IWadBaseType ?? IWadBaseType.Doom2;
                int gt = iwad == IWadBaseType.ChexQuest ? 16 : 1; // GAME_Doom = 1, GAME_Chex = 16
                return ZScriptValue.FromInt(gt);
            }, readOnly: true);
        AddField(gameInfoCls, "normforwardmove", ZScriptType.ForArray(ZScriptType.Double), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GameInfoNormForwardMoveArray), readOnly: true);
        AddField(gameInfoCls, "normsidemove", ZScriptType.ForArray(ZScriptType.Double), ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromRef(GetRuntime(vm)?.GameInfoNormSideMoveArray), readOnly: true);

        AddMethod(levelCls, "Vec2Diff", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec2 a && args[1].RefVal is ZScriptVec2 b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2(b.X - a.X, b.Y - a.Y));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2());
            }, ("v1", ZScriptType.Vector2, null), ("v2", ZScriptType.Vector2, null));

        AddMethod(levelCls, "Vec3Diff", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec3 a && args[1].RefVal is ZScriptVec3 b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3(b.X - a.X, b.Y - a.Y, b.Z - a.Z));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3());
            }, ("v1", ZScriptType.Vector3, null), ("v2", ZScriptType.Vector3, null));

        AddMethod(levelCls, "Vec2Offset", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec2 a && args[1].RefVal is ZScriptVec2 b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2(a.X + b.X, a.Y + b.Y));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec2());
            }, ("pos", ZScriptType.Vector2, null), ("dir", ZScriptType.Vector2, null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(levelCls, "Vec3Offset", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec3 a && args[1].RefVal is ZScriptVec3 b)
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z));
                else
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3());
            }, ("pos", ZScriptType.Vector3, null), ("dir", ZScriptType.Vector3, null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(levelCls, "SphericalCoords", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec3 viewpoint && args[1].RefVal is ZScriptVec3 targetPos)
                {
                    double dx = targetPos.X - viewpoint.X;
                    double dy = targetPos.Y - viewpoint.Y;
                    double dz = targetPos.Z - viewpoint.Z;
                    double horiz = Math.Sqrt(dx * dx + dy * dy);
                    double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    double targetYaw = Math.Atan2(dy, dx) * ZScriptMath.RadToDeg;
                    double targetPitch = -Math.Atan2(dz, horiz) * ZScriptMath.RadToDeg;
                    double viewYaw = 0.0;
                    double viewPitch = 0.0;
                    if (args.Length > 2 && args[2].RefVal is ZScriptVec2 viewAngles)
                    {
                        viewYaw = viewAngles.X;
                        viewPitch = viewAngles.Y;
                    }
                    double yaw = ZScriptMath.DeltaAngle(targetYaw, viewYaw);
                    double pitch = ZScriptMath.DeltaAngle(targetPitch, viewPitch);
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3(yaw, pitch, dist));
                }
                else
                {
                    res[0] = ZScriptValue.FromRef(new ZScriptVec3());
                }
            }, ("viewpoint", ZScriptType.Vector3, null), ("targetPos", ZScriptType.Vector3, null),
               ("viewAngles", ZScriptType.Vector2, ZScriptValue.Null), ("absolute", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(levelCls, "PointInSector", ZScriptType.ForClass(sectorCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not ZScriptVec2 pt) return;
                var sec = rt.World.ToSubsector(pt.X, pt.Y).Sector;
                res[0] = ZScriptValue.FromRef(rt.WrapSector(sec));
            }, ("pos", ZScriptType.Vector2, null));

        AddMethod(levelCls, "IsPointInLevel", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not ZScriptVec3 pt) { res[0] = ZScriptValue.FromBool(false); return; }
                var sub = rt.World.ToSubsector(pt.X, pt.Y);
                bool inside = sub.BoundingBox.Contains(new Vec2D(pt.X, pt.Y))
                    && pt.Z >= sub.Sector.Floor.Z && pt.Z <= sub.Sector.Ceiling.Z;
                res[0] = ZScriptValue.FromBool(inside);
            }, ("pos", ZScriptType.Vector3, null));

        AddMethod(levelCls, "ExecuteSpecial", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Zero;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                int special = args[0].AsInt();
                var activator = args.Length > 1 ? (GetEntity(args[1].RefVal as ZScriptObject) ?? rt.World.Player) : rt.World.Player;
                if (activator == null) return;
                var sArgs = new SpecialArgs(
                    args.Length > 4 ? args[4].AsInt() : 0,
                    args.Length > 5 ? args[5].AsInt() : 0,
                    args.Length > 6 ? args[6].AsInt() : 0,
                    args.Length > 7 ? args[7].AsInt() : 0,
                    args.Length > 8 ? args[8].AsInt() : 0);
                bool ok = rt.World.SpecialManager.AddActivatedLineSpecial(activator, (ZDoomLineSpecialType)special, sArgs);
                res[0] = ZScriptValue.FromInt(ok ? 1 : 0);
            },
            ("special", ZScriptType.Int, null), ("activator", ZScriptType.ForClass(actorCls), ZScriptValue.Null),
            ("linedef", ZScriptType.ForClass(lineCls), ZScriptValue.Null), ("lineside", ZScriptType.Bool, ZScriptValue.FromBool(false)),
            ("arg1", ZScriptType.Int, ZScriptValue.Zero), ("arg2", ZScriptType.Int, ZScriptValue.Zero),
            ("arg3", ZScriptType.Int, ZScriptValue.Zero), ("arg4", ZScriptType.Int, ZScriptValue.Zero),
            ("arg5", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(levelCls, "ChangeSky", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string sky1 = args[0].Kind == ZScriptRegKind.String
                    ? args[0].AsString()
                    : (rt.TryGetTextureInfo(GetTextureIndex(args[0]), out string n1, out _, out _) ? n1 : string.Empty);
                string sky2 = args.Length > 1
                    ? (args[1].Kind == ZScriptRegKind.String
                        ? args[1].AsString()
                        : (rt.TryGetTextureInfo(GetTextureIndex(args[1]), out string n2, out _, out _) ? n2 : sky1))
                    : sky1;
                if (!string.IsNullOrEmpty(sky1))
                    rt.World.ChangeSky(sky1, sky2);
            }, ("sky1", ZScriptType.Null, null), ("sky2", ZScriptType.Null, ZScriptValue.Null));

        AddMethod(levelCls, "SpawnParticle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not ZScriptObject p) return;

                string? texName = null;
                var texVal = GetStructField(p, "texture");
                if (texVal.RefVal is ZScriptObject)
                {
                    int texIdx = GetTextureIndex(texVal);
                    if (texIdx > 0 && rt.TryGetTextureInfo(texIdx, out string resolvedName, out int _, out int _) && !string.IsNullOrEmpty(resolvedName))
                        texName = resolvedName;
                }

                var colVal = GetStructField(p, "color1");
                uint argb = colVal.Kind == ZScriptRegKind.String
                    ? ZScriptColor.Parse(colVal.AsString())
                    : unchecked((uint)colVal.AsInt());
                if (argb == 0) argb = 0xFFFFFFFFu;
                Vec3F color = new(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f);

                int styleRaw = GetStructField(p, "style").AsInt();
                RenderStyle renderStyle = (uint)styleRaw < (uint)RenderStyle.Count && styleRaw != (int)RenderStyle.None
                    ? (RenderStyle)styleRaw
                    : RenderStyle.Translucent;

                int flags = GetStructField(p, "flags").AsInt();
                int lifetime = GetStructField(p, "lifetime").AsInt();
                if (lifetime <= 0) lifetime = 35;
                float size = (float)GetStructField(p, "size").AsDouble();
                if (size <= 0f) size = 1.0f;
                float sizeStep = (float)GetStructField(p, "sizestep").AsDouble();
                float startAlpha = (float)GetStructField(p, "startalpha").AsDouble();
                if (startAlpha <= 0f) startAlpha = 1.0f;
                float fadeStep = (float)GetStructField(p, "fadestep").AsDouble();
                if (fadeStep < 0f) fadeStep = startAlpha / Math.Max(1, lifetime);
                float startRoll = (float)(GetStructField(p, "startroll").AsDouble() * ZScriptMath.DegToRad);
                float rollVel = (float)(GetStructField(p, "rollvel").AsDouble() * ZScriptMath.DegToRad);
                float rollAcc = (float)(GetStructField(p, "rollacc").AsDouble() * ZScriptMath.DegToRad);
                var posV = GetStructField(p, "pos").RefVal as ZScriptVec3 ?? new ZScriptVec3();
                var velV = GetStructField(p, "vel").RefVal as ZScriptVec3 ?? new ZScriptVec3();
                var accV = GetStructField(p, "accel").RefVal as ZScriptVec3 ?? new ZScriptVec3();
                rt.World.Particles.Spawn(
                    new Vec3F((float)posV.X, (float)posV.Y, (float)posV.Z),
                    new Vec3F((float)velV.X, (float)velV.Y, (float)velV.Z),
                    new Vec3F((float)accV.X, (float)accV.Y, (float)accV.Z),
                    color, size, sizeStep, startAlpha, fadeStep, lifetime,
                    fullbright: (flags & 1) != 0, noTimeFreeze: (flags & 32) != 0,
                    textureName: texName, renderStyle: renderStyle,
                    startRollRadians: startRoll, rollVelRadians: rollVel, rollAccelRadians: rollAcc);
            }, ("p", ZScriptType.ForClass(particleParamsCls), null));

        AddMethod(levelCls, "CreateSectorTagIterator", ZScriptType.ForClass(sectorTagIterCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var ids = new List<int>();
                if (rt != null && args.Length > 0)
                {
                    int tag = args[0].AsInt();
                    var sectors = rt.World.FindBySectorTag(tag);
                    for (int i = 0; i < sectors.Count; i++)
                        ids.Add(sectors[i].Id);
                }
                res[0] = ZScriptValue.FromRef(sectorTagIterCls.CreateInstance(0, new ZScriptIntEnumerator(ids)));
            }, ("tag", ZScriptType.Int, null), ("defline", ZScriptType.ForClass(lineCls), ZScriptValue.Null));

        AddMethod(levelCls, "CreateLineIdIterator", ZScriptType.ForClass(lineIdIterCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var ids = new List<int>();
                if (rt != null && args.Length > 0)
                {
                    int tag = args[0].AsInt();
                    foreach (var line in rt.World.FindByLineId(tag))
                        ids.Add(line.Id);
                }
                res[0] = ZScriptValue.FromRef(lineIdIterCls.CreateInstance(0, new ZScriptIntEnumerator(ids)));
            }, ("tag", ZScriptType.Int, null));

        AddMethod(sectorTagIterCls, "Next", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(self?.NativeHost is ZScriptIntEnumerator en && en.MoveNext() ? en.Current : -1);
            });
        AddMethod(lineIdIterCls, "Next", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(self?.NativeHost is ZScriptIntEnumerator en && en.MoveNext() ? en.Current : -1);
            });

        // SecPlane bindings
        AddField(secPlaneCls, "d", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is SectorPlane sp ? sp.Plane.D : 0.0), readOnly: true);
        AddField(secPlaneCls, "Normal", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is SectorPlane sp
                ? new ZScriptVec3(sp.Plane.A, sp.Plane.B, sp.Plane.C)
                : new ZScriptVec3(0, 0, 1)), readOnly: true);
        AddMethod(secPlaneCls, "ZAtPoint", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is SectorPlane sp ? sp.Z : 0.0);
            }, ("v", ZScriptType.Vector2, null));
        AddMethod(secPlaneCls, "PointOnSide", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (self?.NativeHost is SectorPlane sp && args.Length > 0 && args[0].RefVal is ZScriptVec3 v)
                    res[0] = ZScriptValue.FromInt(v.Z < sp.Z ? -1 : (v.Z > sp.Z ? 1 : 0));
                else
                    res[0] = ZScriptValue.Zero;
            }, ("pos", ZScriptType.Vector3, null));
        AddMethod(secPlaneCls, "ChangeHeight", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is SectorPlane sp && args.Length > 0)
                {
                    sp.SetZ(sp.Z + args[0].AsDouble());
                    GetRuntime(vm)?.World.InvokeSectorMove(sp);
                }
            }, ("diff", ZScriptType.Double, null));

        // F3DFloor bindings
        AddField(f3dFloorCls, "top", ZScriptType.ForClass(secPlaneCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector3D s3d ? GetRuntime(vm)?.WrapSectorPlane(s3d.ControlTop) : null), readOnly: true);
        AddField(f3dFloorCls, "bottom", ZScriptType.ForClass(secPlaneCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector3D s3d ? GetRuntime(vm)?.WrapSectorPlane(s3d.ControlBottom) : null), readOnly: true);
        AddField(f3dFloorCls, "model", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector3D s3d ? GetRuntime(vm)?.WrapSector(s3d.ControlSector) : null), readOnly: true);
        AddField(f3dFloorCls, "target", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector3D s3d ? GetRuntime(vm)?.WrapSector(s3d.ParentSector) : null), readOnly: true);
        AddField(f3dFloorCls, "flags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector3D s3d ? (int)s3d.Flags : 0), readOnly: true);
        AddField(f3dFloorCls, "alpha", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector3D s3d ? (int)Math.Clamp(s3d.Alpha * 255f, 0f, 255f) : 255), readOnly: true);

        // Sector bindings
        sectorCls.Constants["floor"] = ZScriptValue.FromInt(0);
        sectorCls.Constants["ceiling"] = ZScriptValue.FromInt(1);

        AddMethod(sectorCls, "Index", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is Sector s ? s.Id : -1); });
        AddField(sectorCls, "lightlevel", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector s ? s.LightLevel : 0),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.SetLightLevel((short)val.AsInt(), 0); });
        AddField(sectorCls, "floorplane", ZScriptType.ForClass(secPlaneCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector s ? GetRuntime(vm)?.WrapSectorPlane(s.Floor) : null), readOnly: true);
        AddField(sectorCls, "ceilingplane", ZScriptType.ForClass(secPlaneCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Sector s ? GetRuntime(vm)?.WrapSectorPlane(s.Ceiling) : null), readOnly: true);
        AddField(sectorCls, "special", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector s ? (int)s.SectorSpecialType : 0),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.SectorSpecialType = (ZDoomSectorSpecialType)val.AsInt(); });
        AddField(sectorCls, "damageamount", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector s ? s.DamageAmount : 0),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.DamageAmount = val.AsInt(); });
        AddField(sectorCls, "damageinterval", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Sector s ? s.DamageInterval : 32),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.DamageInterval = Math.Max(1, val.AsInt()); });
        AddField(sectorCls, "friction", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Sector s ? s.Friction : Constants.DefaultFriction),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.Friction = val.AsDouble(); });
        AddField(sectorCls, "gravity", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(self?.NativeHost is Sector s ? s.Gravity : 1.0),
            (_, self, val) => { if (self?.NativeHost is Sector s) s.Gravity = val.AsDouble(); });
        AddField(sectorCls, "CenterSpot", ZScriptType.Vector2, ZScriptScope.Data,
            (_, self) =>
            {
                if (self?.NativeHost is Sector s)
                {
                    var box = s.GetBoundingBox();
                    return ZScriptValue.FromRef(new ZScriptVec2((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5));
                }
                return ZScriptValue.FromRef(new ZScriptVec2());
            }, readOnly: true);
        AddField(sectorCls, "lines", ZScriptType.ForArray(ZScriptType.ForClass(lineCls)), ZScriptScope.Play,
            (vm, self) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClass(lineCls));
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Sector s)
                {
                    for (int i = 0; i < s.Lines.Length; i++)
                        arr.Push(ZScriptValue.FromRef(rt.WrapLine(s.Lines[i])));
                }
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);
        AddField(sectorCls, "thinglist", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (vm, self) =>
            {
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Sector s && s.Entities.Head != null)
                    return ZScriptValue.FromRef(rt.GetOrWrapEntity(s.Entities.Head.Value));
                return ZScriptValue.Null;
            }, readOnly: true);

        AddMethod(sectorCls, "FloorZAt", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(self?.NativeHost is Sector s ? s.Floor.Z : 0.0); },
            ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));
        AddMethod(sectorCls, "CeilingZAt", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(self?.NativeHost is Sector s ? s.Ceiling.Z : 0.0); },
            ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));

        AddMultiReturnMethod(sectorCls, "NextLowestFloorAt",
            [ZScriptType.Double, ZScriptType.ForClass(sectorCls), ZScriptType.ForClass(f3dFloorCls)],
            ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 3;
                if (self?.NativeHost is not Sector s)
                {
                    res[0] = ZScriptValue.FromFloat(0.0);
                    res[1] = ZScriptValue.Null;
                    res[2] = ZScriptValue.Null;
                    return;
                }

                double z = args.Length > 2 ? args[2].AsDouble() : s.Floor.Z;
                double steph = args.Length > 4 ? args[4].AsDouble() : 0.0;
                double bestZ = s.Floor.Z;
                Sector3D? best3D = null;
                var sectors3D = s.Sectors3D;
                for (int i = 0; i < sectors3D.Length; i++)
                {
                    var s3d = sectors3D[i];
                    if (!s3d.IsSolid)
                        continue;
                    double topZ = s3d.ControlTop.Z;
                    if (topZ <= z + steph && topZ > bestZ)
                    {
                        bestZ = topZ;
                        best3D = s3d;
                    }
                }

                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromFloat(bestZ);
                res[1] = ZScriptValue.FromRef(best3D != null ? rt?.WrapSector(best3D.ControlSector) : self);
                res[2] = ZScriptValue.FromRef(best3D != null ? rt?.WrapSector3D(best3D) : null);
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("z", ZScriptType.Double, null),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("steph", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));

        AddMultiReturnMethod(sectorCls, "NextHighestCeilingAt",
            [ZScriptType.Double, ZScriptType.ForClass(sectorCls), ZScriptType.ForClass(f3dFloorCls)],
            ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 3;
                if (self?.NativeHost is not Sector s)
                {
                    res[0] = ZScriptValue.FromFloat(0.0);
                    res[1] = ZScriptValue.Null;
                    res[2] = ZScriptValue.Null;
                    return;
                }

                double ztop = args.Length > 3 ? args[3].AsDouble() : (args.Length > 2 ? args[2].AsDouble() : s.Ceiling.Z);
                double bestZ = s.Ceiling.Z;
                Sector3D? best3D = null;
                var sectors3D = s.Sectors3D;
                for (int i = 0; i < sectors3D.Length; i++)
                {
                    var s3d = sectors3D[i];
                    if (!s3d.IsSolid)
                        continue;
                    double bottomZ = s3d.ControlBottom.Z;
                    if (bottomZ >= ztop && bottomZ < bestZ)
                    {
                        bestZ = bottomZ;
                        best3D = s3d;
                    }
                }

                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromFloat(bestZ);
                res[1] = ZScriptValue.FromRef(best3D != null ? rt?.WrapSector(best3D.ControlSector) : self);
                res[2] = ZScriptValue.FromRef(best3D != null ? rt?.WrapSector3D(best3D) : null);
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("z", ZScriptType.Double, null),
               ("ztop", ZScriptType.Double, ZScriptValue.FromFloat(0.0)), ("flags", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(sectorCls, "GetTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int texIdx = 0;
                if (self?.NativeHost is Sector s)
                {
                    int pos = args.Length > 0 ? args[0].AsInt() : 0;
                    texIdx = pos == 1 ? s.Ceiling.TextureHandle : s.Floor.TextureHandle;
                }
                res[0] = ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(texIdx) : texIdCls.CreateInstance(0, texIdx));
            }, ("pos", ZScriptType.Int, null));
        AddMethod(sectorCls, "SetTexture", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || self?.NativeHost is not Sector s || args.Length < 2) return;
                int pos = args[0].AsInt();
                int texIdx = GetTextureIndex(args[1]);
                rt.World.SetPlaneTexture(pos == 1 ? s.Ceiling : s.Floor, texIdx);
            }, ("pos", ZScriptType.Int, null), ("tex", ZScriptType.Null, null), ("floor_or_ceiling", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        // Vertex bindings
        AddField(vertexCls, "p", ZScriptType.Vector2, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is ZScriptVertexHost vh
                ? new ZScriptVec2(vh.Position.X, vh.Position.Y)
                : new ZScriptVec2()), readOnly: true);
        AddMethod(vertexCls, "Index", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is ZScriptVertexHost vh ? vh.Index : -1); });

        // Line bindings
        lineCls.Constants["ML_BLOCKING"] = ZScriptValue.FromInt(0x0001);
        lineCls.Constants["ML_BLOCKMONSTERS"] = ZScriptValue.FromInt(0x0002);
        lineCls.Constants["ML_TWOSIDED"] = ZScriptValue.FromInt(0x0004);
        lineCls.Constants["ML_DONTPEGTOP"] = ZScriptValue.FromInt(0x0008);
        lineCls.Constants["ML_DONTPEGBOTTOM"] = ZScriptValue.FromInt(0x0010);
        lineCls.Constants["ML_SECRET"] = ZScriptValue.FromInt(0x0020);
        lineCls.Constants["ML_SOUNDBLOCK"] = ZScriptValue.FromInt(0x0040);
        lineCls.Constants["ML_DONTDRAW"] = ZScriptValue.FromInt(0x0080);
        lineCls.Constants["ML_MAPPED"] = ZScriptValue.FromInt(0x0100);
        lineCls.Constants["ML_REPEAT_SPECIAL"] = ZScriptValue.FromInt(0x0200);
        lineCls.Constants["ML_BLOCKINGALL"] = ZScriptValue.FromInt(0x8000);

        AddMethod(lineCls, "Index", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is Line l ? l.Id : -1); });
        AddField(lineCls, "v1", ZScriptType.ForClass(vertexCls), ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Line l ? GetRuntime(vm)?.WrapLineVertex(l, end: false) : null), readOnly: true);
        AddField(lineCls, "v2", ZScriptType.ForClass(vertexCls), ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Line l ? GetRuntime(vm)?.WrapLineVertex(l, end: true) : null), readOnly: true);
        AddField(lineCls, "delta", ZScriptType.Vector2, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is Line l
                ? new ZScriptVec2(l.Segment.End.X - l.Segment.Start.X, l.Segment.End.Y - l.Segment.Start.Y)
                : new ZScriptVec2()), readOnly: true);
        AddField(lineCls, "flags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) =>
            {
                if (self?.NativeHost is not Line l) return ZScriptValue.Zero;
                int f = 0;
                if (l.Flags.Blocking.Players || l.Flags.Blocking.Monsters) f |= 0x0001;
                if (l.Flags.Blocking.Monsters) f |= 0x0002;
                if (l.Back != null) f |= 0x0004;
                if (l.Flags.Unpegged.Upper) f |= 0x0008;
                if (l.Flags.Unpegged.Lower) f |= 0x0010;
                if (l.Flags.Automap.AlwaysDraw) f |= 0x0100;
                if (l.Flags.BlockSound) f |= 0x0040;
                if (l.Flags.Automap.NeverDraw) f |= 0x0080;
                if (l.Flags.Repeat) f |= 0x0200;
                return ZScriptValue.FromInt(f);
            },
            (_, self, val) =>
            {
                if (self?.NativeHost is not Line l) return;
                int f = val.AsInt();
                l.Flags.Blocking.Players = (f & 0x0001) != 0;
                l.Flags.Blocking.Monsters = (f & 0x0003) != 0;
                l.Flags.BlockSound = (f & 0x0040) != 0;
                l.Flags.Repeat = (f & 0x0200) != 0;
            });
        AddField(lineCls, "activation", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Line l ? (int)l.Special.ActivationType : 0), readOnly: true);
        AddField(lineCls, "special", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(self?.NativeHost is Line l ? (int)l.Special.LineSpecialType : 0),
            (_, self, val) => { if (self?.NativeHost is Line l) l.UpdateSpecial((ZDoomLineSpecialType)val.AsInt()); });
        AddField(lineCls, "args", ZScriptType.ForArray(ZScriptType.Int), ZScriptScope.Play,
            (_, self) =>
            {
                var arr = new ZScriptArray(ZScriptType.Int, (index, value) =>
                {
                    if (index < 0 || index > 4 || self?.NativeHost is not Line l) return;
                    var a = l.Args;
                    switch (index)
                    {
                        case 0: a.Arg0 = value.AsInt(); break;
                        case 1: a.Arg1 = value.AsInt(); break;
                        case 2: a.Arg2 = value.AsInt(); break;
                        case 3: a.Arg3 = value.AsInt(); break;
                        case 4: a.Arg4 = value.AsInt(); break;
                    }
                    l.Args = a;
                });
                if (self?.NativeHost is Line ln)
                {
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg0));
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg1));
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg2));
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg3));
                    arr.Push(ZScriptValue.FromInt(ln.Args.Arg4));
                }
                else arr.Resize(5);
                return ZScriptValue.FromRef(arr);
            });
        AddField(lineCls, "sidedef", ZScriptType.ForArray(ZScriptType.ForClass(sideCls)), ZScriptScope.Play,
            (vm, self) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClass(sideCls));
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Line l)
                {
                    arr.Push(ZScriptValue.FromRef(rt.WrapSide(l.Front)));
                    arr.Push(l.Back != null ? ZScriptValue.FromRef(rt.WrapSide(l.Back)) : ZScriptValue.Null);
                }
                else arr.Resize(2);
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);
        AddField(lineCls, "frontsector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Line l ? GetRuntime(vm)?.WrapSector(l.Front.Sector) : null), readOnly: true);
        AddField(lineCls, "backsector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Line l && l.Back != null ? GetRuntime(vm)?.WrapSector(l.Back.Sector) : null), readOnly: true);
        AddMethod(lineCls, "Activate", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                var rt = GetRuntime(vm);
                if (rt == null || self?.NativeHost is not Line l) return;
                var activator = args.Length > 0 ? (GetEntity(args[0].RefVal as ZScriptObject) ?? rt.World.Player) : rt.World.Player;
                if (activator == null) return;
                int actType = args.Length > 2 ? args[2].AsInt() : 2;
                var ctx = actType switch
                {
                    1 => ActivationContext.CrossLine,
                    8 => ActivationContext.HitscanImpactsWall,
                    _ => ActivationContext.UseLine
                };
                res[0] = ZScriptValue.FromBool(rt.World.ActivateSpecialLine(activator, l, ctx, activator.Position.X, activator.Position.Y));
            }, ("activator", ZScriptType.ForClass(actorCls), null), ("side", ZScriptType.Int, ZScriptValue.Zero), ("type", ZScriptType.Int, ZScriptValue.FromInt(2)));

        // Side bindings
        sideCls.Constants["top"] = ZScriptValue.FromInt(0);
        sideCls.Constants["mid"] = ZScriptValue.FromInt(1);
        sideCls.Constants["bottom"] = ZScriptValue.FromInt(2);

        AddMethod(sideCls, "Index", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is Side s ? s.Id : -1); });
        AddField(sideCls, "sector", ZScriptType.ForClass(sectorCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Side s ? GetRuntime(vm)?.WrapSector(s.Sector) : null), readOnly: true);
        AddField(sideCls, "linedef", ZScriptType.ForClass(lineCls), ZScriptScope.Play,
            (vm, self) => ZScriptValue.FromRef(self?.NativeHost is Side s ? GetRuntime(vm)?.WrapLine(s.Line) : null), readOnly: true);

        static Wall GetSideWall(Side s, int which) => which switch
        {
            0 => s.Upper,
            2 => s.Lower,
            _ => s.Middle
        };
        static WallLocation GetWallLoc(int which) => which switch
        {
            0 => WallLocation.Upper,
            2 => WallLocation.Lower,
            _ => WallLocation.Middle
        };

        AddMethod(sideCls, "GetTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int texIdx = self?.NativeHost is Side s && args.Length > 0 ? GetSideWall(s, args[0].AsInt()).TextureHandle : 0;
                res[0] = ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(texIdx) : texIdCls.CreateInstance(0, texIdx));
            }, ("which", ZScriptType.Int, null));
        AddMethod(sideCls, "SetTexture", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || self?.NativeHost is not Side s || args.Length < 2) return;
                rt.World.SetSideTexture(s, GetWallLoc(args[0].AsInt()), GetTextureIndex(args[1]));
            }, ("which", ZScriptType.Int, null), ("tex", ZScriptType.Null, null));
        AddMethod(sideCls, "GetTextureXOffset", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is Side s && args.Length > 0 ? s.Offset.X + GetSideWall(s, args[0].AsInt()).Offset.X : 0.0);
            }, ("which", ZScriptType.Int, null));
        AddMethod(sideCls, "GetTextureYOffset", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is Side s && args.Length > 0 ? s.Offset.Y + GetSideWall(s, args[0].AsInt()).Offset.Y : 0.0);
            }, ("which", ZScriptType.Int, null));
        AddMethod(sideCls, "SetTextureXOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is Side s && args.Length >= 2)
                    GetSideWall(s, args[0].AsInt()).Offset.X = (float)args[1].AsDouble();
            }, ("which", ZScriptType.Int, null), ("offset", ZScriptType.Double, null));
        AddMethod(sideCls, "SetTextureYOffset", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is Side s && args.Length >= 2)
                    GetSideWall(s, args[0].AsInt()).Offset.Y = (float)args[1].AsDouble();
            }, ("which", ZScriptType.Int, null), ("offset", ZScriptType.Double, null));
        AddMethod(sideCls, "GetTextureXScale", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is Side s && args.Length > 0 ? GetSideWall(s, args[0].AsInt()).Scale.X : 1.0);
            }, ("which", ZScriptType.Int, null));
        AddMethod(sideCls, "GetTextureYScale", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(self?.NativeHost is Side s && args.Length > 0 ? GetSideWall(s, args[0].AsInt()).Scale.Y : 1.0);
            }, ("which", ZScriptType.Int, null));
    }

    private static bool EntityMatchesTypeFilter(ZScriptVm vm, Entity e, string filter, bool matchAll)
    {
        if (matchAll || e.Definition.IsType(filter))
            return true;
        if (e.ScriptInstance is { } scriptObj)
            return scriptObj.Class.IsDescendantOf(filter);
        var cls = vm.Program.FindClass(e.Definition.Name);
        return cls != null && cls.IsDescendantOf(filter);
    }

    private static void RegisterIteratorBindings(
        ZScriptClass thinkerIterCls, ZScriptClass actorIterCls, ZScriptClass blockIterCls,
        ZScriptClass blockLinesIterCls, ZScriptClass lineTracerCls, ZScriptClass traceResultsCls,
        ZScriptClass actorCls, ZScriptClass thinkerCls, ZScriptClass lineCls, ZScriptClass sectorCls, ZScriptClass texIdCls)
    {
        AddMethod(thinkerIterCls, "Create", ZScriptType.ForClass(thinkerIterCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string filter = args.Length > 0 ? ReadStringOrName(vm, args[0]) : "Actor";
                int statNum = args.Length > 1 ? args[1].AsInt() : ZScriptThinker.MaxStatNum;
                bool allStats = statNum < 0 || statNum >= ZScriptThinker.MaxStatNum;
                bool matchAll = string.IsNullOrEmpty(filter) ||
                    filter.Equals("Actor", StringComparison.OrdinalIgnoreCase) ||
                    filter.Equals("Thinker", StringComparison.OrdinalIgnoreCase);
                var rt = GetRuntime(vm);

                // Zero-allocation direct bucket path for leaf Inventory classes on STAT_INVENTORY
                if (rt != null && !allStats && statNum == ZScriptThinker.StatInventory && !matchAll &&
                    rt.TryGetLeafAttachedInventoryBucket(filter, out var leafBucket))
                {
                    var fastEnum = new ZScriptObjectEnumerator(leafBucket, rt);
                    var fastIter = thinkerIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), fastEnum);
                    res[0] = ZScriptValue.FromRef(fastIter);
                    return;
                }

                var list = new List<ZScriptObject>();
                if (rt != null)
                {
                    if (allStats || statNum == ZScriptThinker.StatDefault)
                    {
                        for (var e = rt.World.EntityManager.Head; e != null; e = e.Next)
                        {
                            if (e.IsDisposed || !EntityMatchesTypeFilter(vm, e, filter, matchAll)) continue;
                            var wrapped = rt.GetOrWrapEntity(e);
                            if (!allStats && wrapped is ZScriptThinker et && et.StatNum != statNum) continue;
                            list.Add(wrapped);
                        }
                    }
                    if (allStats || statNum == ZScriptThinker.StatInventory)
                    {
                        rt.CollectAttachedInventory(filter, matchAll, list);
                    }
                    foreach (var t in vm.Thinkers.Thinkers)
                    {
                        if (t.IsDestroyed || t.NativeHost != null) continue;
                        if (!allStats && t.StatNum != statNum) continue;
                        if (matchAll || t.Class.IsDescendantOf(filter))
                            list.Add(t);
                    }
                }
                var iterObj = thinkerIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("type", ZScriptType.Null, ZScriptValue.FromString("Actor")), ("statnum", ZScriptType.Int, ZScriptValue.FromInt(ZScriptThinker.MaxStatNum)));

        AddMethod(thinkerIterCls, "Next", ZScriptType.ForClass(thinkerCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (self?.NativeHost is not ZScriptObjectEnumerator en) return;
                while (en.MoveNext(vm))
                {
                    var cur = en.Current;
                    if (cur == null || cur.IsDestroyed) continue;
                    if (cur.NativeHost is Entity ent && ent.IsDisposed) continue;
                    if (cur.NativeHost is ZScriptAttachedInventory att && att.Owner.IsDisposed) continue;
                    res[0] = ZScriptValue.FromRef(cur);
                    return;
                }
            });

        AddMethod(thinkerIterCls, "__BeginPurePass", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptObjectEnumerator en)
                    en.BeginPurePass(vm);
            });

        AddMethod(thinkerIterCls, "__EndPurePass", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptObjectEnumerator en)
                    en.EndPurePass(vm);
            });

        // ActorIterator.Create(tid, type = "Actor")
        AddMethod(actorIterCls, "Create", ZScriptType.ForClass(actorIterCls), ZScriptScope.Data, ZScriptModifiers.Static,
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
                var iterObj = actorIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("tid", ZScriptType.Int, ZScriptValue.FromInt(0)), ("type", ZScriptType.Null, ZScriptValue.FromString("Actor")));

        AddMethod(actorIterCls, "Next", ZScriptType.ForClass(actorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (self?.NativeHost is not ZScriptObjectEnumerator en) return;
                while (en.MoveNext())
                {
                    var cur = en.Current;
                    if (cur == null || cur.IsDestroyed || (cur.NativeHost is Entity ent && ent.IsDisposed)) continue;
                    res[0] = ZScriptValue.FromRef(cur);
                    return;
                }
            });

        AddMethod(blockIterCls, "Create", ZScriptType.ForClass(blockIterCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var list = new List<ZScriptObject>();
                if (rt != null && args.Length >= 2 && GetEntity(args[0].RefVal as ZScriptObject) is Entity origin)
                {
                    double radius = args[1].AsDouble();
                    CollectBlockThings(rt, origin.Position.X, origin.Position.Y, radius, list);
                }
                var iterObj = blockIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("origin", ZScriptType.ForClass(actorCls), null), ("radius", ZScriptType.Double, ZScriptValue.FromFloat(128)));

        AddMethod(blockIterCls, "CreateFromPos", ZScriptType.ForClass(blockIterCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var list = new List<ZScriptObject>();
                if (rt != null && args.Length >= 5)
                    CollectBlockThings(rt, args[0].AsDouble(), args[1].AsDouble(), args[4].AsDouble(), list);
                var iterObj = blockIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("z", ZScriptType.Double, null),
               ("h", ZScriptType.Double, null), ("radius", ZScriptType.Double, null), ("checkswitchrange", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(blockIterCls, "Next", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(self?.NativeHost is ZScriptObjectEnumerator en && en.MoveNext());
            });

        AddField(blockIterCls, "thing", ZScriptType.ForClass(actorCls), ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is ZScriptObjectEnumerator en ? en.Current : null), readOnly: true);

        // BlockLinesIterator
        AddMethod(blockLinesIterCls, "Create", ZScriptType.ForClass(blockLinesIterCls), ZScriptScope.Play, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var list = new List<ZScriptObject>();
                if (rt != null && args.Length >= 2 && GetEntity(args[0].RefVal as ZScriptObject) is Entity origin)
                    CollectBlockLines(rt, origin.Position.X, origin.Position.Y, args[1].AsDouble(), list);
                var iterObj = blockLinesIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("origin", ZScriptType.ForClass(actorCls), null), ("radius", ZScriptType.Double, ZScriptValue.FromFloat(128)));

        AddMethod(blockLinesIterCls, "CreateFromPos", ZScriptType.ForClass(blockLinesIterCls), ZScriptScope.Play, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var list = new List<ZScriptObject>();
                if (rt != null && args.Length >= 3 && args[0].RefVal is ZScriptVec3 pos)
                    CollectBlockLines(rt, pos.X, pos.Y, args[2].AsDouble(), list);
                var iterObj = blockLinesIterCls.CreateInstance(vm.Thinkers.AllocateObjectId(), new ZScriptObjectEnumerator(list));
                res[0] = ZScriptValue.FromRef(iterObj);
            }, ("pos", ZScriptType.Vector3, null), ("height", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("radius", ZScriptType.Double, ZScriptValue.FromFloat(128)));

        AddMethod(blockLinesIterCls, "Next", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(self?.NativeHost is ZScriptObjectEnumerator en && en.MoveNext());
            });

        AddField(blockLinesIterCls, "CurLine", ZScriptType.ForClass(lineCls), ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is ZScriptObjectEnumerator en ? en.Current : null), readOnly: true);

        // TraceResults & LineTracer
        AddScriptStructField(traceResultsCls, "HitType", ZScriptType.Int);
        AddScriptStructField(traceResultsCls, "HitPos", ZScriptType.Vector3);
        AddScriptStructField(traceResultsCls, "HitVector", ZScriptType.Vector3);
        AddScriptStructField(traceResultsCls, "Distance", ZScriptType.Double);
        AddScriptStructField(traceResultsCls, "Fraction", ZScriptType.Double);
        AddScriptStructField(traceResultsCls, "HitActor", ZScriptType.ForClass(actorCls));
        AddScriptStructField(traceResultsCls, "HitLine", ZScriptType.ForClass(lineCls));
        AddScriptStructField(traceResultsCls, "HitSector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(traceResultsCls, "HitTexture", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(traceResultsCls, "Side", ZScriptType.Int);
        AddScriptStructField(traceResultsCls, "Tier", ZScriptType.Int);
        AddScriptStructField(traceResultsCls, "CrossedWater", ZScriptType.Bool);
        AddScriptStructField(traceResultsCls, "Crossed3DWater", ZScriptType.Bool);

        AddScriptStructField(lineTracerCls, "Results", ZScriptType.ForClass(traceResultsCls));
        AddMethod(lineTracerCls, "TraceCallback", ZScriptType.Int, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(1); }); // TRACE_Stop
        AddMethod(lineTracerCls, "Trace", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(false);
                var rt = GetRuntime(vm);
                if (rt == null || self == null || args.Length < 4) return;
                var startV = args[0].RefVal as ZScriptVec3 ?? new ZScriptVec3();
                var dirV = args[2].RefVal as ZScriptVec3 ?? new ZScriptVec3(1, 0, 0);
                double maxDist = Math.Max(0.0, args[3].AsDouble());
                int traceFlags = args.Length > 4 ? args[4].AsInt() : 0;
                bool ignoreAllActors = args.Length > 6 && args[6].AsBool();
                var ignoreEnt = args.Length > 7 ? GetEntity(args[7].RefVal as ZScriptObject) : null;

                var start = startV.ToVec3D();
                var dir = dirV.ToVec3D();
                double dirLen = dir.Length();
                if (dirLen > 1e-9) dir /= dirLen;

                var resultsField = self.Class.FindField("Results");
                var resultsObj = resultsField != null ? self.GetScriptField(resultsField).RefVal as ZScriptObject : null;
                if (resultsObj == null && resultsField != null)
                {
                    resultsObj = traceResultsCls.CreateInstance(0);
                    self.SetScriptField(resultsField, ZScriptValue.FromRef(resultsObj));
                }

                var cb = self.Class.FindMethod("TraceCallback") is { NativeImpl: null } customCb ? customCb : null;

                // Trace level geometry first to establish maximum ray distance to first blocking wall/plane
                var geomTrace = ExecuteWorldTrace(rt.World, ignoreEnt, start, dir, maxDist, traceFlags | 2);
                double geomT = geomTrace.Distance;

                // Test intersecting actors along [0, geomT] in ascending distance order so TraceCallback can Skip/Continue
                if (!ignoreAllActors && (traceFlags & 2) == 0 && geomT > 0.0)
                {
                    var actorHits = CollectWorldTraceActors(rt.World, ignoreEnt, start, dir, geomT, traceFlags);
                    if (actorHits.Count > 0)
                    {
                        for (int i = 0; i < actorHits.Count; i++)
                        {
                            var (ent, hitT) = actorHits[i];
                            if (ent.IsDisposed) continue;
                            if (resultsObj != null)
                            {
                                SetStructField(resultsObj, "HitType", ZScriptValue.FromInt(4)); // TRACE_HitActor
                                SetStructField(resultsObj, "HitPos", ZScriptValue.FromRef(ZScriptVec3.FromVec3D(start + dir * hitT)));
                                SetStructField(resultsObj, "HitVector", ZScriptValue.FromRef(ZScriptVec3.FromVec3D(dir)));
                                SetStructField(resultsObj, "Distance", ZScriptValue.FromFloat(hitT));
                                SetStructField(resultsObj, "Fraction", ZScriptValue.FromFloat(maxDist > 0.0 ? Math.Clamp(hitT / maxDist, 0.0, 1.0) : 1.0));
                                SetStructField(resultsObj, "HitActor", ZScriptValue.FromRef(rt.GetOrWrapEntity(ent)));
                                SetStructField(resultsObj, "HitLine", ZScriptValue.Null);
                                SetStructField(resultsObj, "HitSector", ZScriptValue.FromRef(rt.WrapSector(ent.Sector)));
                                SetStructField(resultsObj, "HitTexture", ZScriptValue.FromRef(rt.CreateTextureId(0)));
                                SetStructField(resultsObj, "Side", ZScriptValue.Zero);
                                SetStructField(resultsObj, "Tier", ZScriptValue.Zero);
                            }

                            if (cb == null)
                            {
                                res[0] = ZScriptValue.FromBool(true);
                                return;
                            }

                            int status = vm.InvokeMethod(cb, self, ReadOnlySpan<ZScriptValue>.Empty).AsInt();
                            if (status == 1) // TRACE_Stop
                            {
                                res[0] = ZScriptValue.FromBool(true);
                                return;
                            }
                            // TRACE_Continue (0) or TRACE_Skip (2): keep advancing to subsequent actors / geometry
                        }
                    }
                }

                // Populate Results with the geometry trace hit (or miss at maxDist)
                if (resultsObj != null)
                {
                    SetStructField(resultsObj, "HitType", ZScriptValue.FromInt(geomTrace.HitType));
                    SetStructField(resultsObj, "HitPos", ZScriptValue.FromRef(ZScriptVec3.FromVec3D(geomTrace.HitPos)));
                    SetStructField(resultsObj, "HitVector", ZScriptValue.FromRef(ZScriptVec3.FromVec3D(dir)));
                    SetStructField(resultsObj, "Distance", ZScriptValue.FromFloat(geomTrace.Distance));
                    SetStructField(resultsObj, "Fraction", ZScriptValue.FromFloat(geomTrace.Fraction));
                    SetStructField(resultsObj, "HitActor", ZScriptValue.Null);
                    SetStructField(resultsObj, "HitLine", geomTrace.HitLine != null ? ZScriptValue.FromRef(rt.WrapLine(geomTrace.HitLine)) : ZScriptValue.Null);
                    SetStructField(resultsObj, "HitSector", geomTrace.HitSector != null ? ZScriptValue.FromRef(rt.WrapSector(geomTrace.HitSector)) : ZScriptValue.Null);
                    SetStructField(resultsObj, "HitTexture", ZScriptValue.FromRef(rt.CreateTextureId(geomTrace.HitTexture)));
                    SetStructField(resultsObj, "Side", ZScriptValue.FromInt(geomTrace.LineSide));
                    SetStructField(resultsObj, "Tier", ZScriptValue.FromInt(geomTrace.LinePart));
                }

                if (geomTrace.HitType != 0 && cb != null)
                {
                    int status = vm.InvokeMethod(cb, self, ReadOnlySpan<ZScriptValue>.Empty).AsInt();
                    if (status == 2 && resultsObj != null) // TRACE_Skip
                    {
                        SetStructField(resultsObj, "HitType", ZScriptValue.Zero);
                        SetStructField(resultsObj, "HitPos", ZScriptValue.FromRef(ZScriptVec3.FromVec3D(start + dir * maxDist)));
                        SetStructField(resultsObj, "Distance", ZScriptValue.FromFloat(maxDist));
                        SetStructField(resultsObj, "Fraction", ZScriptValue.FromFloat(1.0));
                        res[0] = ZScriptValue.FromBool(false);
                        return;
                    }
                }

                res[0] = ZScriptValue.FromBool(geomTrace.HitType != 0);
            },
            ("start", ZScriptType.Vector3, null), ("sec", ZScriptType.ForClass(sectorCls), null),
            ("direction", ZScriptType.Vector3, null), ("maxDist", ZScriptType.Double, null),
            ("traceFlags", ZScriptType.Int, ZScriptValue.Zero),
            ("wallMask", ZScriptType.Int, ZScriptValue.FromInt(-1)),
            ("ignoreAllActors", ZScriptType.Bool, ZScriptValue.FromBool(false)),
            ("ignore", ZScriptType.ForClass(actorCls), ZScriptValue.Null));
    }

    private static List<(Entity Ent, double T)> CollectWorldTraceActors(IWorld world, Entity? ignoreEnt, Vec3D start, Vec3D dir, double maxT, int flags)
    {
        var hits = new List<(Entity Ent, double T)>();
        bool allActors = (flags & 1) != 0;    // TRF_ALLACTORS
        bool solidActors = (flags & 16) != 0; // TRF_SOLIDACTORS

        double invDx = Math.Abs(dir.X) > 1e-9 ? 1.0 / dir.X : double.PositiveInfinity;
        double invDy = Math.Abs(dir.Y) > 1e-9 ? 1.0 / dir.Y : double.PositiveInfinity;
        double invDz = Math.Abs(dir.Z) > 1e-9 ? 1.0 / dir.Z : double.PositiveInfinity;

        Vec3D rayEnd = start + dir * maxT;
        if (!world.TryClipSegmentToBlockmap(start.XY, rayEnd.XY, out var clipStart, out var clipEnd))
            return hits;

        var bm = world.Blockmap;
        var entities = world.DataCache.Entities;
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

                if (ent.IsDisposed || ReferenceEquals(ent, ignoreEnt))
                    continue;
                if (allActors)
                {
                    if ((ent.ZDoomFlags & ZDoomEntityFlags.NoInteraction) != 0)
                        continue;
                }
                else if (solidActors)
                {
                    if (!ent.Flags.Solid())
                        continue;
                }
                else if (!ent.Flags.Shootable() && !ent.Flags.Solid())
                {
                    continue;
                }

                double tMin = 0.0;
                double tMax = maxT;
                if (!RayAxisSlab(start.X, invDx, ent.Position.X - ent.Radius, ent.Position.X + ent.Radius, ref tMin, ref tMax))
                    continue;
                if (!RayAxisSlab(start.Y, invDy, ent.Position.Y - ent.Radius, ent.Position.Y + ent.Radius, ref tMin, ref tMax))
                    continue;
                if (!RayAxisSlab(start.Z, invDz, ent.Position.Z, ent.Position.Z + Math.Max(1.0, ent.Height), ref tMin, ref tMax))
                    continue;

                if (tMin >= 0.0 && tMin <= maxT)
                    hits.Add((ent, tMin));
            }
        }

        if (hits.Count > 1)
            hits.Sort((a, b) => a.T.CompareTo(b.T));
        return hits;
    }

    private static void CollectBlockThings(ZScriptWorldRuntime rt, double cx, double cy, double radius, List<ZScriptObject> list)
    {
        if (radius < 0) return;
        double rSq = radius * radius;
        int checkCounter = ++WorldStatic.CheckCounter;
        var blockmap = rt.World.Blockmap;
        var dataEntities = rt.World.DataCache.Entities;
        var it = blockmap.CreateBoxIteration(cx, cy, radius);
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref blockmap.Entities[by * it.Width + bx];
                for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                {
                    var e = dataEntities[block.EntityIndices[i]];
                    if (e.BlockmapCount == checkCounter) continue;
                    e.BlockmapCount = checkCounter;
                    if (e.IsDisposed) continue;
                    double dx = e.Position.X - cx;
                    double dy = e.Position.Y - cy;
                    if (dx * dx + dy * dy <= rSq)
                        list.Add(rt.GetOrWrapEntity(e));
                }
            }
        }
    }

    private static void CollectBlockLines(ZScriptWorldRuntime rt, double cx, double cy, double radius, List<ZScriptObject> list)
    {
        if (radius < 0) return;
        int checkCounter = ++WorldStatic.CheckCounter;
        var blockmap = rt.World.Blockmap;
        var worldLines = rt.World.Lines;
        var it = blockmap.CreateBoxIteration(cx, cy, radius);
        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                var block = blockmap.Lines[by * it.Width + bx];
                int end = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < end; i++)
                {
                    int lineId = blockmap.BlockLines[i].LineId;
                    if ((uint)lineId >= (uint)worldLines.Count) continue;
                    var line = worldLines[lineId];
                    if (line.BlockmapCount == checkCounter) continue;
                    line.BlockmapCount = checkCounter;
                    if (rt.WrapLine(line) is { } wrapped)
                        list.Add(wrapped);
                }
            }
        }
    }

    private static void RegisterSystemBindings(
        ZScriptClass cvarCls, ZScriptClass consoleCls, ZScriptClass quatCls,
        ZScriptClass texIdCls, ZScriptClass texManCls, ZScriptClass canvasCls, ZScriptClass wadsCls,
        ZScriptClass fontCls, ZScriptClass shape2DCls, ZScriptClass shape2DTransformCls, ZScriptClass stringTableCls)
    {
        AddMethod(cvarCls, "FindCVar", ZScriptType.ForClass(cvarCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                var rt = GetRuntime(vm);
                if (rt != null && rt.TryGetCVar(name, out var cvar))
                    res[0] = ZScriptValue.FromRef(cvarCls.CreateInstance(0, cvar));
                else
                    res[0] = ZScriptValue.Null;
            }, ("name", ZScriptType.Null, null));

        AddMethod(cvarCls, "GetCVar", ZScriptType.ForClass(cvarCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                var rt = GetRuntime(vm);
                if (rt != null && rt.TryGetCVar(name, out var cvar))
                    res[0] = ZScriptValue.FromRef(cvarCls.CreateInstance(0, cvar));
                else
                    res[0] = ZScriptValue.Null;
            }, ("name", ZScriptType.Null, null), ("player", ZScriptType.Null, null));

        AddMethod(cvarCls, "GetInt", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt((self?.NativeHost as ZScriptCVar)?.IntValue ?? 0); });
        AddMethod(cvarCls, "GetBool", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool((self?.NativeHost as ZScriptCVar)?.BoolValue ?? false); });
        AddMethod(cvarCls, "GetFloat", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat((self?.NativeHost as ZScriptCVar)?.FloatValue ?? 0.0); });
        AddMethod(cvarCls, "GetString", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromString((self?.NativeHost as ZScriptCVar)?.StringValue ?? string.Empty); });
        AddMethod(cvarCls, "SetInt", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self?.NativeHost is ZScriptCVar cv && args.Length > 0) cv.SetInt(args[0].AsInt()); }, ("val", ZScriptType.Int, null));
        AddMethod(cvarCls, "SetBool", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self?.NativeHost is ZScriptCVar cv && args.Length > 0) cv.SetBool(args[0].AsBool()); }, ("val", ZScriptType.Bool, null));
        AddMethod(cvarCls, "SetFloat", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self?.NativeHost is ZScriptCVar cv && args.Length > 0) cv.SetFloat(args[0].AsDouble()); }, ("val", ZScriptType.Double, null));
        AddMethod(cvarCls, "SetString", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self?.NativeHost is ZScriptCVar cv && args.Length > 0) cv.SetString(args[0].AsString()); }, ("val", ZScriptType.String, null));
        AddMethod(cvarCls, "ResetToDefault", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) => { rc = 0; (self?.NativeHost as ZScriptCVar)?.ResetToDefault(); });
        AddMethod(cvarCls, "GetDefaultInt", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt((self?.NativeHost as ZScriptCVar)?.DefaultIntValue ?? 0); });
        AddMethod(cvarCls, "GetDefaultBool", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool((self?.NativeHost as ZScriptCVar)?.DefaultBoolValue ?? false); });
        AddMethod(cvarCls, "GetDefaultFloat", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat((self?.NativeHost as ZScriptCVar)?.DefaultFloatValue ?? 0.0); });
        AddMethod(cvarCls, "GetDefaultString", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromString((self?.NativeHost as ZScriptCVar)?.DefaultValue ?? string.Empty); });

        AddMethod(consoleCls, "Printf", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length == 0) return;
                string msg = args.Length == 1
                    ? args[0].AsString()
                    : ZScriptVm.FormatZScriptString(args[0].AsString(), args[1..]);
                if (vm.PrintHandler != null) vm.PrintHandler(msg);
                else HelionLog.Info($"[ZScript] {msg}");
            }, ("fmt", ZScriptType.String, null));

        AddMethod(quatCls, "FromAngles", ZScriptType.Quat, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                double yaw = args.Length > 0 ? args[0].AsDouble() : 0;
                double pitch = args.Length > 1 ? args[1].AsDouble() : 0;
                double roll = args.Length > 2 ? args[2].AsDouble() : 0;
                res[0] = ZScriptValue.FromRef(ZScriptQuat.FromAngles(yaw, pitch, roll));
            }, ("yaw", ZScriptType.Double, null), ("pitch", ZScriptType.Double, null), ("roll", ZScriptType.Double, null));

        AddMethod(stringTableCls, "Localize", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string key = args.Length > 0 ? args[0].AsString() : string.Empty;
                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromString(rt != null ? rt.World.ArchiveCollection.Language.GetMessage(key) : key);
            }, ("val", ZScriptType.String, null));

        // TextureId & TexMan
        AddScriptStructField(texIdCls, "TexIndex", ZScriptType.Int);
        AddMethod(texIdCls, "IsValid", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(GetTextureIndex(self) > 0); });
        AddMethod(texIdCls, "IsNull", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(GetTextureIndex(self) <= 0); });
        AddMethod(texIdCls, "SetNull", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self != null)
                {
                    self.NativeHost = 0;
                    SetStructField(self, "TexIndex", ZScriptValue.FromInt(0));
                }
            });

        texManCls.Constants["Type_Any"] = ZScriptValue.FromInt(0);
        texManCls.Constants["Type_Wall"] = ZScriptValue.FromInt(1);
        texManCls.Constants["Type_Flat"] = ZScriptValue.FromInt(2);
        texManCls.Constants["Type_Sprite"] = ZScriptValue.FromInt(3);
        texManCls.Constants["Type_WallPatch"] = ZScriptValue.FromInt(4);
        texManCls.Constants["Type_Build"] = ZScriptValue.FromInt(5);
        texManCls.Constants["Type_SkinSprite"] = ZScriptValue.FromInt(6);
        texManCls.Constants["Type_Decal"] = ZScriptValue.FromInt(7);
        texManCls.Constants["Type_MiscPatch"] = ZScriptValue.FromInt(8);
        texManCls.Constants["Type_FontChar"] = ZScriptValue.FromInt(9);
        texManCls.Constants["Type_Override"] = ZScriptValue.FromInt(10);
        texManCls.Constants["Type_FirstDefined"] = ZScriptValue.FromInt(11);
        texManCls.Constants["TryAny"] = ZScriptValue.FromInt(1);
        texManCls.Constants["DontCreate"] = ZScriptValue.FromInt(2);
        texManCls.Constants["UseTexture"] = ZScriptValue.FromInt(0);

        AddMethod(texManCls, "CheckForTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? args[0].AsString() : string.Empty;
                var rt = GetRuntime(vm);
                int idx = rt != null ? rt.ResolveTextureHandle(name) : 0;
                res[0] = ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            }, ("name", ZScriptType.String, null), ("usetype", ZScriptType.Int, ZScriptValue.FromInt(0)), ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)));

        AddMethod(texManCls, "GetName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                int idx = args.Length > 0 ? GetTextureIndex(args[0]) : 0;
                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromString(rt != null && rt.TryGetTextureInfo(idx, out string name, out int _, out int _) ? name : string.Empty);
            }, ("tex", ZScriptType.Null, null));

        AddMultiReturnMethod(texManCls, "GetSize", [ZScriptType.Int, ZScriptType.Int], ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 2;
                int w = 0, h = 0;
                int idx = args.Length > 0 ? GetTextureIndex(args[0]) : 0;
                var rt = GetRuntime(vm);
                if (rt != null && rt.TryGetTextureInfo(idx, out string _, out int tw, out int th))
                {
                    w = tw;
                    h = th;
                }
                res[0] = ZScriptValue.FromInt(w);
                res[1] = ZScriptValue.FromInt(h);
            }, ("tex", ZScriptType.Null, null));

        AddMethod(texManCls, "GetScaledSize", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                double w = 0, h = 0;
                int idx = args.Length > 0 ? GetTextureIndex(args[0]) : 0;
                var rt = GetRuntime(vm);
                if (rt != null && rt.TryGetTextureInfo(idx, out string _, out int tw, out int th))
                {
                    w = tw;
                    h = th;
                }
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(w, h));
            }, ("tex", ZScriptType.Null, null));

        AddMethod(texManCls, "GetCanvas", ZScriptType.ForClass(canvasCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? args[0].AsString() : string.Empty;
                res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.GetCanvas(name));
            }, ("texture", ZScriptType.String, null));

        // Canvas bindings (ANIMDEFS CanvasTexture)
        AddMethod(canvasCls, "GetWidth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt((self?.NativeHost as ZScriptCanvas)?.Width ?? 0); });
        AddMethod(canvasCls, "GetHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt((self?.NativeHost as ZScriptCanvas)?.Height ?? 0); });
        AddMethod(canvasCls, "Clear", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptCanvas canvas && args.Length >= 5)
                {
                    canvas.LastClearColor = unchecked((uint)args[4].AsInt());
                    canvas.HasBeenCleared = true;
                }
            }, ("x", ZScriptType.Int, null), ("y", ZScriptType.Int, null), ("w", ZScriptType.Int, null),
               ("h", ZScriptType.Int, null), ("color", ZScriptType.Color, null), ("palcolor", ZScriptType.Int, ZScriptValue.FromInt(-1)));
        AddMethod(canvasCls, "Dim", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, _, _, out rc) => { rc = 0; },
            ("col", ZScriptType.Color, null), ("amount", ZScriptType.Double, null),
            ("x", ZScriptType.Int, null), ("y", ZScriptType.Int, null), ("w", ZScriptType.Int, null), ("h", ZScriptType.Int, null));
        AddMethod(canvasCls, "DrawLine", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, _, _, out rc) => { rc = 0; },
            ("x0", ZScriptType.Int, null), ("y0", ZScriptType.Int, null), ("x1", ZScriptType.Int, null),
            ("y1", ZScriptType.Int, null), ("color", ZScriptType.Color, null), ("alpha", ZScriptType.Int, ZScriptValue.FromInt(255)));
        AddMethod(canvasCls, "DrawTexture", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.VarArg,
            (_, _, _, _, out rc) => { rc = 0; },
            ("tex", ZScriptType.Null, null), ("animate", ZScriptType.Bool, null), ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));
        AddMethod(canvasCls, "DrawText", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.VarArg,
            (_, _, _, _, out rc) => { rc = 0; },
            ("font", ZScriptType.Null, null), ("normalcolor", ZScriptType.Int, null),
            ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null), ("text", ZScriptType.String, null));

        // Wads lump-query static class (clearscope)
        wadsCls.Constants["AnyNamespace"] = ZScriptValue.FromInt(-1);
        wadsCls.Constants["GlobalNamespace"] = ZScriptValue.FromInt(0);
        wadsCls.Constants["SpriteNamespace"] = ZScriptValue.FromInt(1);
        wadsCls.Constants["FlatNamespace"] = ZScriptValue.FromInt(2);
        wadsCls.Constants["ColorMapNamespace"] = ZScriptValue.FromInt(3);
        wadsCls.Constants["ACSNamespace"] = ZScriptValue.FromInt(4);
        wadsCls.Constants["NewTextureNamespace"] = ZScriptValue.FromInt(5);
        wadsCls.Constants["StrifeVoicesNamespace"] = ZScriptValue.FromInt(6);
        wadsCls.Constants["HiResNamespace"] = ZScriptValue.FromInt(7);
        wadsCls.Constants["VoxelsNamespace"] = ZScriptValue.FromInt(8);
        wadsCls.Constants["ns_any"] = ZScriptValue.FromInt(-1);
        wadsCls.Constants["ns_global"] = ZScriptValue.FromInt(0);
        wadsCls.Constants["ns_sprites"] = ZScriptValue.FromInt(1);
        wadsCls.Constants["ns_flats"] = ZScriptValue.FromInt(2);
        wadsCls.Constants["ns_colormaps"] = ZScriptValue.FromInt(3);
        wadsCls.Constants["ns_acslibrary"] = ZScriptValue.FromInt(4);
        wadsCls.Constants["ns_newtextures"] = ZScriptValue.FromInt(5);
        wadsCls.Constants["ns_strifevoices"] = ZScriptValue.FromInt(6);
        wadsCls.Constants["ns_hires"] = ZScriptValue.FromInt(7);
        wadsCls.Constants["ns_voxels"] = ZScriptValue.FromInt(8);

        AddMethod(wadsCls, "FindLump", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(-1);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(name)) return;
                int startLump = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 0;
                int ns = args.Length > 2 ? args[2].AsInt() : 0;
                res[0] = ZScriptValue.FromInt(rt.FindWadLumpCached(name, startLump, ns, MatchesWadNamespace));
            }, ("name", ZScriptType.Null, null), ("startlump", ZScriptType.Int, ZScriptValue.Zero), ("ns", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(wadsCls, "FindLumpFullName", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(-1);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = ReadStringOrName(vm, args[0]).Replace('\\', '/');
                int startLump = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 0;
                bool noExt = args.Length > 2 && args[2].AsBool();
                res[0] = ZScriptValue.FromInt(rt.FindWadLumpFullNameCached(name, startLump, noExt));
            }, ("name", ZScriptType.Null, null), ("startlump", ZScriptType.Int, ZScriptValue.Zero), ("noext", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(wadsCls, "CheckNumForName", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(-1);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = ReadStringOrName(vm, args[0]);
                int ns = args.Length > 1 ? args[1].AsInt() : 0;
                var entries = rt.GetAllArchiveEntries();
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    var e = entries[i];
                    if (!MatchesWadNamespace(e.Namespace, ns))
                        continue;
                    if (e.Path.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        res[0] = ZScriptValue.FromInt(i);
                        return;
                    }
                }
            }, ("name", ZScriptType.Null, null), ("ns", ZScriptType.Int, ZScriptValue.Zero),
               ("wadnum", ZScriptType.Int, ZScriptValue.FromInt(-1)), ("exact", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(wadsCls, "CheckNumForFullName", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(-1);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = ReadStringOrName(vm, args[0]).Replace('\\', '/');
                var entries = rt.GetAllArchiveEntries();
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (entries[i].Path.FullPath.Replace('\\', '/').Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        res[0] = ZScriptValue.FromInt(i);
                        return;
                    }
                }
            }, ("name", ZScriptType.Null, null));

        AddMethod(wadsCls, "ReadLump", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                var entries = rt?.GetAllArchiveEntries();
                res[0] = ZScriptValue.FromString(entries != null && (uint)idx < (uint)entries.Count
                    ? entries[idx].ReadDataAsString()
                    : string.Empty);
            }, ("lump", ZScriptType.Int, null));

        AddMethod(wadsCls, "GetLumpName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                var entries = rt?.GetAllArchiveEntries();
                res[0] = ZScriptValue.FromString(entries != null && (uint)idx < (uint)entries.Count
                    ? entries[idx].Path.Name
                    : string.Empty);
            }, ("lump", ZScriptType.Int, null));

        AddMethod(wadsCls, "GetLumpFullName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                var entries = rt?.GetAllArchiveEntries();
                res[0] = ZScriptValue.FromString(entries != null && (uint)idx < (uint)entries.Count
                    ? entries[idx].Path.FullPath
                    : string.Empty);
            }, ("lump", ZScriptType.Int, null));

        AddMethod(wadsCls, "GetLumpLength", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                var entries = rt?.GetAllArchiveEntries();
                res[0] = ZScriptValue.FromInt(entries != null && (uint)idx < (uint)entries.Count
                    ? entries[idx].ReadData().Length
                    : 0);
            }, ("lump", ZScriptType.Int, null));

        AddMethod(wadsCls, "GetNumLumps", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt(GetRuntime(vm)?.GetAllArchiveEntries().Count ?? 0);
            });

        // Font constants & metrics (clearscope)
        string[] crNames =
        [
            "CR_BRICK", "CR_TAN", "CR_GRAY", "CR_GREEN", "CR_BROWN", "CR_GOLD", "CR_RED",
            "CR_BLUE", "CR_ORANGE", "CR_WHITE", "CR_YELLOW", "CR_UNTRANSLATED", "CR_BLACK",
            "CR_LIGHTBLUE", "CR_CREAM", "CR_OLIVE", "CR_DARKGREEN", "CR_DARKRED", "CR_DARKBROWN",
            "CR_PURPLE", "CR_DARKGRAY", "CR_CYAN", "CR_ICE", "CR_FIRE", "CR_SAPPHIRE", "CR_TEAL"
        ];
        for (int i = 0; i < crNames.Length; i++)
            fontCls.Constants[crNames[i]] = ZScriptValue.FromInt(i);

        AddMethod(fontCls, "GetHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                string fName = self?.NativeHost as string ?? Constants.Fonts.Small;
                if (vm.UiContext is IZScriptScreenDrawer drawer)
                {
                    res[0] = ZScriptValue.FromInt(drawer.GetFontHeight(fName));
                }
                else
                {
                    var rt = GetRuntime(vm);
                    var font = rt?.World.ArchiveCollection.GetFont(fName);
                    if (font != null && font.MaxHeight > 0)
                        res[0] = ZScriptValue.FromInt(font.MaxHeight);
                    else
                        res[0] = ZScriptValue.FromInt(fName.Equals(Constants.Fonts.LargeHud, StringComparison.OrdinalIgnoreCase) ? 16 : 10);
                }
            });

        AddMethod(fontCls, "StringWidth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                string fName = self?.NativeHost as string ?? Constants.Fonts.Small;
                string text = args.Length > 0 ? args[0].AsString() : string.Empty;
                if (vm.UiContext is IZScriptScreenDrawer drawer)
                {
                    res[0] = ZScriptValue.FromInt(drawer.MeasureTextWidth(fName, text));
                }
                else
                {
                    int cw = fName.Equals(Constants.Fonts.LargeHud, StringComparison.OrdinalIgnoreCase) ? 12 : 8;
                    res[0] = ZScriptValue.FromInt(text.Length * cw);
                }
            }, ("code", ZScriptType.String, null));

        AddMethod(fontCls, "FindFont", ZScriptType.ForClass(fontCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string fName = args.Length > 0 ? ReadStringOrName(vm, args[0]) : Constants.Fonts.Small;
                var rt = GetRuntime(vm);
                if (rt != null)
                {
                    // Return font handle if built-in alias or loaded via FON2 / FON1 / FONTDEFS
                    bool known = fName.Equals("smallfont", StringComparison.OrdinalIgnoreCase)
                        || fName.Equals("newsmallfont", StringComparison.OrdinalIgnoreCase)
                        || fName.Equals("bigfont", StringComparison.OrdinalIgnoreCase)
                        || fName.Equals("confont", StringComparison.OrdinalIgnoreCase)
                        || fName.Equals("newconsolefont", StringComparison.OrdinalIgnoreCase)
                        || rt.World.ArchiveCollection.GetFont(fName) != null;
                    res[0] = ZScriptValue.FromRef(rt.CreateFont(known ? fName : Constants.Fonts.Small));
                }
                else
                {
                    res[0] = ZScriptValue.Null;
                }
            }, ("fontname", ZScriptType.Null, null));

        // Shape2DTransform & Shape2D (clearscope)
        AddMethod(shape2DTransformCls, "Clear", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, _, out rc) => { rc = 0; (self?.NativeHost as ZScriptShape2DTransform)?.Clear(); });
        AddMethod(shape2DTransformCls, "Scale", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2DTransform t && args.Length > 0 && args[0].RefVal is ZScriptVec2 s)
                    t.Scale(s.X, s.Y);
            }, ("vec", ZScriptType.Vector2, null));
        AddMethod(shape2DTransformCls, "Rotate", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2DTransform t && args.Length > 0)
                    t.Rotate(args[0].AsDouble());
            }, ("angle", ZScriptType.Double, null));
        AddMethod(shape2DTransformCls, "Translate", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2DTransform t && args.Length > 0 && args[0].RefVal is ZScriptVec2 d)
                    t.Translate(d.X, d.Y);
            }, ("vec", ZScriptType.Vector2, null));

        shape2DCls.Constants["C_Verts"] = ZScriptValue.FromInt(ZScriptShape2D.ClearVerts);
        shape2DCls.Constants["C_Coords"] = ZScriptValue.FromInt(ZScriptShape2D.ClearCoords);
        shape2DCls.Constants["C_Indices"] = ZScriptValue.FromInt(ZScriptShape2D.ClearIndices);

        AddMethod(shape2DCls, "PushVertex", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh && args.Length > 0 && args[0].RefVal is ZScriptVec2 v)
                    sh.Vertices.Add((v.X, v.Y));
            }, ("v", ZScriptType.Vector2, null));

        AddMethod(shape2DCls, "PushCoord", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh && args.Length > 0 && args[0].RefVal is ZScriptVec2 v)
                    sh.Coords.Add((v.X, v.Y));
            }, ("c", ZScriptType.Vector2, null));

        AddMethod(shape2DCls, "PushTriangle", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh && args.Length >= 3)
                    sh.Triangles.Add((args[0].AsInt(), args[1].AsInt(), args[2].AsInt()));
            }, ("a", ZScriptType.Int, null), ("b", ZScriptType.Int, null), ("c", ZScriptType.Int, null));

        AddMethod(shape2DCls, "Clear", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh)
                    sh.Clear(args.Length > 0 ? args[0].AsInt() : 7);
            }, ("which", ZScriptType.Int, ZScriptValue.FromInt(7)));

        AddMethod(shape2DCls, "SetTransform", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptShape2D sh)
                    sh.Transform = args.Length > 0 && args[0].RefVal is ZScriptObject tObj ? tObj.NativeHost as ZScriptShape2DTransform : null;
            }, ("transform", ZScriptType.ForClass(shape2DTransformCls), null));
    }

    private static void RegisterEventAndUiBindings(
        ZScriptClass worldEventCls, ZScriptClass renderEventCls, ZScriptClass playerEventCls,
        ZScriptClass consoleEventCls, ZScriptClass replaceEventCls, ZScriptClass replacedEventCls,
        ZScriptClass inputEventCls, ZScriptClass uiEventCls, ZScriptClass staticHandlerCls,
        ZScriptClass handlerCls, ZScriptClass screenCls, ZScriptClass statusBarCls,
        ZScriptClass fontCls, ZScriptClass texIdCls, ZScriptClass shape2DCls,
        ZScriptClass actorCls, ZScriptClass lineCls, ZScriptClass sectorCls, ZScriptClass playerInfoCls)
    {
        // WorldEvent fields
        AddScriptStructField(worldEventCls, "IsSaveGame", ZScriptType.Bool);
        AddScriptStructField(worldEventCls, "IsReopen", ZScriptType.Bool);
        AddScriptStructField(worldEventCls, "NextMap", ZScriptType.String);
        AddScriptStructField(worldEventCls, "Thing", ZScriptType.ForClass(actorCls));
        AddScriptStructField(worldEventCls, "Inflictor", ZScriptType.ForClass(actorCls));
        AddScriptStructField(worldEventCls, "Damage", ZScriptType.Int);
        AddScriptStructField(worldEventCls, "DamageSource", ZScriptType.ForClass(actorCls));
        AddScriptStructField(worldEventCls, "DamageType", ZScriptType.Name);
        AddScriptStructField(worldEventCls, "DamageFlags", ZScriptType.Int);
        AddScriptStructField(worldEventCls, "DamageAngle", ZScriptType.Double);
        AddScriptStructField(worldEventCls, "ActivatedLine", ZScriptType.ForClass(lineCls));
        AddScriptStructField(worldEventCls, "ActivationType", ZScriptType.Int);
        AddScriptStructField(worldEventCls, "ShouldActivate", ZScriptType.Bool);
        AddScriptStructField(worldEventCls, "DamageSector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(worldEventCls, "NewDamage", ZScriptType.Int);

        // RenderEvent fields
        AddScriptStructField(renderEventCls, "ViewPos", ZScriptType.Vector3);
        AddScriptStructField(renderEventCls, "ViewAngle", ZScriptType.Double);
        AddScriptStructField(renderEventCls, "ViewPitch", ZScriptType.Double);
        AddScriptStructField(renderEventCls, "ViewRoll", ZScriptType.Double);
        AddScriptStructField(renderEventCls, "FracTic", ZScriptType.Double);
        AddScriptStructField(renderEventCls, "Camera", ZScriptType.ForClass(actorCls));

        // PlayerEvent / ConsoleEvent / ReplaceEvent / InputEvent / UiEvent fields
        AddScriptStructField(playerEventCls, "PlayerNumber", ZScriptType.Int);
        AddScriptStructField(playerEventCls, "IsReturn", ZScriptType.Bool);
        AddScriptStructField(consoleEventCls, "Player", ZScriptType.Int);
        AddScriptStructField(consoleEventCls, "Name", ZScriptType.String);
        AddScriptStructField(consoleEventCls, "IsManual", ZScriptType.Bool);
        AddScriptStructField(consoleEventCls, "Args", ZScriptType.ForArray(ZScriptType.Int));
        AddScriptStructField(replaceEventCls, "Replacee", ZScriptType.ForClassRef(actorCls));
        AddScriptStructField(replaceEventCls, "Replacement", ZScriptType.ForClassRef(actorCls));
        AddScriptStructField(replaceEventCls, "IsFinal", ZScriptType.Bool);
        AddScriptStructField(replacedEventCls, "Replacee", ZScriptType.ForClassRef(actorCls));
        AddScriptStructField(replacedEventCls, "Replacement", ZScriptType.ForClassRef(actorCls));
        AddScriptStructField(replacedEventCls, "IsFinal", ZScriptType.Bool);
        AddScriptStructField(inputEventCls, "Type", ZScriptType.Int);
        AddScriptStructField(inputEventCls, "KeyScan", ZScriptType.Int);
        AddScriptStructField(inputEventCls, "KeyChar", ZScriptType.Int);
        AddScriptStructField(inputEventCls, "KeyString", ZScriptType.String);
        AddScriptStructField(inputEventCls, "MouseX", ZScriptType.Int);
        AddScriptStructField(inputEventCls, "MouseY", ZScriptType.Int);
        inputEventCls.Constants["Type_None"] = ZScriptValue.FromInt(0);
        inputEventCls.Constants["Type_KeyDown"] = ZScriptValue.FromInt(1);
        inputEventCls.Constants["Type_KeyRepeat"] = ZScriptValue.FromInt(2);
        inputEventCls.Constants["Type_KeyUp"] = ZScriptValue.FromInt(3);
        inputEventCls.Constants["Type_Mouse"] = ZScriptValue.FromInt(4);
        inputEventCls.Constants["KEY_ENTER"] = ZScriptValue.FromInt((int)Helion.Window.Input.Key.Enter);
        inputEventCls.Constants["KEY_SPACE"] = ZScriptValue.FromInt((int)Helion.Window.Input.Key.Space);
        inputEventCls.Constants["KEY_ESCAPE"] = ZScriptValue.FromInt((int)Helion.Window.Input.Key.Escape);

        AddScriptStructField(uiEventCls, "Type", ZScriptType.Int);
        AddScriptStructField(uiEventCls, "MouseX", ZScriptType.Int);
        AddScriptStructField(uiEventCls, "MouseY", ZScriptType.Int);
        uiEventCls.Constants["Type_None"] = ZScriptValue.FromInt(0);
        uiEventCls.Constants["Type_KeyDown"] = ZScriptValue.FromInt(1);
        uiEventCls.Constants["Type_KeyRepeat"] = ZScriptValue.FromInt(2);
        uiEventCls.Constants["Type_KeyUp"] = ZScriptValue.FromInt(3);
        uiEventCls.Constants["Type_Char"] = ZScriptValue.FromInt(4);
        uiEventCls.Constants["Type_MouseMove"] = ZScriptValue.FromInt(5);
        uiEventCls.Constants["Type_LButtonDown"] = ZScriptValue.FromInt(6);
        uiEventCls.Constants["Type_LButtonUp"] = ZScriptValue.FromInt(7);
        uiEventCls.Constants["Type_MButtonDown"] = ZScriptValue.FromInt(8);
        uiEventCls.Constants["Type_MButtonUp"] = ZScriptValue.FromInt(9);
        uiEventCls.Constants["Type_RButtonDown"] = ZScriptValue.FromInt(10);
        uiEventCls.Constants["Type_RButtonUp"] = ZScriptValue.FromInt(11);
        uiEventCls.Constants["Type_WheelUp"] = ZScriptValue.FromInt(12);
        uiEventCls.Constants["Type_WheelDown"] = ZScriptValue.FromInt(13);

        // StaticEventHandler / EventHandler virtual hooks & fields
        AddScriptStructField(staticHandlerCls, "Order", ZScriptType.Int);
        AddScriptStructField(staticHandlerCls, "IsUiProcessor", ZScriptType.Bool);
        AddScriptStructField(staticHandlerCls, "RequireMouse", ZScriptType.Bool);
        AddMethod(staticHandlerCls, "SetOrder", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self != null && args.Length > 0 && staticHandlerCls.FindField("Order") is { } f)
                    self.SetScriptField(f, ZScriptValue.FromInt(args[0].AsInt()));
            }, ("order", ZScriptType.Int, null));
        AddField(staticHandlerCls, "IsEnabled", ZScriptType.Bool, ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromBool(self == null || GetRuntime(vm)?.Events.IsHandlerEnabled(self) != false), readOnly: true);
        AddMethod(staticHandlerCls, "SetEnabled", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (self != null && args.Length > 0)
                    GetRuntime(vm)?.Events.SetHandlerEnabled(self, args[0].AsBool());
            }, ("enabled", ZScriptType.Bool, null));
        AddMethod(staticHandlerCls, "SendNetworkEvent", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string name = args[0].AsString();
                int arg1 = args.Length > 1 ? args[1].AsInt() : 0;
                int arg2 = args.Length > 2 ? args[2].AsInt() : 0;
                int arg3 = args.Length > 3 ? args[3].AsInt() : 0;
                rt.Events.OnNetworkEvent(rt.World.Player?.PlayerNumber ?? 0, name, isManual: false, arg0: arg1, arg1: arg2, arg2: arg3);
            }, ("name", ZScriptType.String, null), ("arg1", ZScriptType.Int, ZScriptValue.Zero),
               ("arg2", ZScriptType.Int, ZScriptValue.Zero), ("arg3", ZScriptType.Int, ZScriptValue.Zero));

        static void Noop(ZScriptVm vm, ZScriptObject? s, ReadOnlySpan<ZScriptValue> a, Span<ZScriptValue> r, out int rc) => rc = 0;
        static void RetFalse(ZScriptVm vm, ZScriptObject? s, ReadOnlySpan<ZScriptValue> a, Span<ZScriptValue> r, out int rc) { r[0] = ZScriptValue.FromBool(false); rc = 1; }

        AddMethod(staticHandlerCls, "OnRegister", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "OnUnregister", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "NewGame", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "WorldLoaded", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldUnloaded", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldTick", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "WorldThingSpawned", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldThingDied", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldThingDestroyed", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldThingDamaged", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldThingRevived", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldLinePreActivated", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "WorldLineActivated", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(worldEventCls), null));
        AddMethod(staticHandlerCls, "PlayerEntered", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(playerEventCls), null));
        AddMethod(staticHandlerCls, "PlayerSpawned", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(playerEventCls), null));
        AddMethod(staticHandlerCls, "PlayerRespawned", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(playerEventCls), null));
        AddMethod(staticHandlerCls, "PlayerDied", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(playerEventCls), null));
        AddMethod(staticHandlerCls, "CheckReplacement", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(replaceEventCls), null));
        AddMethod(staticHandlerCls, "RenderOverlay", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(renderEventCls), null));
        AddMethod(staticHandlerCls, "RenderUnderlay", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(renderEventCls), null));
        AddMethod(staticHandlerCls, "UiTick", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop);
        AddMethod(staticHandlerCls, "InputProcess", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.Virtual, RetFalse, ("e", ZScriptType.ForClass(inputEventCls), null));
        AddMethod(staticHandlerCls, "UiProcess", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.Virtual, RetFalse, ("e", ZScriptType.ForClass(uiEventCls), null));
        AddMethod(staticHandlerCls, "ConsoleProcess", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(consoleEventCls), null));
        AddMethod(staticHandlerCls, "InterfaceProcess", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(consoleEventCls), null));
        AddMethod(staticHandlerCls, "NetworkProcess", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("e", ZScriptType.ForClass(consoleEventCls), null));
        AddMethod(staticHandlerCls, "NetworkCommandProcess", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, Noop, ("cmd", ZScriptType.Null, null));

        AddMethod(handlerCls, "Find", ZScriptType.ForClass(staticHandlerCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.Events.FindHandler(name));
            }, ("type", ZScriptType.Null, null));

        // Screen UI drawing bindings (GetWidth/GetHeight are clearscope per UZDoom screen.zs!)
        AddMethod(screenCls, "GetWidth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(GetScreenWidth(vm)); });
        AddMethod(screenCls, "GetHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(GetScreenHeight(vm)); });
        AddMethod(screenCls, "Dim", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 6)
                    drawer.Dim((uint)args[0].AsInt(), (float)args[1].AsDouble(), args[2].AsInt(), args[3].AsInt(), args[4].AsInt(), args[5].AsInt());
            }, ("col", ZScriptType.Color, null), ("amount", ZScriptType.Double, null), ("x", ZScriptType.Int, null),
               ("y", ZScriptType.Int, null), ("w", ZScriptType.Int, null), ("h", ZScriptType.Int, null));

        AddMethod(screenCls, "Clear", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 5)
                    drawer.Clear(args[0].AsInt(), args[1].AsInt(), args[2].AsInt(), args[3].AsInt(), unchecked((uint)args[4].AsInt()));
            }, ("left", ZScriptType.Int, null), ("top", ZScriptType.Int, null), ("right", ZScriptType.Int, null),
               ("bottom", ZScriptType.Int, null), ("color", ZScriptType.Color, null), ("palcolor", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        AddMethod(screenCls, "DrawLine", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 5)
                    drawer.DrawLine(args[0].AsInt(), args[1].AsInt(), args[2].AsInt(), args[3].AsInt(),
                        unchecked((uint)args[4].AsInt()), args.Length > 5 ? args[5].AsInt() : 255);
            }, ("x0", ZScriptType.Int, null), ("y0", ZScriptType.Int, null), ("x1", ZScriptType.Int, null),
               ("y1", ZScriptType.Int, null), ("color", ZScriptType.Color, null), ("alpha", ZScriptType.Int, ZScriptValue.FromInt(255)));

        AddMethod(screenCls, "DrawThickLine", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 6)
                    drawer.DrawThickLine(args[0].AsInt(), args[1].AsInt(), args[2].AsInt(), args[3].AsInt(),
                        args[4].AsDouble(), unchecked((uint)args[5].AsInt()), args.Length > 6 ? args[6].AsInt() : 255);
            }, ("x0", ZScriptType.Int, null), ("y0", ZScriptType.Int, null), ("x1", ZScriptType.Int, null),
               ("y1", ZScriptType.Int, null), ("thickness", ZScriptType.Double, null), ("color", ZScriptType.Color, null),
               ("alpha", ZScriptType.Int, ZScriptValue.FromInt(255)));

        AddMethod(screenCls, "SetClipRect", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer && args.Length >= 4)
                    drawer.SetClipRect(args[0].AsInt(), args[1].AsInt(), args[2].AsInt(), args[3].AsInt());
            }, ("x", ZScriptType.Int, null), ("y", ZScriptType.Int, null), ("w", ZScriptType.Int, null), ("h", ZScriptType.Int, null));

        AddMultiReturnMethod(screenCls, "GetClipRect",
            [ZScriptType.Int, ZScriptType.Int, ZScriptType.Int, ZScriptType.Int],
            ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 4;
                if (vm.UiContext is IZScriptScreenDrawer drawer)
                {
                    drawer.GetClipRect(out int cx, out int cy, out int cw, out int ch);
                    res[0] = ZScriptValue.FromInt(cx);
                    res[1] = ZScriptValue.FromInt(cy);
                    res[2] = ZScriptValue.FromInt(cw);
                    res[3] = ZScriptValue.FromInt(ch);
                }
                else
                {
                    res[0] = ZScriptValue.Zero;
                    res[1] = ZScriptValue.Zero;
                    res[2] = ZScriptValue.FromInt(GetScreenWidth(vm));
                    res[3] = ZScriptValue.FromInt(GetScreenHeight(vm));
                }
            });

        AddMethod(screenCls, "ClearClipRect", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, _, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer)
                    drawer.ClearClipRect();
            });

        AddMethod(screenCls, "DrawText", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 5) return;
                string fontName = args[0].RefVal is ZScriptObject fo && fo.NativeHost is string fn ? fn : args[0].AsString();
                var opts = args.Length > 5 ? ParseDtaOptions(args[5..]) : ZScriptDrawOptions.Default;
                drawer.DrawText(fontName, args[1].AsInt(), args[2].AsDouble(), args[3].AsDouble(), args[4].AsString(), in opts);
            }, ("font", ZScriptType.Null, null), ("color", ZScriptType.Int, null), ("x", ZScriptType.Double, null),
               ("y", ZScriptType.Double, null), ("text", ZScriptType.String, null));

        AddMethod(screenCls, "DrawTexture", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 4) return;
                int texIdx = GetTextureIndex(args[0]);
                var opts = args.Length > 4 ? ParseDtaOptions(args[4..]) : ZScriptDrawOptions.Default;
                drawer.DrawTexture(texIdx, args[2].AsDouble(), args[3].AsDouble(), in opts);
            }, ("tex", ZScriptType.Null, null), ("animate", ZScriptType.Bool, null), ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null));

        AddMethod(screenCls, "DrawShape", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static | ZScriptModifiers.VarArg,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 3) return;
                int texIdx = GetTextureIndex(args[0]);
                if (args[2].RefVal is ZScriptObject shObj && shObj.NativeHost is ZScriptShape2D sh)
                {
                    var opts = args.Length > 3 ? ParseDtaOptions(args[3..]) : ZScriptDrawOptions.Default;
                    drawer.DrawShape(texIdx, sh, in opts);
                }
            }, ("tex", ZScriptType.Null, null), ("animate", ZScriptType.Bool, null), ("shape", ZScriptType.ForClass(shape2DCls), null));

        // BaseStatusBar virtual hooks & full drawing/query API
        AddField(statusBarCls, "CPlayer", ZScriptType.ForClass(playerInfoCls), ZScriptScope.Ui,
            (vm, _) =>
            {
                var rt = GetRuntime(vm);
                return ZScriptValue.FromRef(rt?.World.Player != null ? rt.WrapPlayer(rt.World.Player) : null);
            }, readOnly: true);

        AddMethod(statusBarCls, "Init", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop);
        AddMethod(statusBarCls, "NewGame", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop);
        AddMethod(statusBarCls, "Draw", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop,
            ("state", ZScriptType.Int, null), ("TicFrac", ZScriptType.Double, null));
        AddMethod(statusBarCls, "Tick", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual, Noop);
        AddMethod(statusBarCls, "GetTopOfStatusBar", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                int top = vm.UiContext is IZScriptScreenDrawer drawer
                    ? drawer.StatusBarTop
                    : (GetRuntime(vm)?.LastStatusBarTop ?? 910);
                res[0] = ZScriptValue.FromInt(top);
            });

        AddMethod(statusBarCls, "SetSize", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null) return;
                if (args.Length > 0) rt.StatusBarRelTop = args[0].AsInt();
                int w = args.Length > 1 && args[1].AsInt() > 0 ? args[1].AsInt() : 320;
                int h = args.Length > 2 && args[2].AsInt() > 0 ? args[2].AsInt() : 200;
                int hw = args.Length > 3 && args[3].AsInt() > 0 ? args[3].AsInt() : w;
                int hh = args.Length > 4 && args[4].AsInt() > 0 ? args[4].AsInt() : h;
                rt.StatusBarBaseWidth = w;
                rt.StatusBarBaseHeight = h;
                rt.StatusBarHudWidth = hw;
                rt.StatusBarHudHeight = hh;
                rt.StatusBarVirtualWidth = w;
                rt.StatusBarVirtualHeight = h;
                rt.StatusBarVirtualWidthF = w;
                rt.StatusBarVirtualHeightF = h;
            }, ("relh", ZScriptType.Int, null), ("width", ZScriptType.Int, ZScriptValue.FromInt(320)),
               ("height", ZScriptType.Int, ZScriptValue.FromInt(200)), ("hhres", ZScriptType.Int, ZScriptValue.FromInt(-1)),
               ("hvres", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        AddMethod(statusBarCls, "BeginHUD", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null) return;
                rt.StatusBarAlpha = args.Length > 0 ? Math.Clamp(args[0].AsDouble(), 0.0, 1.0) : 1.0;
                bool forceScaled = args.Length > 1 && args[1].AsBool();
                int rw = args.Length > 2 ? args[2].AsInt() : -1;
                int rh = args.Length > 3 ? args[3].AsInt() : -1;
                if (forceScaled && rw > 0 && rh > 0)
                {
                    rt.StatusBarFullscreenOffsets = false;
                    rt.StatusBarKeepRatio = true;
                    rt.StatusBarVirtualWidth = rw;
                    rt.StatusBarVirtualHeight = rh;
                    rt.StatusBarVirtualWidthF = rw;
                    rt.StatusBarVirtualHeightF = rh;
                }
                else
                {
                    int sw = GetScreenWidth(vm);
                    int sh = Math.Max(1, GetScreenHeight(vm));
                    double baseH = rh > 0 ? rh : Math.Max(1, rt.StatusBarHudHeight);
                    double scale = Math.Max(0.25, sh / baseH);
                    double vw = sw / scale;
                    double vh = sh / scale;
                    rt.StatusBarFullscreenOffsets = true;
                    rt.StatusBarKeepRatio = false;
                    rt.StatusBarVirtualWidthF = vw;
                    rt.StatusBarVirtualHeightF = vh;
                    rt.StatusBarVirtualWidth = Math.Max(1, (int)Math.Round(vw));
                    rt.StatusBarVirtualHeight = Math.Max(1, (int)Math.Round(vh));
                }
            }, ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)), ("forcescaled", ZScriptType.Bool, ZScriptValue.FromBool(false)),
               ("resW", ZScriptType.Int, ZScriptValue.FromInt(-1)), ("resH", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        AddMethod(statusBarCls, "BeginStatusBar", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null) return;
                rt.StatusBarAlpha = 1.0;
                rt.StatusBarFullscreenOffsets = false;
                rt.StatusBarKeepRatio = true;
                int rw = args.Length > 1 ? args[1].AsInt() : -1;
                int rh = args.Length > 2 ? args[2].AsInt() : -1;
                int w = rw > 0 ? rw : rt.StatusBarBaseWidth;
                int h = rh > 0 ? rh : rt.StatusBarBaseHeight;
                rt.StatusBarVirtualWidth = w;
                rt.StatusBarVirtualHeight = h;
                rt.StatusBarVirtualWidthF = w;
                rt.StatusBarVirtualHeightF = h;
            }, ("forceScaled", ZScriptType.Bool, ZScriptValue.FromBool(false)),
               ("resW", ZScriptType.Int, ZScriptValue.FromInt(-1)), ("resH", ZScriptType.Int, ZScriptValue.FromInt(-1)));

        static (double X, double Y) ResolveStatusBarPos(ZScriptWorldRuntime rt, ZScriptVec2 pos, int flags)
        {
            double x = pos.X;
            double y = pos.Y;
            double vw = rt.StatusBarVirtualWidthF > 0 ? rt.StatusBarVirtualWidthF : rt.StatusBarVirtualWidth;
            double vh = rt.StatusBarVirtualHeightF > 0 ? rt.StatusBarVirtualHeightF : rt.StatusBarVirtualHeight;
            bool manual = (flags & 0x00080000) != 0;
            if (!manual && rt.StatusBarFullscreenOffsets)
            {
                if (x < 0) x += vw;
                if (y < 0) y += vh;
                return (x, y);
            }

            int hAlign = flags & 0x0C00;
            int vAlign = flags & 0x0300;
            if (hAlign == 0x0400) x += vw * 0.5;
            else if (hAlign == 0x0800) x += vw;
            if (vAlign == 0x0100) y += vh * 0.5;
            else if (vAlign == 0x0200) y += vh;
            return (x, y);
        }

        static void ApplyStatusBarItemFlags(ref ZScriptDrawOptions opts, int flags, int texOffsetX, int texOffsetY)
        {
            int itemH = flags & 0x00C00000;
            int itemV = flags & 0x00300000;
            opts.HasItemAnchor = true;
            opts.ItemAnchorX = itemH switch
            {
                0x00400000 => 0.0,   // DI_ITEM_LEFT
                0x00800000 => 1.0,   // DI_ITEM_RIGHT
                0x00C00000 => 0.0,   // DI_ITEM_HOFFSET
                _ => 0.5             // DI_ITEM_HCENTER (default 0)
            };
            opts.ItemAnchorY = itemV switch
            {
                0x00100000 => 0.0,   // DI_ITEM_TOP
                0x00200000 => 0.5,   // DI_ITEM_VCENTER
                0x00300000 => 0.0,   // DI_ITEM_VOFFSET
                _ => 1.0             // DI_ITEM_BOTTOM (default 0)
            };
            if (itemH == 0x00C00000)
                opts.LeftOffset = texOffsetX;
            if (itemV == 0x00300000)
                opts.TopOffset = texOffsetY;
            opts.FlipX = (flags & 0x4000) != 0;
            opts.FlipY = (flags & 0x10000) != 0;
        }

        static void DrawStatusBarTextureCore(
            ZScriptWorldRuntime rt, IZScriptScreenDrawer drawer, int texIdx,
            ZScriptVec2 pos, int flags, double alpha, ZScriptVec2? box, ZScriptVec2 scale, int style, uint col)
        {
            if (texIdx <= 0 || alpha <= 0.0)
                return;

            rt.TryGetTextureInfo(texIdx, out _, out int texW, out int texH, out int texOfsX, out int texOfsY);
            double sx = scale.X > 0 ? scale.X : 1.0;
            double sy = scale.Y > 0 ? scale.Y : 1.0;
            if (box != null && box.X > 0 && box.Y > 0 && texW > 0 && texH > 0)
            {
                double curW = texW * sx;
                double curH = texH * sy;
                bool forceFill = (flags & 0x8000) != 0;
                if (forceFill || curW > box.X || curH > box.Y)
                {
                    double fit = Math.Min(box.X / curW, box.Y / curH);
                    sx *= fit;
                    sy *= fit;
                }
            }

            var (px, py) = ResolveStatusBarPos(rt, pos, flags);
            var opts = ZScriptDrawOptions.Default;
            opts.Alpha = (float)Math.Clamp(alpha, 0.0, 1.0);
            opts.VirtualWidth = rt.StatusBarVirtualWidth;
            opts.VirtualHeight = rt.StatusBarVirtualHeight;
            opts.VirtualWidthF = rt.StatusBarVirtualWidthF;
            opts.VirtualHeightF = rt.StatusBarVirtualHeightF;
            opts.KeepRatio = rt.StatusBarKeepRatio;
            opts.ScaleX = sx;
            opts.ScaleY = sy;
            opts.LegacyRenderStyle = style;
            if (col != 0 && col != 0xFFFFFFFFu && col != 0x00FFFFFFu)
            {
                opts.HasColor = true;
                opts.Color = col;
            }
            ApplyStatusBarItemFlags(ref opts, flags, texOfsX, texOfsY);
            drawer.DrawTexture(texIdx, px, py, in opts);
        }

        AddMethod(statusBarCls, "DrawImage", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 2) return;
                string texName = args[0].AsString();
                int texIdx = rt.ResolveTextureHandle(texName);
                var pos = args[1].RefVal as ZScriptVec2 ?? new ZScriptVec2();
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                double alpha = (args.Length > 3 ? args[3].AsDouble() : 1.0) * rt.StatusBarAlpha;
                var box = args.Length > 4 ? args[4].RefVal as ZScriptVec2 : null;
                var scale = args.Length > 5 && args[5].RefVal is ZScriptVec2 sc ? sc : new ZScriptVec2(1, 1);
                int style = args.Length > 6 ? args[6].AsInt() : 1;
                uint col = args.Length > 7 ? unchecked((uint)args[7].AsInt()) : 0xFFFFFFFFu;
                DrawStatusBarTextureCore(rt, drawer, texIdx, pos, flags, alpha, box, scale, style, col);
            }, ("texture", ZScriptType.String, null), ("pos", ZScriptType.Vector2, null),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
               ("box", ZScriptType.Vector2, ZScriptValue.Null), ("scale", ZScriptType.Vector2, ZScriptValue.Null),
               ("style", ZScriptType.Int, ZScriptValue.FromInt(1)), ("col", ZScriptType.Color, ZScriptValue.FromInt(unchecked((int)0xFFFFFFFFu))));

        AddMethod(statusBarCls, "DrawTexture", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 2) return;
                int texIdx = GetTextureIndex(args[0]);
                var pos = args[1].RefVal as ZScriptVec2 ?? new ZScriptVec2();
                int flags = args.Length > 2 ? args[2].AsInt() : 0;
                double alpha = (args.Length > 3 ? args[3].AsDouble() : 1.0) * rt.StatusBarAlpha;
                var box = args.Length > 4 ? args[4].RefVal as ZScriptVec2 : null;
                var scale = args.Length > 5 && args[5].RefVal is ZScriptVec2 sc ? sc : new ZScriptVec2(1, 1);
                int style = args.Length > 6 ? args[6].AsInt() : 1;
                uint col = args.Length > 7 ? unchecked((uint)args[7].AsInt()) : 0xFFFFFFFFu;
                DrawStatusBarTextureCore(rt, drawer, texIdx, pos, flags, alpha, box, scale, style, col);
            }, ("texture", ZScriptType.Null, null), ("pos", ZScriptType.Vector2, null),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)),
               ("box", ZScriptType.Vector2, ZScriptValue.Null), ("scale", ZScriptType.Vector2, ZScriptValue.Null),
               ("style", ZScriptType.Int, ZScriptValue.FromInt(1)), ("col", ZScriptType.Color, ZScriptValue.FromInt(unchecked((int)0xFFFFFFFFu))));

        AddMethod(statusBarCls, "DrawString", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 3) return;
                string fontName = Constants.Fonts.Small;
                if (args[0].RefVal is ZScriptObject fo)
                {
                    if (fo.NativeHost is string fn)
                        fontName = fn;
                    else if (fo.NativeHost is ZScriptObject innerFont && innerFont.NativeHost is string innerFn)
                        fontName = innerFn;
                }
                else if (args[0].Kind is ZScriptRegKind.String or ZScriptRegKind.Int)
                {
                    string fn = ReadStringOrName(vm, args[0]);
                    if (!string.IsNullOrEmpty(fn)) fontName = fn;
                }
                string str = args[1].AsString();
                if (string.IsNullOrEmpty(str)) return;
                var pos = args[2].RefVal as ZScriptVec2 ?? new ZScriptVec2();
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                int translation = args.Length > 4 ? args[4].AsInt() : 11;
                double alpha = (args.Length > 5 ? args[5].AsDouble() : 1.0) * rt.StatusBarAlpha;
                if (alpha <= 0.0) return;
                var scale = args.Length > 8 && args[8].RefVal is ZScriptVec2 sc ? sc : new ZScriptVec2(1, 1);
                var (px, py) = ResolveStatusBarPos(rt, pos, flags);
                double sx = scale.X > 0 ? scale.X : 1.0;
                double sy = scale.Y > 0 ? scale.Y : 1.0;
                if ((flags & 0x2000) != 0) // DI_TEXT_ALIGN_CENTER
                    px -= drawer.MeasureTextWidth(fontName, str) * 0.5 * sx;
                else if ((flags & 0x1000) != 0) // DI_TEXT_ALIGN_RIGHT
                    px -= drawer.MeasureTextWidth(fontName, str) * sx;
                var opts = ZScriptDrawOptions.Default;
                opts.Alpha = (float)Math.Clamp(alpha, 0.0, 1.0);
                opts.VirtualWidth = rt.StatusBarVirtualWidth;
                opts.VirtualHeight = rt.StatusBarVirtualHeight;
                opts.VirtualWidthF = rt.StatusBarVirtualWidthF;
                opts.VirtualHeightF = rt.StatusBarVirtualHeightF;
                opts.KeepRatio = rt.StatusBarKeepRatio;
                opts.ScaleX = sx;
                opts.ScaleY = sy;
                drawer.DrawText(fontName, translation, px, py, str, in opts);
            }, ("font", ZScriptType.Null, null), ("str", ZScriptType.String, null), ("pos", ZScriptType.Vector2, null),
               ("flags", ZScriptType.Int, ZScriptValue.Zero), ("translation", ZScriptType.Int, ZScriptValue.FromInt(11)),
               ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)), ("wrapwidth", ZScriptType.Int, ZScriptValue.FromInt(-1)),
               ("linespacing", ZScriptType.Int, ZScriptValue.FromInt(4)), ("scale", ZScriptType.Vector2, ZScriptValue.Null));

        AddMethod(statusBarCls, "DrawBar", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 5) return;
                string onGfx = args[0].AsString();
                string offGfx = args[1].AsString();
                double curVal = args[2].AsDouble();
                double maxVal = args[3].AsDouble();
                double frac = maxVal > 0.0 ? Math.Clamp(curVal / maxVal, 0.0, 1.0) : 0.0;
                var pos = args[4].RefVal as ZScriptVec2 ?? new ZScriptVec2();
                int vertical = args.Length > 6 ? args[6].AsInt() : 0;
                int flags = args.Length > 7 ? args[7].AsInt() : 0;
                double alpha = (args.Length > 8 ? args[8].AsDouble() : 1.0) * rt.StatusBarAlpha;
                if (alpha <= 0.0) return;
                var (px, py) = ResolveStatusBarPos(rt, pos, flags);

                var opts = ZScriptDrawOptions.Default;
                opts.Alpha = (float)Math.Clamp(alpha, 0.0, 1.0);
                opts.VirtualWidth = rt.StatusBarVirtualWidth;
                opts.VirtualHeight = rt.StatusBarVirtualHeight;
                opts.VirtualWidthF = rt.StatusBarVirtualWidthF;
                opts.VirtualHeightF = rt.StatusBarVirtualHeightF;
                opts.KeepRatio = rt.StatusBarKeepRatio;

                int offIdx = rt.ResolveTextureHandle(offGfx);
                if (offIdx > 0)
                {
                    rt.TryGetTextureInfo(offIdx, out _, out _, out _, out int offOx, out int offOy);
                    var offOpts = opts;
                    ApplyStatusBarItemFlags(ref offOpts, flags, offOx, offOy);
                    drawer.DrawTexture(offIdx, px, py, in offOpts);
                }

                int onIdx = rt.ResolveTextureHandle(onGfx);
                if (onIdx > 0 && frac > 0.0 && rt.TryGetTextureInfo(onIdx, out _, out int tw, out int th, out int onOx, out int onOy) && tw > 0 && th > 0)
                {
                    var onOpts = opts;
                    ApplyStatusBarItemFlags(ref onOpts, flags, onOx, onOy);
                    // Anchor full bar first, then clip the filled portion without squishing pixels
                    double barLeft = px - onOpts.LeftOffset - tw * onOpts.ItemAnchorX;
                    double barTop = py - onOpts.TopOffset - th * onOpts.ItemAnchorY;
                    onOpts.HasItemAnchor = true;
                    onOpts.ItemAnchorX = 0.0;
                    onOpts.ItemAnchorY = 0.0;
                    onOpts.LeftOffset = 0;
                    onOpts.TopOffset = 0;
                    onOpts.HasSourceCrop = true;

                    bool isVert = (vertical & 2) != 0;
                    bool isRev = (vertical & 1) != 0;
                    double drawX = barLeft;
                    double drawY = barTop;
                    double drawW = tw;
                    double drawH = th;
                    if (!isVert)
                    {
                        double fillW = tw * frac;
                        if (isRev)
                        {
                            drawX = barLeft + (tw - fillW);
                            drawW = fillW;
                            onOpts.SourceCropMinX = 1.0 - frac;
                            onOpts.SourceCropMaxX = 1.0;
                        }
                        else
                        {
                            drawW = fillW;
                            onOpts.SourceCropMinX = 0.0;
                            onOpts.SourceCropMaxX = frac;
                        }
                        onOpts.SourceCropMinY = 0.0;
                        onOpts.SourceCropMaxY = 1.0;
                    }
                    else
                    {
                        double fillH = th * frac;
                        if (!isRev) // SHADER_VERT = bottom-to-top
                        {
                            drawY = barTop + (th - fillH);
                            drawH = fillH;
                            onOpts.SourceCropMinY = 1.0 - frac;
                            onOpts.SourceCropMaxY = 1.0;
                        }
                        else // SHADER_VERT | SHADER_REVERSE = top-to-bottom
                        {
                            drawH = fillH;
                            onOpts.SourceCropMinY = 0.0;
                            onOpts.SourceCropMaxY = frac;
                        }
                        onOpts.SourceCropMinX = 0.0;
                        onOpts.SourceCropMaxX = 1.0;
                    }

                    onOpts.DestWidthF = Math.Max(0.5, drawW);
                    onOpts.DestHeightF = Math.Max(0.5, drawH);
                    drawer.DrawTexture(onIdx, drawX, drawY, in onOpts);
                }
            }, ("onimage", ZScriptType.String, null), ("offimage", ZScriptType.String, null),
               ("curval", ZScriptType.Double, null), ("maxval", ZScriptType.Double, null),
               ("pos", ZScriptType.Vector2, null), ("border", ZScriptType.Int, ZScriptValue.Zero),
               ("vertical", ZScriptType.Int, ZScriptValue.Zero), ("flags", ZScriptType.Int, ZScriptValue.Zero),
               ("alpha", ZScriptType.Double, ZScriptValue.FromFloat(1.0)));

        AddMethod(statusBarCls, "Fill", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 5) return;
                uint col = unchecked((uint)args[0].AsInt());
                double x = args[1].AsDouble(), y = args[2].AsDouble(), w = args[3].AsDouble(), h = args[4].AsDouble();
                int flags = args.Length > 5 ? args[5].AsInt() : 0;
                var (px, py) = ResolveStatusBarPos(rt, new ZScriptVec2(x, y), flags);
                double vw = Math.Max(1.0, rt.StatusBarVirtualWidthF > 0 ? rt.StatusBarVirtualWidthF : rt.StatusBarVirtualWidth);
                double vh = Math.Max(1.0, rt.StatusBarVirtualHeightF > 0 ? rt.StatusBarVirtualHeightF : rt.StatusBarVirtualHeight);
                double sx = drawer.Width / vw;
                double sy = drawer.Height / vh;
                double scaleX = rt.StatusBarKeepRatio ? Math.Min(sx, sy) : sx;
                double scaleY = rt.StatusBarKeepRatio ? Math.Min(sx, sy) : sy;
                double ofsX = rt.StatusBarKeepRatio ? (drawer.Width - vw * scaleX) * 0.5 : 0.0;
                double ofsY = rt.StatusBarKeepRatio ? (drawer.Height - vh * scaleY) * 0.5 : 0.0;
                float a = (((col >> 24) & 0xFF) == 0 ? 1.0f : ((col >> 24) & 0xFF) / 255f) * (float)rt.StatusBarAlpha;
                drawer.Dim(col, a, (int)Math.Round(ofsX + px * scaleX), (int)Math.Round(ofsY + py * scaleY),
                    Math.Max(1, (int)Math.Round(w * scaleX)), Math.Max(1, (int)Math.Round(h * scaleY)));
            }, ("col", ZScriptType.Color, null), ("x", ZScriptType.Double, null), ("y", ZScriptType.Double, null),
               ("w", ZScriptType.Double, null), ("h", ZScriptType.Double, null), ("flags", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(statusBarCls, "GetAmount", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                res[0] = rt?.World.Player != null && args.Length > 0
                    ? ZScriptValue.FromInt(ZScriptWorldRuntime.CountScriptInventory(rt.World.Player, ReadStringOrName(vm, args[0])))
                    : ZScriptValue.Zero;
            }, ("item", ZScriptType.Null, null));

        AddMethod(statusBarCls, "GetMaxAmount", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int maxAmt = 0;
                if (rt?.World.Player != null && args.Length > 0)
                {
                    string name = ReadStringOrName(vm, args[0]);
                    if (name.Equals("BasicArmor", StringComparison.OrdinalIgnoreCase))
                    {
                        int saveAmt = rt.World.Player.ArmorDefinition?.Properties.Armor.SaveAmount ?? 0;
                        maxAmt = saveAmt > 0 ? saveAmt : Math.Max(100, rt.World.Player.Armor);
                    }
                    else
                    {
                        var def = rt.World.EntityManager.DefinitionComposer.GetAmmoDefinition(name)
                            ?? rt.World.EntityManager.DefinitionComposer.GetByName(name);
                        if (def != null)
                            maxAmt = def.IsType(Inventory.AmmoClassName)
                                ? rt.World.Player.GetAmmoCapacity(def)
                                : def.Properties.Inventory.MaxAmount;
                        else if (rt.FindScriptInventory(rt.World.Player, name)?.NativeHost is ZScriptAttachedInventory att)
                            maxAmt = att.MaxAmount;
                    }
                }
                res[0] = ZScriptValue.FromInt(maxAmt);
            }, ("item", ZScriptType.Null, null));

        AddMethod(statusBarCls, "FormatNumber", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                int num = args.Length > 0 ? args[0].AsInt() : 0;
                int minLen = args.Length > 1 ? Math.Max(0, args[1].AsInt()) : 0;
                int maxLen = args.Length > 2 ? Math.Max(0, args[2].AsInt()) : 0;
                string prefix = args.Length > 4 ? args[4].AsString() : string.Empty;
                string s = num.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (maxLen > 0 && s.Length > maxLen)
                    s = new string('9', maxLen);
                if (minLen > 0 && s.Length < minLen)
                    s = s.PadLeft(minLen, '0');
                res[0] = ZScriptValue.FromString(prefix + s);
            }, ("number", ZScriptType.Int, null), ("minlen", ZScriptType.Int, ZScriptValue.Zero),
               ("maxlen", ZScriptType.Int, ZScriptValue.Zero), ("flags", ZScriptType.Int, ZScriptValue.Zero),
               ("prefix", ZScriptType.String, ZScriptValue.FromString(string.Empty)));

        _ = fontCls;
        _ = texIdCls;
    }

    private static void RegisterMenuBindings(
        ZScriptClass menuCls, ZScriptClass optMenuCls, ZScriptClass menuDescCls,
        ZScriptClass optMenuDescCls, ZScriptClass optMenuItemCls,
        ZScriptClass optMenuItemOptCls, ZScriptClass optMenuItemSliderCls,
        ZScriptClass optMenuItemCtrlCls, ZScriptClass optMenuItemCmdCls,
        ZScriptClass optMenuSettingsCls, ZScriptClass cvarCls, ZScriptClass fontCls)
    {
        AddMethod(menuCls, "SetMenu", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length > 0)
                    GetRuntime(vm)?.SetActiveMenu(ReadStringOrName(vm, args[0]));
            }, ("mnu", ZScriptType.Null, null), ("param", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(menuCls, "GetCurrentMenu", ZScriptType.ForClass(menuCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.GetCurrentMenu());
            });

        AddMethod(menuCls, "Close", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, _, _, _, out rc) =>
            {
                rc = 0;
                GetRuntime(vm)?.CloseCurrentMenu();
            });

        AddMethod(menuCls, "Drawer", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, _, out rc) => { rc = 0; });

        AddMethod(menuCls, "Ticker", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, _, out rc) => { rc = 0; });

        AddMethod(optMenuCls, "Init", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, _, out rc) => { rc = 0; },
            ("parent", ZScriptType.ForClass(menuCls), ZScriptValue.Null),
            ("desc", ZScriptType.ForClass(optMenuDescCls), ZScriptValue.Null));

        AddMethod(optMenuCls, "OptionFont", ZScriptType.ForClass(fontCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromRef(rt?.SmallFontObject ?? rt?.CreateFont(Constants.Fonts.Small));
            });

        AddField(optMenuCls, "mDesc", ZScriptType.ForClass(optMenuDescCls), ZScriptScope.Ui,
            (vm, self) =>
            {
                string name = self?.NativeHost as string ?? self?.Class.Name ?? "OptionMenu";
                return ZScriptValue.FromRef(GetRuntime(vm)?.GetOrCreateMenuDescriptor(name));
            });

        AddMethod(menuDescCls, "GetDescriptor", ZScriptType.ForClass(menuDescCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                res[0] = ZScriptValue.FromRef(GetRuntime(vm)?.GetOrCreateMenuDescriptor(name));
            }, ("name", ZScriptType.Null, null));

        AddScriptStructField(optMenuDescCls, "mTitle", ZScriptType.String);
        AddScriptStructField(optMenuDescCls, "mSelectedItem", ZScriptType.Int);
        AddScriptStructField(optMenuDescCls, "mPosition", ZScriptType.Int);
        AddScriptStructField(optMenuDescCls, "mItems", ZScriptType.ForArray(ZScriptType.ForClass(optMenuItemCls)));

        AddScriptStructField(optMenuItemCls, "mLabel", ZScriptType.String);
        AddScriptStructField(optMenuItemCls, "mAction", ZScriptType.String);

        AddMethod(optMenuItemOptCls, "Init", ZScriptType.ForClass(optMenuItemOptCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (self != null && args.Length > 0) SetStructField(self, "mLabel", ZScriptValue.FromString(args[0].AsString()));
                if (self != null && args.Length > 1) SetStructField(self, "mAction", ZScriptValue.FromString(ReadStringOrName(vm, args[1])));
                res[0] = ZScriptValue.FromRef(self);
            },
            ("label", ZScriptType.String, null), ("command", ZScriptType.Null, null),
            ("values", ZScriptType.Null, null), ("graycheck", ZScriptType.ForClass(cvarCls), null),
            ("center", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(optMenuItemSliderCls, "Init", ZScriptType.ForClass(optMenuItemSliderCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (self != null && args.Length > 0) SetStructField(self, "mLabel", ZScriptValue.FromString(args[0].AsString()));
                if (self != null && args.Length > 1) SetStructField(self, "mAction", ZScriptValue.FromString(ReadStringOrName(vm, args[1])));
                res[0] = ZScriptValue.FromRef(self);
            },
            ("label", ZScriptType.String, null), ("command", ZScriptType.Null, null),
            ("min", ZScriptType.Double, ZScriptValue.FromFloat(0)), ("max", ZScriptType.Double, ZScriptValue.FromFloat(1)),
            ("step", ZScriptType.Double, ZScriptValue.FromFloat(0.1)), ("showval", ZScriptType.Int, ZScriptValue.FromInt(1)),
            ("graycheck", ZScriptType.ForClass(cvarCls), ZScriptValue.Null));

        AddMethod(optMenuItemCtrlCls, "Init", ZScriptType.ForClass(optMenuItemCtrlCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (self != null && args.Length > 0) SetStructField(self, "mLabel", ZScriptValue.FromString(args[0].AsString()));
                if (self != null && args.Length > 1) SetStructField(self, "mAction", ZScriptValue.FromString(ReadStringOrName(vm, args[1])));
                res[0] = ZScriptValue.FromRef(self);
            }, ("label", ZScriptType.String, null), ("command", ZScriptType.Null, null));

        AddMethod(optMenuItemCmdCls, "Init", ZScriptType.ForClass(optMenuItemCmdCls), ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                if (self != null && args.Length > 0) SetStructField(self, "mLabel", ZScriptValue.FromString(args[0].AsString()));
                if (self != null && args.Length > 1) SetStructField(self, "mAction", ZScriptValue.FromString(ReadStringOrName(vm, args[1])));
                res[0] = ZScriptValue.FromRef(self);
            }, ("label", ZScriptType.String, null), ("command", ZScriptType.Null, null), ("centered", ZScriptType.Bool, ZScriptValue.FromBool(false)));

        AddMethod(optMenuItemCmdCls, "Activate", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(true);
                if (self != null && optMenuItemCls.FindField("mAction") is { } f)
                {
                    string cmd = self.GetScriptField(f).AsString();
                    GetRuntime(vm)?.ExecuteConsoleCommand(cmd);
                }
            });

        // OptionMenuSettings static fields
        AddField(optMenuSettingsCls, "mFontColorValue", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.FromInt(5), readOnly: true); // CR_GOLD
        AddField(optMenuSettingsCls, "mFontColor", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.FromInt(9), readOnly: true);      // CR_WHITE
        AddField(optMenuSettingsCls, "mFontColorSelection", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.FromInt(6), readOnly: true); // CR_RED
        AddField(optMenuSettingsCls, "mLinespacing", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.FromInt(12), readOnly: true);
    }

    private static bool MatchesWadNamespace(ResourceNamespace entryNs, int zdoomNs) => zdoomNs switch
    {
        -1 => true,
        0 => entryNs is ResourceNamespace.Global or ResourceNamespace.Undefined or ResourceNamespace.Textures
            or ResourceNamespace.Graphics or ResourceNamespace.Sounds or ResourceNamespace.Music or ResourceNamespace.Fonts,
        1 => entryNs == ResourceNamespace.Sprites,
        2 => entryNs == ResourceNamespace.Flats,
        3 => entryNs == ResourceNamespace.Colormaps,
        4 => entryNs == ResourceNamespace.ACS,
        5 => entryNs == ResourceNamespace.Textures,
        7 => entryNs is ResourceNamespace.Textures or ResourceNamespace.Graphics or ResourceNamespace.Sprites,
        8 => entryNs == ResourceNamespace.Voxels,
        _ => true
    };

    private static int GetScreenWidth(ZScriptVm vm) =>
        vm.UiContext is IZScriptScreenDrawer d ? d.Width : (GetRuntime(vm)?.LastScreenWidth ?? 1920);

    private static int GetScreenHeight(ZScriptVm vm) =>
        vm.UiContext is IZScriptScreenDrawer d ? d.Height : (GetRuntime(vm)?.LastScreenHeight ?? 1080);

    private static int GetTextureIndex(ZScriptObject? texObj)
    {
        if (texObj == null) return -1;
        if (texObj.NativeHost is int idx) return idx;
        if (texObj.Class.FindField("TexIndex") is { } f) return texObj.GetScriptField(f).AsInt();
        return -1;
    }

    private static int GetTextureIndex(in ZScriptValue val) =>
        val.Kind == ZScriptRegKind.Int ? val.AsInt() : GetTextureIndex(val.RefVal as ZScriptObject);

    private static ZScriptDrawOptions ParseDtaOptions(ReadOnlySpan<ZScriptValue> tags)
    {
        var opts = ZScriptDrawOptions.Default;
        for (int i = 0; i + 1 < tags.Length; i += 2)
        {
            int tag = tags[i].AsInt();
            var val = tags[i + 1];
            switch (tag)
            {
                case DtaAlpha: opts.Alpha = (float)val.AsDouble(); break;
                case DtaVirtualWidth:
                case DtaVirtualWidthF: opts.VirtualWidth = (int)Math.Round(val.AsDouble()); break;
                case DtaVirtualHeight:
                case DtaVirtualHeightF: opts.VirtualHeight = (int)Math.Round(val.AsDouble()); break;
                case DtaKeepRatio: opts.KeepRatio = val.AsBool(); break;
                case DtaCleanNoMove1: opts.CleanNoMove1 = val.AsBool(); break;
                case DtaClean:
                case DtaCleanNoMove: opts.Clean = val.AsBool(); break;
                case DtaColorOverlay: opts.ColorOverlay = unchecked((uint)val.AsInt()); break;
                case DtaColor: opts.Color = unchecked((uint)val.AsInt()); opts.HasColor = true; break;
                case DtaFillColor: opts.FillColor = unchecked((uint)val.AsInt()); opts.HasFillColor = true; break;
                case DtaFlipX: opts.FlipX = val.AsBool(); break;
                case DtaFlipY: opts.FlipY = val.AsBool(); break;
                case DtaCenterOffset: opts.CenterOffset = val.AsBool(); break;
                case DtaCenterBottomOffset: opts.CenterBottomOffset = val.AsBool(); break;
                case DtaLeftOffset:
                case DtaLeftOffsetF: opts.LeftOffset = (int)Math.Round(val.AsDouble()); break;
                case DtaTopOffset:
                case DtaTopOffsetF: opts.TopOffset = (int)Math.Round(val.AsDouble()); break;
                case DtaDestWidth: opts.DestWidth = val.AsInt(); break;
                case DtaDestHeight: opts.DestHeight = val.AsInt(); break;
                case DtaDestWidthF: opts.DestWidthF = val.AsDouble(); break;
                case DtaDestHeightF: opts.DestHeightF = val.AsDouble(); break;
                case DtaRotate: opts.Rotate = val.AsDouble(); break;
                case DtaScaleX: opts.ScaleX = val.AsDouble(); break;
                case DtaScaleY: opts.ScaleY = val.AsDouble(); break;
                case DtaClipLeft: opts.ClipLeft = val.AsInt(); opts.HasClipRect = true; break;
                case DtaClipTop: opts.ClipTop = val.AsInt(); opts.HasClipRect = true; break;
                case DtaClipRight: opts.ClipRight = val.AsInt(); opts.HasClipRect = true; break;
                case DtaClipBottom: opts.ClipBottom = val.AsInt(); opts.HasClipRect = true; break;
                case DtaFullscreen: opts.Fullscreen = val.AsBool(); break;
                case DtaLegacyRenderStyle: opts.LegacyRenderStyle = val.AsInt(); break;
                case DtaTranslationIndex: opts.TranslationIndex = val.AsInt(); break;
            }
        }
        return opts;
    }

    private static ZScriptValue GetStructField(ZScriptObject obj, string name) =>
        obj.Class.FindField(name) is { } f ? obj.GetScriptField(f) : ZScriptValue.Zero;

    private static void SetStructField(ZScriptObject obj, string name, ZScriptValue val)
    {
        if (obj.Class.FindField(name) is { } f)
            obj.SetScriptField(f, val);
    }

    private static void AddScriptStructField(ZScriptClass cls, string name, ZScriptType type)
    {
        if (cls.FieldsByName.ContainsKey(name))
            return;
        var field = new ZScriptFieldInfo(name, type, ZScriptModifiers.None, cls.Scope, cls)
        {
            SlotIndex = type.RegKind switch
            {
                ZScriptRegKind.Int => cls.IntFieldCount++,
                ZScriptRegKind.Float => cls.FloatFieldCount++,
                ZScriptRegKind.String => cls.StringFieldCount++,
                _ => cls.RefFieldCount++
            }
        };
        cls.FieldsByName[name] = field;
        cls.AllFields.Add(field);
    }

    private sealed class ZScriptObjectEnumerator
    {
        private readonly List<ZScriptObject>? m_items;
        private readonly ZScriptAttachedInventoryBucket? m_bucket;
        private readonly ZScriptWorldRuntime? m_runtime;
        private int m_idx = -1;
        private int m_bucketPhase; // 0 = Active, 1 = Quiescent (full bucket scan)
        private bool m_pureMode;
        private bool m_canQuiescePrev;
        private bool m_hasBudgetDist;
        private bool m_hasLiveRenderer;
        private int m_renderCutoffTick;
        private double m_budgetDistSq;
        private double m_playerX, m_playerY;
        private ZScriptObject? m_prevToken;
        private Entity? m_prevOwner;
        private double m_snapAngle, m_snapPitch, m_snapRoll, m_snapScaleX, m_snapScaleY;
        private Vec3D m_snapPos, m_snapVel, m_snapWorldOffset;
        private int m_snapHealth, m_snapRenderFlags, m_snapFlags1, m_snapFlags2, m_snapFlags3, m_snapMoveDir, m_snapFrameIdx;
        private ZDoomEntityFlags m_snapZDoomFlags;

        public ZScriptObject? Current { get; private set; }

        public ZScriptObjectEnumerator(List<ZScriptObject> items)
        {
            m_items = items;
        }

        public ZScriptObjectEnumerator(ZScriptAttachedInventoryBucket? bucket, ZScriptWorldRuntime runtime)
        {
            m_bucket = bucket;
            m_runtime = runtime;
        }

        public void Reset()
        {
            m_idx = -1;
            m_bucketPhase = 0;
            Current = null;
        }

        public void BeginPurePass(ZScriptVm vm)
        {
            if (m_bucket == null || m_runtime == null)
                return;
            m_runtime.PreparePureBucketPass(m_bucket);
            m_pureMode = true;
            m_canQuiescePrev = false;
            m_idx = m_bucket.Active.Count;
            m_prevToken = null;
            m_prevOwner = null;
            vm.TrackedIterationToken = null;
            vm.TrackedIterationMutated = false;

            var world = m_runtime.World;
            m_budgetDistSq = world.EffectiveSmoothRotationDistanceSquared;
            m_hasBudgetDist = !double.IsPositiveInfinity(m_budgetDistSq);
            m_hasLiveRenderer = world.LastRenderGametick > 0;
            m_renderCutoffTick = world.LastRenderGametick - 2;
            var player = world.Player;
            if (player != null)
            {
                m_playerX = player.Position.X;
                m_playerY = player.Position.Y;
            }
            else
            {
                m_hasBudgetDist = false;
            }
        }

        public void EndPurePass(ZScriptVm vm)
        {
            if (!m_pureMode)
                return;
            FinalizePreviousPureItem(vm);
            m_pureMode = false;
        }

        public bool MoveNext()
        {
            if (m_items != null)
            {
                if (++m_idx < m_items.Count)
                {
                    Current = m_items[m_idx];
                    return true;
                }
                Current = null;
                return false;
            }
            return MoveNextBucketFull();
        }

        public bool MoveNext(ZScriptVm vm)
        {
            if (!m_pureMode)
                return MoveNext();

            if (m_canQuiescePrev)
                FinalizePreviousPureItem(vm);
            else
            {
                m_prevToken = null;
                m_prevOwner = null;
                vm.TrackedIterationToken = null;
                vm.TrackedIterationMutated = false;
            }

            var active = m_bucket!.Active;
            while (true)
            {
                m_idx--;
                if (m_idx >= active.Count)
                    m_idx = active.Count - 1;
                if (m_idx < 0)
                {
                    Current = null;
                    return false;
                }

                var item = active[m_idx];
                if (item.IsDestroyed)
                    continue;

                Entity? owner = item.NativeHost is ZScriptAttachedInventory att ? att.Owner : null;
                if (owner != null && owner.IsDisposed)
                    continue;

                bool canQuiesce = false;
                if (owner != null)
                {
                    bool isDead = owner.IsDead();
                    bool hasTarget = owner.Target() != null;

                    // Distance / visibility / playsim-budget gating for pure visual-only passes:
                    // skip active combat monsters that are off-screen or beyond SlowTickDistance / dynamic budget.
                    // Dead actors and unalerted actors still run so slope alignment and quiescence settle cleanly.
                    if (!isDead && hasTarget)
                    {
                        if (m_hasLiveRenderer && owner.LastRenderGametick < m_renderCutoffTick)
                            continue;

                        if (m_hasBudgetDist)
                        {
                            double dx = owner.Position.X - m_playerX;
                            double dy = owner.Position.Y - m_playerY;
                            if (dx * dx + dy * dy > m_budgetDistSq)
                                continue;
                        }
                    }

                    canQuiesce = isDead || !hasTarget;
                    if (canQuiesce)
                    {
                        m_prevToken = item;
                        m_prevOwner = owner;
                        m_snapAngle = owner.AngleRadians;
                        m_snapPitch = owner.PitchRadians;
                        m_snapRoll = owner.RollRadians;
                        m_snapScaleX = owner.Scale.X;
                        m_snapScaleY = owner.Scale.Y;
                        m_snapPos = owner.Position;
                        m_snapVel = owner.Velocity;
                        m_snapWorldOffset = owner.WorldOffset;
                        m_snapHealth = owner.Health;
                        m_snapRenderFlags = owner.RenderFlags;
                        m_snapFlags1 = owner.Flags.Flags1;
                        m_snapFlags2 = owner.Flags.Flags2;
                        m_snapFlags3 = owner.Flags.Flags3;
                        m_snapZDoomFlags = owner.ZDoomFlags;
                        m_snapMoveDir = owner.MoveDirInt;
                        m_snapFrameIdx = owner.FrameState.Frame.MasterFrameIndex;
                        vm.TrackedIterationToken = item;
                        vm.TrackedIterationMutated = false;
                    }
                }

                m_canQuiescePrev = canQuiesce;
                Current = item;
                return true;
            }
        }

        private bool MoveNextBucketFull()
        {
            if (m_bucket == null)
            {
                Current = null;
                return false;
            }

            while (true)
            {
                var list = m_bucketPhase == 0 ? m_bucket.Active : m_bucket.Quiescent;
                if (++m_idx < list.Count)
                {
                    Current = list[m_idx];
                    return true;
                }
                if (m_bucketPhase == 0)
                {
                    m_bucketPhase = 1;
                    m_idx = -1;
                    continue;
                }
                Current = null;
                return false;
            }
        }

        private void FinalizePreviousPureItem(ZScriptVm vm)
        {
            var tok = m_prevToken;
            var owner = m_prevOwner;
            m_prevToken = null;
            m_prevOwner = null;
            bool mutated = vm.TrackedIterationMutated;
            vm.TrackedIterationToken = null;
            vm.TrackedIterationMutated = false;

            if (tok == null || owner == null || mutated || tok.IsDestroyed || owner.IsDisposed)
                return;

            if ((owner.IsDead() || owner.Target() == null) &&
                owner.Velocity == Vec3D.Zero &&
                owner.Position == owner.PrevPosition &&
                owner.PrevAngleRadians == owner.AngleRadians &&
                owner.PrevPitchRadians == owner.PitchRadians &&
                owner.PrevRollRadians == owner.RollRadians &&
                owner.AngleRadians == m_snapAngle &&
                owner.PitchRadians == m_snapPitch &&
                owner.RollRadians == m_snapRoll &&
                owner.RenderFlags == m_snapRenderFlags &&
                owner.Health == m_snapHealth &&
                owner.Position == m_snapPos &&
                owner.Velocity == m_snapVel &&
                owner.Scale.X == m_snapScaleX &&
                owner.Scale.Y == m_snapScaleY &&
                owner.WorldOffset == m_snapWorldOffset &&
                owner.Flags.Flags1 == m_snapFlags1 &&
                owner.Flags.Flags2 == m_snapFlags2 &&
                owner.Flags.Flags3 == m_snapFlags3 &&
                owner.ZDoomFlags == m_snapZDoomFlags &&
                owner.MoveDirInt == m_snapMoveDir &&
                owner.FrameState.Frame.MasterFrameIndex == m_snapFrameIdx)
            {
                m_runtime!.MarkAttachedInventoryQuiescent(tok, owner);
            }
        }
    }

    private sealed class ZScriptIntEnumerator(List<int> items)
    {
        private readonly List<int> m_items = items;
        private int m_idx = -1;
        public int Current => (uint)m_idx < (uint)m_items.Count ? m_items[m_idx] : -1;
        public bool MoveNext() => ++m_idx < m_items.Count;
    }
}

public struct ZScriptDrawOptions
{
    public float Alpha;
    public int VirtualWidth;
    public int VirtualHeight;
    public double VirtualWidthF;
    public double VirtualHeightF;
    public bool KeepRatio;
    public bool CleanNoMove1;
    public bool Clean;
    public uint ColorOverlay;
    public uint Color;
    public bool HasColor;
    public uint FillColor;
    public bool HasFillColor;
    public bool FlipX;
    public bool FlipY;
    public bool CenterOffset;
    public bool CenterBottomOffset;
    public bool HasItemAnchor;
    public double ItemAnchorX;
    public double ItemAnchorY;
    public int LeftOffset;
    public int TopOffset;
    public int DestWidth;
    public int DestHeight;
    public double DestWidthF;
    public double DestHeightF;
    public double Rotate;
    public bool HasSourceCrop;
    public double SourceCropMinX;
    public double SourceCropMinY;
    public double SourceCropMaxX;
    public double SourceCropMaxY;
    public double ScaleX;
    public double ScaleY;
    public int ClipLeft;
    public int ClipTop;
    public int ClipRight;
    public int ClipBottom;
    public bool HasClipRect;
    public bool Fullscreen;
    public int LegacyRenderStyle;
    public int TranslationIndex;

    public static ZScriptDrawOptions Default => new()
    {
        Alpha = 1.0f,
        ScaleX = 1.0,
        ScaleY = 1.0,
        ClipRight = int.MaxValue,
        ClipBottom = int.MaxValue
    };
}

public interface IZScriptScreenDrawer
{
    int Width { get; }
    int Height { get; }
    int StatusBarTop => (int)(Height * 0.84);
    int GetFontHeight(string fontName) => 12;
    int MeasureTextWidth(string fontName, string text) => (text?.Length ?? 0) * 8;
    void Dim(uint argbColor, float alpha, int x, int y, int width, int height);
    void Clear(int left, int top, int right, int bottom, uint color) =>
        Dim(color, 1.0f, left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    void DrawLine(int x0, int y0, int x1, int y1, uint color, int alpha = 255) { }
    void DrawThickLine(int x0, int y0, int x1, int y1, double thickness, uint color, int alpha = 255) =>
        DrawLine(x0, y0, x1, y1, color, alpha);
    void SetClipRect(int x, int y, int width, int height) { }
    void GetClipRect(out int x, out int y, out int width, out int height)
    {
        x = 0;
        y = 0;
        width = Width;
        height = Height;
    }
    void ClearClipRect() { }
    void DrawText(string fontName, int translationColor, double x, double y, string text);
    void DrawText(string fontName, int translationColor, double x, double y, string text, in ZScriptDrawOptions options) =>
        DrawText(fontName, translationColor, x, y, text);
    void DrawTexture(int textureIndex, double x, double y);
    void DrawTexture(int textureIndex, double x, double y, in ZScriptDrawOptions options) =>
        DrawTexture(textureIndex, x, y);
    void DrawShape(int textureIndex, ZScriptShape2D shape, in ZScriptDrawOptions options) { }
}
