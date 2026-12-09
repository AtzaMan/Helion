using Helion.Render.OpenGL.Shader;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Entities;

sealed class EntityDirectBlendProgram : EntityProgram
{
    public EntityDirectBlendProgram() : base("Direct Blend")
    {

    }

    public override RenderProgram Recreate()
    {
        Dispose();
        return new EntityDirectBlendProgram();
    }
}
