using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Helion.Geometry.Vectors;
using Helion.Resources.Voxels;
using NLog;

namespace Helion.Resources.Models;

/// <summary>
/// Parses Wavefront .obj 3D models (used by GZDoom MODELDEF mods such as Project Brutality)
/// into Helion's <see cref="MeshModelData"/> representation (sharing the instanced voxel/MD3 renderer).
/// </summary>
public static class ObjModelParser
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private sealed class SurfaceBuilder(string name, string defaultSkin)
    {
        public readonly string Name = name;
        public readonly string DefaultSkin = defaultSkin;
        public readonly List<VoxelMeshVertex> Vertices = [];
        public readonly List<uint> Indices = [];
        public readonly Dictionary<(int Pos, int Uv, int Norm), uint> VertexMap = [];
        public Vec3F BoundsMin = new(float.MaxValue, float.MaxValue, float.MaxValue);
        public Vec3F BoundsMax = new(float.MinValue, float.MinValue, float.MinValue);
    }

    public static MeshModelData? Parse(byte[] data, string sourcePath)
    {
        if (data.Length == 0)
            return null;

        try
        {
            string text = Encoding.UTF8.GetString(data);
            return ParseText(text, sourcePath);
        }
        catch (Exception ex)
        {
            Log.Warn("Failed to parse OBJ model '{0}': {1}", sourcePath, ex.Message);
            return null;
        }
    }

    private static MeshModelData? ParseText(string text, string sourcePath)
    {
        var positions = new List<Vec3F>(128);
        var texCoords = new List<Vec2F>(128);
        var normals = new List<Vec3F>(128);

        var surfaces = new List<SurfaceBuilder>();
        SurfaceBuilder? currentSurface = null;
        string currentObjectName = "obj";

        SurfaceBuilder EnsureSurface(string name, string skin)
        {
            if (currentSurface != null && currentSurface.Vertices.Count == 0 && surfaces.Count > 0)
            {
                // Replace empty placeholder surface
                surfaces.RemoveAt(surfaces.Count - 1);
            }
            var sb = new SurfaceBuilder(name, skin);
            surfaces.Add(sb);
            currentSurface = sb;
            return sb;
        }

        using var reader = new StringReader(text);
        string? rawLine;
        var faceIndices = new List<(int P, int T, int N)>(8);

        while ((rawLine = reader.ReadLine()) != null)
        {
            ReadOnlySpan<char> line = rawLine.AsSpan().Trim();
            if (line.IsEmpty || line[0] == '#')
                continue;

            int sp = FindWhitespace(line);
            ReadOnlySpan<char> directive = sp < 0 ? line : line[..sp];
            ReadOnlySpan<char> rest = sp < 0 ? ReadOnlySpan<char>.Empty : line[(sp + 1)..].Trim();

            if (directive.Equals("v", StringComparison.Ordinal))
            {
                if (TryParse3Floats(rest, out float x, out float y, out float z))
                {
                    // GZDoom OBJ -> Doom axis convention: (x, y, z) -> (x, -z, y) (Y-up -> Z-up)
                    positions.Add(new Vec3F(x, -z, y));
                }
            }
            else if (directive.Equals("vt", StringComparison.Ordinal))
            {
                if (TryParse2Floats(rest, out float u, out float v))
                    texCoords.Add(new Vec2F(u, 1.0f - v));
            }
            else if (directive.Equals("vn", StringComparison.Ordinal))
            {
                if (TryParse3Floats(rest, out float nx, out float ny, out float nz))
                    normals.Add(new Vec3F(nx, -nz, ny));
            }
            else if (directive.Equals("o", StringComparison.Ordinal) || directive.Equals("g", StringComparison.Ordinal))
            {
                if (!rest.IsEmpty)
                    currentObjectName = rest.ToString();
            }
            else if (directive.Equals("usemtl", StringComparison.Ordinal))
            {
                string mat = rest.ToString();
                EnsureSurface(string.IsNullOrEmpty(mat) ? currentObjectName : mat, mat);
            }
            else if (directive.Equals("f", StringComparison.Ordinal))
            {
                currentSurface ??= EnsureSurface(currentObjectName, string.Empty);
                faceIndices.Clear();
                ParseFaceVertices(rest, positions.Count, texCoords.Count, normals.Count, faceIndices);
                if (faceIndices.Count < 3)
                    continue;

                // Fan triangulate polygon (handles triangles, quads, and n-gons)
                uint v0 = GetOrAddVertex(currentSurface, faceIndices[0], positions, texCoords, normals);
                for (int i = 1; i + 1 < faceIndices.Count; i++)
                {
                    uint v1 = GetOrAddVertex(currentSurface, faceIndices[i], positions, texCoords, normals);
                    uint v2 = GetOrAddVertex(currentSurface, faceIndices[i + 1], positions, texCoords, normals);
                    currentSurface.Indices.Add(v0);
                    currentSurface.Indices.Add(v1);
                    currentSurface.Indices.Add(v2);
                }
            }
        }

        var finalSurfaces = new List<MeshModelSurface>(surfaces.Count);
        Vec3F modelMin = new(float.MaxValue, float.MaxValue, float.MaxValue);
        Vec3F modelMax = new(float.MinValue, float.MinValue, float.MinValue);

        for (int s = 0; s < surfaces.Count; s++)
        {
            var sb = surfaces[s];
            if (sb.Vertices.Count == 0 || sb.Indices.Count == 0)
                continue;

            var verts = sb.Vertices.ToArray();
            bool isFlatHorizontal = (sb.BoundsMax.Z - sb.BoundsMin.Z) < 0.25f;
            if (isFlatHorizontal)
            {
                for (int v = 0; v < verts.Length; v++)
                    verts[v] = new VoxelMeshVertex(verts[v].Pos, verts[v].UV, 1.0f);
            }

            var mesh = new VoxelMeshData(verts, sb.Indices.ToArray(), sb.BoundsMin, sb.BoundsMax);
            finalSurfaces.Add(new MeshModelSurface(sb.Name, sb.DefaultSkin, [mesh]));

            if (sb.BoundsMin.X < modelMin.X) modelMin.X = sb.BoundsMin.X;
            if (sb.BoundsMin.Y < modelMin.Y) modelMin.Y = sb.BoundsMin.Y;
            if (sb.BoundsMin.Z < modelMin.Z) modelMin.Z = sb.BoundsMin.Z;
            if (sb.BoundsMax.X > modelMax.X) modelMax.X = sb.BoundsMax.X;
            if (sb.BoundsMax.Y > modelMax.Y) modelMax.Y = sb.BoundsMax.Y;
            if (sb.BoundsMax.Z > modelMax.Z) modelMax.Z = sb.BoundsMax.Z;
        }

        if (finalSurfaces.Count == 0)
            return null;

        if (modelMin.X > modelMax.X)
            modelMin = modelMax = Vec3F.Zero;

        return new MeshModelData(sourcePath, 1, ["frame0"], finalSurfaces.ToArray(), modelMin, modelMax);
    }

    private static uint GetOrAddVertex(
        SurfaceBuilder surf,
        (int P, int T, int N) key,
        List<Vec3F> positions,
        List<Vec2F> texCoords,
        List<Vec3F> normals)
    {
        if (surf.VertexMap.TryGetValue(key, out uint existing))
            return existing;

        Vec3F pos = key.P >= 0 && key.P < positions.Count ? positions[key.P] : Vec3F.Zero;
        Vec2F uv = key.T >= 0 && key.T < texCoords.Count ? texCoords[key.T] : Vec2F.Zero;
        float shade = 1.0f;
        if (key.N >= 0 && key.N < normals.Count)
        {
            var n = normals[key.N];
            float up = 0.5f + 0.5f * n.Z;
            float side = 0.5f + 0.5f * (n.X * 0.5f + n.Y * 0.35f);
            shade = Math.Clamp(0.84f + 0.14f * up + 0.04f * side, 0.80f, 1.02f);
        }

        uint idx = (uint)surf.Vertices.Count;
        surf.Vertices.Add(new VoxelMeshVertex(pos, uv, shade));
        surf.VertexMap[key] = idx;

        if (pos.X < surf.BoundsMin.X) surf.BoundsMin.X = pos.X;
        if (pos.Y < surf.BoundsMin.Y) surf.BoundsMin.Y = pos.Y;
        if (pos.Z < surf.BoundsMin.Z) surf.BoundsMin.Z = pos.Z;
        if (pos.X > surf.BoundsMax.X) surf.BoundsMax.X = pos.X;
        if (pos.Y > surf.BoundsMax.Y) surf.BoundsMax.Y = pos.Y;
        if (pos.Z > surf.BoundsMax.Z) surf.BoundsMax.Z = pos.Z;

        return idx;
    }

    private static void ParseFaceVertices(
        ReadOnlySpan<char> rest,
        int posCount, int uvCount, int normCount,
        List<(int P, int T, int N)> output)
    {
        while (!rest.IsEmpty)
        {
            int sp = FindWhitespace(rest);
            ReadOnlySpan<char> token = sp < 0 ? rest : rest[..sp];
            rest = sp < 0 ? ReadOnlySpan<char>.Empty : rest[(sp + 1)..].TrimStart();
            if (token.IsEmpty)
                continue;

            int p = -1, t = -1, n = -1;
            int slash1 = token.IndexOf('/');
            if (slash1 < 0)
            {
                p = ResolveObjIndex(token, posCount);
            }
            else
            {
                p = ResolveObjIndex(token[..slash1], posCount);
                ReadOnlySpan<char> after1 = token[(slash1 + 1)..];
                int slash2 = after1.IndexOf('/');
                if (slash2 < 0)
                {
                    t = ResolveObjIndex(after1, uvCount);
                }
                else
                {
                    t = ResolveObjIndex(after1[..slash2], uvCount);
                    n = ResolveObjIndex(after1[(slash2 + 1)..], normCount);
                }
            }

            if (p >= 0)
                output.Add((p, t, n));
        }
    }

    private static int ResolveObjIndex(ReadOnlySpan<char> span, int count)
    {
        if (span.IsEmpty || !int.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out int raw) || raw == 0)
            return -1;
        int idx = raw > 0 ? raw - 1 : count + raw;
        return idx >= 0 && idx < count ? idx : -1;
    }

    private static int FindWhitespace(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
            if (char.IsWhiteSpace(span[i]))
                return i;
        return -1;
    }

    private static bool TryParse2Floats(ReadOnlySpan<char> span, out float a, out float b)
    {
        a = b = 0;
        if (!TryConsumeFloat(ref span, out a)) return false;
        if (!TryConsumeFloat(ref span, out b)) return false;
        return true;
    }

    private static bool TryParse3Floats(ReadOnlySpan<char> span, out float a, out float b, out float c)
    {
        a = b = c = 0;
        if (!TryConsumeFloat(ref span, out a)) return false;
        if (!TryConsumeFloat(ref span, out b)) return false;
        if (!TryConsumeFloat(ref span, out c)) return false;
        return true;
    }

    private static bool TryConsumeFloat(ref ReadOnlySpan<char> span, out float val)
    {
        span = span.TrimStart();
        val = 0;
        if (span.IsEmpty)
            return false;
        int sp = FindWhitespace(span);
        ReadOnlySpan<char> tok = sp < 0 ? span : span[..sp];
        span = sp < 0 ? ReadOnlySpan<char>.Empty : span[(sp + 1)..];
        return float.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
    }
}
