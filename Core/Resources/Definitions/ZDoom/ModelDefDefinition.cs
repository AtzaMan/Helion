using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Geometry.Vectors;
using Helion.Resources.Archives.Entries;
using Helion.Util.Parser;
using NLog;

namespace Helion.Resources.Definitions.ZDoom;

[Flags]
public enum ModelDefFlags
{
    None = 0,
    PitchFromMomentum = 1 << 0,
    Rotating = 1 << 1,
    UseActorPitch = 1 << 2,
    UseActorRoll = 1 << 3,
    InheritActorPitch = 1 << 4,
    InheritActorRoll = 1 << 5,
    DontCullBackfaces = 1 << 6,
    IgnoreScale = 1 << 7,
    NoInterpolation = 1 << 8,
    CorrectPixelStretch = 1 << 9,
}

public readonly record struct ModelDefFrameMapping(
    string SpriteName,
    int SpriteFrame,
    int ModelIndex,
    int ModelFrameIndex,
    string? ModelFrameName,
    string? SkinPath = null,
    IReadOnlyDictionary<int, string>? SurfaceSkins = null);

public sealed class ModelDefBlock
{
    public string ActorName { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public Dictionary<int, string> Models { get; } = [];
    public Dictionary<int, string> Skins { get; } = [];
    public Dictionary<(int ModelIndex, int SurfaceIndex), string> SurfaceSkins { get; } = [];
    public Vec3D Scale { get; set; } = new(1.0, 1.0, 1.0);
    public Vec3D Offset { get; set; } = Vec3D.Zero;
    public double ZOffset { get; set; }
    public double AngleOffset { get; set; }
    public double PitchOffset { get; set; }
    public double RollOffset { get; set; }
    public double RotationSpeed { get; set; } = 1.0;
    public Vec3D RotationVector { get; set; } = new(0.0, 0.0, 1.0);
    public Vec3D RotationCenter { get; set; } = Vec3D.Zero;
    public ModelDefFlags Flags { get; set; }
    public List<ModelDefFrameMapping> Frames { get; } = [];
}

/// <summary>
/// Parses GZDoom / Zandronum MODELDEF lumps mapping actor sprite frames to MD3/MD2 3D models and skins.
/// </summary>
public sealed class ModelDefDefinition
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public List<ModelDefBlock> Blocks { get; } = [];

    public void Parse(Entry entry, Func<string, string?>? includeResolver = null)
    {
        try
        {
            Parse(entry.ReadDataAsString(), entry.Path.FullPath, includeResolver);
        }
        catch (Exception ex)
        {
            Log.Warn("Failed to parse MODELDEF '{0}': {1}", entry.Path.FullPath, ex.Message);
        }
    }

    public void Parse(string text, string sourceName = "MODELDEF", Func<string, string?>? includeResolver = null, HashSet<string>? visited = null)
    {
        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        visited.Add(sourceName.Replace('\\', '/').TrimStart('/'));

        var parser = new SimpleParser();
        parser.Parse(text);

        while (!parser.IsDone())
        {
            string kw = parser.ConsumeString();
            if (kw.Equals("#include", StringComparison.OrdinalIgnoreCase) && !parser.IsDone())
            {
                string incPath = parser.ConsumeString().Replace('\\', '/').TrimStart('/');
                if (includeResolver != null && visited.Add(incPath))
                {
                    string? incText = includeResolver(incPath);
                    if (incText != null)
                        Parse(incText, incPath, includeResolver, visited);
                }
                continue;
            }
            if (!kw.Equals("Model", StringComparison.OrdinalIgnoreCase))
                continue;

            if (parser.IsDone())
                break;

            string actorName = parser.ConsumeString();
            if (!parser.ConsumeIf("{"))
                continue;

            var block = new ModelDefBlock { ActorName = actorName };
            string currentPath = string.Empty;
            while (!parser.IsDone() && !parser.Peek('}'))
            {
                string prop = parser.ConsumeString();
                switch (prop.ToUpperInvariant())
                {
                    case "PATH":
                        currentPath = parser.ConsumeString().Replace('\\', '/').Trim('/');
                        if (string.IsNullOrEmpty(block.Path))
                            block.Path = currentPath;
                        break;
                    case "MODEL":
                    {
                        int idx = ParseIntOrDefault(parser.ConsumeString(), 0);
                        string file = CombinePath(currentPath, parser.ConsumeString());
                        block.Models[idx] = file;
                        break;
                    }
                    case "SKIN":
                    {
                        int idx = ParseIntOrDefault(parser.ConsumeString(), 0);
                        string file = CombinePath(currentPath, parser.ConsumeString());
                        block.Skins[idx] = file;
                        break;
                    }
                    case "SURFACESKIN":
                    {
                        int modelIdx = ParseIntOrDefault(parser.ConsumeString(), 0);
                        int surfIdx = ParseIntOrDefault(parser.ConsumeString(), 0);
                        string file = CombinePath(currentPath, parser.ConsumeString());
                        block.SurfaceSkins[(modelIdx, surfIdx)] = file;
                        break;
                    }
                    case "SCALE":
                    {
                        double sx = ParseDoubleOrDefault(parser.ConsumeString(), 1.0);
                        double sy = ParseDoubleOrDefault(parser.ConsumeString(), 1.0);
                        double sz = ParseDoubleOrDefault(parser.ConsumeString(), 1.0);
                        block.Scale = new(sx, sy, sz);
                        break;
                    }
                    case "OFFSET":
                    {
                        double ox = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        double oy = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        double oz = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        block.Offset = new(ox, oy, oz);
                        break;
                    }
                    case "ZOFFSET":
                        block.ZOffset = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        break;
                    case "ANGLEOFFSET":
                        block.AngleOffset = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        break;
                    case "PITCHOFFSET":
                        block.PitchOffset = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        break;
                    case "ROLLOFFSET":
                        block.RollOffset = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        break;
                    case "ROTATION-SPEED":
                        block.RotationSpeed = ParseDoubleOrDefault(parser.ConsumeString(), 1.0);
                        break;
                    case "ROTATION-VECTOR":
                    {
                        double rx = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        double ry = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        double rz = ParseDoubleOrDefault(parser.ConsumeString(), 1.0);
                        block.RotationVector = new(rx, ry, rz);
                        break;
                    }
                    case "ROTATION-CENTER":
                    {
                        double cx = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        double cy = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        double cz = ParseDoubleOrDefault(parser.ConsumeString(), 0.0);
                        block.RotationCenter = new(cx, cy, cz);
                        break;
                    }
                    case "FRAMEINDEX":
                    {
                        string sprite = parser.ConsumeString().ToUpperInvariant();
                        string frameStr = parser.ConsumeString();
                        int modelIdx = ParseIntOrDefault(parser.ConsumeString(), 0);
                        int frameIdx = ParseIntOrDefault(parser.ConsumeString(), 0);
                        int spriteFrame = frameStr.Length > 0 ? char.ToUpperInvariant(frameStr[0]) - 'A' : 0;
                        if (sprite.Length >= 4 && spriteFrame >= 0 && spriteFrame < 29)
                            block.Frames.Add(new ModelDefFrameMapping(
                                sprite[..4], spriteFrame, modelIdx, frameIdx, null,
                                block.Skins.GetValueOrDefault(modelIdx),
                                SnapshotSurfaceSkins(block.SurfaceSkins, modelIdx)));
                        break;
                    }
                    case "FRAME":
                    {
                        string sprite = parser.ConsumeString().ToUpperInvariant();
                        string frameStr = parser.ConsumeString();
                        int modelIdx = ParseIntOrDefault(parser.ConsumeString(), 0);
                        string frameName = parser.ConsumeString();
                        int spriteFrame = frameStr.Length > 0 ? char.ToUpperInvariant(frameStr[0]) - 'A' : 0;
                        if (sprite.Length >= 4 && spriteFrame >= 0 && spriteFrame < 29)
                            block.Frames.Add(new ModelDefFrameMapping(
                                sprite[..4], spriteFrame, modelIdx, -1, frameName,
                                block.Skins.GetValueOrDefault(modelIdx),
                                SnapshotSurfaceSkins(block.SurfaceSkins, modelIdx)));
                        break;
                    }
                    case "PITCHFROMMOMENTUM":
                        block.Flags |= ModelDefFlags.PitchFromMomentum;
                        break;
                    case "ROTATING":
                        block.Flags |= ModelDefFlags.Rotating;
                        break;
                    case "USEACTORPITCH":
                        block.Flags |= ModelDefFlags.UseActorPitch;
                        break;
                    case "USEACTORROLL":
                        block.Flags |= ModelDefFlags.UseActorRoll;
                        break;
                    case "INHERITACTORPITCH":
                        block.Flags |= ModelDefFlags.InheritActorPitch;
                        break;
                    case "INHERITACTORROLL":
                        block.Flags |= ModelDefFlags.InheritActorRoll;
                        break;
                    case "DONTCULLBACKFACES":
                        block.Flags |= ModelDefFlags.DontCullBackfaces;
                        break;
                    case "IGNORESCALE":
                        block.Flags |= ModelDefFlags.IgnoreScale;
                        break;
                    case "NOINTERPOLATION":
                        block.Flags |= ModelDefFlags.NoInterpolation;
                        break;
                    case "CORRECTPIXELSTRETCH":
                        block.Flags |= ModelDefFlags.CorrectPixelStretch;
                        break;
                    case "INTERPOLATEDOUBLEDFRAMES":
                    case "IGNORETRANSLATION":
                        break;
                    default:
                        // Skip unknown property arguments on the same line
                        break;
                }
            }

            parser.ConsumeIf("}");

            if (block.Frames.Count > 0 && block.Models.Count > 0)
                Blocks.Add(block);
        }
    }

    private static string CombinePath(string basePath, string file)
    {
        string cleanFile = file.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(basePath))
            return cleanFile;
        if (cleanFile.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase))
            return cleanFile;
        return $"{basePath}/{cleanFile}";
    }

    private static Dictionary<int, string>? SnapshotSurfaceSkins(
        Dictionary<(int ModelIndex, int SurfaceIndex), string> surfaceSkins,
        int modelIdx)
    {
        if (surfaceSkins.Count == 0)
            return null;

        Dictionary<int, string>? snapshot = null;
        foreach (var ((m, s), path) in surfaceSkins)
        {
            if (m != modelIdx)
                continue;
            snapshot ??= [];
            snapshot[s] = path;
        }
        return snapshot;
    }

    private static int ParseIntOrDefault(string s, int fallback) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private static double ParseDoubleOrDefault(string s, double fallback) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
}
