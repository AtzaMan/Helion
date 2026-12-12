using System;
using GlmSharp;
using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Renderers.Legacy.World.Entities;
using Helion.Render.OpenGL.Renderers.Legacy.World.Geometry.Static;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shared;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Resources.Voxels;
using Helion.Util;
using Helion.World;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Sectors;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Voxels;

/// <summary>
/// Renders 3D first-person HUD weapon voxels (main weapon frame + optional muzzle flash frame)
/// in a depth-cleared perspective pass matching Doom weapon bobbing, raising/lowering, sector lighting,
/// fullbright, invulnerability, and partial invisibility fuzz.
/// </summary>
public sealed class VoxelHudRenderer
{
    private readonly ArchiveCollection m_archiveCollection;
    private readonly WorldRenderPrograms m_programs;
    private readonly VoxelInstanceVertex[] m_singleInstance = new VoxelInstanceVertex[1];

    internal VoxelHudRenderer(ArchiveCollection archiveCollection, WorldRenderPrograms programs)
    {
        m_archiveCollection = archiveCollection;
        m_programs = programs;
    }

    public bool HasHudVoxelWeapon(IWorld world, bool renderVoxels, bool chaseCam, bool drawAutomap)
    {
        if (!renderVoxels || chaseCam || drawAutomap || !world.DrawHud || !m_archiveCollection.Voxels.HasAnyVoxels)
            return false;

        var player = world.GetCameraPlayer();
        if (player.ScriptHideWeapon)
            return false;

        var animWeapon = player.AnimationWeapon;
        if (animWeapon == null)
            return false;

        if (GetVoxelForFrame(animWeapon.FrameState.Frame) != null)
            return true;

        if (animWeapon.FlashState.Frame.BranchType != ActorStateBranch.Stop &&
            GetVoxelForFrame(animWeapon.FlashState.Frame) != null)
            return true;

        return false;
    }

    public void RenderWeapon(IWorld world, RenderInfo renderInfo, VoxelRenderer voxelRenderer)
    {
        var player = world.GetCameraPlayer();
        if (player.ScriptHideWeapon)
            return;

        var animWeapon = player.AnimationWeapon;
        if (animWeapon == null)
            return;

        var mainDef = GetVoxelForFrame(animWeapon.FrameState.Frame);
        var flashDef = animWeapon.FlashState.Frame.BranchType != ActorStateBranch.Stop
            ? GetVoxelForFrame(animWeapon.FlashState.Frame)
            : null;

        if (mainDef == null && flashDef == null)
            return;

        GL.Clear(ClearBufferMask.DepthBufferBit);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthMask(true);
        GL.Enable(EnableCap.CullFace);
        GL.CullFace(TriangleFace.Back);

        // Camera-local perspective matrix looking along +X with +Z up, matching Helion world orientation
        mat4 hudProj = Renderer.GetProjection(renderInfo);
        mat4 hudView = mat4.LookAt(vec3.Zero, new vec3(1f, 0f, 0f), new vec3(0f, 0f, 1f));
        mat4 hudMvp = hudProj * hudView;

        var program = m_programs.VoxelProgram.Program;
        program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        VoxelRenderer.SetUniforms(program, renderInfo);
        program.Mvp(hudMvp);
        program.MvpNoPitch(hudMvp);
        program.ViewPos(Vec3F.Zero);
        program.TimeFrac(1.0f);

        Vec2D prevOffset = player.PrevWeaponOffset + player.PrevWeaponBobOffset;
        Vec2D curOffset = player.WeaponOffset + player.WeaponBobOffset;
        Vec2D interpOffset = prevOffset.Interpolate(curOffset, renderInfo.TickFraction);

        var powerup = player.Inventory.GetPowerup(PowerupType.Invisibility);
        int fuzz = powerup is { DrawPowerupEffect: true } ? 1 : 0;

        if (mainDef != null)
            DrawSingleHudVoxel(world, player, animWeapon.FrameState.Frame, mainDef, interpOffset, fuzz, renderInfo, voxelRenderer);

        if (flashDef != null)
            DrawSingleHudVoxel(world, player, animWeapon.FlashState.Frame, flashDef, interpOffset, fuzz, renderInfo, voxelRenderer);

        program.Unbind();
    }

    private void DrawSingleHudVoxel(
        IWorld world,
        Player player,
        EntityFrame frame,
        VoxelDefinition def,
        Vec2D interpOffset,
        int fuzz,
        RenderInfo renderInfo,
        VoxelRenderer voxelRenderer)
    {
        var mesh = voxelRenderer.GetOrCreateMesh(def);
        if (mesh == null || mesh.IndexCount == 0)
            return;

        // Map Doom HUD weapon offset (ready = (0, 32)) into camera-local +X forward / -Y right / +Z up coordinates
        double dx = interpOffset.X;
        double dy = interpOffset.Y - 32.0;
        var basePos = new Vec3F(
            (float)(18.0 + def.XOffset),
            (float)(-dx * 0.12 - def.YOffset),
            (float)(-10.0 - dy * 0.12 + def.ZOffset));

        var xform = VoxelTransform.Compute(
            def,
            actorYawRad: 0.0,
            actorPitchRad: 0.0,
            actorRollRad: 0.0,
            spriteRotationRad: 0.0,
            velocity: Vec3D.Zero,
            actorScaleX: 1.0,
            actorScaleY: 1.0,
            mirrorX: false,
            isDropped: false,
            smoothGametick: world.Gametick + renderInfo.TickFraction);

        int lightLevel;
        if (frame.Properties.Bright || player.DrawFullBright() || player.HasLightAmp())
        {
            lightLevel = 255;
        }
        else if (Sector3D.TryGetValidViewLightSector3D(player, out var lightSector3D))
        {
            lightLevel = lightSector3D.LightLevel;
        }
        else
        {
            var renderSector = player.Sector.GetRenderSector(player.Sector, player.Position.Z + player.ViewHeight);
            lightLevel = (renderSector.SetTransferFloorLightSector.LightLevel + renderSector.SetTransferCeilingLightSector.LightLevel) / 2;
        }

        var sector = player.LightSector3D ?? player.Sector.GetRenderSector(renderInfo.TransferHeightView);
        int lightBufferIdx = Renderer.GetLightBufferIndex(
            sector,
            WorldStatic.Sector3D && sector.Sectors3D.Length > 0 ? LightBufferType.Wall : LightBufferType.Floor);

        m_singleInstance[0] = new VoxelInstanceVertex
        {
            Pos = basePos,
            PrevPos = basePos,
            Row0 = xform.Row0,
            Row1 = xform.Row1,
            Row2 = xform.Row2,
            SurfaceOptions = VertexOptions.EntityPackSurface(1.0f, fuzz, 0, 0, lightLevel),
            RenderOptions = VertexOptions.EntityPackRender(lightBufferIdx, 0)
        };

        mesh.BindPaletteTexture();
        if (xform.NegativeDeterminant)
            GL.CullFace(TriangleFace.Front);
        mesh.DrawInstances(m_singleInstance);
        voxelRenderer.RecordHudVoxelDraw(mesh.IndexCount);
        if (xform.NegativeDeterminant)
            GL.CullFace(TriangleFace.Back);
    }

    private VoxelDefinition? GetVoxelForFrame(EntityFrame frame) =>
        m_archiveCollection.Voxels.GetVoxel(frame.SpriteIndex, frame.Frame);
}
