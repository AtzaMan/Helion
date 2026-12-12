using System;

namespace Helion.ZScript.Runtime;

/// <summary>
/// UZDoom actor RenderFlags constants (matching wadsrc/static/zscript/constants.zs).
/// </summary>
[Flags]
public enum ZScriptRenderFlags
{
    None = 0,
    XFlip = 1 << 0,
    YFlip = 1 << 1,
    ForceXyBillboard = 1 << 2,
    ForceYBillboard = 1 << 3,
    FlatSprite = 1 << 4,
    WallSprite = 1 << 5,
    RollSprite = 1 << 6,
    RollCenter = 1 << 7,
    InterpolateAngles = 1 << 8,
    Invisible = 1 << 9,
    NoShadow = 1 << 10,
    MaskSprite = 1 << 11,
    SpriteFlip = 1 << 12,
    AbsoluteAngle = 1 << 13,
    NoInterpolate = 1 << 14,
}

public static class ZScriptMath
{
    public const double DegToRad = Math.PI / 180.0;
    public const double RadToDeg = 180.0 / Math.PI;

    public static double Normalize180(double deg)
    {
        deg %= 360.0;
        if (deg > 180.0) deg -= 360.0;
        else if (deg <= -180.0) deg += 360.0;
        return deg;
    }

    public static double Normalize360(double deg)
    {
        deg %= 360.0;
        if (deg < 0.0) deg += 360.0;
        if (deg >= 360.0) deg = 0.0;
        return deg;
    }

    public static double DeltaAngle(double aDeg, double bDeg) => Normalize180(bDeg - aDeg);

    public static double DeltaAngleRadians(double aRad, double bRad)
    {
        double diff = (bRad - aRad) % (Math.PI * 2.0);
        if (diff > Math.PI) diff -= Math.PI * 2.0;
        else if (diff <= -Math.PI) diff += Math.PI * 2.0;
        return diff;
    }
}
