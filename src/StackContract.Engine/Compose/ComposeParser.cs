using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace StackContract.Compose;

public static class ComposeParser
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int NestingLimit = 64;
    private const int MaxParsingEvents = 100_000;

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .WithMaximumRecursion(NestingLimit)
        .IgnoreUnmatchedProperties()
        .Build();

    public static ComposeFile ParseFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Exists && info.Length > MaxBytes)
            throw new InvalidOperationException($"Compose file exceeds maximum allowed size of {MaxBytes} bytes.");

        return Parse(File.ReadAllText(path));
    }

    public static ComposeFile Parse(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        if (Encoding.UTF8.GetByteCount(yaml) > MaxBytes)
            throw new InvalidOperationException($"Compose YAML exceeds maximum allowed size of {MaxBytes} bytes.");

        using var reader = new StringReader(yaml);
        var parser = new MergingParser(new DepthGuardParser(new Parser(reader), NestingLimit), MaxParsingEvents);
        var raw = Deserializer.Deserialize<Dictionary<object, object>?>(parser);
        var file = new ComposeFile();
        if (raw is null || !raw.TryGetValue("services", out var servicesObj) || servicesObj is not Dictionary<object, object> services)
            return file;

        foreach (var (nameObj, svcObj) in services)
        {
            var name = nameObj?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(name)) continue;

            var svc = new ComposeService();
            if (svcObj is Dictionary<object, object> svcMap)
            {
                if (svcMap.TryGetValue("environment", out var env)) svc.Environment = env;
                if (svcMap.TryGetValue("profiles", out var profiles)) svc.Profiles = profiles;
            }
            else if (svcObj is not null)
            {
                continue;
            }

            file.Services[name] = svc;
        }

        return file;
    }

    public static ComposeFile Merge(ComposeFile main, ComposeFile? overrideFile)
    {
        if (overrideFile is null) return main;

        var merged = new ComposeFile();
        foreach (var (name, svc) in main.Services)
            merged.Services[name] = Clone(svc);

        foreach (var (name, svc) in overrideFile.Services)
        {
            if (!merged.Services.TryGetValue(name, out var existing))
            {
                merged.Services[name] = Clone(svc);
                continue;
            }

            var envKeys = existing.GetEnvKeys();
            foreach (var k in svc.GetEnvKeys())
                envKeys.Add(k);
            existing.Environment = envKeys
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .Select(k => (object)$"{k}=")
                .ToList();

            var profiles = existing.GetProfiles();
            foreach (var p in svc.GetProfiles())
                profiles.Add(p);
            if (profiles.Count > 0)
            {
                existing.Profiles = profiles
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .Cast<object>()
                    .ToList();
            }
        }

        return merged;
    }

    private static ComposeService Clone(ComposeService s) =>
        new() { Environment = s.Environment, Profiles = s.Profiles };

    private sealed class DepthGuardParser : IParser
    {
        private readonly IParser _inner;
        private readonly int _maxDepth;
        private int _depth;

        public DepthGuardParser(IParser inner, int maxDepth)
        {
            _inner = inner;
            _maxDepth = maxDepth;
        }

        public ParsingEvent? Current => _inner.Current;

        public bool MoveNext()
        {
            if (!_inner.MoveNext()) return false;

            var current = _inner.Current;
            if (current is not null)
            {
                _depth += current.NestingIncrease;
                if (_depth > _maxDepth)
                    throw new InvalidOperationException($"YAML nesting depth exceeds limit ({_maxDepth}).");
            }

            return true;
        }
    }
}
