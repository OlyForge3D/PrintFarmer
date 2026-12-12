namespace Farm.Slicer.Module.Services.Rendering;

public sealed class MeshLoadOptions
{
    public bool MergeMeshes { get; set; } = true;

    public bool UseZUp { get; set; } = true;   // false = Y-up
}
