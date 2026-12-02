using System.Runtime.InteropServices;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Resources;

namespace Helion.Render.OpenGL.Commands.Types;

[StructLayout(LayoutKind.Sequential)]
public readonly struct DrawTexturedTrianglesCommand(
    string textureName,
    ResourceNamespace ns,
    Vec2F[] positions,
    Vec2F[] uvs,
    int[] indices,
    Color multiplyColor,
    float alpha = 1.0f)
{
    public readonly string TextureName = textureName;
    public readonly ResourceNamespace ResourceNamespace = ns;
    public readonly Vec2F[] Positions = positions;
    public readonly Vec2F[] Uvs = uvs;
    public readonly int[] Indices = indices;
    public readonly Color MultiplyColor = multiplyColor;
    public readonly float Alpha = alpha;
}
