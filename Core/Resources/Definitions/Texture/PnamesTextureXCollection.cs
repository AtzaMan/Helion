using Helion.Resources.Archives.Entries;
using Helion.Util.Extensions;
using NLog;
using System;
using System.Collections.Generic;

namespace Helion.Resources.Definitions.Texture;

/// <summary>
/// Holds references to pnames and texture1/2/3 definition entries.
/// </summary>
/// <remarks>
/// Designed as a wrapper around both types since we want to make sure when
/// we operate on a collection of pnames/textureX that we have both entries
/// and they are not corrupt in some way.
/// </remarks>
public class PnamesTextureXCollection
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// A list of all the pnames that were parsed correctly.
    /// </summary>
    public readonly List<Pnames> Pnames = new List<Pnames>();

    /// <summary>
    /// A list of all the texture1/2/3 that were parsed correctly.
    /// </summary>
    public readonly List<TextureX> TextureX = new List<TextureX>();

    /// <summary>
    /// Per-archive paired TextureX and Pnames definitions in archive load order.
    /// </summary>
    public readonly List<(TextureX TextureX, Pnames Pnames)> PairedTextures = new();

    /// <summary>
    /// True if it is safe to read the pnames/textureX since both entries
    /// have been parsed, false otherwise. Note that this being true does
    /// not imply the data is not malformed.
    /// </summary>
    public bool Valid => (Pnames.Count > 0 && TextureX.Count > 0) || PairedTextures.Count > 0;

    /// <summary>
    /// Reads the entry as a Pnames lump. Does nothing on failure.
    /// </summary>
    /// <param name="entry">The entry to read.</param>
    public Pnames? AddPnames(Entry entry)
    {
        Pnames? pnames = Texture.Pnames.From(entry.ReadData());
        if (pnames != null)
            Pnames.Add(pnames);
        else
            Log.Warn("Unable to parse Pnames from {0}", entry.Path);
        return pnames;
    }

    /// <summary>
    /// Reads the entry as a TextureX lump. Does nothing on failure.
    /// </summary>
    /// <param name="entry">The entry to read.</param>
    public TextureX? AddTextureX(Entry entry, Pnames? pairedPnames = null)
    {
        TextureX? textureX = Texture.TextureX.From(entry.ReadData());
        if (textureX != null)
        {
            TextureX.Add(textureX);
            if (pairedPnames != null)
                PairedTextures.Add((textureX, pairedPnames));
        }
        else
            Log.Warn("Unable to parse TextureX from {0}", entry.Path);
        return textureX;
    }

    public bool HasPatch(ReadOnlySpan<char> name)
    {
        foreach (var pnames in Pnames)
        {
            foreach (var patchName in pnames.Names)
            {
                if (name.EqualsIgnoreCase(patchName))
                    return true;
            }
        }

        return false;
    }
}
