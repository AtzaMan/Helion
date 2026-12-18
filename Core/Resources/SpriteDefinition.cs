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

    public SpriteDefinition(IList<Entry> entries, IImageRetriever imageRetriever, ArchiveCollection archiveCollection)
        : this(ExtractNames(entries), imageRetriever, archiveCollection, new Dictionary<string, Texture>(System.StringComparer.OrdinalIgnoreCase))
    {
    }

    public SpriteDefinition(IList<string> spriteNames, IImageRetriever imageRetriever, ArchiveCollection archiveCollection,
        Dictionary<string, Texture> spriteTextureLookup)
    {
        int frame;
        int rotation;

        for (int i = 0; i < spriteNames.Count; i++)
        {
            var name = spriteNames[i];
            if (name.Length < 6)
                continue;

            frame = char.ToUpper(name[4], CultureInfo.InvariantCulture) - 'A';
            rotation = name[5] - '0';

            CreateRotations(name, imageRetriever, archiveCollection, spriteTextureLookup, frame, rotation, false);

            if (name.Length > 7)
            {
                frame = char.ToUpper(name[6], CultureInfo.InvariantCulture) - 'A';
                rotation = name[7] - '0';
                CreateRotations(name, imageRetriever, archiveCollection, spriteTextureLookup, frame, rotation, true);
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

    public SpriteRotation? GetSpriteRotation(int frame, uint rotation) =>
        (uint)frame < MaxFrames && rotation < MaxRotations ? Rotations[frame, rotation] : null;

    private void CreateRotations(string spriteName, IImageRetriever imageRetriever, ArchiveCollection archiveCollection,
        Dictionary<string, Texture> spriteTextureLookup, int frame, int rotation, bool mirror)
    {
        if (frame < 0 || frame >= MaxFrames)
            return;

        if (!spriteTextureLookup.TryGetValue(spriteName, out var texture))
        {
            texture = new(spriteName, ResourceNamespace.Sprites, ++StaticId);
            texture.Image = imageRetriever.GetOnly(spriteName, ResourceNamespace.Sprites);
            spriteTextureLookup[spriteName] = texture;
        }

        if (texture.Image != null &&
            archiveCollection.Definitions.RetroBrightmapsDefinition != null &&
            archiveCollection.Definitions.RetroBrightmapsDefinition.TryGetTextureFullBright(ResourceNamespace.Sprites, spriteName, out var brightMapLookup))
        {
            archiveCollection.CreateBrightmap(texture.Image, spriteName, ResourceNamespace.Sprites, brightMapLookup);
        }

        var brightmap = archiveCollection.GetBrightmapFor(texture.Name, ResourceNamespace.Sprites);
        texture.BrightmapImage ??= brightmap?.GetImage(imageRetriever);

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
