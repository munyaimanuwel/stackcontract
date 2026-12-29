namespace StackContract.AppSettings;

public sealed class AppSettingsFile
{
    /// <summary>Flattened paths that hold a non-empty value — values are never retained.</summary>
    public HashSet<string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Flattened paths that are declared but blank: null, whitespace, or an empty list/object.</summary>
    public HashSet<string> BlankPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
}
