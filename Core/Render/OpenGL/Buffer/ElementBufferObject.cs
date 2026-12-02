using System;
using Helion.Util.Assertion;
using OpenTK.Graphics.OpenGL;

namespace Helion.Render.OpenGL.Buffer;

/// <summary>
/// OpenGL Element Array Buffer (Index Buffer Object) holding 32-bit unsigned triangle indices for indexed & instanced drawing.
/// </summary>
public sealed class ElementBufferObject : BufferObject<uint>
{
    protected override BufferTarget Target => BufferTarget.ElementArrayBuffer;
    protected override string LabelPrefix => "IBO";

    private int m_uploadedSize;

    public ElementBufferObject(string label, int capacity = DefaultCapacity) : base(label, capacity)
    {
    }

    protected override void PerformUpload()
    {
        m_uploadedSize = BytesPerElement * Data.Length;
        GL.BufferData(Target, m_uploadedSize, Data.Data, BufferUsageHint.StaticDraw);
    }

    protected override void PerformUploadCapacity()
    {
        m_uploadedSize = BytesPerElement * Data.Capacity;
        GL.BufferData(Target, m_uploadedSize, Data.Data, BufferUsageHint.StaticDraw);
    }

    protected override unsafe bool BufferSubData(int start, int length)
    {
        if (!Uploaded)
            return false;

        int byteOffset = BytesPerElement * start;
        int byteSize = BytesPerElement * length;
        if (m_uploadedSize < byteOffset + byteSize)
            return false;

        fixed (uint* ptr = &Data.Data[0])
            GL.BufferSubData(Target, (IntPtr)byteOffset, byteSize, (IntPtr)ptr + byteOffset);
        return true;
    }

    public void DrawElements(PrimitiveType type = PrimitiveType.Triangles)
    {
        if (Count == 0)
            return;
        Assert.Precondition(Uploaded, "Forgot to upload IBO data");
        GL.DrawElements(type, Count, DrawElementsType.UnsignedInt, IntPtr.Zero);
    }

    public void DrawElementsInstanced(int instanceCount, PrimitiveType type = PrimitiveType.Triangles)
    {
        if (Count == 0 || instanceCount <= 0)
            return;
        Assert.Precondition(Uploaded, "Forgot to upload IBO data");
        GL.DrawElementsInstanced(type, Count, DrawElementsType.UnsignedInt, IntPtr.Zero, instanceCount);
    }
}
