using System;
using Helion.Geometry.Boxes;
using Helion.Geometry.Vectors;
using Helion.Render;
using Helion.Render.Common.Shared;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Shared.World.ViewClipping;
using Helion.World;
using Helion.World.Bsp;
using Helion.World.Entities;

namespace Helion.Render.OpenGL.Renderers.Legacy.World;

public partial class LegacyWorldRenderer
{
    private const int MaxStaticVisSubsectors = 4096;
    private readonly ViewClipper m_viewClipperPrev = new();
    private readonly ViewClipper m_viewClipper = new();
    private FrustumPlanes m_frustumPlanes;
    private int[] m_visibleSectorCheck = [];
    private int m_staticVisCheckCount;
    private bool m_hasStaticVisibility;

    private void BuildStaticVisibility(IWorld world, RenderInfo renderInfo)
    {
        m_hasStaticVisibility = false;
        if (world.BspTree.Nodes.Length == 0 || world.Sectors.Count == 0)
            return;

        if (m_visibleSectorCheck.Length < world.Sectors.Count)
            m_visibleSectorCheck = new int[world.Sectors.Count];

        if (++m_staticVisCheckCount == int.MaxValue)
        {
            Array.Clear(m_visibleSectorCheck);
            m_staticVisCheckCount = 1;
        }

        Frustum.SetFrustumPlanes(ref renderInfo.Uniforms.MvpNoPitch, ref m_frustumPlanes);

        m_viewClipperPrev.Clear();
        m_viewClipper.Clear();
        m_viewClipperPrev.Center = m_renderData.ViewPosInterpolated;
        m_viewClipper.Center = m_renderData.ViewPos3D.XY;

        int visitedSubsectors = 0;
        RecursivelyBuildStaticVisibility((uint)world.BspTree.Nodes.Length - 1, m_renderData.ViewPos3D, m_renderData.ViewPos3D.XY, m_renderData.ViewPosInterpolated, world, ref visitedSubsectors);
        if (visitedSubsectors <= MaxStaticVisSubsectors)
            m_hasStaticVisibility = true;
    }

    private unsafe void RecursivelyBuildStaticVisibility(uint nodeIndex, in Vec3D position, in Vec2D pos2D, in Vec2D prevPos2D, IWorld world, ref int visitedSubsectors)
    {
        while ((nodeIndex & BspNodeCompact.IsSubsectorBit) == 0)
        {
            if (visitedSubsectors > MaxStaticVisSubsectors || (m_viewClipper.IsAllClipped && m_viewClipperPrev.IsAllClipped))
                return;

            ref var node = ref world.BspTree.Nodes[nodeIndex];
            if (!ShouldRenderBox(node.BoundingBox, pos2D, prevPos2D))
                return;

            var onRight = (node.SplitDelta.X * (position.Y - node.SplitStart.Y)) - (node.SplitDelta.Y * (position.X - node.SplitStart.X)) < 0;
            int front = *(byte*)&onRight;

            RecursivelyBuildStaticVisibility(node.Children[front], position, pos2D, prevPos2D, world, ref visitedSubsectors);
            nodeIndex = node.Children[front ^ 1];
        }

        if (visitedSubsectors > MaxStaticVisSubsectors || (m_viewClipper.IsAllClipped && m_viewClipperPrev.IsAllClipped))
            return;

        var subsector = world.BspTree.Subsectors[nodeIndex & BspNodeCompact.SubsectorMask];
        if (!ShouldRenderBox(subsector.BoundingBox, pos2D, prevPos2D))
            return;

        if (++visitedSubsectors > MaxStaticVisSubsectors)
            return;

        int secId = subsector.Sector.Id;
        if ((uint)secId < (uint)m_visibleSectorCheck.Length)
            m_visibleSectorCheck[secId] = m_staticVisCheckCount;

        for (int i = 0; i < subsector.SegCount; i++)
        {
            ref var edge = ref world.BspTree.Segments[subsector.SegIndex + i];
            if (edge.LineId == -1)
                continue;

            var dx = edge.End.X - edge.Start.X;
            var dy = edge.End.Y - edge.Start.Y;
            var front = (dx * (pos2D.Y - edge.Start.Y)) - (dy * (pos2D.X - edge.Start.X)) < 0;
            var frontPrev = (dx * (prevPos2D.Y - edge.Start.Y)) - (dy * (prevPos2D.X - edge.Start.X)) < 0;
            if (edge.BackSectorId == -1)
            {
                if (front)
                    m_viewClipper.AddLine(edge.Start, edge.End);
                if (frontPrev)
                    m_viewClipperPrev.AddLine(edge.Start, edge.End);
            }
            else if (front || frontPrev)
            {
                var side = world.Sides[edge.SideId];
                if (RenderBlock.IsBlocked(side, world.Sectors[edge.FrontSectorId], world.Sectors[edge.BackSectorId]))
                {
                    if (front)
                        m_viewClipper.AddLine(edge.Start, edge.End);
                    if (frontPrev)
                        m_viewClipperPrev.AddLine(edge.Start, edge.End);
                }
            }
        }
    }

    private bool IsEntityOccludedByStaticVisibility(Entity entity)
    {
        int secId = entity.Sector.Id;
        if ((uint)secId < (uint)m_visibleSectorCheck.Length && m_visibleSectorCheck[secId] == m_staticVisCheckCount)
            return false;

        double pad = Math.Max(entity.Radius, 48.0);
        double minX = Math.Min(entity.Position.X, entity.PrevPosition.X) - pad;
        double maxX = Math.Max(entity.Position.X, entity.PrevPosition.X) + pad;
        double minY = Math.Min(entity.Position.Y, entity.PrevPosition.Y) - pad;
        double maxY = Math.Max(entity.Position.Y, entity.PrevPosition.Y) + pad;
        var box = new Box2D((minX, minY), (maxX, maxY));

        var pos2D = m_renderData.ViewPos3D.XY;
        var prevPos2D = m_renderData.ViewPosInterpolated;
        if (box.Contains(pos2D) || box.Contains(prevPos2D))
            return false;

        box.GetSpanningEdge(pos2D, out var x1, out var y1, out var x2, out var y2);
        if (!m_viewClipper.InsideAnyRange(x1, y1, x2, y2))
            return false;

        box.GetSpanningEdge(prevPos2D, out x1, out y1, out x2, out y2);
        return m_viewClipperPrev.InsideAnyRange(x1, y1, x2, y2);
    }

    private void TraverseBsp(IWorld world, RenderInfo renderInfo)
    {
        Frustum.SetFrustumPlanes(ref renderInfo.Uniforms.MvpNoPitch, ref m_frustumPlanes);

        m_geometryRenderer.ClearBsp();
        m_geometryRenderer.SetViewPosition(m_renderData.ViewPos3D, m_renderData.ViewPosInterpolated3D);

        m_viewClipperPrev.Clear();
        m_viewClipper.Clear();
        m_viewClipperPrev.Center = m_renderData.ViewPosInterpolated;
        m_viewClipper.Center = m_renderData.ViewPos3D.XY;

        RecursivelyRenderBsp((uint)world.BspTree.Nodes.Length - 1, m_renderData.ViewPos3D, m_renderData.ViewPos3D.XY, m_renderData.ViewPosInterpolated, world);
        m_lastTicker = world.GameTicker;
    }

    private unsafe void RecursivelyRenderBsp(uint nodeIndex, in Vec3D position, in Vec2D pos2D, in Vec2D prevPos2D, IWorld world)
    {
        while ((nodeIndex & BspNodeCompact.IsSubsectorBit) == 0)
        {
            ref var node = ref world.BspTree.Nodes[nodeIndex];
            if (!ShouldRenderBox(node.BoundingBox, pos2D, prevPos2D))
                return;

            var onRight = (node.SplitDelta.X * (position.Y - node.SplitStart.Y)) - (node.SplitDelta.Y * (position.X - node.SplitStart.X)) < 0;
            int front = *(byte*)&onRight;

            RecursivelyRenderBsp(node.Children[front], position, pos2D, prevPos2D, world);
            nodeIndex = node.Children[front ^ 1];
        }

        var subsector = world.BspTree.Subsectors[nodeIndex & BspNodeCompact.SubsectorMask];
        if (!ShouldRenderBox(subsector.BoundingBox, pos2D, prevPos2D))
            return;

        // Flats are rendered by sector, walls are rendered by subsector
        var hasRenderedSector = subsector.Sector.CheckCount == m_renderData.CheckCount;
        m_geometryRenderer.RenderSubsector(subsector, pos2D, prevPos2D, !hasRenderedSector);

        // Entities are rendered by the sector
        if (hasRenderedSector)
            return;

        subsector.Sector.CheckCount = m_renderData.CheckCount;

        var renderIndex = 0;
        for (var node = subsector.Sector.Entities.Head; node != null; node = node.Next)
        {
            if (node.Value.BlockmapCount == m_renderData.CheckCount)
                continue;
            node.Value.BlockmapCount = m_renderData.CheckCount;
            renderIndex = renderIndex % EntityRenderIndexMax;
            RenderEntity(world, node.Value, renderIndex++);
        }
    }

    private bool ShouldRenderBox(in Box2D box, in Vec2D pos2D, in Vec2D prevPos2D)
    {
        if (box.Contains(pos2D) || box.Contains(prevPos2D))
            return true;

        if (m_occlude && !m_frustumPlanes.BoxInFront(box))
            return false;

        // If not occluded in the first view clipper then don't check the second
        box.GetSpanningEdge(pos2D, out var x1, out var y1, out var x2, out var y2);
        if (!m_viewClipper.InsideAnyRange(x1, y1, x2, y2))
            return true;

        box.GetSpanningEdge(prevPos2D, out x1, out y1, out x2, out y2);
        return !m_viewClipperPrev.InsideAnyRange(x1, y1, x2, y2);
    }
}
