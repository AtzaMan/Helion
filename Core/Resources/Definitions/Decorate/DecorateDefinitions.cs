using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Helion.Graphics.Palettes;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Definitions.Decorate.Parser;

namespace Helion.Resources.Definitions.Decorate;

public class DecorateDefinitions
{
    public readonly HashSet<PaletteColor> BloodColors = [];
    public readonly Dictionary<string, double> GlobalConstants = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, ActorDefinition> m_definitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> m_parsedPaths = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, ActorDefinition>.AlternateLookup<ReadOnlySpan<char>> m_definitionsBySpan;
    private readonly Dictionary<int, ActorDefinition> m_definitionsByEditorNumber = new Dictionary<int, ActorDefinition>();
    private readonly ArchiveCollection m_archiveCollection;

    public ActorDefinition? this[ReadOnlySpan<char> name] => m_definitionsBySpan.TryGetValue(name, out ActorDefinition? def) ? def : null;
    public ActorDefinition? this[string name] => m_definitions.TryGetValue(name, out ActorDefinition? def) ? def : null;
    public ActorDefinition? this[int editorNum] => m_definitionsByEditorNumber.TryGetValue(editorNum, out ActorDefinition? def) ? def : null;

    public List<ActorDefinition> GetActorDefinitions() => m_definitions.Values.ToList();

    public DecorateDefinitions(ArchiveCollection archiveCollection)
    {
        m_archiveCollection = archiveCollection;
        m_definitionsBySpan = m_definitions.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public void AddDecorateDefinitions(Entry entry)
    {
        string normalizedPath = NormalizeIncludePath(entry.Path.FullPath);
        if (!m_parsedPaths.Add(normalizedPath))
            return;

        bool isFromAssets = entry.Parent?.ArchiveType == ArchiveType.Assets;
        var parser = new DecorateParser(entry.Path.FullPath, MakeIncludeLocator(entry.Path.FullPath), GlobalConstants);
        if (parser.Parse(entry))
        {
            foreach (var kv in parser.Variables)
                GlobalConstants[kv.Key] = kv.Value;

            foreach (var def in parser.ActorDefinitions)
            {
                def.IsFromAssets = isFromAssets;
                AddDefinition(def);
            }
        }

        foreach (var color in parser.BloodColors)
            BloodColors.Add(color);
    }

    private Func<string, string?> MakeIncludeLocator(string currentPath)
    {
        return path =>
        {
            Entry? entry = m_archiveCollection.Entries.FindByPath(path);
            if (entry == null && !string.IsNullOrEmpty(currentPath))
            {
                string normCur = NormalizeIncludePath(currentPath);
                int lastSlash = normCur.LastIndexOf('/');
                if (lastSlash >= 0)
                {
                    string relative = normCur[..(lastSlash + 1)] + NormalizeIncludePath(path);
                    entry = m_archiveCollection.Entries.FindByPath(relative);
                }
            }

            if (entry != null)
            {
                m_parsedPaths.Add(NormalizeIncludePath(entry.Path.FullPath));
                return Encoding.UTF8.GetString(entry.ReadData());
            }

            return null;
        };
    }

    private static string NormalizeIncludePath(string path) => path.Replace('\\', '/').TrimStart('/');

    private void AddDefinition(ActorDefinition definition)
    {
        if (m_definitions.TryGetValue(definition.Name, out var existing) &&
            existing.EditorNumber != null &&
            existing.EditorNumber != definition.EditorNumber &&
            m_definitionsByEditorNumber.TryGetValue(existing.EditorNumber.Value, out var mapped) &&
            ReferenceEquals(mapped, existing))
        {
            m_definitionsByEditorNumber.Remove(existing.EditorNumber.Value);
        }

        m_definitions[definition.Name] = definition;

        if (definition.EditorNumber != null)
            m_definitionsByEditorNumber[definition.EditorNumber.Value] = definition;
    }
}
