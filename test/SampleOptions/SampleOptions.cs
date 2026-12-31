using System.Net;

namespace SampleOptions;

/// <summary>Every scalar property here becomes a required Options-binding key.</summary>
public sealed class DatabaseOptions
{
    public string ConnectionString { get; set; } = "";
    public int MaxPoolSize { get; set; }
}

/// <summary>Nested section: keys are emitted with the <c>__</c> path separator.</summary>
public sealed class CacheOptions
{
    public string Endpoint { get; set; } = "";
    public int TtlSeconds { get; set; }
}

/// <summary>Used to prove a single type can be selected explicitly via rules.options.types.</summary>
public sealed class FeatureFlagsOptions
{
    public bool EnableBeta { get; set; }
}

/// <summary>Custom attribute whose name contains "Options" for attribute-based auto-discovery.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class CustomOptionsAttribute : Attribute
{
}

/// <summary>Non-Options-suffixed class discovered via [CustomOptions] attribute.</summary>
[CustomOptions]
public sealed class TelemetryConfig
{
    public string Endpoint { get; set; } = "";
}

/// <summary>Abstract *Options class: must be skipped by auto-discovery.</summary>
public abstract class AbstractIgnoredOptions
{
    public string IgnoredValue { get; set; } = "";
}

/// <summary>Non-public *Options class: must be skipped by auto-discovery.</summary>
internal sealed class InternalIgnoredOptions
{
    public string SecretValue { get; set; } = "";
}

// ---------------------------------------------------------------------------
// Explicit-type fixtures (no "Options" suffix or attribute so auto-discovery
// only picks up the core Options classes above).
// ---------------------------------------------------------------------------

public enum SampleMode
{
    Fast,
    Safe
}

public sealed class EndpointConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; }
}

public sealed class ClusterChildConfig
{
    public EndpointConfig Primary { get; set; } = new();
    public EndpointConfig Replica { get; set; } = new();
}

/// <summary>
/// Covers nested complex POCOs, shared sibling nested types (regression guard for seen.Remove),
/// computed getter-only scalars, indexers, and static properties.
/// </summary>
public sealed class ComplexSettings
{
    public ClusterChildConfig Cluster { get; set; } = new();
    public EndpointConfig Primary { get; set; } = new();
    public EndpointConfig Replica { get; set; } = new();

    /// <summary>Computed getter-only scalar property — must NOT be emitted.</summary>
    public bool IsConfigured => !string.IsNullOrEmpty(Primary.Host);

    /// <summary>Indexer property — must NOT be emitted.</summary>
    public string this[int index] => index.ToString();

    /// <summary>Static property — must NOT be emitted.</summary>
    public static string StaticIgnored { get; set; } = "";
}

/// <summary>Self-referencing cycle fixture.</summary>
public sealed class CyclicNode
{
    public string Name { get; set; } = "";
    public CyclicNode? Next { get; set; }
}

// Depth > 8 guard chain (MaxDepth = 8 in OptionsKeyExtractor).
public sealed class Depth0 { public string Value { get; set; } = ""; public Depth1? Next { get; set; } }
public sealed class Depth1 { public string Value { get; set; } = ""; public Depth2? Next { get; set; } }
public sealed class Depth2 { public string Value { get; set; } = ""; public Depth3? Next { get; set; } }
public sealed class Depth3 { public string Value { get; set; } = ""; public Depth4? Next { get; set; } }
public sealed class Depth4 { public string Value { get; set; } = ""; public Depth5? Next { get; set; } }
public sealed class Depth5 { public string Value { get; set; } = ""; public Depth6? Next { get; set; } }
public sealed class Depth6 { public string Value { get; set; } = ""; public Depth7? Next { get; set; } }
public sealed class Depth7 { public string Value { get; set; } = ""; public Depth8? Next { get; set; } }
public sealed class Depth8 { public string Value { get; set; } = ""; public Depth9? Next { get; set; } }
public sealed class Depth9 { public string TooDeep { get; set; } = ""; }

/// <summary>Collection types fixture (arrays, lists, dictionaries, getter-only lists).</summary>
public sealed class CollectionSettings
{
    public string[] Tags { get; set; } = Array.Empty<string>();
    public List<string> AllowedHosts { get; set; } = new();
    public Dictionary<string, string> Headers { get; set; } = new();
    public List<string> ReadOnlyList { get; } = new();
}

/// <summary>Scalar edge types fixture.</summary>
public sealed class ScalarEdgeSettings
{
    public int? OptionalCount { get; set; }
    public SampleMode Mode { get; set; }
    public SampleMode? OptionalMode { get; set; }
    public decimal Amount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateOnly StartDate { get; set; }
    public TimeOnly CutoffTime { get; set; }
    public Guid InstanceId { get; set; }
    public TimeSpan Timeout { get; set; }
    public Uri? BaseUri { get; set; }
    public Version? ApiVersion { get; set; }
    public IPAddress? BindAddress { get; set; }
}

/// <summary>Base class in same assembly for inherited property extraction.</summary>
public abstract class BaseSettings
{
    public string BaseKey { get; set; } = "";
    public virtual string OverriddenKey { get; set; } = "";
}

public sealed class DerivedSettings : BaseSettings
{
    public string DerivedKey { get; set; } = "";
    public override string OverriddenKey => "computed-with-base-setter";
}

/// <summary>Explicit-type fixture holding an external complex type for OPTIONS_REFLECTION warning tests.</summary>
public sealed class ExternalTypeSettings
{
    public System.Text.StringBuilder? Builder { get; set; }
}

/// <summary>External enums are keys; delegates and computed properties are neither keys nor warnings.</summary>
public sealed class ExternalEnumSettings
{
    public HttpStatusCode FailWith { get; set; }
    public HttpStatusCode? MaybeFailWith { get; set; }
    public Func<int>? Hook { get; set; }
    public Action? Callback { get; set; }
    public System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
}
