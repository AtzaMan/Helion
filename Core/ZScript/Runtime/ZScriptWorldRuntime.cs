using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Helion.Geometry.Vectors;
using Helion.Resources;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.ZDoom;
using Helion.Util;
using Helion.Util.Loggers;
using Helion.World;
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
using Helion.ZScript.Bindings;
using Helion.ZScript.Compiler.Ast;
using NLog;

namespace Helion.ZScript.Runtime;

public sealed class ZScriptPSpriteHost(Player player, int layer)
{
    public Player Player { get; set; } = player;
    public int Layer { get; } = layer;
}

public sealed class ZScriptVertexHost(int index, Vec2D position)
{
    public int Index { get; } = index;
    public Vec2D Position { get; } = position;
}

public sealed class ZScriptCanvas(string name, int width, int height)
{
    public string Name { get; } = name;
    public int Width { get; } = Math.Max(1, width);
    public int Height { get; } = Math.Max(1, height);
    public uint LastClearColor { get; set; }
    public bool HasBeenCleared { get; set; }
}

public sealed class ZScriptVisualThinkerHost
{
    public Vec3D Pos;
    public Vec3D Prev;
    public Vec3D Vel;
    public Vec2D Scale = Vec2D.One;
    public Vec2D PrevScale = Vec2D.One;
    public Vec2D Offset;
    public double Alpha = 1.0;
    public double PrevAlpha = 1.0;
    public double Roll;
    public double PrevRoll;
    public int Flags;
    public int ScFlags;
    public int TextureIndex;
    public string? TextureName;
    public uint SColor = 0xFFFFFFu;
    public int LightLevel = -1;
    public int Translation;
    public RenderStyle RenderStyle = RenderStyle.Normal;
    public bool HasTicked;
}

public sealed class ZScriptCustomStatBucket
{
    public readonly List<ZScriptThinker> Items = [];
    public int Head;
    public int DeadCount;
    public int LiveCount;

    public void CompactIfNeeded(int statNum)
    {
        int count = Items.Count;
        while (Head < count)
        {
            var t = Items[Head];
            if (t.IsDestroyed || t.StatNum != statNum || (t.NativeHost is Entity e && e.IsDisposed))
            {
                Head++;
                if (DeadCount > 0)
                    DeadCount--;
            }
            else
            {
                break;
            }
        }
        if (Head > 32 && Head * 2 >= count)
        {
            Items.RemoveRange(0, Head);
            Head = 0;
            count = Items.Count;
        }
        // Also prune interior destroyed/moved entries (e.g. gibs/smoke/blood spots that expired
        // naturally behind an older live entry) so long slaughter-map sessions never bloat scans.
        if (DeadCount > 128 && DeadCount * 2 >= count - Head)
        {
            int write = 0;
            for (int i = Head; i < count; i++)
            {
                var t = Items[i];
                if (t.IsDestroyed || t.StatNum != statNum || (t.NativeHost is Entity e && e.IsDisposed))
                    continue;
                Items[write++] = t;
            }
            if (write < count)
                Items.RemoveRange(write, count - write);
            Head = 0;
            DeadCount = 0;
            LiveCount = write;
        }
    }
}

public sealed class ZScriptStatusScreenHost
{
    public Action<string>? PlaySound;
    public Action? StartMusic;
    public Action<string>? ChangeMusic;
    public bool HasNextMap;
}

public sealed class ZScriptAttachedInventoryBucket(ZScriptClass cls)
{
    public ZScriptClass Class { get; } = cls;
    public readonly List<ZScriptObject> Active = [];
    public readonly List<ZScriptObject> Quiescent = [];
    public int LastEnvironmentVersion;
}

/// <summary>
/// Per-world ZScript runtime controller hosted by WorldBase.
/// Coordinates VM execution, Thinkers, EventHandlers, CVars, Inventory DoEffect, Console bridge,
/// and Entity ↔ ZScriptObject binding.
/// </summary>
public sealed class ZScriptWorldRuntime
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public IWorld World { get; }
    public ZScriptCompiledProgram Program { get; }
    public ZScriptThinkerManager Thinkers { get; }
    public ZScriptVm Vm { get; }
    public ZScriptEventManager Events { get; }
    public ZScriptPostProcessState PostProcessShaders { get; } = new();
    public List<ZScriptThinker> VisualThinkers { get; } = [];
    public ZScriptStatusScreenHost? ActiveStatusScreenHost { get; set; }
    public ZScriptObject? LevelObject { get; }
    public ZScriptObject? GameInfoObject { get; }
    public ZScriptObject? StatusBarObject { get; private set; }
    public ZScriptObject? SmallFontObject { get; }
    public ZScriptObject? BigFontObject { get; }
    public ZScriptObject? ConFontObject { get; }
    public ZScriptObject? OptionMenuSettingsObject { get; }
    public ZScriptArray PlayersArray { get; }
    public ZScriptArray PlayerInGameArray { get; }
    private ZScriptObject? m_skyFlatTextureId;
    public ZScriptArray GameInfoNormForwardMoveArray { get; }
    public ZScriptArray GameInfoNormSideMoveArray { get; }
    public bool GlobalFreeze { get; set; }
    public int LastScreenWidth { get; set; } = 1920;
    public int LastScreenHeight { get; set; } = 1080;
    public int LastStatusBarTop { get; set; } = 910;
    public int StatusBarVirtualWidth { get; set; } = 320;
    public int StatusBarVirtualHeight { get; set; } = 200;
    public double StatusBarVirtualWidthF { get; set; } = 320.0;
    public double StatusBarVirtualHeightF { get; set; } = 200.0;
    public int StatusBarBaseWidth { get; set; } = 320;
    public int StatusBarBaseHeight { get; set; } = 200;
    public int StatusBarHudWidth { get; set; } = 320;
    public int StatusBarHudHeight { get; set; } = 200;
    public int StatusBarRelTop { get; set; }
    public bool StatusBarFullscreenOffsets { get; set; }
    public bool StatusBarKeepRatio { get; set; } = true;
    public double StatusBarAlpha { get; set; } = 1.0;
    public Action<string>? ExternalConsoleCommandHandler { get; set; }

    public bool HasCustomStatusBar =>
        StatusBarObject != null &&
        m_statusBarDrawMethod != null &&
        !StatusBarObject.Class.Name.Equals("BaseStatusBar", StringComparison.OrdinalIgnoreCase);

    public const int GraphicTextureHandleBase = 0x4000_0000;
    public const int CustomFontColorIndexBase = 1000;

    private readonly Dictionary<string, ZScriptCVar> m_cvars = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> m_menuCVars = new(StringComparer.OrdinalIgnoreCase);
    private bool m_refreshingDynamicLights;
    private int m_handlePickupDepth;
    private readonly Dictionary<int, ZScriptObject> m_sectorWrappers = [];
    private readonly Dictionary<int, ZScriptObject> m_lineWrappers = [];
    private readonly Dictionary<int, ZScriptClass?> m_entityDefClassCache = [];
    private int[] m_entityDefNameIdCache = [];
    private readonly Dictionary<string, (int DefCount, int[] MatchingDefIds, bool[] MatchMask)> m_thinkerFilterDefMatchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ZScriptClass?> m_decorateClassProxies = new(StringComparer.OrdinalIgnoreCase);
    private int[] m_spriteIndexByNameId = [];
    private struct CVarNameCacheEntry
    {
        public byte State; // 0 = uncached, 1 = found, 2 = miss
        public ZScriptCVar? CVar;
        public ZScriptObject? Wrapper;
    }
    private CVarNameCacheEntry[] m_cvarByNameId = [];
    private readonly ZScriptClass? m_cvarClass;
    private readonly Dictionary<ZScriptClass, ZScriptAttachedInventoryBucket> m_attachedInventoryByClass = [];
    private readonly ZScriptCustomStatBucket?[] m_customStatBuckets = new ZScriptCustomStatBucket?[ZScriptThinker.MaxStatNum];
    private int m_totalActiveAttachedInventory;
    private int m_quiescentEnvironmentVersion;
    private bool m_anyQuiescentMissedCVarLookup;
    private bool m_anyCheckReplacementMissedCVarLookup;
    private bool m_anyIdleLookMissedCVarLookup;
    private bool m_lastObservedGlobalFreeze;
    private bool m_lastObservedTickFreeze;
    private readonly List<Entity> m_tickQuiescentEntities = [];
    public int TickQuiescentEntityCount => m_tickQuiescentEntities.Count;
    private ZScriptObject? m_reusableActorWrapper;
    private bool m_inTransientActorWrapper;
    private readonly Dictionary<int, ZScriptObject> m_sideWrappers = [];
    private readonly Dictionary<int, ZScriptObject> m_vertexWrappers = [];
    private readonly Dictionary<int, ZScriptObject> m_secPlaneWrappers = [];
    private readonly Dictionary<Sector3D, ZScriptObject> m_f3dFloorWrappers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, ZScriptObject> m_canvasWrappers = new(StringComparer.OrdinalIgnoreCase);
    private List<Entry>? m_allArchiveEntries;
    private Dictionary<(string Name, int StartLump, int Ns), int>? m_findLumpCache;
    private Dictionary<(string Name, int StartLump, bool NoExt), int>? m_findLumpFullNameCache;
    private readonly Dictionary<int, ZScriptObject> m_playerWrappers = [];
    private readonly Dictionary<int, ZScriptObject> m_userCmdWrappers = [];
    private readonly Dictionary<string, int> m_resolvedTextureHandleCache = new(StringComparer.OrdinalIgnoreCase);
    private string? m_lastTexLookupName;
    private ZScriptObject? m_lastTexLookupObj;
    private readonly Dictionary<int, (string Name, int Width, int Height, int OffsetX, int OffsetY)> m_textureInfoCache = [];
    private readonly Dictionary<int, Dictionary<string, ZScriptObject>> m_playerInventoryProxies = [];
    private ZScriptClass? m_basicArmorClass;
    private readonly Dictionary<(int PlayerNum, int Layer), ZScriptObject> m_pspriteWrappers = [];
    private readonly Dictionary<int, List<Entity>> m_playerInteractionTargets = [];
    private readonly Dictionary<string, ZScriptObject> m_entityDefDefaultObjects = new(StringComparer.OrdinalIgnoreCase);
    private ZScriptArray? m_sectorsArray;
    private ZScriptArray? m_linesArray;
    private ZScriptArray? m_sidesArray;
    private ZScriptArray? m_verticesArray;
    private List<ZScriptVertexHost>? m_vertexHosts;
    private readonly Dictionary<string, ZScriptObject> m_menuDescriptors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> m_graphicTextureIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Name, int Width, int Height, int OffsetX, int OffsetY)> m_graphicTextures = [];
    private readonly Dictionary<int, ZScriptObject> m_textureIdCache = [];
    private readonly Dictionary<(int PlayerNum, string AmmoName), ZScriptObject> m_playerAmmoProxies = [];
    private readonly Dictionary<(int PlayerNum, int DefId), ZScriptObject> m_playerItemProxies = [];
    private readonly ConditionalWeakTable<IPowerup, ZScriptObject> m_powerupFallbackWrappers = new();
    private readonly List<ZScriptObject> m_invChainScratch = [];
    private readonly HashSet<ZScriptObject> m_invChainSeen = new(ReferenceEqualityComparer.Instance);
    private Dictionary<string, int>? m_customFontColorIndices;
    private List<uint>? m_customFontColorValues;
    private bool m_statusBarNewGameCalled;
    private readonly ZScriptClass? m_actorClass;
    private readonly ZScriptClass? m_playerPawnClass;
    private readonly ZScriptClass? m_inventoryClass;
    private readonly ZScriptClass? m_powerupClass;
    private readonly ZScriptClass? m_ammoClass;
    private readonly ZScriptClass? m_weaponClass;
    private readonly ZScriptClass? m_sectorClass;
    private readonly ZScriptClass? m_lineClass;
    private readonly ZScriptClass? m_sideClass;
    private readonly ZScriptClass? m_vertexClass;
    private readonly ZScriptClass? m_secPlaneClass;
    private readonly ZScriptClass? m_f3dFloorClass;
    private readonly ZScriptClass? m_canvasClass;
    private readonly ZScriptClass? m_playerInfoClass;
    private readonly ZScriptClass? m_userCmdClass;
    private readonly ZScriptClass? m_pspriteClass;
    private readonly ZScriptClass? m_textureIdClass;
    private readonly ZScriptClass? m_fontClass;
    private readonly ZScriptClass? m_optionMenuDescClass;
    private readonly ZScriptClass? m_optionMenuItemCmdClass;
    private readonly ZScriptClass? m_menuClass;
    private ZScriptObject? m_currentMenu;
    private ZScriptMethodInfo? m_statusBarDrawMethod;
    private ZScriptMethodInfo? m_statusBarTickMethod;
    private readonly ZScriptValue[] m_statusBarDrawArgs = new ZScriptValue[2];
    private readonly HashSet<int> m_activeDamageMobjEntities = [];
    private readonly List<(int Player, string Command, List<ZScriptValue> Payload)> m_pendingNetworkCommands = [];
    private readonly HashSet<int> m_activeDieEntities = [];

    public bool HasActiveScripts => Events.HasHandlers || Thinkers.Thinkers.Count > 0 || Program.OrderedClasses.Exists(c => !c.IsNative);

    public ZScriptWorldRuntime(IWorld world, ZScriptCompiledProgram program, ReadOnlyMemory<byte> persistentState = default)
    {
        World = world;
        Program = program;
        Thinkers = new ZScriptThinkerManager();
        Vm = new ZScriptVm(program, Thinkers)
        {
            WorldContext = this,
            DefaultNativeFieldResolver = TryResolveDefaultNativeField,
            OnWakeTickQuiescent = WakeTickQuiescentObject,
            OnWakeAllTickQuiescent = WakeAllTickQuiescentEntities
        };
        Events = new ZScriptEventManager(this);
        Vm.OnInvalidateCheckReplacementCache = Events.InvalidateCheckReplacementCache;

        var fsppCls = program.FindClass("FSpawnParticleParams");
        if (fsppCls != null)
            InitParticleParamsSlots(fsppCls);

        m_actorClass = program.FindClass("Actor");
        m_cvarClass = program.FindClass("CVar");
        m_playerPawnClass = program.FindClass("PlayerPawn") ?? m_actorClass;
        m_inventoryClass = program.FindClass("Inventory") ?? m_actorClass;
        m_powerupClass = program.FindClass("Powerup") ?? m_inventoryClass;
        m_ammoClass = program.FindClass("Ammo") ?? m_inventoryClass;
        m_weaponClass = program.FindClass("Weapon") ?? m_inventoryClass;
        m_sectorClass = program.FindClass("Sector");
        m_lineClass = program.FindClass("Line");
        m_sideClass = program.FindClass("Side");
        m_vertexClass = program.FindClass("Vertex");
        m_secPlaneClass = program.FindClass("SecPlane");
        m_f3dFloorClass = program.FindClass("F3DFloor");
        m_canvasClass = program.FindClass("Canvas");
        m_playerInfoClass = program.FindClass("PlayerInfo");
        m_userCmdClass = program.FindClass("UserCmd");
        m_pspriteClass = program.FindClass("PSprite");
        m_textureIdClass = program.FindClass("TextureId");
        m_fontClass = program.FindClass("Font");
        m_optionMenuDescClass = program.FindClass("OptionMenuDescriptor");
        m_optionMenuItemCmdClass = program.FindClass("OptionMenuItemCommand");
        m_menuClass = program.FindClass("Menu");

        var levelCls = program.FindClass("LevelLocals");
        LevelObject = levelCls?.CreateInstance(0, world);
        Vm.TraceLevelObject = LevelObject;

        var gameInfoCls = program.FindClass("GameInfoStruct");
        GameInfoObject = gameInfoCls?.CreateInstance(0, world);

        var optSettingsCls = program.FindClass("OptionMenuSettings");
        OptionMenuSettingsObject = optSettingsCls?.CreateInstance(0, this);

        SmallFontObject = m_fontClass?.CreateInstance(0, Constants.Fonts.Small);
        BigFontObject = m_fontClass?.CreateInstance(0, Constants.Fonts.LargeHud);
        ConFontObject = m_fontClass?.CreateInstance(0, Constants.Fonts.Console);

        var playerElemType = m_playerInfoClass != null ? ZScriptType.ForClass(m_playerInfoClass) : ZScriptType.Null;
        PlayersArray = new ZScriptArray(playerElemType);
        PlayersArray.Resize(8);
        PlayerInGameArray = new ZScriptArray(ZScriptType.Bool);
        PlayerInGameArray.Resize(8);

        var giDef = world.ArchiveCollection.GameInfo;
        GameInfoNormForwardMoveArray = new ZScriptArray(ZScriptType.Double);
        GameInfoNormForwardMoveArray.Push(ZScriptValue.FromFloat(giDef.NormForwardMoveWalk));
        GameInfoNormForwardMoveArray.Push(ZScriptValue.FromFloat(giDef.NormForwardMoveRun));
        GameInfoNormSideMoveArray = new ZScriptArray(ZScriptType.Double);
        GameInfoNormSideMoveArray.Push(ZScriptValue.FromFloat(giDef.NormSideMoveWalk));
        GameInfoNormSideMoveArray.Push(ZScriptValue.FromFloat(giDef.NormSideMoveRun));

        InitializeCVars();
        if (!persistentState.IsEmpty)
            Serialization.ZScriptSerializer.LoadPersistentState(this, persistentState);
        Events.RegisterFromGameInfo(world.ArchiveCollection.GameInfo.EventHandlers);

        string sbClassName = world.ArchiveCollection.GameInfo.StatusBarClass;
        if (!string.IsNullOrEmpty(sbClassName))
        {
            var sbCls = program.FindClass(sbClassName);
            if (sbCls != null && sbCls.IsDescendantOf("BaseStatusBar"))
            {
                StatusBarObject = sbCls.CreateInstance(Thinkers.AllocateObjectId());
                var initMethod = sbCls.FindMethod("Init");
                if (initMethod != null)
                    SafeInvoke(initMethod, StatusBarObject);
            }
        }
        if (StatusBarObject == null && program.FindClass("BaseStatusBar") is { } baseSb)
            StatusBarObject = baseSb.CreateInstance(0, world);
        if (StatusBarObject != null)
        {
            m_statusBarDrawMethod = StatusBarObject.Class.FindMethod("Draw");
            var sbTick = StatusBarObject.Class.FindMethod("Tick");
            if (sbTick != null && sbTick.NativeImpl == null && sbTick.Bytecode != null)
                m_statusBarTickMethod = sbTick;
        }
    }

    public ZScriptArray GetPlayersArray()
    {
        if (World.Player != null)
            PlayersArray.Set(World.Player.PlayerNumber, ZScriptValue.FromRef(WrapPlayer(World.Player)));
        return PlayersArray;
    }

    public ZScriptArray GetPlayerInGameArray()
    {
        if (World.Player != null)
            PlayerInGameArray.Set(World.Player.PlayerNumber, ZScriptValue.FromBool(true));
        return PlayerInGameArray;
    }

    public void RestoreStatusBarObject(ZScriptObject obj, bool runInit = false)
    {
        StatusBarObject = obj;
        m_statusBarNewGameCalled = true;
        if (runInit)
        {
            var initMethod = obj.Class.FindMethod("Init");
            if (initMethod != null)
                SafeInvoke(initMethod, obj);
        }
        m_statusBarDrawMethod = obj.Class.FindMethod("Draw");
        var sbTick = obj.Class.FindMethod("Tick");
        m_statusBarTickMethod = sbTick != null && sbTick.NativeImpl == null && sbTick.Bytecode != null ? sbTick : null;
    }

    public void OnStatusBarNewGame()
    {
        if (m_statusBarNewGameCalled || StatusBarObject == null)
            return;
        m_statusBarNewGameCalled = true;
        var ngMethod = StatusBarObject.Class.FindMethod("NewGame");
        if (ngMethod != null && ngMethod.NativeImpl == null && ngMethod.Bytecode != null)
            SafeInvoke(ngMethod, StatusBarObject);
    }

    public ZScriptObject? WrapPlayerAmmo(Player player, string? ammoName)
    {
        if (string.IsNullOrEmpty(ammoName) || player.IsDisposed)
            return null;

        Player target = ResolveLivePlayer(player);
        var def = World.EntityManager.DefinitionComposer.GetAmmoDefinition(ammoName)
            ?? World.EntityManager.DefinitionComposer.GetByName(ammoName);
        string resolvedName = def?.Name ?? ammoName;
        string keyName = resolvedName.ToUpperInvariant();
        if (m_playerAmmoProxies.TryGetValue((target.PlayerNumber, keyName), out var cached) &&
            !cached.IsDestroyed &&
            cached.NativeHost is ZScriptPlayerAmmoProxy cachedProxy)
        {
            if (!ReferenceEquals(cachedProxy.Owner, target))
                cachedProxy.Owner = target;
            return cached;
        }

        var cls = Program.FindClass(resolvedName)
            ?? Program.FindClass(ammoName)
            ?? ResolveDynamicActorClass(resolvedName, m_ammoClass)
            ?? m_ammoClass
            ?? m_inventoryClass;
        if (cls == null)
            return null;

        var proxy = new ZScriptPlayerAmmoProxy(target, def, resolvedName);
        var obj = cls.CreateInstance(0, proxy);
        m_playerAmmoProxies[(target.PlayerNumber, keyName)] = obj;
        return obj;
    }

    public int ResolveCustomFontColorIndex(string colorName)
    {
        if (string.IsNullOrEmpty(colorName))
            return -1;
        EnsureTextColorsParsed();
        return m_customFontColorIndices != null && m_customFontColorIndices.TryGetValue(colorName, out int idx) ? idx : -1;
    }

    public bool TryGetCustomFontColor(int colorIndex, out uint argb)
    {
        int rel = colorIndex - CustomFontColorIndexBase;
        if (m_customFontColorValues != null && (uint)rel < (uint)m_customFontColorValues.Count)
        {
            argb = m_customFontColorValues[rel];
            return true;
        }
        argb = 0xFFFFFFFFu;
        return false;
    }

    private void EnsureTextColorsParsed()
    {
        if (m_customFontColorIndices != null)
            return;

        m_customFontColorIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        m_customFontColorValues = [];

        foreach (var archive in World.ArchiveCollection.Archives)
        {
            foreach (var entry in archive.Entries)
            {
                if (!entry.Path.Name.Equals("TEXTCOLO", StringComparison.OrdinalIgnoreCase))
                    continue;
                ParseTextColoLump(entry.ReadDataAsString());
            }
        }
    }

    private void ParseTextColoLump(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || m_customFontColorIndices == null || m_customFontColorValues == null)
            return;

        int i = 0;
        int len = text.Length;
        while (i < len)
        {
            SkipTextColoWsAndComments(text, ref i);
            if (i >= len) break;

            int nameStart = i;
            while (i < len && !char.IsWhiteSpace(text[i]) && text[i] != '{' && text[i] != '}')
                i++;
            if (i == nameStart) { i++; continue; }
            string blockName = text[nameStart..i].Trim('"');

            SkipTextColoWsAndComments(text, ref i);
            if (i >= len || text[i] != '{')
                continue;
            i++;

            uint bestColor = 0;
            bool foundColor = false;
            bool inConsoleSection = false;
            int depth = 1;
            while (i < len && depth > 0)
            {
                SkipTextColoWsAndComments(text, ref i);
                if (i >= len) break;
                if (text[i] == '{') { depth++; i++; continue; }
                if (text[i] == '}') { depth--; i++; continue; }

                int tokStart = i;
                while (i < len && !char.IsWhiteSpace(text[i]) && text[i] != '{' && text[i] != '}')
                    i++;
                string tok = text[tokStart..i];
                if (tok.Equals("console:", StringComparison.OrdinalIgnoreCase))
                {
                    inConsoleSection = true;
                    continue;
                }
                if (!inConsoleSection && tok.Length == 7 && tok[0] == '#' &&
                    uint.TryParse(tok.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint rgb))
                {
                    uint argb = 0xFF000000u | rgb;
                    if (!foundColor || ComputeLuminance(argb) > ComputeLuminance(bestColor))
                    {
                        bestColor = argb;
                        foundColor = true;
                    }
                }
            }

            if (foundColor && !string.IsNullOrEmpty(blockName))
            {
                if (m_customFontColorIndices.TryGetValue(blockName, out int existingIdx))
                {
                    m_customFontColorValues[existingIdx - CustomFontColorIndexBase] = bestColor;
                }
                else
                {
                    int newIdx = CustomFontColorIndexBase + m_customFontColorValues.Count;
                    m_customFontColorValues.Add(bestColor);
                    m_customFontColorIndices[blockName] = newIdx;
                }
            }
        }
    }

    private static int ComputeLuminance(uint argb)
    {
        int r = (int)((argb >> 16) & 0xFF);
        int g = (int)((argb >> 8) & 0xFF);
        int b = (int)(argb & 0xFF);
        return r * 299 + g * 587 + b * 114;
    }

    private static void SkipTextColoWsAndComments(string text, ref int i)
    {
        int len = text.Length;
        while (i < len)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            if (text[i] == '/' && i + 1 < len && text[i + 1] == '/')
            {
                while (i < len && text[i] != '\n') i++;
                continue;
            }
            if (text[i] == '/' && i + 1 < len && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(text[i] == '*' && text[i + 1] == '/')) i++;
                if (i + 1 < len) i += 2;
                continue;
            }
            break;
        }
    }

    public ZScriptObject? GetDefaultObjectForType(ZScriptClass? cls, string? typeName = null)
    {
        if (cls != null)
        {
            var defObj = Vm.GetDefaultObject(cls);
            if (defObj.NativeHost == null)
                defObj.NativeHost = World.EntityManager.DefinitionComposer.GetByName(cls.Name);
            return defObj;
        }

        if (string.IsNullOrEmpty(typeName))
            return null;

        if (Program.FindClass(typeName) is { } foundCls)
            return GetDefaultObjectForType(foundCls);

        if (m_entityDefDefaultObjects.TryGetValue(typeName, out var cached))
            return cached;

        var entityDef = World.EntityManager.DefinitionComposer.GetByName(typeName);
        if (entityDef == null || m_actorClass == null)
            return null;

        var hostCls = ResolveDynamicActorClass(entityDef.Name, null)
            ?? (entityDef.IsType("Weapon") ? (m_weaponClass ?? m_actorClass)
                : entityDef.IsType("Ammo") ? (m_ammoClass ?? m_inventoryClass ?? m_actorClass)
                : entityDef.IsType("Powerup") ? (m_powerupClass ?? m_inventoryClass ?? m_actorClass)
                : entityDef.IsType("Inventory") ? (m_inventoryClass ?? m_actorClass)
                : entityDef.IsType("PlayerPawn") ? (m_playerPawnClass ?? m_actorClass)
                : m_actorClass);
        var proto = hostCls.CreateInstance(0, entityDef);
        proto.IsDefaultObject = true;
        m_entityDefDefaultObjects[typeName] = proto;
        return proto;
    }

    private ZScriptValue? TryResolveDefaultNativeField(ZScriptObject defaultObj, string fieldName)
    {
        EntityDefinition? def = defaultObj.NativeHost as EntityDefinition
            ?? World.EntityManager.DefinitionComposer.GetByName(defaultObj.Class.Name);
        if (def == null)
            return null;

        // Normalize case for fast lookup
        switch (fieldName.ToLowerInvariant())
        {
            case "health": return ZScriptValue.FromInt(def.Properties.Health);
            case "radius": return ZScriptValue.FromFloat(def.Properties.Radius);
            case "height": return ZScriptValue.FromFloat(def.Properties.Height);
            case "mass": return ZScriptValue.FromInt((int)def.Properties.Mass);
            case "speed": return ZScriptValue.FromFloat(def.Properties.MonsterMovementSpeed > 0 ? def.Properties.MonsterMovementSpeed : def.Properties.MissileMovementSpeed);
            case "gravity": return ZScriptValue.FromFloat(def.Properties.Gravity);
            case "alpha": return ZScriptValue.FromFloat(def.Properties.Alpha);
            case "scale": return ZScriptValue.FromRef(new ZScriptVec2(def.Properties.ScaleX ?? def.Properties.Scale, def.Properties.ScaleY ?? def.Properties.Scale));
            case "painchance": return ZScriptValue.FromInt(def.Properties.PainChance);
            case "reactiontime": return ZScriptValue.FromInt(def.Properties.ReactionTime);
            case "maxtargetrange": return ZScriptValue.FromInt(def.Properties.MaxTargetRange);
            case "meleerange": return ZScriptValue.FromFloat(def.Properties.MeleeRange);
            case "damage": return ZScriptValue.FromInt(def.Properties.Damage.Value);
            case "amount": return ZScriptValue.FromInt(Math.Max(1, def.Properties.Inventory.Amount));
            case "maxamount": return ZScriptValue.FromInt(Math.Max(1, def.Properties.Inventory.MaxAmount));
            case "backpackamount": return ZScriptValue.FromInt(def.Properties.Ammo.BackpackAmount);
            case "backpackmaxamount": return ZScriptValue.FromInt(def.Properties.Ammo.BackpackMaxAmount);
            case "viewheight": return ZScriptValue.FromFloat(def.Properties.Player.ViewHeight > 0 ? def.Properties.Player.ViewHeight : 41.0);
            case "jumpz": return ZScriptValue.FromFloat(def.Properties.Player.JumpZ);
            case "attackzoffset": return ZScriptValue.FromFloat(def.Properties.Player.AttackZOffset);
            case "bsolid": return ZScriptValue.FromBool(def.Flags.Solid());
            case "bspecial": return ZScriptValue.FromBool(def.Flags.Special());
            case "bshootable": return ZScriptValue.FromBool(def.Flags.Shootable());
            case "bnogravity": return ZScriptValue.FromBool(def.Flags.NoGravity());
            case "bfloat": return ZScriptValue.FromBool(def.Flags.Float());
            case "bmissile": return ZScriptValue.FromBool(def.Flags.Missile());
            case "bcountkill": return ZScriptValue.FromBool(def.Flags.CountKill());
            case "bcountitem": return ZScriptValue.FromBool(def.Flags.CountItem());
            case "bismonster": return ZScriptValue.FromBool(def.Flags.IsMonster());
            case "bfriendly": return ZScriptValue.FromBool(def.Flags.Friendly());
            case "bboss": return ZScriptValue.FromBool(def.Flags.Boss());
            case "binvulnerable": return ZScriptValue.FromBool(def.Flags.Invulnerable());
            case "bnoclip": return ZScriptValue.FromBool(def.Flags.NoClip());
            case "bnoblood": return ZScriptValue.FromBool(def.Flags.NoBlood());
            case "bcorpse": return ZScriptValue.FromBool(def.Flags.Corpse());
            case "bdontcorpse": return ZScriptValue.FromBool(def.DontCorpse);
            case "bnoexplodefloor": return ZScriptValue.FromBool(def.NoExplodeFloor);
            case "bceilinghugger": return ZScriptValue.FromBool(def.CeilingHugger);
            case "bfloorhugger": return ZScriptValue.FromBool(def.FloorHugger);
            case "bbounceonceilings": return ZScriptValue.FromBool(def.BounceOnCeilings);
            case "bdormant": return ZScriptValue.FromBool(def.Flags.Dormant());
            case "bbright": return ZScriptValue.FromBool(def.Flags.Bright());
            case "bpickup": return ZScriptValue.FromBool(def.Flags.Pickup());
            case "binvisible": return ZScriptValue.FromBool(def.Flags.Invisible());
            case "bambush": return ZScriptValue.FromBool(def.Flags.Ambush());
            default: return null;
        }
    }

    public int ResolveTextureHandle(string name)
    {
        if (string.IsNullOrEmpty(name))
            return 0;

        if (m_resolvedTextureHandleCache.TryGetValue(name, out int cachedHandle))
            return cachedHandle;

        var tm = World.TextureManager;
        var tex = tm.GetTexture(name, ResourceNamespace.Graphics);
        if (tex.Index != Constants.NoTextureIndex)
        {
            m_resolvedTextureHandleCache[name] = tex.Index;
            return tex.Index;
        }
        tex = tm.GetTexture(name, ResourceNamespace.Global);
        if (tex.Index != Constants.NoTextureIndex)
        {
            m_resolvedTextureHandleCache[name] = tex.Index;
            return tex.Index;
        }
        tex = tm.GetTexture(name, ResourceNamespace.Sprites);
        if (tex.Index != Constants.NoTextureIndex)
        {
            m_resolvedTextureHandleCache[name] = tex.Index;
            return tex.Index;
        }
        tex = tm.GetTexture(name, ResourceNamespace.Textures);
        if (tex.Index != Constants.NoTextureIndex)
        {
            m_resolvedTextureHandleCache[name] = tex.Index;
            return tex.Index;
        }
        tex = tm.GetTexture(name, ResourceNamespace.Flats);
        if (tex.Index != Constants.NoTextureIndex)
        {
            m_resolvedTextureHandleCache[name] = tex.Index;
            return tex.Index;
        }

        if (m_graphicTextureIds.TryGetValue(name, out int existingId))
        {
            m_resolvedTextureHandleCache[name] = existingId;
            return existingId;
        }

        var retriever = World.ArchiveCollection.ImageRetriever;
        var img = retriever.Get(name, ResourceNamespace.Graphics);
        if (img == null && name.Contains('/'))
            img = retriever.GetByFullPath(name, ResourceNamespace.Graphics)
               ?? retriever.GetByFullPath(name, ResourceNamespace.Global);

        if (img != null)
        {
            int id = GraphicTextureHandleBase + m_graphicTextures.Count;
            m_graphicTextures.Add((name, img.Width, img.Height, img.Offset.X, img.Offset.Y));
            m_graphicTextureIds[name] = id;
            m_resolvedTextureHandleCache[name] = id;
            return id;
        }

        var canvasTextures = World.ArchiveCollection.Definitions.Animdefs.CanvasTextures;
        for (int i = 0; i < canvasTextures.Count; i++)
        {
            if (canvasTextures[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                int id = GraphicTextureHandleBase + m_graphicTextures.Count;
                m_graphicTextures.Add((canvasTextures[i].Name, canvasTextures[i].Width, canvasTextures[i].Height, 0, 0));
                m_graphicTextureIds[name] = id;
                m_resolvedTextureHandleCache[name] = id;
                return id;
            }
        }

        m_resolvedTextureHandleCache[name] = 0;
        return 0;
    }

    public bool TryGetTextureName(int handle, out string name)
    {
        if (handle >= GraphicTextureHandleBase)
        {
            int idx = handle - GraphicTextureHandleBase;
            if ((uint)idx < (uint)m_graphicTextures.Count)
            {
                name = m_graphicTextures[idx].Name;
                return true;
            }
        }
        else if (handle > Constants.NoTextureIndex)
        {
            if (m_textureInfoCache.TryGetValue(handle, out var cached))
            {
                name = cached.Name;
                return true;
            }
            var tex = World.TextureManager.GetTexture(handle);
            if (tex.Index != Constants.NoTextureIndex && !string.IsNullOrEmpty(tex.Name))
            {
                name = tex.Name;
                return true;
            }
        }

        name = string.Empty;
        return false;
    }

    public bool TryGetTextureInfo(int handle, out string name, out int width, out int height) =>
        TryGetTextureInfo(handle, out name, out width, out height, out _, out _);

    public bool TryGetTextureInfo(int handle, out string name, out int width, out int height, out int offsetX, out int offsetY)
    {
        if (handle >= GraphicTextureHandleBase)
        {
            int idx = handle - GraphicTextureHandleBase;
            if ((uint)idx < (uint)m_graphicTextures.Count)
            {
                (name, width, height, offsetX, offsetY) = m_graphicTextures[idx];
                return true;
            }
        }
        else if (handle > Constants.NoTextureIndex)
        {
            if (m_textureInfoCache.TryGetValue(handle, out var cached))
            {
                (name, width, height, offsetX, offsetY) = cached;
                return true;
            }
            var tm = World.TextureManager;
            var tex = tm.GetTexture(handle);
            if (tex.Index != Constants.NoTextureIndex && !string.IsNullOrEmpty(tex.Name))
            {
                tm.EnsureTextureImageLoaded(handle);
                var img = tex.Image ?? World.ArchiveCollection.ImageRetriever.Get(tex.Name, tex.Namespace);
                name = tex.Name;
                width = img?.Width ?? 0;
                height = img?.Height ?? 0;
                offsetX = img?.Offset.X ?? 0;
                offsetY = img?.Offset.Y ?? 0;
                m_textureInfoCache[handle] = (name, width, height, offsetX, offsetY);
                return true;
            }
        }

        name = string.Empty;
        width = 0;
        height = 0;
        offsetX = 0;
        offsetY = 0;
        return false;
    }

    public int ResolveSkyFlatTextureHandle()
    {
        string skyFlatName = World.GameInfo.SkyFlatName;
        if (!string.IsNullOrEmpty(skyFlatName))
        {
            var flatTex = World.TextureManager.GetTexture(skyFlatName, ResourceNamespace.Flats);
            if (flatTex.Index != Constants.NoTextureIndex)
                return flatTex.Index;
            int resolved = ResolveTextureHandle(skyFlatName);
            if (resolved != Constants.NoTextureIndex)
                return resolved;
        }
        return Constants.NoTextureIndex;
    }

    public ZScriptObject GetSkyFlatTextureId()
    {
        if (m_skyFlatTextureId != null && !m_skyFlatTextureId.IsDestroyed)
            return m_skyFlatTextureId;
        m_skyFlatTextureId = CreateTextureId(ResolveSkyFlatTextureHandle());
        return m_skyFlatTextureId;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ZScriptObject ResolveTextureIdFast(string name)
    {
        if (m_lastTexLookupObj != null && !m_lastTexLookupObj.IsDestroyed &&
            m_lastTexLookupName != null &&
            (ReferenceEquals(name, m_lastTexLookupName) || string.Equals(name, m_lastTexLookupName, StringComparison.Ordinal)))
        {
            return m_lastTexLookupObj;
        }
        int idx = ResolveTextureHandle(name);
        var obj = CreateTextureId(idx);
        m_lastTexLookupName = name;
        m_lastTexLookupObj = obj;
        return obj;
    }

    public ZScriptObject CreateTextureId(int texIndex)
    {
        if (m_textureIdCache.TryGetValue(texIndex, out var cached) && !cached.IsDestroyed)
            return cached;
        if (m_textureIdClass == null)
            throw new InvalidOperationException("TextureId class not registered");
        var obj = m_textureIdClass.CreateInstance(0, texIndex);
        if (m_textureIdClass.FindField("TexIndex") is { } f)
            obj.SetScriptField(f, ZScriptValue.FromInt(texIndex));
        m_textureIdCache[texIndex] = obj;
        return obj;
    }

    // Cached FSpawnParticleParams slot indices for zero-overhead Level.SpawnParticle fast path
    private ZScriptClass? m_particleParamsClass;
    private int m_ppColor1Slot = -1, m_ppTextureSlot = -1, m_ppStyleSlot = -1, m_ppFlagsSlot = -1, m_ppLifetimeSlot = -1;
    private int m_ppSizeSlot = -1, m_ppSizeStepSlot = -1, m_ppStartAlphaSlot = -1, m_ppFadeStepSlot = -1;
    private int m_ppStartRollSlot = -1, m_ppRollVelSlot = -1, m_ppRollAccSlot = -1;
    private int m_ppPosSlot = -1, m_ppVelSlot = -1, m_ppAccelSlot = -1;
    private ZScriptRegKind m_ppColor1Kind;
    private readonly Dictionary<string, uint> m_parsedColorCache = new(StringComparer.OrdinalIgnoreCase);

    private void InitParticleParamsSlots(ZScriptClass cls)
    {
        m_particleParamsClass = cls;
        var fColor = cls.FindField("color1");
        if (fColor != null) { m_ppColor1Slot = fColor.SlotIndex; m_ppColor1Kind = fColor.Type.RegKind; }
        m_ppTextureSlot = cls.FindField("texture")?.SlotIndex ?? -1;
        m_ppStyleSlot = cls.FindField("style")?.SlotIndex ?? -1;
        m_ppFlagsSlot = cls.FindField("flags")?.SlotIndex ?? -1;
        m_ppLifetimeSlot = cls.FindField("lifetime")?.SlotIndex ?? -1;
        m_ppSizeSlot = cls.FindField("size")?.SlotIndex ?? -1;
        m_ppSizeStepSlot = cls.FindField("sizestep")?.SlotIndex ?? -1;
        m_ppStartAlphaSlot = cls.FindField("startalpha")?.SlotIndex ?? -1;
        m_ppFadeStepSlot = cls.FindField("fadestep")?.SlotIndex ?? -1;
        m_ppStartRollSlot = cls.FindField("startroll")?.SlotIndex ?? -1;
        m_ppRollVelSlot = cls.FindField("rollvel")?.SlotIndex ?? -1;
        m_ppRollAccSlot = cls.FindField("rollacc")?.SlotIndex ?? -1;
        m_ppPosSlot = cls.FindField("pos")?.SlotIndex ?? -1;
        m_ppVelSlot = cls.FindField("vel")?.SlotIndex ?? -1;
        m_ppAccelSlot = cls.FindField("accel")?.SlotIndex ?? -1;
    }

    public void FastSpawnParticle(ZScriptObject p)
    {
        if (!ReferenceEquals(p.Class, m_particleParamsClass))
            InitParticleParamsSlots(p.Class);

        var ints = p.IntFields;
        var floats = p.FloatFields;
        var refs = p.RefFields;

        string? texName = null;
        if ((uint)m_ppTextureSlot < (uint)refs.Length && refs[m_ppTextureSlot] is ZScriptObject texObj)
        {
            int texIdx = texObj.NativeHost is int ti ? ti : (texObj.IntFields.Length > 0 ? (int)texObj.IntFields[0] : 0);
            if (texIdx > 0 && TryGetTextureName(texIdx, out string resolvedName) && !string.IsNullOrEmpty(resolvedName))
                texName = resolvedName;
        }

        uint argb = 0xFFFFFFFFu;
        if (m_ppColor1Slot >= 0)
        {
            if (m_ppColor1Kind == ZScriptRegKind.String && (uint)m_ppColor1Slot < (uint)p.StringFields.Length)
            {
                string colStr = p.StringFields[m_ppColor1Slot];
                if (!string.IsNullOrEmpty(colStr))
                {
                    if (!m_parsedColorCache.TryGetValue(colStr, out argb))
                    {
                        argb = ZScriptColor.Parse(colStr);
                        if (m_parsedColorCache.Count < 256)
                            m_parsedColorCache[colStr] = argb;
                    }
                }
            }
            else if ((uint)m_ppColor1Slot < (uint)ints.Length)
            {
                argb = unchecked((uint)ints[m_ppColor1Slot]);
            }
        }
        if (argb == 0) argb = 0xFFFFFFFFu;
        Vec3F color = argb == 0xFFFFFFFFu
            ? Vec3F.One
            : new Vec3F(((argb >> 16) & 0xFF) * (1f / 255f), ((argb >> 8) & 0xFF) * (1f / 255f), (argb & 0xFF) * (1f / 255f));

        int styleRaw = (uint)m_ppStyleSlot < (uint)ints.Length ? (int)ints[m_ppStyleSlot] : 0;
        var renderStyle = (uint)styleRaw < (uint)Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Count &&
                          styleRaw != (int)Resources.Definitions.Decorate.Properties.Enums.RenderStyle.None
            ? (Resources.Definitions.Decorate.Properties.Enums.RenderStyle)styleRaw
            : Resources.Definitions.Decorate.Properties.Enums.RenderStyle.Translucent;

        int flags = (uint)m_ppFlagsSlot < (uint)ints.Length ? (int)ints[m_ppFlagsSlot] : 0;
        int lifetime = (uint)m_ppLifetimeSlot < (uint)ints.Length ? (int)ints[m_ppLifetimeSlot] : 0;
        if (lifetime <= 0) lifetime = 35;

        float size = (uint)m_ppSizeSlot < (uint)floats.Length ? (float)floats[m_ppSizeSlot] : 1.0f;
        if (size <= 0f) size = 1.0f;
        float sizeStep = (uint)m_ppSizeStepSlot < (uint)floats.Length ? (float)floats[m_ppSizeStepSlot] : 0f;
        float startAlpha = (uint)m_ppStartAlphaSlot < (uint)floats.Length ? (float)floats[m_ppStartAlphaSlot] : 0f;
        if (startAlpha <= 0f) startAlpha = 1.0f;
        float fadeStep = (uint)m_ppFadeStepSlot < (uint)floats.Length ? (float)floats[m_ppFadeStepSlot] : 0f;
        if (fadeStep < 0f) fadeStep = startAlpha / Math.Max(1, lifetime);
        float startRoll = (uint)m_ppStartRollSlot < (uint)floats.Length ? (float)(floats[m_ppStartRollSlot] * ZScriptMath.DegToRad) : 0f;
        float rollVel = (uint)m_ppRollVelSlot < (uint)floats.Length ? (float)(floats[m_ppRollVelSlot] * ZScriptMath.DegToRad) : 0f;
        float rollAcc = (uint)m_ppRollAccSlot < (uint)floats.Length ? (float)(floats[m_ppRollAccSlot] * ZScriptMath.DegToRad) : 0f;

        var posV = ((uint)m_ppPosSlot < (uint)refs.Length ? refs[m_ppPosSlot] as ZScriptVec3 : null) ?? ZScriptVec3.SharedZero;
        var velV = ((uint)m_ppVelSlot < (uint)refs.Length ? refs[m_ppVelSlot] as ZScriptVec3 : null) ?? ZScriptVec3.SharedZero;
        var accV = ((uint)m_ppAccelSlot < (uint)refs.Length ? refs[m_ppAccelSlot] as ZScriptVec3 : null) ?? ZScriptVec3.SharedZero;

        World.Particles.Spawn(
            new Vec3F((float)posV.X, (float)posV.Y, (float)posV.Z),
            new Vec3F((float)velV.X, (float)velV.Y, (float)velV.Z),
            new Vec3F((float)accV.X, (float)accV.Y, (float)accV.Z),
            color, size, sizeStep, startAlpha, fadeStep, lifetime,
            fullbright: (flags & 1) != 0, noTimeFreeze: (flags & 32) != 0,
            textureName: texName, renderStyle: renderStyle,
            startRollRadians: startRoll, rollVelRadians: rollVel, rollAccelRadians: rollAcc);
    }

    public ZScriptObject? CreateFont(string fontName) => m_fontClass?.CreateInstance(0, fontName);

    private Player ResolveLivePlayer(Player player)
    {
        // Always resolve PlayerInfo/PSprite/UserCmd to the live real player for this player number —
        // voodoo dolls share players[n] whose .mo is the real player, never the voodoo doll itself.
        if (World.EntityManager.GetRealPlayer(player.PlayerNumber) is { } live &&
            !live.IsDisposed)
        {
            return live;
        }
        return player;
    }

    public ZScriptObject? WrapPSprite(Player player, int layer = 1)
    {
        if (m_pspriteClass == null) return null;
        Player target = ResolveLivePlayer(player);
        var key = (target.PlayerNumber, layer);
        if (!m_pspriteWrappers.TryGetValue(key, out var obj))
        {
            obj = m_pspriteClass.CreateInstance(0, new ZScriptPSpriteHost(target, layer));
            m_pspriteWrappers[key] = obj;
        }
        else if (obj.NativeHost is ZScriptPSpriteHost host && !ReferenceEquals(host.Player, target))
        {
            host.Player = target;
        }
        return obj;
    }

    public ZScriptObject? WrapUserCmd(Player player)
    {
        if (m_userCmdClass == null) return null;
        Player target = ResolveLivePlayer(player);
        if (!m_userCmdWrappers.TryGetValue(target.PlayerNumber, out var obj))
        {
            obj = m_userCmdClass.CreateInstance(0, target);
            m_userCmdWrappers[target.PlayerNumber] = obj;
        }
        else if (!ReferenceEquals(obj.NativeHost, target))
        {
            obj.NativeHost = target;
        }
        return obj;
    }

    public bool IsDeserializing { get; set; }

    public ZScriptObject? WrapWeapon(Weapon weapon)
    {
        if (weapon.ScriptInstance != null && (!weapon.ScriptInstance.IsDestroyed || weapon.IsDetached))
            return weapon.ScriptInstance;

        var cls = weapon.Definition.ScriptClass ?? Program.FindClass(weapon.Definition.Name) ?? m_weaponClass;
        if (cls == null)
            return null;

        var obj = cls.CreateInstance(Thinkers.AllocateObjectId(), weapon);
        weapon.ScriptInstance = obj;
        if (!IsDeserializing)
        {
            if (cls.HasCustomBeginPlay && cls.FindMethod("BeginPlay") is { } bp)
                SafeInvoke(bp, obj);
            if (cls.HasCustomPostBeginPlay && cls.FindMethod("PostBeginPlay") is { } pbp)
                SafeInvoke(pbp, obj);
        }
        return obj;
    }

    public ZScriptObject? GetOrCreateMenuDescriptor(string name)
    {
        if (m_optionMenuDescClass == null)
            return null;
        if (m_menuDescriptors.TryGetValue(name, out var desc))
            return desc;

        desc = m_optionMenuDescClass.CreateInstance(0, name);
        if (m_optionMenuDescClass.FindField("mItems") is { } itemsField &&
            desc.GetScriptField(itemsField).RefVal is ZScriptArray items &&
            m_optionMenuItemCmdClass != null)
        {
            var cmdItem = m_optionMenuItemCmdClass.CreateInstance(0, this);
            items.Push(ZScriptValue.FromRef(cmdItem));
        }
        m_menuDescriptors[name] = desc;
        return desc;
    }

    public ZScriptObject? SetActiveMenu(string name)
    {
        var cls = Program.FindClass(name) ?? m_menuClass;
        m_currentMenu = cls?.CreateInstance(0, name);
        return m_currentMenu;
    }

    public ZScriptObject? GetCurrentMenu() => m_currentMenu ??= m_menuClass?.CreateInstance(0, string.Empty);
    public void CloseCurrentMenu() => m_currentMenu = null;

    public void ExecuteConsoleCommand(string rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
            return;

        foreach (string segment in rawCommand.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            ExecuteSingleConsoleCommand(segment);
    }

    private void ExecuteSingleConsoleCommand(string cmd)
    {
        string[] parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return;

        string verb = parts[0];
        if (verb.Equals("Freeze", StringComparison.OrdinalIgnoreCase))
        {
            GlobalFreeze = !GlobalFreeze;
            return;
        }
        if (verb.Equals("PlaySound", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            if (World.Player != null)
                World.SoundManager.CreateSoundOn(World.Player, parts[1], new(World.Player));
            return;
        }
        if (verb.Equals("Take", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            int amt = parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 1;
            if (World.Player != null)
                TakeScriptInventory(World.Player, parts[1], amt);
            return;
        }
        if (verb.Equals("Give", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            int amt = parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 1;
            if (World.Player != null)
                GiveScriptInventory(World.Player, parts[1], amt);
            return;
        }
        if (verb.Equals("netevent", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            Events.OnNetworkEvent(World.Player?.PlayerNumber ?? 0, parts[1], isManual: true);
            return;
        }
        if (verb.Equals("event", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            Events.OnConsoleProcess(World.Player?.PlayerNumber ?? 0, parts[1], isManual: true);
            return;
        }
        if (verb.Equals("i_timescale", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            SetOrCreateCVar("i_timescale", CVarInfoType.Float, parts[1]);
            ExternalConsoleCommandHandler?.Invoke(cmd);
            return;
        }
        if (verb.Equals("sv_infiniteammo", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            SetOrCreateCVar("sv_infiniteammo", CVarInfoType.Int, parts[1]);
            ExternalConsoleCommandHandler?.Invoke(cmd);
            return;
        }
        if (parts.Length == 2 && TryGetCVar(verb, out var existingCvar))
        {
            existingCvar.SetString(parts[1]);
            return;
        }
        if (parts.Length == 2 && (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
            bool.TryParse(parts[1], out _)))
        {
            SetOrCreateCVar(verb, CVarInfoType.Float, parts[1]);
        }

        ExternalConsoleCommandHandler?.Invoke(cmd);
    }

    // =========================================================================
    // Unified Entity Inventory Bridge (Player & Monster ZScript Inventory)
    // =========================================================================

    public ZScriptObject? GiveScriptInventoryType(Entity target, string itemName)
    {
        if (string.IsNullOrEmpty(itemName) || target.IsDisposed)
            return null;

        if (!GiveScriptInventory(target, itemName, 1))
            return FindScriptInventory(target, itemName);

        return FindScriptInventory(target, itemName);
    }

    public bool GiveScriptInventory(Entity target, string itemName, int amount = 1, bool includeNativePlayerInventory = true,
        EntityFlags? pickupFlags = null, bool pickupFlash = false, bool skipScriptTryPickup = false)
    {
        if (string.IsNullOrEmpty(itemName) || amount <= 0 || target.IsDisposed)
            return false;

        var def = World.EntityManager.DefinitionComposer.ResolveInventoryDefinition(itemName);
        var scriptCls = def?.ScriptClass ?? Program.FindClass(itemName);

        // GZDoom CustomInventory::TryPickup semantics:
        // 1. If a Pickup state exists, run it immediately on the recipient. If it fails, abort pickup.
        // 2. If the CustomInventory ALSO has a Use state (e.g. Tilt++ `Z_TiltMe` with `Use: TNT1 A 0; Fail;`),
        //    fall through to attach it to inventory (and auto-activate Use when +INVENTORY.AUTOACTIVATE is set).
        //    Otherwise (no Use state), it is consumed immediately on pickup (`GoAwayAndDie`).
        int customInvUseStateIdx = -1;
        if (scriptCls != null && !scriptCls.IsNative && scriptCls.IsCustomInventory && def != null)
        {
            bool hasUseState = def.States.Labels.TryGetValue("Use", out customInvUseStateIdx);
            if (def.States.Labels.TryGetValue("Pickup", out int pickupIdx))
            {
                var itemObj = scriptCls.CreateInstance(Thinkers.AllocateObjectId(), target);
                bool pickupOk = ExecuteStateChain(target, pickupIdx, itemObj, def);
                if (!pickupOk)
                    return false;
                if (!hasUseState)
                    return true;
            }
            else if (!hasUseState && !scriptCls.HasCustomUse && !scriptCls.HasCustomTick && !scriptCls.HasCustomDoEffect)
            {
                return true;
            }
        }
        else if (def != null && def.IsType("CustomInventory"))
        {
            return World.ExecuteCustomInventoryPickup(target, def);
        }

        // Weapons on Player
        if (target is Player player && def != null && def.IsType(EntityDefinitionType.Weapon))
        {
            bool droppedCurrentWeapon = false;
            if (includeNativePlayerInventory && scriptCls != null)
            {
                var tempHost = new ZScriptAttachedInventory(target, amount, ResolveInventoryMaxAmount(scriptCls, def));
                var tempItem = scriptCls.CreateInstance(0, tempHost);
                bool handled = TryHandlePickupInternal(player, tempItem, floorEntity: null, attachedItem: tempHost, out bool pickupGood, out droppedCurrentWeapon);
                tempItem.IsDestroyed = true;
                if (handled)
                    return pickupGood;
            }
            bool gave = false;
            if (includeNativePlayerInventory)
            {
                gave = player.GiveWeapon(def, pickupFlags, giveDefaultAmmo: true, autoSwitch: false, amount: amount);
                if (!gave)
                    gave = player.GiveWeaponAmmo(def, pickupFlags, autoSwitchWeapon: false);
            }
            var w = player.Inventory.Weapons.GetWeapon(def.Name);
            if (w != null)
            {
                var wObj = WrapWeapon(w);
                if (wObj != null)
                    AttachInventoryObjectToEntity(target, wObj);
                if (gave && droppedCurrentWeapon && !def.Flags.WeaponNoAutoSwitch() &&
                    !ReferenceEquals(player.PendingWeapon, w) && !ReferenceEquals(player.Weapon, w))
                {
                    player.ChangeWeapon(w, allowInstantInterrupt: false);
                }
            }
            return gave || (!includeNativePlayerInventory && w != null);
        }

        // Standard Helion player inventory (Ammo, Health, Armor, Powerups, DECORATE tokens)
        bool isNativePlayerHealth = target is Player && def != null &&
            def.IsType(Helion.World.Entities.Inventories.Inventory.HealthClassName);
        bool isNativePlayerArmor = target is Player && def != null &&
            (def.IsType(Helion.World.Entities.Inventories.Inventory.BasicArmorPickupClassName) ||
             def.IsType(Helion.World.Entities.Inventories.Inventory.BasicArmorBonusClassName));
        bool isNativePlayerPowerup = target is Player && def != null &&
            Helion.World.Entities.Inventories.Inventory.IsPowerup(def);
        bool hasAutoActivateFlag =
            (def != null && (def.ZDoomFlags & ZDoomEntityFlags.InventoryAutoActivate) != 0) ||
            (scriptCls != null && scriptCls.TryFindDefaultFieldValue("bAUTOACTIVATE", out var aaDefault) && aaDefault.AsBool());
        bool isAutoActivateCustomUse = scriptCls != null && scriptCls.IsInventory && !scriptCls.IsNative &&
            !scriptCls.IsDescendantOf("Weapon") && !isNativePlayerHealth && !isNativePlayerArmor && !isNativePlayerPowerup &&
            (scriptCls.HasCustomUse || customInvUseStateIdx >= 0) && hasAutoActivateFlag;

        // Instant-consume player Health and BasicArmorPickup/BasicArmorBonus pickups are owned
        // authoritatively by Player.Health / Player.Armor — never attach shadow ZScriptAttachedInventory
        // entries for them (doing so wrongly accepts pickups when at/above cap, producing negative
        // messages like "Stimpack (+-189 HP)", and breaks subsequent pickups with MaxAmount=1).
        if (isNativePlayerHealth || isNativePlayerArmor)
        {
            if (!includeNativePlayerInventory || target is not Player hpApPlr || def == null)
                return false;

            if (!skipScriptTryPickup && scriptCls is { HasCustomTryPickup: true } &&
                scriptCls.FindMethod("TryPickup") is { } nativeTryPickup)
            {
                var tempObj = scriptCls.CreateInstance(0, new ZScriptAttachedInventory(target, 1, ResolveInventoryMaxAmount(scriptCls, def)));
                bool accepted = SafeInvokeReturn(nativeTryPickup, tempObj, ZScriptValue.FromRef(GetOrWrapEntity(target))).AsBool();
                tempObj.IsDestroyed = true;
                if (!accepted)
                    return false;
            }

            bool gaveAny = false;
            int loops = Math.Clamp(amount, 1, 100);
            for (int i = 0; i < loops; i++)
            {
                if (hpApPlr.GiveItem(def, pickupFlags, pickupFlash: pickupFlash))
                    gaveAny = true;
            }
            return gaveAny;
        }

        bool addedNative = false;
        if (includeNativePlayerInventory && target is Player plr && def != null && !isAutoActivateCustomUse)
        {
            if (def.IsType(Helion.World.Entities.Inventories.Inventory.ArmorClassName) ||
                Helion.World.Entities.Inventories.Inventory.IsPowerup(def))
            {
                int loops = Math.Clamp(amount, 1, 100);
                for (int i = 0; i < loops; i++)
                {
                    if (plr.GiveItem(def, pickupFlags, pickupFlash: pickupFlash))
                        addedNative = true;
                }
            }
            else
            {
                addedNative = plr.GiveItem(def, pickupFlags, pickupFlash: pickupFlash, amount: amount, allowWhenDead: true);
            }
        }

        // Scripted Inventory subclass (IStagger, ObjectMover, Z_SwayMe, kill_doppelganger, PB_Invul, PB_RadSuit, etc.).
        // Built-in native inventory/ammo/powerup/pickup stubs (Clip, Shell, RocketAmmo, Cell, HealthBonus, PowerupGiver, Powerup, etc.)
        // are owned authoritatively by Player.Inventory / ActorInventory — never create stale shadow
        // ZScriptAttachedInventory duplicates for them (unless an Ammo subclass overrides AttachToOwner,
        // e.g. PB_LeechPickup, PB_GrenadeAmmo, PB_QuickLauncherAmmo).
        bool isPlayerAmmo = target is Player && def != null &&
            def.IsType(Helion.World.Entities.Inventories.Inventory.AmmoClassName);
        if (isPlayerAmmo && includeNativePlayerInventory && !addedNative)
            return false;
        bool isNativePlayerAmmo = isPlayerAmmo &&
            (scriptCls == null || scriptCls.FindMethod("AttachToOwner") is not { NativeImpl: null });
        if (scriptCls != null && scriptCls.IsInventory && !scriptCls.IsNative && !scriptCls.IsDescendantOf("Weapon") && !isNativePlayerAmmo && !isNativePlayerPowerup)
        {
            int maxAmt = ResolveInventoryMaxAmount(scriptCls, def);
            bool keepDepleted = scriptCls.TryFindDefaultFieldValue("bKEEPDEPLETED", out var kdVal) && kdVal.AsBool();
            var existing = FindScriptInventoryObject(target, scriptCls.Name);

            // Allow existing inventory items with custom HandlePickup to intercept incoming pickup
            var tempHost = new ZScriptAttachedInventory(target, amount, maxAmt, keepDepleted);
            var tempItem = scriptCls.CreateInstance(0, tempHost);
            bool handledByInventory = TryHandlePickupInternal(target, tempItem, floorEntity: null, attachedItem: tempHost, out bool pickupGood, out _);
            tempItem.IsDestroyed = true;
            if (handledByInventory)
                return pickupGood;

            if (existing != null)
            {
                if (isPlayerAmmo)
                    return true;
                if (isAutoActivateCustomUse)
                {
                    bool consumed = scriptCls.FindMethod("Use") is { NativeImpl: null } existingUseMethod
                        ? SafeInvokeReturn(existingUseMethod, existing, ZScriptValue.FromBool(true)).AsBool()
                        : (customInvUseStateIdx >= 0 && ExecuteStateChain(target, customInvUseStateIdx, existing, def));
                    if (consumed)
                        return true;
                }
                if (existing.NativeHost is ZScriptAttachedInventory attached)
                {
                    if (attached.Amount >= attached.MaxAmount && (def == null || !def.Flags.InventoryAlwaysPickup()))
                        return false;
                    attached.Amount = Math.Min(attached.MaxAmount, attached.Amount + amount);
                    WakeTickQuiescenceForInventoryChange(target, existing);
                    return true;
                }
                if (existing.Class.FindField("Amount") is { } amtField && !amtField.IsNative)
                {
                    existing.SetScriptField(amtField, ZScriptValue.FromInt(existing.GetScriptField(amtField).AsInt() + amount));
                    WakeTickQuiescenceForInventoryChange(target, existing);
                }
                return true;
            }

            int clampedAmt = Math.Clamp(amount, 1, maxAmt);
            var host = new ZScriptAttachedInventory(target, clampedAmt, maxAmt, keepDepleted);
            var invObj = scriptCls.CreateInstance(Thinkers.AllocateObjectId(), host);
            // Defer initial quiescence probe by 1 tick so 1-tick transient effect tokens (e.g. beam/flash
            // controllers) execute JIT-compiled from Tick 0 instead of running in the tracing interpreter.
            if (!target.IsPlayer)
                invObj.TickProbeCooldown = 1;

            // Custom TryPickup override can accept or reject pickup
            if (scriptCls.HasCustomTryPickup && scriptCls.FindMethod("TryPickup") is { } tryPickup)
            {
                bool accepted = SafeInvokeReturn(tryPickup, invObj, ZScriptValue.FromRef(GetOrWrapEntity(target))).AsBool();
                if (!accepted)
                {
                    invObj.IsDestroyed = true;
                    return false;
                }
            }

            AttachInventoryObjectToEntity(target, invObj);

            if (scriptCls.HasCustomBeginPlay && scriptCls.FindMethod("BeginPlay") is { } bp)
                SafeInvoke(bp, invObj);
            if (scriptCls.HasCustomPostBeginPlay && scriptCls.FindMethod("PostBeginPlay") is { } pbp)
                SafeInvoke(pbp, invObj);
            if (scriptCls.FindMethod("AttachToOwner") is { } ato && ato.NativeImpl == null)
                SafeInvoke(ato, invObj, ZScriptValue.FromRef(GetOrWrapEntity(target)));

            // ZDoom +INVENTORY.AUTOACTIVATE: immediately invoke Use(pickup: true) on pickup and consume if used.
            // If Use returns false / Fail (e.g. Tilt++ `Z_TiltMe`), the item remains attached in inventory and ticks normally.
            if (isAutoActivateCustomUse && !invObj.IsDestroyed)
            {
                bool consumed = scriptCls.FindMethod("Use") is { NativeImpl: null } useMethod
                    ? SafeInvokeReturn(useMethod, invObj, ZScriptValue.FromBool(true)).AsBool()
                    : (customInvUseStateIdx >= 0 && ExecuteStateChain(target, customInvUseStateIdx, invObj, def));
                if (consumed)
                {
                    if (!invObj.IsDestroyed)
                    {
                        host.Amount--;
                        if (host.Amount <= 0 && !host.KeepDepleted)
                            RemoveScriptInventory(target, invObj);
                    }
                    return true;
                }
                if (def != null && def.Properties.Inventory.MaxAmount <= 0 && !def.Flags.InventoryAlwaysPickup())
                {
                    RemoveScriptInventory(target, invObj);
                    return false;
                }
            }
            return true;
        }

        if (includeNativePlayerInventory && target is not Player)
            return target.GiveActorInventory(def, itemName, amount);

        return addedNative;
    }

    private static int ResolveInventoryMaxAmount(ZScriptClass scriptCls, EntityDefinition? def)
    {
        if (def != null && def.Properties.Inventory.MaxAmount > 0)
            return def.Properties.Inventory.MaxAmount;
        if (scriptCls.TryFindDefaultFieldValue("MaxAmount", out var mv) && mv.AsInt() > 0)
            return mv.AsInt();
        return 1;
    }

    internal int? PickupPreviousHealth { get; private set; }

    public bool PrepareScriptPickup(Entity recipient, Entity item)
    {
        var cls = item.Definition.ScriptClass;
        if (cls == null || !cls.HasCustomTryPickup)
            return true;
        if (cls.FindMethod("TryPickup") is not { } tryPickup)
            return true;
        // Run TryPickup on the real pickup entity before Helion applies the pickup so scripted
        // subclasses (e.g. PB_Ammo, PB_Health, PB_Armor, PB_Armor2, PB_WeaponBase) compute exact
        // pre-pickup gained amounts (`res`), format strings (`p`), or armor-upgrade rejections.
        var itemObj = GetOrWrapEntity(item);
        return SafeInvokeReturn(tryPickup, itemObj, ZScriptValue.FromRef(GetOrWrapEntity(recipient))).AsBool();
    }

    public string? GetScriptPickupMessage(Entity recipient, EntityDefinition pickupDef, Entity? item = null, int? previousHealth = null)
    {
        var cls = pickupDef.ScriptClass;
        if (cls == null || !cls.HasCustomPickupMessage || cls.FindMethod("PickupMessage") is not { } pm)
            return null;
        ZScriptObject itemObj = item != null && item.Definition.ScriptClass == cls
            ? GetOrWrapEntity(item)
            : (FindScriptInventoryObject(recipient, cls.Name) ?? cls.CreateInstance(0, new ZScriptAttachedInventory(recipient, 1, ResolveInventoryMaxAmount(cls, pickupDef))));
        int? prev = PickupPreviousHealth;
        PickupPreviousHealth = previousHealth;
        try
        {
            string msg = SafeInvokeReturn(pm, itemObj).AsString();
            return string.IsNullOrEmpty(msg) ? null : msg;
        }
        finally
        {
            PickupPreviousHealth = prev;
        }
    }

    public bool UseScriptInventory(Entity user, string itemName)
    {
        if (string.IsNullOrEmpty(itemName) || user.IsDisposed)
            return false;
        var item = FindScriptInventoryObject(user, itemName);
        if (item == null || item.IsDestroyed)
            return false;

        if (item.Class.HasCustomUse && item.Class.FindMethod("Use") is { } useMethod)
        {
            bool consumed = SafeInvokeReturn(useMethod, item, ZScriptValue.FromBool(false)).AsBool();
            if (consumed && !item.IsDestroyed)
            {
                if (item.NativeHost is ZScriptAttachedInventory attached)
                {
                    attached.Amount--;
                    if (attached.Amount <= 0 && !attached.KeepDepleted)
                    {
                        RemoveScriptInventory(user, item);
                    }
                    else
                    {
                        if (attached.Amount < 0)
                            attached.Amount = 0;
                        if (user is Player usePlayer && usePlayer.Inventory.CheckInventory(item.Class.Name) > 0)
                            usePlayer.Inventory.Remove(item.Class.Name, 1);
                    }
                }
                else
                {
                    RemoveScriptInventory(user, item);
                }
            }
            return consumed;
        }
        return false;
    }

    private static bool IsTickingInventory(ZScriptClass cls) =>
        cls.HasCustomDoEffect || cls.HasCustomTick;

    private static bool IsDamageInventory(ZScriptClass cls) =>
        cls.HasCustomModifyDamage || cls.HasCustomAbsorbDamage;

    private void AttachInventoryObjectToEntity(Entity target, ZScriptObject invObj)
    {
        target.ScriptInventory ??= [];
        for (int i = 0; i < target.ScriptInventory.Count; i++)
        {
            if (ReferenceEquals(target.ScriptInventory[i], invObj))
                return;
        }
        target.ScriptInventory.Add(invObj);
        target.ScriptInventoryBloom |= invObj.Class.GetAncestorNameBloom();
        WakeTickQuiescenceForInventoryChange(target);
        if (IsTickingInventory(invObj.Class))
        {
            target.TickingScriptInventoryCount++;
            target.WakeForTick();
        }
        if (IsDamageInventory(invObj.Class))
            target.DamageScriptInventoryCount++;
        if (invObj.NativeHost is ZScriptAttachedInventory attached)
            RegisterAttachedInventory(invObj, attached);
    }

    public void RestoreAttachedInventory(Entity target, ZScriptObject invObj)
    {
        target.ScriptInventory ??= [];
        target.ScriptInventory.Add(invObj);
        target.ScriptInventoryBloom |= invObj.Class.GetAncestorNameBloom();
        WakeTickQuiescenceForInventoryChange(target);
        if (IsTickingInventory(invObj.Class))
            target.TickingScriptInventoryCount++;
        if (IsDamageInventory(invObj.Class))
            target.DamageScriptInventoryCount++;
        if (invObj.NativeHost is ZScriptAttachedInventory attached)
            RegisterAttachedInventory(invObj, attached);
    }

    private void RegisterAttachedInventory(ZScriptObject invObj, ZScriptAttachedInventory attached)
    {
        if (attached.BucketIndex >= 0)
            return;

        if (!m_attachedInventoryByClass.TryGetValue(invObj.Class, out var bucket))
        {
            bucket = new ZScriptAttachedInventoryBucket(invObj.Class)
            {
                LastEnvironmentVersion = m_quiescentEnvironmentVersion
            };
            m_attachedInventoryByClass[invObj.Class] = bucket;
        }

        attached.IsQuiescent = false;
        attached.BucketIndex = bucket.Active.Count;
        bucket.Active.Add(invObj);
        m_totalActiveAttachedInventory++;
    }

    private void UnregisterAttachedInventory(ZScriptObject invObj)
    {
        if (invObj.NativeHost is not ZScriptAttachedInventory attached || attached.BucketIndex < 0)
            return;

        if (!m_attachedInventoryByClass.TryGetValue(invObj.Class, out var bucket))
        {
            attached.BucketIndex = -1;
            attached.IsQuiescent = false;
            return;
        }

        var list = attached.IsQuiescent ? bucket.Quiescent : bucket.Active;
        int idx = attached.BucketIndex;
        if ((uint)idx < (uint)list.Count && ReferenceEquals(list[idx], invObj))
        {
            int last = list.Count - 1;
            if (idx != last)
            {
                var moved = list[last];
                list[idx] = moved;
                if (moved.NativeHost is ZScriptAttachedInventory movedAtt)
                    movedAtt.BucketIndex = idx;
            }
            list.RemoveAt(last);
            if (!attached.IsQuiescent)
                m_totalActiveAttachedInventory = Math.Max(0, m_totalActiveAttachedInventory - 1);
        }

        attached.BucketIndex = -1;
        attached.IsQuiescent = false;
    }

    internal void MarkAttachedInventoryQuiescent(ZScriptObject invObj, Entity owner)
    {
        if (invObj.IsDestroyed || invObj.NativeHost is not ZScriptAttachedInventory attached ||
            attached.BucketIndex < 0 || attached.IsQuiescent)
            return;

        if (!m_attachedInventoryByClass.TryGetValue(invObj.Class, out var bucket))
            return;

        int idx = attached.BucketIndex;
        var active = bucket.Active;
        if ((uint)idx >= (uint)active.Count || !ReferenceEquals(active[idx], invObj))
            return;

        int last = active.Count - 1;
        if (idx != last)
        {
            var moved = active[last];
            active[idx] = moved;
            if (moved.NativeHost is ZScriptAttachedInventory movedAtt)
                movedAtt.BucketIndex = idx;
        }
        active.RemoveAt(last);
        m_totalActiveAttachedInventory = Math.Max(0, m_totalActiveAttachedInventory - 1);

        attached.IsQuiescent = true;
        attached.BucketIndex = bucket.Quiescent.Count;
        bucket.Quiescent.Add(invObj);
        owner.HasQuiescentScriptInventory = true;
    }

    public void WakeEntityScriptInventory(Entity entity)
    {
        if (!entity.HasQuiescentScriptInventory)
            return;

        entity.HasQuiescentScriptInventory = false;
        var inv = entity.ScriptInventory;
        if (inv == null)
            return;

        for (int i = 0; i < inv.Count; i++)
        {
            var item = inv[i];
            if (item.IsDestroyed || item.NativeHost is not ZScriptAttachedInventory attached || !attached.IsQuiescent)
                continue;
            WakeAttachedInventoryItem(item, attached);
        }
    }

    private void WakeAttachedInventoryItem(ZScriptObject invObj, ZScriptAttachedInventory attached)
    {
        if (attached.BucketIndex < 0 || !attached.IsQuiescent)
            return;
        if (!m_attachedInventoryByClass.TryGetValue(invObj.Class, out var bucket))
            return;

        int idx = attached.BucketIndex;
        var quiescent = bucket.Quiescent;
        if ((uint)idx >= (uint)quiescent.Count || !ReferenceEquals(quiescent[idx], invObj))
            return;

        int last = quiescent.Count - 1;
        if (idx != last)
        {
            var moved = quiescent[last];
            quiescent[idx] = moved;
            if (moved.NativeHost is ZScriptAttachedInventory movedAtt)
                movedAtt.BucketIndex = idx;
        }
        quiescent.RemoveAt(last);

        attached.IsQuiescent = false;
        attached.BucketIndex = bucket.Active.Count;
        bucket.Active.Add(invObj);
        m_totalActiveAttachedInventory++;
    }

    internal void PreparePureBucketPass(ZScriptAttachedInventoryBucket bucket)
    {
        bool currentFreeze = GlobalFreeze || World.Player?.Inventory.IsPowerupActive(PowerupType.TimeFreezer) == true;
        if (currentFreeze != m_lastObservedGlobalFreeze)
        {
            m_lastObservedGlobalFreeze = currentFreeze;
            m_quiescentEnvironmentVersion++;
        }

        if (bucket.LastEnvironmentVersion == m_quiescentEnvironmentVersion)
            return;

        var quiescent = bucket.Quiescent;
        if (quiescent.Count > 0)
        {
            var active = bucket.Active;
            active.EnsureCapacity(active.Count + quiescent.Count);
            for (int i = 0; i < quiescent.Count; i++)
            {
                var item = quiescent[i];
                if (item.NativeHost is ZScriptAttachedInventory att)
                {
                    att.IsQuiescent = false;
                    att.BucketIndex = active.Count;
                    att.Owner.HasQuiescentScriptInventory = false;
                }
                active.Add(item);
                m_totalActiveAttachedInventory++;
            }
            quiescent.Clear();
        }
        bucket.LastEnvironmentVersion = m_quiescentEnvironmentVersion;
    }

    internal bool TryGetLeafAttachedInventoryBucket(string filter, out ZScriptAttachedInventoryBucket? bucket)
    {
        bucket = null;
        if (string.IsNullOrEmpty(filter))
            return false;

        var cls = Program.FindClass(filter);
        if (cls == null || !cls.IsInventory)
            return false;

        foreach (var kv in m_attachedInventoryByClass)
        {
            if (kv.Key != cls && kv.Key.IsDescendantOf(cls))
                return false;
        }

        m_attachedInventoryByClass.TryGetValue(cls, out bucket);
        return true;
    }

    internal void CollectAttachedInventory(string filter, bool matchAll, List<ZScriptObject> destination)
    {
        foreach (var kv in m_attachedInventoryByClass)
        {
            if (!matchAll && !kv.Key.IsDescendantOf(filter))
                continue;
            var bucket = kv.Value;
            var active = bucket.Active;
            for (int i = 0; i < active.Count; i++)
            {
                var item = active[i];
                if (!item.IsDestroyed && (item.NativeHost is not ZScriptAttachedInventory att || !att.Owner.IsDisposed))
                    destination.Add(item);
            }
            var quiescent = bucket.Quiescent;
            for (int i = 0; i < quiescent.Count; i++)
            {
                var item = quiescent[i];
                if (!item.IsDestroyed && (item.NativeHost is not ZScriptAttachedInventory att || !att.Owner.IsDisposed))
                    destination.Add(item);
            }
        }
    }

    public int GetEntityDefNameId(EntityDefinition def)
    {
        int id = def.Id;
        if ((uint)id < (uint)m_entityDefNameIdCache.Length)
        {
            int cached = m_entityDefNameIdCache[id];
            if (cached != 0)
                return cached;
        }
        else if (id >= 0)
        {
            int newSize = Math.Max(id + 64, m_entityDefNameIdCache.Length * 2);
            Array.Resize(ref m_entityDefNameIdCache, newSize);
        }
        int interned = Program.Names.Intern(def.Name);
        if ((uint)id < (uint)m_entityDefNameIdCache.Length)
            m_entityDefNameIdCache[id] = interned;
        return interned;
    }

    internal ZScriptClass? ResolveDynamicActorClass(string clsName, ZScriptClass? targetBase)
    {
        if (string.IsNullOrEmpty(clsName))
            return null;

        if (Program.FindClass(clsName) is { } knownCls)
            return targetBase == null || knownCls.IsDescendantOf(targetBase) ? knownCls : null;

        if (m_decorateClassProxies.TryGetValue(clsName, out var cached))
            return cached != null && (targetBase == null || cached.IsDescendantOf(targetBase)) ? cached : null;

        var def = World.EntityManager.DefinitionComposer.GetByExactName(clsName)
            ?? World.EntityManager.DefinitionComposer.GetByName(clsName);
        if (def == null)
        {
            m_decorateClassProxies[clsName] = null;
            return null;
        }

        if (targetBase != null && !targetBase.IsEntityDefMatch(def))
            return null;

        if (Program.FindClass(def.Name) is { } defKnownCls)
            return targetBase == null || defKnownCls.IsDescendantOf(targetBase) ? defKnownCls : null;

        if (m_decorateClassProxies.TryGetValue(def.Name, out var defCached))
        {
            m_decorateClassProxies[clsName] = defCached;
            return defCached != null && (targetBase == null || defCached.IsDescendantOf(targetBase)) ? defCached : null;
        }

        var proxy = ZScriptEntityBridge.CreateDecorateClassProxy(def, Program);
        m_decorateClassProxies[def.Name] = proxy;
        if (!clsName.Equals(def.Name, StringComparison.OrdinalIgnoreCase))
            m_decorateClassProxies[clsName] = proxy;
        return targetBase == null || proxy.IsDescendantOf(targetBase) ? proxy : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetSpriteIndexByNameId(int nameId)
    {
        int idx = nameId - ZScriptNameTable.NameIdBase;
        if ((uint)idx < (uint)m_spriteIndexByNameId.Length)
        {
            int cached = m_spriteIndexByNameId[idx];
            if (cached != 0)
                return cached > 0 ? cached - 1 : -1;
        }
        return GetSpriteIndexByNameIdSlow(nameId, idx);
    }

    private int GetSpriteIndexByNameIdSlow(int nameId, int idx)
    {
        string name = Program.Names.GetString(nameId);
        int resolved = !string.IsNullOrEmpty(name)
            ? World.ArchiveCollection.EntityFrameTable.GetSpriteIndex(name)
            : -1;
        if (idx >= 0 && idx < 65536)
        {
            if (idx >= m_spriteIndexByNameId.Length)
                Array.Resize(ref m_spriteIndexByNameId, Math.Max(idx + 64, m_spriteIndexByNameId.Length * 2));
            m_spriteIndexByNameId[idx] = resolved >= 0 ? resolved + 1 : -1;
        }
        return resolved;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ZScriptObject? FindCVarWrapperByNameId(int nameId, ZScriptClass? cvarCls, out ZScriptCVar? foundCvar)
    {
        int idx = nameId - ZScriptNameTable.NameIdBase;
        if ((uint)idx < (uint)m_cvarByNameId.Length)
        {
            ref var entry = ref m_cvarByNameId[idx];
            if (entry.State == 1)
            {
                foundCvar = entry.CVar;
                return entry.Wrapper;
            }
            if (entry.State == 2)
            {
                foundCvar = null;
                return null;
            }
        }
        return FindCVarWrapperByNameIdSlow(nameId, idx, cvarCls ?? m_cvarClass, out foundCvar);
    }

    private ZScriptObject? FindCVarWrapperByNameIdSlow(int nameId, int idx, ZScriptClass? cvarCls, out ZScriptCVar? foundCvar)
    {
        string name = Program.Names.GetString(nameId);
        ZScriptObject? wrapper = FindCVarWrapperByName(name, out foundCvar, cvarCls);
        if (idx >= 0 && idx < 65536)
        {
            if (idx >= m_cvarByNameId.Length)
                Array.Resize(ref m_cvarByNameId, Math.Max(idx + 64, m_cvarByNameId.Length * 2));
            m_cvarByNameId[idx] = foundCvar != null
                ? new CVarNameCacheEntry { State = 1, CVar = foundCvar, Wrapper = wrapper }
                : new CVarNameCacheEntry { State = 2 };
        }
        return wrapper;
    }

    internal ZScriptObject? FindCVarWrapperByName(string name, out ZScriptCVar? foundCvar, ZScriptClass? cvarCls = null)
    {
        if (!string.IsNullOrEmpty(name) && TryGetCVar(name, out var cvar))
        {
            foundCvar = cvar;
            var cls = cvarCls ?? m_cvarClass;
            if (cls == null)
                return null;
            if (cvar.CachedWrapper == null || cvar.CachedWrapper.IsDestroyed || !ReferenceEquals(cvar.CachedWrapper.Class, cls))
                cvar.CachedWrapper = cls.CreateInstance(0, cvar);
            return cvar.CachedWrapper;
        }
        foundCvar = null;
        return null;
    }

    public ZScriptObject? FindScriptInventory(Entity target, string itemName, bool subclass = false)
    {
        if (string.IsNullOrEmpty(itemName) || target.IsDisposed)
            return null;

        if (target is Player player)
        {
            var w = player.Inventory.Weapons.GetWeapon(itemName);
            if (w != null)
                return WrapWeapon(w);

            var powerups = player.Inventory.Powerups;
            for (int i = 0; i < powerups.Count; i++)
            {
                if (powerups[i] is PowerupBase pb)
                {
                    var inst = pb.EnsureScriptInstance(invokeInit: false) ?? WrapFallbackPowerup(pb);
                    if (inst != null && !inst.IsDestroyed &&
                        (pb.PowerupDefinition.Name.Equals(itemName, StringComparison.OrdinalIgnoreCase) ||
                         inst.Class.IsDescendantOf(itemName)))
                    {
                        return inst;
                    }
                }
            }
        }

        if (target is Player ammoPlr)
        {
            var ammoDef = World.EntityManager.DefinitionComposer.GetAmmoDefinition(itemName) ??
                          World.EntityManager.DefinitionComposer.GetByName(itemName);
            if (ammoDef != null && ammoDef.IsType(Helion.World.Entities.Inventories.Inventory.AmmoClassName))
            {
                int ammoAmt = ammoPlr.Inventory.CheckInventory(itemName);
                if ((ammoAmt > 0 || PlayerKnowsAmmo(ammoPlr, ammoDef)) && m_inventoryClass != null)
                    return WrapPlayerAmmo(ammoPlr, ammoDef.Name);
            }
        }

        var found = FindScriptInventoryObject(target, itemName);
        if (found != null)
            return found;

        if (target is Player armorPlr && itemName.Equals("BasicArmor", StringComparison.OrdinalIgnoreCase))
        {
            var basicArmorCls = m_basicArmorClass ??= Program.FindClass("BasicArmor");
            if (basicArmorCls != null)
            {
                int curArmor = armorPlr.Armor;
                return GetOrUpdatePlayerInventoryProxy(armorPlr, basicArmorCls, "BasicArmor", curArmor, Math.Max(curArmor, 200));
            }
        }

        if (target is Player plr && m_inventoryClass != null)
        {
            int checkAmt = plr.Inventory.CheckInventory(itemName);
            if (checkAmt > 0)
            {
                int curAmt = Math.Max(1, checkAmt);
                var def = World.EntityManager.DefinitionComposer.GetAmmoDefinition(itemName) ??
                          World.EntityManager.DefinitionComposer.GetByName(itemName);
                int maxAmt = def != null && def.IsType(Helion.World.Entities.Inventories.Inventory.AmmoClassName)
                    ? Math.Max(curAmt, plr.GetAmmoCapacity(def))
                    : Math.Max(curAmt, def?.Properties.Inventory.MaxAmount ?? 1);
                var itemCls = Program.FindClass(def?.Name ?? itemName) is { IsInventory: true } foundCls ? foundCls
                    : (def != null ? ResolveDynamicActorClass(def.Name, m_inventoryClass) : null) ?? m_inventoryClass;
                return GetOrUpdatePlayerInventoryProxy(plr, itemCls, def?.Name ?? itemName, curAmt, maxAmt);
            }
            if (subclass && plr.Inventory.TryGetItemOfClass(itemName, out var subItem))
            {
                var def = subItem.Definition;
                int curAmt = Math.Max(1, subItem.Amount);
                int maxAmt = def.IsType(Helion.World.Entities.Inventories.Inventory.AmmoClassName)
                    ? Math.Max(curAmt, plr.GetAmmoCapacity(def))
                    : Math.Max(curAmt, def.Properties.Inventory.MaxAmount);
                var itemCls = Program.FindClass(def.Name) is { IsInventory: true } foundCls ? foundCls
                    : (ResolveDynamicActorClass(def.Name, m_inventoryClass) ?? m_inventoryClass);
                return GetOrUpdatePlayerInventoryProxy(plr, itemCls, def.Name, curAmt, maxAmt);
            }
        }

        if (target is not Player && m_inventoryClass != null)
        {
            int actorAmt = target.GetActorInventoryCount(itemName);
            if (actorAmt > 0)
                return m_inventoryClass.CreateInstance(0, new ZScriptAttachedInventory(target, actorAmt, Math.Max(actorAmt, 1)));
        }

        return null;
    }

    private ZScriptObject GetOrUpdatePlayerInventoryProxy(Player player, ZScriptClass itemCls, string cacheKey, int amount, int maxAmount)
    {
        if (!m_playerInventoryProxies.TryGetValue(player.Id, out var byName))
        {
            byName = new Dictionary<string, ZScriptObject>(StringComparer.OrdinalIgnoreCase);
            m_playerInventoryProxies[player.Id] = byName;
        }
        if (byName.TryGetValue(cacheKey, out var cached) &&
            !cached.IsDestroyed &&
            ReferenceEquals(cached.Class, itemCls) &&
            cached.NativeHost is ZScriptAttachedInventory cachedHost)
        {
            cachedHost.Owner = player;
            cachedHost.Amount = amount;
            cachedHost.MaxAmount = Math.Max(1, maxAmount);
            return cached;
        }
        var proxy = itemCls.CreateInstance(0, new ZScriptAttachedInventory(player, amount, maxAmount));
        byName[cacheKey] = proxy;
        return proxy;
    }

    private static ZScriptObject? FindScriptInventoryObject(Entity target, string className)
    {
        if (target.ScriptInventory == null)
            return null;
        for (int i = 0; i < target.ScriptInventory.Count; i++)
        {
            var item = target.ScriptInventory[i];
            if (!item.IsDestroyed && item.Class.IsDescendantOf(className))
                return item;
        }
        return null;
    }

    public bool TakeScriptInventory(Entity target, string itemName, int amount = 1, bool includeNativePlayerInventory = true)
    {
        if (string.IsNullOrEmpty(itemName) || amount <= 0 || target.IsDisposed)
            return false;

        bool removed = false;
        List<(string ClassName, int Taken)>? takenSubclasses = null;
        if (target.ScriptInventory != null)
        {
            int remaining = amount;
            for (int i = target.ScriptInventory.Count - 1; i >= 0 && remaining > 0; i--)
            {
                var item = target.ScriptInventory[i];
                if (item.IsDestroyed || !item.Class.IsDescendantOf(itemName))
                    continue;

                if (item.NativeHost is ZScriptAttachedInventory attached)
                {
                    int take = Math.Min(attached.Amount, remaining);
                    attached.Amount -= take;
                    remaining -= take;
                    removed = true;
                    if (includeNativePlayerInventory && target is Player &&
                        !item.Class.Name.Equals(itemName, StringComparison.OrdinalIgnoreCase))
                    {
                        takenSubclasses ??= [];
                        takenSubclasses.Add((item.Class.Name, take));
                    }
                    // Never wipe Player.Inventory to 0 (int.MaxValue) when a ScriptInventory
                    // entry depletes during a finite take; native inventory is decremented
                    // either by the caller (includeNativePlayerInventory == false) or below
                    // by the exact requested amount.
                    if (attached.Amount <= 0 && !attached.KeepDepleted)
                        RemoveScriptInventory(target, item, removeNativePlayerInventory: false);
                }
                else if (item.NativeHost is Weapon wep)
                {
                    if (!includeNativePlayerInventory && !wep.IsDetached && wep.Amount > 0)
                    {
                        // Native inventory already decremented wep.Amount and copies remain owned;
                        // keep the Weapon ScriptInstance alive.
                        remaining -= Math.Min(remaining, 1);
                        removed = true;
                        continue;
                    }
                    int take = Math.Min(Math.Max(1, wep.Amount), remaining);
                    remaining -= take;
                    removed = true;
                    if (includeNativePlayerInventory && target is Player &&
                        !item.Class.Name.Equals(itemName, StringComparison.OrdinalIgnoreCase))
                    {
                        takenSubclasses ??= [];
                        takenSubclasses.Add((item.Class.Name, take));
                    }
                    // Keep the Weapon ScriptInstance alive when taking fewer than all stacked copies
                    // (e.g., throwing 1 of 2 stacked PB_Axe weapons).
                    if (take >= wep.Amount)
                        RemoveScriptInventory(target, item, removeNativePlayerInventory: false);
                }
                else
                {
                    if (includeNativePlayerInventory && target is Player &&
                        !item.Class.Name.Equals(itemName, StringComparison.OrdinalIgnoreCase))
                    {
                        takenSubclasses ??= [];
                        takenSubclasses.Add((item.Class.Name, 1));
                    }
                    RemoveScriptInventory(target, item, removeNativePlayerInventory: false);
                    remaining--;
                    removed = true;
                }
            }
            if (removed)
                WakeTickQuiescenceForInventoryChange(target);
        }

        if (includeNativePlayerInventory)
        {
            if (target is Player player)
            {
                if (player.Inventory.CheckInventory(itemName) > 0)
                {
                    player.Inventory.Remove(itemName, amount);
                    removed = true;
                }
                else if (takenSubclasses != null)
                {
                    for (int i = 0; i < takenSubclasses.Count; i++)
                    {
                        var (clsName, taken) = takenSubclasses[i];
                        if (taken > 0 && player.Inventory.CheckInventory(clsName) > 0)
                        {
                            player.Inventory.Remove(clsName, taken);
                            removed = true;
                        }
                    }
                }
            }
            else if (target.TakeActorInventory(itemName, amount))
            {
                removed = true;
            }
        }
        return removed;
    }

    public void RemoveScriptInventory(Entity target, ZScriptObject item, bool removeNativePlayerInventory = true)
    {
        if (item.IsDestroyed)
            return;

        // Track non-player entities whose transient ScriptInventory referenced a live player
        // (e.g., an active glory-kill mover detaching right before the player dies/respawns)
        // so NotifyPlayerRespawned can clear stale EventHandler pointers to that interaction.
        if (target is not Player && !target.IsDisposed && !target.IsDead() && item.RefFields.Length > 0)
            RecordPlayerInteractionTarget(target, item);

        bool wasRemovedFromList = target.ScriptInventory != null && target.ScriptInventory.Remove(item);
        if (wasRemovedFromList)
        {
            bool wasTickQuiescent = item.IsTickQuiescent;
            item.IsTickQuiescent = false;
            if (item.IsVisualOrientationOnly)
            {
                item.IsVisualOrientationOnly = false;
                if (target.VisualOnlyScriptInventoryCount > 0)
                    target.VisualOnlyScriptInventoryCount--;
            }
            if (!wasTickQuiescent && IsTickingInventory(item.Class) && target.TickingScriptInventoryCount > 0)
                target.TickingScriptInventoryCount--;
            if (IsDamageInventory(item.Class) && target.DamageScriptInventoryCount > 0)
                target.DamageScriptInventoryCount--;
            if (wasTickQuiescent)
                RecomputeHasTickQuiescentInventory(target);
            WakeTickQuiescenceForInventoryChange(target);
        }
        UnregisterAttachedInventory(item);
        if (item.Class.FindMethod("DetachFromOwner") is { } dfo && dfo.NativeImpl == null)
            SafeInvoke(dfo, item);

        if (removeNativePlayerInventory && target is Player player)
        {
            if (item.NativeHost is Weapon w)
                player.Inventory.Weapons.Remove(w.Definition.Name);
            else
                player.Inventory.Remove(item.Class.Name, int.MaxValue);
        }

        item.NextInvChain = null;
        item.IsDestroyed = true;
    }

    public bool TryHandlePickup(Player player, Entity item, out bool pickupGood, out bool droppedCurrentWeapon)
    {
        pickupGood = false;
        droppedCurrentWeapon = false;
        if (player.IsDisposed || item.IsDisposed || m_handlePickupDepth >= 4)
            return false;

        if (!HasAnyHandlePickupInventory(player))
            return false;

        var itemObj = GetOrWrapEntity(item);
        return TryHandlePickupInternal(player, itemObj, floorEntity: item, attachedItem: null, out pickupGood, out droppedCurrentWeapon);
    }

    private static bool HasAnyHandlePickupInventory(Entity target)
    {
        if (target.ScriptInventory != null)
        {
            for (int i = 0; i < target.ScriptInventory.Count; i++)
            {
                var owned = target.ScriptInventory[i];
                if (!owned.IsDestroyed && owned.Class.HasCustomHandlePickup &&
                    (owned.NativeHost is not Weapon ow || !ow.IsDetached))
                    return true;
            }
        }
        if (target is Player player)
        {
            var weapons = player.Inventory.Weapons.GetOwnedWeapons();
            for (int i = 0; i < weapons.Count; i++)
            {
                var w = weapons[i];
                if (!w.IsDetached && w.Definition.ScriptClass is { HasCustomHandlePickup: true })
                    return true;
            }
        }
        return false;
    }

    private bool TryHandlePickupInternal(Entity target, ZScriptObject itemObj, Entity? floorEntity,
        ZScriptAttachedInventory? attachedItem, out bool pickupGood, out bool droppedCurrentWeapon)
    {
        pickupGood = false;
        droppedCurrentWeapon = false;
        if (target.IsDisposed || m_handlePickupDepth >= 4 || !HasAnyHandlePickupInventory(target))
            return false;

        if (floorEntity != null)
            floorEntity.ScriptPickupGood = false;
        if (attachedItem != null)
            attachedItem.PickupGood = false;

        var candidates = new List<ZScriptObject>();
        if (target.ScriptInventory != null)
        {
            for (int i = 0; i < target.ScriptInventory.Count; i++)
            {
                var owned = target.ScriptInventory[i];
                if (!owned.IsDestroyed && owned.Class.HasCustomHandlePickup &&
                    (owned.NativeHost is not Weapon ow || !ow.IsDetached))
                    candidates.Add(owned);
            }
        }
        if (target is Player player)
        {
            var weapons = player.Inventory.Weapons.GetOwnedWeapons();
            for (int i = 0; i < weapons.Count; i++)
            {
                var w = weapons[i];
                if (w.IsDetached || w.Definition.ScriptClass is not { HasCustomHandlePickup: true })
                    continue;
                var wObj = WrapWeapon(w);
                if (wObj != null && !wObj.IsDestroyed && !candidates.Contains(wObj))
                    candidates.Add(wObj);
            }
        }
        if (candidates.Count == 0)
            return false;

        Weapon? currentWeaponBefore = (target as Player)?.Weapon;
        m_handlePickupDepth++;
        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                var owned = candidates[i];
                if (owned.IsDestroyed || (owned.NativeHost is Weapon ow && ow.IsDetached))
                    continue;
                if (owned.Class.FindMethod("HandlePickup") is not { } hpMethod)
                    continue;
                var handled = SafeInvokeReturn(hpMethod, owned, ZScriptValue.FromRef(itemObj));
                if (handled.AsBool())
                {
                    pickupGood = floorEntity != null
                        ? floorEntity.ScriptPickupGood
                        : (attachedItem?.PickupGood ?? false);
                    droppedCurrentWeapon = currentWeaponBefore != null && currentWeaponBefore.IsDetached;
                    return true;
                }
            }
        }
        finally
        {
            m_handlePickupDepth--;
        }

        droppedCurrentWeapon = currentWeaponBefore != null && currentWeaponBefore.IsDetached;
        return false;
    }

    private bool PlayerKnowsAmmo(Player player, EntityDefinition ammoDef)
    {
        string baseName = Helion.World.Entities.Inventories.Inventory.GetBaseInventoryName(ammoDef);
        if (m_playerAmmoProxies.ContainsKey((player.PlayerNumber, ammoDef.Name.ToUpperInvariant())) ||
            m_playerAmmoProxies.ContainsKey((player.PlayerNumber, baseName.ToUpperInvariant())))
        {
            return true;
        }

        var weapons = player.Inventory.Weapons.GetOwnedWeapons();
        for (int i = 0; i < weapons.Count; i++)
        {
            var w = weapons[i];
            if (w.IsDetached)
                continue;
            ref var wp = ref w.Definition.Properties.Weapons;
            if (MatchesAmmoDef(wp.AmmoType, ammoDef.Name, baseName) ||
                MatchesAmmoDef(wp.AmmoType1, ammoDef.Name, baseName) ||
                MatchesAmmoDef(wp.AmmoType2, ammoDef.Name, baseName))
            {
                return true;
            }
            if (w.Definition.ScriptClass is { DefaultFieldValues.Count: > 0 } wCls)
            {
                foreach (var kv in wCls.DefaultFieldValues)
                {
                    if (kv.Value.RefVal is ZScriptClass refCls &&
                        (refCls.Name.Equals(ammoDef.Name, StringComparison.OrdinalIgnoreCase) ||
                         refCls.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool MatchesAmmoDef(string? weaponAmmo, string ammoName, string baseName) =>
        !string.IsNullOrEmpty(weaponAmmo) &&
        (weaponAmmo.Equals(ammoName, StringComparison.OrdinalIgnoreCase) ||
         weaponAmmo.Equals(baseName, StringComparison.OrdinalIgnoreCase));

    public void DetachWeaponScriptInventory(Entity target, ZScriptObject item)
    {
        if (target.ScriptInventory == null || !target.ScriptInventory.Remove(item))
            return;
        bool wasTickQuiescent = item.IsTickQuiescent;
        item.IsTickQuiescent = false;
        if (item.IsVisualOrientationOnly)
        {
            item.IsVisualOrientationOnly = false;
            if (target.VisualOnlyScriptInventoryCount > 0)
                target.VisualOnlyScriptInventoryCount--;
        }
        if (!wasTickQuiescent && IsTickingInventory(item.Class) && target.TickingScriptInventoryCount > 0)
            target.TickingScriptInventoryCount--;
        if (IsDamageInventory(item.Class) && target.DamageScriptInventoryCount > 0)
            target.DamageScriptInventoryCount--;
        if (wasTickQuiescent)
            RecomputeHasTickQuiescentInventory(target);
        WakeTickQuiescenceForInventoryChange(target);
        item.NextInvChain = null;
    }

    public void DetachAllWeaponScriptInventory(Entity target)
    {
        if (target.ScriptInventory == null)
            return;
        for (int i = target.ScriptInventory.Count - 1; i >= 0; i--)
        {
            var item = target.ScriptInventory[i];
            if (item.NativeHost is Weapon)
                DetachWeaponScriptInventory(target, item);
        }
    }

    public ZScriptObject? GetFirstInventoryObject(Entity entity)
    {
        if (entity.IsDisposed)
            return null;

        m_invChainScratch.Clear();
        m_invChainSeen.Clear();

        void TryAdd(ZScriptObject? obj)
        {
            if (obj != null && !obj.IsDestroyed && m_invChainSeen.Add(obj))
                m_invChainScratch.Add(obj);
        }

        if (entity is Player player)
        {
            var powerups = player.Inventory.Powerups;
            for (int i = 0; i < powerups.Count; i++)
            {
                if (powerups[i] is PowerupBase pb)
                    TryAdd(pb.EnsureScriptInstance(invokeInit: false) ?? WrapFallbackPowerup(pb));
                else
                    TryAdd(WrapFallbackPowerup(powerups[i]));
            }

            var ownedWeapons = player.Inventory.Weapons.GetOwnedWeapons();
            for (int i = 0; i < ownedWeapons.Count; i++)
                TryAdd(WrapWeapon(ownedWeapons[i]));

            var nativeItems = player.Inventory.GetInventoryItems();
            for (int i = 0; i < nativeItems.Count; i++)
            {
                var invItem = nativeItems[i];
                if (invItem.Amount <= 0)
                    continue;
                var def = invItem.Definition;
                if (def.IsType(Helion.World.Entities.Inventories.Inventory.PowerupGiverClassName) ||
                    def.IsType(Helion.World.Entities.Inventories.Inventory.PowerupClassName))
                    continue;
                if (FindScriptInventoryObject(player, def.Name) != null)
                    continue;
                TryAdd(WrapPlayerInventoryItem(player, def));
            }
        }

        if (entity.ScriptInventory != null)
        {
            for (int i = 0; i < entity.ScriptInventory.Count; i++)
                TryAdd(entity.ScriptInventory[i]);
        }

        if (m_invChainScratch.Count == 0)
        {
            m_invChainSeen.Clear();
            return null;
        }

        for (int i = 0; i < m_invChainScratch.Count - 1; i++)
            m_invChainScratch[i].NextInvChain = m_invChainScratch[i + 1];
        m_invChainScratch[^1].NextInvChain = null;

        var head = m_invChainScratch[0];
        m_invChainScratch.Clear();
        m_invChainSeen.Clear();
        return head;
    }

    private ZScriptObject? WrapFallbackPowerup(IPowerup powerup)
    {
        if (m_powerupFallbackWrappers.TryGetValue(powerup, out var cached) && !cached.IsDestroyed)
            return cached;

        var cls = powerup.PowerupDefinition.ScriptClass
            ?? Program.FindClass(powerup.PowerupDefinition.Name)
            ?? ResolveDynamicActorClass(powerup.PowerupDefinition.Name, m_powerupClass)
            ?? m_powerupClass;
        if (cls == null)
            return null;

        var obj = cls.CreateInstance(0, powerup);
        m_powerupFallbackWrappers.AddOrUpdate(powerup, obj);
        return obj;
    }

    private ZScriptObject? WrapPlayerInventoryItem(Player player, EntityDefinition def)
    {
        var key = (player.PlayerNumber, def.Id);
        if (m_playerItemProxies.TryGetValue(key, out var cached) &&
            !cached.IsDestroyed &&
            cached.NativeHost is ZScriptPlayerAmmoProxy cachedProxy &&
            ReferenceEquals(cachedProxy.Owner, player))
        {
            return cached;
        }

        var cls = def.ScriptClass
            ?? Program.FindClass(def.Name)
            ?? ResolveDynamicActorClass(def.Name, m_inventoryClass)
            ?? m_inventoryClass;
        if (cls == null)
            return null;

        var obj = cls.CreateInstance(0, new ZScriptPlayerAmmoProxy(player, def, def.Name));
        m_playerItemProxies[key] = obj;
        return obj;
    }

    private void RecordPlayerInteractionTarget(Entity target, ZScriptObject item)
    {
        for (int i = 0; i < item.RefFields.Length; i++)
        {
            if (item.RefFields[i] is ZScriptObject refObj && refObj.NativeHost is Player refPlayer)
            {
                if (!m_playerInteractionTargets.TryGetValue(refPlayer.Id, out var list))
                {
                    list = [];
                    m_playerInteractionTargets[refPlayer.Id] = list;
                }
                else if (list.Count > 16)
                {
                    list.RemoveAll(e => e.IsDisposed || e.IsDead());
                }

                if (!list.Contains(target))
                    list.Add(target);
            }
        }
    }

    public void DetachAllScriptInventory(Entity target)
    {
        if (target.ScriptInventory == null || target.ScriptInventory.Count == 0)
        {
            target.TickingScriptInventoryCount = 0;
            target.VisualOnlyScriptInventoryCount = 0;
            target.DamageScriptInventoryCount = 0;
            target.HasQuiescentScriptInventory = false;
            target.HasTickQuiescentInventory = false;
            if (!target.ScriptTickQuiescent)
                UnregisterTickQuiescentEntity(target);
            return;
        }

        for (int i = target.ScriptInventory.Count - 1; i >= 0; i--)
        {
            var item = target.ScriptInventory[i];
            item.IsTickQuiescent = false;
            item.IsVisualOrientationOnly = false;
            UnregisterAttachedInventory(item);
            if (item.IsDestroyed) continue;
            if (item.Class.FindMethod("DetachFromOwner") is { } dfo && dfo.NativeImpl == null)
                SafeInvoke(dfo, item);
            item.NextInvChain = null;
            item.IsDestroyed = true;
        }
        target.ScriptInventory.Clear();
        target.ScriptInventoryBloom = 0;
        target.TickingScriptInventoryCount = 0;
        target.VisualOnlyScriptInventoryCount = 0;
        target.DamageScriptInventoryCount = 0;
        target.HasQuiescentScriptInventory = false;
        target.HasTickQuiescentInventory = false;
        if (!target.ScriptTickQuiescent)
            UnregisterTickQuiescentEntity(target);
    }

    public void CopyWeaponScriptStates(Player fromPlayer, Player toPlayer)
    {
        if (fromPlayer.IsDisposed || toPlayer.IsDisposed)
            return;

        var srcRuntime = fromPlayer.World?.ZScriptRuntime;
        foreach (Weapon oldWep in fromPlayer.Inventory.Weapons.GetWeaponsInSelectionOrder())
        {
            var srcObj = oldWep.ScriptInstance;
            if (srcObj == null || srcObj.IsDestroyed)
                continue;

            var newWep = toPlayer.Inventory.Weapons.GetWeapon(oldWep.Definition.Name);
            if (newWep == null)
                continue;

            var dstObj = WrapWeapon(newWep);
            if (dstObj == null || ReferenceEquals(dstObj, srcObj))
                continue;

            CopyWeaponScriptFields(srcObj, dstObj, srcRuntime);
            ClearRefilledMagazineEmptyFlags(fromPlayer, toPlayer, newWep, dstObj);
            AttachInventoryObjectToEntity(toPlayer, dstObj);
        }
    }

    private static void ClearRefilledMagazineEmptyFlags(Player fromPlayer, Player toPlayer, Weapon newWep, ZScriptObject dstObj)
    {
        string? ammo2 = newWep.Definition.Properties.Weapons.AmmoType2;
        if (!string.IsNullOrEmpty(ammo2) &&
            toPlayer.Inventory.CheckInventory(ammo2) > fromPlayer.Inventory.CheckInventory(ammo2))
        {
            SetBoolFieldIfPresent(dstObj, "chamberEmpty", false);
            SetBoolFieldIfPresent(dstObj, "magEmpty", false);
            SetBoolFieldIfPresent(dstObj, "magUnloaded", false);
        }

        if (dstObj.Class.FindField("AmmoTypeLeft") is { } leftField &&
            dstObj.GetScriptField(leftField).RefVal is ZScriptClass leftCls &&
            toPlayer.Inventory.CheckInventory(leftCls.Name) > fromPlayer.Inventory.CheckInventory(leftCls.Name))
        {
            SetBoolFieldIfPresent(dstObj, "leftChamberEmpty", false);
            SetBoolFieldIfPresent(dstObj, "leftMagEmpty", false);
            SetBoolFieldIfPresent(dstObj, "leftMagUnloaded", false);
        }
    }

    private static void SetBoolFieldIfPresent(ZScriptObject obj, string fieldName, bool value)
    {
        if (obj.Class.FindField(fieldName) is { IsNative: false, IsStatic: false, SlotIndex: >= 0 } f &&
            f.Type.Kind == ZScriptTypeKind.Bool)
        {
            obj.SetScriptField(f, ZScriptValue.FromBool(value));
        }
    }

    private void CopyWeaponScriptFields(ZScriptObject srcObj, ZScriptObject dstObj, ZScriptWorldRuntime? srcRuntime)
    {
        bool crossProgram = srcRuntime != null && !ReferenceEquals(srcRuntime.Program, Program);
        var fields = srcObj.Class.AllFields;
        for (int i = 0; i < fields.Count; i++)
        {
            var srcField = fields[i];
            if (srcField.IsNative || srcField.IsStatic || srcField.IsTransient || srcField.SlotIndex < 0)
                continue;

            var dstField = ReferenceEquals(srcObj.Class, dstObj.Class)
                ? srcField
                : dstObj.Class.FindField(srcField.Name);
            if (dstField == null || dstField.IsNative || dstField.IsStatic || dstField.IsTransient || dstField.SlotIndex < 0)
                continue;

            var val = srcObj.GetScriptField(srcField);
            switch (srcField.Type.Kind)
            {
                case ZScriptTypeKind.Int:
                case ZScriptTypeKind.UInt:
                case ZScriptTypeKind.Bool:
                case ZScriptTypeKind.Enum:
                case ZScriptTypeKind.Color:
                case ZScriptTypeKind.StateLabel:
                case ZScriptTypeKind.Double:
                case ZScriptTypeKind.String:
                    dstObj.SetScriptField(dstField, val);
                    break;

                case ZScriptTypeKind.Name:
                case ZScriptTypeKind.Sound:
                    if (crossProgram && val.AsInt() > 0 && srcRuntime!.Program.Names.TryGetName(val.AsInt(), out string? nameStr) && nameStr != null)
                        dstObj.SetScriptField(dstField, ZScriptValue.FromInt(Program.Names.Intern(nameStr)));
                    else
                        dstObj.SetScriptField(dstField, val);
                    break;

                case ZScriptTypeKind.ClassRef:
                    if (val.RefVal is ZScriptClass srcRefCls)
                    {
                        var dstRefCls = crossProgram
                            ? (Program.FindClass(srcRefCls.Name) ?? ResolveDynamicActorClass(srcRefCls.Name, dstField.Type.ClassDef))
                            : srcRefCls;
                        dstObj.SetScriptField(dstField, ZScriptValue.FromRef(dstRefCls));
                    }
                    else
                    {
                        dstObj.SetScriptField(dstField, ZScriptValue.Null);
                    }
                    break;

                case ZScriptTypeKind.Vector2:
                    if (val.RefVal is ZScriptVec2 v2)
                        dstObj.SetScriptField(dstField, ZScriptValue.FromRef(new ZScriptVec2(v2.X, v2.Y)));
                    break;

                case ZScriptTypeKind.Vector3:
                    if (val.RefVal is ZScriptVec3 v3)
                        dstObj.SetScriptField(dstField, ZScriptValue.FromRef(new ZScriptVec3(v3.X, v3.Y, v3.Z)));
                    break;
            }
        }
    }

    public void TransferScriptInventory(Entity from, Entity to) =>
        TransferScriptInventory(from, to, excludedTransientItems: null, abortedTargets: null);

    private void TransferScriptInventory(
        Entity from,
        Entity to,
        IReadOnlySet<string>? excludedTransientItems,
        HashSet<Entity>? abortedTargets)
    {
        if (from.ScriptInventory == null || from.ScriptInventory.Count == 0)
            return;

        Player? toPlayer = to as Player;
        for (int i = 0; i < from.ScriptInventory.Count; i++)
        {
            var item = from.ScriptInventory[i];
            if (item.IsDestroyed)
                continue;

            bool skip = item.Class.IsDescendantOf("Key") ||
                        item.Class.IsDescendantOf("Powerup") ||
                        item.Class.IsDescendantOf("PowerupGiver") ||
                        (excludedTransientItems != null && excludedTransientItems.Contains(item.Class.Name));
            Weapon? reboundWeapon = null;
            if (!skip && item.Class.IsDescendantOf("Weapon"))
            {
                if (toPlayer == null)
                {
                    skip = true;
                }
                else
                {
                    reboundWeapon = toPlayer.Inventory.Weapons.GetWeapon(item.Class.Name);
                    if (reboundWeapon == null ||
                        toPlayer.Inventory.Weapons.GetWeaponSlot(reboundWeapon.Definition).Slot < 0 ||
                        (reboundWeapon.ScriptInstance != null && !ReferenceEquals(reboundWeapon.ScriptInstance, item)))
                    {
                        skip = true;
                    }
                }
            }

            if (skip || FindScriptInventoryObject(to, item.Class.Name) != null)
            {
                if (abortedTargets != null && item.RefFields.Length > 0)
                    CollectReferencedNonPlayerEntities(item, abortedTargets);
                UnregisterAttachedInventory(item);
                if (item.Class.FindMethod("DetachFromOwner") is { } dfo && dfo.NativeImpl == null)
                    SafeInvoke(dfo, item);
                item.IsDestroyed = true;
                continue;
            }

            if (reboundWeapon != null)
            {
                item.NativeHost = reboundWeapon;
                reboundWeapon.ScriptInstance = item;
            }
            else if (item.NativeHost is ZScriptAttachedInventory attached)
            {
                if (attached.IsQuiescent)
                    WakeAttachedInventoryItem(item, attached);
                attached.Owner = to;
            }
            item.IsVisualOrientationOnly = false;
            to.ScriptInventory ??= [];
            to.ScriptInventory.Add(item);
            to.ScriptInventoryBloom |= item.Class.GetAncestorNameBloom();
            if (IsTickingInventory(item.Class))
            {
                to.TickingScriptInventoryCount++;
                to.WakeForTick();
            }
            if (IsDamageInventory(item.Class))
                to.DamageScriptInventoryCount++;
        }

        from.ScriptInventory.Clear();
        from.ScriptInventoryBloom = 0;
        from.TickingScriptInventoryCount = 0;
        from.VisualOnlyScriptInventoryCount = 0;
        from.DamageScriptInventoryCount = 0;
        from.HasQuiescentScriptInventory = false;
    }

    /// <summary>
    /// Synchronizes ZScript player wrappers, transfers persistent ScriptInventory, rebinds
    /// player-following spotlights, and cleans up aborted mid-action interactions / stale
    /// EventHandler references when a player respawns in cooperative (Solo-Net) mode.
    /// </summary>
    public void NotifyPlayerRespawned(Player oldPlayer, Player newPlayer, IReadOnlySet<string>? excludedTransientItems = null)
    {
        int pNum = newPlayer.PlayerNumber;

        // 1. Immediately rebind PlayerInfo, UserCmd, and PSprite wrappers to the live respawned player
        //    so players[pNum].mo, CPlayer, cmd, ReadyWeapon, and psprites never point to the dead corpse.
        var wrappedPlayer = WrapPlayer(newPlayer);
        if (wrappedPlayer != null)
            PlayersArray.Set(pNum, ZScriptValue.FromRef(wrappedPlayer));
        PlayerInGameArray.Set(pNum, ZScriptValue.FromBool(true));

        if (m_userCmdWrappers.TryGetValue(pNum, out var cmdObj))
            cmdObj.NativeHost = newPlayer;

        foreach (var (key, psObj) in m_pspriteWrappers)
        {
            if (key.PlayerNum == pNum && psObj.NativeHost is ZScriptPSpriteHost host)
                host.Player = newPlayer;
        }

        foreach (var (key, ammoObj) in m_playerAmmoProxies)
        {
            if (ammoObj.NativeHost is ZScriptPlayerAmmoProxy ammoProxy &&
                (key.PlayerNum == pNum || ReferenceEquals(ammoProxy.Owner, oldPlayer)))
            {
                ammoProxy.Owner = newPlayer;
            }
        }

        foreach (var (key, itemObj) in m_playerItemProxies)
        {
            if (itemObj.NativeHost is ZScriptPlayerAmmoProxy itemProxy &&
                (key.PlayerNum == pNum || ReferenceEquals(itemProxy.Owner, oldPlayer)))
            {
                itemProxy.Owner = newPlayer;
            }
        }

        m_playerInventoryProxies.Remove(oldPlayer.Id);

        HashSet<Entity>? abortedTargets = null;
        if (m_playerInteractionTargets.Remove(oldPlayer.Id, out var priorTargets))
        {
            for (int i = 0; i < priorTargets.Count; i++)
            {
                var t = priorTargets[i];
                if (!t.IsDisposed)
                    (abortedTargets ??= []).Add(t);
            }
        }

        // 2. Transfer surviving ScriptInventory and capture any non-player targets held by destroyed
        //    unslotted weapons (e.g., an interrupted GloryFist holding ptarget with tics == -1).
        abortedTargets ??= [];
        TransferScriptInventory(oldPlayer, newPlayer, excludedTransientItems, abortedTargets);

        // 3. Scan live entities: rebind persistent player-following spotlights and detach transient
        //    inventory items on other entities that were actively targeting the dead player.
        ZScriptObject? oldPlayerObj = oldPlayer.ScriptInstance;
        ZScriptObject? newPlayerObj = null;
        for (var ent = World.EntityManager.Head; ent != null; ent = ent.Next)
        {
            if (ent.IsDisposed || ReferenceEquals(ent, oldPlayer) || ReferenceEquals(ent, newPlayer))
                continue;

            if (ent.Definition.IsSpotlight && ent.ScriptInstance != null)
            {
                var fields = ent.ScriptInstance.RefFields;
                for (int i = 0; i < fields.Length; i++)
                {
                    if (ReferencesEntity(fields[i], oldPlayer, oldPlayerObj))
                        fields[i] = newPlayerObj ??= GetOrWrapEntity(newPlayer);
                }
            }

            if (ent.ScriptInventory != null && ent.ScriptInventory.Count > 0)
            {
                for (int i = ent.ScriptInventory.Count - 1; i >= 0; i--)
                {
                    var invItem = ent.ScriptInventory[i];
                    if (invItem.IsDestroyed)
                        continue;

                    if (ObjectReferencesEntity(invItem, oldPlayer, oldPlayerObj))
                    {
                        RemoveScriptInventory(ent, invItem, removeNativePlayerInventory: false);
                        abortedTargets.Add(ent);
                    }
                }
            }
        }

        // 4. Unfreeze any live entities that were frozen (tics == -1) by an aborted player action.
        foreach (var targetEnt in abortedTargets)
        {
            if (!targetEnt.IsDisposed && !targetEnt.IsDead() && targetEnt.GetEffectiveCurrentTick() == -1)
            {
                targetEnt.WakeForTick();
                targetEnt.FrameState.CurrentTick = Math.Max(1, targetEnt.FrameState.Frame.Ticks);
            }
        }

        // 5. Clear stale references on registered EventHandlers / StaticEventHandlers pointing to
        //    the dead player, destroyed weapons/items, or aborted interaction targets.
        var handlers = Events.Handlers;
        for (int h = 0; h < handlers.Count; h++)
        {
            var fields = handlers[h].RefFields;
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i] is not ZScriptObject refObj)
                    continue;

                if (refObj.IsDestroyed ||
                    ReferencesEntity(refObj, oldPlayer, oldPlayerObj) ||
                    (abortedTargets.Count > 0 && refObj.NativeHost is Entity e && abortedTargets.Contains(e)))
                {
                    fields[i] = null;
                }
            }
        }

        // 6. Rebind StatusBarObject references (e.g., PB_Hud.plr, cached weapons/inventory proxies)
        //    so HUD widgets immediately track the live respawned player even while the old corpse exists.
        if (StatusBarObject != null && !StatusBarObject.IsDestroyed)
        {
            var sbFields = StatusBarObject.RefFields;
            for (int i = 0; i < sbFields.Length; i++)
            {
                if (sbFields[i] is not ZScriptObject refObj)
                    continue;

                if (ReferencesEntity(refObj, oldPlayer, oldPlayerObj))
                {
                    sbFields[i] = newPlayerObj ??= GetOrWrapEntity(newPlayer);
                }
                else if (refObj.IsDestroyed ||
                    (refObj.NativeHost is Weapon oldWep && ReferenceEquals(oldWep.Owner, oldPlayer)) ||
                    (refObj.NativeHost is ZScriptAttachedInventory oldAtt && ReferenceEquals(oldAtt.Owner, oldPlayer)))
                {
                    sbFields[i] = null;
                }
            }
        }

        m_playerInteractionTargets.Remove(oldPlayer.Id);
    }

    private static bool ReferencesEntity(object? candidate, Entity target, ZScriptObject? targetWrapper) =>
        candidate is ZScriptObject obj &&
        ((targetWrapper != null && ReferenceEquals(obj, targetWrapper)) || ReferenceEquals(obj.NativeHost, target));

    private static bool ObjectReferencesEntity(ZScriptObject obj, Entity target, ZScriptObject? targetWrapper)
    {
        var fields = obj.RefFields;
        for (int i = 0; i < fields.Length; i++)
        {
            if (ReferencesEntity(fields[i], target, targetWrapper))
                return true;
        }
        return false;
    }

    private static void CollectReferencedNonPlayerEntities(ZScriptObject obj, HashSet<Entity> destination)
    {
        var fields = obj.RefFields;
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i] is ZScriptObject refObj && refObj.NativeHost is Entity ent && ent is not Player && !ent.IsDisposed)
                destination.Add(ent);
        }
    }

    private struct InvNameCacheEntry
    {
        public string? Name;
        public ulong BloomMask;
        public bool HasDerived;
    }

    private InvNameCacheEntry[] m_invNameCache = [];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CountScriptInventoryByNameId(Entity target, int nameId)
    {
        if (target.IsDisposed)
            return 0;

        int idx = nameId - ZScriptNameTable.NameIdBase;
        if ((uint)idx >= (uint)m_invNameCache.Length)
            return CountScriptInventoryByNameIdSlow(target, nameId);

        ref var entry = ref m_invNameCache[idx];
        if (entry.Name == null)
            return CountScriptInventoryByNameIdSlow(target, nameId);

        if (target is Player player)
        {
            int count = player.Inventory.CheckInventory(entry.Name);
            if (count > 0)
                return count;
        }
        else if (target.ActorInventory != null && target.ActorInventory.Count > 0 &&
                 (entry.HasDerived || (target.ActorInventoryBloom & entry.BloomMask) == entry.BloomMask))
        {
            int count = target.GetActorInventoryCount(entry.Name);
            if (count > 0)
                return count;
        }

        if (target.ScriptInventory != null &&
            (target.ScriptInventoryBloom & entry.BloomMask) == entry.BloomMask &&
            target.ScriptInventory.Count > 0)
        {
            int total = 0;
            ulong mask = entry.BloomMask;
            for (int i = 0; i < target.ScriptInventory.Count; i++)
            {
                var item = target.ScriptInventory[i];
                if (!item.IsDestroyed && (item.Class.GetAncestorNameBloom() & mask) == mask && item.Class.IsDescendantOf(entry.Name))
                    total += item.NativeHost is ZScriptAttachedInventory attached ? attached.Amount : 1;
            }
            return total;
        }
        return 0;
    }

    private int CountScriptInventoryByNameIdSlow(Entity target, int nameId)
    {
        string name = Program.Names.GetString(nameId);
        if (string.IsNullOrEmpty(name))
            return 0;

        int idx = nameId - ZScriptNameTable.NameIdBase;
        if (idx >= 0 && idx < 65536)
        {
            if (idx >= m_invNameCache.Length)
                Array.Resize(ref m_invNameCache, Math.Max(idx + 64, m_invNameCache.Length * 2));
            var composer = World.EntityManager.DefinitionComposer;
            m_invNameCache[idx] = new InvNameCacheEntry
            {
                Name = name,
                BloomMask = Entity.ComputeInventoryBloomMask(name),
                HasDerived = composer.HasDerivedDefinitions(name)
            };
            return CountScriptInventoryByNameId(target, nameId);
        }

        return CountScriptInventory(target, name);
    }

    public void PrewarmHotJitFunctions()
    {
#if !AOT
        // Pre-queue only the hottest active Tick/DoEffect classes (top 16 by entity count) and their direct
        // static/super callees onto the single-worker background JIT queue so gameplay starts fast without
        // saturating the background thread with hundreds of cold classes.
        var classCounts = new Dictionary<ZScriptClass, int>(ReferenceEqualityComparer.Instance);
        for (var e = World.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed) continue;
            var cls = e.Definition.ScriptClass;
            if (cls != null && (cls.CachedTickMethod?.Bytecode != null || cls.CachedDoEffectMethod?.Bytecode != null))
            {
                classCounts.TryGetValue(cls, out int c);
                classCounts[cls] = c + 1;
            }
        }
        var queued = new HashSet<VmFunction>(ReferenceEqualityComparer.Instance);
        void EnqueueWithCallees(VmFunction? fn, int depth, ZScriptClass? ownerCls)
        {
            if (fn == null || !queued.Add(fn))
                return;
            ZScriptVm.EnqueueJitCompilation(fn);
            if (depth <= 0)
                return;
            var code = fn.Code;
            var refs = fn.RefConsts;
            for (int i = 0; i < code.Length; i++)
            {
                var op = code[i].Op;
                if (op is VmOpcode.CallStatic or VmOpcode.CallSuper)
                {
                    int rIdx = code[i].A;
                    if ((uint)rIdx < (uint)refs.Length && refs[rIdx] is ZScriptMethodInfo m && m.Bytecode != null)
                        EnqueueWithCallees(m.Bytecode, depth - 1, m.Owner);
                }
                else if (op == VmOpcode.CallVirtual && ownerCls != null)
                {
                    int vtIdx = code[i].A;
                    if ((uint)vtIdx < (uint)ownerCls.VTable.Count && ownerCls.VTable[vtIdx].Bytecode is { } vFn)
                        EnqueueWithCallees(vFn, depth - 1, ownerCls);
                }
            }
        }

        // Prewarm StatusBar and EventHandler hot hooks so first-frame HUD draw & WorldTick don't hitch.
        if (StatusBarObject != null)
        {
            var sbCls = StatusBarObject.Class;
            if (m_statusBarDrawMethod?.Bytecode != null)
                EnqueueWithCallees(m_statusBarDrawMethod.Bytecode, 2, sbCls);
            if (m_statusBarTickMethod?.Bytecode != null)
                EnqueueWithCallees(m_statusBarTickMethod.Bytecode, 1, sbCls);
        }
        for (int i = 0; i < Events.Handlers.Count; i++)
        {
            var h = Events.Handlers[i];
            if (h.Class.FindMethod("WorldTick") is { Bytecode: { } wtFn })
                EnqueueWithCallees(wtFn, 1, h.Class);
            if (h.Class.FindMethod("RenderOverlay") is { Bytecode: { } roFn })
                EnqueueWithCallees(roFn, 1, h.Class);
        }

        // Prewarm hot attached inventory classes (e.g. pickup spinners, smooth-rotation tokens) and their helper callees.
        if (m_attachedInventoryByClass.Count > 0)
        {
            foreach (var kv in m_attachedInventoryByClass)
            {
                var invCls = kv.Key;
                if (kv.Value.Active.Count == 0)
                    continue;
                if (invCls.CachedDoEffectMethod?.Bytecode != null)
                    EnqueueWithCallees(invCls.CachedDoEffectMethod.Bytecode, 3, invCls);
                if (invCls.CachedTickMethod?.Bytecode != null)
                    EnqueueWithCallees(invCls.CachedTickMethod.Bytecode, 3, invCls);
            }
        }

        if (classCounts.Count == 0)
            return;

        var topClasses = new List<KeyValuePair<ZScriptClass, int>>(classCounts);
        topClasses.Sort((a, b) => b.Value.CompareTo(a.Value));

        int limit = Math.Min(16, topClasses.Count);
        var frames = WorldStatic.Frames;
        for (int i = 0; i < limit; i++)
        {
            var cls = topClasses[i].Key;
            if (cls.CachedTickMethod?.Bytecode != null)
                EnqueueWithCallees(cls.CachedTickMethod.Bytecode, 2, cls);
            if (cls.CachedDoEffectMethod?.Bytecode != null)
                EnqueueWithCallees(cls.CachedDoEffectMethod.Bytecode, 2, cls);

            // Also prewarm the SeeState action frames (e.g. custom ZScript chase loops) of the hottest actor classes
            var entDef = World.EntityManager.DefinitionComposer.GetByExactName(cls.Name);
            if (entDef?.SeeState is int seeIdx && (uint)seeIdx < (uint)frames.Count)
            {
                int idx = seeIdx;
                for (int step = 0; step < 12 && (uint)idx < (uint)frames.Count; step++)
                {
                    var fr = frames[idx];
                    if (fr.ScriptAction != null)
                        EnqueueWithCallees(fr.ScriptAction, 1, cls);
                    else if (fr.ScriptActionMethod?.Bytecode != null)
                        EnqueueWithCallees(fr.ScriptActionMethod.Bytecode, 1, cls);
                    if (fr.NextFrameIndex == idx || fr.NextFrameIndex == Constants.NullFrameIndex)
                        break;
                    idx = fr.NextFrameIndex;
                }
            }
        }
#endif
    }

    public static int CountScriptInventory(Entity target, string itemName) =>
        string.IsNullOrEmpty(itemName) ? 0 : CountScriptInventory(target, itemName.AsSpan());

    public static int CountScriptInventory(Entity target, ReadOnlySpan<char> itemName)
    {
        if (itemName.IsEmpty || target.IsDisposed)
            return 0;

        if (target is Player player)
        {
            int count = player.Inventory.CheckInventory(itemName);
            if (count > 0)
                return count;
        }
        else
        {
            int count = target.GetActorInventoryCount(itemName);
            if (count > 0)
                return count;
        }

        if (target.ScriptInventory != null && target.ScriptInventory.Count > 0)
        {
            ulong mask = Entity.ComputeInventoryBloomMask(itemName);
            if ((target.ScriptInventoryBloom & mask) != mask)
                return 0;

            int total = 0;
            for (int i = 0; i < target.ScriptInventory.Count; i++)
            {
                var item = target.ScriptInventory[i];
                if (!item.IsDestroyed && (item.Class.GetAncestorNameBloom() & mask) == mask && item.Class.IsDescendantOf(itemName))
                    total += item.NativeHost is ZScriptAttachedInventory attached ? attached.Amount : 1;
            }
            return total;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsEntityOffscreenForVisualOnly(Entity entity)
    {
        int lastRender = World.LastRenderGametick;
        if (lastRender > 0)
            return entity.LastRenderGametick < lastRender - 2;
        if (WorldStatic.SlowTickEnabled && WorldStatic.SlowTickDistance > 0 && World.Player is { IsDisposed: false } plr)
        {
            double dx = entity.Position.X - plr.Position.X;
            double dy = entity.Position.Y - plr.Position.Y;
            double dist = WorldStatic.SlowTickDistance;
            return dx * dx + dy * dy > dist * dist;
        }
        return false;
    }

    public void TickEntityInventory(Entity entity)
    {
        if (entity.ScriptInventory == null || entity.ScriptInventory.Count == 0)
            return;

        bool isStationaryVisualCandidate = !entity.IsPlayer &&
            !entity.Flags.IsMonster() &&
            !entity.Flags.Missile() &&
            entity.Velocity.X == 0 && entity.Velocity.Y == 0 && entity.Velocity.Z == 0;
        bool isOffscreenVisual = isStationaryVisualCandidate && entity.VisualOnlyScriptInventoryCount > 0 && IsEntityOffscreenForVisualOnly(entity);
        bool canProbe = !entity.IsPlayer && Vm.CallDepth == 0 && !Vm.TraceTickPurity;
        for (int i = entity.ScriptInventory.Count - 1; i >= 0; i--)
        {
            if (i >= entity.ScriptInventory.Count)
                continue;
            var item = entity.ScriptInventory[i];
            if (item.IsTickQuiescent)
                continue;
            if (item.IsDestroyed)
            {
                entity.ScriptInventory.RemoveAt(i);
                if (item.IsVisualOrientationOnly)
                {
                    item.IsVisualOrientationOnly = false;
                    if (entity.VisualOnlyScriptInventoryCount > 0)
                        entity.VisualOnlyScriptInventoryCount--;
                }
                if (IsTickingInventory(item.Class) && entity.TickingScriptInventoryCount > 0)
                    entity.TickingScriptInventoryCount--;
                if (IsDamageInventory(item.Class) && entity.DamageScriptInventoryCount > 0)
                    entity.DamageScriptInventoryCount--;
                UnregisterAttachedInventory(item);
                continue;
            }

            if (item.IsVisualOrientationOnly && isOffscreenVisual)
                continue;

            var doEffect = item.Class.CachedDoEffectMethod;
            var tick = item.Class.CachedTickMethod;
            if (doEffect == null && tick == null)
                continue;

            bool probeThis = canProbe && !item.IsVisualOrientationOnly && ShouldProbeAndAdvanceCooldown(ref item.TickProbeCooldown);
            if (probeThis)
            {
                Vm.TraceTickPurity = true;
                Vm.TraceAllowVisualOrientation = isStationaryVisualCandidate;
                Vm.TraceWroteVisualOrientation = false;
                Vm.TraceImpure = false;
                Vm.TraceReadCurState = false;
                Vm.TraceReadPosition = false;
                Vm.TraceReadInventory = false;
                Vm.TraceSuperTickCalls = 0;
                Vm.TraceSelfEntity = entity;
                Vm.TraceSelfObject = item;
                Vm.ClearTraceCVarReads();
            }

            bool isPureNoOp = false;
            bool isVisualOrientOnly = false;
            bool readCurState = false;
            bool readPosition = false;
            bool readInventory = false;
            try
            {
                if (doEffect != null)
                    SafeInvokeVoidNoArgs(doEffect, item);

                if (!item.IsDestroyed && tick != null)
                    SafeInvokeVoidNoArgs(tick, item);

                if (probeThis && !Vm.TraceImpure && !item.IsDestroyed && !entity.IsDisposed)
                {
                    readCurState = Vm.TraceReadCurState;
                    readPosition = Vm.TraceReadPosition;
                    readInventory = Vm.TraceReadInventory;
                    if (Vm.TraceWroteVisualOrientation)
                        isVisualOrientOnly = true;
                    else
                        isPureNoOp = true;
                    Vm.CommitTraceCVarReaders(isCheckReplacement: false, isIdleLook: false, ref m_anyQuiescentMissedCVarLookup);
                }
            }
            finally
            {
                if (probeThis)
                {
                    Vm.TraceTickPurity = false;
                    Vm.TraceAllowVisualOrientation = false;
                    Vm.TraceWroteVisualOrientation = false;
                    Vm.TraceSelfEntity = null;
                    Vm.TraceSelfObject = null;
                    Vm.ClearTraceCVarReads();
                }
            }

            if (item.IsDestroyed)
            {
                bool removedNow = false;
                if (i < entity.ScriptInventory.Count && ReferenceEquals(entity.ScriptInventory[i], item))
                {
                    entity.ScriptInventory.RemoveAt(i);
                    removedNow = true;
                }
                else
                {
                    removedNow = entity.ScriptInventory.Remove(item);
                }
                if (removedNow)
                {
                    if (item.IsVisualOrientationOnly)
                    {
                        item.IsVisualOrientationOnly = false;
                        if (entity.VisualOnlyScriptInventoryCount > 0)
                            entity.VisualOnlyScriptInventoryCount--;
                    }
                    if (!item.IsTickQuiescent && IsTickingInventory(item.Class) && entity.TickingScriptInventoryCount > 0)
                        entity.TickingScriptInventoryCount--;
                    if (IsDamageInventory(item.Class) && entity.DamageScriptInventoryCount > 0)
                        entity.DamageScriptInventoryCount--;
                }
                UnregisterAttachedInventory(item);
            }
            else if (isPureNoOp && !item.IsTickQuiescent)
            {
                item.TickProbeCooldown = 0;
                item.IsTickQuiescent = true;
                if (IsTickingInventory(item.Class) && entity.TickingScriptInventoryCount > 0)
                    entity.TickingScriptInventoryCount--;
                entity.HasTickQuiescentInventory = true;
                if (readCurState)
                    entity.InvTickReadsCurState = true;
                if (readPosition)
                    entity.InvTickReadsPosition = true;
                if (readInventory)
                    entity.InvTickReadsInventory = true;
                RegisterTickQuiescentEntity(entity);
            }
            else if (isVisualOrientOnly && !item.IsVisualOrientationOnly)
            {
                item.TickProbeCooldown = 0;
                item.IsVisualOrientationOnly = true;
                entity.VisualOnlyScriptInventoryCount++;
                if (readCurState)
                    entity.InvTickReadsCurState = true;
                if (readInventory)
                    entity.InvTickReadsInventory = true;
                RegisterTickQuiescentEntity(entity);
            }
            else if (probeThis)
            {
                RecordProbeFailure(ref item.TickProbeCooldown);
            }
        }
    }

    public bool ExecuteStateChain(Entity target, int startFrameIdx, ZScriptObject? invoker = null, EntityDefinition? stateDef = null)
    {
        var frames = WorldStatic.Frames;
        if ((uint)startFrameIdx >= (uint)frames.Count)
            return false;

        var actionDef = stateDef ?? (invoker != null ? World.EntityManager.DefinitionComposer.GetByExactName(invoker.Class.Name) : null) ?? target.Definition;
        int prevFrameIdx = Vm.CurrentStateFrameIndex;
        bool succeeded = true;
        try
        {
            int idx = startFrameIdx;
            for (int guard = 0; guard < 256 && (uint)idx < (uint)frames.Count && !target.IsDisposed; guard++)
            {
                var f = frames[idx];
                if (f.IsNullFrame)
                    break;

                Vm.CurrentStateFrameIndex = idx;
                if (f.ActionFunction != null)
                {
                    var prevFrame = FrameState.CurrentActionFrame;
                    var prevDef = FrameState.CurrentActionDefinition;
                    int prevJump = FrameState.PendingJumpFrameIndex;
                    FrameState.CurrentActionFrame = f;
                    FrameState.CurrentActionDefinition = actionDef;
                    FrameState.PendingJumpFrameIndex = -1;
                    int jumpIdx;
                    try
                    {
                        f.ActionFunction.Invoke(target);
                        jumpIdx = FrameState.PendingJumpFrameIndex;
                    }
                    finally
                    {
                        FrameState.CurrentActionFrame = prevFrame;
                        FrameState.CurrentActionDefinition = prevDef;
                        FrameState.PendingJumpFrameIndex = prevJump;
                    }

                    if (jumpIdx >= 0 && jumpIdx < frames.Count && !target.IsDisposed)
                    {
                        idx = jumpIdx;
                        continue;
                    }
                }

                if (f.ScriptAction != null)
                {
                    var jump = ExecuteStateAction(target, f.ScriptAction, invoker, stateFrameIndex: idx, out bool? boolRet);
                    if (jump != null)
                    {
                        idx = jump.MasterFrameIndex;
                        continue;
                    }
                    if (boolRet.HasValue)
                    {
                        succeeded = boolRet.Value;
                        if (!succeeded)
                            break;
                    }
                }
                else if (f.ScriptActionMethod != null)
                {
                    var jump = ExecuteDecorateScriptMethod(target, f.ScriptActionMethod, f.Args, invoker, stateFrameIndex: idx);
                    if (jump != null)
                    {
                        idx = jump.MasterFrameIndex;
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
        }
        finally
        {
            Vm.CurrentStateFrameIndex = prevFrameIdx;
        }
        return succeeded;
    }

    private void InitializeCVars()
    {
        World.ArchiveCollection.Definitions.MenuDef.PopulateMenuCVars(m_menuCVars);

        foreach (var kv in World.ArchiveCollection.Definitions.CVarInfo.Entries)
        {
            var entry = kv.Value;
            bool isMenuCVar = m_menuCVars.Contains(entry.Name);
            string value = entry.DefaultValue;
            if (entry.IsServerScope && !isMenuCVar &&
                World.GlobalData.SessionServerCVars.TryGetValue(entry.Name, out string? sessionValue))
            {
                value = sessionValue;
            }
            else if ((entry.SaveToUserConfig || isMenuCVar) &&
                     World.Config.TryGetSavedCVarValue(entry.Name, out string savedValue))
            {
                value = savedValue;
            }

            var cvar = new ZScriptCVar(entry, value);
            cvar.ValueChanged += OnCVarChanged;
            m_cvars[kv.Key] = cvar;
        }

        foreach (var (name, value) in World.Config.SavedCVarValues)
        {
            if (!m_cvars.ContainsKey(name))
            {
                var cvar = new ZScriptCVar(name, CVarInfoType.String, value);
                cvar.ValueChanged += OnCVarChanged;
                m_cvars[name] = cvar;
            }
        }

        if (!m_cvars.ContainsKey("screenblocks"))
            m_cvars["screenblocks"] = new ZScriptCVar("screenblocks", CVarInfoType.Int, "11");
        if (!m_cvars.ContainsKey("sv_barrelrespawn"))
            m_cvars["sv_barrelrespawn"] = new ZScriptCVar("sv_barrelrespawn", CVarInfoType.Bool, "false");
        if (!m_cvars.ContainsKey("sv_corpsequeuesize"))
        {
            var corpseQueueCvar = new ZScriptCVar("sv_corpsequeuesize", CVarInfoType.Int,
                EntityManager.DefaultCorpseQueueLimit.ToString(CultureInfo.InvariantCulture));
            corpseQueueCvar.ValueChanged += OnCVarChanged;
            m_cvars["sv_corpsequeuesize"] = corpseQueueCvar;
        }
        if (!m_cvars.ContainsKey("cl_maxdecals"))
        {
            var maxDecalsCvar = new ZScriptCVar("cl_maxdecals", CVarInfoType.Int,
                Helion.World.Decals.WorldDecalManager.MaxDecals.ToString(CultureInfo.InvariantCulture));
            maxDecalsCvar.ValueChanged += OnCVarChanged;
            m_cvars["cl_maxdecals"] = maxDecalsCvar;
        }

        // Standard built-in GZDoom CVars queried by ZScript mods (Gearbox, PB_Hud_ZS, etc.)
        EnsureDefaultBuiltinCVar("DisplayNameTags", CVarInfoType.Int, "3");
        EnsureDefaultBuiltinCVar("hud_AspectScale", CVarInfoType.Bool, "true");
        EnsureDefaultBuiltinCVar("hud_oldscale", CVarInfoType.Bool, "false");
        EnsureDefaultBuiltinCVar("hud_scale", CVarInfoType.Int, "0");
        EnsureDefaultBuiltinCVar("invertMouse", CVarInfoType.Bool, World.Config.Mouse.InvertY.Value ? "true" : "false");
        EnsureDefaultBuiltinCVar("invertMouseX", CVarInfoType.Bool, "false");
        EnsureDefaultBuiltinCVar("con_centernotify", CVarInfoType.Bool, "false");
        EnsureDefaultBuiltinCVar("con_midtime", CVarInfoType.Float, "3.0");
        EnsureDefaultBuiltinCVar("msg", CVarInfoType.Int, "0");
        EnsureDefaultBuiltinCVar("msgmidcolor", CVarInfoType.Int, "5");
        EnsureDefaultBuiltinCVar("msgmidcolor2", CVarInfoType.Int, "4");
        EnsureDefaultBuiltinCVar("generic_ui", CVarInfoType.Bool, "false");
        EnsureDefaultBuiltinCVar("sv_nomonsters", CVarInfoType.Bool, World.Config.Game.NoMonsters.Value ? "true" : "false");
        EnsureDefaultBuiltinCVar("sv_nojump", CVarInfoType.Bool, "false");
        EnsureDefaultBuiltinCVar("sv_nocrouch", CVarInfoType.Bool, "false");
        EnsureDefaultBuiltinCVar("sv_freelook", CVarInfoType.Bool, "true");
        EnsureDefaultBuiltinCVar("movebob", CVarInfoType.Float, "0.25");
        EnsureDefaultBuiltinCVar("stillbob", CVarInfoType.Float, "0.0");
        EnsureDefaultBuiltinCVar("wbobspeed", CVarInfoType.Float, "1.0");
        EnsureDefaultBuiltinCVar("cl_run", CVarInfoType.Bool, World.Config.Game.AlwaysRun.Value ? "true" : "false");
        EnsureDefaultBuiltinCVar("neverswitchonpickup", CVarInfoType.Bool, "false");
        EnsureDefaultBuiltinCVar("crosshairhealth", CVarInfoType.Bool, "false");
    }

    private void EnsureDefaultBuiltinCVar(string name, CVarInfoType type, string defaultValue)
    {
        if (m_cvars.ContainsKey(name))
            return;
        string val = World.Config.TryGetSavedCVarValue(name, out var saved) ? saved : defaultValue;
        var cvar = new ZScriptCVar(name, type, val);
        cvar.ValueChanged += OnCVarChanged;
        m_cvars[name] = cvar;
    }

    internal void CommitCheckReplacementTraceCVars() =>
        Vm.CommitTraceCVarReaders(isCheckReplacement: true, isIdleLook: false, ref m_anyCheckReplacementMissedCVarLookup);

    private void OnCVarChanged(ZScriptCVar cvar)
    {
        if (cvar.HasCheckReplacementReaders)
        {
            cvar.HasCheckReplacementReaders = false;
            Events.InvalidateCheckReplacementCache();
        }
        if (cvar.HasQuiescentReaders)
        {
            cvar.HasQuiescentReaders = false;
            m_quiescentEnvironmentVersion++;
            WakeAllTickQuiescentEntities();
        }
        if (cvar.HasIdleLookReaders)
        {
            cvar.HasIdleLookReaders = false;
            World.EntityManager.WakeAllIdleLookSleep();
        }
        bool isMenuCVar = m_menuCVars.Contains(cvar.Name);
        bool hasEntry = World.ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(cvar.Name, out var entry);
        bool isBuiltIn = WorldBase.TryGetBuiltInCVarDefault(cvar.Name, out _);

        if (hasEntry && entry!.IsServerScope && !isMenuCVar)
            World.GlobalData.SessionServerCVars[entry.Name] = cvar.StringValue;

        if ((hasEntry && entry!.SaveToUserConfig) || isMenuCVar || isBuiltIn)
            World.Config.SetSavedCVarValue(cvar.Name, cvar.StringValue);

        World.OnModCVarChanged(cvar.Name);

        if (isMenuCVar)
            RefreshActiveScriptDynamicLights();
    }

    /// <summary>
    /// General-purpose live CVar refresh for active (non-dormant) ZScript DynamicLight/Spotlight actors:
    /// re-invokes each light's own ZScript Activate(null) override so CVar-driven mod lights reflect
    /// menu slider/color/option changes immediately without hardcoding any mod CVar names.
    /// </summary>
    private void RefreshActiveScriptDynamicLights()
    {
        if (m_refreshingDynamicLights)
            return;

        var lights = World.EntityManager.DynamicLights;
        if (lights.Count == 0)
            return;

        m_refreshingDynamicLights = true;
        try
        {
            for (int i = 0; i < lights.Count; i++)
            {
                var entity = lights[i];
                if (entity.IsDisposed || entity.Flags.Dormant())
                    continue;
                if (entity.Definition.ScriptClass == null || entity.Definition.ScriptClass.IsNative)
                    continue;

                var inst = GetOrWrapEntity(entity);
                if (inst.Class.FindMethod("Activate") is { } activateMethod && !activateMethod.IsNative)
                    SafeInvoke(activateMethod, inst, ZScriptValue.Null);
            }
        }
        finally
        {
            m_refreshingDynamicLights = false;
        }
    }

    public ZScriptCVar? GetCVar(string name) => TryGetCVar(name, out var cvar) ? cvar : null;

    public bool TryGetCVar(ReadOnlySpan<char> name, out ZScriptCVar cvar)
    {
        if (m_cvars.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out cvar!))
            return true;

        if (World.Config.GetComponents().GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var comp))
        {
            string key = name.ToString();
            cvar = new ZScriptCVar(key, CVarInfoType.String, comp.Value.ObjectValue.ToString() ?? string.Empty);
            cvar.ValueChanged += OnCVarChanged;
            m_cvars[key] = cvar;
            Array.Clear(m_cvarByNameId);
            return true;
        }

        cvar = null!;
        return false;
    }

    public bool TryGetCVar(string name, out ZScriptCVar cvar)
    {
        if (m_cvars.TryGetValue(name, out cvar!))
            return true;

        // Also allow reading core Helion config values as CVars
        if (World.Config.GetComponents().TryGetValue(name, out var comp))
        {
            cvar = new ZScriptCVar(name, CVarInfoType.String, comp.Value.ObjectValue.ToString() ?? string.Empty);
            cvar.ValueChanged += OnCVarChanged;
            m_cvars[name] = cvar;
            Array.Clear(m_cvarByNameId);
            return true;
        }

        cvar = null!;
        return false;
    }

    public ZScriptCVar SetOrCreateCVar(string name, CVarInfoType type, string value)
    {
        if (!m_cvars.TryGetValue(name, out var cvar))
        {
            cvar = new ZScriptCVar(name, type, value);
            cvar.ValueChanged += OnCVarChanged;
            bool isMenuCVar = m_menuCVars.Contains(name);
            bool hasEntry = World.ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(name, out var entry);
            m_cvars[name] = cvar;
            Array.Clear(m_cvarByNameId);
            if (m_anyCheckReplacementMissedCVarLookup)
            {
                m_anyCheckReplacementMissedCVarLookup = false;
                Events.InvalidateCheckReplacementCache();
            }
            if (m_anyQuiescentMissedCVarLookup)
            {
                m_anyQuiescentMissedCVarLookup = false;
                m_quiescentEnvironmentVersion++;
                WakeAllTickQuiescentEntities();
            }
            if (m_anyIdleLookMissedCVarLookup)
            {
                m_anyIdleLookMissedCVarLookup = false;
                World.EntityManager.WakeAllIdleLookSleep();
            }
            if (hasEntry && entry!.IsServerScope && !isMenuCVar)
                World.GlobalData.SessionServerCVars[entry.Name] = cvar.StringValue;
            if ((hasEntry && entry!.SaveToUserConfig) || isMenuCVar)
                World.Config.SetSavedCVarValue(name, cvar.StringValue);
            World.OnModCVarChanged(name);
            if (isMenuCVar)
                RefreshActiveScriptDynamicLights();
        }
        else
        {
            cvar.SetString(value);
        }
        return cvar;
    }

    public ZScriptObject GetOrWrapEntity(Entity entity)
    {
        if (entity.ScriptInstance != null)
            return entity.ScriptInstance;

        var def = entity.Definition;
        ZScriptClass? cls = def?.ScriptClass;
        if (cls == null && def != null)
        {
            if (!m_entityDefClassCache.TryGetValue(def.Id, out cls))
            {
                cls = Program.FindClass(def.Name);
                m_entityDefClassCache[def.Id] = cls;
            }
        }
        if (cls == null || (entity.IsPlayer && !cls.IsDescendantOf("PlayerPawn")))
            cls = entity.IsPlayer ? m_playerPawnClass! : m_actorClass!;

        if (entity.IsDisposed || def == null)
        {
            var disposedObj = cls.CreateInstance(Thinkers.AllocateObjectId(), null);
            disposedObj.IsDestroyed = true;
            return disposedObj;
        }

        var obj = cls.CreateInstance(Thinkers.AllocateObjectId(), entity);
        entity.ScriptInstance = obj;
        return obj;
    }

    /// <summary>
    /// Borrows a reusable plain-Actor wrapper for pure DECORATE/native entities during transient
    /// WorldThingSpawned/WorldThingDestroyed dispatch. If any handler retains the wrapper (tracked
    /// by ZScriptVm escape flags or ScriptInventory attachment), ReleaseTransientEventEntity promotes
    /// it to a permanent ScriptInstance so no two entities can ever alias the same ZScriptObject.
    /// </summary>
    internal (int[] MatchingDefIds, bool[] MatchMask) GetThinkerFilterDefMatch(string filter)
    {
        var defs = World.EntityManager.DefinitionComposer.GetEntityDefinitions();
        int defCount = defs.Count;
        if (m_thinkerFilterDefMatchCache.TryGetValue(filter, out var cached) && cached.DefCount == defCount)
            return (cached.MatchingDefIds, cached.MatchMask);

        int maxDefId = 0;
        for (int i = 0; i < defCount; i++)
        {
            if (defs[i].Id > maxDefId)
                maxDefId = defs[i].Id;
        }

        bool[] mask = new bool[maxDefId + 1];
        var matchedIds = new List<int>(8);
        bool matchesPlayerPawn = m_playerPawnClass != null && m_playerPawnClass.IsDescendantOf(filter);
        for (int i = 0; i < defCount; i++)
        {
            var def = defs[i];
            bool match = def.IsType(filter);
            if (!match)
            {
                var cls = def.ScriptClass;
                if (cls == null)
                {
                    if (!m_entityDefClassCache.TryGetValue(def.Id, out cls))
                    {
                        cls = Program.FindClass(def.Name);
                        m_entityDefClassCache[def.Id] = cls;
                    }
                }
                if (cls != null)
                    match = cls.IsDescendantOf(filter);
                else if (def.IsPlayerPawn && matchesPlayerPawn)
                    match = true;
            }

            if (match && (uint)def.Id < (uint)mask.Length)
            {
                mask[def.Id] = true;
                matchedIds.Add(def.Id);
            }
        }

        var idArray = matchedIds.ToArray();
        m_thinkerFilterDefMatchCache[filter] = (defCount, idArray, mask);
        return (idArray, mask);
    }

    internal ZScriptObject AcquireTransientEventEntity(Entity entity, out bool isTransient)
    {
        if (entity.ScriptInstance != null)
        {
            isTransient = false;
            return entity.ScriptInstance;
        }

        if (!m_inTransientActorWrapper && !entity.IsPlayer && !entity.IsDisposed && m_actorClass != null)
        {
            var def = entity.Definition;
            if (def != null && def.ScriptClass == null)
            {
                if (!m_entityDefClassCache.TryGetValue(def.Id, out var cls))
                {
                    cls = Program.FindClass(def.Name);
                    m_entityDefClassCache[def.Id] = cls;
                }

                if (cls == null)
                {
                    var wrapper = m_reusableActorWrapper ??= m_actorClass.CreateInstance(Thinkers.AllocateObjectId(), null);
                    wrapper.NativeHost = entity;
                    wrapper.IsDestroyed = false;
                    entity.ScriptInstance = wrapper;
                    m_inTransientActorWrapper = true;
                    Vm.TransientTrackedObject = wrapper;
                    Vm.TransientObjectEscaped = false;
                    isTransient = true;
                    return wrapper;
                }
            }
        }

        isTransient = false;
        return GetOrWrapEntity(entity);
    }

    internal void ReleaseTransientEventEntity(Entity entity, ZScriptObject wrapper, bool isTransient)
    {
        if (!isTransient)
            return;

        bool escaped = Vm.TransientObjectEscaped || (entity.ScriptInventory != null && entity.ScriptInventory.Count > 0);
        Vm.TransientTrackedObject = null;
        Vm.TransientObjectEscaped = false;
        m_inTransientActorWrapper = false;

        if (escaped)
        {
            // Promote permanently: keep wrapper attached to entity.ScriptInstance and allocate a fresh pool wrapper next time.
            m_reusableActorWrapper = null;
            return;
        }

        if (ReferenceEquals(entity.ScriptInstance, wrapper))
            entity.ScriptInstance = null;
        wrapper.NativeHost = null;
        wrapper.IsDestroyed = false;
    }

    public ZScriptObject? WrapSector(Sector sector)
    {
        if (m_sectorClass == null) return null;
        if (!m_sectorWrappers.TryGetValue(sector.Id, out var obj))
        {
            obj = m_sectorClass.CreateInstance(0, sector);
            m_sectorWrappers[sector.Id] = obj;
        }
        return obj;
    }

    public ZScriptObject? WrapLine(Line line)
    {
        if (m_lineClass == null) return null;
        if (!m_lineWrappers.TryGetValue(line.Id, out var obj))
        {
            obj = m_lineClass.CreateInstance(0, line);
            m_lineWrappers[line.Id] = obj;
        }
        return obj;
    }

    public ZScriptObject? WrapSide(Side side)
    {
        if (m_sideClass == null) return null;
        if (!m_sideWrappers.TryGetValue(side.Id, out var obj))
        {
            obj = m_sideClass.CreateInstance(0, side);
            m_sideWrappers[side.Id] = obj;
        }
        return obj;
    }

    public ZScriptObject? WrapSectorPlane(SectorPlane plane)
    {
        if (m_secPlaneClass == null) return null;
        if (!m_secPlaneWrappers.TryGetValue(plane.Id, out var obj))
        {
            obj = m_secPlaneClass.CreateInstance(0, plane);
            m_secPlaneWrappers[plane.Id] = obj;
        }
        return obj;
    }

    public ZScriptObject? WrapSector3D(Sector3D sector3D)
    {
        if (m_f3dFloorClass == null) return null;
        if (!m_f3dFloorWrappers.TryGetValue(sector3D, out var obj))
        {
            obj = m_f3dFloorClass.CreateInstance(0, sector3D);
            m_f3dFloorWrappers[sector3D] = obj;
        }
        return obj;
    }

    public ZScriptObject? GetCanvas(string name)
    {
        if (m_canvasClass == null || string.IsNullOrEmpty(name))
            return null;
        if (m_canvasWrappers.TryGetValue(name, out var cached))
            return cached;

        var canvasTextures = World.ArchiveCollection.Definitions.Animdefs.CanvasTextures;
        for (int i = 0; i < canvasTextures.Count; i++)
        {
            var ct = canvasTextures[i];
            if (ct.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                var obj = m_canvasClass.CreateInstance(0, new ZScriptCanvas(ct.Name, ct.Width, ct.Height));
                m_canvasWrappers[name] = obj;
                return obj;
            }
        }

        return null;
    }

    public bool TryGetCanvasClearRedChannel(string? name, out byte red)
    {
        red = 0;
        if (string.IsNullOrEmpty(name))
            return false;
        if (!m_canvasWrappers.TryGetValue(name, out var obj) ||
            obj.NativeHost is not ZScriptCanvas canvas ||
            !canvas.HasBeenCleared)
            return false;

        red = (byte)((canvas.LastClearColor >> 16) & 0xFF);
        return true;
    }

    public IReadOnlyList<Entry> GetAllArchiveEntries()
    {
        if (m_allArchiveEntries != null)
            return m_allArchiveEntries;

        var list = new List<Entry>();
        foreach (var archive in World.ArchiveCollection.AllArchives)
        {
            for (int i = 0; i < archive.Entries.Count; i++)
                list.Add(archive.Entries[i]);
        }
        m_allArchiveEntries = list;
        return list;
    }

    public int FindWadLumpCached(string name, int startLump, int ns, Func<ResourceNamespace, int, bool> matchesNs)
    {
        var cache = m_findLumpCache ??= new Dictionary<(string, int, int), int>();
        var key = (name.ToUpperInvariant(), startLump, ns);
        if (cache.TryGetValue(key, out int cached))
            return cached;

        var entries = GetAllArchiveEntries();
        int found = -1;
        for (int i = startLump; i < entries.Count; i++)
        {
            var e = entries[i];
            if (!matchesNs(e.Namespace, ns))
                continue;
            if (e.Path.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                e.Path.FullPath.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                found = i;
                break;
            }
        }
        cache[key] = found;
        return found;
    }

    public int FindWadLumpFullNameCached(string normalizedName, int startLump, bool noExt)
    {
        var cache = m_findLumpFullNameCache ??= new Dictionary<(string, int, bool), int>();
        var key = (normalizedName.ToUpperInvariant(), startLump, noExt);
        if (cache.TryGetValue(key, out int cached))
            return cached;

        var entries = GetAllArchiveEntries();
        int found = -1;
        for (int i = startLump; i < entries.Count; i++)
        {
            string full = entries[i].Path.FullPath.Replace('\\', '/');
            if (full.Equals(normalizedName, StringComparison.OrdinalIgnoreCase) ||
                (noExt && entries[i].Path.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase)))
            {
                found = i;
                break;
            }
        }
        cache[key] = found;
        return found;
    }

    public ZScriptObject? WrapVertex(int index, Vec2D pos)
    {
        if (m_vertexClass == null) return null;
        if (!m_vertexWrappers.TryGetValue(index, out var obj))
        {
            obj = m_vertexClass.CreateInstance(0, new ZScriptVertexHost(index, pos));
            m_vertexWrappers[index] = obj;
        }
        return obj;
    }

    public ZScriptArray GetSectorsArray()
    {
        if (m_sectorsArray == null)
        {
            var elemType = m_sectorClass != null ? ZScriptType.ForClass(m_sectorClass) : ZScriptType.Null;
            m_sectorsArray = new ZScriptArray(elemType);
            var sectors = World.Sectors;
            m_sectorsArray.Reserve(sectors.Count);
            for (int i = 0; i < sectors.Count; i++)
                m_sectorsArray.Push(ZScriptValue.FromRef(WrapSector(sectors[i])));
        }
        return m_sectorsArray;
    }

    public ZScriptArray GetLinesArray()
    {
        if (m_linesArray == null)
        {
            var elemType = m_lineClass != null ? ZScriptType.ForClass(m_lineClass) : ZScriptType.Null;
            m_linesArray = new ZScriptArray(elemType);
            var lines = World.Lines;
            m_linesArray.Reserve(lines.Count);
            for (int i = 0; i < lines.Count; i++)
                m_linesArray.Push(ZScriptValue.FromRef(WrapLine(lines[i])));
        }
        return m_linesArray;
    }

    public ZScriptArray GetSidesArray()
    {
        if (m_sidesArray == null)
        {
            var elemType = m_sideClass != null ? ZScriptType.ForClass(m_sideClass) : ZScriptType.Null;
            m_sidesArray = new ZScriptArray(elemType);
            var sides = World.Sides;
            m_sidesArray.Reserve(sides.Count);
            for (int i = 0; i < sides.Count; i++)
                m_sidesArray.Push(ZScriptValue.FromRef(WrapSide(sides[i])));
        }
        return m_sidesArray;
    }

    public ZScriptArray GetVerticesArray()
    {
        if (m_verticesArray == null)
        {
            EnsureVerticesBuilt();
            var elemType = m_vertexClass != null ? ZScriptType.ForClass(m_vertexClass) : ZScriptType.Null;
            m_verticesArray = new ZScriptArray(elemType);
            m_verticesArray.Reserve(m_vertexHosts!.Count);
            for (int i = 0; i < m_vertexHosts.Count; i++)
                m_verticesArray.Push(ZScriptValue.FromRef(WrapVertex(m_vertexHosts[i].Index, m_vertexHosts[i].Position)));
        }
        return m_verticesArray;
    }

    private void EnsureVerticesBuilt()
    {
        if (m_vertexHosts != null) return;
        m_vertexHosts = [];
        var seen = new Dictionary<(double X, double Y), int>();
        var lines = World.Lines;
        for (int i = 0; i < lines.Count; i++)
        {
            var seg = lines[i].Segment;
            var k1 = (seg.Start.X, seg.Start.Y);
            if (!seen.ContainsKey(k1))
            {
                int idx = m_vertexHosts.Count;
                seen[k1] = idx;
                m_vertexHosts.Add(new ZScriptVertexHost(idx, seg.Start));
            }
            var k2 = (seg.End.X, seg.End.Y);
            if (!seen.ContainsKey(k2))
            {
                int idx = m_vertexHosts.Count;
                seen[k2] = idx;
                m_vertexHosts.Add(new ZScriptVertexHost(idx, seg.End));
            }
        }
    }

    public ZScriptObject? WrapLineVertex(Line line, bool end)
    {
        EnsureVerticesBuilt();
        var pos = end ? line.Segment.End : line.Segment.Start;
        for (int i = 0; i < m_vertexHosts!.Count; i++)
        {
            if (m_vertexHosts[i].Position.X == pos.X && m_vertexHosts[i].Position.Y == pos.Y)
                return WrapVertex(m_vertexHosts[i].Index, pos);
        }
        return WrapVertex(end ? line.Id * 2 + 1 : line.Id * 2, pos);
    }

    public ZScriptObject? WrapPlayer(Player player)
    {
        if (m_playerInfoClass == null) return null;
        Player target = ResolveLivePlayer(player);
        if (!m_playerWrappers.TryGetValue(target.PlayerNumber, out var obj))
        {
            obj = m_playerInfoClass.CreateInstance(0, target);
            m_playerWrappers[target.PlayerNumber] = obj;
        }
        else if (!ReferenceEquals(obj.NativeHost, target))
        {
            obj.NativeHost = target;
        }
        return obj;
    }

    public void ActivateEntity(Entity target, Entity? activator)
    {
        if (!target.IsDisposed && target.Definition.ScriptClass != null && !target.Definition.ScriptClass.IsNative)
        {
            var inst = GetOrWrapEntity(target);
            if (inst.Class.FindMethod("Activate") is { } method && !method.IsNative)
            {
                var actVal = activator != null && !activator.IsDisposed
                    ? ZScriptValue.FromRef(GetOrWrapEntity(activator))
                    : ZScriptValue.Null;
                SafeInvoke(method, inst, actVal);
                return;
            }
        }

        target.Flags.ClearDormant();
    }

    public void DeActivateEntity(Entity target, Entity? activator)
    {
        if (!target.IsDisposed && target.Definition.ScriptClass != null && !target.Definition.ScriptClass.IsNative)
        {
            var inst = GetOrWrapEntity(target);
            if (inst.Class.FindMethod("DeActivate") is { } method && !method.IsNative)
            {
                var actVal = activator != null && !activator.IsDisposed
                    ? ZScriptValue.FromRef(GetOrWrapEntity(activator))
                    : ZScriptValue.Null;
                SafeInvoke(method, inst, actVal);
                return;
            }
        }

        target.Flags.SetDormant();
    }

    public void OnEntityCreated(Entity entity)
    {
        if (entity.Definition.ScriptClass != null && !entity.Definition.ScriptClass.IsNative)
        {
            var inst = GetOrWrapEntity(entity);
            bool invokeBegin = entity.Definition.HasScriptBeginPlay || entity.Definition.HasScriptRandomSpawnerLogic;
            bool invokePostBegin = entity.Definition.HasScriptPostBeginPlay || entity.Definition.HasScriptRandomSpawnerLogic;
            if (!entity.IsDisposed && invokeBegin && inst.Class.FindMethod("BeginPlay") is { } bp)
                SafeInvoke(bp, inst);
            if (!entity.IsDisposed && invokePostBegin && inst.Class.FindMethod("PostBeginPlay") is { } pbp)
                SafeInvoke(pbp, inst);
        }

        if (!entity.IsDisposed && Events.HasHandlers)
            Events.OnWorldThingSpawned(entity);
    }

    public void OnEntityStatNumChanged(ZScriptThinker thinker, int oldStat, int newStat)
    {
        if (oldStat == newStat)
            return;
        if (oldStat != ZScriptThinker.StatDefault &&
            (uint)oldStat < (uint)m_customStatBuckets.Length &&
            m_customStatBuckets[oldStat] is { } oldBucket)
        {
            oldBucket.DeadCount++;
            if (!thinker.IsDestroyed && oldBucket.LiveCount > 0)
                oldBucket.LiveCount--;
        }
        if ((uint)newStat >= (uint)m_customStatBuckets.Length || newStat == ZScriptThinker.StatDefault)
            return;
        var bucket = m_customStatBuckets[newStat] ??= new ZScriptCustomStatBucket();
        bucket.CompactIfNeeded(newStat);
        bucket.Items.Add(thinker);
        if (!thinker.IsDestroyed)
            bucket.LiveCount++;
    }

    public ZScriptCustomStatBucket? GetCustomStatBucket(int statNum) =>
        (uint)statNum < (uint)m_customStatBuckets.Length ? m_customStatBuckets[statNum] : null;

    public void OnEntityDestroyed(Entity entity)
    {
        if (entity is Player destroyedPlayer)
            m_playerInventoryProxies.Remove(destroyedPlayer.Id);
        UnregisterTickQuiescentEntity(entity);
        entity.ScriptTickQuiescent = false;
        entity.ScriptTickSkipsSuperTick = false;
        entity.HasTickQuiescentInventory = false;
        entity.VisualOnlyScriptInventoryCount = 0;
        if (entity.ScriptInstance != null)
            entity.ScriptInstance.IsTickQuiescent = false;

        if (Events.HasHandlers)
            Events.OnWorldThingDestroyed(entity);

        if (entity.ScriptInstance != null)
        {
            if (!entity.IsDisposed && entity.Definition != null && entity.Definition.HasScriptOnDestroy &&
                entity.ScriptInstance.Class.FindMethod("OnDestroy") is { } od)
            {
                SafeInvoke(od, entity.ScriptInstance);
            }
            if (entity.ScriptInstance is ZScriptThinker destroyedThinker &&
                !destroyedThinker.IsDestroyed &&
                destroyedThinker.StatNum != ZScriptThinker.StatDefault &&
                (uint)destroyedThinker.StatNum < (uint)m_customStatBuckets.Length &&
                m_customStatBuckets[destroyedThinker.StatNum] is { } bucket)
            {
                bucket.DeadCount++;
                if (bucket.LiveCount > 0)
                    bucket.LiveCount--;
            }
            entity.ScriptInstance.IsDestroyed = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldProbeAndAdvanceCooldown(ref byte probeState)
    {
        int cooldown = probeState & 0x3F;
        if (cooldown > 0)
        {
            probeState = (byte)((probeState & 0xC0) | (cooldown - 1));
            return false;
        }
        return true;
    }

    private uint m_probeStagger;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordProbeFailure(ref byte probeState)
    {
        int strikes = (probeState >> 6) & 0x3;
        if (strikes < 3) strikes++;
        // Stagger steady-state probe cooldowns across [32..63] ticks so entities restored together
        // on savegame load never re-probe in lockstep on the same tick.
        int nextCooldown = strikes == 1 ? 0 : (strikes == 2 ? 3 : 32 + (int)(m_probeStagger++ & 31u));
        probeState = (byte)((strikes << 6) | nextCooldown);
    }

    public void TickEntity(Entity entity)
    {
        if (!entity.Definition.HasScriptTickOverride || entity.ScriptTickQuiescent)
            return;

        var inst = GetOrWrapEntity(entity);
        var tickMethod = entity.Definition.ScriptTickMethod ??= inst.Class.FindMethod("Tick");
        if (tickMethod == null)
            return;

        bool isStationary = entity.Velocity.X == 0 && entity.Velocity.Y == 0 && entity.Velocity.Z == 0;
        bool isGroundedOrFloat = entity.OnGround || entity.Flags.NoGravity();
        bool isStoppedAtRest = isStationary &&
            entity.FrameState.CurrentTick == -1 &&
            isGroundedOrFloat;
        bool isTimedAtRest = isStationary &&
            !entity.Flags.Missile() &&
            entity.FrameState.CurrentTick > 1 &&
            isGroundedOrFloat;
        bool isStaticLoopAtRest = isStationary &&
            !entity.Flags.Missile() &&
            (isGroundedOrFloat || entity.PrevPosition == entity.Position) &&
            WorldBase.IsStaticSelfLoopFrame(entity);
        bool eligibleForProbe = !entity.IsPlayer && isStationary &&
            ((!entity.Flags.Missile() && entity.Target() == null && !entity.IsDead()) ||
             isStoppedAtRest || isTimedAtRest || isStaticLoopAtRest);
        bool canProbe = eligibleForProbe && Vm.CallDepth == 0 && !Vm.TraceTickPurity &&
            ShouldProbeAndAdvanceCooldown(ref entity.ScriptTickProbeCooldown);
        if (!canProbe)
        {
            SafeInvokeVoidNoArgs(tickMethod, inst);
            return;
        }

        Vm.TraceTickPurity = true;
        Vm.TraceImpure = false;
        Vm.TraceReadCurState = false;
        Vm.TraceReadPosition = false;
        Vm.TraceReadInventory = false;
        Vm.TraceSuperTickCalls = 0;
        Vm.TraceSelfEntity = entity;
        Vm.TraceWatchedChild = null;
        Vm.TraceReadEventHandler = null;
        Vm.TraceSelfObject = inst;
        Vm.ClearTraceCVarReads();

        bool pureSuperOnly = false;
        bool skipsSuperTick = false;
        bool readCurState = false;
        bool readPosition = false;
        bool readInventory = false;
        Entity? watchedChild = null;
        ZScriptObject? readEventHandler = null;
        try
        {
            SafeInvokeVoidNoArgs(tickMethod, inst);
            bool postStationary = !entity.IsDisposed &&
                entity.Velocity.X == 0 && entity.Velocity.Y == 0 && entity.Velocity.Z == 0;
            bool postGrounded = postStationary &&
                (entity.OnGround || entity.Flags.NoGravity());
            bool postStoppedAtRest = postGrounded && entity.FrameState.CurrentTick == -1;
            bool postTimedAtRest = postGrounded && !entity.Flags.Missile() && entity.FrameState.CurrentTick > 1;
            bool postStaticLoopAtRest = postGrounded && !entity.Flags.Missile() && WorldBase.IsStaticSelfLoopFrame(entity);
            bool postSkipsSuperAtRest = Vm.TraceSuperTickCalls == 0 && postStationary &&
                !entity.Flags.Missile() && entity.PrevPosition == entity.Position &&
                (entity.FrameState.CurrentTick == -1 || WorldBase.IsStaticSelfLoopFrame(entity));
            bool validSuperCalls = Vm.TraceSuperTickCalls == 1 || postSkipsSuperAtRest;
            bool validPostState = (entity.Target() == null && !entity.IsDead()) || postStoppedAtRest || postTimedAtRest || postStaticLoopAtRest || postSkipsSuperAtRest;
            if (!Vm.TraceImpure && validSuperCalls && validPostState &&
                !entity.IsDisposed && !inst.IsDestroyed)
            {
                watchedChild = Vm.TraceWatchedChild;
                readEventHandler = Vm.TraceReadEventHandler;
                if (watchedChild == null ||
                    (!watchedChild.IsDisposed &&
                     (watchedChild.ScriptTickQuiescentWatcher == null || ReferenceEquals(watchedChild.ScriptTickQuiescentWatcher, entity))))
                {
                    pureSuperOnly = true;
                    skipsSuperTick = Vm.TraceSuperTickCalls == 0;
                    readCurState = Vm.TraceReadCurState;
                    readPosition = Vm.TraceReadPosition;
                    readInventory = Vm.TraceReadInventory;
                    Vm.CommitTraceCVarReaders(isCheckReplacement: false, isIdleLook: false, ref m_anyQuiescentMissedCVarLookup);
                }
            }
        }
        finally
        {
            Vm.TraceTickPurity = false;
            Vm.TraceSelfEntity = null;
            Vm.TraceWatchedChild = null;
            Vm.TraceReadEventHandler = null;
            Vm.TraceSelfObject = null;
            Vm.ClearTraceCVarReads();
        }

        if (pureSuperOnly)
        {
            if (watchedChild != null)
                watchedChild.ScriptTickQuiescentWatcher = entity;
            if (readEventHandler != null)
                readEventHandler.HasQuiescentFieldReaders = true;
            entity.ScriptTickProbeCooldown = 0;
            entity.ScriptTickQuiescent = true;
            entity.ScriptTickSkipsSuperTick = skipsSuperTick;
            entity.ScriptTickReadsCurState = readCurState;
            entity.ScriptTickReadsPosition = readPosition;
            entity.ScriptTickReadsInventory = readInventory;
            inst.IsTickQuiescent = true;
            RegisterTickQuiescentEntity(entity);
        }
        else if (!entity.IsDisposed)
        {
            RecordProbeFailure(ref entity.ScriptTickProbeCooldown);
        }
    }

    private void RegisterTickQuiescentEntity(Entity entity)
    {
        if (entity.TickQuiescentListIndex >= 0 || entity.IsDisposed)
            return;
        entity.TickQuiescentListIndex = m_tickQuiescentEntities.Count;
        m_tickQuiescentEntities.Add(entity);
    }

    private void UnregisterTickQuiescentEntity(Entity entity)
    {
        int idx = entity.TickQuiescentListIndex;
        if (idx < 0)
            return;
        int last = m_tickQuiescentEntities.Count - 1;
        if ((uint)idx <= (uint)last && ReferenceEquals(m_tickQuiescentEntities[idx], entity))
        {
            if (idx != last)
            {
                var moved = m_tickQuiescentEntities[last];
                m_tickQuiescentEntities[idx] = moved;
                moved.TickQuiescentListIndex = idx;
            }
            m_tickQuiescentEntities.RemoveAt(last);
        }
        entity.TickQuiescentListIndex = -1;
    }

    private static void RecomputeHasTickQuiescentInventory(Entity entity)
    {
        bool any = false;
        var inv = entity.ScriptInventory;
        if (inv != null)
        {
            for (int i = 0; i < inv.Count; i++)
            {
                if (!inv[i].IsDestroyed && inv[i].IsTickQuiescent)
                {
                    any = true;
                    break;
                }
            }
        }
        entity.HasTickQuiescentInventory = any;
    }

    private void WakeTickQuiescentObject(ZScriptObject obj)
    {
        if (!obj.IsTickQuiescent && !obj.IsVisualOrientationOnly)
            return;

        bool wasTickQuiescent = obj.IsTickQuiescent;
        bool wasVisualOnly = obj.IsVisualOrientationOnly;
        obj.IsTickQuiescent = false;
        obj.IsVisualOrientationOnly = false;
        if (obj.NativeHost is Entity ent)
        {
            if (ReferenceEquals(ent.ScriptInstance, obj))
            {
                ent.ScriptTickQuiescent = false;
                ent.ScriptTickSkipsSuperTick = false;
            }
            if (!ent.ScriptTickQuiescent && !ent.HasTickQuiescentInventory && ent.VisualOnlyScriptInventoryCount == 0)
                UnregisterTickQuiescentEntity(ent);
            if (!ent.IsDisposed)
                ent.WakeForTick();
            return;
        }

        if (obj.NativeHost is ZScriptAttachedInventory att && att.Owner is { IsDisposed: false } owner)
        {
            if (wasTickQuiescent && !obj.IsDestroyed && IsTickingInventory(obj.Class))
                owner.TickingScriptInventoryCount++;
            if (wasVisualOnly && owner.VisualOnlyScriptInventoryCount > 0)
                owner.VisualOnlyScriptInventoryCount--;
            RecomputeHasTickQuiescentInventory(owner);
            if (!owner.ScriptTickQuiescent && !owner.HasTickQuiescentInventory && owner.VisualOnlyScriptInventoryCount == 0)
                UnregisterTickQuiescentEntity(owner);
            owner.WakeForTick();
        }
    }

    private void WakeTickQuiescenceForInventoryChange(Entity target, ZScriptObject? changedItem = null)
    {
        if (changedItem != null && (changedItem.IsTickQuiescent || changedItem.IsVisualOrientationOnly))
            WakeTickQuiescentObject(changedItem);
        bool wakeScript = target.ScriptTickQuiescent && target.ScriptTickReadsInventory;
        bool wakeInv = (target.HasTickQuiescentInventory || target.VisualOnlyScriptInventoryCount > 0) && target.InvTickReadsInventory;
        if (wakeScript || wakeInv)
            WakeEntityTickQuiescence(target, wakeForTick: true, wakeScript: wakeScript, wakeInv: wakeInv);
        if (target.IsInIdleLookSleep)
            target.WakeForTick();
        if (target.MasterChildHead != null)
            target.WakeSleepingMasterChildren();
    }

    /// <summary>
    /// Verifies that every 0-tic ZScript action in an off-screen monster's idle A_Look cycle
    /// (e.g. `{ bNoPain = false; A_SetRoll(0); }` or `PB_SetHeight(76)`) is a 100% pure no-op
    /// on the entity's current state before allowing the entity to park in IdleLookSleep.
    /// </summary>
    internal bool AreIdleScriptFramesIdempotent(Entity entity, EntityFrame[] scriptFrames)
    {
        if (entity.IsDisposed || Vm.CallDepth != 0 || Vm.TraceTickPurity)
            return false;

        var inst = GetOrWrapEntity(entity);
        int beforeFrameIdx = entity.FrameState.FrameIndex;
        Vm.TraceTickPurity = true;
        Vm.TraceImpure = false;
        Vm.TraceReadCurState = false;
        Vm.TraceReadPosition = false;
        Vm.TraceReadInventory = false;
        Vm.TraceSuperTickCalls = 0;
        Vm.TraceSelfEntity = entity;
        Vm.TraceWatchedChild = null;
        Vm.TraceSelfObject = inst;
        Vm.ClearTraceCVarReads();
        try
        {
            for (int i = 0; i < scriptFrames.Length; i++)
            {
                var frame = scriptFrames[i];
                EntityFrame? jumpTarget = frame.ScriptAction != null
                    ? ExecuteStateAction(entity, frame.ScriptAction, null, stateFrameIndex: frame.MasterFrameIndex)
                    : ExecuteDecorateScriptMethod(entity, frame.ScriptActionMethod!, frame.Args, null, stateFrameIndex: frame.MasterFrameIndex);
                if (Vm.TraceImpure || jumpTarget != null || entity.IsDisposed || inst.IsDestroyed ||
                    entity.FrameState.FrameIndex != beforeFrameIdx)
                    return false;
            }
            Vm.CommitTraceCVarReaders(isCheckReplacement: false, isIdleLook: true, ref m_anyIdleLookMissedCVarLookup);
            return true;
        }
        finally
        {
            Vm.TraceTickPurity = false;
            Vm.TraceSelfEntity = null;
            Vm.TraceWatchedChild = null;
            Vm.TraceSelfObject = null;
            Vm.ClearTraceCVarReads();
        }
    }

    public void WakeEntityTickQuiescence(Entity entity, bool wakeForTick = true, bool wakeScript = true, bool wakeInv = true)
    {
        bool wokeAny = false;
        if (wakeScript && entity.ScriptTickQuiescent)
        {
            entity.ScriptTickQuiescent = false;
            entity.ScriptTickSkipsSuperTick = false;
            entity.ScriptTickReadsCurState = false;
            entity.ScriptTickReadsPosition = false;
            entity.ScriptTickReadsInventory = false;
            if (entity.ScriptInstance != null)
                entity.ScriptInstance.IsTickQuiescent = false;
            wokeAny = true;
        }

        if (wakeInv && (entity.HasTickQuiescentInventory || entity.VisualOnlyScriptInventoryCount > 0))
        {
            entity.HasTickQuiescentInventory = false;
            entity.VisualOnlyScriptInventoryCount = 0;
            entity.InvTickReadsCurState = false;
            entity.InvTickReadsPosition = false;
            entity.InvTickReadsInventory = false;
            var inv = entity.ScriptInventory;
            if (inv != null)
            {
                for (int i = 0; i < inv.Count; i++)
                {
                    var item = inv[i];
                    item.IsVisualOrientationOnly = false;
                    if (!item.IsTickQuiescent)
                        continue;
                    item.IsTickQuiescent = false;
                    if (!item.IsDestroyed && IsTickingInventory(item.Class))
                        entity.TickingScriptInventoryCount++;
                }
            }
            wokeAny = true;
        }

        if (wokeAny)
        {
            if (!entity.ScriptTickQuiescent && !entity.HasTickQuiescentInventory && entity.VisualOnlyScriptInventoryCount == 0)
                UnregisterTickQuiescentEntity(entity);
            if (wakeForTick && !entity.IsDisposed)
                entity.WakeForTick();
        }
    }

    public void WakeAllTickQuiescentEntities()
    {
        while (m_tickQuiescentEntities.Count > 0)
        {
            int last = m_tickQuiescentEntities.Count - 1;
            var ent = m_tickQuiescentEntities[last];
            m_tickQuiescentEntities.RemoveAt(last);
            ent.TickQuiescentListIndex = -1;
            WakeEntityTickQuiescence(ent, wakeForTick: true);
        }
    }

    public int EvaluateDamageFunction(Entity entity, VmFunction damageFunc)
    {
        var inst = GetOrWrapEntity(entity);
        try
        {
            var ret = Vm.InvokeFunction(damageFunc, inst, ReadOnlySpan<ZScriptValue>.Empty);
            return Math.Max(0, ret.AsInt());
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript DamageFunction abort on '{entity.Definition.Name}': {ex.Message}");
            return 0;
        }
    }

    public EntityFrame? ExecuteStateAction(Entity entity, VmFunction scriptAction, ZScriptObject? invoker = null, int? stateFrameIndex = null) =>
        ExecuteStateAction(entity, scriptAction, invoker, stateFrameIndex, out _);

    public EntityFrame? ExecuteStateAction(Entity entity, VmFunction scriptAction, ZScriptObject? invoker, int? stateFrameIndex, out bool? boolReturn)
    {
        boolReturn = null;
        var inst = GetOrWrapEntity(entity);
        var prevPendingJump = Vm.PendingStateJump;
        int prevFrameIdx = Vm.CurrentStateFrameIndex;
        Vm.PendingStateJump = null;
        Vm.CurrentStateFrameIndex = stateFrameIndex ?? -1;
        try
        {
            // Pass explicit (invoker ?? inst) so a re-entrant state action (e.g. a monster's Death state
            // triggered synchronously inside a weapon's A_GloryPunch/A_FireBullets) never inherits the
            // outer weapon as CurrentInvoker or jumps into the weapon's state table!
            var ret = Vm.InvokeFunction(scriptAction, inst, ReadOnlySpan<ZScriptValue>.Empty, invoker ?? inst);
            if (ret.Kind == ZScriptRegKind.Ref && ret.RefVal is EntityFrame targetFrame)
                return targetFrame;
            if (ret.Kind == ZScriptRegKind.Int)
                boolReturn = ret.IntVal != 0;
            if (Vm.PendingStateJump is EntityFrame pendingFrame)
                return pendingFrame;
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript state action abort on '{entity.Definition.Name}': {ex.Message}");
        }
        finally
        {
            Vm.PendingStateJump = prevPendingJump;
            Vm.CurrentStateFrameIndex = prevFrameIdx;
        }
        return null;
    }

    public EntityFrame? ExecuteDecorateScriptMethod(
        Entity entity,
        ZScriptMethodInfo method,
        FrameArgs args,
        ZScriptObject? invoker = null,
        int? stateFrameIndex = null)
    {
        var ret = EvaluateDecorateScriptMethod(entity, method, args, invoker, stateFrameIndex, out var pendingJump);
        if (ret.Kind == ZScriptRegKind.Ref && ret.RefVal is EntityFrame targetFrame)
            return targetFrame;
        return pendingJump;
    }

    [InlineArray(16)]
    private struct DecorateCallArgBuffer
    {
        private ZScriptValue _element0;
    }

    public ZScriptValue EvaluateDecorateScriptMethod(
        Entity entity,
        ZScriptMethodInfo method,
        FrameArgs args,
        ZScriptObject? invoker,
        int? stateFrameIndex,
        out EntityFrame? pendingJump)
    {
        pendingJump = null;
        var inst = GetOrWrapEntity(entity);
        var receiver = method.IsStatic
            ? null
            : (method.IsAction ? inst : (invoker ?? inst));
        int paramCount = method.Parameters.Count;
        EntityFrame? stateFrame = stateFrameIndex.HasValue && (uint)stateFrameIndex.Value < (uint)WorldStatic.Frames.Count
            ? WorldStatic.Frames[stateFrameIndex.Value]
            : null;
        bool useFrameCache = stateFrame != null && ReferenceEquals(stateFrame.ScriptActionMethod, method) && ReferenceEquals(stateFrame.Args, args);

        DecorateCallArgBuffer stackBuf = default;
        ReadOnlySpan<ZScriptValue> callArgs = ((Span<ZScriptValue>)stackBuf)[..Math.Min(paramCount, 16)];
        if (paramCount == 0)
        {
            callArgs = ReadOnlySpan<ZScriptValue>.Empty;
        }
        else if (useFrameCache && ReferenceEquals(stateFrame!.CachedDecorateArgsProgram, Program) && !stateFrame.CachedDecorateArgsDynamic && stateFrame.CachedDecorateScriptArgs != null)
        {
            callArgs = stateFrame.CachedDecorateScriptArgs;
        }
        else
        {
            Span<ZScriptValue> buf = paramCount <= 16 ? ((Span<ZScriptValue>)stackBuf)[..paramCount] : new ZScriptValue[paramCount];
            bool allConst = useFrameCache;
            for (int i = 0; i < paramCount; i++)
            {
                var p = method.Parameters[i];
                if (i < args.Count)
                {
                    if (allConst && !IsConstantFrameArg(args, i, p.Type))
                        allConst = false;
                    buf[i] = ConvertFrameArgToZScriptValue(entity, args, i, p.Type);
                }
                else if (p.DefaultValue.HasValue)
                {
                    buf[i] = CoerceDefaultValueToZScriptValue(p.DefaultValue.Value, p.Type);
                }
                else
                {
                    buf[i] = p.Type.RegKind switch
                    {
                        ZScriptRegKind.Float => ZScriptValue.FromFloat(0.0),
                        ZScriptRegKind.String => ZScriptValue.FromString(string.Empty),
                        ZScriptRegKind.Ref => ZScriptValue.Null,
                        _ => ZScriptValue.Zero
                    };
                }
            }

            if (useFrameCache)
            {
                stateFrame!.CachedDecorateArgsProgram = Program;
                if (allConst)
                {
                    var cached = buf.ToArray();
                    stateFrame.CachedDecorateScriptArgs = cached;
                    stateFrame.CachedDecorateArgsDynamic = false;
                    callArgs = cached;
                }
                else
                {
                    stateFrame.CachedDecorateScriptArgs = null;
                    stateFrame.CachedDecorateArgsDynamic = true;
                    callArgs = buf;
                }
            }
            else
            {
                callArgs = buf;
            }
        }

        var prevPendingJump = Vm.PendingStateJump;
        int prevFrameIdx = Vm.CurrentStateFrameIndex;
        Vm.PendingStateJump = null;
        Vm.CurrentStateFrameIndex = stateFrameIndex ?? -1;
        try
        {
            var ret = Vm.InvokeMethod(method, receiver, callArgs, invoker ?? inst);
            pendingJump = Vm.PendingStateJump as EntityFrame;
            return ret;
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript DECORATE-bridge call '{method.Owner.Name}.{method.Name}' abort on '{entity.Definition.Name}': {ex.Message}");
        }
        finally
        {
            Vm.PendingStateJump = prevPendingJump;
            Vm.CurrentStateFrameIndex = prevFrameIdx;
        }
        return ZScriptValue.Zero;
    }

    private static bool IsConstantFrameArg(FrameArgs args, int index, ZScriptType targetType)
    {
        if (targetType.Kind == ZScriptTypeKind.State)
            return false;
        object val = args.Values[index];
        return targetType.Kind switch
        {
            ZScriptTypeKind.String or ZScriptTypeKind.Name or ZScriptTypeKind.StateLabel or ZScriptTypeKind.Sound or ZScriptTypeKind.ClassRef => true,
            ZScriptTypeKind.Bool or ZScriptTypeKind.Int or ZScriptTypeKind.UInt or ZScriptTypeKind.Color or ZScriptTypeKind.Double =>
                val is int or double,
            _ => val is int or double
        };
    }

    private ZScriptValue CoerceDefaultValueToZScriptValue(ZScriptValue val, ZScriptType targetType)
    {
        switch (targetType.Kind)
        {
            case ZScriptTypeKind.Name:
            case ZScriptTypeKind.StateLabel:
            case ZScriptTypeKind.Sound:
                if (val.Kind == ZScriptRegKind.String)
                    return ZScriptValue.FromInt(Program.Names.Intern(val.StringVal));
                if (val.Kind == ZScriptRegKind.Ref)
                    return val.RefVal is ZScriptClass clsRef ? ZScriptValue.FromInt(Program.Names.Intern(clsRef.Name)) : ZScriptValue.Zero;
                return ZScriptValue.FromInt(val.AsLong());

            case ZScriptTypeKind.Double:
                return ZScriptValue.FromFloat(val.AsDouble());

            case ZScriptTypeKind.Bool:
                return ZScriptValue.FromBool(val.AsBool());

            case ZScriptTypeKind.Color:
                if (val.Kind == ZScriptRegKind.String)
                    return ZScriptValue.FromInt(ZScriptColor.Parse(val.StringVal));
                return ZScriptValue.FromInt(val.AsLong());

            case ZScriptTypeKind.Int:
            case ZScriptTypeKind.UInt:
            case ZScriptTypeKind.Enum:
                if (val.Kind == ZScriptRegKind.String)
                    return ZScriptValue.FromInt(string.IsNullOrEmpty(val.StringVal) ? 0 : val.StringVal[0]);
                return ZScriptValue.FromInt(val.AsLong());

            case ZScriptTypeKind.String:
                if (val.Kind == ZScriptRegKind.String)
                    return val;
                if (val.Kind == ZScriptRegKind.Ref && val.RefVal == null)
                    return ZScriptValue.FromString(string.Empty);
                return ZScriptValue.FromString(val.AsString());

            case ZScriptTypeKind.ClassRef:
                if (val.Kind == ZScriptRegKind.Ref)
                {
                    if (val.RefVal is ZScriptClass existingCls &&
                        (targetType.ClassDef == null || existingCls.IsDescendantOf(targetType.ClassDef)))
                        return val;
                    return ZScriptValue.Null;
                }
                if (val.Kind == ZScriptRegKind.String && !string.IsNullOrEmpty(val.StringVal))
                {
                    var cls = Program.FindClass(val.StringVal) ?? ResolveDynamicActorClass(val.StringVal, targetType.ClassDef);
                    if (cls != null && targetType.ClassDef != null && !cls.IsDescendantOf(targetType.ClassDef))
                        cls = null;
                    return ZScriptValue.FromRef(cls);
                }
                if (val.Kind == ZScriptRegKind.Int && val.IntVal != 0)
                {
                    string nm = Program.Names.GetString((int)val.IntVal);
                    if (!string.IsNullOrEmpty(nm) && !nm.Equals("None", StringComparison.OrdinalIgnoreCase))
                    {
                        var cls = Program.FindClass(nm) ?? ResolveDynamicActorClass(nm, targetType.ClassDef);
                        if (cls != null && targetType.ClassDef != null && !cls.IsDescendantOf(targetType.ClassDef))
                            cls = null;
                        return ZScriptValue.FromRef(cls);
                    }
                }
                return ZScriptValue.Null;

            default:
                return targetType.RegKind switch
                {
                    ZScriptRegKind.Float => ZScriptValue.FromFloat(val.AsDouble()),
                    ZScriptRegKind.Int => ZScriptValue.FromInt(val.AsLong()),
                    ZScriptRegKind.String => ZScriptValue.FromString(val.AsString()),
                    ZScriptRegKind.Ref => val.Kind == ZScriptRegKind.Ref ? val : ZScriptValue.Null,
                    _ => val
                };
        }
    }

    private ZScriptValue ConvertFrameArgToZScriptValue(Entity entity, FrameArgs args, int index, ZScriptType targetType)
    {
        switch (targetType.Kind)
        {
            case ZScriptTypeKind.String:
                return ZScriptValue.FromString(args.GetString(index));
            case ZScriptTypeKind.Name:
            case ZScriptTypeKind.StateLabel:
            case ZScriptTypeKind.Sound:
            {
                string s = args.GetString(index);
                return ZScriptValue.FromInt(Program.Names.Intern(s));
            }
            case ZScriptTypeKind.Bool:
                return ZScriptValue.FromBool(args.EvalDouble(index, entity, 0.0) != 0.0);
            case ZScriptTypeKind.Double:
                return ZScriptValue.FromFloat(args.EvalDouble(index, entity, 0.0));
            case ZScriptTypeKind.Int:
            case ZScriptTypeKind.UInt:
            case ZScriptTypeKind.Color:
                return ZScriptValue.FromInt(args.EvalInt(index, entity, 0));
            case ZScriptTypeKind.ClassRef:
            {
                string clsName = args.GetString(index);
                var cls = Program.FindClass(clsName) ?? ResolveDynamicActorClass(clsName, targetType.ClassDef);
                if (cls != null && targetType.ClassDef != null && !cls.IsDescendantOf(targetType.ClassDef))
                    cls = null;
                return ZScriptValue.FromRef(cls);
            }
            case ZScriptTypeKind.State:
            {
                string lbl = args.GetString(index);
                if (!string.IsNullOrEmpty(lbl) && entity.Definition.States.Labels.TryGetValue(lbl, out int fIdx) &&
                    fIdx >= 0 && fIdx < WorldStatic.Frames.Count)
                    return ZScriptValue.FromRef(WorldStatic.Frames[fIdx]);
                return ZScriptValue.Null;
            }
            default:
            {
                string s = args.GetString(index);
                if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d))
                    return ZScriptValue.FromFloat(d);
                return ZScriptValue.FromString(s);
            }
        }
    }

    public int ModifyDamage(Entity target, Entity? inflictor, Entity? source, int damage, string? damageType, int flags)
    {
        int current = damage;
        int dmgNameId = Program.Names.Intern(damageType ?? "Normal");
        ZScriptValue infVal = inflictor != null && !inflictor.IsDisposed ? ZScriptValue.FromRef(GetOrWrapEntity(inflictor)) : ZScriptValue.Null;
        ZScriptValue srcVal = source != null && !source.IsDisposed ? ZScriptValue.FromRef(GetOrWrapEntity(source)) : ZScriptValue.Null;

        // 1. Active ModifyDamage on attacker's ScriptInventory & active Powerups (passive: false)
        if (source != null && !source.IsDisposed)
        {
            if (source.ScriptInventory != null && source.ScriptInventory.Count > 0)
            {
                for (int i = source.ScriptInventory.Count - 1; i >= 0; i--)
                {
                    if (i >= source.ScriptInventory.Count) continue;
                    var item = source.ScriptInventory[i];
                    if (item.IsDestroyed || !item.Class.HasCustomModifyDamage) continue;
                    if (item.Class.FindMethod("ModifyDamage") is { } m)
                        current = InvokeModifyDamageItem(m, item, current, dmgNameId, passive: false, infVal, srcVal, flags);
                }
            }
            if (source is Player atkPlayer && atkPlayer.Inventory.Powerups.Count > 0)
            {
                var atkPowerups = atkPlayer.Inventory.Powerups;
                for (int i = atkPowerups.Count - 1; i >= 0; i--)
                {
                    if (i >= atkPowerups.Count) continue;
                    if (atkPowerups[i] is PowerupBase pb && pb.PowerupDefinition.ScriptClass is { HasCustomModifyDamage: true })
                    {
                        var inst = pb.EnsureScriptInstance(invokeInit: false);
                        if (inst != null && !inst.IsDestroyed && inst.Class.FindMethod("ModifyDamage") is { NativeImpl: null } m)
                            current = InvokeModifyDamageItem(m, inst, current, dmgNameId, passive: false, infVal, srcVal, flags);
                    }
                }
            }
        }

        // 2. Passive ModifyDamage and AbsorbDamage on target's ScriptInventory & active Powerups (passive: true)
        if (!target.IsDisposed)
        {
            if (target.ScriptInventory != null && target.ScriptInventory.Count > 0)
            {
                for (int i = target.ScriptInventory.Count - 1; i >= 0; i--)
                {
                    if (i >= target.ScriptInventory.Count) continue;
                    var item = target.ScriptInventory[i];
                    if (item.IsDestroyed) continue;
                    if (item.Class.HasCustomModifyDamage && item.Class.FindMethod("ModifyDamage") is { } m)
                        current = InvokeModifyDamageItem(m, item, current, dmgNameId, passive: true, infVal, srcVal, flags);
                    if (!item.IsDestroyed && item.Class.HasCustomAbsorbDamage && item.Class.FindMethod("AbsorbDamage") is { } ab)
                        current = InvokeAbsorbDamageItem(ab, item, current, dmgNameId, infVal, srcVal);
                }
            }
            if (target is Player tgtPlayer && tgtPlayer.Inventory.Powerups.Count > 0)
            {
                var tgtPowerups = tgtPlayer.Inventory.Powerups;
                for (int i = tgtPowerups.Count - 1; i >= 0; i--)
                {
                    if (i >= tgtPowerups.Count) continue;
                    if (tgtPowerups[i] is PowerupBase pb &&
                        pb.PowerupDefinition.ScriptClass is { } sc &&
                        (sc.HasCustomModifyDamage || sc.HasCustomAbsorbDamage))
                    {
                        var inst = pb.EnsureScriptInstance(invokeInit: false);
                        if (inst == null || inst.IsDestroyed) continue;
                        if (sc.HasCustomModifyDamage && inst.Class.FindMethod("ModifyDamage") is { NativeImpl: null } m)
                            current = InvokeModifyDamageItem(m, inst, current, dmgNameId, passive: true, infVal, srcVal, flags);
                        if (!inst.IsDestroyed && sc.HasCustomAbsorbDamage && inst.Class.FindMethod("AbsorbDamage") is { NativeImpl: null } ab)
                            current = InvokeAbsorbDamageItem(ab, inst, current, dmgNameId, infVal, srcVal);
                    }
                }
            }
        }

        return current;
    }

    private int InvokeModifyDamageItem(ZScriptMethodInfo method, ZScriptObject item, int damage, int dmgNameId, bool passive, ZScriptValue infVal, ZScriptValue srcVal, int flags)
    {
        ZScriptValue[] args =
        [
            ZScriptValue.FromInt(damage),
            ZScriptValue.FromInt(dmgNameId),
            ZScriptValue.FromInt(damage),
            ZScriptValue.FromBool(passive),
            infVal,
            srcVal,
            ZScriptValue.FromInt(flags)
        ];
        ZScriptValue[] results = new ZScriptValue[4];
        try
        {
            int rc = Vm.InvokeMethodMulti(method, item, args, results);
            return rc > 0 ? results[0].AsInt() : damage;
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript ModifyDamage abort in {item.Class.Name}: {ex.Message}");
            return damage;
        }
    }

    private int InvokeAbsorbDamageItem(ZScriptMethodInfo method, ZScriptObject item, int damage, int dmgNameId, ZScriptValue infVal, ZScriptValue srcVal)
    {
        ZScriptValue[] args =
        [
            ZScriptValue.FromInt(damage),
            ZScriptValue.FromInt(dmgNameId),
            ZScriptValue.FromInt(damage),
            infVal,
            srcVal
        ];
        ZScriptValue[] results = new ZScriptValue[4];
        try
        {
            int rc = Vm.InvokeMethodMulti(method, item, args, results);
            return rc > 0 ? results[0].AsInt() : damage;
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript AbsorbDamage abort in {item.Class.Name}: {ex.Message}");
            return damage;
        }
    }

    public bool IsInsideDamageMobj(Entity entity) => m_activeDamageMobjEntities.Contains(entity.Id);
    public bool IsInsideDie(Entity entity) => m_activeDieEntities.Contains(entity.Id);

    public bool TryInvokeDamageMobj(Entity target, Entity? inflictor, Entity? source, int damage, string? damageType, int flags, double angle, out int dealtDamage)
    {
        dealtDamage = damage;
        if (target.IsDisposed || !target.Definition.HasScriptDamageMobj || !m_activeDamageMobjEntities.Add(target.Id))
            return false;

        try
        {
            var inst = GetOrWrapEntity(target);
            if (inst.Class.FindMethod("DamageMobj") is not { } method || method.NativeImpl != null)
                return false;

            ZScriptValue[] args =
            [
                inflictor != null && !inflictor.IsDisposed ? ZScriptValue.FromRef(GetOrWrapEntity(inflictor)) : ZScriptValue.Null,
                source != null && !source.IsDisposed ? ZScriptValue.FromRef(GetOrWrapEntity(source)) : ZScriptValue.Null,
                ZScriptValue.FromInt(damage),
                ZScriptValue.FromInt(Program.Names.Intern(damageType ?? "Normal")),
                ZScriptValue.FromInt(flags),
                ZScriptValue.FromFloat(angle)
            ];
            dealtDamage = Vm.InvokeMethod(method, inst, args).AsInt();
            return true;
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript DamageMobj abort on '{target.Definition.Name}': {ex.Message}");
            return false;
        }
        finally
        {
            m_activeDamageMobjEntities.Remove(target.Id);
        }
    }

    public bool TryInvokeDie(Entity target, Entity? source, Entity? inflictor, int dmgFlags, string? meansOfDeath)
    {
        if (target.IsDisposed || !target.Definition.HasScriptDie || !m_activeDieEntities.Add(target.Id))
            return false;

        try
        {
            var inst = GetOrWrapEntity(target);
            if (inst.Class.FindMethod("Die") is not { } method || method.NativeImpl != null)
                return false;

            ZScriptValue[] args =
            [
                source != null && !source.IsDisposed ? ZScriptValue.FromRef(GetOrWrapEntity(source)) : ZScriptValue.Null,
                inflictor != null && !inflictor.IsDisposed ? ZScriptValue.FromRef(GetOrWrapEntity(inflictor)) : ZScriptValue.Null,
                ZScriptValue.FromInt(dmgFlags),
                ZScriptValue.FromInt(Program.Names.Intern(meansOfDeath ?? "Normal"))
            ];
            Vm.InvokeMethod(method, inst, args);
            return true;
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript Die abort on '{target.Definition.Name}': {ex.Message}");
            return false;
        }
        finally
        {
            m_activeDieEntities.Remove(target.Id);
        }
    }

    public bool InvokeCanCollideWith(Entity mover, Entity other)
    {
        if (mover.Definition.HasScriptCanCollideWith && !mover.IsDisposed && !other.IsDisposed)
        {
            var inst = GetOrWrapEntity(mover);
            if (inst.Class.FindMethod("CanCollideWith") is { } m && m.NativeImpl == null)
            {
                ZScriptValue[] args = [ZScriptValue.FromRef(GetOrWrapEntity(other)), ZScriptValue.FromBool(false)];
                if (!SafeInvokeReturnSpan(m, inst, args).AsBool())
                    return false;
            }
        }
        if (other.Definition.HasScriptCanCollideWith && !mover.IsDisposed && !other.IsDisposed)
        {
            var inst = GetOrWrapEntity(other);
            if (inst.Class.FindMethod("CanCollideWith") is { } m && m.NativeImpl == null)
            {
                ZScriptValue[] args = [ZScriptValue.FromRef(GetOrWrapEntity(mover)), ZScriptValue.FromBool(true)];
                if (!SafeInvokeReturnSpan(m, inst, args).AsBool())
                    return false;
            }
        }
        return true;
    }

    public int InvokeSpecialMissileHit(Entity missile, Entity victim)
    {
        if (missile.IsDisposed || victim.IsDisposed || !missile.Definition.HasScriptSpecialMissileHit)
            return -1;
        var inst = GetOrWrapEntity(missile);
        if (inst.Class.FindMethod("SpecialMissileHit") is { } m && m.NativeImpl == null)
            return SafeInvokeReturn(m, inst, ZScriptValue.FromRef(GetOrWrapEntity(victim))).AsInt();
        return -1;
    }

    public int InvokeSpecialBounceHit(Entity missile, Entity? bounceMobj, Helion.World.Geometry.Lines.Line? bounceLine, Helion.World.Geometry.Sectors.SectorPlane? bouncePlane, bool is3dFloor = false)
    {
        if (missile.IsDisposed || !missile.Definition.HasScriptSpecialBounceHit)
            return -1;
        var inst = GetOrWrapEntity(missile);
        if (inst.Class.FindMethod("SpecialBounceHit") is { } m && m.NativeImpl == null)
        {
            var mobjVal = bounceMobj != null && !bounceMobj.IsDisposed ? ZScriptValue.FromRef(GetOrWrapEntity(bounceMobj)) : ZScriptValue.Null;
            var lineVal = bounceLine != null ? ZScriptValue.FromRef(WrapLine(bounceLine)) : ZScriptValue.Null;
            var planeVal = bouncePlane != null ? ZScriptValue.FromRef(WrapSectorPlane(bouncePlane)) : ZScriptValue.Null;
            ZScriptValue[] args = m.Parameters.Count >= 4
                ? [mobjVal, lineVal, planeVal, ZScriptValue.FromBool(is3dFloor)]
                : [mobjVal, lineVal, planeVal];
            return SafeInvokeReturnSpan(m, inst, args).AsInt();
        }
        return -1;
    }

    public void InvokeTouch(Entity item, Entity toucher)
    {
        if (item.IsDisposed || toucher.IsDisposed || !item.Definition.HasScriptTouch)
            return;
        var inst = GetOrWrapEntity(item);
        if (inst.Class.FindMethod("Touch") is { } m && m.NativeImpl == null)
            SafeInvoke(m, inst, ZScriptValue.FromRef(GetOrWrapEntity(toucher)));
    }

    public bool InvokeUsed(Entity target, Entity user)
    {
        if (target.IsDisposed || user.IsDisposed || !target.Definition.HasScriptUsed)
            return false;
        var inst = GetOrWrapEntity(target);
        if (inst.Class.FindMethod("Used") is { } m && m.NativeImpl == null)
            return SafeInvokeReturn(m, inst, ZScriptValue.FromRef(GetOrWrapEntity(user))).AsBool();
        return false;
    }

    public bool InvokeCanRaise(Entity corpse)
    {
        if (corpse.IsDisposed || !corpse.Definition.HasScriptCanRaise)
            return true;
        var inst = GetOrWrapEntity(corpse);
        if (inst.Class.FindMethod("CanRaise") is { } m && m.NativeImpl == null)
            return SafeInvokeReturn(m, inst).AsBool();
        return true;
    }

    public void AttachWeaponScriptInventory(Player player, Weapon weapon)
    {
        if (player.IsDisposed || weapon.IsDetached)
            return;
        var wObj = WrapWeapon(weapon);
        if (wObj != null)
            AttachInventoryObjectToEntity(player, wObj);
    }

    public void AttachExistingPlayerWeapons(Player player)
    {
        if (player.IsDisposed)
            return;
        var owned = player.Inventory.Weapons.GetOwnedWeapons();
        for (int i = 0; i < owned.Count; i++)
        {
            var weapon = owned[i];
            if (!weapon.IsDetached && weapon.Definition.ScriptClass != null)
                AttachWeaponScriptInventory(player, weapon);
        }
    }

    public void QueueNetworkCommand(int player, string command, List<ZScriptValue> payload)
    {
        m_pendingNetworkCommands.Add((player, command, payload));
    }

    private void FlushPendingNetworkCommands()
    {
        if (m_pendingNetworkCommands.Count == 0)
            return;
        int count = m_pendingNetworkCommands.Count;
        var batch = new (int Player, string Command, List<ZScriptValue> Payload)[count];
        m_pendingNetworkCommands.CopyTo(batch, 0);
        m_pendingNetworkCommands.Clear();
        for (int i = 0; i < count; i++)
        {
            var item = batch[i];
            Events.OnNetworkCommand(item.Player, item.Command, item.Payload);
        }
    }

    public void TickWorldPre()
    {
        FlushPendingNetworkCommands();
        Events.OnWorldTick();
    }

    public void TickWorldPost()
    {
        bool currentFreeze = GlobalFreeze || World.Player?.Inventory.IsPowerupActive(PowerupType.TimeFreezer) == true;
        if (currentFreeze != m_lastObservedTickFreeze)
        {
            m_lastObservedTickFreeze = currentFreeze;
            if (m_tickQuiescentEntities.Count > 0)
                WakeAllTickQuiescentEntities();
        }

        // Scale default watchdog budget on large-map initialization / CVar-toggle passes where many attached
        // inventory tokens are active simultaneously (custom explicit InstructionLimit values are preserved).
        int prevLimit = Vm.InstructionLimit;
        bool scaled = prevLimit == ZScriptVm.DefaultInstructionLimit &&
            (m_totalActiveAttachedInventory > 8192 || World.EntityManager.EntityCount > 8192);
        if (scaled)
        {
            int count = Math.Max(m_totalActiveAttachedInventory, World.EntityManager.EntityCount);
            Vm.InstructionLimit = Math.Max(prevLimit, Math.Min(64_000_000, count * 512));
        }
        try
        {
            Thinkers.TickAll(Vm);
            if (VisualThinkers.Count > 0)
            {
                for (int i = VisualThinkers.Count - 1; i >= 0; i--)
                {
                    if (VisualThinkers[i].IsDestroyed)
                        VisualThinkers.RemoveAt(i);
                }
            }
        }
        finally
        {
            if (scaled)
                Vm.InstructionLimit = prevLimit;
        }
    }

    public void TickUi()
    {
        Events.OnUiTick();
        if (StatusBarObject != null && m_statusBarTickMethod != null)
            SafeInvoke(m_statusBarTickMethod, StatusBarObject);
    }

    public void TickWorld()
    {
        TickWorldPre();
        TickWorldPost();
        TickUi();
    }

    public void RenderUnderlay(IZScriptScreenDrawer drawer, ZScriptVec3 viewPos, double yawDeg, double pitchDeg, double rollDeg, double fracTic, Entity? camera)
    {
        LastScreenWidth = Math.Max(1, drawer.Width);
        LastScreenHeight = Math.Max(1, drawer.Height);
        LastStatusBarTop = drawer.StatusBarTop;

        if (!Events.HasRenderUnderlayHandlers)
            return;

        Vm.UiContext = drawer;
        try
        {
            Events.OnRenderUnderlay(viewPos, yawDeg, pitchDeg, rollDeg, fracTic, camera);
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript UI underlay abort: {ex.Message}");
        }
        finally
        {
            Vm.UiContext = null;
        }
    }

    public void RenderOverlay(IZScriptScreenDrawer drawer, ZScriptVec3 viewPos, double yawDeg, double pitchDeg, double rollDeg, double fracTic, Entity? camera, int hudState = 1)
    {
        LastScreenWidth = Math.Max(1, drawer.Width);
        LastScreenHeight = Math.Max(1, drawer.Height);
        LastStatusBarTop = drawer.StatusBarTop;

        if (!Events.HasRenderOverlayHandlers && m_statusBarDrawMethod == null)
            return;

        Vm.UiContext = drawer;
        try
        {
            if (Events.HasRenderOverlayHandlers)
                Events.OnRenderOverlay(viewPos, yawDeg, pitchDeg, rollDeg, fracTic, camera);
            if (StatusBarObject != null && m_statusBarDrawMethod != null)
            {
                m_statusBarDrawArgs[0] = ZScriptValue.FromInt(hudState);
                m_statusBarDrawArgs[1] = ZScriptValue.FromFloat(fracTic);
                Vm.InvokeMethod(m_statusBarDrawMethod, StatusBarObject, m_statusBarDrawArgs);
            }
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript UI overlay abort: {ex.Message}");
        }
        finally
        {
            Vm.UiContext = null;
        }
    }

    private void SafeInvokeVoidNoArgs(ZScriptMethodInfo method, ZScriptObject target)
    {
        try
        {
            Vm.InvokeVoidNoArgs(method, target);
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript VM abort in {method.Owner.Name}.{method.Name}: {ex.Message}");
        }
    }

    internal void SafeInvoke(ZScriptMethodInfo method, ZScriptObject target)
    {
        try
        {
            Vm.InvokeMethod(method, target, ReadOnlySpan<ZScriptValue>.Empty);
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript VM abort in {method.Owner.Name}.{method.Name}: {ex.Message}");
        }
    }

    private void SafeInvoke(ZScriptMethodInfo method, ZScriptObject target, ZScriptValue arg0)
    {
        try
        {
            Vm.InvokeMethod(method, target, MemoryMarshal.CreateReadOnlySpan(ref arg0, 1));
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript VM abort in {method.Owner.Name}.{method.Name}: {ex.Message}");
        }
    }

    private ZScriptValue SafeInvokeReturn(ZScriptMethodInfo method, ZScriptObject target)
    {
        try
        {
            return Vm.InvokeMethod(method, target, ReadOnlySpan<ZScriptValue>.Empty);
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript VM abort in {method.Owner.Name}.{method.Name}: {ex.Message}");
            return ZScriptValue.Zero;
        }
    }

    private ZScriptValue SafeInvokeReturn(ZScriptMethodInfo method, ZScriptObject target, ZScriptValue arg0)
    {
        try
        {
            return Vm.InvokeMethod(method, target, MemoryMarshal.CreateReadOnlySpan(ref arg0, 1));
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript VM abort in {method.Owner.Name}.{method.Name}: {ex.Message}");
            return ZScriptValue.Zero;
        }
    }

    private ZScriptValue SafeInvokeReturnSpan(ZScriptMethodInfo method, ZScriptObject target, ReadOnlySpan<ZScriptValue> args)
    {
        try
        {
            return Vm.InvokeMethod(method, target, args);
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript VM abort in {method.Owner.Name}.{method.Name}: {ex.Message}");
            return ZScriptValue.Zero;
        }
    }
}

public sealed class ZScriptPlayerAmmoProxy(Player owner, EntityDefinition? definition, string ammoName)
{
    public Player Owner { get; internal set; } = owner;
    public EntityDefinition? Definition { get; } = definition;
    public string AmmoName { get; } = ammoName;

    public int Amount => Owner.IsDisposed ? 0 : Owner.Inventory.CheckInventory(AmmoName);

    public void SetAmount(int amount)
    {
        if (Owner.IsDisposed)
            return;
        int clamped = Math.Max(0, amount);
        if (Definition != null)
        {
            if (clamped <= 0)
                Owner.Inventory.Remove(Definition.Name, int.MaxValue);
            else
                Owner.Inventory.SetOrAddExact(Definition, clamped);
        }
        else if (clamped <= 0)
        {
            Owner.Inventory.Remove(AmmoName, int.MaxValue);
        }
    }

    public int MaxAmount
    {
        get
        {
            if (Owner.IsDisposed)
                return 1;
            if (Definition != null)
            {
                int cap = Definition.IsType(Helion.World.Entities.Inventories.Inventory.AmmoClassName)
                    ? Owner.GetAmmoCapacity(Definition)
                    : Definition.Properties.Inventory.MaxAmount;
                return Math.Max(1, cap);
            }
            return Math.Max(1, Amount);
        }
    }
}
