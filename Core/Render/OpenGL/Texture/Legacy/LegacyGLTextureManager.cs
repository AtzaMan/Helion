using Helion.Geometry;
using Helion.Graphics;
using Helion.Graphics.Fonts;
using Helion.Render.Common.Textures;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Render.OpenGL.Shared;
using Helion.Render.OpenGL.Util;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Util.Configs;
using Helion.Util.Configs.Components;
using Helion.Util.Extensions;
using OpenTK.Graphics.OpenGL;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static Helion.Util.Assertion.Assert;

namespace Helion.Render.OpenGL.Texture.Legacy;

public class LegacyGLTextureManager : GLTextureManager<GLLegacyTexture>
{
    private const long MaxArrayUpscaleBytes = 512L * 1024 * 1024;
    private const long MaxDynamicSlabBytes = 256L * 1024 * 1024;
    private const long ParallelBatchMemoryBudget = 64L * 1024 * 1024;
    private const long SyncStandalonePixelThreshold = 32L * 32L;
    private const int MaxAsyncUploadsPerFrame = 6;
    private const double MaxAsyncUploadMsPerFrame = 1.5;
    private const int DynamicSpriteMaxDimension = 256;
    private static readonly int[] DynamicSpriteBucketSizes = [32, 64, 128, 256];
    private static readonly int[] DynamicSpriteBucketCapacities = [256, 256, 128, 32];

    private sealed class DynamicSpriteArraySlab(GLLegacyTexture arrayTexture, int bucketSize, int capacity, int uploadUpscaleFactor)
    {
        public readonly GLLegacyTexture ArrayTexture = arrayTexture;
        public readonly int BucketSize = bucketSize;
        public readonly int Capacity = capacity;
        public int UploadUpscaleFactor = uploadUpscaleFactor;
        public int UsedLayers;
        public readonly Image[] SourceImages = new Image[capacity];
        public readonly GLLegacyTexture[] SubTextures = new GLLegacyTexture[capacity];

        public bool IsFull => UsedLayers >= Capacity;
    }

    private readonly record struct AsyncSlabUpscaleJob(
        DynamicSpriteArraySlab Slab,
        int LayerIndex,
        Image SourceImage,
        int Factor,
        int Generation);

    private readonly record struct AsyncSlabUpscaleResult(
        DynamicSpriteArraySlab Slab,
        int LayerIndex,
        uint[] Pixels,
        int Width,
        int Height,
        int Factor,
        int Generation);

    private readonly record struct UpscalableTextureEntry(
        GLLegacyTexture Texture,
        Image SourceImage,
        TextureFlags Flags,
        TextureUpscaleCategory Category,
        bool SeamlessX,
        bool SeamlessY);

    private readonly record struct AsyncUpscaleJob(
        GLLegacyTexture Texture,
        Image SourceImage,
        TextureFlags Flags,
        TextureUpscaleCategory Category,
        int Factor,
        bool SeamlessX,
        bool SeamlessY,
        int Generation);

    private readonly record struct AsyncUpscaleResult(
        GLLegacyTexture Texture,
        uint[] Pixels,
        int Width,
        int Height,
        TextureFlags Flags,
        TextureUpscaleCategory Category,
        int Factor,
        int Generation);

    public override IImageDrawInfoProvider ImageDrawInfoProvider { get; }
    public GLLegacyTexture NullHeightmapTexture { get; }
    private bool m_disposed;

    private readonly List<GLLegacyTexture> m_registeredTextures = [];
    private readonly List<UpscalableTextureEntry> m_upscalableTextures = [];
    private readonly int[] m_upscaleGeneration = new int[4];
    private readonly bool[] m_pendingCategoryRebuild = new bool[4];
    private readonly ConcurrentQueue<AsyncUpscaleJob> m_pendingAsyncJobs = new();
    private readonly ConcurrentQueue<AsyncUpscaleResult> m_completedAsyncUpscales = new();
    private readonly ConcurrentQueue<AsyncSlabUpscaleJob> m_pendingAsyncSlabJobs = new();
    private readonly ConcurrentQueue<AsyncSlabUpscaleResult> m_completedAsyncSlabUpscales = new();
    private readonly List<DynamicSpriteArraySlab> m_dynamicSpriteSlabs = [];
    private readonly DynamicSpriteArraySlab?[] m_activeDynamicSlabByBucket = new DynamicSpriteArraySlab?[DynamicSpriteBucketSizes.Length];
    private readonly Dictionary<string, GLLegacyTexture> m_dynamicWorldSprites = new(StringComparer.OrdinalIgnoreCase);
    private uint[] m_slabLayerScratch = [];
    private uint[] m_slabMipScratchA = [];
    private uint[] m_slabMipScratchB = [];
    private readonly int m_maxAsyncWorkers = Math.Max(1, Environment.ProcessorCount / 2);
    private int m_activeAsyncWorkers;

    public LegacyGLTextureManager(IConfig config, ArchiveCollection archiveCollection) :
        base(config, archiveCollection)
    {
        ImageDrawInfoProvider = new GLLegacyImageDrawInfoProvider(this);
        NullHeightmapTexture = CreateHeightmapTextureArray([null], new Dimension(1, 1), "[NULL HEIGHTMAP]", TextureFlags.ClampX | TextureFlags.ClampY);

        Config.Render.Filter.Texture.OnChanged += HandleFilterChange;
        Config.Render.Anisotropy.OnChanged += HandleAnisotropyChange;
        Config.Render.Upscale.Textures.OnChanged += HandleTextureUpscaleChange;
        Config.Render.Upscale.Sprites.OnChanged += HandleSpriteUpscaleChange;
        Config.Render.Upscale.Hud.OnChanged += HandleHudUpscaleChange;
    }

    // Deals with setting parameters for config changes (filter and anistropy)
    public void RegisterTexture(GLLegacyTexture texture)
    {
        m_registeredTextures.Add(texture);
    }

    public void UnRegisterTexture(GLLegacyTexture texture)
    {
        m_registeredTextures.Remove(texture);
        for (int i = m_upscalableTextures.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(m_upscalableTextures[i].Texture, texture))
                m_upscalableTextures.RemoveAt(i);
        }
    }

    public static bool FilterUsesMipmaps(FilterType filterType, bool paletteColorMode) =>
        !paletteColorMode && filterType is FilterType.Trilinear or FilterType.NearestTrilinear;

    public static int GetDynamicSpriteBucketIndex(Dimension dimension)
    {
        if (dimension.Width <= 0 || dimension.Height <= 0 ||
            dimension.Width > DynamicSpriteMaxDimension || dimension.Height > DynamicSpriteMaxDimension)
            return -1;

        int maxAxis = Math.Max(dimension.Width, dimension.Height);
        for (int i = 0; i < DynamicSpriteBucketSizes.Length; i++)
        {
            if (maxAxis <= DynamicSpriteBucketSizes[i])
                return i;
        }
        return -1;
    }

    public static int GetDynamicSpriteBucketSize(int bucketIndex) => DynamicSpriteBucketSizes[bucketIndex];

    public static int GetDynamicSpriteBucketCapacity(int bucketIndex, int maxArrayLayers)
    {
        int cap = DynamicSpriteBucketCapacities[bucketIndex];
        return maxArrayLayers > 0 ? Math.Min(cap, maxArrayLayers) : cap;
    }

    public static int ResolveDynamicSlabUpscaleFactor(int bucketSize, int capacity, int requestedFactor,
        bool paletteColorMode, int maxTextureSize, long maxSlabBytes = MaxDynamicSlabBytes)
    {
        if (paletteColorMode || requestedFactor < 2 || bucketSize <= 0 || capacity <= 0)
            return 1;

        int maxDim = Math.Min(Math.Max(maxTextureSize, 512), 2048);
        int clamped = Math.Min(requestedFactor, 5);
        for (int f = clamped; f >= 2; f--)
        {
            long outDim = (long)bucketSize * f;
            if (outDim > maxDim)
                continue;
            long totalBytes = outDim * outDim * 4L * capacity;
            if (totalBytes <= maxSlabBytes)
                return f;
        }
        return 1;
    }

    public override void DestroyTextureArrays(TextureContext textureContext)
    {
        base.DestroyTextureArrays(textureContext);
        if (textureContext == TextureContext.WorldSprites)
            DestroyDynamicSpriteSlabs();
    }

    private void DestroyDynamicSpriteSlabs()
    {
        for (int i = 0; i < m_dynamicSpriteSlabs.Count; i++)
            m_dynamicSpriteSlabs[i].ArrayTexture.Dispose();
        m_dynamicSpriteSlabs.Clear();
        Array.Clear(m_activeDynamicSlabByBucket);
        m_dynamicWorldSprites.Clear();
    }

    protected override GLLegacyTexture CreateOnDemandSpriteTexture(Image? image, string name, bool hasBrightmap, TextureUpscaleCategory upscaleCategory)
    {
        if (image == null)
            return NullTexture;

        if (hasBrightmap || upscaleCategory != TextureUpscaleCategory.Sprites || string.IsNullOrEmpty(name))
            return CreateTexture(image, name, ResourceNamespace.Sprites, repeatY: false, upscaleCategory: upscaleCategory);

        int bucketIndex = GetDynamicSpriteBucketIndex(image.Dimension);
        if (bucketIndex < 0)
            return CreateTexture(image, name, ResourceNamespace.Sprites, repeatY: false, upscaleCategory: upscaleCategory);

        if (m_dynamicWorldSprites.TryGetValue(name, out var existing) && !existing.IsDisposed)
            return existing;

        var slab = m_activeDynamicSlabByBucket[bucketIndex];
        if (slab == null || slab.IsFull || slab.ArrayTexture.IsDisposed)
        {
            slab = CreateDynamicSpriteSlab(bucketIndex);
            m_activeDynamicSlabByBucket[bucketIndex] = slab;
            m_dynamicSpriteSlabs.Add(slab);
        }

        int layerIndex = slab.UsedLayers++;
        int slabFactor = slab.UploadUpscaleFactor;
        var subTexture = new GLLegacyTexture(
            slab.ArrayTexture.TextureId,
            $"Dynamic Sprite {name} [{layerIndex}]",
            image.Dimension,
            image.Offset,
            ResourceNamespace.Sprites,
            TextureTarget.Texture2DArray,
            image.TransparentPixelCount(),
            image.BlankRowsFromTop,
            image.BlankRowsFromBottom,
            ownsTexture: false,
            textureContext: TextureContext.WorldSprites,
            hasPartialAlpha: image.HasPartialAlpha())
        {
            ArrayIndex = layerIndex,
            ParentArrayTexture = slab.ArrayTexture,
            LogicalDimension = image.LogicalDimension,
            TextureScale = image.TextureScale,
            Flags = TextureFlags.ClampX | TextureFlags.ClampY,
            UploadUpscaleFactor = slabFactor
        };

        slab.SourceImages[layerIndex] = image;
        slab.SubTextures[layerIndex] = subTexture;
        m_dynamicWorldSprites[name] = subTexture;

        int outDim = slab.BucketSize * slabFactor;
        uint[] rawPixels = image.GetGlTexturePixels(ShaderVars.PaletteColorMode);
        uint[] scratch = EnsureScratch(ref m_slabLayerScratch, outDim * outDim);
        FillPaddedNearestStretch(rawPixels, image.Width, image.Height, slabFactor, scratch, outDim);
        UploadDynamicSlabLayerPadded(slab, layerIndex, scratch, outDim);

        if (slabFactor > 1 && image.CanXbrzUpscale(slabFactor, Math.Min(Math.Max(GLInfo.MaxTextureSize, 512), 2048)))
        {
            int gen = Volatile.Read(ref m_upscaleGeneration[(int)TextureUpscaleCategory.Sprites]);
            m_pendingAsyncSlabJobs.Enqueue(new AsyncSlabUpscaleJob(slab, layerIndex, image, slabFactor, gen));
            TryStartAsyncWorker();
        }

        return subTexture;
    }

    private DynamicSpriteArraySlab CreateDynamicSpriteSlab(int bucketIndex)
    {
        int bucketSize = GetDynamicSpriteBucketSize(bucketIndex);
        int capacity = Math.Max(1, GetDynamicSpriteBucketCapacity(bucketIndex, GLInfo.MaxArrayLayers));
        int requestedFactor = GetTargetUpscaleFactor(TextureUpscaleCategory.Sprites);
        int actualFactor = ResolveDynamicSlabUpscaleFactor(bucketSize, capacity, requestedFactor, ShaderVars.PaletteColorMode, GLInfo.MaxTextureSize);
        int outDim = bucketSize * actualFactor;
        bool useMipmaps = FilterUsesMipmaps(Config.Render.Filter.Texture.Value, ShaderVars.PaletteColorMode);

        int textureId = GL.GenTexture();
        const TextureFlags flags = TextureFlags.ClampX | TextureFlags.ClampY;
        var arrayTexture = new GLLegacyTexture(
            textureId,
            $"Dynamic Sprite Slab {bucketSize}x{bucketSize} Cap={capacity}",
            new Dimension(bucketSize, bucketSize),
            default,
            ResourceNamespace.Sprites,
            TextureTarget.Texture2DArray,
            0, 0, 0,
            textureContext: TextureContext.WorldSprites)
        {
            IsParentArray = true,
            HasMipmaps = useMipmaps,
            Flags = flags,
            UploadUpscaleFactor = actualFactor
        };

        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, textureId);
        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, textureId, arrayTexture.Name);

        GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8, outDim, outDim, capacity, 0,
            PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);

        if (useMipmaps)
        {
            int mipDim = outDim;
            int level = 0;
            while (mipDim > 1)
            {
                mipDim = Math.Max(1, mipDim >> 1);
                level++;
                GL.TexImage3D(TextureTarget.Texture2DArray, level, PixelInternalFormat.Rgba8, mipDim, mipDim, capacity, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);
            }
        }

        SetTextureParameters(TextureTarget.Texture2DArray, flags);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);

        return new DynamicSpriteArraySlab(arrayTexture, bucketSize, capacity, actualFactor);
    }

    private unsafe void UploadDynamicSlabLayerPadded(DynamicSpriteArraySlab slab, int layerIndex, uint[] paddedPixels, int outDim)
    {
        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, slab.ArrayTexture.TextureId);

        fixed (uint* ptr = paddedPixels)
        {
            GL.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, zoffset: layerIndex, outDim, outDim, depth: 1,
                PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, new IntPtr(ptr));
        }

        if (slab.ArrayTexture.HasMipmaps)
        {
            uint[] cur = paddedPixels;
            int curDim = outDim;
            int level = 0;
            while (curDim > 1)
            {
                int nextDim = curDim >> 1;
                uint[] next = (level & 1) == 0
                    ? EnsureScratch(ref m_slabMipScratchA, nextDim * nextDim)
                    : EnsureScratch(ref m_slabMipScratchB, nextDim * nextDim);
                Downsample2x2Box(cur, curDim, next, nextDim);
                level++;
                fixed (uint* mipPtr = next)
                {
                    GL.TexSubImage3D(TextureTarget.Texture2DArray, level, 0, 0, zoffset: layerIndex, nextDim, nextDim, depth: 1,
                        PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, new IntPtr(mipPtr));
                }
                cur = next;
                curDim = nextDim;
            }
        }

        GL.BindTexture(TextureTarget.Texture2DArray, 0);
    }

    private unsafe void RebuildDynamicSpriteSlabInPlace(DynamicSpriteArraySlab slab, int actualFactor)
    {
        int outDim = slab.BucketSize * actualFactor;
        int usedLayers = slab.UsedLayers;
        bool useMipmaps = FilterUsesMipmaps(Config.Render.Filter.Texture.Value, ShaderVars.PaletteColorMode);
        bool paletteMode = ShaderVars.PaletteColorMode;
        int maxDim = Math.Min(Math.Max(GLInfo.MaxTextureSize, 512), 2048);

        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, slab.ArrayTexture.TextureId);
        GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8, outDim, outDim, slab.Capacity, 0,
            PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);

        if (usedLayers > 0)
        {
            if (actualFactor > 1)
            {
                long layerBytes = Math.Max(1L, (long)outDim * outDim * 4L);
                int maxBatch = (int)Math.Clamp(ParallelBatchMemoryBudget / layerBytes, 1, usedLayers);
                uint[][] batchBuffers = new uint[maxBatch][];

                int cursor = 0;
                while (cursor < usedLayers)
                {
                    int batchCount = Math.Min(maxBatch, usedLayers - cursor);
                    if (batchCount == 1)
                    {
                        batchBuffers[0] = BuildDynamicSlabLayerPixels(slab.SourceImages[cursor], outDim, actualFactor, paletteMode, maxDim);
                    }
                    else
                    {
                        Parallel.For(0, batchCount, idx =>
                        {
                            batchBuffers[idx] = BuildDynamicSlabLayerPixels(slab.SourceImages[cursor + idx], outDim, actualFactor, paletteMode, maxDim);
                        });
                    }

                    for (int idx = 0; idx < batchCount; idx++)
                    {
                        fixed (uint* ptr = batchBuffers[idx])
                        {
                            GL.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, zoffset: cursor + idx, outDim, outDim,
                                depth: 1, PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, new IntPtr(ptr));
                        }
                        batchBuffers[idx] = null!;
                    }

                    cursor += batchCount;
                }
            }
            else
            {
                uint[] scratch = EnsureScratch(ref m_slabLayerScratch, outDim * outDim);
                for (int i = 0; i < usedLayers; i++)
                {
                    Image img = slab.SourceImages[i];
                    uint[] rawPixels = img.GetGlTexturePixels(paletteMode);
                    FillPaddedNearestStretch(rawPixels, img.Width, img.Height, 1, scratch, outDim);
                    fixed (uint* ptr = scratch)
                    {
                        GL.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, zoffset: i, outDim, outDim,
                            depth: 1, PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, new IntPtr(ptr));
                    }
                }
            }
        }

        if (useMipmaps)
            GL.GenerateMipmap(GenerateMipmapTarget.Texture2DArray);
        SetTextureParameters(TextureTarget.Texture2DArray, TextureFlags.ClampX | TextureFlags.ClampY);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);

        slab.UploadUpscaleFactor = actualFactor;
        slab.ArrayTexture.UploadUpscaleFactor = actualFactor;
        slab.ArrayTexture.HasMipmaps = useMipmaps;
        for (int i = 0; i < usedLayers; i++)
            slab.SubTextures[i].UploadUpscaleFactor = actualFactor;
    }

    private static uint[] BuildDynamicSlabLayerPixels(Image img, int outDim, int factor, bool paletteMode, int maxDim)
    {
        if (factor > 1 && img.CanXbrzUpscale(factor, maxDim))
            return BuildUpscaledArrayLayerPixels(img, outDim, outDim, factor, seamlessX: false, seamlessY: false);

        uint[] padded = new uint[outDim * outDim];
        FillPaddedNearestStretch(img.GetGlTexturePixels(paletteMode), img.Width, img.Height, factor, padded, outDim);
        return padded;
    }

    private static uint[] EnsureScratch(ref uint[] buffer, int minLength)
    {
        if (buffer.Length < minLength)
            buffer = new uint[minLength];
        return buffer;
    }

    private static void FillPaddedNearestStretch(uint[] srcPixels, int srcW, int srcH, int factor, uint[] dst, int dstDim)
    {
        Array.Clear(dst, 0, dstDim * dstDim);
        if (srcW <= 0 || srcH <= 0 || factor <= 0)
            return;

        int copyW = Math.Min(srcW * factor, dstDim);
        int copyH = Math.Min(srcH * factor, dstDim);
        if (factor == 1)
        {
            for (int y = 0; y < copyH; y++)
                Array.Copy(srcPixels, y * srcW, dst, y * dstDim, copyW);
            return;
        }

        int fullSrcW = Math.Min(srcW, dstDim / factor);
        int fullSrcH = Math.Min(srcH, dstDim / factor);
        int rowCopyW = fullSrcW * factor;
        for (int sy = 0; sy < fullSrcH; sy++)
        {
            int srcRow = sy * srcW;
            int dstRow0 = (sy * factor) * dstDim;
            for (int sx = 0; sx < fullSrcW; sx++)
            {
                uint px = srcPixels[srcRow + sx];
                int dx = dstRow0 + sx * factor;
                for (int fx = 0; fx < factor; fx++)
                    dst[dx + fx] = px;
            }
            for (int fy = 1; fy < factor; fy++)
                Array.Copy(dst, dstRow0, dst, dstRow0 + fy * dstDim, rowCopyW);
        }
    }

    private static void Downsample2x2Box(uint[] src, int srcDim, uint[] dst, int dstDim)
    {
        for (int y = 0; y < dstDim; y++)
        {
            int sy0 = (y << 1) * srcDim;
            int sy1 = sy0 + srcDim;
            int dy = y * dstDim;
            for (int x = 0; x < dstDim; x++)
            {
                int sx = x << 1;
                uint p0 = src[sy0 + sx];
                uint p1 = src[sy0 + sx + 1];
                uint p2 = src[sy1 + sx];
                uint p3 = src[sy1 + sx + 1];

                uint a0 = p0 >> 24;
                uint a1 = p1 >> 24;
                uint a2 = p2 >> 24;
                uint a3 = p3 >> 24;
                uint aSum = a0 + a1 + a2 + a3;
                if (aSum == 0)
                {
                    dst[dy + x] = 0;
                    continue;
                }

                uint r = (((p0 >> 16) & 0xFF) * a0 + ((p1 >> 16) & 0xFF) * a1 + ((p2 >> 16) & 0xFF) * a2 + ((p3 >> 16) & 0xFF) * a3) / aSum;
                uint g = (((p0 >> 8) & 0xFF) * a0 + ((p1 >> 8) & 0xFF) * a1 + ((p2 >> 8) & 0xFF) * a2 + ((p3 >> 8) & 0xFF) * a3) / aSum;
                uint b = ((p0 & 0xFF) * a0 + (p1 & 0xFF) * a1 + (p2 & 0xFF) * a2 + (p3 & 0xFF) * a3) / aSum;
                uint a = aSum >> 2;
                dst[dy + x] = (a << 24) | (r << 16) | (g << 8) | b;
            }
        }
    }

    public static int ResolveEffectiveUpscaleFactor(Image image, int requestedFactor, bool paletteColorMode, int maxTextureSize)
    {
        if (paletteColorMode || requestedFactor < 2)
            return 1;

        int maxDim = Math.Min(Math.Max(maxTextureSize, 512), 4096);
        int clamped = Math.Min(requestedFactor, 5);
        for (int f = clamped; f >= 2; f--)
        {
            if (image.CanXbrzUpscale(f, maxDim))
                return f;
        }
        return 1;
    }

    public static int ResolveEffectiveArrayUpscaleFactor(Dimension logicalDimension, Image[] sourceImages, int requestedFactor,
        bool paletteColorMode, int maxTextureSize, long maxArrayBytes = MaxArrayUpscaleBytes)
    {
        if (paletteColorMode || requestedFactor < 2 || sourceImages.Length == 0)
            return 1;
        if (logicalDimension.Width <= 0 || logicalDimension.Height <= 0 || (logicalDimension.Width <= 1 && logicalDimension.Height <= 1))
            return 1;
        if (logicalDimension.Width > Image.MaxXbrzSourceDimension || logicalDimension.Height > Image.MaxXbrzSourceDimension)
            return 1;

        for (int i = 0; i < sourceImages.Length; i++)
        {
            var img = sourceImages[i];
            if (img.ImageType == ImageType.Palette || img.UpscaleFactor > 1 || img.Width <= 0 || img.Height <= 0)
                return 1;
        }

        int maxDim = Math.Min(Math.Max(maxTextureSize, 512), sourceImages.Length <= 16 ? 4096 : 2048);
        int clamped = Math.Min(requestedFactor, 5);
        for (int f = clamped; f >= 2; f--)
        {
            long outW = (long)logicalDimension.Width * f;
            long outH = (long)logicalDimension.Height * f;
            if (outW > maxDim || outH > maxDim)
                continue;
            long totalBytes = outW * outH * 4L * sourceImages.Length;
            if (totalBytes <= maxArrayBytes)
                return f;
        }
        return 1;
    }

    private int GetTargetUpscaleFactor(TextureUpscaleCategory category)
    {
        if (ShaderVars.PaletteColorMode)
            return 1;

        return category switch
        {
            TextureUpscaleCategory.Textures => (int)Config.Render.Upscale.Textures.Value,
            TextureUpscaleCategory.Sprites => (int)Config.Render.Upscale.Sprites.Value,
            TextureUpscaleCategory.Hud => (int)Config.Render.Upscale.Hud.Value,
            _ => 1,
        };
    }

    private static TextureUpscaleCategory GetUpscaleCategoryForContext(TextureContext context) => context switch
    {
        TextureContext.WorldArray => TextureUpscaleCategory.Textures,
        TextureContext.WorldSprites => TextureUpscaleCategory.Sprites,
        TextureContext.Hud => TextureUpscaleCategory.Hud,
        _ => TextureUpscaleCategory.None,
    };

    private static TextureContext GetTextureContextForCategory(TextureUpscaleCategory category) => category switch
    {
        TextureUpscaleCategory.Textures => TextureContext.WorldArray,
        TextureUpscaleCategory.Sprites => TextureContext.WorldSprites,
        TextureUpscaleCategory.Hud => TextureContext.Hud,
        _ => TextureContext.Default,
    };

    private static bool IsTrackableForUpscaling(Image image, TextureUpscaleCategory category)
    {
        if (category == TextureUpscaleCategory.None || ShaderVars.PaletteColorMode)
            return false;
        return image.CanXbrzUpscale(2, 4096);
    }

    private void HandleTextureUpscaleChange(object? sender, RenderUpscaleFactor e) =>
        RequestCategoryUpscaleRebuild(TextureUpscaleCategory.Textures);

    private void HandleSpriteUpscaleChange(object? sender, RenderUpscaleFactor e) =>
        RequestCategoryUpscaleRebuild(TextureUpscaleCategory.Sprites);

    private void HandleHudUpscaleChange(object? sender, RenderUpscaleFactor e) =>
        RequestCategoryUpscaleRebuild(TextureUpscaleCategory.Hud);

    private void RequestCategoryUpscaleRebuild(TextureUpscaleCategory category)
    {
        if (m_disposed || category == TextureUpscaleCategory.None)
            return;

        Interlocked.Increment(ref m_upscaleGeneration[(int)category]);
        if (GLTexture.IsOnGlThread())
            RebuildUpscaleCategory(category);
        else
            Volatile.Write(ref m_pendingCategoryRebuild[(int)category], true);
    }

    public override void ProcessPendingUpscaleWork()
    {
        if (m_disposed)
            return;

        for (int c = 1; c <= 3; c++)
        {
            if (Volatile.Read(ref m_pendingCategoryRebuild[c]))
            {
                Volatile.Write(ref m_pendingCategoryRebuild[c], false);
                RebuildUpscaleCategory((TextureUpscaleCategory)c);
            }
        }

        if (m_completedAsyncUpscales.IsEmpty && m_completedAsyncSlabUpscales.IsEmpty)
            return;

        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        double invMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        int uploaded = 0;
        bool activated = false;
        while (uploaded < MaxAsyncUploadsPerFrame && m_completedAsyncSlabUpscales.TryDequeue(out var slabResult))
        {
            var slab = slabResult.Slab;
            if (slab.ArrayTexture.IsDisposed || slab.UploadUpscaleFactor != slabResult.Factor)
                continue;
            if (Volatile.Read(ref m_upscaleGeneration[(int)TextureUpscaleCategory.Sprites]) != slabResult.Generation)
                continue;

            int outDim = slab.BucketSize * slabResult.Factor;
            uint[] scratch = EnsureScratch(ref m_slabLayerScratch, outDim * outDim);
            FillPaddedNearestStretch(slabResult.Pixels, slabResult.Width, slabResult.Height, 1, scratch, outDim);
            UploadDynamicSlabLayerPadded(slab, slabResult.LayerIndex, scratch, outDim);
            activated = true;
            uploaded++;

            if ((System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp) * invMs >= MaxAsyncUploadMsPerFrame)
                return;
        }

        while (uploaded < MaxAsyncUploadsPerFrame && m_completedAsyncUpscales.TryDequeue(out var result))
        {
            if (result.Texture.IsDisposed)
                continue;
            if (Volatile.Read(ref m_upscaleGeneration[(int)result.Category]) != result.Generation)
                continue;

            if (!activated)
            {
                GL.ActiveTexture(BindTextures.BoundTexture);
                activated = true;
            }
            UploadPixelsInPlace(result.Texture, result.Pixels, result.Width, result.Height, result.Flags, result.Factor);
            uploaded++;

            if ((System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp) * invMs >= MaxAsyncUploadMsPerFrame)
                break;
        }
    }

    private void RebuildUpscaleCategory(TextureUpscaleCategory category)
    {
        if (m_disposed || category == TextureUpscaleCategory.None)
            return;

        int targetFactor = GetTargetUpscaleFactor(category);
        int maxTextureSize = GLInfo.MaxTextureSize;

        GL.ActiveTexture(BindTextures.BoundTexture);

        // 1. Rebuild all Texture2DArray buckets belonging to this category in place on their existing TextureIds.
        var ctx = GetTextureContextForCategory(category);
        if (ctx != TextureContext.Default && ArrayTextures.TryGetValue((int)ctx, out var arrayTextureData))
        {
            var entries = arrayTextureData.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.ArrayTexture.IsDisposed)
                    continue;

                int actualFactor = ResolveEffectiveArrayUpscaleFactor(entry.LogicalDimension, entry.SourceImages, targetFactor, ShaderVars.PaletteColorMode, maxTextureSize);
                if (entry.ArrayTexture.UploadUpscaleFactor == actualFactor)
                    continue;

                UploadTextureArrayInPlace(entry.ArrayTexture, entry.SubTextures, entry.SourceImages, entry.LogicalDimension, entry.ResourceNamespace, entry.Flags, category, actualFactor);
            }
        }

        // 1b. Rebuild dynamic on-demand world sprite slabs in place when Sprite upscaling changes.
        if (category == TextureUpscaleCategory.Sprites && m_dynamicSpriteSlabs.Count > 0)
        {
            for (int i = 0; i < m_dynamicSpriteSlabs.Count; i++)
            {
                var slab = m_dynamicSpriteSlabs[i];
                if (slab.ArrayTexture.IsDisposed)
                    continue;
                int actualFactor = ResolveDynamicSlabUpscaleFactor(slab.BucketSize, slab.Capacity, targetFactor, ShaderVars.PaletteColorMode, maxTextureSize);
                if (slab.UploadUpscaleFactor == actualFactor)
                    continue;
                RebuildDynamicSpriteSlabInPlace(slab, actualFactor);
            }
        }

        // 2. Prune disposed standalone textures and collect entries whose upscale factor needs updating.
        var toRebuild = new List<(UpscalableTextureEntry Entry, int ActualFactor)>();
        for (int i = m_upscalableTextures.Count - 1; i >= 0; i--)
        {
            var entry = m_upscalableTextures[i];
            if (entry.Texture.IsDisposed)
            {
                m_upscalableTextures.RemoveAt(i);
                continue;
            }
            if (entry.Category != category)
                continue;

            int actualFactor = ResolveEffectiveUpscaleFactor(entry.SourceImage, targetFactor, ShaderVars.PaletteColorMode, maxTextureSize);
            if (entry.Texture.UploadUpscaleFactor == actualFactor)
                continue;

            toRebuild.Add((entry, actualFactor));
        }

        if (toRebuild.Count == 0)
            return;

        // 3. Compute upscaled pixel buffers in bounded parallel batches, then upload in place on the GL thread.
        int cursor = 0;
        while (cursor < toRebuild.Count)
        {
            long batchBytes = 0;
            int batchEnd = cursor;
            while (batchEnd < toRebuild.Count)
            {
                var (entry, f) = toRebuild[batchEnd];
                long bytes = (long)entry.SourceImage.Width * f * entry.SourceImage.Height * f * 4L;
                if (batchEnd > cursor && batchBytes + bytes > ParallelBatchMemoryBudget)
                    break;
                batchBytes += bytes;
                batchEnd++;
            }

            int batchCount = batchEnd - cursor;
            var batchPixels = new uint[batchCount][];
            if (batchCount == 1)
            {
                var (entry, f) = toRebuild[cursor];
                batchPixels[0] = f > 1
                    ? entry.SourceImage.CreateXbrzUpscaledPixels(f, entry.SeamlessX, entry.SeamlessY)
                    : entry.SourceImage.GetGlTexturePixels(ShaderVars.PaletteColorMode);
            }
            else
            {
                Parallel.For(0, batchCount, idx =>
                {
                    var (entry, f) = toRebuild[cursor + idx];
                    batchPixels[idx] = f > 1
                        ? entry.SourceImage.CreateXbrzUpscaledPixels(f, entry.SeamlessX, entry.SeamlessY)
                        : entry.SourceImage.GetGlTexturePixels(ShaderVars.PaletteColorMode);
                });
            }

            for (int idx = 0; idx < batchCount; idx++)
            {
                var (entry, f) = toRebuild[cursor + idx];
                if (entry.Texture.IsDisposed)
                    continue;
                UploadPixelsInPlace(entry.Texture, batchPixels[idx], entry.SourceImage.Width * f, entry.SourceImage.Height * f, entry.Flags, f);
            }

            cursor = batchEnd;
        }
    }

    private void EnqueueAsyncUpscale(UpscalableTextureEntry entry, int factor, int generation)
    {
        m_pendingAsyncJobs.Enqueue(new AsyncUpscaleJob(entry.Texture, entry.SourceImage, entry.Flags, entry.Category, factor, entry.SeamlessX, entry.SeamlessY, generation));
        TryStartAsyncWorker();
    }

    private void TryStartAsyncWorker()
    {
        while (true)
        {
            int active = Volatile.Read(ref m_activeAsyncWorkers);
            if (active >= m_maxAsyncWorkers)
                return;
            if (Interlocked.CompareExchange(ref m_activeAsyncWorkers, active + 1, active) == active)
            {
                ThreadPool.QueueUserWorkItem(static state => ((LegacyGLTextureManager)state!).RunAsyncUpscaleWorker(), this);
                return;
            }
        }
    }

    private void RunAsyncUpscaleWorker()
    {
        try
        {
            while (!m_disposed)
            {
                if (m_pendingAsyncSlabJobs.TryDequeue(out var slabJob))
                {
                    var slab = slabJob.Slab;
                    if (slab.ArrayTexture.IsDisposed || slab.UploadUpscaleFactor != slabJob.Factor)
                        continue;
                    if (Volatile.Read(ref m_upscaleGeneration[(int)TextureUpscaleCategory.Sprites]) != slabJob.Generation)
                        continue;

                    uint[] scaled = slabJob.SourceImage.CreateXbrzUpscaledPixels(slabJob.Factor, seamlessX: false, seamlessY: false);
                    if (m_disposed || slab.ArrayTexture.IsDisposed || slab.UploadUpscaleFactor != slabJob.Factor)
                        continue;
                    if (Volatile.Read(ref m_upscaleGeneration[(int)TextureUpscaleCategory.Sprites]) != slabJob.Generation)
                        continue;

                    m_completedAsyncSlabUpscales.Enqueue(new AsyncSlabUpscaleResult(
                        slab,
                        slabJob.LayerIndex,
                        scaled,
                        slabJob.SourceImage.Width * slabJob.Factor,
                        slabJob.SourceImage.Height * slabJob.Factor,
                        slabJob.Factor,
                        slabJob.Generation));
                    continue;
                }

                if (!m_pendingAsyncJobs.TryDequeue(out var job))
                    break;

                if (job.Texture.IsDisposed)
                    continue;
                if (Volatile.Read(ref m_upscaleGeneration[(int)job.Category]) != job.Generation)
                    continue;

                uint[] scaledStandalone = job.SourceImage.CreateXbrzUpscaledPixels(job.Factor, job.SeamlessX, job.SeamlessY);
                if (m_disposed || job.Texture.IsDisposed)
                    continue;
                if (Volatile.Read(ref m_upscaleGeneration[(int)job.Category]) != job.Generation)
                    continue;

                m_completedAsyncUpscales.Enqueue(new AsyncUpscaleResult(
                    job.Texture,
                    scaledStandalone,
                    job.SourceImage.Width * job.Factor,
                    job.SourceImage.Height * job.Factor,
                    job.Flags,
                    job.Category,
                    job.Factor,
                    job.Generation));
            }
        }
        finally
        {
            Interlocked.Decrement(ref m_activeAsyncWorkers);
            if (!m_disposed && (!m_pendingAsyncJobs.IsEmpty || !m_pendingAsyncSlabJobs.IsEmpty))
                TryStartAsyncWorker();
        }
    }

    public void UploadAndRegisterUpscalableTexture(GLLegacyTexture texture, Image image, string name,
        ResourceNamespace resourceNamespace, TextureFlags flags, TextureUpscaleCategory category,
        bool seamlessX, bool seamlessY)
    {
        flags = GetFlagsForNamespace(resourceNamespace, flags);
        int requested = GetTargetUpscaleFactor(category);
        int actualFactor = ResolveEffectiveUpscaleFactor(image, requested, ShaderVars.PaletteColorMode, GLInfo.MaxTextureSize);

        UpscalableTextureEntry? trackedEntry = null;
        if (IsTrackableForUpscaling(image, category))
        {
            trackedEntry = new UpscalableTextureEntry(texture, image, flags, category, seamlessX, seamlessY);
            m_upscalableTextures.Add(trackedEntry.Value);
        }

        if (actualFactor > 1 && trackedEntry.HasValue)
        {
            long outPixels = (long)image.Width * actualFactor * image.Height * actualFactor;
            if (category != TextureUpscaleCategory.Sprites && outPixels <= SyncStandalonePixelThreshold)
            {
                uint[] scaled = image.CreateXbrzUpscaledPixels(actualFactor, seamlessX, seamlessY);
                UploadPixelsInPlace(texture, scaled, image.Width * actualFactor, image.Height * actualFactor, flags, actualFactor, name);
                return;
            }

            // On-demand sprite or large texture during gameplay: upload 1x immediately for zero stutter and hot-swap asynchronously.
            UploadPixelsInPlace(texture, image.GetGlTexturePixels(ShaderVars.PaletteColorMode), image.Width, image.Height, flags, 1, name);
            EnqueueAsyncUpscale(trackedEntry.Value, actualFactor, Volatile.Read(ref m_upscaleGeneration[(int)category]));
            return;
        }

        UploadPixelsInPlace(texture, image.GetGlTexturePixels(ShaderVars.PaletteColorMode), image.Width, image.Height, flags, 1, name);
    }

    private unsafe void UploadPixelsInPlace(GLLegacyTexture texture, uint[] pixels, int width, int height, TextureFlags flags, int uploadUpscaleFactor, string? debugName = null)
    {
        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(texture.Target, texture.TextureId);

        if (debugName != null && GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, texture.TextureId, $"Texture: {debugName} ({flags})");

        fixed (uint* pixelPtr = pixels)
        {
            IntPtr ptr = new(pixelPtr);
            if (texture.Target == TextureTarget.Texture2DArray)
            {
                GL.TexImage3D(texture.Target, 0, PixelInternalFormat.Rgba8, width, height, 1, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);

                GL.TexSubImage3D(texture.Target, 0, 0, 0, 0, width, height, depth: 1,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
            else
            {
                GL.TexImage2D(texture.Target, 0, PixelInternalFormat.Rgba8, width, height, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
        }

        bool useMipmaps = FilterUsesMipmaps(Config.Render.Filter.Texture.Value, ShaderVars.PaletteColorMode);
        if (useMipmaps)
            GL.GenerateMipmap(texture.Target == TextureTarget.Texture2DArray ? GenerateMipmapTarget.Texture2DArray : GenerateMipmapTarget.Texture2D);
        SetTextureParameters(texture.Target, flags);

        GL.BindTexture(texture.Target, 0);
        texture.Flags = flags;
        texture.HasMipmaps = useMipmaps;
        texture.UploadUpscaleFactor = uploadUpscaleFactor;
    }

    private unsafe void UploadTextureArrayInPlace(GLLegacyTexture arrayTexture, GLLegacyTexture[]? subTextures,
        Image[] sourceImages, Dimension logicalDimension, ResourceNamespace resourceNamespace,
        TextureFlags flags, TextureUpscaleCategory category, int actualFactor, string? debugLabel = null)
    {
        flags = GetFlagsForNamespace(resourceNamespace, flags);
        int outW = logicalDimension.Width * actualFactor;
        int outH = logicalDimension.Height * actualFactor;
        int layerCount = sourceImages.Length;

        GL.ActiveTexture(BindTextures.BoundTexture);
        GL.BindTexture(arrayTexture.Target, arrayTexture.TextureId);
        GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8, outW, outH, layerCount, 0,
            PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);

        if (debugLabel != null && GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, arrayTexture.TextureId, $"Texture: {debugLabel} ({flags})");

        if (actualFactor > 1)
        {
            bool seamlessX = category == TextureUpscaleCategory.Textures && (flags & TextureFlags.ClampX) == 0;
            bool seamlessY = category == TextureUpscaleCategory.Textures && (flags & TextureFlags.ClampY) == 0;
            long layerBytes = Math.Max(1L, (long)outW * outH * 4L);
            int maxBatch = (int)Math.Clamp(ParallelBatchMemoryBudget / layerBytes, 1, layerCount);
            uint[][] batchBuffers = new uint[maxBatch][];

            int cursor = 0;
            while (cursor < layerCount)
            {
                int batchCount = Math.Min(maxBatch, layerCount - cursor);
                if (batchCount == 1)
                {
                    batchBuffers[0] = BuildUpscaledArrayLayerPixels(sourceImages[cursor], outW, outH, actualFactor, seamlessX, seamlessY);
                }
                else
                {
                    Parallel.For(0, batchCount, idx =>
                    {
                        batchBuffers[idx] = BuildUpscaledArrayLayerPixels(sourceImages[cursor + idx], outW, outH, actualFactor, seamlessX, seamlessY);
                    });
                }

                for (int idx = 0; idx < batchCount; idx++)
                {
                    fixed (uint* pixelPtr = batchBuffers[idx])
                    {
                        GL.TexSubImage3D(arrayTexture.Target, 0, 0, 0, zoffset: cursor + idx, outW, outH,
                            depth: 1, PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, new IntPtr(pixelPtr));
                    }
                    batchBuffers[idx] = null!;
                }

                cursor += batchCount;
            }
        }
        else
        {
            uint[]? paddedScratch = null;
            bool paletteMode = ShaderVars.PaletteColorMode;
            for (int i = 0; i < layerCount; i++)
            {
                Image img = sourceImages[i];
                uint[] srcPixels = img.GetGlTexturePixels(paletteMode);
                uint[] uploadPixels;
                if (img.Width == outW && img.Height == outH)
                {
                    uploadPixels = srcPixels;
                }
                else
                {
                    paddedScratch ??= new uint[outW * outH];
                    Array.Clear(paddedScratch);
                    int copyW = Math.Min(img.Width, outW);
                    int copyH = Math.Min(img.Height, outH);
                    for (int y = 0; y < copyH; y++)
                        Array.Copy(srcPixels, y * img.Width, paddedScratch, y * outW, copyW);
                    uploadPixels = paddedScratch;
                }

                fixed (uint* pixelPtr = uploadPixels)
                {
                    GL.TexSubImage3D(arrayTexture.Target, 0, 0, 0, zoffset: i, outW, outH,
                        depth: 1, PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, new IntPtr(pixelPtr));
                }
            }
        }

        GL.GenerateMipmap(GenerateMipmapTarget.Texture2DArray);
        SetTextureParameters(arrayTexture.Target, flags);
        GL.BindTexture(arrayTexture.Target, 0);

        arrayTexture.Flags = flags;
        arrayTexture.HasMipmaps = true;
        arrayTexture.UploadUpscaleFactor = actualFactor;
        if (subTextures != null)
        {
            for (int i = 0; i < subTextures.Length; i++)
            {
                subTextures[i].Flags = flags;
                subTextures[i].UploadUpscaleFactor = actualFactor;
            }
        }
    }

    private static uint[] BuildUpscaledArrayLayerPixels(Image img, int outW, int outH, int factor, bool seamlessX, bool seamlessY)
    {
        uint[] scaled = img.CreateXbrzUpscaledPixels(factor, seamlessX, seamlessY);
        int scaledW = img.Width * factor;
        int scaledH = img.Height * factor;
        if (scaledW == outW && scaledH == outH)
            return scaled;

        uint[] padded = new uint[outW * outH];
        int copyW = Math.Min(scaledW, outW);
        int copyH = Math.Min(scaledH, outH);
        for (int y = 0; y < copyH; y++)
            Array.Copy(scaled, y * scaledW, padded, y * outW, copyW);
        return padded;
    }

    public GLLegacyTexture GetParentArrayTexture(int index, bool repeatY = true)
    {
        var texture = GetTexture(index, repeatY);
        return texture.ParentArrayTexture ?? texture;
    }

    private void HandleFilterChange(object? sender, FilterType e)
    {
        bool needsMipmaps = FilterUsesMipmaps(e, ShaderVars.PaletteColorMode);
        UpdateTextureTrackerFilter(TextureTracker, needsMipmaps);
        UpdateTextureTrackerFilter(TextureTrackerClamp, needsMipmaps);

        foreach (GLLegacyTexture texture in m_registeredTextures)
        {
            ApplyTextureFilterAndMipmaps(texture, needsMipmaps);
        }

        for (int i = 0; i < m_dynamicSpriteSlabs.Count; i++)
        {
            var arrayTex = m_dynamicSpriteSlabs[i].ArrayTexture;
            if (!arrayTex.IsDisposed)
                ApplyTextureFilterAndMipmaps(arrayTex, needsMipmaps);
        }
    }

    private void ApplyTextureFilterAndMipmaps(GLLegacyTexture texture, bool needsMipmaps)
    {
        texture.Bind();
        if (needsMipmaps && !texture.HasMipmaps)
        {
            GL.GenerateMipmap(texture.Target == TextureTarget.Texture2DArray
                ? GenerateMipmapTarget.Texture2DArray
                : GenerateMipmapTarget.Texture2D);
            texture.HasMipmaps = true;
        }
        SetTextureFilter(texture.Target);
        texture.Unbind();
    }

    private void UpdateTextureTrackerFilter(ResourceTracker<GLLegacyTexture> tracker, bool needsMipmaps)
    {
        foreach (var key in tracker.GetKeys())
        {
            foreach (var texture in tracker.GetValues(key))
            {
                ApplyTextureFilterAndMipmaps(texture, needsMipmaps);
            }
        }
    }

    private void HandleAnisotropyChange(object? sender, int e)
    {
        foreach (GLLegacyTexture texture in TextureTracker.GetValues())
        {
            texture.Bind();
            SetAnisotropicFiltering(texture.Target);
            texture.Unbind();
        }

        foreach (GLLegacyTexture texture in TextureTrackerClamp.GetValues())
        {
            texture.Bind();
            SetAnisotropicFiltering(texture.Target);
            texture.Unbind();
        }

        foreach (GLLegacyTexture texture in m_registeredTextures)
        {
            texture.Bind();
            SetAnisotropicFiltering(texture.Target);
            texture.Unbind();
        }

        for (int i = 0; i < m_dynamicSpriteSlabs.Count; i++)
        {
            var arrayTex = m_dynamicSpriteSlabs[i].ArrayTexture;
            if (arrayTex.IsDisposed)
                continue;
            arrayTex.Bind();
            SetAnisotropicFiltering(arrayTex.Target);
            arrayTex.Unbind();
        }
    }

    ~LegacyGLTextureManager()
    {
        FailedToDispose(this);
        PerformDispose();
    }

    private static TextureFlags GetFlagsForNamespace(ResourceNamespace resourceNamespace, TextureFlags flags)
    {
        if (resourceNamespace == ResourceNamespace.Sprites ||
            resourceNamespace == ResourceNamespace.Brightmaps ||
            resourceNamespace == ResourceNamespace.Graphics ||
            resourceNamespace == ResourceNamespace.Undefined)
            flags = TextureFlags.ClampX | TextureFlags.ClampY;
        return flags;
    }

    public unsafe void UploadAndSetParameters(GLLegacyTexture texture, Image image, string name, ResourceNamespace resourceNamespace, TextureFlags flags)
    {
        GL.BindTexture(texture.Target, texture.TextureId);
        flags = GetFlagsForNamespace(resourceNamespace, flags);

        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, texture.TextureId, $"Texture: {name} ({flags})");

        fixed (uint* pixelPtr = image.GetGlTexturePixels(ShaderVars.PaletteColorMode))
        {
            IntPtr ptr = new(pixelPtr);
            if (texture.Target == TextureTarget.Texture2DArray)
            {
                GL.TexImage3D(texture.Target, 0, PixelInternalFormat.Rgba8, image.Width, image.Height, 1, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);

                GL.TexSubImage3D(texture.Target, 0, 0, 0, 0, image.Width, image.Height, depth: 1, 
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
            else
            {
                // Because the C# image format is 'ARGB', we can get it into the
                // RGBA format by doing a BGRA format and then reversing it.
                GL.TexImage2D(texture.Target, 0, PixelInternalFormat.Rgba8, image.Width, image.Height, 0,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
        }

        bool useMipmaps = FilterUsesMipmaps(Config.Render.Filter.Texture.Value, ShaderVars.PaletteColorMode);
        if (useMipmaps)
            GL.GenerateMipmap(texture.Target == TextureTarget.Texture2DArray ? GenerateMipmapTarget.Texture2DArray : GenerateMipmapTarget.Texture2D);
        SetTextureParameters(texture.Target, flags);

        GL.BindTexture(texture.Target, 0);
        texture.Flags = flags;
        texture.HasMipmaps = useMipmaps;
    }

    public unsafe override void ReUpload(GLLegacyTexture texture, Image image, uint[] imagePixels)
    {
        GL.BindTexture(texture.Target, texture.TextureId);

        fixed (uint* pixelPtr = imagePixels)
        {
            IntPtr ptr = new(pixelPtr);
            if (texture.Target == TextureTarget.Texture2DArray)
            {
                GL.TexSubImage3D(texture.Target, 0, 0, 0, 0, image.Width, image.Height, depth: 1,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
            else
            {
                GL.TexSubImage2D(texture.Target, 0, 0, 0, image.Width, image.Height,
                    PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, ptr);
            }
        }

        GL.BindTexture(texture.Target, 0);
    }

    /// <summary>
    /// Creates a new texture. The caller is responsible for disposing it.
    /// </summary>
    /// <param name="image">The image that makes up this texture.</param>
    /// <param name="name">The name of the texture.</param>
    /// <param name="resourceNamespace">What namespace the texture is from.
    /// </param>
    /// <returns>A new texture.</returns>
    protected override void AttachHeightmap(GLLegacyTexture glTexture, Resources.Texture texture, TextureFlags flags)
    {
        if (glTexture == NullTexture || glTexture == TransparentNullTexture || glTexture.HeightmapArrayTexture != null)
            return;

        var gldefs = ArchiveCollection.Definitions.GldefsDefinition;
        if (!gldefs.HasParallaxMaterials)
            return;

        var mat = gldefs.FindParallaxMaterial(texture.Name, texture.Namespace);
        if (mat == null)
            return;

        var img = ArchiveCollection.ImageRetriever.GetByFullPath(mat.HeightmapPath, ResourceNamespace.Undefined);
        if (img == null || img.Width <= 0 || img.Height <= 0)
            return;

        glTexture.HeightmapArrayTexture = CreateHeightmapTextureArray([img], new Dimension(img.Width, img.Height), $"[HEIGHTMAP] {texture.Name}", flags);
    }

    protected override void AttachHeightmapArray(GLLegacyTexture arrayTexture, Span<Resources.Texture> textures, Dimension dimension, TextureFlags flags)
    {
        var gldefs = ArchiveCollection.Definitions.GldefsDefinition;
        if (!gldefs.HasParallaxMaterials || textures.Length == 0)
            return;

        Image?[]? heightImages = null;
        int maxW = 0;
        int maxH = 0;

        for (int i = 0; i < textures.Length; i++)
        {
            var tex = textures[i];
            var mat = gldefs.FindParallaxMaterial(tex.Name, tex.Namespace);
            if (mat == null)
                continue;

            var img = ArchiveCollection.ImageRetriever.GetByFullPath(mat.HeightmapPath, ResourceNamespace.Undefined);
            if (img == null || img.Width <= 0 || img.Height <= 0)
                continue;

            heightImages ??= new Image?[textures.Length];
            heightImages[i] = img;
            if (img.Width > maxW) maxW = img.Width;
            if (img.Height > maxH) maxH = img.Height;
        }

        if (heightImages == null || maxW <= 0 || maxH <= 0)
            return;

        // Cap array layer dimensions to keep VRAM modest while preserving crisp detail
        int targetW = Math.Min(maxW, 256);
        int targetH = Math.Min(maxH, 256);
        arrayTexture.HeightmapArrayTexture = CreateHeightmapTextureArray(heightImages, new Dimension(targetW, targetH), $"[HEIGHTMAP ARRAY] {arrayTexture.Name}", flags);
        int populatedCount = 0;
        for (int i = 0; i < heightImages.Length; i++)
            if (heightImages[i] != null) populatedCount++;
        NLog.LogManager.GetCurrentClassLogger().Debug($"Uploaded parallax heightmap array ({populatedCount}/{heightImages.Length} layers, {targetW}x{targetH}) for {arrayTexture.Name}");
    }

    private unsafe GLLegacyTexture CreateHeightmapTextureArray(Image?[] heightImages, Dimension dim, string name, TextureFlags flags)
    {
        int textureId = GL.GenTexture();
        var heightTex = new GLLegacyTexture(textureId, name, dim, default, ResourceNamespace.Textures, TextureTarget.Texture2DArray, 0, 0, 0)
        {
            Flags = flags,
            IsParentArray = true
        };

        GL.ActiveTexture(BindTextures.HeightmapTexture);
        GL.BindTexture(TextureTarget.Texture2DArray, textureId);
        if (GLInfo.DebugLabel)
            GLHelper.ObjectLabel(ObjectLabelIdentifier.Texture, textureId, name);

        GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba8, dim.Width, dim.Height, heightImages.Length, 0,
            PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, IntPtr.Zero);

        var layerPixels = new uint[dim.Width * dim.Height];
        for (int i = 0; i < heightImages.Length; i++)
        {
            var src = heightImages[i];
            if (src == null)
            {
                Array.Clear(layerPixels); // Alpha = 0 signals "no parallax on this layer"
            }
            else if (src.Width == dim.Width && src.Height == dim.Height)
            {
                var srcPixels = src.m_pixels;
                for (int p = 0; p < layerPixels.Length; p++)
                    layerPixels[p] = (srcPixels[p] & 0x00FFFFFFu) | 0xFF000000u; // Alpha = 255
            }
            else
            {
                var srcPixels = src.m_pixels;
                int sw = src.Width;
                int sh = src.Height;
                for (int y = 0; y < dim.Height; y++)
                {
                    int sy = (int)((long)y * sh / dim.Height);
                    int dstRow = y * dim.Width;
                    int srcRow = sy * sw;
                    for (int x = 0; x < dim.Width; x++)
                    {
                        int sx = (int)((long)x * sw / dim.Width);
                        layerPixels[dstRow + x] = (srcPixels[srcRow + sx] & 0x00FFFFFFu) | 0xFF000000u;
                    }
                }
            }

            fixed (uint* ptr = layerPixels)
            {
                GL.TexSubImage3D(TextureTarget.Texture2DArray, 0, 0, 0, zoffset: i, dim.Width, dim.Height,
                    depth: 1, PixelFormat.Bgra, PixelType.UnsignedInt8888Reversed, new IntPtr(ptr));
            }
        }

        TextureWrapMode wrapS = (flags & TextureFlags.ClampX) != 0 ? TextureWrapMode.ClampToEdge : TextureWrapMode.Repeat;
        TextureWrapMode wrapT = (flags & TextureFlags.ClampY) != 0 ? TextureWrapMode.ClampToEdge : TextureWrapMode.Repeat;
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)wrapS);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)wrapT);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
        GL.ActiveTexture(BindTextures.BoundTexture);

        return heightTex;
    }

    protected override GLLegacyTexture GenerateTexture(Image image, string name,
        ResourceNamespace resourceNamespace, TextureFlags flags = TextureFlags.Default, TextureUpscaleCategory upscaleCategory = TextureUpscaleCategory.None)
    {
        int textureId = GL.GenTexture();
        GLLegacyTexture texture = new(textureId, name, image.Dimension, image.Offset, image.Namespace, TextureTarget.Texture2D, 
            image.TransparentPixelCount(), image.BlankRowsFromTop, image.BlankRowsFromBottom, hasPartialAlpha: image.HasPartialAlpha())
        {
            LogicalDimension = image.LogicalDimension,
            TextureScale = image.TextureScale
        };
        TextureFlags effectiveFlags = GetFlagsForNamespace(resourceNamespace, flags);
        bool seamlessX = upscaleCategory == TextureUpscaleCategory.Textures && (effectiveFlags & TextureFlags.ClampX) == 0;
        bool seamlessY = upscaleCategory == TextureUpscaleCategory.Textures && (effectiveFlags & TextureFlags.ClampY) == 0;
        UploadAndRegisterUpscalableTexture(texture, image, name, resourceNamespace, effectiveFlags, upscaleCategory, seamlessX, seamlessY);

        return texture;
    }

    protected override GLLegacyTexture[] GenerateTextureArray(Image[] sourceImages, Dimension dimension, ResourceNamespace resourceNamespace, TextureFlags flags,
        TextureContext textureContext, out GLLegacyTexture arrayTexture)
    {
        int imageLength = sourceImages.Length;
        var textures = new GLLegacyTexture[imageLength];
        int textureId = GL.GenTexture();
        arrayTexture = new GLLegacyTexture(textureId, $"Texture Array {textureContext} {dimension} Length={imageLength}", dimension, default, resourceNamespace, TextureTarget.Texture2DArray, 0, 0, 0,
            textureContext: textureContext);

        var category = GetUpscaleCategoryForContext(textureContext);
        int targetFactor = GetTargetUpscaleFactor(category);
        int actualFactor = ResolveEffectiveArrayUpscaleFactor(dimension, sourceImages, targetFactor, ShaderVars.PaletteColorMode, GLInfo.MaxTextureSize);

        for (int imageIndex = 0; imageIndex < imageLength; imageIndex++)
        {
            var image = sourceImages[imageIndex];
            var subTexture = new GLLegacyTexture(textureId, $"Sub Image {imageIndex}", image.Dimension, image.Offset, resourceNamespace, TextureTarget.Texture2DArray,
                image.TransparentPixelCount(), image.BlankRowsFromTop, image.BlankRowsFromBottom, ownsTexture: false, hasPartialAlpha: image.HasPartialAlpha())
            {
                ArrayIndex = imageIndex,
                ParentArrayTexture = arrayTexture,
                LogicalDimension = image.LogicalDimension,
                TextureScale = image.TextureScale,
                UploadUpscaleFactor = actualFactor
            };
            textures[imageIndex] = subTexture;
        }

        UploadTextureArrayInPlace(arrayTexture, textures, sourceImages, dimension, resourceNamespace, flags, category, actualFactor, arrayTexture.Name);

        arrayTexture.IsParentArray = true;
        return textures;
    }

    /// <summary>
    /// Creates a new font. The caller is responsible for disposing it.
    /// </summary>
    /// <param name="font">The font to make this from.</param>
    /// <param name="name">The name of the font.</param>
    /// <returns>A newly allocated font texture.</returns>
    protected override GLFontTexture<GLLegacyTexture> GenerateFont(Font font, string name)
    {
        GLLegacyTexture texture = GenerateTexture(font.Image, $"[FONT] {name}", ResourceNamespace.Fonts, TextureFlags.ClampX | TextureFlags.ClampY, TextureUpscaleCategory.None);
        GLFontTexture<GLLegacyTexture> fontTexture = new(texture, font);
        InsertTrackedTexture(TextureTrackerClamp, name, ResourceNamespace.Fonts, texture);
        return fontTexture;
    }

    private void SetTextureParameters(TextureTarget targetType, TextureFlags flags)
    {
        TextureWrapMode textureWrapS = (flags & TextureFlags.ClampX) != 0 ? TextureWrapMode.ClampToEdge : TextureWrapMode.Repeat;
        TextureWrapMode textureWrapT = (flags & TextureFlags.ClampY) != 0 ? TextureWrapMode.ClampToEdge : TextureWrapMode.Repeat;
        GL.TexParameter(targetType, TextureParameterName.TextureWrapS, (int)textureWrapS);
        GL.TexParameter(targetType, TextureParameterName.TextureWrapT, (int)textureWrapT);

        SetTextureFilter(targetType);
        SetAnisotropicFiltering(targetType);
    }

    public void SetTextureFilter(TextureTarget targetType)
    {
        (var magFilter, var minFilter) = FindFilterValues(Config.Render.Filter.Texture.Value);
        GL.TexParameter(targetType, TextureParameterName.TextureMagFilter, (int)magFilter);
        GL.TexParameter(targetType, TextureParameterName.TextureMinFilter, (int)minFilter);
    }

    private static (TextureMagFilter magFilter, TextureMinFilter minFilter) FindFilterValues(FilterType filterType)
    {
        // Filtering must be nearest for colormap support
        if (ShaderVars.PaletteColorMode)
            return (TextureMagFilter.Nearest, TextureMinFilter.Nearest);

        return filterType switch
        {
            FilterType.Bilinear => (TextureMagFilter.Linear, TextureMinFilter.Linear),
            FilterType.Trilinear => (TextureMagFilter.Linear, TextureMinFilter.LinearMipmapLinear),
            FilterType.NeareastBilinear => (TextureMagFilter.Nearest, TextureMinFilter.Linear),
            FilterType.NearestTrilinear => (TextureMagFilter.Nearest, TextureMinFilter.LinearMipmapLinear),
            _ => (TextureMagFilter.Nearest, TextureMinFilter.Nearest),
        };
    }

    public void SetAnisotropicFiltering(TextureTarget targetType)
    {
        // Anisotropy must be 1 for colormap support
        if (ShaderVars.PaletteColorMode)
        {
            GL.TexParameter(targetType, (TextureParameterName)All.TextureMaxAnisotropy, 1);
            return;
        }

        if (Config.Render.Anisotropy <= 1)
            return;

        float value = Config.Render.Anisotropy.Value.Clamp(1, (int)GLLimits.MaxAnisotropy);
        GL.TexParameter(targetType, (TextureParameterName)All.TextureMaxAnisotropy, value);
    }

    private void PerformDispose()
    {
        if (m_disposed)
            return;

        Config.Render.Filter.Texture.OnChanged -= HandleFilterChange;
        Config.Render.Anisotropy.OnChanged -= HandleAnisotropyChange;
        Config.Render.Upscale.Textures.OnChanged -= HandleTextureUpscaleChange;
        Config.Render.Upscale.Sprites.OnChanged -= HandleSpriteUpscaleChange;
        Config.Render.Upscale.Hud.OnChanged -= HandleHudUpscaleChange;
        for (int i = 0; i < m_upscaleGeneration.Length; i++)
            Interlocked.Increment(ref m_upscaleGeneration[i]);
        m_upscalableTextures.Clear();
        DestroyDynamicSpriteSlabs();
        while (m_pendingAsyncJobs.TryDequeue(out _)) { }
        while (m_completedAsyncUpscales.TryDequeue(out _)) { }
        while (m_pendingAsyncSlabJobs.TryDequeue(out _)) { }
        while (m_completedAsyncSlabUpscales.TryDequeue(out _)) { }
        NullHeightmapTexture.Dispose();

        m_disposed = true;
    }

    public override void Dispose()
    {
        base.Dispose();
        PerformDispose();
    }
}
