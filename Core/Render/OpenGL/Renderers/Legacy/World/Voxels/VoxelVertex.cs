using System.Runtime.InteropServices;
using Helion.Geometry.Vectors;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Voxels;

/// <summary>
/// Per-instance GPU data uploaded once per frame for every visible voxel entity (80 bytes, packed).
/// Carries interpolated world origin, full 3x3 orientation+scale matrix (supporting yaw/pitch/roll/spin/mirror),
/// and Helion's exact EntityPackSurface / EntityPackRender lighting/alpha/fuzz/colormap bitfields.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct VoxelInstanceVertex
{
    public Vec3F Pos;
    public Vec3F PrevPos;
    public Vec3F Row0;
    public Vec3F Row1;
    public Vec3F Row2;
    public float SurfaceOptions;
    public float RenderOptions;
}
