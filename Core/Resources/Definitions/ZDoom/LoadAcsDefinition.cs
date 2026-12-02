using System;
using System.Collections.Generic;
using Helion.Resources.Archives.Entries;
using Helion.Util.Parser;

namespace Helion.Resources.Definitions.ZDoom;

/// <summary>
/// Parses UZDoom LOADACS lumps listing global compiled ACS libraries (loaded from acs/&lt;name&gt;.o).
/// </summary>
public sealed class LoadAcsDefinition
{
    public List<string> Modules { get; } = [];
    private readonly HashSet<string> m_seen = new(StringComparer.OrdinalIgnoreCase);

    public void Parse(Entry entry) => Parse(entry.ReadDataAsString());

    public void Parse(string text)
    {
        var parser = new SimpleParser();
        parser.Parse(text);

        while (!parser.IsDone())
        {
            string name = parser.ConsumeString().Trim();
            if (string.IsNullOrEmpty(name))
                continue;
            if (m_seen.Add(name))
                Modules.Add(name);
        }
    }
}
