using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Helion.Geometry.Vectors;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Entries;
using Helion.Resources.IWad;
using Helion.Util.Extensions;
using Helion.Util.Parser;

namespace Helion.Resources.Definitions.Zdoom;

public enum DynamicLightType
{
    Point = 0,
    Pulse = 1,
    Flicker = 2,
    Flicker2 = 3,
    Sector = 4
}

public sealed class DynamicLightDefinition
{
    public string Name { get; set; } = string.Empty;
    public DynamicLightType Type { get; set; }
    public Vec3F Color { get; set; } = Vec3F.One;
    public float Size { get; set; }
    public float SecondarySize { get; set; }
    public float Interval { get; set; } = 1.0f;
    public float Chance { get; set; } = 0.5f;
    public float Scale { get; set; } = 1.0f;
    /// <summary>Offset in Doom coordinates: X=right, Y=forward, Z=up (GLDEFS offset is right, up, forward).</summary>
    public Vec3F Offset { get; set; }
    public bool Subtractive { get; set; }
    public bool Additive { get; set; }
    public bool DontLightSelf { get; set; }
    public bool Attenuate { get; set; }
}

public sealed class PostProcessShaderUniform
{
    public string Type { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class PostProcessShaderDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Stage { get; set; } = "scene";
    public string ShaderPath { get; set; } = string.Empty;
    public int GlslVersion { get; set; } = 330;
    public List<PostProcessShaderUniform> Uniforms { get; } = [];
}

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
    public readonly Dictionary<string, DynamicLightDefinition> DynamicLights = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Maps actor class name -> (4-char sprite or 5-char sprite+frame key -> list of GLDEFS light names).</summary>
    public readonly Dictionary<string, Dictionary<string, List<string>>> ObjectLights = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, PostProcessShaderDefinition> PostProcessShaders = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<PostProcessShaderDefinition> PostProcessShaderOrder = [];
    public bool HasDynamicLights => DynamicLights.Count > 0;
    public bool HasPostProcessShaders => PostProcessShaders.Count > 0;
    // TODO: implement rendering
    public readonly Dictionary<string, SkyboxDefinition> Skyboxes = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGetObjectLightNames(string actorName, string sprite, int frameIndex, out List<string>? lightNames)
    {
        lightNames = null;
        if (ObjectLights.Count == 0 || string.IsNullOrEmpty(actorName) || string.IsNullOrEmpty(sprite))
            return false;

        if (!ObjectLights.TryGetValue(actorName, out var frameMap))
            return false;

        if (frameIndex >= 0 && frameIndex < 29)
        {
            char frameChar = (char)('A' + frameIndex);
            string specificKey = sprite.Length == 4 ? string.Concat(sprite, frameChar) : sprite;
            if (frameMap.TryGetValue(specificKey, out lightNames) && lightNames.Count > 0)
                return true;
        }

        if (frameMap.TryGetValue(sprite, out lightNames) && lightNames.Count > 0)
            return true;

        lightNames = null;
        return false;
    }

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
                else if (defType.EqualsIgnoreCase("pointlight"))
                    ParseDynamicLightBlock(parser, DynamicLightType.Point);
                else if (defType.EqualsIgnoreCase("pulselight"))
                    ParseDynamicLightBlock(parser, DynamicLightType.Pulse);
                else if (defType.EqualsIgnoreCase("flickerlight"))
                    ParseDynamicLightBlock(parser, DynamicLightType.Flicker);
                else if (defType.EqualsIgnoreCase("flickerlight2"))
                    ParseDynamicLightBlock(parser, DynamicLightType.Flicker2);
                else if (defType.EqualsIgnoreCase("sectorlight"))
                    ParseDynamicLightBlock(parser, DynamicLightType.Sector);
                else if (defType.EqualsIgnoreCase("object"))
                    ParseObjectLightsBlock(parser);
                else if (defType.EqualsIgnoreCase("hardwareshader"))
                    ParseHardwareShaderBlock(parser, startLine);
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

    private static float ParseFloat(SimpleParser parser, float fallback = 0f)
    {
        if (parser.IsDone() || parser.Peek('}'))
            return fallback;
        string tok = parser.ConsumeString();
        return float.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;
    }

    private static bool ParseOptionalBoolFlag(SimpleParser parser, int propLine)
    {
        if (parser.IsDone() || parser.Peek('}') || parser.GetCurrentLine() != propLine)
            return true;
        string tok = parser.ConsumeString();
        if (float.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
            return v != 0f;
        return !tok.EqualsIgnoreCase("false");
    }

    private void ParseDynamicLightBlock(SimpleParser parser, DynamicLightType type)
    {
        if (parser.IsDone()) return;
        string name = parser.ConsumeString();
        if (parser.IsDone() || !parser.ConsumeIf("{"))
            return;

        var def = new DynamicLightDefinition { Name = name, Type = type };
        int depth = 1;
        while (!parser.IsDone() && depth > 0)
        {
            int propLine = parser.GetCurrentLine();
            string tok = parser.ConsumeString();
            if (tok == "{") { depth++; continue; }
            if (tok == "}") { depth--; continue; }
            if (depth != 1) continue;

            if (tok.EqualsIgnoreCase("color"))
            {
                float r = ParseFloat(parser, 1f);
                float g = ParseFloat(parser, 1f);
                float b = ParseFloat(parser, 1f);
                def.Color = new Vec3F(Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f));
            }
            else if (tok.EqualsIgnoreCase("size"))
                def.Size = MathF.Max(0f, ParseFloat(parser));
            else if (tok.EqualsIgnoreCase("secondarysize"))
                def.SecondarySize = MathF.Max(0f, ParseFloat(parser));
            else if (tok.EqualsIgnoreCase("interval"))
                def.Interval = MathF.Max(0.01f, ParseFloat(parser, 1f));
            else if (tok.EqualsIgnoreCase("chance"))
                def.Chance = Math.Clamp(ParseFloat(parser, 0.5f), 0f, 1f);
            else if (tok.EqualsIgnoreCase("scale"))
                def.Scale = MathF.Max(0f, ParseFloat(parser, 1f));
            else if (tok.EqualsIgnoreCase("offset"))
            {
                // GLDEFS offset is (right, up, forward) -> store as Doom (right, forward, up)
                float right = ParseFloat(parser);
                float up = ParseFloat(parser);
                float forward = ParseFloat(parser);
                def.Offset = new Vec3F(right, forward, up);
            }
            else if (tok.EqualsIgnoreCase("subtractive"))
                def.Subtractive = ParseOptionalBoolFlag(parser, propLine);
            else if (tok.EqualsIgnoreCase("additive"))
                def.Additive = ParseOptionalBoolFlag(parser, propLine);
            else if (tok.EqualsIgnoreCase("dontlightself"))
                def.DontLightSelf = ParseOptionalBoolFlag(parser, propLine);
            else if (tok.EqualsIgnoreCase("attenuate"))
                def.Attenuate = ParseOptionalBoolFlag(parser, propLine);
        }

        if (!string.IsNullOrWhiteSpace(def.Name))
            DynamicLights[def.Name] = def;
    }

    private void ParseObjectLightsBlock(SimpleParser parser)
    {
        if (parser.IsDone()) return;
        string actorName = parser.ConsumeString();
        if (parser.IsDone() || !parser.ConsumeIf("{"))
            return;

        if (!ObjectLights.TryGetValue(actorName, out var frameMap))
        {
            frameMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            ObjectLights[actorName] = frameMap;
        }

        int depth = 1;
        while (!parser.IsDone() && depth > 0)
        {
            string tok = parser.ConsumeString();
            if (tok == "{") { depth++; continue; }
            if (tok == "}") { depth--; continue; }

            if (depth == 1 && tok.EqualsIgnoreCase("frame") && !parser.IsDone())
            {
                string frameKey = parser.ConsumeString();
                if (!parser.IsDone() && parser.ConsumeIf("{"))
                {
                    int fDepth = 1;
                    while (!parser.IsDone() && fDepth > 0)
                    {
                        string ft = parser.ConsumeString();
                        if (ft == "{") { fDepth++; continue; }
                        if (ft == "}") { fDepth--; continue; }
                        if (fDepth == 1 && ft.EqualsIgnoreCase("light") && !parser.IsDone() && !parser.Peek('}'))
                        {
                            string lightName = parser.ConsumeString();
                            if (!frameMap.TryGetValue(frameKey, out var list))
                            {
                                list = [];
                                frameMap[frameKey] = list;
                            }
                            if (!list.Contains(lightName, StringComparer.OrdinalIgnoreCase))
                                list.Add(lightName);
                        }
                    }
                }
            }
        }
    }

    private void ParseHardwareShaderBlock(SimpleParser parser, int startLine)
    {
        // HardwareShader PostProcess <stage> { Name "..." Shader "..." [version] Uniform <type> <name> ... }
        List<string> header = [];
        while (!parser.IsDone() && parser.GetCurrentLine() == startLine && !parser.Peek('{') && !parser.Peek('}'))
            header.Add(parser.ConsumeString());

        if (parser.IsDone() || !parser.ConsumeIf("{"))
            return;

        bool isPostProcess = header.Count >= 1 && header[0].EqualsIgnoreCase("postprocess");
        string stage = header.Count >= 2 ? header[1] : "scene";
        var def = isPostProcess ? new PostProcessShaderDefinition { Stage = stage } : null;

        int depth = 1;
        while (!parser.IsDone() && depth > 0)
        {
            int propLine = parser.GetCurrentLine();
            string tok = parser.ConsumeString();
            if (tok == "{") { depth++; continue; }
            if (tok == "}") { depth--; continue; }
            if (def == null || depth != 1) continue;

            if (tok.EqualsIgnoreCase("name") && !parser.IsDone() && !parser.Peek('}'))
            {
                def.Name = parser.ConsumeString();
            }
            else if (tok.EqualsIgnoreCase("shader") && !parser.IsDone() && !parser.Peek('}'))
            {
                def.ShaderPath = parser.ConsumeString();
                if (!parser.IsDone() && parser.GetCurrentLine() == propLine && !parser.Peek('}'))
                {
                    if (int.TryParse(parser.ConsumeString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver))
                        def.GlslVersion = ver;
                }
            }
            else if (tok.EqualsIgnoreCase("uniform") && !parser.IsDone() && !parser.Peek('}'))
            {
                string uType = parser.ConsumeString();
                if (!parser.IsDone() && !parser.Peek('}'))
                {
                    string uName = parser.ConsumeString();
                    def.Uniforms.Add(new PostProcessShaderUniform { Type = uType, Name = uName });
                }
            }
        }

        if (def != null && !string.IsNullOrWhiteSpace(def.Name) && !string.IsNullOrWhiteSpace(def.ShaderPath))
        {
            if (!PostProcessShaders.ContainsKey(def.Name))
                PostProcessShaderOrder.Add(def);
            else
            {
                for (int i = 0; i < PostProcessShaderOrder.Count; i++)
                {
                    if (PostProcessShaderOrder[i].Name.EqualsIgnoreCase(def.Name))
                    {
                        PostProcessShaderOrder[i] = def;
                        break;
                    }
                }
            }
            PostProcessShaders[def.Name] = def;
        }
    }
}
