using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Resources.Archives.Entries;
using Helion.Util.Parser;

namespace Helion.Resources.Definitions.ZDoom;

public enum CVarInfoType
{
    Int,
    Float,
    Bool,
    String,
    Color
}

public sealed class CVarInfoEntry
{
    public string Name { get; set; } = string.Empty;
    public CVarInfoType Type { get; set; }
    public string Scope { get; set; } = "user"; // user, server, nosave
    public bool NoArchive { get; set; }
    public string DefaultValue { get; set; } = string.Empty;

    /// <summary>
    /// Per ZDoom CVARINFO semantics, all scopes (user, server, nosave) archive to user config
    /// unless explicitly marked <c>noarchive</c>.
    /// </summary>
    public bool SaveToUserConfig => !NoArchive;

    /// <summary>
    /// Per ZDoom CVARINFO semantics, <c>server</c> CVars (CVAR_SERVERINFO) belong to the playsim
    /// and persist across map transitions and savegames even when marked <c>noarchive</c>.
    /// </summary>
    public bool IsServerScope =>
        Scope.Equals("server", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Parses UZDoom CVARINFO lumps declaring custom mod CVars (used heavily by ZScript & Voxel mods).
/// </summary>
public sealed class CVarInfoDefinition
{
    public Dictionary<string, CVarInfoEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Parse(Entry entry) => Parse(entry.ReadDataAsString());

    public void Parse(string text)
    {
        var parser = new SimpleParser();
        parser.Parse(text);

        while (!parser.IsDone())
        {
            string scope = "user";
            bool noArchive = false;

            while (!parser.IsDone())
            {
                string tok = parser.PeekString();
                if (tok.Equals("user", StringComparison.OrdinalIgnoreCase) ||
                    tok.Equals("server", StringComparison.OrdinalIgnoreCase) ||
                    tok.Equals("nosave", StringComparison.OrdinalIgnoreCase))
                {
                    scope = parser.ConsumeString().ToLowerInvariant();
                }
                else if (tok.Equals("noarchive", StringComparison.OrdinalIgnoreCase) ||
                         tok.Equals("cheat", StringComparison.OrdinalIgnoreCase) ||
                         tok.Equals("latch", StringComparison.OrdinalIgnoreCase))
                {
                    if (tok.Equals("noarchive", StringComparison.OrdinalIgnoreCase))
                        noArchive = true;
                    parser.ConsumeString();
                }
                else
                {
                    break;
                }
            }

            if (parser.IsDone())
                break;

            string typeStr = parser.ConsumeString();
            if (!TryParseType(typeStr, out var cvarType))
            {
                parser.ConsumeLine();
                continue;
            }

            if (parser.IsDone())
                break;

            string name = parser.ConsumeString().TrimEnd(';');
            string defaultVal = cvarType switch
            {
                CVarInfoType.Bool => "false",
                CVarInfoType.Float => "0.0",
                CVarInfoType.Int => "0",
                _ => string.Empty
            };

            if (!parser.IsDone() && parser.ConsumeIf("="))
            {
                if (!parser.IsDone())
                    defaultVal = parser.ConsumeString().TrimEnd(';');
            }

            parser.ConsumeIf(";");

            if (!string.IsNullOrWhiteSpace(name))
            {
                Entries[name] = new CVarInfoEntry
                {
                    Name = name,
                    Type = cvarType,
                    Scope = scope,
                    NoArchive = noArchive,
                    DefaultValue = defaultVal
                };
            }
        }
    }

    private static bool TryParseType(string s, out CVarInfoType type)
    {
        switch (s.ToLowerInvariant())
        {
            case "int": type = CVarInfoType.Int; return true;
            case "float": type = CVarInfoType.Float; return true;
            case "bool": type = CVarInfoType.Bool; return true;
            case "string": type = CVarInfoType.String; return true;
            case "color": type = CVarInfoType.Color; return true;
            default: type = default; return false;
        }
    }
}
