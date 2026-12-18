namespace StackContract.Compose;

public sealed class ComposeFile
{
    public Dictionary<string, ComposeService> Services { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ComposeService
{
    public object? Environment { get; set; }
    public object? Profiles { get; set; }

    public HashSet<string> GetEnvKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Environment is null) return keys;

        if (Environment is Dictionary<object, object> map)
        {
            foreach (var kv in map)
            {
                var k = kv.Key?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(k)) keys.Add(k);
            }
        }
        else if (Environment is List<object> list)
        {
            foreach (var item in list)
            {
                var s = item?.ToString();
                if (string.IsNullOrWhiteSpace(s)) continue;
                var eq = s.IndexOf('=');
                var key = (eq >= 0 ? s[..eq] : s).Trim();
                if (key.Length > 0) keys.Add(key);
            }
        }

        return keys;
    }

    public HashSet<string> GetProfiles()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Profiles is null) return set;

        if (Profiles is string one)
        {
            var trimmed = one.Trim();
            if (trimmed.Length > 0) set.Add(trimmed);
            return set;
        }

        if (Profiles is List<object> list)
        {
            foreach (var item in list)
            {
                var s = item?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(s)) set.Add(s);
            }
        }

        return set;
    }
}
