using Helion.Graphics;

namespace Helion.Resources;

public class Texture
{
    public Texture(string name, ResourceNamespace resourceNamespace, int index)
    {
        Name = name;
        Namespace = resourceNamespace;
        Index = index;
    }

    public void SetGLTexture(object glTexture, bool repeatY)
    {
        if (repeatY)
            RenderStore = glTexture;
        else
            RenderStoreClamp = glTexture;
    }

    public void SetBrightmapGLTexture(object glTexture, bool repeatY)
    {
        if (repeatY)
            BrightmapRenderStore = glTexture;
        else
            BrightmapRenderStoreClamp = glTexture;
    }

    public void ClearGLTexture()
    {
        RenderStore = null;
        RenderStoreClamp = null;
        BrightmapRenderStore = null;
        BrightmapRenderStoreClamp = null;
    }

    /// <summary>
    /// Name of the texture.
    /// </summary>
    public string Name;

    /// <summary>
    /// Resource namespace of the texture.
    /// </summary>
    public ResourceNamespace Namespace;

    /// <summary>
    /// Cached image of the texture.
    /// </summary>
    public Image? Image;

    /// <summary>
    /// True once sprite image resolution has been attempted, avoiding repeated lookups for missing entries.
    /// </summary>
    public bool ImageLoaded;

    /// <summary>
    /// True once brightmap resolution has been attempted for this texture.
    /// </summary>
    public bool BrightmapLoaded;

    /// <summary>
    /// Index of the texture.
    /// </summary>
    public int Index;

    /// <summary>
    /// Cached rendering object of the texture.
    /// </summary>
    public object? RenderStore;
    public object? RenderStoreClamp;

    /// <summary>
    /// Cached image of the brightmap texture.
    /// </summary>
    public Image? BrightmapImage;
    /// <summary>
    /// Cached rendering object of the brightmap texture.
    /// </summary>
    public object? BrightmapRenderStore;
    public object? BrightmapRenderStoreClamp;

    public override string ToString()
    {
        return $"{Name} {Image?.Dimension}";
    }
}
