using System.Numerics;

namespace Farm.Slicer.Module.Services.Rendering;

public static class VectorExtensions
{
    public static Vector3 XYZ(this Vector4 v)
    {
        return new Vector3(v.X, v.Y, v.Z);
    }
}
