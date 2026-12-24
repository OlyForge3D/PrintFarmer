namespace Farm.Slicer.Module.Dtos;

/// <summary>
/// Supported values of the <c>view</c> query parameter on profile hierarchy endpoints (issue #4334).
/// </summary>
public static class ProfileHierarchyViews
{
    /// <summary>The full hierarchy, including filament and process profiles.</summary>
    public const string Full = "full";

    /// <summary>Machine profile display fields only.</summary>
    public const string MachineSummary = "machine-summary";
}
