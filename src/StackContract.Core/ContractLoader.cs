using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace StackContract.Core;

public static class ContractLoader
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int NestingLimit = 64;
    private const int MaxParsingEvents = 100_000;

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .WithMaximumRecursion(NestingLimit)
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    public static ContractDocument Load(string path)
    {
        var info = new FileInfo(path);
        if (info.Exists && info.Length > MaxBytes)
            throw new InvalidOperationException($"Contract file exceeds maximum allowed size of {MaxBytes} bytes.");

        var yaml = File.ReadAllText(path);
        return Deserialize(yaml);
    }

    public static ContractDocument Deserialize(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        if (Encoding.UTF8.GetByteCount(yaml) > MaxBytes)
            throw new InvalidOperationException($"Contract YAML exceeds maximum allowed size of {MaxBytes} bytes.");

        using var reader = new StringReader(yaml);
        var parser = new SafeParser(new Parser(reader), NestingLimit, MaxParsingEvents);
        var doc = Deserializer.Deserialize<ContractDocument?>(parser)
                  ?? throw new InvalidOperationException("Contract YAML deserialized to null.");

        if (doc.Version <= 0) doc.Version = 1;

        doc.Project ??= new();
        doc.Env ??= new();
        doc.Env.Example ??= ".env.example";
        doc.Rules ??= new();
        doc.Rules.Services ??= new();
        doc.Rules.Services.Required ??= new();
        doc.Rules.Env ??= new();
        doc.Rules.Env.Required ??= new();
        doc.Rules.Env.Optional ??= new();
        doc.Rules.Config ??= new();
        doc.Rules.Config.Required ??= new();
        doc.Rules.Config.Optional ??= new();
        doc.Rules.Options ??= new();
        doc.Rules.Options.Assemblies ??= new();
        doc.Rules.Options.Types ??= new();
        doc.Rules.Options.Required ??= new();
        doc.Rules.Options.Optional ??= new();
        doc.Severity ??= new();
        SeverityParser.Parse(doc.Severity.MissingService, Severity.Error);
        SeverityParser.Parse(doc.Severity.MissingEnvRequired, Severity.Error);
        SeverityParser.Parse(doc.Severity.MissingEnvOptional, Severity.Warn);
        SeverityParser.Parse(doc.Severity.UnknownEnvInExample, Severity.Warn);
        SeverityParser.Parse(doc.Severity.MissingConfigRequired, Severity.Error);
        SeverityParser.Parse(doc.Severity.MissingConfigOptional, Severity.Warn);
        SeverityParser.Parse(doc.Severity.MissingOptionsRequired, Severity.Error);
        SeverityParser.Parse(doc.Severity.MissingOptionsOptional, Severity.Warn);
        SeverityParser.Parse(doc.Severity.OptionsReflection, Severity.Warn);

        var profiles = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (doc.Profiles is not null)
        {
            foreach (var kv in doc.Profiles)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    profiles[kv.Key] = kv.Value ?? new List<string>();
            }
        }
        if (!profiles.ContainsKey("default"))
            profiles["default"] = new List<string>();
        doc.Profiles = profiles;

        return doc;
    }

    public static string Serialize(ContractDocument doc) => Serializer.Serialize(doc);

    public static void Save(string path, ContractDocument doc)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, Serialize(doc));
    }

    private sealed class SafeParser : IParser
    {
        private readonly IParser _inner;
        private readonly int _maxDepth;
        private readonly int _maxEvents;
        private int _depth;
        private int _events;

        public SafeParser(IParser inner, int maxDepth, int maxEvents)
        {
            _inner = inner;
            _maxDepth = maxDepth;
            _maxEvents = maxEvents;
        }

        public ParsingEvent? Current => _inner.Current;

        public bool MoveNext()
        {
            if (!_inner.MoveNext()) return false;

            if (++_events > _maxEvents)
                throw new InvalidOperationException($"YAML exceeds maximum allowed parsing events ({_maxEvents}).");

            var current = _inner.Current;
            if (current is AnchorAlias)
                throw new InvalidOperationException("YAML aliases are not allowed in contract files.");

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
