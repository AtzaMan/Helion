using System.Runtime.InteropServices;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Vertex;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Entities;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct EntityShadowVertex
{
    [VertexAttribute(divisor: 1)]
    public Vec3F Pos;

    [VertexAttribute(divisor: 1)]
    public Vec3F PrevPos;

    [VertexAttribute(divisor: 1)]
    public Vec2F FloorZ;

    [VertexAttribute(divisor: 1)]
    public float OffsetXYZ;

    [VertexAttribute(divisor: 1)]
    public float TextureInfo;

    [VertexAttribute(divisor: 1)]
    public float ArrayIndex;

    [VertexAttribute(divisor: 1)]
    public Vec2F Scale;

    [VertexAttribute(divisor: 1)]
    public float ShadowOptions;
}
