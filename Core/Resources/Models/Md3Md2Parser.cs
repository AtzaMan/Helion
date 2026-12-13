using System;
using System.IO;
using System.Text;
using Helion.Geometry.Vectors;
using Helion.Resources.Voxels;
using NLog;

namespace Helion.Resources.Models;

/// <summary>
/// Parses Quake 3 MD3 (magic IDP3, v15) and Quake 2 MD2 (magic IDP2, v8) binary 3D models.
/// Dispatches strictly on the 4-byte binary magic header (never file extension, because Doom mods
/// like Brutal Doom ship MD2 files with a .md3 filename such as flatsprite.md3).
/// </summary>
public static class Md3Md2Parser
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private const uint MagicIdp3 = 0x33504449; // "IDP3"
    private const uint MagicIdp2 = 0x32504449; // "IDP2"
    private const float Md3XyzScale = 1.0f / 64.0f;

    public static MeshModelData? Parse(byte[] data, string sourcePath)
    {
        if (data.Length < 12)
            return null;

        uint magic = BitConverter.ToUInt32(data, 0);
        try
        {
            return magic switch
            {
                MagicIdp3 => ParseMd3(data, sourcePath),
                MagicIdp2 => ParseMd2(data, sourcePath),
                _ => null,
            };
        }
        catch (Exception ex)
        {
            Log.Warn("Failed to parse 3D model '{0}': {1}", sourcePath, ex.Message);
            return null;
        }
    }

    private static MeshModelData? ParseMd3(byte[] data, string sourcePath)
    {
        using var ms = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(ms, Encoding.ASCII);

        uint magic = br.ReadUInt32();
        int version = br.ReadInt32();
        if (magic != MagicIdp3 || version != 15)
            return null;

        br.ReadBytes(64); // model name
        _ = br.ReadInt32(); // flags
        int numFrames = br.ReadInt32();
        _ = br.ReadInt32(); // numTags
        int numSurfaces = br.ReadInt32();
        _ = br.ReadInt32(); // numSkins
        int ofsFrames = br.ReadInt32();
        _ = br.ReadInt32(); // ofsTags
        int ofsSurfaces = br.ReadInt32();

        if (numFrames <= 0 || numSurfaces <= 0)
            return null;

        string[] frameNames = new string[numFrames];
        if (ofsFrames > 0 && ofsFrames + numFrames * 56 <= data.Length)
        {
            for (int f = 0; f < numFrames; f++)
            {
                ms.Position = ofsFrames + f * 56 + 40; // skip min/max bounds (24) + origin (12) + radius (4)
                frameNames[f] = ReadNullTerminatedAscii(br.ReadBytes(16));
            }
        }

        var surfaces = new MeshModelSurface[numSurfaces];
        Vec3F modelMin = new(float.MaxValue, float.MaxValue, float.MaxValue);
        Vec3F modelMax = new(float.MinValue, float.MinValue, float.MinValue);

        int surfPos = ofsSurfaces;
        for (int s = 0; s < numSurfaces; s++)
        {
            if (surfPos < 0 || surfPos + 108 > data.Length)
                return null;

            ms.Position = surfPos;
            uint surfMagic = br.ReadUInt32();
            if (surfMagic != MagicIdp3)
                return null;

            string surfName = ReadNullTerminatedAscii(br.ReadBytes(64));
            _ = br.ReadInt32(); // surfFlags
            int surfFrames = Math.Max(1, br.ReadInt32());
            int surfShaders = br.ReadInt32();
            int surfVerts = br.ReadInt32();
            int surfTris = br.ReadInt32();
            int ofsTris = br.ReadInt32();
            int ofsShaders = br.ReadInt32();
            int ofsSt = br.ReadInt32();
            int ofsXyzNormal = br.ReadInt32();
            int ofsEnd = br.ReadInt32();

            string defaultSkin = string.Empty;
            if (surfShaders > 0 && surfPos + ofsShaders + 64 <= data.Length)
            {
                ms.Position = surfPos + ofsShaders;
                defaultSkin = ReadNullTerminatedAscii(br.ReadBytes(64)).Replace('\\', '/');
            }

            // Read triangle indices (flipping MD3 CW winding -> OpenGL CCW front faces)
            uint[] indices = new uint[surfTris * 3];
            ms.Position = surfPos + ofsTris;
            for (int t = 0; t < surfTris; t++)
            {
                uint i0 = (uint)br.ReadInt32();
                uint i1 = (uint)br.ReadInt32();
                uint i2 = (uint)br.ReadInt32();
                indices[t * 3 + 0] = i0;
                indices[t * 3 + 1] = i2;
                indices[t * 3 + 2] = i1;
            }

            // Read static UVs
            float[] uCoords = new float[surfVerts];
            float[] vCoords = new float[surfVerts];
            ms.Position = surfPos + ofsSt;
            for (int v = 0; v < surfVerts; v++)
            {
                uCoords[v] = br.ReadSingle();
                vCoords[v] = br.ReadSingle();
            }

            // Read per-frame vertices and normals
            var frameMeshes = new VoxelMeshData[surfFrames];
            for (int f = 0; f < surfFrames; f++)
            {
                ms.Position = surfPos + ofsXyzNormal + f * surfVerts * 8;
                var verts = new VoxelMeshVertex[surfVerts];
                Vec3F fMin = new(float.MaxValue, float.MaxValue, float.MaxValue);
                Vec3F fMax = new(float.MinValue, float.MinValue, float.MinValue);

                for (int v = 0; v < surfVerts; v++)
                {
                    float x = br.ReadInt16() * Md3XyzScale;
                    float y = br.ReadInt16() * Md3XyzScale;
                    float z = br.ReadInt16() * Md3XyzScale;
                    byte zenith = br.ReadByte();
                    byte azimuth = br.ReadByte();

                    float shade = ComputeNormalShade(zenith, azimuth);
                    verts[v] = new VoxelMeshVertex(new Vec3F(x, y, z), new Vec2F(uCoords[v], vCoords[v]), shade);

                    if (x < fMin.X) fMin.X = x;
                    if (y < fMin.Y) fMin.Y = y;
                    if (z < fMin.Z) fMin.Z = z;
                    if (x > fMax.X) fMax.X = x;
                    if (y > fMax.Y) fMax.Y = y;
                    if (z > fMax.Z) fMax.Z = z;
                }

                // Keep flat floor/ceiling planes (e.g. bloodspot.md3, bloodceil.md3) at full 1.0 brightness
                bool isFlatHorizontal = (fMax.Z - fMin.Z) < 0.25f;
                if (isFlatHorizontal)
                {
                    for (int v = 0; v < verts.Length; v++)
                        verts[v] = new VoxelMeshVertex(verts[v].Pos, verts[v].UV, 1.0f);
                }

                frameMeshes[f] = new VoxelMeshData(verts, indices, fMin, fMax);
                ExpandBounds(ref modelMin, ref modelMax, fMin, fMax);
            }

            surfaces[s] = new MeshModelSurface(surfName, defaultSkin, frameMeshes);
            surfPos += ofsEnd;
        }

        if (modelMin.X > modelMax.X)
            modelMin = modelMax = Vec3F.Zero;

        return new MeshModelData(sourcePath, numFrames, frameNames, surfaces, modelMin, modelMax);
    }

    private static MeshModelData? ParseMd2(byte[] data, string sourcePath)
    {
        if (data.Length < 68)
            return null;

        using var ms = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(ms, Encoding.ASCII);

        uint magic = br.ReadUInt32();
        int version = br.ReadInt32();
        if (magic != MagicIdp2 || version != 8)
            return null;

        int skinWidth = Math.Max(1, br.ReadInt32());
        int skinHeight = Math.Max(1, br.ReadInt32());
        int frameSize = br.ReadInt32();
        int numSkins = br.ReadInt32();
        int numVerts = br.ReadInt32();
        int numSt = br.ReadInt32();
        int numTris = br.ReadInt32();
        _ = br.ReadInt32(); // numGlCmds
        int numFrames = br.ReadInt32();
        int ofsSkins = br.ReadInt32();
        int ofsSt = br.ReadInt32();
        int ofsTris = br.ReadInt32();
        int ofsFrames = br.ReadInt32();

        if (numFrames <= 0 || numVerts <= 0 || numTris <= 0)
            return null;

        string defaultSkin = string.Empty;
        if (numSkins > 0 && ofsSkins > 0 && ofsSkins + 64 <= data.Length)
        {
            ms.Position = ofsSkins;
            defaultSkin = ReadNullTerminatedAscii(br.ReadBytes(64)).Replace('\\', '/');
        }

        float invW = 1.0f / skinWidth;
        float invH = 1.0f / skinHeight;
        float[] stU = new float[numSt];
        float[] stV = new float[numSt];
        ms.Position = ofsSt;
        for (int i = 0; i < numSt; i++)
        {
            stU[i] = br.ReadInt16() * invW;
            stV[i] = br.ReadInt16() * invH;
        }

        // MD2 stores separate position and UV indices per triangle corner; expand to unshared triangle vertices
        // so every corner carries its exact UV cleanly (all MD2s in Doom mods are tiny: 2..200 tris).
        ushort[] triVertIdx = new ushort[numTris * 3];
        ushort[] triStIdx = new ushort[numTris * 3];
        ms.Position = ofsTris;
        for (int t = 0; t < numTris; t++)
        {
            ushort v0 = br.ReadUInt16();
            ushort v1 = br.ReadUInt16();
            ushort v2 = br.ReadUInt16();
            ushort s0 = br.ReadUInt16();
            ushort s1 = br.ReadUInt16();
            ushort s2 = br.ReadUInt16();
            // Flip MD2 CW winding -> OpenGL CCW
            triVertIdx[t * 3 + 0] = v0;
            triVertIdx[t * 3 + 1] = v2;
            triVertIdx[t * 3 + 2] = v1;
            triStIdx[t * 3 + 0] = s0;
            triStIdx[t * 3 + 1] = s2;
            triStIdx[t * 3 + 2] = s1;
        }

        uint[] indices = new uint[numTris * 3];
        for (int i = 0; i < indices.Length; i++)
            indices[i] = (uint)i;

        string[] frameNames = new string[numFrames];
        var frameMeshes = new VoxelMeshData[numFrames];
        Vec3F modelMin = new(float.MaxValue, float.MaxValue, float.MaxValue);
        Vec3F modelMax = new(float.MinValue, float.MinValue, float.MinValue);

        Vec3F[] rawPos = new Vec3F[numVerts];

        for (int f = 0; f < numFrames; f++)
        {
            ms.Position = ofsFrames + f * frameSize;
            float sx = br.ReadSingle();
            float sy = br.ReadSingle();
            float sz = br.ReadSingle();
            float tx = br.ReadSingle();
            float ty = br.ReadSingle();
            float tz = br.ReadSingle();
            frameNames[f] = ReadNullTerminatedAscii(br.ReadBytes(16));

            Vec3F fMin = new(float.MaxValue, float.MaxValue, float.MaxValue);
            Vec3F fMax = new(float.MinValue, float.MinValue, float.MinValue);

            for (int v = 0; v < numVerts; v++)
            {
                float x = br.ReadByte() * sx + tx;
                float y = br.ReadByte() * sy + ty;
                float z = br.ReadByte() * sz + tz;
                _ = br.ReadByte(); // normalIndex
                rawPos[v] = new Vec3F(x, y, z);

                if (x < fMin.X) fMin.X = x;
                if (y < fMin.Y) fMin.Y = y;
                if (z < fMin.Z) fMin.Z = z;
                if (x > fMax.X) fMax.X = x;
                if (y > fMax.Y) fMax.Y = y;
                if (z > fMax.Z) fMax.Z = z;
            }

            bool isFlat = (fMax.Z - fMin.Z) < 0.25f || (fMax.X - fMin.X) < 0.25f || (fMax.Y - fMin.Y) < 0.25f;
            var verts = new VoxelMeshVertex[numTris * 3];
            for (int t = 0; t < numTris; t++)
            {
                int b = t * 3;
                Vec3F p0 = rawPos[Math.Min((int)triVertIdx[b + 0], numVerts - 1)];
                Vec3F p1 = rawPos[Math.Min((int)triVertIdx[b + 1], numVerts - 1)];
                Vec3F p2 = rawPos[Math.Min((int)triVertIdx[b + 2], numVerts - 1)];

                float shade = 1.0f;
                if (!isFlat)
                {
                    Vec3F e1 = p1 - p0;
                    Vec3F e2 = p2 - p0;
                    float nx = e1.Y * e2.Z - e1.Z * e2.Y;
                    float ny = e1.Z * e2.X - e1.X * e2.Z;
                    float nz = e1.X * e2.Y - e1.Y * e2.X;
                    float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (len > 1e-5f)
                        shade = ComputeDirectionalShade(nx / len, ny / len, nz / len);
                }

                for (int c = 0; c < 3; c++)
                {
                    Vec3F p = c == 0 ? p0 : (c == 1 ? p1 : p2);
                    int st = Math.Min((int)triStIdx[b + c], numSt - 1);
                    verts[b + c] = new VoxelMeshVertex(p, new Vec2F(stU[st], stV[st]), shade);
                }
            }

            frameMeshes[f] = new VoxelMeshData(verts, indices, fMin, fMax);
            ExpandBounds(ref modelMin, ref modelMax, fMin, fMax);
        }

        if (modelMin.X > modelMax.X)
            modelMin = modelMax = Vec3F.Zero;

        var surface = new MeshModelSurface("md2", defaultSkin, frameMeshes);
        return new MeshModelData(sourcePath, numFrames, frameNames, [surface], modelMin, modelMax);
    }

    private static float ComputeNormalShade(byte zenith, byte azimuth)
    {
        float lat = zenith * (MathF.PI * 2.0f / 255.0f);
        float lng = azimuth * (MathF.PI * 2.0f / 255.0f);
        float sinLat = MathF.Sin(lat);
        float nx = MathF.Cos(lng) * sinLat;
        float ny = MathF.Sin(lng) * sinLat;
        float nz = MathF.Cos(lat);
        return ComputeDirectionalShade(nx, ny, nz);
    }

    private static float ComputeDirectionalShade(float nx, float ny, float nz)
    {
        // Subtle directional shading matching Helion's voxel aesthetic without crushing floor/wall detail
        float up = 0.5f + 0.5f * nz;
        float side = 0.5f + 0.5f * (nx * 0.5f + ny * 0.35f);
        return Math.Clamp(0.84f + 0.14f * up + 0.04f * side, 0.80f, 1.02f);
    }

    private static void ExpandBounds(ref Vec3F min, ref Vec3F max, Vec3F fMin, Vec3F fMax)
    {
        if (fMin.X < min.X) min.X = fMin.X;
        if (fMin.Y < min.Y) min.Y = fMin.Y;
        if (fMin.Z < min.Z) min.Z = fMin.Z;
        if (fMax.X > max.X) max.X = fMax.X;
        if (fMax.Y > max.Y) max.Y = fMax.Y;
        if (fMax.Z > max.Z) max.Z = fMax.Z;
    }

    private static string ReadNullTerminatedAscii(byte[] bytes)
    {
        int len = Array.IndexOf(bytes, (byte)0);
        if (len < 0) len = bytes.Length;
        return Encoding.ASCII.GetString(bytes, 0, len).Trim();
    }
}
