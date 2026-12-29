using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.Images;
using System.Collections.Generic;
using System.Globalization;

namespace Helion.Resources;

public class SpriteDefinition
{
    public const int MaxFrames = 29;
    public const int MaxRotations = 8;
    public const int MaxRotationIndex = MaxRotations - 1;
    public SpriteRotation?[,] Rotations = new SpriteRotation[MaxFrames, MaxRotations];
    public bool HasRotations;
    public bool Cached;

    private static int StaticId;
    private readonly IImageRetriever m_imageRetriever;
    private readonly ArchiveCollection m_archiveCollection;

    public SpriteDefinition(IList<Entry> entries, IImageRetriever imageRetriever, ArchiveCollection archiveCollection)
        : this(ExtractNames(entries), imageRetriever, archiveCollection, new Dictionary<string, Texture>(System.StringComparer.OrdinalIgnoreCase), eagerLoadImages: true)
    {
    }

    public SpriteDefinition(IList<string> spriteNames, IImageRetriever imageRetriever, ArchiveCollection archiveCollection,
        Dictionary<string, Texture> spriteTextureLookup, bool eagerLoadImages = true)
    {
        m_imageRetriever = imageRetriever;
        m_archiveCollection = archiveCollection;

        int frame;
        int rotation;

        for (int i = 0; i < spriteNames.Count; i++)
        {
            var name = spriteNames[i];
            if (name.Length < 6)
                continue;

            frame = char.ToUpper(name[4], CultureInfo.InvariantCulture) - 'A';
            rotation = name[5] - '0';

            CreateRotations(name, spriteTextureLookup, frame, rotation, false, eagerLoadImages);

            if (name.Length > 7)
            {
                frame = char.ToUpper(name[6], CultureInfo.InvariantCulture) - 'A';
                rotation = name[7] - '0';
                CreateRotations(name, spriteTextureLookup, frame, rotation, true, eagerLoadImages);
            }
        }
    }

    private static List<string> ExtractNames(IList<Entry> entries)
    {
        var names = new List<string>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
            names.Add(entries[i].Path.Name);
        return names;
    }

    public SpriteRotation? GetSpriteRotation(int frame, uint rotation)
    {
        var sr = GetSpriteRotationRaw(frame, rotation);
        if (sr != null)
            EnsureRotationLoaded(sr);
        return sr;
    }

    internal SpriteRotation? GetSpriteRotationRaw(int frame, uint rotation) =>
        (uint)frame < MaxFrames && rotation < MaxRotations ? Rotations[frame, rotation] : null;

    public void EnsureRotationDiffuseLoaded(SpriteRotation spriteRotation)
    {
        var texture = spriteRotation.Texture;
        if (!texture.ImageLoaded)
        {
            texture.ImageLoaded = true;
            texture.Image ??= m_imageRetriever.GetOnly(texture.Name, ResourceNamespace.Sprites);
        }

        if (spriteRotation.TextureDimension.Width == 0 && texture.Image != null)
            spriteRotation.TextureDimension = texture.Image.Dimension;
    }

    public void EnsureRotationLoaded(SpriteRotation spriteRotation)
    {
        var texture = spriteRotation.Texture;
        if (!texture.ImageLoaded || !texture.BrightmapLoaded)
            LoadTextureImage(texture);

        if (spriteRotation.TextureDimension.Width == 0 && texture.Image != null)
            spriteRotation.TextureDimension = texture.Image.Dimension;
    }

    private void LoadTextureImage(Texture texture)
    {
        if (!texture.ImageLoaded)
        {
            texture.ImageLoaded = true;
            texture.Image ??= m_imageRetriever.GetOnly(texture.Name, ResourceNamespace.Sprites);
        }

        if (texture.BrightmapLoaded)
            return;
        texture.BrightmapLoaded = true;

        if (texture.Image != null &&
            m_archiveCollection.Definitions.RetroBrightmapsDefinition != null &&
            m_archiveCollection.Definitions.RetroBrightmapsDefinition.TryGetTextureFullBright(ResourceNamespace.Sprites, texture.Name, out var brightMapLookup))
        {
            m_archiveCollection.CreateBrightmap(texture.Image, texture.Name, ResourceNamespace.Sprites, brightMapLookup);
        }

        var brightmap = m_archiveCollection.GetBrightmapFor(texture.Name, ResourceNamespace.Sprites);
        texture.BrightmapImage ??= brightmap?.GetImage(m_imageRetriever);
    }

    private void CreateRotations(string spriteName, Dictionary<string, Texture> spriteTextureLookup,
        int frame, int rotation, bool mirror, bool eagerLoadImages)
    {
        if (frame < 0 || frame >= MaxFrames)
            return;

        if (!spriteTextureLookup.TryGetValue(spriteName, out var texture))
        {
            texture = new(spriteName, ResourceNamespace.Sprites, ++StaticId);
            spriteTextureLookup[spriteName] = texture;
        }

        if (eagerLoadImages)
            LoadTextureImage(texture);

        var brightmap = m_archiveCollection.GetBrightmapFor(texture.Name, ResourceNamespace.Sprites);
        bool brightmapNoFullbright = brightmap?.DisableFullbright ?? false;

        // Does not have any rotations, just fill all 8 with the same texture for easier lookups
        if (rotation == 0)
        {
            SpriteRotation sr = new(texture, mirror, brightmapNoFullbright);
            for (int i = 0; i < 8; i++)
                Rotations[frame, i] = sr;
        }
        else
        {
            HasRotations = true;
            rotation--;
            if (rotation < 0 || rotation >= MaxRotations)
                return;

            Rotations[frame, rotation] = new SpriteRotation(texture, mirror, brightmapNoFullbright);
        }
    }
}
