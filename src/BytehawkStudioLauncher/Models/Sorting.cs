namespace Bytehawk.Launcher.Models;

/// <summary>
/// Sort orders for the app pages (Bytehawk Apps, Browser Extensions, My Software, Web Apps).
/// Shared by the Windows and the macOS/Linux launcher; the choice per page is kept in settings.json.
/// </summary>
public static class SortModes
{
    public const string Name = "Name";
    /// <summary>"Last opened" (stored as "LastUsed", so saved choices keep working).</summary>
    public const string LastUsed = "LastUsed";
    public const string LastUpdated = "LastUpdated";

    /// <summary>The choices in the order they're shown: (key, label, Segoe MDL2 glyph used by the Windows launcher).</summary>
    public static readonly (string Key, string Label, string Glyph)[] All =
    {
        (Name, "Name", ""),
        (LastUsed, "Last opened", ""),
        (LastUpdated, "Last updated", ""),
    };

    /// <summary>Anything unknown (or an old settings file) sorts by name.</summary>
    public static string Normalize(string? mode) => mode is LastUsed or LastUpdated ? mode : Name;

    /// <summary>
    /// Last used / last updated: newest first, items never used (or with no date) after the rest. Ties, and the
    /// Name order, go A–Z.
    /// </summary>
    public static int Compare(string mode, string nameA, DateTime? usedA, DateTime? updatedA, string nameB, DateTime? usedB, DateTime? updatedB)
    {
        var c = Normalize(mode) switch
        {
            LastUsed => NewestFirst(usedA, usedB),
            LastUpdated => NewestFirst(updatedA, updatedB),
            _ => 0,
        };
        return c != 0 ? c : StringComparer.CurrentCultureIgnoreCase.Compare(nameA, nameB);
    }

    private static int NewestFirst(DateTime? a, DateTime? b) => (a, b) switch
    {
        (null, null) => 0,
        (null, _) => 1,
        (_, null) => -1,
        _ => b!.Value.CompareTo(a!.Value),
    };
}
