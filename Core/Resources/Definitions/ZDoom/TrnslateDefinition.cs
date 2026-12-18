using System;
using System.Collections.Generic;
using System.Text;
using Helion.Resources.Archives.Entries;

namespace Helion.Resources.Definitions.ZDoom;

/// <summary>
/// Parses ZDoom/GZDoom TRNSLATE lumps defining named palette translations, e.g.:
///   PB_TRNSLATE_BloodGreen = "168:191=112:127", "16:47=123:127"
///   FreezeDeath = "0:255=%[0,0,0]:[0.5,0.8,0.95]"
/// </summary>
public sealed class TrnslateDefinition
{
    public Dictionary<string, List<string>> Translations { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Parse(Entry entry) => Parse(entry.ReadDataAsString());

    public void Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        string clean = StripComments(text);
        var lines = clean.Split('\n');
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0)
                continue;

            int eq = line.IndexOf('=');
            if (eq <= 0 || eq >= line.Length - 1)
                continue;

            string name = line[..eq].Trim().Trim('"');
            if (name.Length == 0)
                continue;

            string rhs = line[(eq + 1)..].Trim();
            var specs = ParseQuotedList(rhs);
            if (specs.Count > 0)
                Translations[name] = specs;
        }
    }

    private static List<string> ParseQuotedList(string rhs)
    {
        var specs = new List<string>();
        int i = 0;
        while (i < rhs.Length)
        {
            while (i < rhs.Length && (char.IsWhiteSpace(rhs[i]) || rhs[i] == ','))
                i++;
            if (i >= rhs.Length)
                break;

            if (rhs[i] == '"')
            {
                i++;
                int start = i;
                while (i < rhs.Length && rhs[i] != '"')
                    i++;
                string item = rhs[start..i].Trim();
                if (item.Length > 0)
                    specs.Add(item);
                if (i < rhs.Length && rhs[i] == '"')
                    i++;
            }
            else
            {
                int start = i;
                while (i < rhs.Length && rhs[i] != ',')
                    i++;
                string item = rhs[start..i].Trim();
                if (item.Length > 0)
                    specs.Add(item);
            }
        }
        return specs;
    }

    private static string StripComments(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inStr = false;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (inStr)
            {
                sb.Append(c);
                if (c == '"')
                    inStr = false;
                i++;
                continue;
            }

            if (c == '"')
            {
                inStr = true;
                sb.Append(c);
                i++;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i += 2;
                while (i < text.Length && text[i] != '\n')
                    i++;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/'))
                {
                    if (text[i] == '\n')
                        sb.Append('\n');
                    i++;
                }
                i += 2;
                continue;
            }

            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }
}
