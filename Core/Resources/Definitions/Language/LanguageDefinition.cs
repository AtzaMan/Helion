using Helion.Resources.IWad;
using Helion.Util.Extensions;
using Helion.Util.Parser;
using Helion.World.Entities.Players;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Helion.Resources.Definitions.Language;

public class LanguageDefinition
{
    private static readonly string[] NewLineSplit = ["\r\n", "\n", "\r"];

    public CultureInfo CultureInfo { get; set; } = CultureInfo.CurrentCulture;

    private readonly Dictionary<string, string> m_lookup = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> m_compatLookup = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> m_lookupBySpan;

    public LanguageDefinition()
    {
        m_lookupBySpan = m_lookup.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    // Used for compatibility when modifying language strings. E.g. BEX defines 'gotredskull'
    // But zdoom uses 'gotredskul' with a single l
    public void ParseCompatibility(string data)
    {
        SimpleParser parser = new();
        parser.Parse(data);

        while (!parser.IsDone())
            m_compatLookup.Add(parser.ConsumeString(), parser.ConsumeString());
    }

    public void Parse(string data, IWadInfo iwadInfo)
    {
        data = GetCurrentLanguageSection(data);
        if (string.IsNullOrWhiteSpace(data))
            return;

        SimpleParser parser = new();
        parser.Parse(data);
        StringBuilder sb = new();

        while (!parser.IsDone())
        {
            var key = parser.ConsumeString();
            if (key.StartsWithIgnoreCase("$ifgame"))
            {
                var type = GetGameType(GetGameName(key));
                if (!CompareIWadTypes(type, iwadInfo.IWadBaseType))
                {
                    parser.ConsumeLineSpan();
                    continue;
                }

                key = parser.ConsumeString();
            }

            parser.ConsumeString("=");

            sb.Clear();
            do
            {
                sb.Append(parser.ConsumeString().Replace("\\n", "\n"));
            } while (!parser.Peek(';'));

            parser.ConsumeString(";");

            m_lookup[key] = sb.ToString();
        }
    }

    private static bool CompareIWadTypes(IWadBaseType x, IWadBaseType y)
    {
        if (x == IWadBaseType.None || y == IWadBaseType.None)
            return false;

        if (x == IWadBaseType.Doom1)
            x = IWadBaseType.Doom2;
        if (y == IWadBaseType.Doom2)
            y = IWadBaseType.Doom2;

        return x == y;
    }

    private static ReadOnlySpan<char> GetGameName(string key)
    {
        const string IfGame = "$ifgame(";
        var start = key.IndexOf(IfGame, StringComparison.OrdinalIgnoreCase);
        var end = key.IndexOf(")", StringComparison.OrdinalIgnoreCase);

        if (start != -1 && end != -1)
            return key.AsSpan(start + IfGame.Length, end - start - IfGame.Length);

        return new ReadOnlySpan<char>();
    }

    private static IWadBaseType GetGameType(ReadOnlySpan<char> name)
    {
        Span<char> lower = stackalloc char[name.Length];
        name.ToLowerInvariant(lower);

        return lower switch
        {
            "doom" => IWadBaseType.Doom2,
            "heretic" => IWadBaseType.Heretic,
            "hexen" => IWadBaseType.Hexen,
            "chex" => IWadBaseType.ChexQuest,
            _ => IWadBaseType.None,
        };
    }

    public bool SetValue(string key, string value)
    {
        if (m_compatLookup.TryGetValue(key, out var compatValue))
            key = compatValue;

        if (!m_lookup.ContainsKey(key))
            return false;

        m_lookup[key] = value;
        return true;
    }

    public void Add(string key, string value)
    {
        m_lookup[key] = value;
    }

    private string GetCurrentLanguageSection(string data)
    {
        Regex anyHeader = new(@"^\s*\[([^\r\n\]]+)\]", RegexOptions.Multiline);
        MatchCollection matches = anyHeader.Matches(data);
        if (matches.Count == 0)
            return data;

        string twoLetter = CultureInfo.TwoLetterISOLanguageName;
        var matchedSections = new List<int>();
        var defaultSections = new List<int>();

        for (int i = 0; i < matches.Count; i++)
        {
            string[] tags = matches[i].Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool isMatch = false;
            bool isDefault = false;
            foreach (string tag in tags)
            {
                if (tag.Equals("default", StringComparison.OrdinalIgnoreCase))
                    isDefault = true;
                else if (tag.StartsWith(twoLetter, StringComparison.OrdinalIgnoreCase) && tag.Length <= 3)
                    isMatch = true;
            }

            if (isMatch)
                matchedSections.Add(i);
            else if (isDefault)
                defaultSections.Add(i);
        }

        // Include all default sections first, then all locale-matched sections so repeated
        // [enu default] blocks within a single LANGUAGE lump (like Project Brutality's language.enu)
        // are all parsed rather than dropping blocks after the first header.
        if (defaultSections.Count == 0 && matchedSections.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(data.Length);
        for (int i = 0; i < defaultSections.Count; i++)
        {
            int idx = defaultSections[i];
            int startIndex = matches[idx].Index + matches[idx].Length;
            int endIndex = idx + 1 < matches.Count ? matches[idx + 1].Index : data.Length;
            sb.Append(data, startIndex, endIndex - startIndex);
            sb.Append('\n');
        }
        for (int i = 0; i < matchedSections.Count; i++)
        {
            int idx = matchedSections[i];
            int startIndex = matches[idx].Index + matches[idx].Length;
            int endIndex = idx + 1 < matches.Count ? matches[idx + 1].Index : data.Length;
            sb.Append(data, startIndex, endIndex - startIndex);
            sb.Append('\n');
        }

        return sb.ToString();
    }

    public static string[] SplitMessageByNewLines(string text) => text.Split(NewLineSplit, StringSplitOptions.None);

    public bool TryGetMessages(string message, [NotNullWhen(true)] out string[]? messages)
    {
        if (message.Length == 0 || message[0] != '$')
        {
            messages = null;
            return false;
        }

        if (!m_lookupBySpan.TryGetValue(message.AsSpan(1), out var translatedMessage))
        {
            messages = null;
            return false;
        }

        messages = SplitMessageByNewLines(translatedMessage);
        return true;
    }

    public string[] GetMessages(string message)
    {
        if (message.Length > 0 && message[0] == '$')
            return SplitMessageByNewLines(LookupMessage(message.AsSpan(1)));

        return SplitMessageByNewLines(message);
    }

    public string GetMessage(string message)
    {
        if (message.Length > 0 && message[0] == '$')
            return LookupMessage(message.AsSpan(1));

        return message;
    }

    public string GetMessage(Player? player, Player? other, string message)
    {
        if (message.Length > 0 && message[0] == '$')
        {
            message = LookupMessage(message.AsSpan(1));
            if (player == null)
                return message;
            return AddMessageParams(player, other, message);
        }

        return message;
    }

    public bool GetKeyByValue(string text, [NotNullWhen(true)] out string? key)
    {
        const int Length = 32;
        key = null;
        var trimmedText = text.Length > Length ? text.AsSpan(0, Length) : text.AsSpan();

        foreach (var data in m_lookup)
        {
            if (data.Value.Length < trimmedText.Length)
                continue;

            if (data.Value.StartsWith(trimmedText, StringComparison.OrdinalIgnoreCase))
            {
                key = data.Key;
                return true;
            }
        }

        return false;
    }

    private static string AddMessageParams(Player player, Player? other, string message)
    {
        message = message.Replace("%o", player.Info.Name, StringComparison.OrdinalIgnoreCase);
        message = message.Replace("%g", player.Info.GetGenderSubject(), StringComparison.OrdinalIgnoreCase);
        message = message.Replace("%h", player.Info.GetGenderObject(), StringComparison.OrdinalIgnoreCase);
        if (other != null)
            message = message.Replace("%k", player.Info.Name, StringComparison.OrdinalIgnoreCase);
        return message;
    }

    private string LookupMessage(ReadOnlySpan<char> message)
    {
        if (m_lookupBySpan.TryGetValue(message, out var translatedMessage))
            return translatedMessage;

        return string.Empty;
    }
}
