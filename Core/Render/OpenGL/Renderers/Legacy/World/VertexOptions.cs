using System;
using System.Runtime.CompilerServices;

namespace Helion.Render.OpenGL.Renderers.Legacy.World;

public static class VertexOptions
{
    // When overrideLightIndex is non-zero then lighting uses index overrideLightIndex - 1
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float PackSurface(int topLeft, float alpha, int addAlpha, int upper, int lower, int overrideLightIndex, int textureIndex)
    {
        int alphaByte = (int)(alpha * 255.0f);
        int packed = (alphaByte & 0xFF) | (topLeft << 8) | (addAlpha << 9) | (upper << 10) | (lower << 11) | (overrideLightIndex << 12) | ((textureIndex & 0xFFFFF) << 13);
        return *(float*)&packed;
    }
    
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    // UvFlags only required for walls
    public static unsafe float PackRender(int lightIndex, int vertexLightLevel, UvFlags uvFlags = UvFlags.Normal)
    {
        // lightIndex 22 bits, uvFlags 2 bits, vertexLightLevel 8 bits
        int packed = ((lightIndex & 0x3FFFFF) << 10) | (((int)uvFlags & 0x3) << 8) | (vertexLightLevel & 0xFF);
        return *(float*)&packed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float LightLevelAdd(int mapId, int lightLevelAdd)
    {
        // Packs LightLevelAdd with MapId
        // First bit is sign, next 8 are lightLevelAdd, last 23 are mapId
        int signMask = lightLevelAdd >> 31;
        lightLevelAdd = (lightLevelAdd ^ signMask) - signMask;
        int packed = ((mapId & 0xFFFFFF) << 9) | ((lightLevelAdd & 0xFF) << 1) | (signMask & 1);
        return *(float*)&packed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float EntityPackSurface(float alpha, int fuzz, int flipU, int colormap, int lightLevel)
    {
        int alphaByte = (int)(alpha * 255.0f);
        int packed = (alphaByte & 0xFF) | (fuzz << 8) | (flipU << 9) | (Math.Clamp(lightLevel, 0, 255) << 10) | (colormap << 18);
        return *(float*)&packed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float EntityPackRender(int lightIndex, int renderIndex)
    {
        int packed = (lightIndex << 12) | (renderIndex & 0xFFF);
        return *(float*)&packed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float EntityPackXYZ(int offsetXY, int offsetZ)
    {
        // Shift negative bit for mask to get absolute value and sign bit to remove branches
        int maskXY = offsetXY >> 31;
        int maskZ = offsetZ >> 31;
        offsetXY = (offsetXY ^ maskXY) - maskXY;
        offsetZ = (offsetZ ^ maskZ) - maskZ;
        int offsetXYSign = maskXY & 1;
        int offsetZSign = maskZ & 1;

        int packed = (offsetXYSign << 31) | (offsetZSign << 30) | (offsetXY << 16) | offsetZ;
        return *(float*)&packed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float EntityPackTextureInfo(int paddedWidth, int paddedHeight)
    {
        int packed = ((paddedWidth & 0xFFFF) << 16) | (paddedHeight & 0xFFFF);
        return *(float*)&packed;
    }

    public const int EntityShadeModeNone = 0;
    public const int EntityShadeModeFreezeTint = 1;
    public const int EntityShadeModeStencil = 2;
    public const int EntityShadeModeShaded = 3;

    public const int EntityOrientYBillboard = 0;
    public const int EntityOrientXYBillboard = 1;
    public const int EntityOrientFlatSprite = 2;
    public const int EntityOrientWallSprite = 3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float EntityPackShadeColor(uint shadeColor, int mode = EntityShadeModeFreezeTint)
    {
        if (mode == EntityShadeModeNone || (mode == EntityShadeModeFreezeTint && shadeColor == 0))
            return 0f;

        // Bits 24..25 encode shade mode (1=luma freeze tint, 2=TM_STENCIL, 3=TM_ALPHATEXTURE/Shaded).
        // Non-zero bits 24..25 guarantee IEEE-754 exponent 2..7 (normal finite float, never denormal/NaN/Inf),
        // including when shadeColor is pure black (0x000000).
        int packed = ((mode & 0x3) << 24) | (int)(shadeColor & 0x00FFFFFFu);
        return *(float*)&packed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float EntityPackOrientation(int orientMode, bool flipV, double angleRadians, bool rollCenter = false)
    {
        if (orientMode == EntityOrientYBillboard && !flipV && !rollCenter && angleRadians == 0.0)
            return 0f;

        const double TwoPi = Math.PI * 2.0;
        double normalized = angleRadians % TwoPi;
        if (normalized < 0.0)
            normalized += TwoPi;
        int angle16 = (int)(normalized * (65536.0 / TwoPi)) & 0xFFFF;

        // Bit 24 marks non-default orientation and guarantees IEEE-754 exponent 2..3 (normal finite float).
        // Bits 0..1: orientMode (0=YBillboard, 1=XYBillboard, 2=FlatSprite, 3=WallSprite)
        // Bit 2: flipV
        // Bit 3: rollCenter (rotate around visual sprite center instead of anchor offset)
        // Bits 8..23: 16-bit angle in [0, 2*PI)
        int packed = (1 << 24) | (angle16 << 8) | ((rollCenter ? 1 : 0) << 3) | ((flipV ? 1 : 0) << 2) | (orientMode & 0x3);
        return *(float*)&packed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float EntityPackShadowOptions(float alpha, int flipU, int flipV, int lightLevel)
    {
        int alphaByte = Math.Clamp((int)(alpha * 255.0f), 0, 255);
        int lightByte = Math.Clamp(lightLevel, 0, 255);
        // Bit 24 sentinel guarantees a normal finite IEEE-754 float (never denormal/NaN/Inf).
        // Bits 0..7: alpha byte, bit 8: flipU, bit 9: flipV, bits 10..17: sector light level.
        int packed = (1 << 24) | (lightByte << 10) | ((flipV & 1) << 9) | ((flipU & 1) << 8) | alphaByte;
        return *(float*)&packed;
    }
}
