using System;
using System.Globalization;

namespace Helion.ZScript.Compiler;

public readonly record struct ZScriptSourceLocation(string FileName, int Line, int Column)
{
    public static readonly ZScriptSourceLocation Unknown = new("<unknown>", 0, 0);

    public override string ToString() => $"{FileName}:{Line}:{Column}";
}

public enum ZScriptDiagnosticSeverity
{
    Info,
    Warning,
    Error
}

public readonly record struct ZScriptDiagnostic(
    ZScriptDiagnosticSeverity Severity,
    string Message,
    ZScriptSourceLocation Location)
{
    public override string ToString() => $"{Severity} at {Location}: {Message}";
}

public readonly record struct ZScriptVersion(int Major, int Minor, int Revision = 0) : IComparable<ZScriptVersion>
{
    public static readonly ZScriptVersion Zero = new(0, 0, 0);
    public static readonly ZScriptVersion Latest = new(5, 0, 0);

    public static bool TryParse(ReadOnlySpan<char> text, out ZScriptVersion version)
    {
        version = Zero;
        if (text.IsEmpty)
            return false;

        int dot1 = text.IndexOf('.');
        if (dot1 < 0)
        {
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int majorOnly))
            {
                version = new(majorOnly, 0, 0);
                return true;
            }
            return false;
        }

        if (!int.TryParse(text[..dot1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int major))
            return false;

        var rest = text[(dot1 + 1)..];
        int dot2 = rest.IndexOf('.');
        if (dot2 < 0)
        {
            if (!int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor))
                return false;
            version = new(major, minor, 0);
            return true;
        }

        if (!int.TryParse(rest[..dot2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minorPart))
            return false;
        if (!int.TryParse(rest[(dot2 + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int revPart))
            return false;

        version = new(major, minorPart, revPart);
        return true;
    }

    public int CompareTo(ZScriptVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        return c != 0 ? c : Revision.CompareTo(other.Revision);
    }

    public static bool operator <(ZScriptVersion a, ZScriptVersion b) => a.CompareTo(b) < 0;
    public static bool operator >(ZScriptVersion a, ZScriptVersion b) => a.CompareTo(b) > 0;
    public static bool operator <=(ZScriptVersion a, ZScriptVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >=(ZScriptVersion a, ZScriptVersion b) => a.CompareTo(b) >= 0;

    public override string ToString() => $"{Major}.{Minor}.{Revision}";
}
