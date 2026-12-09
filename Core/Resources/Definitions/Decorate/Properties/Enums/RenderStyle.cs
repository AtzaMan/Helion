namespace Helion.Resources.Definitions.Decorate.Properties.Enums;

public enum RenderStyle
{
    None = 0,
    Normal,
    Fuzzy,
    Translucent,
    Add,
    ColorAdd,
    // Use ColorAdd when FullBright, otherwise Translucent
    ColorAddFullBright,
    // Use ColorAdd after death, otherwise Normal (Currently set from +DEHEXPLOSION)
    ColorAddExplosion,
    // Solid StencilColor fill preserving sprite alpha (ZDoom STYLE_Stencil / STYLE_TranslucentStencil)
    Stencil,
    // Additive solid StencilColor fill preserving sprite alpha (ZDoom STYLE_AddStencil)
    AddStencil,
    // Grayscale alpha-map filled with StencilColor (ZDoom STYLE_Shaded)
    Shaded,
    // Additive grayscale alpha-map filled with StencilColor (ZDoom STYLE_AddShaded)
    AddShaded,
    // Subtractive blend: dst - src * alpha (ZDoom STYLE_Subtract)
    Subtract,
    Count
}
