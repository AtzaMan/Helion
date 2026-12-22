using Helion.Geometry.Vectors;
using Helion.Render.OpenGL.Renderers.Legacy.World.Data;
using Helion.Render.OpenGL.Renderers.Legacy.World.Geometry.Static;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Shared.World.ViewClipping;
using Helion.Render.OpenGL.Texture.Legacy;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Container;
using Helion.Util.Profiling.Timers;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition;
using Helion.World.Geometry.Sectors;
using Helion.ZScript.Runtime;
using OpenTK.Graphics.OpenGL;
using System;
using System.Collections.Generic;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Entities;

public sealed class EntityRenderer : StyleRendererBase, IDisposable
{
    const int MinBarWidth = 20;
    const int MaxBarWidth = 80;
    const int MinHealth = 20;
    const int MaxHealth = 4000;
    const int RenderPoolSize = 512;

    private readonly IConfig m_config;
    private readonly LegacyGLTextureManager m_textureManager;
    private readonly RenderDataManager<EntityVertex> m_dataManager;
    private readonly DynamicArray<SpriteDefinition?> m_spriteDefs = new(1024);
    private readonly SpriteRotation m_nullSpriteRotation;
    private readonly ArchiveCollection m_archiveCollection;
    private readonly RenderDataPool<EntityVertex> m_renderDataPoolArray;
    private readonly RenderDataPool<EntityVertex> m_renderDataPoolOverflow;
    private readonly RenderProfiler m_renderProfiler;
    private readonly WorldRenderPrograms m_programs;
    private TransferHeightView m_transferHeightView = TransferHeightView.Middle;
    private bool m_spriteAlpha;
    private bool m_spriteClip;
    private bool m_healthBars;
    private bool m_attackIndicator;
    private bool m_vanillaRender;
    private int m_healthBarLimit;
    private int m_spriteClipMin;
    private float m_spriteClipFactorMax;
    private bool m_disposed;

    internal EntityRenderer(IConfig config, LegacyGLTextureManager textureManager, ArchiveCollection archiveCollection, RenderProfiler renderProfiler, WorldRenderPrograms programs)
    {
        m_config = config;
        m_textureManager = textureManager;
        m_archiveCollection = archiveCollection;
        m_nullSpriteRotation = m_textureManager.NullSpriteRotation;
        m_programs = programs;

        // Most things will be in the 5 texture array buckets. Anything that falls outside at runtime will end up in the overflow pool.
        // These come from sprites using colormaps in true color mode that need to be regenerated. (Blood colors, dehacked frames specifying a color map)
        m_renderDataPoolArray = new(m_programs.EntityProgram, 64, 8192);
        m_renderDataPoolOverflow = new(m_programs.EntityProgram, RenderPoolSize, 128);

        m_dataManager = new(m_programs.EntityProgram, textureManager.BlackTexture, m_renderDataPoolArray, m_renderDataPoolOverflow, OnDraw);
        m_spriteAlpha = m_config.Render.SpriteTransparency;
        m_spriteClip = m_config.Render.SpriteClip;
        m_spriteClipMin = m_config.Render.SpriteClipMin;
        m_vanillaRender = m_config.Render.VanillaRender;
        m_spriteClipFactorMax = (float)m_config.Render.SpriteClipFactorMax.Value;
        m_renderProfiler = renderProfiler;
    }

    private void OnDraw(int vertexCount)
    {
        m_renderProfiler.DrawCounts.Sprites++;
        m_renderProfiler.VertexCounts.Sprites += vertexCount;
    }

    ~EntityRenderer()
    {
        PerformDispose();
    }

    public bool HasDataToRenderByStyle(RenderDataStyle style) => m_dataManager.HasDataToRenderByStyle(style);

    public bool HasOitAlphaToRender() => m_dataManager.HasDataToRenderByStyle(RenderDataStyle.Translucent);

    public bool HasDirectBlendToRender() =>
        m_dataManager.HasDataToRenderByStyle(RenderDataStyle.Add) ||
        m_dataManager.HasDataToRenderByStyle(RenderDataStyle.ColorAdd) ||
        m_dataManager.HasDataToRenderByStyle(RenderDataStyle.Subtract);

    public override bool HasStyleToRender(RenderDataStyle style)
    {
        return m_dataManager.HasDataToRenderByStyle(style);
    }

    public override void Render(RenderDataStyle style)
    {
        GL.Disable(EnableCap.CullFace);
        m_dataManager.RenderByRenderStyle(style);
        GL.Enable(EnableCap.CullFace);
    }

    public void UpdateTo(IWorld world)
    {
        m_renderDataPoolOverflow.RefillPool(RenderPoolSize / 4);
    }
    
    public void Clear(IWorld world)
    {
        m_dataManager.Clear();
        m_spriteAlpha = m_config.Render.SpriteTransparency;
        m_spriteClip = m_config.Render.SpriteClip;
        m_spriteClipMin = m_config.Render.SpriteClipMin;
        m_spriteClipFactorMax = (float)m_config.Render.SpriteClipFactorMax;
        m_healthBars = m_config.Render.HealthBar.Enable;
        m_attackIndicator = m_config.Render.HealthBar.AttackIndicator;
        m_healthBarLimit = m_config.Render.HealthBar.HealthLimit;
        m_vanillaRender = m_config.Render.VanillaRender;
    }

    private static uint CalculateRotation(uint viewAngle, uint entityAngle)
    {
        // The rotation angle in diamond angle format. This is equal to 180
        // degrees + 22.5 degrees. See <see cref="CalculateRotation"/> docs
        // for more information.
        const uint SpriteFrameRotationAngle = 9 * (uint.MaxValue / 16);

        // This works as follows:
        //
        // First we find the angle that we have to the entity. Since
        // facing along with the actor (ex: looking at their back) wants to
        // give us the opposite rotation side, we add 180 degrees to our
        // angle delta.
        //
        // Then we add 22.5 degrees to that as well because we don't want
        // a transition when we hit 180 degrees... we'd rather have ranges
        // of [180 - 22.5, 180 + 22.5] be the angle rather than the range
        // [180 - 45, 180].
        //
        // Then we can do a bit shift trick which converts the higher order
        // three bits into the angle rotation between 0 - 7.
        return unchecked((viewAngle - entityAngle + SpriteFrameRotationAngle) >> 29);
    }

    private int GetOffsetZ(Entity entity, GLLegacyTexture texture, bool isFlatSprite, bool isRollSprite)
    {
        bool skipClip = isFlatSprite || isRollSprite || m_vanillaRender ||
            entity.Definition.Flags.Missile() || entity.Definition.Flags.NoGravity() ||
            entity.Sector.Flood || entity.Sector.Floor.NoRender;
        bool isInventoryPickup = entity.Definition.IsInventory && entity.ScriptSpriteIndex < 0;
        double texScaleY = texture.TextureScale.Y > 0 ? texture.TextureScale.Y : 1.0;
        return ComputeSpriteOffsetZ(
            texture.Height,
            texture.Offset.Y,
            texture.BlankRowsFromBottom,
            texScaleY,
            entity.Scale.Y,
            entity.Position.Z - entity.HighestFloorSector.Floor.Z,
            skipClip,
            isInventoryPickup,
            m_spriteClip,
            m_spriteClipMin,
            m_spriteClipFactorMax);
    }

    public static int ComputeSpriteOffsetZ(
        int textureHeight,
        int textureOffsetY,
        int blankRowsFromBottom,
        double texScaleY,
        double entityScaleY,
        double zAboveFloor,
        bool skipClip,
        bool isInventoryPickup,
        bool spriteClip,
        int spriteClipMin,
        float spriteClipFactorMax)
    {
        int offsetAmount = textureOffsetY - textureHeight;
        if (skipClip || offsetAmount >= 0)
            return offsetAmount;

        // Respect intentional deep below-origin sprite offsets (matching GZDoom's Smart sprite-clip threshold:
        // >10 texture-scaled units AND >25% of visible sprite height extending below origin, e.g. NashGoreSquishyGibs
        // SQSHA0 which is 80px tall with Offset.Y = 49 so its top aligns exactly to CeilingZ when scaled by h/49).
        // Clamping such sprites up to the floor shifts their tops far above ceilings and into open sky.
        if (!isInventoryPickup)
        {
            int visibleHeight = textureHeight - blankRowsFromBottom;
            int visibleSink = -offsetAmount - blankRowsFromBottom;
            if (visibleHeight > 0 && visibleSink > 0 &&
                visibleSink * texScaleY > 10.0 &&
                visibleSink * 4 > visibleHeight)
            {
                return offsetAmount;
            }
        }

        if (!spriteClip || textureHeight * texScaleY < spriteClipMin || isInventoryPickup)
            return MathHelper.Max(offsetAmount, -blankRowsFromBottom);

        if (zAboveFloor < textureOffsetY * entityScaleY * texScaleY)
        {
            // Truncate to integer pixel amount. This helps the jumpiness for the stock large torches.
            int maxHeight = (int)((textureHeight - blankRowsFromBottom) * spriteClipFactorMax);
            if (-offsetAmount > maxHeight)
                offsetAmount = -maxHeight - blankRowsFromBottom;
            return offsetAmount;
        }

        return offsetAmount;
    }

    private SpriteRotation GetSpriteRotation(SpriteDefinition spriteDefinition, int frame, uint rotation, int colorMapIndex)
    {
        if ((uint)frame >= SpriteDefinition.MaxFrames || rotation >= SpriteDefinition.MaxRotations)
            return m_nullSpriteRotation;

        var spriteRotation = spriteDefinition.Rotations[frame, rotation];
        if (spriteRotation == null)
            return m_nullSpriteRotation;

        if (colorMapIndex <= 0 && spriteRotation.RenderStore != null)
            return spriteRotation;

        return m_textureManager.GetSpriteRotation(spriteDefinition, frame, rotation, colorMapIndex);
    }

    public void RenderEntity(Entity entity, in Vec2D position, int renderIndex)
    {
        Vec3D centerBottom = entity.Position;

        SpriteDefinition? spriteDef;
        int spriteIndex = entity.ScriptSpriteIndex >= 0 ? entity.ScriptSpriteIndex : entity.FrameState.Frame.SpriteIndex;
        if (spriteIndex < 0)
        {
            spriteDef = null;
        }
        else if (spriteIndex >= m_spriteDefs.Capacity)
        {
            m_spriteDefs.EnsureCapacity(spriteIndex + 1);
            spriteDef = m_textureManager.GetSpriteDefinition(spriteIndex);
            m_spriteDefs.Data[spriteIndex] = spriteDef;
        }
        else
        {
            spriteDef = m_spriteDefs.Data[spriteIndex];
            if (spriteDef == null)
            {
                spriteDef = m_textureManager.GetSpriteDefinition(spriteIndex);
                m_spriteDefs.Data[spriteIndex] = spriteDef;
            }
        }

        uint rotation = 0;
        if (spriteDef != null && spriteDef.HasRotations)
        {
            uint viewAngle = ViewClipper.ToDiamondAngle(position.X, position.Y, centerBottom.X, centerBottom.Y);
            uint entityAngle = ViewClipper.DiamondAngleFromRadians(entity.AngleRadians);
            rotation = CalculateRotation(viewAngle, entityAngle);
        }

        var shadow = entity.Flags.Shadow() || entity.RenderStyle == RenderStyle.Fuzzy;
        var colorMapIndex = entity.Properties.ColormapIndex ?? entity.GetTranslationColorMap();
        if (WorldStatic.HasCustomBlood() && entity.Definition.Type == EntityType.Blood)
        {
            var owner = entity.Owner();
            if (owner != null)
            {
                if (owner.Properties.BloodPaletteColor.HasValue)
                    colorMapIndex = m_archiveCollection.Definitions.GetBloodColormap(owner.Properties.BloodPaletteColor.Value).Index;
                else if (WorldStatic.AutoColoredBlood && owner.Properties.AutoBloodPaletteColor.HasValue)
                    colorMapIndex = m_archiveCollection.Definitions.GetBloodColormap(owner.Properties.AutoBloodPaletteColor.Value).Index;
                else if (WorldStatic.FuzzBlood && owner.Flags.Shadow())
                    shadow = true;
            }
        }

        int renderFlags = entity.RenderFlags;
        bool isFlatSprite = (renderFlags & (int)ZScriptRenderFlags.FlatSprite) != 0;
        bool isWallSprite = !isFlatSprite && (renderFlags & (int)ZScriptRenderFlags.WallSprite) != 0;
        bool isForceXY = !isFlatSprite && !isWallSprite &&
            (renderFlags & (int)ZScriptRenderFlags.ForceXyBillboard) != 0 &&
            (renderFlags & (int)ZScriptRenderFlags.ForceYBillboard) == 0;
        bool flipX = (renderFlags & (int)ZScriptRenderFlags.XFlip) != 0;
        bool flipY = (renderFlags & (int)ZScriptRenderFlags.YFlip) != 0;
        bool isRollSprite = (renderFlags & (int)ZScriptRenderFlags.RollSprite) != 0;
        bool isRollCenter = isRollSprite && (renderFlags & (int)ZScriptRenderFlags.RollCenter) != 0;

        var mirrorRotation = entity.Flags.Mirror();
        if (mirrorRotation)
            rotation = SpriteDefinition.MaxRotationIndex - rotation;

        int spriteFrame = entity.ScriptFrame >= 0 ? entity.ScriptFrame : entity.FrameState.Frame.Frame;
        var spriteRotation = spriteDef == null ? m_nullSpriteRotation : GetSpriteRotation(spriteDef, spriteFrame, rotation, colorMapIndex);
        var texture = (spriteRotation.RenderStore as GLLegacyTexture) ?? m_textureManager.NullTexture;
        var brightmapTexture = spriteRotation.BrightmapRenderStore as GLLegacyTexture;
        var sector = entity.LightSector3D ?? entity.Sector.GetRenderSector(m_transferHeightView);

        int flipU;
        int offsetX = texture.Offset.X;
        if (mirrorRotation ^ flipX)
        {
            flipU = spriteRotation.FlipU ^ 1;
            offsetX = texture.Width - offsetX;
        }
        else
        {
            flipU = spriteRotation.FlipU;
        }

        var disableFullbright = spriteRotation.BrightmapNoFullbright;
        double texScaleX = texture.TextureScale.X > 0 ? texture.TextureScale.X : 1.0;
        double texScaleY = texture.TextureScale.Y > 0 ? texture.TextureScale.Y : 1.0;
        var offsetZ = GetOffsetZ(entity, texture, isFlatSprite, isRollSprite);
        if (entity.SpriteOffset.X != 0 || entity.SpriteOffset.Y != 0)
        {
            offsetX -= (int)Math.Round(entity.SpriteOffset.X / texScaleX);
            offsetZ -= (int)Math.Round(entity.SpriteOffset.Y / texScaleY);
        }

        int fuzz;
        RenderStyle renderStyle;
        if (shadow)
        {
            renderStyle = RenderStyle.Fuzzy;
            fuzz = 1;
        }
        else if (!m_spriteAlpha)
        {
            renderStyle = entity.RenderStyle switch
            {
                RenderStyle.Stencil => RenderStyle.Stencil,
                RenderStyle.AddStencil => RenderStyle.AddStencil,
                RenderStyle.Shaded => RenderStyle.Shaded,
                RenderStyle.AddShaded => RenderStyle.AddShaded,
                RenderStyle.Add when entity.ScriptShadeColor != 0 && (entity.IsIceCorpse || !entity.HasStencilColor) => RenderStyle.Add,
                _ => RenderStyle.Normal
            };
            fuzz = 0;
        }
        else
        {
            renderStyle = entity.RenderStyle;
            fuzz = 0;
        }

        int shadeMode;
        uint shadeColor;
        if (renderStyle is RenderStyle.Stencil or RenderStyle.AddStencil)
        {
            shadeMode = VertexOptions.EntityShadeModeStencil;
            shadeColor = entity.HasStencilColor ? entity.ScriptShadeColor : 0u;
        }
        else if (renderStyle is RenderStyle.Shaded or RenderStyle.AddShaded)
        {
            shadeMode = VertexOptions.EntityShadeModeShaded;
            shadeColor = entity.HasStencilColor ? entity.ScriptShadeColor : 0u;
        }
        else if (entity.ScriptShadeColor != 0 && (entity.IsIceCorpse || !entity.HasStencilColor))
        {
            shadeMode = VertexOptions.EntityShadeModeFreezeTint;
            shadeColor = entity.ScriptShadeColor;
        }
        else
        {
            shadeMode = VertexOptions.EntityShadeModeNone;
            shadeColor = 0u;
        }

        var isFullBright = (entity.Flags.Bright() || entity.FrameState.Frame.Properties.Bright || shadeMode == VertexOptions.EntityShadeModeFreezeTint) && !disableFullbright;

        // If fullbright and modified through dehacked then change render style to ColorAdd for better color rendering.
        var entityAlpha = entity.Alpha;
        if (m_spriteAlpha)
        {
            if (entity.RenderStyle == RenderStyle.ColorAddFullBright)
                renderStyle = isFullBright ? RenderStyle.ColorAdd : RenderStyle.Translucent;
            else if (entity.RenderStyle == RenderStyle.ColorAddExplosion)
                renderStyle = entity.Flags.Missile() ? RenderStyle.Normal : RenderStyle.ColorAdd;

            if (renderStyle == RenderStyle.Translucent && entityAlpha >= 1 && !texture.HasPartialAlpha)
                renderStyle = RenderStyle.Normal;
        }

        if (renderStyle == RenderStyle.ColorAdd)
            entityAlpha = 1.0f;

        var arrayTexture = texture.ParentArrayTexture ?? texture;
        var renderData = m_dataManager.GetByRenderStyle(renderStyle, arrayTexture, brightmapTexture);
        var alpha = (m_spriteAlpha || renderStyle is RenderStyle.Stencil or RenderStyle.AddStencil or RenderStyle.Shaded or RenderStyle.AddShaded) && renderStyle != RenderStyle.Normal
            ? entityAlpha
            : 1.0f;

        var arrayData = renderData.ArrayData;
        int length = arrayData.Length;
        if (arrayData.Capacity < length + 1)
            arrayData.EnsureCapacity(length + 1);

        int lightLevel = isFullBright ? 255 : ((sector.TransferFloorLightSector.LightLevel + sector.TransferCeilingLightSector.LightLevel) / 2);

        float posZ = (float)entity.Position.Z;
        float prevPosZ = (float)entity.PrevPosition.Z;
        if (isFlatSprite)
        {
            // Tiny Z separation prevents coplanar z-fighting against floor/ceiling planes and stacked decals.
            float decalBias = 0.15f + (renderIndex & 0x3F) * 0.004f;
            if (entity.Position.Z <= entity.HighestFloorZ + 1.0)
            {
                posZ += decalBias;
                prevPosZ += decalBias;
            }
            else if (entity.Position.Z >= entity.LowestCeilingZ - 1.0)
            {
                posZ -= decalBias;
                prevPosZ -= decalBias;
            }
        }

        ref var vertex = ref arrayData.Data[length];
        // Multiply the X offset by the rightNormal X/Y to move the sprite according to the player's view
        // Doom graphics are drawn left to right and not centered
        vertex.Pos.X = (float)(entity.Position.X + entity.WorldOffset.X);
        vertex.Pos.Y = (float)(entity.Position.Y + entity.WorldOffset.Y);
        vertex.Pos.Z = posZ + (float)entity.WorldOffset.Z;
        vertex.PrevPos.X = (float)(entity.PrevPosition.X + entity.WorldOffset.X);
        vertex.PrevPos.Y = (float)(entity.PrevPosition.Y + entity.WorldOffset.Y);
        vertex.PrevPos.Z = prevPosZ + (float)entity.WorldOffset.Z;
        vertex.SurfaceOptions = VertexOptions.EntityPackSurface(alpha, fuzz, flipU, colorMapIndex, lightLevel);
        vertex.RenderOptions = VertexOptions.EntityPackRender(
            Renderer.GetLightBufferIndex(sector, WorldStatic.Sector3D && sector.Sectors3D.Length > 0 ? LightBufferType.Wall : LightBufferType.Floor), renderIndex);
        float scaleX = (float)(entity.Scale.X * texScaleX);
        float scaleY = (float)(entity.Scale.Y * texScaleY);
        vertex.TextureInfo = VertexOptions.EntityPackTextureInfo(texture.Width, texture.Height);
        vertex.ArrayIndex = texture.ArrayIndex;
        vertex.Scale = new Vec2F(scaleX, scaleY);

        if (entity.Definition.Flags.SpawnCeiling() && m_vanillaRender && !isFlatSprite)
        {
            // Set position and offset from ceiling to not clip to floors
            var ceilingZ = (float)entity.Sector.Ceiling.Z;
            float diff = 0;
            offsetZ = scaleY > 0 ? (int)((vertex.Pos.Z + offsetZ * scaleY - ceilingZ) / scaleY) : 0;
            vertex.Pos.Z = ceilingZ + diff;
            vertex.PrevPos.Z = entity.PrevPosition.Z != entity.Position.Z ? (float)entity.Sector.Ceiling.PrevZ : ceilingZ;
        }

        int orientMode = isFlatSprite
            ? VertexOptions.EntityOrientFlatSprite
            : isWallSprite
                ? VertexOptions.EntityOrientWallSprite
                : isForceXY
                    ? VertexOptions.EntityOrientXYBillboard
                    : VertexOptions.EntityOrientYBillboard;
        double orientAngle = isFlatSprite
            ? (entity.AngleRadians - entity.RollRadians)
            : isWallSprite
                ? entity.AngleRadians
                : isRollSprite
                    ? entity.RollRadians
                    : 0.0;

        vertex.OffsetXYZ = VertexOptions.EntityPackXYZ(offsetX, offsetZ);
        vertex.ShadeColor = VertexOptions.EntityPackShadeColor(shadeColor, shadeMode);
        vertex.Orientation = VertexOptions.EntityPackOrientation(orientMode, flipY, orientAngle, isRollCenter);
        arrayData.Length = length + 1;

        bool hasValidSprite = texture != m_textureManager.NullTexture && texture != m_textureManager.TransparentNullTexture;
        if (m_healthBars && ShouldRenderHealthBar(entity, m_healthBarLimit, hasValidSprite))
            RenderHealthBar(entity, texture, offsetZ, vertex);
    }

    public static bool ShouldRenderHealthBar(Entity entity, int healthBarLimit, bool hasValidSprite = true)
    {
        if (!hasValidSprite || entity.IsDisposed || !entity.Flags.Shootable() || entity.Flags.Corpse() || entity.Flags.Missile() || entity.IsPlayer)
            return false;

        var def = entity.Definition;
        if (def == null)
            return false;
        string? species = entity.ScriptSpecies ?? def.Properties.Species;
        if (species != null && species.Equals("Hitbox", StringComparison.OrdinalIgnoreCase))
            return false;

        bool isEligible = entity.Flags.IsMonster() ||
            def.IsBossBrain ||
            def.IsExplosiveBarrel ||
            (entity.Flags.Solid() && def.IsBarrelCandidate);

        if (!isEligible)
            return false;

        int maxHealth = entity.ScriptSpawnHealthOverride > 0
            ? entity.ScriptSpawnHealthOverride
            : entity.Properties.Health;
        return healthBarLimit <= 0 || healthBarLimit <= maxHealth;
    }

    public void RenderTexturedParticle(in Helion.World.Particles.WorldParticle particle, IWorld world, int renderIndex)
    {
        string? texName = particle.TextureName;
        if (string.IsNullOrEmpty(texName))
            return;

        if (!m_textureManager.TryGet(texName, ResourceNamespace.Sprites, out GLLegacyTexture texture) &&
            !m_textureManager.TryGet(texName, ResourceNamespace.Undefined, out texture))
            return;

        if (texture == m_textureManager.NullTexture || texture == m_textureManager.TransparentNullTexture ||
            texture.Width <= 0 || texture.Height <= 0)
            return;

        RenderStyle renderStyle = particle.RenderStyle;
        if (renderStyle == RenderStyle.None)
            renderStyle = RenderStyle.Translucent;
        if (renderStyle == RenderStyle.Normal && (particle.Alpha < 0.995f || texture.HasPartialAlpha))
            renderStyle = RenderStyle.Translucent;

        uint rByte = (uint)Math.Clamp((int)MathF.Round(particle.Color.X * 255f), 0, 255);
        uint gByte = (uint)Math.Clamp((int)MathF.Round(particle.Color.Y * 255f), 0, 255);
        uint bByte = (uint)Math.Clamp((int)MathF.Round(particle.Color.Z * 255f), 0, 255);
        uint rgb24 = (rByte << 16) | (gByte << 8) | bByte;

        int shadeMode;
        uint shadeColor;
        if (renderStyle is RenderStyle.Shaded or RenderStyle.AddShaded)
        {
            shadeMode = VertexOptions.EntityShadeModeShaded;
            shadeColor = rgb24;
        }
        else if (renderStyle is RenderStyle.Stencil or RenderStyle.AddStencil)
        {
            shadeMode = VertexOptions.EntityShadeModeStencil;
            shadeColor = rgb24;
        }
        else if (rgb24 != 0x00FFFFFFu && rgb24 != 0u)
        {
            shadeMode = VertexOptions.EntityShadeModeFreezeTint;
            shadeColor = rgb24;
        }
        else
        {
            shadeMode = VertexOptions.EntityShadeModeNone;
            shadeColor = 0u;
        }

        var sector = world.ToSubsector(particle.Position.X, particle.Position.Y).Sector.GetRenderSector(m_transferHeightView);
        int lightLevel = particle.Fullbright ? 255 : ((sector.TransferFloorLightSector.LightLevel + sector.TransferCeilingLightSector.LightLevel) / 2);

        var arrayTexture = texture.ParentArrayTexture ?? texture;
        var renderData = m_dataManager.GetByRenderStyle(renderStyle, arrayTexture);
        var arrayData = renderData.ArrayData;
        int length = arrayData.Length;
        if (arrayData.Capacity < length + 1)
            arrayData.EnsureCapacity(length + 1);

        float maxDim = Math.Max(1, Math.Max(texture.Width, texture.Height));
        float scale = MathF.Max(0.01f, particle.Size / maxDim);
        int offsetX = texture.Width / 2;
        int offsetZ = -(texture.Height / 2);

        ref var vertex = ref arrayData.Data[length];
        vertex.Pos = particle.Position;
        vertex.PrevPos = particle.PrevPosition;
        vertex.SurfaceOptions = VertexOptions.EntityPackSurface(Math.Clamp(particle.Alpha, 0f, 1f), 0, 0, 0, lightLevel);
        vertex.RenderOptions = VertexOptions.EntityPackRender(
            Renderer.GetLightBufferIndex(sector, WorldStatic.Sector3D && sector.Sectors3D.Length > 0 ? LightBufferType.Wall : LightBufferType.Floor), renderIndex);
        vertex.TextureInfo = VertexOptions.EntityPackTextureInfo(texture.Width, texture.Height);
        vertex.ArrayIndex = texture.ArrayIndex;
        vertex.Scale = new Vec2F(scale, scale);
        vertex.OffsetXYZ = VertexOptions.EntityPackXYZ(offsetX, offsetZ);
        vertex.ShadeColor = VertexOptions.EntityPackShadeColor(shadeColor, shadeMode);
        vertex.Orientation = VertexOptions.EntityPackOrientation(VertexOptions.EntityOrientXYBillboard, false, particle.RollRadians);
        arrayData.Length = length + 1;
    }

    public void RenderVisualThinker(ZScriptVisualThinkerHost vt, IWorld world, int renderIndex)
    {
        if (string.IsNullOrEmpty(vt.TextureName) || vt.Alpha <= 0.001 || vt.RenderStyle == RenderStyle.None)
            return;

        if (!m_textureManager.TryGet(vt.TextureName, ResourceNamespace.Sprites, out var texture) &&
            !m_textureManager.TryGet(vt.TextureName, ResourceNamespace.Graphics, out texture) &&
            !m_textureManager.TryGet(vt.TextureName, ResourceNamespace.Global, out texture))
        {
            return;
        }

        if (texture == null || texture == m_textureManager.NullTexture)
            return;

        RenderStyle renderStyle = vt.RenderStyle;
        if (renderStyle == RenderStyle.Normal && (vt.Alpha < 0.995 || texture.HasPartialAlpha))
            renderStyle = RenderStyle.Translucent;

        uint rgb24 = vt.SColor & 0x00FFFFFFu;
        int shadeMode;
        uint shadeColor;
        if (renderStyle is RenderStyle.Shaded or RenderStyle.AddShaded)
        {
            shadeMode = VertexOptions.EntityShadeModeShaded;
            shadeColor = rgb24 == 0u ? 0x00FFFFFFu : rgb24;
        }
        else if (renderStyle is RenderStyle.Stencil or RenderStyle.AddStencil)
        {
            shadeMode = VertexOptions.EntityShadeModeStencil;
            shadeColor = rgb24 == 0u ? 0x00FFFFFFu : rgb24;
        }
        else if (rgb24 != 0x00FFFFFFu && rgb24 != 0u)
        {
            shadeMode = VertexOptions.EntityShadeModeFreezeTint;
            shadeColor = rgb24;
        }
        else
        {
            shadeMode = VertexOptions.EntityShadeModeNone;
            shadeColor = 0u;
        }

        var sector = world.ToSubsector(vt.Pos.X, vt.Pos.Y).Sector.GetRenderSector(m_transferHeightView);
        bool fullbright = (vt.Flags & 1) != 0; // SPF_FULLBRIGHT
        int lightLevel = fullbright
            ? 255
            : (vt.LightLevel >= 0
                ? Math.Clamp(vt.LightLevel, 0, 255)
                : ((sector.TransferFloorLightSector.LightLevel + sector.TransferCeilingLightSector.LightLevel) / 2));

        var arrayTexture = texture.ParentArrayTexture ?? texture;
        var renderData = m_dataManager.GetByRenderStyle(renderStyle, arrayTexture);
        var arrayData = renderData.ArrayData;
        int length = arrayData.Length;
        if (arrayData.Capacity < length + 1)
            arrayData.EnsureCapacity(length + 1);

        float scaleX = MathF.Max(0.01f, MathF.Abs((float)(vt.Scale.X * texture.TextureScale.X)));
        float scaleY = MathF.Max(0.01f, MathF.Abs((float)(vt.Scale.Y * texture.TextureScale.Y)));
        int offsetX = texture.Offset.X != 0 ? texture.Offset.X : texture.Width / 2;
        int offsetZ = texture.Offset.Y != 0 ? (texture.Offset.Y - texture.Height) : -(texture.Height / 2);

        float rollRadians = (vt.Flags & 64) != 0 ? (float)(vt.Roll * (Math.PI / 180.0)) : 0f; // SPF_ROLL
        Vec3D prevPos = vt.HasTicked ? vt.Prev : vt.Pos;

        ref var vertex = ref arrayData.Data[length];
        vertex.Pos = new Vec3F((float)vt.Pos.X, (float)vt.Pos.Y, (float)vt.Pos.Z);
        vertex.PrevPos = new Vec3F((float)prevPos.X, (float)prevPos.Y, (float)prevPos.Z);
        vertex.SurfaceOptions = VertexOptions.EntityPackSurface(Math.Clamp((float)vt.Alpha, 0f, 1f), 0, 0, 0, lightLevel);
        vertex.RenderOptions = VertexOptions.EntityPackRender(
            Renderer.GetLightBufferIndex(sector, WorldStatic.Sector3D && sector.Sectors3D.Length > 0 ? LightBufferType.Wall : LightBufferType.Floor), renderIndex);
        vertex.TextureInfo = VertexOptions.EntityPackTextureInfo(texture.Width, texture.Height);
        vertex.ArrayIndex = texture.ArrayIndex;
        vertex.Scale = new Vec2F(scaleX, scaleY);
        vertex.OffsetXYZ = VertexOptions.EntityPackXYZ(offsetX, offsetZ);
        vertex.ShadeColor = VertexOptions.EntityPackShadeColor(shadeColor, shadeMode);
        vertex.Orientation = VertexOptions.EntityPackOrientation(VertexOptions.EntityOrientXYBillboard, false, rollRadians);
        arrayData.Length = length + 1;
    }

    private void RenderHealthBar(Entity entity, GLLegacyTexture texture, float offsetZ, in EntityVertex entityVertex)
    {
        // Don't let the bar bounce back and forth in height (eg Lost Soul)
        var offset = (int)((offsetZ + texture.Height - texture.BlankRowsFromTop) * (float)(entity.Scale.Y * texture.TextureScale.Y)) + 4;
        if (offset > entity.Properties.HealthBarOffset)
            entity.Properties.HealthBarOffset = offset;
        else
            offset = entity.Properties.HealthBarOffset;

        int maxHealth = Math.Max(1, entity.ScriptSpawnHealthOverride > 0
            ? entity.ScriptSpawnHealthOverride
            : entity.Properties.Health);

        if (entity.Properties.HealthBarWidth == -1)
            entity.Properties.HealthBarWidth = ScaleHealthBarWidth(maxHealth);

        var attackFlash = m_attackIndicator && entity.Flags.Attacking() && ((entity.World.GameTicker / 3) & 3) == 0;
        var healthBarData = m_dataManager.GetHealthBarData();
        var array = healthBarData.ArrayData;
        array.EnsureCapacity(array.Length + 1);
        ref var vertex = ref array.Data[array.Length];
        // Prevent small health values from rendering zero pixels
        float min = 1f / (entity.Properties.HealthBarWidth + MinBarWidth - 5);
        // Normalized health percent (0-255)
        int health = (int)(Math.Clamp(entity.Health / (float)maxHealth, min, 1f) * 255f);
        vertex.SurfaceOptions = VertexOptions.EntityPackSurface(1, attackFlash ? 1 : 0, 0, entity.Properties.HealthBarWidth, health);
        vertex.Pos = entityVertex.Pos;
        vertex.PrevPos = entityVertex.PrevPos;
        vertex.OffsetXYZ = VertexOptions.EntityPackXYZ(0, offset);
        vertex.TextureInfo = 0;
        vertex.ArrayIndex = 0;
        vertex.Scale = Vec2F.One;
        vertex.ShadeColor = 0f;
        vertex.Orientation = 0f;

        array.SetLength(array.Length + 1);
    }

    private static int ScaleHealthBarWidth(int health)
    {
        int clamped = Math.Clamp(health, MinHealth, MaxHealth);
        return (int)((MaxBarWidth - MinBarWidth) * (Math.Sqrt(clamped - MinHealth) / Math.Sqrt(MaxHealth - MinHealth)));
    }

    private void SetUniforms(EntityProgram program, RenderInfo renderInfo)
    {
        m_transferHeightView = renderInfo.TransferHeightView;
        program.BoundTexture(BindTextures.BoundTexture);
        program.BrightmapTexture(BindTextures.BrightmapTexture);
        program.ColormapTexture(BindTextures.Colormap);
        program.SectorColormapTexture(BindTextures.SectorColormap);
        program.SectorFogTexture(BindTextures.SectorFog);
        program.ExtraLight(renderInfo.Uniforms.ExtraLightOrColorMapIndex);
        program.Spotlight(renderInfo.Uniforms.Spotlight);
        program.DynamicPointLights(renderInfo.Uniforms.DynamicPointLights);
        program.HasInvulnerability(renderInfo.Uniforms.DrawInvulnerability);
        program.PowerupColormap(renderInfo.Uniforms.PowerupColormap);
        program.LightLevelMix(renderInfo.Uniforms.Mix);
        program.Mvp(renderInfo.Uniforms.Mvp);
        program.MvpNoPitch(renderInfo.Uniforms.MvpNoPitch);
        program.FuzzFrac(renderInfo.Uniforms.TimeFrac);
        program.TimeFrac(renderInfo.TickFraction);
        if (!m_config.Developer.Render.Lock.Value)
        {
            var viewRight = renderInfo.Camera.Direction.XY.RotateRight90().Unit();
            program.ViewRightNormal(viewRight);
            var dir = renderInfo.Camera.Direction;
            program.ViewUp(new Vec3F(
                viewRight.Y * dir.Z,
                -viewRight.X * dir.Z,
                viewRight.X * dir.Y - viewRight.Y * dir.X));
        }
        program.DistanceOffset(Renderer.GetDistanceOffset(renderInfo));
        program.ColorMix(renderInfo.Uniforms.ColorMix.Global);
        program.FuzzDiv(renderInfo.Uniforms.FuzzDiv);
        program.PaletteIndex((int)renderInfo.Uniforms.PaletteIndex);
        program.ColorMapIndex(renderInfo.Uniforms.ColorMapUniforms.GlobalIndex);
        program.LightMode(renderInfo.Uniforms.LightMode);
        program.GammaCorrection(renderInfo.Uniforms.GammaCorrection);
        program.ViewPos(renderInfo.Camera.Position);
        program.ScreenBounds((renderInfo.Viewport.Width - 1, renderInfo.Viewport.Height - 1));
        program.CheckPlaneClip(m_vanillaRender);
        program.UseBrightmaps(renderInfo.Uniforms.UseBrightmaps);
        program.UseSectorFog(renderInfo.Uniforms.SectorFogIndex);
        program.BlackColorMapIndex(renderInfo.Uniforms.BlackColorMapIndex);
        program.SetSpriteClipDownScaleAmount(Math.Max(renderInfo.Uniforms.DownScaleAmount, 1));
        program.ColorClamp(1f);

        // The fade distance calculations work using squared distances
        float maxDistanceSquared = renderInfo.Uniforms.MaxDistance * renderInfo.Uniforms.MaxDistance;
        program.MaxDistanceSquared(maxDistanceSquared);
        program.FadeDistance(maxDistanceSquared / 2);

        if (program is EntityCompositeProgram)
        {
            program.AccumTexture(BindTextures.AccumTexture);
            program.AccumCountTexture(BindTextures.AccumCountTexture);
        }

        if (program is EntityFuzzRefractionProgram)
        {
            program.AccumTexture(BindTextures.AccumTexture);
            program.AccumCountTexture(BindTextures.AccumCountTexture);
            program.FuzzTexture(BindTextures.FuzzTexture);
            program.OpaqueTexture(BindTextures.OpaqueTexture);
        }

        program.WallClipTexture(BindTextures.WallClipTexture);
        program.PlaneClipTexture(BindTextures.PlaneClipTexture);
        program.MapDataTexture(BindTextures.MapLineData);
        program.LineHeightsTexture(BindTextures.LineHeights);
    }

    public void RenderOpaque(RenderInfo renderInfo)
    {
        m_programs.EntityProgram.Program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(m_programs.EntityProgram.Program, renderInfo);
        GL.Disable(EnableCap.CullFace);
        m_dataManager.RenderByRenderStyle(RenderDataStyle.Normal);

        if (m_healthBars)
        {
            m_programs.EntityHealthBarProgram.Program.Bind();
            SetUniforms(m_programs.EntityHealthBarProgram.Program, renderInfo);
            m_dataManager.RenderHealthBars();
        }
        GL.Enable(EnableCap.CullFace);
    }

    public void RenderOitTransparentPass(RenderInfo renderInfo)
    {
        m_programs.EntityTransparentProgram.Program.Bind();
        m_programs.EntityTransparentProgram.Program.RenderFuzz(false);
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(m_programs.EntityTransparentProgram.Program, renderInfo);
        GL.Disable(EnableCap.CullFace);
        m_dataManager.RenderByRenderStyle(RenderDataStyle.Translucent);
        m_dataManager.RenderByRenderStyle(RenderDataStyle.Fuzzy);
        GL.Enable(EnableCap.CullFace);
        m_programs.EntityTransparentProgram.Program.Unbind();
    }

    public void RenderOitTransparentFuzzPass(RenderInfo renderInfo)
    {
        m_programs.EntityTransparentProgram.Program.Bind();
        m_programs.EntityTransparentProgram.Program.RenderFuzz(true);
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(m_programs.EntityTransparentProgram.Program, renderInfo);
        GL.Disable(EnableCap.CullFace);
        m_dataManager.RenderByRenderStyle(RenderDataStyle.Fuzzy);
        GL.Enable(EnableCap.CullFace);
        m_programs.EntityTransparentProgram.Program.Unbind();
    }

    public void StartRenderOitCompositePass(RenderInfo renderInfo)
    {
        m_programs.EntityCompositeProgram.Program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(m_programs.EntityCompositeProgram.Program, renderInfo);
    }

    public void RenderOitFuzzRefractionPass(RenderInfo renderInfo, bool renderColor)
    {
        m_programs.EntityFuzzRefractionProgram.Program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        m_programs.EntityFuzzRefractionProgram.Program.RenderFuzzRefractionColor(renderColor);
        SetUniforms(m_programs.EntityFuzzRefractionProgram.Program, renderInfo);
        GL.Disable(EnableCap.CullFace);
        m_dataManager.RenderByRenderStyle(RenderDataStyle.Fuzzy);
        GL.Enable(EnableCap.CullFace);
        m_programs.EntityFuzzRefractionProgram.Program.Unbind();
    }

    public void RenderDirectBlendPass(RenderInfo renderInfo)
    {
        var program = m_programs.EntityDirectBlendProgram.Program;
        program.Bind();
        GL.ActiveTexture(BindTextures.BoundTexture);
        SetUniforms(program, renderInfo);
        GL.Disable(EnableCap.CullFace);

        if (m_dataManager.HasDataToRenderByStyle(RenderDataStyle.Add))
        {
            LegacyWorldRenderer.SetBlendEquation(RenderDataStyle.Add);
            m_dataManager.RenderByRenderStyle(RenderDataStyle.Add);
        }

        if (m_dataManager.HasDataToRenderByStyle(RenderDataStyle.ColorAdd))
        {
            LegacyWorldRenderer.SetBlendEquation(RenderDataStyle.ColorAdd);
            program.ColorClamp(0.9f);
            m_dataManager.RenderByRenderStyle(RenderDataStyle.ColorAdd);
            program.ColorClamp(1f);
        }

        if (m_dataManager.HasDataToRenderByStyle(RenderDataStyle.Subtract))
        {
            LegacyWorldRenderer.SetBlendEquation(RenderDataStyle.Subtract);
            m_dataManager.RenderByRenderStyle(RenderDataStyle.Subtract);
        }

        GL.Enable(EnableCap.CullFace);
        program.Unbind();
    }

    public void ResetInterpolation(IWorld world)
    {
        Clear(world);
    }
    
    private void PerformDispose()
    {
        if (m_disposed)
            return;
        
        m_programs.EntityProgram.Dispose();
        m_dataManager.Dispose();
        m_renderDataPoolArray.Dispose();
        m_renderDataPoolOverflow.Dispose();

        m_disposed = true;
    }

    public void Dispose()
    {
        PerformDispose();
        GC.SuppressFinalize(this);
    }
    
    private sealed class Vec2DComparer : IEqualityComparer<Vec2D>
    {
        public bool Equals(Vec2D x, Vec2D y) => x.X == y.X && x.Y == y.Y;
        public int GetHashCode(Vec2D obj) => HashCode.Combine(obj.X, obj.Y);
    }
}
