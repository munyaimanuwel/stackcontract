using StackContract.AppSettings;
using StackContract.Core;
using StackContract.Engine;
using StackContract.Env;
using StackContract.Options;
using Xunit;

namespace StackContract.Tests;

/// <summary>
/// Covers rules.options — the section <c>init --options</c> used to write but <c>validate</c>
/// never read, which let a --strict CI gate pass with unresolved Options keys.
/// A real compiled assembly (SampleOptions.dll) is reflected so this is an end-to-end check.
/// </summary>
public class OptionsValidationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sc-opt-" + Guid.NewGuid().ToString("n"));

    public OptionsValidationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Path to the compiled SampleOptions.dll, relative to the working directory.</summary>
    private static string SampleAssemblyRelativePath => "SampleOptions.dll";

    private void WriteSampleAssembly()
    {
        var found = Path.Combine(AppContext.BaseDirectory, SampleAssemblyRelativePath);
        Assert.True(File.Exists(found), "SampleOptions.dll must be built alongside the test assembly.");
        File.Copy(found, Path.Combine(_dir, SampleAssemblyRelativePath), true);
    }

    private void WriteContract(string optionsBlock, string? extraTopLevel = null, string? severityBlock = null)
    {
        // Kept as concatenation rather than an interpolated raw string so the YAML braces
        // and the injected options block stay unambiguous.
        var yaml =
            "version: 1\n" +
            (extraTopLevel ?? "project: {}\n") +
            "config:\n" +
            "  file: appsettings.json\n" +
            "profiles:\n" +
            "  default: []\n" +
            "rules:\n" +
            "  services:\n" +
            "    required: []\n" +
            "  env:\n" +
            "    required: []\n" +
            "    optional: []\n" +
            "  config:\n" +
            "    required: []\n" +
            "    optional: []\n" +
            "  options:\n" +
            optionsBlock + "\n" +
            (severityBlock ?? string.Empty);
        File.WriteAllText(Path.Combine(_dir, "stackcontract.yml"), yaml);
    }

    private void WriteAppSettings(string json, string fileName = "appsettings.json") =>
        File.WriteAllText(Path.Combine(_dir, fileName), json);

    private void WriteEnvExample(string content) =>
        File.WriteAllText(Path.Combine(_dir, ".env.example"), content);

    private ValidationReport Validate(bool strict = false, string? environment = null, string? envLocal = null)
    {
        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = _dir,
            ContractPath = "stackcontract.yml",
            Strict = strict,
            Environment = environment,
            EnvLocalPath = envLocal
        });
        return report;
    }

    [Fact]
    public void Reflected_options_keys_that_are_absent_everywhere_return_OPTIONS_KEY_MISSING()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}");
        WriteAppSettings("{}");
        WriteEnvExample("ASPNETCORE_ENVIRONMENT=Development\n");

        var report = Validate();

        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing && f.Message.Contains("Database__ConnectionString"));
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing && f.Message.Contains("Cache__Endpoint"));
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing && f.Message.Contains("TelemetryConfig__Endpoint"));
        Assert.True(report.HasErrors, ReportFormatter.FormatText(report));
    }

    [Fact]
    public void Reflected_options_keys_present_in_appsettings_pass()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}");
        WriteAppSettings("""
        {
          "Database": { "ConnectionString": "Host=localhost", "MaxPoolSize": 20 },
          "Cache": { "Endpoint": "localhost:6379", "TtlSeconds": 60 },
          "FeatureFlags": { "EnableBeta": false },
          "TelemetryConfig": { "Endpoint": "https://otel.local" }
        }
        """);
        WriteEnvExample("ASPNETCORE_ENVIRONMENT=Development\n");

        var report = Validate();

        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        Assert.False(report.HasErrors, ReportFormatter.FormatText(report));
    }

    [Fact]
    public void Options_key_satisfied_by_env_example_alone_resolves()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}");
        // Leave appsettings.json completely empty so every Options key must resolve strictly from .env.example.
        WriteAppSettings("{}");
        WriteEnvExample(
            "Database__ConnectionString=Host=from-env\n" +
            "Database__MaxPoolSize=20\n" +
            "Cache__Endpoint=localhost:6379\n" +
            "Cache__TtlSeconds=60\n" +
            "FeatureFlags__EnableBeta=false\n" +
            "TelemetryConfig__Endpoint=https://otel.local\n");

        var report = Validate();

        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        Assert.False(report.HasErrors, ReportFormatter.FormatText(report));
    }

    [Fact]
    public void Handwritten_required_options_key_absent_returns_OPTIONS_KEY_MISSING()
    {
        WriteContract("    required:\n      - Telemetry__ApiKey");
        WriteAppSettings("{}");

        var report = Validate();

        var finding = Assert.Single(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        Assert.Contains("Telemetry__ApiKey", finding.Message);
        Assert.Equal(Severity.Error, finding.Severity);
    }

    [Fact]
    public void Handwritten_optional_options_key_absent_warns_only()
    {
        WriteContract("    optional:\n      - FeatureFlags__EnableBeta");
        WriteAppSettings("{}");

        var report = Validate();

        var finding = Assert.Single(report.Findings, f => f.Code == FindingCodes.OptionsKeyOptionalMissing);
        Assert.Equal(Severity.Warn, finding.Severity);
        Assert.False(report.HasErrors);
    }

    [Fact]
    public void Strict_promotes_optional_options_key_to_error()
    {
        WriteContract("    optional:\n      - FeatureFlags__EnableBeta");
        WriteAppSettings("{}");

        var report = Validate(strict: true);

        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsKeyOptionalMissing && f.Severity == Severity.Error);
        Assert.True(report.HasErrors);
    }

    [Fact]
    public void Options_types_filter_limits_reflection_to_named_types()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}\n    types:\n      - SampleOptions.FeatureFlagsOptions");
        WriteAppSettings("{}");

        var report = Validate();

        // Only FeatureFlagsOptions.EnableBeta should be looked for.
        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing && f.Message.Contains("Database__ConnectionString"));
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing && f.Message.Contains("EnableBeta"));
    }

    [Fact]
    public void Missing_options_assembly_reports_OPTIONS_ASSEMBLY_MISSING_not_a_crash()
    {
        WriteContract("    assemblies:\n      - does-not-exist.dll");

        var report = Validate();

        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsAssemblyMissing);
        Assert.False(report.HasErrors, "a missing assembly should warn, not fail the gate");
    }

    [Fact]
    public void Non_assembly_file_reports_OPTIONS_REFLECTION_and_keeps_reporting()
    {
        // Reflecting a text file throws; the validator must surface it, not propagate.
        File.WriteAllText(Path.Combine(_dir, "not-an-assembly.dll"), "this is not a PE image");
        WriteContract("    assemblies:\n      - not-an-assembly.dll");

        var report = Validate();

        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsReflection);
        Assert.False(report.HasErrors);
    }

    [Fact]
    public void Contract_without_options_rules_produces_no_options_findings()
    {
        WriteContract("    assemblies: []\n    types: []");
        WriteAppSettings("""{"Database":{"ConnectionString":"Host=localhost"}}""");

        var report = Validate();

        Assert.DoesNotContain(report.Findings, f => f.Code.StartsWith("OPTIONS_", StringComparison.Ordinal));
    }

    [Fact]
    public void Options_key_values_never_appear_in_reports()
    {
        WriteSampleAssembly();
        WriteContract(
            $"    assemblies:\n      - {SampleAssemblyRelativePath}",
            extraTopLevel: "project: {}\nenv:\n  example: .env.example\n  local: .env\n");

        // Deliberately omit FeatureFlags__EnableBeta so actual OPTIONS_KEY_MISSING findings are generated
        // while real secret values live in appsettings.json, .env.example, and .env.
        WriteAppSettings("""
        {
          "Database": { "ConnectionString": "Host=db.internal;Password=super-secret-appsettings", "MaxPoolSize": 20 }
        }
        """);
        WriteEnvExample("Cache__Endpoint=super-secret-env-example:6379\nCache__TtlSeconds=60\n");
        File.WriteAllText(Path.Combine(_dir, ".env"), "TelemetryConfig__Endpoint=https://super-secret-local-env.internal\n");

        var report = Validate();

        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing && f.Message.Contains("FeatureFlags__EnableBeta"));
        Assert.True(report.HasErrors);

        var text = ReportFormatter.FormatText(report);
        var json = ReportFormatter.FormatJson(report);

        foreach (var secret in new[]
        {
            "super-secret-appsettings",
            "super-secret-env-example",
            "super-secret-local-env",
            "db.internal",
            "6379"
        })
        {
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Appsettings_environment_overlay_resolves_options_keys()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}\n    types:\n      - SampleOptions.FeatureFlagsOptions");
        WriteAppSettings("{}");
        WriteAppSettings("""{"FeatureFlags": {"EnableBeta": true}}""", "appsettings.Development.json");

        var report = Validate(environment: "Development");

        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        Assert.False(report.HasErrors, ReportFormatter.FormatText(report));
    }

    [Fact]
    public void Broken_appsettings_json_emits_CONFIG_PARSE_even_when_rules_config_is_empty()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}\n    types:\n      - SampleOptions.FeatureFlagsOptions");
        WriteAppSettings("{ not valid json");

        var report = Validate();

        Assert.Contains(report.Findings, f => f.Code == FindingCodes.ConfigParse && f.Severity == Severity.Error);
        Assert.True(report.HasErrors);
    }

    [Fact]
    public void Reflected_key_listed_in_options_optional_emits_only_OPTIONS_KEY_OPTIONAL_MISSING()
    {
        WriteSampleAssembly();
        WriteContract(
            $"    assemblies:\n      - {SampleAssemblyRelativePath}\n" +
            "    types:\n      - SampleOptions.FeatureFlagsOptions\n" +
            "    optional:\n      - FeatureFlags__EnableBeta");
        WriteAppSettings("{}");

        var report = Validate();

        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        var optFinding = Assert.Single(report.Findings, f => f.Code == FindingCodes.OptionsKeyOptionalMissing);
        Assert.Contains("FeatureFlags__EnableBeta", optFinding.Message);
        Assert.Equal(Severity.Warn, optFinding.Severity);
        Assert.False(report.HasErrors);
    }

    [Fact]
    public void Missing_type_in_options_types_emits_OPTIONS_REFLECTION()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}\n    types:\n      - SampleOptions.DoesNotExistOptions");
        WriteAppSettings("{}");

        var report = Validate();

        var finding = Assert.Single(report.Findings, f => f.Code == FindingCodes.OptionsReflection);
        Assert.Contains("SampleOptions.DoesNotExistOptions", finding.Message);
    }

    [Fact]
    public void Dictionary_leaf_paths_in_appsettings_and_array_index_env_vars_resolve_parent_option_keys()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}\n    types:\n      - SampleOptions.CollectionSettings");
        WriteAppSettings("""
        {
          "CollectionSettings": {
            "Headers": {
              "X-Api-Key": "secret-val"
            }
          }
        }
        """);
        WriteEnvExample(
            "CollectionSettings__Tags__0=alpha\n" +
            "CollectionSettings__AllowedHosts__0=localhost\n" +
            "CollectionSettings__ReadOnlyList__0=item\n");

        var report = Validate();

        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        Assert.False(report.HasErrors, ReportFormatter.FormatText(report));
    }

    [Fact]
    public void Compose_environment_keys_resolve_options_keys()
    {
        WriteSampleAssembly();
        File.WriteAllText(
            Path.Combine(_dir, "compose.yml"),
            "services:\n" +
            "  api:\n" +
            "    image: mcr.microsoft.com/dotnet/aspnet:8.0\n" +
            "    environment:\n" +
            "      - FeatureFlags__EnableBeta=true\n");
        WriteContract(
            $"    assemblies:\n      - {SampleAssemblyRelativePath}\n    types:\n      - SampleOptions.FeatureFlagsOptions",
            extraTopLevel: "project:\n  compose: compose.yml\n");
        WriteAppSettings("{}");

        var report = Validate();

        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        Assert.False(report.HasErrors, ReportFormatter.FormatText(report));
    }

    [Fact]
    public void Missing_options_finding_path_points_to_appsettings_in_appsettings_only_repo()
    {
        // No .env.example on disk; config.file is appsettings.json.
        WriteContract("    required:\n      - Telemetry__ApiKey");
        WriteAppSettings("{}");

        var report = Validate();

        var finding = Assert.Single(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        Assert.Equal("appsettings.json", finding.Path);
    }

    [Fact]
    public void Custom_options_reflection_severity_controls_strict_and_non_strict_outcomes()
    {
        WriteContract(
            "    assemblies:\n      - does-not-exist.dll",
            severityBlock: "severity:\n  options_reflection: info\n");

        var strictInfoReport = Validate(strict: true);
        var infoFinding = Assert.Single(strictInfoReport.Findings, f => f.Code == FindingCodes.OptionsAssemblyMissing);
        Assert.Equal(Severity.Info, infoFinding.Severity);
        Assert.False(strictInfoReport.HasErrors, "info severity must stay green even under --strict");

        WriteContract(
            "    assemblies:\n      - does-not-exist.dll",
            severityBlock: "severity:\n  options_reflection: error\n");

        var nonStrictErrorReport = Validate(strict: false);
        var errFinding = Assert.Single(nonStrictErrorReport.Findings, f => f.Code == FindingCodes.OptionsAssemblyMissing);
        Assert.Equal(Severity.Error, errFinding.Severity);
        Assert.True(nonStrictErrorReport.HasErrors, "error severity must fail even when non-strict");
    }

    [Fact]
    public void Path_traversal_in_options_assemblies_is_rejected()
    {
        WriteContract("    assemblies:\n      - ../outside.dll");

        var report = Validate();

        var finding = Assert.Single(report.Findings, f => f.Code == FindingCodes.OptionsReflection);
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Contains("escapes", finding.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(report.HasErrors);
    }

    [Fact]
    public void Init_records_options_keys_under_options_rules_not_env_rules()
    {
        WriteSampleAssembly();
        WriteAppSettings("{}");

        var doc = new InitService().Create(_dir, optionsAssembly: SampleAssemblyRelativePath);

        Assert.Contains(SampleAssemblyRelativePath, doc.Rules.Options.Assemblies);
        Assert.Contains("Database__ConnectionString", doc.Rules.Options.Required);
        Assert.Contains("Cache__Endpoint", doc.Rules.Options.Required);
        // Regression guard: these used to land in rules.env.required.
        Assert.DoesNotContain("Database__ConnectionString", doc.Rules.Env.Required);
        Assert.DoesNotContain("Cache__Endpoint", doc.Rules.Env.Required);
    }

    [Fact]
    public void Init_written_options_contract_round_trips_and_enforces_on_validate()
    {
        WriteSampleAssembly();
        WriteAppSettings("{}");
        WriteEnvExample("ASPNETCORE_ENVIRONMENT=Development\n");

        var doc = new InitService().Create(_dir, optionsAssembly: SampleAssemblyRelativePath);
        ContractLoader.Save(Path.Combine(_dir, "stackcontract.yml"), doc);

        var report = Validate();

        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        Assert.True(report.HasErrors, ReportFormatter.FormatText(report));
    }

    [Fact]
    public void Options_keys_extracted_use_expected_paths()
    {
        var keys = OptionsKeyExtractor.ExtractFromAssembly(Path.Combine(AppContext.BaseDirectory, SampleAssemblyRelativePath));

        // Root Options types bind under their name minus the "Options" suffix.
        Assert.Contains("Database__ConnectionString", keys);
        Assert.Contains("Database__MaxPoolSize", keys);
        Assert.Contains("Cache__Endpoint", keys);
        Assert.Contains("Cache__TtlSeconds", keys);
        Assert.Contains("FeatureFlags__EnableBeta", keys);
        // Attribute-based discovery keeps the full type name when it does not end in "Options".
        Assert.Contains("TelemetryConfig__Endpoint", keys);
        // Abstract and internal *Options types must be skipped in auto-discovery.
        Assert.DoesNotContain(keys, k => k.Contains("AbstractIgnored", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(keys, k => k.Contains("InternalIgnored", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Missing_base_appsettings_still_loads_environment_overlay_for_options_only_contracts()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}\n    types:\n      - SampleOptions.FeatureFlagsOptions");
        // Intentionally do NOT write base appsettings.json; only write Development overlay.
        WriteAppSettings("""{"FeatureFlags": {"EnableBeta": true}}""", "appsettings.Development.json");

        var report = Validate(environment: "Development");

        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.OptionsKeyMissing);
        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.ConfigParse);
        Assert.False(report.HasErrors, ReportFormatter.FormatText(report));
    }

    [Fact]
    public void Duplicate_key_in_required_and_optional_emits_only_one_required_finding()
    {
        WriteContract("    required:\n      - Telemetry__ApiKey\n    optional:\n      - Telemetry:ApiKey");
        WriteAppSettings("{}");

        var report = Validate();

        var finding = Assert.Single(report.Findings);
        Assert.Equal(FindingCodes.OptionsKeyMissing, finding.Code);
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Contains("Telemetry__ApiKey", finding.Message);
    }

    [Fact]
    public void Case_variant_missing_type_names_stay_distinct()
    {
        WriteSampleAssembly();
        var result = OptionsKeyExtractor.ExtractFromAssemblyDetailed(
            Path.Combine(_dir, SampleAssemblyRelativePath),
            new[] { "SampleOptions.MissingType", "SampleOptions.missingtype" });

        Assert.Equal(2, result.MissingTypes.Count);
        Assert.Contains("SampleOptions.MissingType", result.MissingTypes);
        Assert.Contains("SampleOptions.missingtype", result.MissingTypes);
    }

    [Fact]
    public void External_complex_property_emits_OPTIONS_REFLECTION_warning()
    {
        WriteSampleAssembly();
        WriteContract($"    assemblies:\n      - {SampleAssemblyRelativePath}\n    types:\n      - SampleOptions.ExternalTypeSettings");
        WriteAppSettings("{}");

        var report = Validate();

        var warning = Assert.Single(report.Findings, f => f.Code == FindingCodes.OptionsReflection);
        Assert.Equal(Severity.Warn, warning.Severity);
        Assert.Contains("System.Text.StringBuilder", warning.Message);
        Assert.False(report.HasErrors);
    }

    [Fact]
    public void External_enums_are_keys_while_delegates_and_computed_properties_are_ignored()
    {
        WriteSampleAssembly();
        var result = OptionsKeyExtractor.ExtractFromAssemblyDetailed(
            Path.Combine(_dir, SampleAssemblyRelativePath),
            new[] { "SampleOptions.ExternalEnumSettings" });

        Assert.Equal(new[] { "ExternalEnumSettings__FailWith", "ExternalEnumSettings__MaybeFailWith" }, result.Keys);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Options_keys_with_empty_values_count_as_present()
    {
        WriteSampleAssembly();
        WriteContract(
            $"    assemblies:\n      - {SampleAssemblyRelativePath}\n    types:\n      - SampleOptions.CollectionSettings\n" +
            "    required:\n      - Proxy__Suffix");
        WriteAppSettings("""
        {
          "CollectionSettings": { "Tags": [], "AllowedHosts": [], "Headers": {}, "ReadOnlyList": [] },
          "Proxy": { "Suffix": "" }
        }
        """);

        Assert.Empty(Validate(strict: true).Findings);
    }
}
