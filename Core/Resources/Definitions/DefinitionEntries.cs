using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Helion.Dehacked;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Palettes;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Data;
using Helion.Resources.Definitions.Animdefs;
using Helion.Resources.Definitions.Boom;
using Helion.Resources.Definitions.Compatibility;
using Helion.Resources.Definitions.Decorate;
using Helion.Resources.Definitions.Fonts;
using Helion.Resources.Definitions.Id24;
using Helion.Resources.Definitions.Language;
using Helion.Resources.Definitions.Locks;
using Helion.Resources.Definitions.MapInfo;
using Helion.Resources.Definitions.MusInfo;
using Helion.Resources.Definitions.Retro;
using Helion.Resources.Definitions.SoundInfo;
using Helion.Resources.Definitions.StatusBar;
using Helion.Resources.Definitions.Texture;
using Helion.Resources.Definitions.Zdoom;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.IWad;
using Helion.Util.Configs.Components;
using Helion.Util.Container;
using Helion.Util.Extensions;
using Helion.Util.Parser;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Composer;
using Helion.ZScript.Bindings;
using Helion.ZScript.Compiler;
using Helion.ZScript.Runtime;
using NLog;
using static Helion.Util.Assertion.Assert;

namespace Helion.Resources.Definitions;

/// <summary>
/// All the text-based entries that have been parsed into usable data
/// structures.
/// </summary>
public class DefinitionEntries
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public readonly AnimatedDefinitions Animdefs = new();
    public readonly BoomAnimatedDefinition BoomAnimated = new();
    public readonly BoomSwitchDefinition BoomSwitches = new();
    public readonly CompatibilityDefinitions Compatibility = new();
    public readonly DecorateDefinitions Decorate;
    public readonly FontDefinitionCollection Fonts = new();
    public readonly ResourceTracker<TextureDefinition> Textures = new();
    public readonly SoundInfoDefinition SoundInfo = new();
    public readonly StatusBarDefinition StatusBarDefinition = new();
    public readonly LockDefinitions LockDefinitions = new();
    public readonly LanguageDefinition Language = new();
    public readonly MapInfoDefinition MapInfoDefinition = new();
    public readonly ConfigCompat ConfigCompatibility;
    public readonly EntityFrameTable EntityFrameTable = new();
    public readonly TexturesDefinition TexturesDef = new();
    public readonly Dictionary<string, Colormap> ColormapsLookup = [];
    public readonly List<Colormap> Colormaps = [];
    public readonly CompLevelDefinition CompLevelDefinition = new();
    public readonly OptionsDefinition OptionsDefinition = new();
    public readonly MusInfoDefinition MusInfoDefinition = new();
    public readonly Id24SkyDefinition Id24SkyDefinition = new();
    public readonly Id24TranslationDefinition Id24TranslationDefinition = new();
    public readonly Id24TrackInfoDefinition Id24TrackInfoDefinition = new();

    /// <inheritdoc cref="Id24.GameConfDefinition"/>
    public readonly GameConfDefinition GameConfDefinition = new();

    /// <inheritdoc cref="Zdoom.GameInfoDefinition"/>
    public readonly GameInfoDefinition GameInfoDefinition = new();

    /// <inheritdoc cref="Zdoom.GldefsDefinition"/>
    public readonly GldefsDefinition GldefsDefinition = new();

    public readonly CVarInfoDefinition CVarInfo = new();
    public readonly MenuDefDefinition MenuDef = new();
    public readonly KeyConfDefinition KeyConf = new();
    public readonly LoadAcsDefinition LoadAcs = new();
    public readonly SBarInfoDefinition SBarInfo = new();
    public readonly AltHudCfDefinition AltHudCf = new();
    public readonly VoxelDefDefinition VoxelDef = new();
    public readonly ModelDefDefinition ModelDef = new();
    public readonly DecalDefDefinition DecalDef = new();
    public readonly TerrainDefinition Terrain = new();
    public readonly TrnslateDefinition Trnslate = new();
    public readonly Dictionary<int, byte[]> DecorateTranslationTables = [];
    public readonly Dictionary<string, int> NamedTranslations = new(StringComparer.OrdinalIgnoreCase);
    public ZScriptCompiledProgram? ZScriptProgram { get; private set; }
    private readonly List<Entry> m_zscriptEntries = [];
    private readonly List<(string Source, string FileName)> m_extraZScriptSources = [];

    public void AddZScriptSource(string source, string fileName = "inline.zs") =>
        m_extraZScriptSources.Add((source, fileName));

    public RetroBrightmapsDefinition? RetroBrightmapsDefinition;

    public PnamesTextureXCollection PnamesTextureXCollection => m_pnamesTextureXCollection;
    public DehackedDefinition? DehackedDefinition { get; set; }
    public LookupArray<Colormap> BloodColorMaps => m_bloodColorMaps;

    private readonly Dictionary<string, Action<Entry>> m_entryNameToAction = new(StringComparer.OrdinalIgnoreCase);
    private readonly ArchiveCollection m_archiveCollection;
    private readonly Dictionary<string, Colormap> m_processedTranslationColormaps = [];
    private readonly Dictionary<Color, Colormap> m_levelSectorColormaps = [];
    private readonly PnamesTextureXCollection m_pnamesTextureXCollection = new();
    private readonly LookupArray<Colormap> m_bloodColorMaps = new();
    private readonly List<StatusBarLayoutDef> m_protectedStatusBars = [];
    private bool m_parseDehacked;
    private bool m_parseDecorate;
    private bool m_parseZDoomMapInfo;
    private bool m_parseLegacyMapInfo;
    private bool m_parseWeapons;

    private bool ShouldParseWeapons => m_parseWeapons || !ConfigCompatibility.PreferDehacked.Value.ToBool();

    /// <summary>
    /// Creates a definition entries data structure which has no tracked
    /// data.
    /// </summary>
    public DefinitionEntries(ArchiveCollection archiveCollection, ConfigCompat config)
    {
        m_archiveCollection = archiveCollection;
        ConfigCompatibility = config;
        Decorate = new DecorateDefinitions(archiveCollection);

        m_entryNameToAction["ANIMATED"] = entry => BoomAnimated.Parse(entry);
        m_entryNameToAction["SWITCHES"] = entry => BoomSwitches.Parse(entry);
        m_entryNameToAction["ANIMDEFS"] = entry => ParseEntry(ParseAnimDefs, entry);
        m_entryNameToAction["COMPATIBILITY"] = entry => Compatibility.AddDefinitions(entry);
        m_entryNameToAction["DECORATE"] = entry => ParseDecorate(entry);
        m_entryNameToAction["FONTS"] = entry => Fonts.AddFontDefinitions(entry);
        m_entryNameToAction["FONTDEFS"] = entry => Fonts.AddZDoomFontDefs(entry);
        m_entryNameToAction["SNDINFO"] = entry => ParseEntry(ParseSoundInfo, entry);
        m_entryNameToAction["LANGUAGE"] = entry => ParseEntry(ParseLanguage, entry);
        m_entryNameToAction["LANGUAGECOMPAT"] = entry => ParseEntry(ParseLanguageCompatibility, entry);
        m_entryNameToAction["MAPINFO"] = entry => ParseEntry(ParseMapInfo, entry);
        m_entryNameToAction["ZMAPINFO"] = entry => ParseEntry(ParseZMapInfo, entry);
        m_entryNameToAction["UMAPINFO"] = entry => ParseEntry(ParseUniversalMapInfo, entry);
        m_entryNameToAction["DEHACKED"] = entry => ParseEntry(ParseDehacked, entry);
        m_entryNameToAction["TEXTURES"] = entry =>
        {
            if (!entry.Path.FullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                ParseEntry(ParseTextures, entry);
        };
        m_entryNameToAction["COMPLVL"] = entry => ParseEntry(ParseCompLevel, entry);
        m_entryNameToAction["OPTIONS"] = OptionsDefinition.Parse;
        m_entryNameToAction["MUSINFO"] = entry => ParseEntry(ParseMusInfo, entry);
        m_entryNameToAction["SBARDEF"] = entry => ParseSBarDef(entry);
        m_entryNameToAction["SKYDEFS"] = Id24SkyDefinition.Parse;
        m_entryNameToAction["GAMECONF"] = GameConfDefinition.Parse;
        m_entryNameToAction["TRAKINFO"] = Id24TrackInfoDefinition.Parse;
        m_entryNameToAction["GAMEINFO"] = entry => ParseEntry(GameInfoDefinition.Parse, entry);
        m_entryNameToAction["GLDEFS"] = ParseGldefs;
        m_entryNameToAction["DOOMDEFS"] = ParseGldefs;
        m_entryNameToAction["BRGHTMPS"] = ParseRetroBrightmaps;
        m_entryNameToAction["ZSCRIPT"] = entry => m_zscriptEntries.Add(entry);
        m_entryNameToAction["CVARINFO"] = entry => CVarInfo.Parse(entry);
        m_entryNameToAction["MENUDEF"] = entry => MenuDef.Parse(entry);
        m_entryNameToAction["KEYCONF"] = entry => KeyConf.Parse(entry);
        m_entryNameToAction["LOADACS"] = entry => LoadAcs.Parse(entry);
        m_entryNameToAction["SBARINFO"] = entry => SBarInfo.Parse(entry);
        m_entryNameToAction["ALTHUDCF"] = entry => AltHudCf.Parse(entry);
        m_entryNameToAction["VOXELDEF"] = entry => VoxelDef.Parse(entry);
        m_entryNameToAction["MODELDEF"] = entry => ModelDef.Parse(entry, ResolveZScriptInclude);
        m_entryNameToAction["DECALDEF"] = entry => DecalDef.Parse(entry);
        m_entryNameToAction["TERRAIN"] = entry => Terrain.Parse(entry);
        m_entryNameToAction["TRNSLATE"] = entry => Trnslate.Parse(entry);
    }

    public void CompileZScript(EntityDefinitionComposer composer)
    {
        var compiler = new ZScriptCompiler(prog =>
        {
            ZScriptNativeRegistry.RegisterAll(prog);
            ZScriptNativeRegistry.RegisterCVarInfoGlobals(prog, CVarInfo);
        });

        // Compile built-in Helion ZScript stdlib first if present in Assets
        var builtIn = m_archiveCollection.FindEntryByPath("ZScript/zscript.zs");
        if (builtIn != null)
            compiler.AddSource(builtIn.ReadDataAsString(), builtIn.Path.FullPath, ResolveZScriptInclude);

        foreach (var entry in m_zscriptEntries)
        {
            // Skip duplicate if root zscript.zs was already compiled as built-in
            if (builtIn != null && entry == builtIn)
                continue;
            compiler.AddSource(entry.ReadDataAsString(), entry.Path.FullPath, ResolveZScriptInclude);
        }

        foreach (var (src, fileName) in m_extraZScriptSources)
            compiler.AddSource(src, fileName, ResolveZScriptInclude);

        ZScriptProgram = compiler.Compile();
        foreach (var diag in ZScriptProgram.Diagnostics)
        {
            if (diag.Severity == ZScriptDiagnosticSeverity.Error)
                Log.Error(diag.ToString());
            else
                Log.Warn(diag.ToString());
        }

        ZScriptEntityBridge.RegisterZScriptActors(ZScriptProgram, composer, EntityFrameTable, compiler);
    }

    public void FinalizeZScriptAfterDecorate(EntityDefinitionComposer composer)
    {
        if (ZScriptProgram != null)
            ZScriptEntityBridge.FinalizeZScriptAfterDecorate(ZScriptProgram, composer);
    }

    private string? ResolveZScriptInclude(string path)
    {
        var entry = m_archiveCollection.Entries.FindByPath(path);
        return entry?.ReadDataAsString();
    }

    private void ParseRetroBrightmaps(Entry entry)
    {
        RetroBrightmapsDefinition ??= new();
        RetroBrightmapsDefinition.Parse(entry.ReadDataAsString(), m_archiveCollection.IWadInfo.IWadBaseType);
    }

    public void ParseDehackedPatch(string data)
    {
        DehackedDefinition ??= new();
        DehackedDefinition.Parse(data);
    }

    public bool LoadMapInfo(Archive archive, string entryName)
    {
        if (!GetEntry(archive, entryName, out Entry? entry) || entry == null)
            return false;

        m_parseWeapons = true;
        ParseEntry(ParseMapInfo, entry);
        m_parseWeapons = false;
        return true;
    }

    public bool LoadDecorate(Archive archive, string entryName)
    {
        if (!GetEntry(archive, entryName, out Entry? entry) || entry == null)
            return false;

        Decorate.AddDecorateDefinitions(entry);
        return true;
    }

    private static bool GetEntry(Archive archive, string entryName, out Entry? entry)
    {
        if (entryName.Length == 0)
            entry = null;
        else
            entry = archive.Entries.FirstOrDefault(x => x.Path.FullPath.Equals(entryName, StringComparison.OrdinalIgnoreCase));

        if (entry == null)
        {
            Log.Error($"Failed to find resource {entryName}");
            return false;
        }

        return true;
    }

    private void ParseAnimDefs(string text) => Animdefs.Parse(text);
    private void ParseSoundInfo(string text) => SoundInfo.Parse(text);
    private void ParseLanguage(string text) => Language.Parse(text, m_archiveCollection.IWadInfo);
    private void ParseLanguageCompatibility(string text) => Language.ParseCompatibility(text);
    private void ParseCompLevel(string data) => CompLevelDefinition.Parse(data);
    private void ParseMusInfo(string text) => MusInfoDefinition.Parse(text);
    private void ParseGldefs(Entry entry) => GldefsDefinition.Parse(entry, m_archiveCollection.IWadInfo.IWadBaseType);

    private void ParseSBarDef(Entry entry)
    {
        try
        {
            StatusBarDefinition.Parse(entry.ReadDataAsString(), m_protectedStatusBars);

            if (entry.Parent == m_archiveCollection.Assets && m_protectedStatusBars.Count == 0)
            {
                AddProtectedStatusBarLayout(m_protectedStatusBars, StatusBarDefinition.MinimalLayoutName);
                AddProtectedStatusBarLayout(m_protectedStatusBars, StatusBarDefinition.DetailedLayoutName);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private void AddProtectedStatusBarLayout(List<StatusBarLayoutDef> layouts, string name)
    {
        if (StatusBarDefinition.TryGetLayoutByProtectedName(name, out var layout))
            layouts.Add(layout);
    }

    private void ParseZMapInfo(string text)
    {
        if (!m_parseZDoomMapInfo)
            return;

        MapInfoDefinition.Parse(m_archiveCollection, text, ShouldParseWeapons);
    }

    private void ParseUniversalMapInfo(string text)
    {
        if (m_parseZDoomMapInfo)
            return;

        MapInfoDefinition.ParseUniversalMapInfo(m_archiveCollection.IWadInfo.IWadBaseType, text);
    }

    private void ParseMapInfo(string text)
    {
        if (!m_parseLegacyMapInfo)
            return;

        MapInfoDefinition.Parse(m_archiveCollection, text, ShouldParseWeapons);
    }

    private void ParseTextures(string text)
    {
        int startIndex = TexturesDef.Textures.Count;
        TexturesDef.Parse(text);
        for (int i = startIndex; i < TexturesDef.Textures.Count; i++)
        {
            var texture = TexturesDef.Textures[i];
            Textures.Insert(texture.Name, texture.Namespace, texture);
        }
    }

    private void ParseDehacked(string text)
    {
        if (!m_parseDehacked)
            return;

        ParseDehackedPatch(text);
    }

    private void ParseDecorate(Entry entry)
    {
        if (!m_parseDecorate)
            return;

        Decorate.AddDecorateDefinitions(entry);
    }

    private static void ParseEntry(Action<string> parseAction, Entry entry)
    {
        string text = entry.ReadDataAsString();

        try
        {
            parseAction(text);
        }
        catch (ParserException e)
        {
            Log.Error($"Parse error in entry '{entry.Path.FullPath}':");
            var logMessages = e.LogToReadableMessage(text);
            foreach (var message in logMessages)
                Log.Error(message);
            // TODO this hard crashes with no dialog
            //throw;
        }
    }

    public void Track(Archive archive)
    {
        m_parseDecorate = true;
        m_parseDehacked = true;
        m_parseZDoomMapInfo = true;
        m_parseLegacyMapInfo = true;

        bool hasBoth = archive.AnyEntryByName("DEHACKED") && archive.AnyEntryByName("DECORATE");
        if (ConfigCompatibility.PreferDehacked.Value.ToBool() && hasBoth)
            m_parseDecorate = false;
        else if (!ConfigCompatibility.PreferDehacked.Value.ToBool() && hasBoth)
            m_parseDehacked = false;

        var ZMapInfo = archive.AnyEntryByName("ZMAPINFO");
        if(ZMapInfo)
            m_parseLegacyMapInfo = false;

        // Prioritize UMAPINFO when SKYDEFS is present since MAPINFO can conflict with SKYDEFS.
        bool skyDefs = archive.AnyEntryByName("SKYDEFS");
        bool UMapInfo = archive.AnyEntryByName("UMAPINFO");
        if (UMapInfo && skyDefs)
        {
            m_parseZDoomMapInfo = false;
            m_parseLegacyMapInfo = false;
        }

        if (UMapInfo && !ZMapInfo)
            m_parseZDoomMapInfo = false;

        foreach (var entry in archive.Entries)
        {
            if (TryGetDefinitionAction(entry, out var action))
                action(entry);
            if (entry.Namespace == ResourceNamespace.Colormaps)
                AddColormap(entry);
        }

        // Vanilla IWADS will have this set. If a PWAD is loaded this will get clear it.
        ConfigCompatibility.VanillaShortestTexture.Set(archive.IWadInfo.VanillaCompatibility);

        GldefsDefinition.AddAutoBrightmaps(archive);
    }

    private bool TryGetDefinitionAction(Entry entry, [NotNullWhen(true)] out Action<Entry>? action)
    {
        if (m_entryNameToAction.TryGetValue(entry.Path.Name, out action))
            return true;

        // ZDoom PK3 root definition lumps frequently carry both a suffix and an extension
        // (e.g., DECORATE.DemonRuneBaron.txt, modeldef.blood.txt, DECALDEF.Bloodsplatters.txt).
        if (!entry.Path.FullPath.Contains('/'))
        {
            int dot = entry.Path.Name.IndexOf('.');
            if (dot > 0 && m_entryNameToAction.TryGetValue(entry.Path.Name[..dot], out action))
                return true;
        }

        return false;
    }

    public void Finalize(ArchiveCollection archiveCollection)
    {
        // Pair each archive's TEXTURE1/2/3 with its own PNAMES (or the latest preceding archive's PNAMES),
        // matching UZDoom so a later archive with a partial/stray PNAMES.lmp and no TEXTUREx cannot corrupt IWAD walls.
        Pnames? activePnames = null;
        foreach (var archive in archiveCollection.AllArchives)
        {
            Entry? pnamesEntry = null;
            Entry? texture1Entry = null;
            Entry? texture2Entry = null;
            Entry? texture3Entry = null;

            foreach (var entry in archive.Entries)
            {
                string name = entry.Path.Name;
                if (name.EqualsIgnoreCase("PNAMES"))
                    pnamesEntry = entry;
                else if (name.EqualsIgnoreCase("TEXTURE1"))
                    texture1Entry = entry;
                else if (name.EqualsIgnoreCase("TEXTURE2"))
                    texture2Entry = entry;
                else if (name.EqualsIgnoreCase("TEXTURE3"))
                    texture3Entry = entry;
            }

            if (pnamesEntry != null)
            {
                var parsed = m_pnamesTextureXCollection.AddPnames(pnamesEntry);
                if (parsed != null)
                    activePnames = parsed;
            }

            if (activePnames != null)
            {
                if (texture1Entry != null)
                    m_pnamesTextureXCollection.AddTextureX(texture1Entry, activePnames);
                if (texture2Entry != null)
                    m_pnamesTextureXCollection.AddTextureX(texture2Entry, activePnames);
                if (texture3Entry != null)
                    m_pnamesTextureXCollection.AddTextureX(texture3Entry, activePnames);
            }
        }

        CreateImageDefinitionsFrom(archiveCollection, m_pnamesTextureXCollection);

        RetroBrightmapsDefinition?.CreateTextureBrightMaps(m_archiveCollection);
    }

    public void BuildTranslationColorMaps(DataEntries dataEntries)
    {
        var baseColorMap = dataEntries.Colormap;
        if (GetGameConfPlayerTranslations(out var playerColormaps))
        {
            var translatedColorMaps = new List<Colormap>(Colormaps.Count + playerColormaps.Length);
            foreach (var playerColormap in playerColormaps)
            {
                if (playerColormap == null)
                {
                    translatedColorMaps.Add(baseColorMap);
                    continue;
                }
                translatedColorMaps.Add(playerColormap);
            }
            translatedColorMaps.AddRange(Colormaps);
            Colormaps.Clear();
            Colormaps.AddRange(translatedColorMaps);
        }
        else
        {
            SetPlayerColorMaps(dataEntries, baseColorMap);
        }

        for (int i = 0; i < Colormaps.Count; i++)
            Colormaps[i].Index = i;

        SetGameConfTranslations();

        if (DehackedDefinition != null)
            SetEntityTranslations(DehackedDefinition);

        SetDecorateEntityTranslations(dataEntries);

        m_processedTranslationColormaps.Clear();
    }

    public void ClearLevelSectorColorMaps()
    {
        m_levelSectorColormaps.Clear();
    }

    private bool GetGameConfPlayerTranslations([NotNullWhen(true)] out Colormap?[]? colormaps)
    {
        var translations = GameConfDefinition?.Data?.PlayerTranslations;
        if (translations == null || translations.Length != 4)
        {
            colormaps = null;
            return false;
        }

        colormaps = new Colormap?[4];
        for (int i = 0; i < translations.Length; i++)
        {
            if (!TryParseTranslationEntryToColormap(translations[i], false, out var colormap))
                continue;
            colormaps[i] = colormap;
        }

        return true;
    }

    private void SetPlayerColorMaps(DataEntries dataEntries, Colormap baseColorMap)
    {
        if (m_archiveCollection.Data.ColormapData.Length == 0)
            return;

        var palette = dataEntries.Palette;
        var colormapBytes = m_archiveCollection.Data.ColormapData;
        int colorCount = (int)TranslateColor.Count;
        // First player colormap is default
        List<Colormap> translatedColormaps = new(Colormaps.Count + colorCount + 1)
        {
            baseColorMap
        };
        // Doom built 3 translation color maps that map green to gray, brown, and red
        for (int i = 0; i < colorCount; i++)
        {
            var colormap = Colormap.CreateTranslatedColormap(palette, colormapBytes, (TranslateColor)i);
            if (colormap == null)
            {
                Log.Error("Failed to create translation colormap.");
                continue;
            }
            translatedColormaps.Add(colormap);
        }

        // Translated player colormaps must be first
        translatedColormaps.AddRange(Colormaps);
        Colormaps.Clear();
        Colormaps.AddRange(translatedColormaps);

        if (DehackedDefinition != null && DehackedDefinition.HasBloodColor)
            CreateBloodColorMaps(palette, dataEntries.PaletteColorLookup, colormapBytes, DehackedDefinition.BloodColors);

        CreateBloodColorMaps(palette, dataEntries.PaletteColorLookup, colormapBytes, Decorate.BloodColors);
    }

    private void CreateBloodColorMaps(Palette palette, PaletteColorLookup paletteColorLookup, byte[] colormapBytes, IEnumerable<PaletteColor> paletteColors)
    {
        foreach (var paletteColor in paletteColors)
        {
            if (m_bloodColorMaps.TryGetValue((int)paletteColor, out _))
                continue;

            var colormap = Colormap.TranslateToNearestMatch(palette, paletteColorLookup, colormapBytes, paletteColor);
            if (colormap == null)
                continue;

            m_bloodColorMaps.Set((int)paletteColor, colormap);
            Colormaps.Add(colormap);
        }
    }

    public Colormap GetBloodColormap(PaletteColor color)
    {
        if (m_bloodColorMaps.TryGetValue((int)color, out var bloodColorMap))
            return bloodColorMap;

        return Colormaps[0];
    }

    public Colormap? FindLevelSectorColormap(Vec3F color)
    {
        foreach (var item in m_levelSectorColormaps)
        {
            var colormap = item.Value;
            if (colormap.ColorMix == color)
                return colormap;
        }

        return null;
    }

    public Colormap GetOrCreateLevelSectorColormap(Color color)
    {
        if (m_levelSectorColormaps.TryGetValue(color, out var colormap))
            return colormap;

        colormap = Colormap.GetSectorRgbColormap(Colormaps[0], color);
        colormap?.Type = ColorMapType.SectorRgb;
        colormap ??= Colormaps[0];

        m_levelSectorColormaps[color] = colormap;
        return colormap;
    }

    private void SetGameConfTranslations()
    {
        var gameConf = GameConfDefinition.Data;
        if (gameConf == null)
            return;

        if (string.IsNullOrEmpty(gameConf.WadTranslation) || !TryParseTranslationEntryToPalette(gameConf.WadTranslation, out var palette))
            return;

        if (m_archiveCollection.IWad != null)
            m_archiveCollection.IWad.TranslationPalette = palette;

        HashSet<string> wadFiles = new(StringComparer.OrdinalIgnoreCase);
        if (gameConf.Pwads != null)
        {
            foreach (var file in gameConf.Pwads)
                wadFiles.Add(file);
        }

        foreach (var archive in m_archiveCollection.Archives)
        {
            if (wadFiles.Contains(archive.Path.NameWithExtension))
                archive.TranslationPalette = palette;
        }
    }

    private void SetDecorateEntityTranslations(DataEntries dataEntries)
    {
        DecorateTranslationTables.Clear();
        NamedTranslations.Clear();
        if (dataEntries.ColormapData.Length == 0)
            return;

        var palette = dataEntries.Palette;
        var colorLookup = dataEntries.PaletteColorLookup;
        var colormapBytes = dataEntries.ColormapData;
        var cache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int GetOrCreateColormapIndex(List<string> specs)
        {
            string key = string.Join('|', specs);
            if (cache.TryGetValue(key, out int cachedIdx))
                return cachedIdx;

            if (!TryBuildDecorateTranslationTable(specs, palette, colorLookup, Trnslate.Translations, out byte[]? table))
            {
                cache[key] = 0;
                return 0;
            }

            var colormap = Colormap.CreateTranslatedColormap(palette, colormapBytes, table);
            if (colormap == null)
            {
                cache[key] = 0;
                return 0;
            }

            colormap.Index = Colormaps.Count;
            Colormaps.Add(colormap);
            DecorateTranslationTables[colormap.Index] = table;
            cache[key] = colormap.Index;
            return colormap.Index;
        }

        // Build all named TRNSLATE colormaps first (e.g. PB_TRNSLATE_BloodGreen, FreezeDeath, burning)
        foreach (var kv in Trnslate.Translations)
        {
            int idx = GetOrCreateColormapIndex(kv.Value);
            if (idx > 0)
                NamedTranslations[kv.Key] = idx;
        }

        foreach (var entityDef in m_archiveCollection.EntityDefinitionComposer.GetEntityDefinitions())
        {
            if (entityDef.Properties.ColormapIndex.HasValue)
                continue;

            var specs = entityDef.Properties.Translation;
            if (specs == null || specs.Count == 0)
                continue;

            int idx = GetOrCreateColormapIndex(specs);
            if (idx > 0)
                entityDef.Properties.ColormapIndex = idx;
        }
    }

    private static bool TryBuildDecorateTranslationTable(
        List<string> specs,
        Palette palette,
        PaletteColorLookup colorLookup,
        Dictionary<string, List<string>> namedTranslations,
        [NotNullWhen(true)] out byte[]? table)
    {
        table = null;
        byte[] map = new byte[256];
        for (int i = 0; i < 256; i++)
            map[i] = (byte)i;

        // Expand any named TRNSLATE references (e.g. Translation "PB_TRNSLATE_BloodGreen")
        var expanded = new List<string>(specs.Count);
        foreach (string raw in specs)
        {
            string trimmed = raw.Trim();
            if (namedTranslations.TryGetValue(trimmed, out var subSpecs))
                expanded.AddRange(subSpecs);
            else
                expanded.Add(trimmed);
        }

        var defaultPalette = palette.DefaultLayer;
        bool anyApplied = false;
        foreach (string rawSpec in expanded)
        {
            string spec = rawSpec.Trim();
            if (spec.Length == 0)
                continue;

            if (spec.Equals("Ice", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < 256; i++)
                    map[i] = (byte)(192 + (i % 16));
                anyApplied = true;
                continue;
            }

            int eq = spec.IndexOf('=');
            if (eq <= 0 || eq >= spec.Length - 1)
                continue;

            string left = spec[..eq].Trim();
            string right = spec[(eq + 1)..].Trim();
            if (!TryParseIndexRange(left, out int srcStart, out int srcEnd))
                continue;

            int srcStep = srcStart <= srcEnd ? 1 : -1;
            int srcSpan = Math.Abs(srcEnd - srcStart);

            if (right.StartsWith('%'))
            {
                // Desaturated luminance translation: a:b=%[r0,g0,b0]:[r1,g1,b1]
                if (!TryParseFloatRgbRange(right[1..].Trim(), out double r0, out double g0, out double b0, out double r1, out double g1, out double b1))
                    continue;

                for (int step = 0; step <= srcSpan; step++)
                {
                    int idx = srcStart + step * srcStep;
                    var srcColor = idx < defaultPalette.Length ? defaultPalette[idx] : Color.White;
                    double lum = (0.299 * srcColor.R + 0.587 * srcColor.G + 0.114 * srcColor.B) / 255.0;
                    int r = Math.Clamp((int)Math.Round((r0 + (r1 - r0) * lum) * 255.0), 0, 255);
                    int g = Math.Clamp((int)Math.Round((g0 + (g1 - g0) * lum) * 255.0), 0, 255);
                    int b = Math.Clamp((int)Math.Round((b0 + (b1 - b0) * lum) * 255.0), 0, 255);
                    map[idx] = (byte)colorLookup.GetIndex(Color.FromInts(255, r, g, b));
                }
                anyApplied = true;
            }
            else if (right.StartsWith('['))
            {
                if (!TryParseRgbRange(right, out Color c0, out Color c1))
                    continue;

                for (int step = 0; step <= srcSpan; step++)
                {
                    int idx = srcStart + step * srcStep;
                    double t = srcSpan == 0 ? 0.0 : (double)step / srcSpan;
                    int r = Math.Clamp((int)Math.Round(c0.R + (c1.R - c0.R) * t), 0, 255);
                    int g = Math.Clamp((int)Math.Round(c0.G + (c1.G - c0.G) * t), 0, 255);
                    int b = Math.Clamp((int)Math.Round(c0.B + (c1.B - c0.B) * t), 0, 255);
                    map[idx] = (byte)colorLookup.GetIndex(Color.FromInts(255, r, g, b));
                }
                anyApplied = true;
            }
            else if (TryParseIndexRange(right, out int dstStart, out int dstEnd))
            {
                for (int step = 0; step <= srcSpan; step++)
                {
                    int idx = srcStart + step * srcStep;
                    double t = srcSpan == 0 ? 0.0 : (double)step / srcSpan;
                    int dst = Math.Clamp((int)Math.Round(dstStart + (dstEnd - dstStart) * t), 0, 255);
                    map[idx] = (byte)dst;
                }
                anyApplied = true;
            }
        }

        if (!anyApplied)
            return false;

        table = map;
        return true;
    }

    private static bool TryParseFloatRgbRange(string text, out double r0, out double g0, out double b0, out double r1, out double g1, out double b1)
    {
        r0 = g0 = b0 = r1 = g1 = b1 = 0;
        int colon = text.IndexOf(':');
        if (colon < 0)
        {
            if (!TryParseFloatRgbBracket(text, out r0, out g0, out b0))
                return false;
            r1 = r0; g1 = g0; b1 = b0;
            return true;
        }
        return TryParseFloatRgbBracket(text[..colon], out r0, out g0, out b0) &&
               TryParseFloatRgbBracket(text[(colon + 1)..], out r1, out g1, out b1);
    }

    private static bool TryParseFloatRgbBracket(string text, out double r, out double g, out double b)
    {
        r = g = b = 0;
        string trimmed = text.Trim().Trim('[', ']');
        string[] parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 3)
            return false;
        return double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out r) &&
               double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out g) &&
               double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out b);
    }

    private static bool TryParseIndexRange(string text, out int start, out int end)
    {
        start = end = 0;
        int colon = text.IndexOf(':');
        if (colon < 0)
        {
            if (!int.TryParse(text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out start))
                return false;
            start = Math.Clamp(start, 0, 255);
            end = start;
            return true;
        }

        if (!int.TryParse(text[..colon].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out start) ||
            !int.TryParse(text[(colon + 1)..].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out end))
            return false;

        start = Math.Clamp(start, 0, 255);
        end = Math.Clamp(end, 0, 255);
        return true;
    }

    private static bool TryParseRgbRange(string text, out Color c0, out Color c1)
    {
        c0 = c1 = default;
        int colon = text.IndexOf(':');
        if (colon < 0)
        {
            if (!TryParseRgbBracket(text, out c0))
                return false;
            c1 = c0;
            return true;
        }
        return TryParseRgbBracket(text[..colon], out c0) && TryParseRgbBracket(text[(colon + 1)..], out c1);
    }

    private static bool TryParseRgbBracket(string text, out Color color)
    {
        color = default;
        string trimmed = text.Trim().Trim('[', ']');
        string[] parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 3)
            return false;
        if (!int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int r) ||
            !int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int g) ||
            !int.TryParse(parts[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int b))
            return false;
        color = Color.FromInts(255, Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
        return true;
    }

    private void SetEntityTranslations(DehackedDefinition dehacked)
    {
        HashSet<string> translationEntries = [];
        Dictionary<string, List<EntityDefinition>> translationDefinitions = [];
        var definitions = m_archiveCollection.EntityDefinitionComposer.GetEntityDefinitions();
        foreach (var definition in definitions)
        {
            var entryName = definition.Properties.TranslationEntry;
            if (string.IsNullOrEmpty(entryName))
                continue;

            if (!translationDefinitions.TryGetValue(entryName, out var list))
            {
                list = [];
                translationDefinitions[entryName] = list;
            }

            list.Add(definition);
            translationEntries.Add(entryName);
        }

        foreach (var thing in dehacked.Things)
        {
            if (string.IsNullOrEmpty(thing.TranslationLump))
                continue;

            translationEntries.Add(thing.TranslationLump);
        }

        foreach (var entryName in translationEntries)
        {
            if (!TryParseTranslationEntryToColormap(entryName, true, out var colormap))
                continue;

            m_processedTranslationColormaps[entryName] = colormap;

            colormap.Index = Colormaps.Count;
            Colormaps.Add(colormap);

            if (!translationDefinitions.TryGetValue(entryName, out var list))
                continue;

            foreach (var entityDef in list)
                entityDef.Properties.ColormapIndex = colormap.Index;
        }
    }

    private bool TryParseTranslationEntryToColormap(string entryName, bool addToColorMaps, [NotNullWhen(true)] out Colormap? colormap)
    {
        if (addToColorMaps && m_processedTranslationColormaps.TryGetValue(entryName, out colormap))
            return true;

        colormap = null;
        if (!TryParseTranslationEntry(entryName, out _, out var translationDef))
            return false;

        colormap = Colormap.CreateTranslatedColormap(m_archiveCollection.Data.Palette, m_archiveCollection.Data.ColormapData, translationDef.Data.Table);
        if (colormap == null)
            return false;

        m_processedTranslationColormaps[entryName] = colormap;

        if (addToColorMaps)
        {
            colormap.Index = Colormaps.Count;
            Colormaps.Add(colormap);
        }

        return true;
    }

    private bool TryParseTranslationEntryToPalette(string entryName, [NotNullWhen(true)] out Palette? palette)
    {
        palette = null;
        if (!TryParseTranslationEntry(entryName, out _, out var translationDef))
            return false;

        palette = Palette.CreateTranslatedPalette(m_archiveCollection.Data.Palette, translationDef.Data.Table);
        return palette != null;
    }

    private bool TryParseTranslationEntry(string entryName, [NotNullWhen(true)] out Entry? translationEntry, [NotNullWhen(true)] out TranslationDef? translationDef)
    {
        translationDef = null;
        translationEntry = m_archiveCollection.Entries.FindByName(entryName);
        if (translationEntry == null)
        {
            LogTranslationNotFound("entry", entryName);
            return false;
        }

        translationDef = Id24TranslationDefinition.Parse(translationEntry);
        if (translationDef == null)
        {
            LogTranslationNotFound("definition", entryName);
            return false;
        }

        return true;
    }

    private static void LogTranslationNotFound(string type, string entryName)
    {
        Log.Error($"Translation {type} not found for {entryName}");
    }

    private void AddColormap(Entry entry)
    {
        var colormap = Colormap.From(m_archiveCollection.Data.Palette, entry.ReadData(), entry);
        if (colormap != null)
        {
            if (entry.Parent.ArchiveType == ArchiveType.Assets && entry.Path.Name.EqualsIgnoreCase("WATERMAP"))
                colormap.ColorMix = (0, 4, 165); //ZDoom uses 0004FA5. This is for true color rendering only.

            colormap.Index = Colormaps.Count;
            Colormaps.Add(colormap);
            ColormapsLookup[entry.Path.Name] = colormap;
        }
    }

    private void CreateImageDefinitionsFrom(ArchiveCollection archiveCollection, PnamesTextureXCollection collection)
    {
        if (collection.PairedTextures.Count > 0)
        {
            foreach (var (textureX, pnames) in collection.PairedTextures)
            {
                var processedInLump = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var textureDefinitions = textureX.ToTextureDefinitions(pnames);
                foreach (var def in textureDefinitions)
                    ProcessTextureDefinition(archiveCollection, processedInLump, def);
            }
        }
        else if (collection.Valid)
        {
            var processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pnames = collection.Pnames.First();
            Precondition(!collection.Pnames.Empty(), "Expecting pnames to exist when reading TextureX definitions");
            foreach (var textureX in collection.TextureX)
            {
                var textureDefinitions = textureX.ToTextureDefinitions(pnames);
                foreach (var def in textureDefinitions)
                    ProcessTextureDefinition(archiveCollection, processed, def);
            }
        }

        HashSet<string>? explicitTexturesLump = null;
        if (TexturesDef.Textures.Count > 0)
        {
            explicitTexturesLump = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var td in TexturesDef.Textures)
            {
                if (td.Namespace == ResourceNamespace.Textures)
                    explicitTexturesLump.Add(td.Name);
            }
        }

        foreach (var archive in archiveCollection.Archives)
        {
            var ns = ResourceNamespace.Textures;
            var processedTx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (archive is Wad wadArchive)
            {
                foreach (var textureEntry in wadArchive.TxEntries)
                {
                    var name = textureEntry.Path.Name;
                    var component = new TextureDefinitionComponent(name, Vec2I.Zero);
                    var def = new TextureDefinition(name, (0, 0), ns, [component], isAutoImageTexture: true);
                    ProcessTextureDefinition(archiveCollection, processedTx, def);
                }
            }
            else
            {
                foreach (var textureEntry in archive.Entries)
                {
                    if (textureEntry.Namespace != ResourceNamespace.Textures)
                        continue;
                    if (!textureEntry.Path.FullPath.StartsWith("textures/", StringComparison.OrdinalIgnoreCase) &&
                        !textureEntry.Path.FullPath.StartsWith("textures\\", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var name = textureEntry.Path.Name;
                    if (string.IsNullOrEmpty(name))
                        continue;
                    if (explicitTexturesLump != null && explicitTexturesLump.Contains(name))
                        continue;

                    var component = new TextureDefinitionComponent(name, Vec2I.Zero);
                    var def = new TextureDefinition(name, (0, 0), ns, [component], isAutoImageTexture: true);
                    ProcessTextureDefinition(archiveCollection, processedTx, def);
                }
            }
        }
    }

    private void ProcessTextureDefinition(ArchiveCollection archiveCollection, HashSet<string> processed, TextureDefinition def)
    {
        // Ignore duplicated textures from same archive
        // E.g. Ancient Aliens has KS_FLSG6 duplicated and using the second texture breaks animated range values.
        if (!processed.Add(def.Name))
            return;

        ClearNegativePatchOffsets(archiveCollection, def);
        Textures.Insert(def.Name, def.Namespace, def);
    }

    private static void ClearNegativePatchOffsets(ArchiveCollection archiveCollection, TextureDefinition texture)
    {
        if (archiveCollection.IWadInfo.IWadBaseType == IWadBaseType.Doom1)
            ClearPatchOffsetsDoom1(texture);
    }

    private static void ClearPatchOffsetsDoom1(TextureDefinition texture)
    {
        var patches = texture.Components;
        if (texture.Name.EqualsIgnoreCase("SKY1"))
        {
            if (patches.Count == 1 && patches[0].Offset.Y == -8)
                patches[0].Offset.Y = 0;
        }
        else if (texture.Name.EqualsIgnoreCase("BIGDOOR7"))
        {
            if (patches.Count == 2 && patches[0].Offset.Y == -4 && patches[1].Offset.Y == -4)
            {
                patches[0].Offset.Y = 0;
                patches[1].Offset.Y = 0;
            }
        }
    }
}
