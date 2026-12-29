using System.Text.Json;

namespace StackContract.AppSettings;

public static class AppSettingsParser
{
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static AppSettingsFile ParseFile(string path)
    {
        if (!File.Exists(path)) return new AppSettingsFile();
        return Parse(File.ReadAllText(path));
    }

    public static AppSettingsFile Parse(string json)
    {
        var file = new AppSettingsFile();
        using var doc = JsonDocument.Parse(json, JsonOptions);
        Walk(doc.RootElement, string.Empty, file.Paths);
        return file;
    }

    /// <summary>Presence-only union; later files add paths, they never remove them.</summary>
    public static AppSettingsFile Merge(params AppSettingsFile[] files)
    {
        var merged = new AppSettingsFile();
        foreach (var file in files)
            foreach (var path in file.Paths)
                merged.Paths.Add(path);
        return merged;
    }

    private static void Walk(JsonElement element, string prefix, HashSet<string> paths)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            if (prefix.Length > 0 && HasNonEmptyValue(element)) paths.Add(prefix);
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            var path = prefix.Length == 0 ? property.Name : prefix + ":" + property.Name;
            if (property.Value.ValueKind == JsonValueKind.Object)
                Walk(property.Value, path, paths);
            else if (HasNonEmptyValue(property.Value))
                paths.Add(path);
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
