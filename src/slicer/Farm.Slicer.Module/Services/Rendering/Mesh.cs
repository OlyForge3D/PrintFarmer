using System.Numerics;

namespace Farm.Slicer.Module.Services.Rendering;

public sealed class Mesh
{
    public List<Vector3> Vertices { get; } = new();

    public List<Face> Faces { get; } = new();
}
