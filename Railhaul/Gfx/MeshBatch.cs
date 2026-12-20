using System.Runtime.InteropServices;
using Brutal.Numerics;

namespace Railhaul.Gfx;

/// <summary>Interleaved vertex. A zero normal means "unlit": the shader uses the colour as-is (HUD).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct Vertex
{
    public float3 Position;
    public float3 Normal;
    public float3 Color;
}

/// <summary>
/// Geometry rebuilt on the CPU every frame and uploaded in one go. A tile game's scene is a few thousand boxes,
/// so this is simpler than managing persistent meshes and still far from any GPU limit.
/// </summary>
public sealed class MeshBatch
{
    Vertex[] _vertices = new Vertex[1 << 16];
    uint[] _indices = new uint[1 << 17];

    public int VertexCount { get; private set; }
    public int IndexCount { get; private set; }
    public ReadOnlySpan<Vertex> Vertices => _vertices.AsSpan(0, VertexCount);
    public ReadOnlySpan<uint> Indices => _indices.AsSpan(0, IndexCount);

    public void Clear() => VertexCount = IndexCount = 0;

    void Reserve(int vertices, int indices)
    {
        if (VertexCount + vertices > _vertices.Length)
            Array.Resize(ref _vertices, Math.Max(_vertices.Length * 2, VertexCount + vertices));
        if (IndexCount + indices > _indices.Length)
            Array.Resize(ref _indices, Math.Max(_indices.Length * 2, IndexCount + indices));
    }

    public void Quad(float3 a, float3 b, float3 c, float3 d, float3 normal, float3 color)
    {
        Reserve(4, 6);
        var i = (uint)VertexCount;
        _vertices[VertexCount++] = new Vertex { Position = a, Normal = normal, Color = color };
        _vertices[VertexCount++] = new Vertex { Position = b, Normal = normal, Color = color };
        _vertices[VertexCount++] = new Vertex { Position = c, Normal = normal, Color = color };
        _vertices[VertexCount++] = new Vertex { Position = d, Normal = normal, Color = color };
        _indices[IndexCount++] = i;
        _indices[IndexCount++] = i + 1;
        _indices[IndexCount++] = i + 2;
        _indices[IndexCount++] = i + 2;
        _indices[IndexCount++] = i + 3;
        _indices[IndexCount++] = i;
    }

    /// <summary>Flat horizontal rectangle at height y (world X/Z).</summary>
    public void Flat(float x0, float z0, float x1, float z1, float y, float3 color) =>
        Quad(new(x0, y, z0), new(x1, y, z0), new(x1, y, z1), new(x0, y, z1), new(0, 1, 0), color);

    /// <summary>Axis-aligned box without a bottom face. Emissive boxes glow at night (windows, lamps, headlights).</summary>
    public void Box(float3 min, float3 max, float3 color, bool emissive = false)
    {
        var k = emissive ? 2f : 1f; // the shader reads a normal of length 2 as "emissive"
        float x0 = min.X, y0 = min.Y, z0 = min.Z, x1 = max.X, y1 = max.Y, z1 = max.Z;
        Quad(new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1), new float3(0, 1, 0) * k, color); // top
        Quad(new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1), new float3(0, 0, 1) * k, color); // +z
        Quad(new(x1, y0, z0), new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0), new float3(0, 0, -1) * k, color); // -z
        Quad(new(x1, y0, z1), new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new float3(1, 0, 0) * k, color); // +x
        Quad(new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0), new float3(-1, 0, 0) * k, color); // -x
    }

    /// <summary>Box centred on (cx, cz) standing on y0: half sizes hx, hz, height h.</summary>
    public void Block(float cx, float cz, float y0, float hx, float hz, float h, float3 color, bool emissive = false) =>
        Box(new(cx - hx, y0, cz - hz), new(cx + hx, y0 + h, cz + hz), color, emissive);

    /// <summary>Screen-space rectangle in pixels (y down). Higher layers (0-4) draw over lower ones.</summary>
    public void Rect(float x, float y, float w, float h, float3 color, int layer = 0)
    {
        // The HUD's orthographic projection (near 0, far 1) maps depth = -z; keep it in front of every world depth.
        var z = -(0.05f - Math.Clamp(layer, 0, 4) * 0.01f);
        Quad(new(x, y, z), new(x + w, y, z), new(x + w, y + h, z), new(x, y + h, z), float3.Zero, color);
    }
}
