using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Helion.Strings;
using Helion.Util.Extensions;
using Helion.Util.Parser;
using Helion.Util.RandomGenerators;

namespace Helion.Resources.Definitions.SoundInfo;

public class SoundInfoDefinition
{
    private readonly Dictionary<string, SoundInfo> m_lookup = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> m_randomLookup = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> m_playerCompatLookup = new(StringComparer.OrdinalIgnoreCase);


    private readonly Dictionary<string, SoundInfo>.AlternateLookup<ReadOnlySpan<char>> m_lookupBySpan;
    private readonly Dictionary<string, List<string>>.AlternateLookup<ReadOnlySpan<char>> m_randomLookupBySpan;
    private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> m_playerCompatLookupBySpan;

    private readonly Dictionary<int, AmbientSoundInfo> m_ambientSoundLookup = [];

    private int m_pitchShiftRange;

    public SoundInfoDefinition()
    {
        m_lookupBySpan = m_lookup.GetAlternateLookup<ReadOnlySpan<char>>();
        m_randomLookupBySpan = m_randomLookup.GetAlternateLookup<ReadOnlySpan<char>>();
        m_playerCompatLookupBySpan = m_playerCompatLookup.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public static void GetPlayerSound(ReadOnlySpan<char> gender, ReadOnlySpan<char> sound, SpanString setBuffer)
    {
        if (sound.Length > 0 && sound[0] == '*')
        {
            setBuffer.Append("player/");
            setBuffer.Append(gender);
            setBuffer.Append('/');
            setBuffer.Append(sound);
            return;
        }

        setBuffer.Append(sound);
    }

    public int Count => m_lookup.Count;

    public void GetSounds(List<SoundInfo> list)
    {
        foreach (var item in m_lookup)
            list.Add(item.Value);
    }

    public void Add(string name, SoundInfo soundInfo) =>
        m_lookup[name] = soundInfo;

    public SoundInfo? Lookup(ReadOnlySpan<char> name, IRandom random)
    {
        if (!LookupInternal(name, out var sndInfo))
            return null;

        if (sndInfo.Random &&
            (m_randomLookupBySpan.TryGetValue(name, out var sounds) ||
             m_randomLookup.TryGetValue(sndInfo.Name, out sounds)) &&
            sounds.Count > 0)
        {
            name = sounds[random.NextByte() % sounds.Count];
            if (LookupInternal(name, out sndInfo))
                return sndInfo;
        }

        return sndInfo;
    }

    private bool LookupInternal(ReadOnlySpan<char> name, [NotNullWhen(true)] out SoundInfo? sndInfo)
    {
        if (name.StartsWith("player/", StringComparison.OrdinalIgnoreCase) &&
            m_playerCompatLookupBySpan.TryGetValue(name, out string? playerCompat) && playerCompat != null)
            name = playerCompat;

        return m_lookupBySpan.TryGetValue(name, out sndInfo);
    }

    public bool GetSound(string name, out SoundInfo? soundInfo) => m_lookup.TryGetValue(name, out soundInfo);

    /// <summary>
    /// Returns true if <paramref name="playingName"/> matches <paramref name="requestedName"/> directly,
    /// via a $alias, or as a member of a $random sound group.
    /// </summary>
    public bool MatchesSound(string requestedName, string playingName)
    {
        if (ReferenceEquals(playingName, requestedName) || playingName.Equals(requestedName, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!m_lookup.TryGetValue(requestedName, out var target))
            return false;

        if (playingName.Equals(target.Name, StringComparison.OrdinalIgnoreCase))
            return true;

        if (target.Random &&
            (m_randomLookup.TryGetValue(requestedName, out var sounds) ||
             m_randomLookup.TryGetValue(target.Name, out sounds)))
        {
            for (int i = 0; i < sounds.Count; i++)
            {
                if (playingName.Equals(sounds[i], StringComparison.OrdinalIgnoreCase))
                    return true;
                if (m_lookup.TryGetValue(sounds[i], out var sub) &&
                    playingName.Equals(sub.Name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    public void Parse(string data)
    {
        SimpleParser parser = new();
        parser.Parse(data);

        while (!parser.IsDone())
        {
            if (parser.Peek('$'))
                ParseCommand(parser);
            else
                ParseSound(parser);
        }
    }

    private void ParseSound(SimpleParser parser)
    {
        var key = parser.ConsumeString();
        if (parser.Peek('='))
            parser.Consume('=');
        var entryName = parser.ConsumeString();
        AddSound(key, entryName);
    }

    private void ParseCommand(SimpleParser parser)
    {
        var type = parser.ConsumeStringSpan();
        if (type.EqualsIgnoreCase("$playercompat"))
            ParsePlayerCompat(parser);
        else if (type.EqualsIgnoreCase("$playersound"))
            ParsePlayerSound(parser);
        else if (type.EqualsIgnoreCase("$playersounddup"))
            ParsePlayerSoundDup(parser);
        else if (type.EqualsIgnoreCase("$pitchshift"))
            ParsePitchShift(parser);
        else if (type.EqualsIgnoreCase("$pitchshiftrange"))
            m_pitchShiftRange = parser.ConsumeInteger();
        else if (type.EqualsIgnoreCase("$pitchset"))
            ParsePitchSet(parser);
        else if (type.EqualsIgnoreCase("$alias"))
            ParseAlias(parser);
        else if (type.EqualsIgnoreCase("$limit"))
            ParseLimit(parser);
        else if (type.EqualsIgnoreCase("$random"))
            ParseRandom(parser);
        else if (type.EqualsIgnoreCase("$rolloff"))
            ParseRolloff(parser);
        else if (type.EqualsIgnoreCase("$playeralias"))
            ParsePlayerAlias(parser);
        else if (type.EqualsIgnoreCase("$ambient"))
            ParseAmbient(parser);
        else if (type.EqualsIgnoreCase("$archivepath"))
            ParseArchivePath(parser);
        else if (type.EqualsIgnoreCase("$attenuation"))
            ParseAttenuation(parser);
        else if (type.EqualsIgnoreCase("$edfoverride"))
            ParseIgnore(parser);
        else if (type.EqualsIgnoreCase("$ifdoom"))
            ParseIgnore(parser);
        else if (type.EqualsIgnoreCase("$ifheretic"))
            ParseIgnore(parser);
        else if (type.EqualsIgnoreCase("$ifhexen"))
            ParseIgnore(parser);
        else if (type.EqualsIgnoreCase("$ifstrife"))
            ParseIgnore(parser);
        else if (type.EqualsIgnoreCase("$map"))
            ParseIgnore(parser, 2);
        else if (type.EqualsIgnoreCase("$mididevice"))
            ParseIgnore(parser, 2);
        else if (type.EqualsIgnoreCase("$musicalias"))
            ParseIgnore(parser, 2);
        else if (type.EqualsIgnoreCase("$musicvolume"))
            ParseIgnore(parser, 2);
        else if (type.EqualsIgnoreCase("$registered"))
            ParseIgnore(parser, 0);
        else if (type.EqualsIgnoreCase("$singular"))
            ParseIgnore(parser, 1);
        else if (type.EqualsIgnoreCase("$volume"))
            ParseVolume(parser);
        else
           ThrowParserException(parser, "Bad command. {type}");
    }

    private static void ThrowParserException(SimpleParser parser, string text)
    {
        throw new ParserException(parser.GetCurrentLine(), 0, 0, $"SoundInfo: {text}");
    }

    private static void ParseIgnore(SimpleParser parser, int argCount = 0)
    {
        for (int i = 0; i < argCount; i++)
            parser.ConsumeString();
    }

    private static void ParseAttenuation(SimpleParser parser)
    {
        if (!parser.PeekDouble(out _))
            parser.ConsumeStringSpan();
        parser.ConsumeDouble();
    }

    private static void ParseArchivePath(SimpleParser parser)
    {
        parser.ConsumeStringSpan();
    }

    private void ParseAmbient(SimpleParser parser)
    {
        float? minSecs = null;
        float? maxSecs = null;
        var attenuation = 1f;
        var index = parser.ConsumeInteger();
        var logicalSound = parser.ConsumeString();
        var type = ParseAmbientType(parser);

        if (parser.PeekDouble(out var peekAttenuation) && type == AmbientSoundType.Point)
        {
            parser.ConsumeStringSpan();
            attenuation = (float)peekAttenuation;
        }

        var mode = ParseAmbientMode(parser, ref minSecs, ref maxSecs);
        var volume = (float)parser.ConsumeDouble();
        m_ambientSoundLookup[index] = new(index, logicalSound, type, mode, volume, attenuation, minSecs, maxSecs);
    }

    private static AmbientSoundMode ParseAmbientMode(SimpleParser parser, ref float? minSecs, ref float? maxSecs)
    {
        var mode = parser.ConsumeStringSpan();
        if (mode.EqualsIgnoreCase("continuous"))
        {
            return AmbientSoundMode.Continuous;
        }
        else if (mode.EqualsIgnoreCase("random"))
        {
            minSecs = (float)parser.ConsumeDouble();
            maxSecs = (float)parser.ConsumeDouble();
            return AmbientSoundMode.Random;
        }
        else if (mode.EqualsIgnoreCase("periodic"))
        {
            minSecs = (float)parser.ConsumeDouble();
            return AmbientSoundMode.Periodic;
        }

        ThrowParserException(parser, $"Invalid abmient mode {mode}");
        return AmbientSoundMode.Continuous;
    }

    private static AmbientSoundType ParseAmbientType(SimpleParser parser)
    {
        var type = parser.ConsumeStringSpan();
        if (type.EqualsIgnoreCase("point"))
            return AmbientSoundType.Point;
        else if (type.EqualsIgnoreCase("surround"))
            return AmbientSoundType.Surround;
        else if (type.EqualsIgnoreCase("world"))
            return AmbientSoundType.World;
        
        ThrowParserException(parser, $"Invalid abmient type {type}");
        return AmbientSoundType.World;
    }

    public bool TryGetAmbientSound(int index, [NotNullWhen(true)] out AmbientSoundInfo? info) =>
        m_ambientSoundLookup.TryGetValue(index, out info);

    private void ApplyToSoundAndRandomChildren(string key, Action<SoundInfo> apply, int depth = 0)
    {
        if (depth > 8 || !m_lookup.TryGetValue(key, out SoundInfo? soundInfo))
            return;

        apply(soundInfo);

        if (soundInfo.Random &&
            (m_randomLookup.TryGetValue(key, out var children) ||
             m_randomLookup.TryGetValue(soundInfo.Name, out children)))
        {
            for (int i = 0; i < children.Count; i++)
                ApplyToSoundAndRandomChildren(children[i], apply, depth + 1);
        }
    }

    private void ParsePitchSet(SimpleParser parser)
    {
        int line = parser.GetCurrentLine();
        string key = parser.ConsumeString();
        double pitchMin = parser.ConsumeDouble();
        double pitchMax = 0;
        if (!parser.IsDone() && parser.GetCurrentLine() == line && parser.PeekDouble(out _))
            pitchMax = parser.ConsumeDouble();

        float minF = (float)pitchMin;
        float maxF = (float)pitchMax;
        if (maxF > 0f && maxF < minF)
            (minF, maxF) = (maxF, minF);

        ApplyToSoundAndRandomChildren(key, soundInfo =>
        {
            soundInfo.PitchSet = minF;
            soundInfo.PitchSetMax = maxF;
        });
    }

    private void ParseVolume(SimpleParser parser)
    {
        string key = parser.ConsumeString();
        float volume = Math.Clamp((float)parser.ConsumeDouble(), 0f, 1f);
        ApplyToSoundAndRandomChildren(key, soundInfo => soundInfo.Volume = volume);
    }

    private void ParsePlayerAlias(SimpleParser parser)
    {
        var playerClass = parser.ConsumeStringSpan();
        var gender = parser.ConsumeStringSpan();
        var logicalName = parser.ConsumeStringSpan();
        var otherLogicalSound = parser.ConsumeString();

        string key = $"{playerClass}/{gender}/{logicalName}";
        if (m_playerCompatLookup.TryGetValue(key, out string? playerCompat))
            key = playerCompat;

        if (m_lookup.TryGetValue(otherLogicalSound, out SoundInfo? soundInfo))
            m_lookup[key] = soundInfo;
    }

    private void ParseRolloff(SimpleParser parser)
    {
        // ZDoom $rolloff forms:
        //   $rolloff [soundname] [linear|log|custom] <mindist> <maxdist_or_factor>
        int line = parser.GetCurrentLine();
        string? soundName = null;
        bool isLinear = true;
        if (!parser.IsDone() && parser.GetCurrentLine() == line && !parser.PeekDouble(out _))
        {
            var first = parser.ConsumeString();
            if (first.EqualsIgnoreCase("linear"))
            {
                isLinear = true;
            }
            else if (first.EqualsIgnoreCase("log") || first.EqualsIgnoreCase("custom"))
            {
                isLinear = false;
            }
            else
            {
                soundName = first;
                if (!parser.IsDone() && parser.GetCurrentLine() == line && !parser.PeekDouble(out _))
                {
                    var maybeType = parser.PeekString();
                    if (maybeType.EqualsIgnoreCase("linear"))
                    {
                        parser.ConsumeStringSpan();
                        isLinear = true;
                    }
                    else if (maybeType.EqualsIgnoreCase("log") || maybeType.EqualsIgnoreCase("custom"))
                    {
                        parser.ConsumeStringSpan();
                        isLinear = false;
                    }
                }
            }
        }

        double minDist = 0;
        double maxDist = 0;
        if (!parser.IsDone() && parser.GetCurrentLine() == line && parser.PeekDouble(out _))
            minDist = parser.ConsumeDouble();
        if (!parser.IsDone() && parser.GetCurrentLine() == line && parser.PeekDouble(out _))
            maxDist = parser.ConsumeDouble();

        if (!string.IsNullOrEmpty(soundName) && isLinear && (minDist > 0 || maxDist > 0))
        {
            float minF = (float)Math.Max(0, minDist);
            float maxF = (float)Math.Max(0, maxDist);
            if (minF > maxF && maxF > 0)
                (minF, maxF) = (maxF, minF);
            else if (maxF <= 0)
                maxF = minF;

            ApplyToSoundAndRandomChildren(soundName, soundInfo =>
            {
                soundInfo.RolloffMinDistance = minF;
                soundInfo.RolloffMaxDistance = maxF;
            });
        }
    }

    private void ParsePitchShift(SimpleParser parser)
    {
        var key = parser.ConsumeString();
        var pitch = parser.ConsumeInteger();

        ApplyToSoundAndRandomChildren(key, soundInfo => soundInfo.PitchShift = pitch);
    }

    private void ParseLimit(SimpleParser parser)
    {
        int line = parser.GetCurrentLine();
        var key = parser.ConsumeString();
        var limit = parser.ConsumeInteger();
        // ZDoom allows an optional third <distance> argument on the same line: $limit <sound> <max> [distance]
        if (!parser.IsDone() && parser.GetCurrentLine() == line && parser.PeekDouble(out _))
            parser.ConsumeDouble();

        ApplyToSoundAndRandomChildren(key, soundInfo => soundInfo.Limit = limit);
    }

    private void ParseAlias(SimpleParser parser)
    {
        var alias = parser.ConsumeString();
        var key = parser.ConsumeString();

        if (m_lookup.TryGetValue(key, out SoundInfo? soundInfo))
            m_lookup[alias] = soundInfo;
    }

    private void ParsePlayerCompat(SimpleParser parser)
    {
        var player = parser.ConsumeStringSpan();
        var gender = parser.ConsumeStringSpan();
        var name = parser.ConsumeStringSpan();
        var compat = parser.ConsumeString();

        m_playerCompatLookup[compat] = $"{player}/{gender}/{name}";
    }

    private void ParsePlayerSoundDup(SimpleParser parser)
    {
        var player = parser.ConsumeStringSpan();
        var gender = parser.ConsumeStringSpan();
        var name = parser.ConsumeStringSpan();
        var entryName = parser.ConsumeStringSpan();
        var key = $"{player}/{gender}/{entryName}";

        if (m_lookup.TryGetValue(key, out SoundInfo? soundInfo))
        {
            key = $"{player}/{gender}/{name}";
            AddSound(key, soundInfo.EntryName, true);
        }
    }

    private void ParsePlayerSound(SimpleParser parser)
    {
        var key = $"{parser.ConsumeStringSpan()}/{parser.ConsumeStringSpan()}/{parser.ConsumeStringSpan()}";
        AddSound(key, parser.ConsumeString(), true);
    }

    private void ParseRandom(SimpleParser parser)
    {
        List<string> sounds = [];
        var key = parser.ConsumeString();
        parser.Consume('{');

        while (!parser.Peek('}'))
            sounds.Add(parser.ConsumeString());
        parser.Consume('}');

        m_lookup[key] = new SoundInfo(key, string.Empty, 0, random: true);        
        m_randomLookup[key] = sounds;
    }

    private void AddSound(string key, string entryName, bool playerEntry = false)
    {
        if (playerEntry && m_playerCompatLookup.TryGetValue(key, out string? playerCompat))
            key = playerCompat;

        m_lookup[key] = new SoundInfo(key, entryName, m_pitchShiftRange, playerEntry);
    }
}
