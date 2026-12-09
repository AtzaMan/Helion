using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Entries;
using Helion.Resources.IWad;
using Helion.Util.Extensions;
using Helion.Util.Parser;

namespace Helion.Resources.Definitions.Zdoom;

public sealed class ParallaxMaterialDefinition
{
    public string TargetName { get; set; } = string.Empty;
    public string HeightmapPath { get; set; } = string.Empty;
    public float Scale { get; set; } = 0.4f;
}

public class BrightmapDefinitions
{
    public List<BrightmapDefinition> Flats { get; set; } = [];
    public List<BrightmapDefinition> Sprites { get; set; } = [];
    public List<BrightmapDefinition> Textures { get; set; } = [];
    /// <summary>Brightmaps placed in brightmaps/auto whose type is indeterminate</summary>
    public Dictionary<string, BrightmapDefinition> Auto { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// ZDOOM lump for brightmaps (and possibly dynamic lights and skyboxes in the future)
/// </summary>
/// <seealso href="https://zdoom.org/wiki/GLDEFS"/> 
public class GldefsDefinition
{
    public readonly BrightmapDefinitions BrightMaps = new();
    public readonly Dictionary<string, ParallaxMaterialDefinition> ParallaxWallMaterials = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, ParallaxMaterialDefinition> ParallaxFlatMaterials = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, ParallaxMaterialDefinition> ParallaxAnyMaterials = new(StringComparer.OrdinalIgnoreCase);
    public bool HasParallaxMaterials => ParallaxAnyMaterials.Count > 0;
    public string? ParallaxToggleCanvasPath { get; private set; }
    // TODO: implement rendering
    public readonly Dictionary<string, SkyboxDefinition> Skyboxes = new(StringComparer.OrdinalIgnoreCase);

    public ParallaxMaterialDefinition? FindParallaxMaterial(string textureName, ResourceNamespace ns)
    {
        if (!HasParallaxMaterials || string.IsNullOrEmpty(textureName))
            return null;

        if (ns == ResourceNamespace.Flats && ParallaxFlatMaterials.TryGetValue(textureName, out var flatMat))
            return flatMat;
        if (ns == ResourceNamespace.Textures && ParallaxWallMaterials.TryGetValue(textureName, out var wallMat))
            return wallMat;
        return ParallaxAnyMaterials.TryGetValue(textureName, out var anyMat) ? anyMat : null;
    }

    private readonly Stack<string> m_includeStack = new();
    private IWadBaseType m_iwadType;

    public void Parse(Entry entry, IWadBaseType iwadType)
    {
        m_iwadType = iwadType;
        // for directory filters (e.g. GZDoom's brightmaps), only parse DOOM's and not Hexen etc
        if (entry.Path.FullPath.StartsWithIgnoreCase("filter/"))
        {
            string[] validFilterPaths = m_iwadType switch
            {
                IWadBaseType.Doom1 => ["doom.id", "doom.id.doom1"],
                IWadBaseType.Doom2 => ["doom.id", "doom.id.doom2"],
                IWadBaseType.Plutonia => ["doom.id", "doom.id.doom2", "doom.id.doom2.plutonia"],
                IWadBaseType.TNT => ["doom.id", "doom.id.doom2", "doom.id.doom2.tnt"],
                // could be chex.chex1 or chex.chex3 based on https://www.chexquest3.com/downloads/cq3gldef.zip
                IWadBaseType.ChexQuest => ["chex"],
                _ => []
            };
            if (!validFilterPaths.Any(x => entry.Path.FullPath.StartsWithIgnoreCase($"filter/{x}/")))
                return;
        }
        ParseEntry(entry);
    }

    public void AddAutoBrightmaps(Archive archive)
    {
        foreach (Entry entry in archive.Entries.Where(x => x.Path.FullPath.StartsWithIgnoreCase("brightmaps/auto/")))
        {
            string name = entry.Path.Name;
            BrightMaps.Auto[name] = new BrightmapDefinition() { TargetTexture = name, BrightmapName = entry.Path.FullPath };
        }
    }

    private void ParseEntry(Entry entry)
    {
        m_includeStack.Push(entry.Path.FullPath);
        try
        {

            string data = entry.ReadDataAsString();
            SimpleParser parser = new();
            parser.SetSpecialChars(['{', '}']); // remove most special chars, particularly [ ] since they may be part of a sprite name
            parser.Parse(data);

            while (!parser.IsDone())
            {
                int startLine = parser.GetCurrentLine();
                string defType = parser.ConsumeString();
                if (defType.EqualsIgnoreCase("#include"))
                    ParseInclude(entry, parser);
                else if (defType.EqualsIgnoreCase("brightmap"))
                    ParseBrightmapBlock(entry, parser);
                else if (defType.EqualsIgnoreCase("material"))
                    ParseMaterialBlock(parser);
                else if (defType.EqualsIgnoreCase("skybox"))
                    ParseSkyboxBlock(entry, parser);
                else
                {
                    // Skip remaining tokens on the same line, plus any following { ... } block (e.g., Object / PointLight / FlickerLight)
                    while (!parser.IsDone() && parser.GetCurrentLine() == startLine && !parser.Peek('{') && !parser.Peek('}'))
                        parser.ConsumeString();
                    if (!parser.IsDone() && parser.ConsumeIf("{"))
                    {
                        int depth = 1;
                        while (!parser.IsDone() && depth > 0)
                        {
                            string t = parser.ConsumeString();
                            if (t == "{") depth++;
                            else if (t == "}") depth--;
                        }
                    }
                }
            }
        }
        finally
        {
            m_includeStack.Pop();
        }
    }

    private void ParseInclude(Entry entry, SimpleParser parser)
    {
        string path = parser.ConsumeString();
        Entry? includeEntry = entry.Parent.Entries.FirstOrDefault(x => x.Path.FullPath.EqualsIgnoreCase(path));
        if (includeEntry != null)
        {
            if (m_includeStack.Contains(includeEntry.Path.FullPath))
                throw new Exception($"GLDEFS in {entry.Parent.FullPath} contains an infinite loop ({entry.Path.FullPath} -> {includeEntry.Path.FullPath})");
            ParseEntry(includeEntry);
        }
    }

    private void ParseBrightmapBlock(Entry entry, SimpleParser parser)
    {
        string textureType = parser.ConsumeString();
        string texture = parser.ConsumeString();
        parser.ConsumeString("{");
        BrightmapDefinition def = new() { TargetTexture = texture };
        while (!parser.IsDone())
        {
            string token = parser.ConsumeString();
            if (token.EqualsIgnoreCase("map"))
                def.BrightmapName = parser.ConsumeString();
            else if (token.EqualsIgnoreCase("iwad"))
                def.IwadOnly = true;
            else if (token.EqualsIgnoreCase("thiswad"))
                def.SpecificWadMd5 = entry.Parent.MD5;
            else if (token.EqualsIgnoreCase("disablefullbright"))
                def.DisableFullbright = true;
            else if (token == "}")
            {
                List<BrightmapDefinition>? destination = null;
                if (textureType.EqualsIgnoreCase("flat"))
                    destination = BrightMaps.Flats;
                else if (textureType.EqualsIgnoreCase("sprite"))
                    destination = BrightMaps.Sprites;
                else if (textureType.EqualsIgnoreCase("texture"))
                    destination = BrightMaps.Textures;
                destination?.Add(def);
                return;
            }
        }
    }

    private void ParseMaterialBlock(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string targetKind = parser.ConsumeString(); // texture | flat | sprite
        if (parser.IsDone()) return;
        string targetName = parser.ConsumeString();
        if (parser.IsDone() || !parser.ConsumeIf("{"))
            return;

        string? heightPath = null;
        float scale = 0.4f;
        int depth = 1;
        while (!parser.IsDone() && depth > 0)
        {
            string tok = parser.ConsumeString();
            if (tok == "{")
            {
                depth++;
                continue;
            }
            if (tok == "}")
            {
                depth--;
                continue;
            }

            if (depth == 1 && tok.EqualsIgnoreCase("texture"))
            {
                // GZDoom custom shader texture binding: texture heightTex "materials/heightTex/walls/ASHWALL2.png"
                if (parser.IsDone()) break;
                string slotName = parser.ConsumeString();
                if (parser.IsDone()) break;
                string texPath = parser.ConsumeString();
                if (slotName.EqualsIgnoreCase("heightTex") ||
                    slotName.EqualsIgnoreCase("displacement") ||
                    slotName.EqualsIgnoreCase("parallaxmap") ||
                    slotName.EqualsIgnoreCase("heightmap"))
                {
                    heightPath = texPath;
                }
                else if (slotName.EqualsIgnoreCase("fParallaxEnabled") ||
                         texPath.EndsWith(".canvastexture", StringComparison.OrdinalIgnoreCase))
                {
                    ParallaxToggleCanvasPath ??= texPath;
                }
            }
            else if (depth == 1 && tok.EqualsIgnoreCase("displacement"))
            {
                if (!parser.IsDone())
                    heightPath = parser.ConsumeString();
            }
            else if (depth == 1 && (tok.EqualsIgnoreCase("displacement_scale") || tok.EqualsIgnoreCase("parallaxscale")))
            {
                if (!parser.IsDone() && float.TryParse(parser.ConsumeString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsedScale))
                    scale = parsedScale;
            }
        }

        if (string.IsNullOrWhiteSpace(heightPath) || string.IsNullOrWhiteSpace(targetName))
            return;

        var mat = new ParallaxMaterialDefinition
        {
            TargetName = targetName,
            HeightmapPath = heightPath,
            Scale = scale
        };

        bool isFlat = targetKind.EqualsIgnoreCase("flat") || heightPath.Contains("/flats/", StringComparison.OrdinalIgnoreCase);
        bool isWall = heightPath.Contains("/walls/", StringComparison.OrdinalIgnoreCase);

        if (isFlat)
            ParallaxFlatMaterials[targetName] = mat;
        if (isWall || !isFlat)
            ParallaxWallMaterials[targetName] = mat;
        ParallaxAnyMaterials[targetName] = mat;
    }

    private void ParseSkyboxBlock(Entry entry, SimpleParser parser)
    {
        string name = parser.ConsumeString();
        SkyboxDefinition def = new() { Name = name };
        if (parser.PeekString().EqualsIgnoreCase("fliptop"))
        {
            def.FlipTop = true;
            parser.ConsumeString();
        }
        parser.ConsumeString("{");
        List<string> textures = [];
        while (!parser.IsDone())
        {
            string token = parser.ConsumeString();
            if (token != "}")
            {
                textures.Add(token);
            }
            else
            {
                if (textures.Count == 6)
                {
                    def.North = textures[0];
                    def.East = textures[1];
                    def.South = textures[2];
                    def.West = textures[3];
                    def.Top = textures[4];
                    def.Bottom = textures[5];
                }
                else if (textures.Count == 3)
                {
                    def.North = def.East = def.South = def.West = textures[0];
                    def.Top = textures[1];
                    def.Bottom = textures[2];
                }

                if (textures.Count > 0)
                    Skyboxes[name] = def;
                return;
            }
        }
    }
}
