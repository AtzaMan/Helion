using System;
using Helion.Geometry.Boxes;
using Helion.Geometry.Vectors;
using Helion.Render;
using Helion.Render.Common.Shared;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Shared.World.ViewClipping;
using Helion.World;
using Helion.World.Blockmap;
using Helion.World.Bsp;
using Helion.World.Entities;

namespace Helion.Render.OpenGL.Renderers.Legacy.World;

public partial class LegacyWorldRenderer
{
    private const int MaxStaticVisSubsectors = 4096;
    private readonly ViewClipper m_viewClipperPrev = new();
    private readonly ViewClipper m_viewClipper = new();
    private FrustumPlanes m_frustumPlanes;
    private int[] m_visibleSubsectorCheck = [];
    private int[] m_visibleRenderBlockCheck = [];
    private int m_staticVisCheckCount;
    private bool m_hasStaticVisibility;
    private bool m_sameStaticVisViewPos;
    private bool m_hasWideViewCone;
    private Vec2D m_wideConeApex;
    private Vec2D m_wideConeLeftNormal;
    private Vec2D m_wideConeRightNormal;

    private void BuildStaticVisibility(IWorld world, RenderInfo renderInfo)
    {
        m_hasStaticVisibility = false;
        m_hasWideViewCone = false;
        if (world.BspTree.Nodes.Length == 0 || world.BspTree.Subsectors.Length == 0)
            return;

        if (m_visibleSubsectorCheck.Length < world.BspTree.Subsectors.Length)
            m_visibleSubsectorCheck = new int[world.BspTree.Subsectors.Length];
        if (m_visibleRenderBlockCheck.Length < world.RenderBlockmap.TotalBlocks)
            m_visibleRenderBlockCheck = new int[world.RenderBlockmap.TotalBlocks];

        if (++m_staticVisCheckCount == int.MaxValue)
        {
            Array.Clear(m_visibleSubsectorCheck);
            Array.Clear(m_visibleRenderBlockCheck);
            m_staticVisCheckCount = 1;
        }

        Frustum.SetFrustumPlanes(ref renderInfo.Uniforms.MvpNoPitch, ref m_frustumPlanes);

        Vec2D pos2D = m_renderData.ViewPos3D.XY;
        Vec2D prevPos2D = m_renderData.ViewPosInterpolated;
        m_sameStaticVisViewPos = pos2D == prevPos2D;

        // Build a generously widened horizontal view cone (+25 deg beyond viewport horizontal half-FOV)
        // so out-of-FOV cells and entities far off to the sides are skipped in O(1) while preserving
        // full visibility across fast mouse flicks between 35 Hz render ticks.
        if (m_occlude && renderInfo.Config != null && renderInfo.Viewport.Height > 0 && renderInfo.Viewport.Width > 0)
        {
            var fovInfo = Renderer.GetFieldOfViewInfo(renderInfo);
            double aspect = renderInfo.Viewport.Width / (double)renderInfo.Viewport.Height;
            double halfFovX = Math.Atan(Math.Tan(fovInfo.FovY * 0.5) * aspect);
            const double FlickMarginRad = 25.0 * (Math.PI / 180.0);
            const double MaxConeHalfAngleRad = 80.0 * (Math.PI / 180.0);
            double coneHalfAngle = halfFovX + FlickMarginRad;
            if (coneHalfAngle < MaxConeHalfAngleRad)
            {
                Vec2D viewDir = m_renderData.ViewDirection;
                double dirLenSq = viewDir.X * viewDir.X + viewDir.Y * viewDir.Y;
                if (dirLenSq > 1e-6)
                {
                    double invLen = 1.0 / Math.Sqrt(dirLenSq);
                    double fx = viewDir.X * invLen;
                    double fy = viewDir.Y * invLen;
                    double tanAlpha = Math.Tan(coneHalfAngle);
                    double backShift = 64.0;
                    if (!m_sameStaticVisViewPos)
                        backShift += Math.Sqrt((pos2D.X - prevPos2D.X) * (pos2D.X - prevPos2D.X) + (pos2D.Y - prevPos2D.Y) * (pos2D.Y - prevPos2D.Y));
                    Vec2D midPos = m_sameStaticVisViewPos ? pos2D : new Vec2D((pos2D.X + prevPos2D.X) * 0.5, (pos2D.Y + prevPos2D.Y) * 0.5);
                    m_wideConeApex = new Vec2D(midPos.X - fx * backShift, midPos.Y - fy * backShift);
                    m_wideConeLeftNormal = new Vec2D(fx * tanAlpha - fy, fy * tanAlpha + fx);
                    m_wideConeRightNormal = new Vec2D(fx * tanAlpha + fy, fy * tanAlpha - fx);
                    m_hasWideViewCone = true;
                }
            }
        }

        m_viewClipper.Clear();
        m_viewClipper.Center = pos2D;
        if (!m_sameStaticVisViewPos)
        {
            m_viewClipperPrev.Clear();
            m_viewClipperPrev.Center = prevPos2D;
        }

        // Always mark render block cells around the camera positions visible.
        const double CameraPad = 256.0;
        StampVisibleRenderBlocks(world.RenderBlockmap, new Box2D(pos2D, CameraPad));
        if (!m_sameStaticVisViewPos)
            StampVisibleRenderBlocks(world.RenderBlockmap, new Box2D(prevPos2D, CameraPad));

        int visitedSubsectors = 0;
        RecursivelyBuildStaticVisibility((uint)world.BspTree.Nodes.Length - 1, m_renderData.ViewPos3D, pos2D, prevPos2D, world, ref visitedSubsectors);
        if (visitedSubsectors <= MaxStaticVisSubsectors)
            m_hasStaticVisibility = true;
    }

    private bool BoxInWideCone(in Box2D box)
    {
        double ax = m_wideConeApex.X;
        double ay = m_wideConeApex.Y;
        double dxMin = box.Min.X - ax;
        double dxMax = box.Max.X - ax;
        double dyMin = box.Min.Y - ay;
        double dyMax = box.Max.Y - ay;

        double lnx = m_wideConeLeftNormal.X;
        double lny = m_wideConeLeftNormal.Y;
        bool inLeft = (dxMin * lnx + dyMin * lny) >= 0 |
                      (dxMax * lnx + dyMin * lny) >= 0 |
                      (dxMin * lnx + dyMax * lny) >= 0 |
                      (dxMax * lnx + dyMax * lny) >= 0;
        if (!inLeft)
            return false;

        double rnx = m_wideConeRightNormal.X;
        double rny = m_wideConeRightNormal.Y;
        return (dxMin * rnx + dyMin * rny) >= 0 |
               (dxMax * rnx + dyMin * rny) >= 0 |
               (dxMin * rnx + dyMax * rny) >= 0 |
               (dxMax * rnx + dyMax * rny) >= 0;
    }

    private unsafe void RecursivelyBuildStaticVisibility(uint nodeIndex, in Vec3D position, in Vec2D pos2D, in Vec2D prevPos2D, IWorld world, ref int visitedSubsectors)
    {
        bool samePos = m_sameStaticVisViewPos;
        while ((nodeIndex & BspNodeCompact.IsSubsectorBit) == 0)
        {
            if (visitedSubsectors > MaxStaticVisSubsectors || (m_viewClipper.IsAllClipped && (samePos || m_viewClipperPrev.IsAllClipped)))
                return;

            ref var node = ref world.BspTree.Nodes[nodeIndex];
            if (!ShouldRenderBoxStaticVis(node.BoundingBox, pos2D, prevPos2D, samePos))
                return;

            var onRight = (node.SplitDelta.X * (position.Y - node.SplitStart.Y)) - (node.SplitDelta.Y * (position.X - node.SplitStart.X)) < 0;
            int front = *(byte*)&onRight;

            RecursivelyBuildStaticVisibility(node.Children[front], position, pos2D, prevPos2D, world, ref visitedSubsectors);
            nodeIndex = node.Children[front ^ 1];
        }

        if (visitedSubsectors > MaxStaticVisSubsectors || (m_viewClipper.IsAllClipped && (samePos || m_viewClipperPrev.IsAllClipped)))
            return;

        var subsector = world.BspTree.Subsectors[nodeIndex & BspNodeCompact.SubsectorMask];
        if (!ShouldRenderBoxStaticVis(subsector.BoundingBox, pos2D, prevPos2D, samePos))
            return;

        if (++visitedSubsectors > MaxStaticVisSubsectors)
            return;

        // Track visibility per subsector (not per joined Sector.Id / Sector.GetBoundingBox()) so
        // disjoint monster-closet subsectors joined to visible play sectors never poison the map.
        int subId = subsector.Id;
        if ((uint)subId < (uint)m_visibleSubsectorCheck.Length)
            m_visibleSubsectorCheck[subId] = m_staticVisCheckCount;

        const double SubsectorStampPad = 96.0;
        StampVisibleRenderBlocks(world.RenderBlockmap, new Box2D(
            (subsector.BoundingBox.Min.X - SubsectorStampPad, subsector.BoundingBox.Min.Y - SubsectorStampPad),
            (subsector.BoundingBox.Max.X + SubsectorStampPad, subsector.BoundingBox.Max.Y + SubsectorStampPad)));

        for (int i = 0; i < subsector.SegCount; i++)
        {
            ref var edge = ref world.BspTree.Segments[subsector.SegIndex + i];
            if (edge.LineId == -1)
                continue;

            var dx = edge.End.X - edge.Start.X;
            var dy = edge.End.Y - edge.Start.Y;
            var front = (dx * (pos2D.Y - edge.Start.Y)) - (dy * (pos2D.X - edge.Start.X)) < 0;
            if (samePos)
            {
                if (!front)
                    continue;
                if (edge.BackSectorId == -1)
                {
                    m_viewClipper.AddLine(edge.Start, edge.End);
                }
                else
                {
                    var side = world.Sides[edge.SideId];
                    if (RenderBlock.IsBlocked(side, world.Sectors[edge.FrontSectorId], world.Sectors[edge.BackSectorId]))
                        m_viewClipper.AddLine(edge.Start, edge.End);
                }
                continue;
            }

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

    private bool ShouldRenderBoxStaticVis(in Box2D box, in Vec2D pos2D, in Vec2D prevPos2D, bool samePos)
    {
        if (box.Contains(pos2D) || (!samePos && box.Contains(prevPos2D)))
            return true;

        if (m_occlude && !m_frustumPlanes.BoxInFront(box))
            return false;

        box.GetSpanningEdge(pos2D, out var x1, out var y1, out var x2, out var y2);
        if (!m_viewClipper.InsideAnyRange(x1, y1, x2, y2))
            return true;

        if (samePos)
            return false;

        box.GetSpanningEdge(prevPos2D, out x1, out y1, out x2, out y2);
        return !m_viewClipperPrev.InsideAnyRange(x1, y1, x2, y2);
    }

    private void StampVisibleRenderBlocks(BlockMap renderBlockmap, in Box2D box)
    {
        int startX = Math.Max(0, (int)Math.Floor(box.Min.X - renderBlockmap.Origin.X) >> renderBlockmap.DimensionShift);
        int startY = Math.Max(0, (int)Math.Floor(box.Min.Y - renderBlockmap.Origin.Y) >> renderBlockmap.DimensionShift);
        int endX = Math.Min(renderBlockmap.Width - 1, (int)Math.Floor(box.Max.X - renderBlockmap.Origin.X) >> renderBlockmap.DimensionShift);
        int endY = Math.Min(renderBlockmap.Height - 1, (int)Math.Floor(box.Max.Y - renderBlockmap.Origin.Y) >> renderBlockmap.DimensionShift);
        int width = renderBlockmap.Width;
        int stamp = m_staticVisCheckCount;
        var checks = m_visibleRenderBlockCheck;
        for (int by = startY; by <= endY; by++)
        {
            int row = by * width;
            for (int bx = startX; bx <= endX; bx++)
                checks[row + bx] = stamp;
        }
    }

    private bool IsRenderBlockEntitiesVisible(int index, int bx, int by, int dimension, in Vec2D origin)
    {
        const double EntityCellPad = 256.0;
        double minX = bx * dimension + origin.X - EntityCellPad;
        double minY = by * dimension + origin.Y - EntityCellPad;
        var box = new Box2D((minX, minY), (minX + dimension + EntityCellPad * 2.0, minY + dimension + EntityCellPad * 2.0));

        if (m_hasWideViewCone && !BoxInWideCone(box))
            return false;

        // Fast-path: any cell overlapped by a visible subsector (stamped front-to-back before
        // back walls close m_viewClipper) must be traversed so entities in front of walls are never culled.
        if ((uint)index < (uint)m_visibleRenderBlockCheck.Length &&
            m_visibleRenderBlockCheck[index] == m_staticVisCheckCount)
            return true;

        // No visible subsector overlaps this cell. Skip only if the entire padded cell is occluded in both
        // view clippers, preserving exact equivalence with IsEntityOccludedByStaticVisibility.
        var pos2D = m_renderData.ViewPos3D.XY;
        var prevPos2D = m_renderData.ViewPosInterpolated;
        if (box.Contains(pos2D) || (!m_sameStaticVisViewPos && box.Contains(prevPos2D)))
            return true;

        box.GetSpanningEdge(pos2D, out var x1, out var y1, out var x2, out var y2);
        if (!m_viewClipper.InsideAnyRange(x1, y1, x2, y2))
            return true;

        if (m_sameStaticVisViewPos)
            return false;

        box.GetSpanningEdge(prevPos2D, out x1, out y1, out x2, out y2);
        return !m_viewClipperPrev.InsideAnyRange(x1, y1, x2, y2);
    }

    private bool IsEntityOccludedByStaticVisibility(Entity entity)
    {
        double pad = Math.Max(entity.Radius, 48.0);
        double minX = Math.Min(entity.Position.X, entity.PrevPosition.X) - pad;
        double maxX = Math.Max(entity.Position.X, entity.PrevPosition.X) + pad;
        double minY = Math.Min(entity.Position.Y, entity.PrevPosition.Y) - pad;
        double maxY = Math.Max(entity.Position.Y, entity.PrevPosition.Y) + pad;
        var box = new Box2D((minX, minY), (maxX, maxY));

        if (m_hasWideViewCone && pad <= 256.0 && !BoxInWideCone(box))
            return true;

        int subId = entity.SubsectorId;
        if ((uint)subId < (uint)m_visibleSubsectorCheck.Length && m_visibleSubsectorCheck[subId] == m_staticVisCheckCount)
            return false;

        var pos2D = m_renderData.ViewPos3D.XY;
        var prevPos2D = m_renderData.ViewPosInterpolated;
        if (box.Contains(pos2D) || (!m_sameStaticVisViewPos && box.Contains(prevPos2D)))
            return false;

        box.GetSpanningEdge(pos2D, out var x1, out var y1, out var x2, out var y2);
        if (!m_viewClipper.InsideAnyRange(x1, y1, x2, y2))
            return false;

        if (m_sameStaticVisViewPos)
            return true;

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
