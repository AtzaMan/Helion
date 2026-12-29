using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using GlmSharp;
using Helion.Geometry.Boxes;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Renderers.Legacy.World;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Shared.World.ViewClipping;
using Helion.Tests.Unit.GameAction;
using Helion.World;
using Helion.World.Geometry.Sectors;
using Xunit;

namespace Helion.Tests.Unit.Render;

[Collection("GameActions")]
public class StaticVisibilityRenderBlockTests
{
    [Fact(DisplayName = "IsRenderBlockEntitiesVisible preserves off-center visible sector cells even when outer walls close ViewClipper")]
    public void OffCenterVisibleSectorCellsAreNeverCulledByOuterWalls()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(OffCenterVisibleSectorCellsAreNeverCulledByOuterWalls),
            _ => { },
            cacheWorld: false);

        var renderer = (LegacyWorldRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyWorldRenderer));
        GC.SuppressFinalize(renderer);
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        var vc = new ViewClipper();
        var vcPrev = new ViewClipper();
        typeof(LegacyWorldRenderer).GetField("m_viewClipper", BF)!.SetValue(renderer, vc);
        typeof(LegacyWorldRenderer).GetField("m_viewClipperPrev", BF)!.SetValue(renderer, vcPrev);
        typeof(LegacyWorldRenderer).GetField("m_visibleSubsectorCheck", BF)!.SetValue(renderer, new int[world.BspTree.Subsectors.Length]);
        typeof(LegacyWorldRenderer).GetField("m_visibleRenderBlockCheck", BF)!.SetValue(renderer, new int[world.RenderBlockmap.TotalBlocks]);
        typeof(LegacyWorldRenderer).GetField("m_staticVisCheckCount", BF)!.SetValue(renderer, 1);
        typeof(LegacyWorldRenderer).GetField("m_occlude", BF)!.SetValue(renderer, true);

        // Place camera at origin of an open arena and close ViewClipper 360 degrees using far outer walls at ±2048.
        var camPos = new Vec3D(world.Player.Position.X, world.Player.Position.Y, world.Player.Position.Z + 41.0);
        var renderDataField = typeof(LegacyWorldRenderer).GetField("m_renderData", BF)!;
        object renderData = Activator.CreateInstance(renderDataField.FieldType)!;
        renderDataField.FieldType.GetField("ViewPos3D", BF)!.SetValue(renderData, camPos);
        renderDataField.FieldType.GetField("ViewPosInterpolated", BF)!.SetValue(renderData, camPos.XY);
        renderDataField.FieldType.GetField("ViewPosInterpolated3D", BF)!.SetValue(renderData, camPos);
        renderDataField.FieldType.GetField("ViewDirection", BF)!.SetValue(renderData, new Vec2D(1.0, 0.0));
        renderDataField.SetValue(renderer, renderData);

        vc.Center = camPos.XY;
        vcPrev.Center = camPos.XY;
        var p0 = new Vec2D(camPos.X - 2048, camPos.Y - 2048);
        var p1 = new Vec2D(camPos.X + 2048, camPos.Y - 2048);
        var p2 = new Vec2D(camPos.X + 2048, camPos.Y + 2048);
        var p3 = new Vec2D(camPos.X - 2048, camPos.Y + 2048);
        vc.AddLine(p0, p1); vc.AddLine(p1, p2); vc.AddLine(p2, p3); vc.AddLine(p3, p0);
        vcPrev.AddLine(p0, p1); vcPrev.AddLine(p1, p2); vcPrev.AddLine(p2, p3); vcPrev.AddLine(p3, p0);
        vc.IsAllClipped.Should().BeTrue("far outer arena walls close the full 360-degree view clipper");

        // Stamp a visible arena box extending 1200 units forward and ±1000 units off-center (left & right).
        var stampMethod = typeof(LegacyWorldRenderer).GetMethod("StampVisibleRenderBlocks", BF)!;
        var visibleBox = new Box2D((camPos.X - 256, camPos.Y - 1000), (camPos.X + 1200, camPos.Y + 1000));
        stampMethod.Invoke(renderer, [world.RenderBlockmap, visibleBox]);

        var isCellVisibleMethod = typeof(LegacyWorldRenderer).GetMethod("IsRenderBlockEntitiesVisible", BF)!;
        var rb = world.RenderBlockmap;

        // Off-center right cell inside the visible arena (well outside camera's own cell!) MUST be visible.
        var offCenterRight = new Vec3D(camPos.X + 900, camPos.Y - 700, camPos.Z);
        int rightIdx = rb.GetBlockIndex(offCenterRight);
        rightIdx.Should().BeGreaterThanOrEqualTo(0);
        int rightBx = rightIdx % rb.Width;
        int rightBy = rightIdx / rb.Width;
        bool rightVis = (bool)isCellVisibleMethod.Invoke(renderer, [rightIdx, rightBx, rightBy, rb.Dimension, rb.Origin])!;
        rightVis.Should().BeTrue("off-center cells overlapped by a visible sector must never be culled by far walls behind them");

        // Off-center left cell inside the visible arena MUST also be visible.
        var offCenterLeft = new Vec3D(camPos.X + 900, camPos.Y + 700, camPos.Z);
        int leftIdx = rb.GetBlockIndex(offCenterLeft);
        leftIdx.Should().BeGreaterThanOrEqualTo(0);
        int leftBx = leftIdx % rb.Width;
        int leftBy = leftIdx / rb.Width;
        bool leftVis = (bool)isCellVisibleMethod.Invoke(renderer, [leftIdx, leftBx, leftBy, rb.Dimension, rb.Origin])!;
        leftVis.Should().BeTrue("off-center left cells overlapped by a visible sector must stay visible");

        // A cell far outside the stamped arena and strictly occluded by the closed outer walls MUST be culled.
        int occludedIdx = -1;
        int occBx = 0, occBy = 0;
        for (int by = 0; by < rb.Height && occludedIdx < 0; by++)
        {
            for (int bx = 0; bx < rb.Width; bx++)
            {
                double cx = bx * rb.Dimension + rb.Origin.X + rb.Dimension * 0.5;
                double cy = by * rb.Dimension + rb.Origin.Y + rb.Dimension * 0.5;
                if (Math.Abs(cx - camPos.X) > 2600 || Math.Abs(cy - camPos.Y) > 2600)
                {
                    occludedIdx = by * rb.Width + bx;
                    occBx = bx;
                    occBy = by;
                    break;
                }
            }
        }
        if (occludedIdx >= 0)
        {
            bool occVis = (bool)isCellVisibleMethod.Invoke(renderer, [occludedIdx, occBx, occBy, rb.Dimension, rb.Origin])!;
            occVis.Should().BeFalse("cells with no visible sectors behind closed outer walls should still be culled in O(1)");
        }
    }

    [Fact(DisplayName = "BuildStaticVisibility RenderBlockmap cell visibility is a strict superset of per-entity static visibility")]
    public void BuildStaticVisibilityRenderBlockIsSupersetOfEntityVisibility()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(BuildStaticVisibilityRenderBlockIsSupersetOfEntityVisibility),
            _ => { },
            cacheWorld: false);

        var renderer = (LegacyWorldRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyWorldRenderer));
        GC.SuppressFinalize(renderer);
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        typeof(LegacyWorldRenderer).GetField("m_viewClipper", BF)!.SetValue(renderer, new ViewClipper());
        typeof(LegacyWorldRenderer).GetField("m_viewClipperPrev", BF)!.SetValue(renderer, new ViewClipper());
        typeof(LegacyWorldRenderer).GetField("m_visibleSubsectorCheck", BF)!.SetValue(renderer, Array.Empty<int>());
        typeof(LegacyWorldRenderer).GetField("m_visibleRenderBlockCheck", BF)!.SetValue(renderer, Array.Empty<int>());
        typeof(LegacyWorldRenderer).GetField("m_occlude", BF)!.SetValue(renderer, true);

        // Spawn test monsters across the map
        var p = world.Player.Position;
        Vec3D[] offsets = [new(256, 0, 0), new(512, 320, 0), new(512, -320, 0), new(768, 512, 0), new(768, -512, 0)];
        foreach (var ofs in offsets)
            world.EntityManager.Create("DoomImp", p + ofs);

        var cam = new OldCamera(p.Float + new Vec3F(0, 0, 41), p.Float + new Vec3F(0, 0, 41), (float)world.Player.AngleRadians, 0f);
        var renderInfo = new RenderInfo();
        renderInfo.Uniforms.MvpNoPitch = mat4.Perspective((float)Math.PI / 2f, 1110f / 870f, 0.2f, 65536f) *
            mat4.LookAt(new vec3(cam.Position.X, cam.Position.Z, -cam.Position.Y),
                new vec3(cam.Position.X + cam.Direction.X, cam.Position.Z, -(cam.Position.Y + cam.Direction.Y)),
                new vec3(0, 1, 0));

        var renderDataField = typeof(LegacyWorldRenderer).GetField("m_renderData", BF)!;
        object renderData = Activator.CreateInstance(renderDataField.FieldType)!;
        renderDataField.FieldType.GetField("ViewPos3D", BF)!.SetValue(renderData, cam.Position.Double);
        renderDataField.FieldType.GetField("ViewPosInterpolated", BF)!.SetValue(renderData, cam.PositionInterpolated.XY.Double);
        renderDataField.FieldType.GetField("ViewPosInterpolated3D", BF)!.SetValue(renderData, cam.PositionInterpolated.Double);
        renderDataField.FieldType.GetField("ViewDirection", BF)!.SetValue(renderData, cam.Direction.XY.Double);
        renderDataField.SetValue(renderer, renderData);

        var buildMethod = typeof(LegacyWorldRenderer).GetMethod("BuildStaticVisibility", BF)!;
        var isEntOccluded = typeof(LegacyWorldRenderer).GetMethod("IsEntityOccludedByStaticVisibility", BF)!;
        var isCellVisible = typeof(LegacyWorldRenderer).GetMethod("IsRenderBlockEntitiesVisible", BF)!;

        buildMethod.Invoke(renderer, [world, renderInfo]);
        bool hasVis = (bool)typeof(LegacyWorldRenderer).GetField("m_hasStaticVisibility", BF)!.GetValue(renderer)!;
        hasVis.Should().BeTrue();

        var rb = world.RenderBlockmap;
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.RenderBlock < 0)
                continue;

            bool entOccluded = (bool)isEntOccluded.Invoke(renderer, [e])!;
            if (!entOccluded)
            {
                int bx = e.RenderBlock % rb.Width;
                int by = e.RenderBlock / rb.Width;
                bool cellVis = (bool)isCellVisible.Invoke(renderer, [e.RenderBlock, bx, by, rb.Dimension, rb.Origin])!;
                cellVis.Should().BeTrue($"entity {e.Definition.Name} at {e.Position} is visible so its RenderBlock cell ({bx},{by}) must also be visible");
            }
        }
    }

    [Fact(DisplayName = "Per-subsector static visibility culls unseen subsectors of a joined sector and out-of-wide-cone cells")]
    public void PerSubsectorVisibilityCullsUnseenSubsectorsAndOutOfWideConeCells()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(PerSubsectorVisibilityCullsUnseenSubsectorsAndOutOfWideConeCells),
            _ => { },
            cacheWorld: false);

        var renderer = (LegacyWorldRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyWorldRenderer));
        GC.SuppressFinalize(renderer);
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        var vc = new ViewClipper();
        var vcPrev = new ViewClipper();
        int subCount = world.BspTree.Subsectors.Length;
        subCount.Should().BeGreaterThan(1);
        var visSub = new int[subCount];
        typeof(LegacyWorldRenderer).GetField("m_viewClipper", BF)!.SetValue(renderer, vc);
        typeof(LegacyWorldRenderer).GetField("m_viewClipperPrev", BF)!.SetValue(renderer, vcPrev);
        typeof(LegacyWorldRenderer).GetField("m_visibleSubsectorCheck", BF)!.SetValue(renderer, visSub);
        typeof(LegacyWorldRenderer).GetField("m_visibleRenderBlockCheck", BF)!.SetValue(renderer, new int[world.RenderBlockmap.TotalBlocks]);
        typeof(LegacyWorldRenderer).GetField("m_staticVisCheckCount", BF)!.SetValue(renderer, 5);
        typeof(LegacyWorldRenderer).GetField("m_hasStaticVisibility", BF)!.SetValue(renderer, true);
        typeof(LegacyWorldRenderer).GetField("m_occlude", BF)!.SetValue(renderer, true);
        // Configure a realistic 90-degree horizontal FOV widened cone (halfFov 45 + 25 = 70 deg)
        double tanAlpha = Math.Tan(70.0 * Math.PI / 180.0);
        var camPos = new Vec3D(world.Player.Position.X, world.Player.Position.Y, world.Player.Position.Z + 41.0);
        typeof(LegacyWorldRenderer).GetField("m_hasWideViewCone", BF)!.SetValue(renderer, true);
        typeof(LegacyWorldRenderer).GetField("m_wideConeApex", BF)!.SetValue(renderer, camPos.XY - new Vec2D(64.0, 0.0));
        typeof(LegacyWorldRenderer).GetField("m_wideConeLeftNormal", BF)!.SetValue(renderer, new Vec2D(tanAlpha, 1.0));
        typeof(LegacyWorldRenderer).GetField("m_wideConeRightNormal", BF)!.SetValue(renderer, new Vec2D(tanAlpha, -1.0));
        var renderDataField = typeof(LegacyWorldRenderer).GetField("m_renderData", BF)!;
        object renderData = Activator.CreateInstance(renderDataField.FieldType)!;
        renderDataField.FieldType.GetField("ViewPos3D", BF)!.SetValue(renderData, camPos);
        renderDataField.FieldType.GetField("ViewPosInterpolated", BF)!.SetValue(renderData, camPos.XY);
        renderDataField.FieldType.GetField("ViewPosInterpolated3D", BF)!.SetValue(renderData, camPos);
        renderDataField.FieldType.GetField("ViewDirection", BF)!.SetValue(renderData, new Vec2D(1.0, 0.0));
        renderDataField.SetValue(renderer, renderData);

        // Close clipper 360 degrees so unseen subsectors are strictly occluded unless stamped
        vc.Center = camPos.XY;
        vcPrev.Center = camPos.XY;
        var p0 = new Vec2D(camPos.X - 64, camPos.Y - 64);
        var p1 = new Vec2D(camPos.X + 64, camPos.Y - 64);
        var p2 = new Vec2D(camPos.X + 64, camPos.Y + 64);
        var p3 = new Vec2D(camPos.X - 64, camPos.Y + 64);
        vc.AddLine(p0, p1); vc.AddLine(p1, p2); vc.AddLine(p2, p3); vc.AddLine(p3, p0);
        vcPrev.AddLine(p0, p1); vcPrev.AddLine(p1, p2); vcPrev.AddLine(p2, p3); vcPrev.AddLine(p3, p0);

        // Find an entity in front of the camera and simulate a joined sector where subsector A is visible
        // while subsector B (in the same map) is NOT marked visible.
        var visibleEnt = world.EntityManager.Create("DoomImp", camPos + new Vec3D(256, 0, -41))!;
        var hiddenEnt = world.EntityManager.Create("DoomImp", camPos + new Vec3D(512, 0, -41))!;
        int visSubId = visibleEnt.SubsectorId;
        int hidSubId = hiddenEnt.SubsectorId;
        if (hidSubId == visSubId)
        {
            // Force a distinct subsector ID on hiddenEnt to model a distant joined monster-closet subsector
            hidSubId = (visSubId + 1) % subCount;
            hiddenEnt.SubsectorId = hidSubId;
        }
        visSub[visSubId] = 5; // Only visibleEnt's subsector is stamped visible

        var isEntOccluded = typeof(LegacyWorldRenderer).GetMethod("IsEntityOccludedByStaticVisibility", BF)!;
        ((bool)isEntOccluded.Invoke(renderer, [visibleEnt])!).Should().BeFalse("entity in a visible subsector inside the view cone must remain visible");
        ((bool)isEntOccluded.Invoke(renderer, [hiddenEnt])!).Should().BeTrue("entity in an unseen subsector behind a closed clipper must be occluded even if another subsector of its sector is visible");

        // An entity far behind the widened horizontal cone must be culled even if its subsector were marked visible
        var behindEnt = world.EntityManager.Create("DoomImp", camPos + new Vec3D(-512, 0, -41))!;
        visSub[behindEnt.SubsectorId] = 5;
        ((bool)isEntOccluded.Invoke(renderer, [behindEnt])!).Should().BeTrue("entity far behind the widened horizontal cone apex must be culled");

        // RenderBlock cell well outside the widened horizontal cone must be culled even if stamped
        var stampMethod = typeof(LegacyWorldRenderer).GetMethod("StampVisibleRenderBlocks", BF)!;
        var isCellVisible = typeof(LegacyWorldRenderer).GetMethod("IsRenderBlockEntitiesVisible", BF)!;
        var rb = world.RenderBlockmap;
        int outConeIdx = -1, obx = 0, oby = 0;
        for (int by = 0; by < rb.Height && outConeIdx < 0; by++)
        {
            for (int bx = 0; bx < rb.Width; bx++)
            {
                double minX = bx * rb.Dimension + rb.Origin.X;
                double maxX = minX + rb.Dimension;
                double minY = by * rb.Dimension + rb.Origin.Y;
                double maxY = minY + rb.Dimension;
                // Pick a cell completely behind the wide cone apex (maxX < apex.X - 256)
                if (maxX < camPos.X - 320.0)
                {
                    outConeIdx = by * rb.Width + bx;
                    obx = bx;
                    oby = by;
                    stampMethod.Invoke(renderer, [rb, new Box2D((minX + 1, minY + 1), (maxX - 1, maxY - 1))]);
                    break;
                }
            }
        }
        outConeIdx.Should().BeGreaterThanOrEqualTo(0);
        ((bool)isCellVisible.Invoke(renderer, [outConeIdx, obx, oby, rb.Dimension, rb.Origin])!).Should().BeFalse(
            "render block cells completely outside the widened horizontal view cone must be culled");
    }
}
