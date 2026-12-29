using System.Text.Json;

namespace StackContract.AppSettings;

public static class AppSettingsParser
{
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>Parses a file, layering it over <paramref name="baseFile"/> when one is given.</summary>
    public static AppSettingsFile ParseFile(string path, AppSettingsFile? baseFile = null)
    {
        if (!File.Exists(path)) return baseFile ?? new AppSettingsFile();
        return Parse(File.ReadAllText(path), baseFile);
    }

    /// <summary>Parses JSON, layering it over <paramref name="baseFile"/> when one is given.</summary>
    public static AppSettingsFile Parse(string json, AppSettingsFile? baseFile = null)
    {
        var file = baseFile ?? new AppSettingsFile();
        using var doc = JsonDocument.Parse(json, JsonOptions);
        Walk(doc.RootElement, string.Empty, file);
        return file;
    }

    private static void Walk(JsonElement element, string prefix, AppSettingsFile file)
    {
        if (element.ValueKind == JsonValueKind.Object && element.EnumerateObject().Any())
        {
            foreach (var property in element.EnumerateObject())
                Walk(property.Value, prefix.Length == 0 ? property.Name : prefix + ":" + property.Name, file);
            return;
        }

        if (prefix.Length == 0) return;

        if (HasNonEmptyValue(element))
        {
            file.Paths.Add(prefix);
            file.BlankPaths.Remove(prefix);
        }
        else if (element.ValueKind is JsonValueKind.String or JsonValueKind.Null)
        {
            // Like .NET configuration, a later blank value replaces an earlier one.
            file.Paths.Remove(prefix);
            file.BlankPaths.Add(prefix);
        }
        else if (!file.Paths.Contains(prefix))
        {
            // An empty list or object does not clear entries from an earlier file.
            file.BlankPaths.Add(prefix);
        }
    }

    private static bool HasNonEmptyValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => false,
        JsonValueKind.String => !string.IsNullOrWhiteSpace(element.GetString()),
        JsonValueKind.Array => element.EnumerateArray().Any(HasNonEmptyValue),
        JsonValueKind.Object => element.EnumerateObject().Any(p => HasNonEmptyValue(p.Value)),
        _ => true
    };
}
