using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Resources.Archives.Entries;
using Helion.Util.Parser;
using NLog;

namespace Helion.Resources.Definitions.ZDoom;

public sealed class TerrainSplashDef
{
    public string Name { get; set; } = string.Empty;
    public string? SmallClass { get; set; }
    public double SmallClip { get; set; }
    public string? SmallSound { get; set; }
    public string? BaseClass { get; set; }
    public string? ChunkClass { get; set; }
    public int ChunkXVelShift { get; set; } = 8;
    public int ChunkYVelShift { get; set; } = 8;
    public int ChunkZVelShift { get; set; } = 8;
    public double ChunkBaseZVel { get; set; } = 1.0;
    public string? Sound { get; set; }
    public bool NoAlert { get; set; }
}

public sealed class TerrainEntryDef
{
    public string Name { get; set; } = string.Empty;
    public string? SplashName { get; set; }
    public double FootClip { get; set; }
    public bool Liquid { get; set; }
    public string? DamageType { get; set; }
    public int DamageAmount { get; set; }
    public int DamageTimeMask { get; set; }
    public double Friction { get; set; }
}

/// <summary>
/// Parses ZDoom/GZDoom TERRAIN lumps (splash, terrain, floor, defaultterrain).
/// </summary>
public sealed class TerrainDefinition
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public Dictionary<string, TerrainSplashDef> Splashes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, TerrainEntryDef> Terrains { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> FloorToTerrain { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? DefaultTerrain { get; private set; }

    public bool HasAnyTerrains => Terrains.Count > 0 && FloorToTerrain.Count > 0;

    public void Parse(Entry entry)
    {
        try
        {
            Parse(entry.ReadDataAsString());
        }
        catch (Exception ex)
        {
            Log.Warn("Failed to parse TERRAIN '{0}': {1}", entry.Path.FullPath, ex.Message);
        }
    }

    public void Parse(string text)
    {
        var parser = new SimpleParser();
        parser.Parse(text);

        while (!parser.IsDone())
        {
            string kw = parser.ConsumeString();
            switch (kw.ToLowerInvariant())
            {
                case "splash":
                    ParseSplash(parser);
                    break;
                case "terrain":
                    ParseTerrain(parser);
                    break;
                case "floor":
                    if (!parser.IsDone())
                    {
                        string flatName = parser.ConsumeString();
                        if (!parser.IsDone())
                        {
                            string terrainName = parser.ConsumeString();
                            FloorToTerrain[flatName] = terrainName;
                        }
                    }
                    break;
                case "defaultterrain":
                    if (!parser.IsDone())
                        DefaultTerrain = parser.ConsumeString();
                    break;
                case "ifdoom":
                case "ifheretic":
                case "ifhexen":
                case "ifstrife":
                case "endif":
                    break;
            }
        }
    }

    public bool TryGetTerrainForFlat(string flatName, out TerrainEntryDef terrain)
    {
        terrain = null!;
        if (string.IsNullOrEmpty(flatName))
            return false;
        if (FloorToTerrain.TryGetValue(flatName, out string? terrainName) &&
            Terrains.TryGetValue(terrainName, out var found))
        {
            terrain = found;
            return true;
        }
        if (!string.IsNullOrEmpty(DefaultTerrain) &&
            Terrains.TryGetValue(DefaultTerrain, out var def))
        {
            terrain = def;
            return true;
        }
        return false;
    }

    public bool TryGetSplash(string? splashName, out TerrainSplashDef splash)
    {
        splash = null!;
        return !string.IsNullOrEmpty(splashName) && Splashes.TryGetValue(splashName, out splash!);
    }

    private void ParseSplash(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        if (!parser.ConsumeIf("{")) return;

        var splash = new TerrainSplashDef { Name = name };
        while (!parser.IsDone() && !parser.Peek('}'))
        {
            string prop = parser.ConsumeString();
            switch (prop.ToLowerInvariant())
            {
                case "smallclass":
                    if (!parser.IsDone()) splash.SmallClass = ParseNullableClass(parser.ConsumeString());
                    break;
                case "smallclip":
                    if (!parser.IsDone()) splash.SmallClip = ParseDouble(parser.ConsumeString(), 0);
                    break;
                case "smallsound":
                    if (!parser.IsDone()) splash.SmallSound = parser.ConsumeString();
                    break;
                case "baseclass":
                    if (!parser.IsDone()) splash.BaseClass = ParseNullableClass(parser.ConsumeString());
                    break;
                case "chunkclass":
                    if (!parser.IsDone()) splash.ChunkClass = ParseNullableClass(parser.ConsumeString());
                    break;
                case "chunkxvelshift":
                    if (!parser.IsDone()) splash.ChunkXVelShift = ParseInt(parser.ConsumeString(), 8);
                    break;
                case "chunkyvelshift":
                    if (!parser.IsDone()) splash.ChunkYVelShift = ParseInt(parser.ConsumeString(), 8);
                    break;
                case "chunkzvelshift":
                    if (!parser.IsDone()) splash.ChunkZVelShift = ParseInt(parser.ConsumeString(), 8);
                    break;
                case "chunkbasezvel":
                    if (!parser.IsDone()) splash.ChunkBaseZVel = ParseDouble(parser.ConsumeString(), 1.0);
                    break;
                case "sound":
                    if (!parser.IsDone()) splash.Sound = parser.ConsumeString();
                    break;
                case "noalert":
                    splash.NoAlert = true;
                    break;
            }
        }
        parser.ConsumeIf("}");
        Splashes[name] = splash;
    }

    private void ParseTerrain(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        if (!parser.ConsumeIf("{")) return;

        var terrain = new TerrainEntryDef { Name = name };
        while (!parser.IsDone() && !parser.Peek('}'))
        {
            string prop = parser.ConsumeString();
            switch (prop.ToLowerInvariant())
            {
                case "splash":
                    if (!parser.IsDone()) terrain.SplashName = parser.ConsumeString();
                    break;
                case "footclip":
                    if (!parser.IsDone()) terrain.FootClip = ParseDouble(parser.ConsumeString(), 0);
                    break;
                case "liquid":
                    terrain.Liquid = true;
                    break;
                case "damagetype":
                    if (!parser.IsDone()) terrain.DamageType = parser.ConsumeString();
                    break;
                case "damageamount":
                    if (!parser.IsDone()) terrain.DamageAmount = ParseInt(parser.ConsumeString(), 0);
                    break;
                case "damagetimemask":
                    if (!parser.IsDone()) terrain.DamageTimeMask = ParseInt(parser.ConsumeString(), 0);
                    break;
                case "friction":
                    if (!parser.IsDone()) terrain.Friction = ParseDouble(parser.ConsumeString(), 0);
                    break;
                case "allowprotection":
                case "damageonland":
                    break;
            }
        }
        parser.ConsumeIf("}");
        Terrains[name] = terrain;
    }

    private static string? ParseNullableClass(string s) =>
        s.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : s;

    private static int ParseInt(string s, int fallback) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private static double ParseDouble(string s, double fallback) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
}
