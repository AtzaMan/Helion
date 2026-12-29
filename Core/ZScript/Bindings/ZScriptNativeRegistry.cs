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

    private static void RegisterProjectBrutalityExtensions2(ZScriptCompiledProgram program)
    {
        RegisterExtendedConstants2(program);

        var objCls = program.FindClass("Object")!;
        var actorCls = program.FindClass("Actor")!;
        var invCls = program.FindClass("Inventory")!;
        var weaponCls = program.FindClass("Weapon")!;
        var ammoCls = program.FindClass("Ammo")!;
        var playerPawnCls = program.FindClass("PlayerPawn")!;
        var playerInfoCls = program.FindClass("PlayerInfo")!;
        var levelCls = program.FindClass("LevelLocals")!;
        var sectorCls = program.FindClass("Sector")!;
        var secPlaneCls = program.FindClass("SecPlane")!;
        var f3dFloorCls = program.FindClass("F3DFloor")!;
        var lineCls = program.FindClass("Line")!;
        var texIdCls = program.FindClass("TextureID")!;
        var texManCls = program.FindClass("TexMan")!;
        var fontCls = program.FindClass("Font")!;
        var screenCls = program.FindClass("Screen")!;
        var consoleCls = program.FindClass("Console")!;
        var cvarCls = program.FindClass("CVar")!;
        var bindingsCls = program.FindClass("Bindings")!;
        var statusBarCls = program.FindClass("BaseStatusBar")!;
        var statusScreenCls = program.FindClass("StatusScreen")!;
        var staticHandlerCls = program.FindClass("StaticEventHandler")!;
        var visualThinkerCls = program.FindClass("VisualThinker")!;
        var basicArmorCls = program.FindClass("BasicArmor")!;
        var basicArmorPickupCls = program.FindClass("BasicArmorPickup")!;
        var basicArmorBonusCls = program.FindClass("BasicArmorBonus")!;
        var optMenuCls = program.FindClass("OptionMenu")!;
        var optMenuItemCls = program.FindClass("OptionMenuItem")!;
        var netCmdCls = program.FindClass("NetworkCommand")!;
        var lineTraceDataCls = program.FindClass("FLineTraceData")!;

        RegisterExtendedSystemBindings2(program, netCmdCls, out var teamCls);
        RegisterExtendedInventoryBindings2(program, weaponCls, basicArmorCls, basicArmorPickupCls, basicArmorBonusCls, out var dropItemCls, out var weaponSlotsCls);
        RegisterExtendedObjectBindings2(program, objCls, actorCls, texIdCls, fontCls, teamCls);
        RegisterExtendedWorldBindings2(program, actorCls, levelCls, sectorCls, secPlaneCls, f3dFloorCls, lineCls, texIdCls, lineTraceDataCls, visualThinkerCls, out var terrainDefCls);
        var randomSpawnerCls = program.FindClass("RandomSpawner")!;
        RegisterExtendedActorBindings2(actorCls, invCls, weaponCls, ammoCls, dropItemCls, terrainDefCls);
        RegisterRandomSpawnerBindings(randomSpawnerCls, actorCls);
        RegisterExtendedPlayerBindings2(playerPawnCls, playerInfoCls, weaponSlotsCls);
        RegisterExtendedUiMenuBindings2(program, actorCls, ammoCls, staticHandlerCls, statusScreenCls, optMenuCls, optMenuItemCls, cvarCls, statusBarCls, fontCls, screenCls, texIdCls, texManCls, bindingsCls, consoleCls);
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

                    if (vm.TraceTickPurity)
                        vm.RecordTraceCVarRead(cv);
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

    private static ZScriptMethodInfo AddMultiReturnMethod(ZScriptClass cls, string name, List<ZScriptType> retTypes, ZScriptScope scope, ZScriptModifiers mods, ZScriptNativeMethod impl, params (string Name, ZScriptType Type, ZScriptValue? Default)[] parms)
    {
        var method = new ZScriptMethodInfo(name, cls, retTypes, mods | ZScriptModifiers.Native, scope)
        {
            NativeImpl = impl
        };
        foreach (var (pName, pType, pDef) in parms)
            method.Parameters.Add(new ZScriptParamInfo(pName, pType, ZScriptModifiers.None, pDef));
        cls.MethodsByName[name] = method;
        return method;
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
        if (obj.NativeHost is IPowerup p)
            return p.PowerupDefinition;
        if (obj.NativeHost is ZScriptPlayerAmmoProxy ap && ap.Definition != null)
            return ap.Definition;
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
