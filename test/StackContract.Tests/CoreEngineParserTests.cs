using System.Text.Json;
using StackContract.AppSettings;
using StackContract.Compose;
using StackContract.Core;
using StackContract.Engine;
using StackContract.Env;
using StackContract.Options;
using Xunit;

namespace StackContract.Tests;

public class CoreEngineParserTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sc-core-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string SampleOptionsDllPath =>
        Path.Combine(AppContext.BaseDirectory, "SampleOptions.dll");

    // -----------------------------------------------------------------------
    // OptionsKeyExtractor
    // -----------------------------------------------------------------------

    [Fact]
    public void OptionsKeyExtractor_handles_nested_shared_siblings_computed_indexer_and_static_properties()
    {
        var result = OptionsKeyExtractor.ExtractFromAssemblyDetailed(
            SampleOptionsDllPath,
            new[] { "SampleOptions.ComplexSettings" });

        Assert.Empty(result.MissingTypes);

        // Nested complex POCO (Parent.Child.Grandchild.Prop)
        Assert.Contains("ComplexSettings__Cluster__Primary__Host", result.Keys);
        Assert.Contains("ComplexSettings__Cluster__Primary__Port", result.Keys);
        Assert.Contains("ComplexSettings__Cluster__Replica__Host", result.Keys);
        Assert.Contains("ComplexSettings__Cluster__Replica__Port", result.Keys);

        // Shared sibling nested type (regression guard for seen.Remove)
        Assert.Contains("ComplexSettings__Primary__Host", result.Keys);
        Assert.Contains("ComplexSettings__Primary__Port", result.Keys);
        Assert.Contains("ComplexSettings__Replica__Host", result.Keys);
        Assert.Contains("ComplexSettings__Replica__Port", result.Keys);

        // Computed getter-only scalar, indexer, and static properties must NOT be emitted
        Assert.DoesNotContain(result.Keys, k => k.Contains("IsConfigured", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Keys, k => k.Contains("Item", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Keys, k => k.Contains("StaticIgnored", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OptionsKeyExtractor_handles_cycles_and_depth_limit()
    {
        var cycleResult = OptionsKeyExtractor.ExtractFromAssemblyDetailed(
            SampleOptionsDllPath,
            new[] { "SampleOptions.CyclicNode" });

        Assert.Empty(cycleResult.MissingTypes);
        Assert.Single(cycleResult.Keys, "CyclicNode__Name");

        var depthResult = OptionsKeyExtractor.ExtractFromAssemblyDetailed(
            SampleOptionsDllPath,
            new[] { "SampleOptions.Depth0" });

        Assert.Empty(depthResult.MissingTypes);
        Assert.Contains("Depth0__Value", depthResult.Keys);
        // Depth 8 should still be extracted
        Assert.Contains("Depth0__Next__Next__Next__Next__Next__Next__Next__Next__Value", depthResult.Keys);
        // Depth 9 exceeds MaxDepth (8) and must NOT be emitted
        Assert.DoesNotContain(depthResult.Keys, k => k.Contains("TooDeep", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OptionsKeyExtractor_handles_collections_scalar_edge_types_inheritance_and_missing_types()
    {
        var result = OptionsKeyExtractor.ExtractFromAssemblyDetailed(
            SampleOptionsDllPath,
            new[]
            {
                "SampleOptions.CollectionSettings",
                "SampleOptions.ScalarEdgeSettings",
                "SampleOptions.DerivedSettings",
                "SampleOptions.NoSuchType"
            });

        Assert.Single(result.MissingTypes, "SampleOptions.NoSuchType");

        // Collections (including getter-only List<string>)
        Assert.Contains("CollectionSettings__Tags", result.Keys);
        Assert.Contains("CollectionSettings__AllowedHosts", result.Keys);
        Assert.Contains("CollectionSettings__Headers", result.Keys);
        Assert.Contains("CollectionSettings__ReadOnlyList", result.Keys);

        // Scalar edge types
        foreach (var prop in new[]
        {
            "OptionalCount", "Mode", "OptionalMode", "Amount",
            "CreatedAt", "UpdatedAt", "StartDate", "CutoffTime",
            "InstanceId", "Timeout", "BaseUri", "ApiVersion", "BindAddress"
        })
        {
            Assert.Contains($"ScalarEdgeSettings__{prop}", result.Keys);
        }

        // Inherited properties from same-assembly base class (including override inheriting base setter)
        Assert.Contains("DerivedSettings__BaseKey", result.Keys);
        Assert.Contains("DerivedSettings__DerivedKey", result.Keys);
        Assert.Contains("DerivedSettings__OverriddenKey", result.Keys);
    }

    // -----------------------------------------------------------------------
    // ContractValidator
    // -----------------------------------------------------------------------

    [Fact]
    public void ContractValidator_validates_profile_scoped_compose_services_and_unknown_profiles()
    {
        var dir = CreateTempDir();
        File.WriteAllText(
            Path.Combine(dir, "compose.yml"),
            "services:\n" +
            "  api:\n" +
            "    image: alpine\n" +
            "  worker:\n" +
            "    image: alpine\n" +
            "    profiles:\n" +
            "      - worker\n");
        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "project:\n" +
            "  compose: compose.yml\n" +
            "profiles:\n" +
            "  default: []\n" +
            "  worker:\n" +
            "    - worker\n" +
            "rules:\n" +
            "  services:\n" +
            "    required:\n" +
            "      - api\n");

        // Passing --profile worker validates worker (active in compose) -> green
        var okReport = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml",
            Profiles = new[] { "worker" }
        });
        Assert.False(okReport.HasErrors, ReportFormatter.FormatText(okReport));

        // Unknown profile emits PROFILE_UNKNOWN
        var unknownReport = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml",
            Profiles = new[] { "ghost" }
        });
        Assert.Contains(unknownReport.Findings, f => f.Code == FindingCodes.ProfileUnknown && f.Message.Contains("ghost"));
    }

    [Fact]
    public void ContractValidator_falls_back_to_composecontract_yml_in_contract_directory()
    {
        var dir = CreateTempDir();
        var sub = Path.Combine(dir, "svc");
        Directory.CreateDirectory(sub);

        File.WriteAllText(Path.Combine(sub, "appsettings.json"), """{"App":{"Name":"demo"}}""");
        File.WriteAllText(
            Path.Combine(sub, "composecontract.yml"),
            "version: 1\n" +
            "project: {}\n" +
            "config:\n" +
            "  file: appsettings.json\n" +
            "rules:\n" +
            "  config:\n" +
            "    required:\n" +
            "      - App:Name\n");

        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = Path.Combine("svc", "stackcontract.yml")
        });

        Assert.False(report.HasErrors, ReportFormatter.FormatText(report));
        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.ContractInvalid);
    }

    [Fact]
    public void ContractValidator_rejects_path_traversal_across_compose_env_config_options_and_environment()
    {
        var dir = CreateTempDir();
        var sub = Path.Combine(dir, "app");
        Directory.CreateDirectory(sub);

        File.WriteAllText(
            Path.Combine(sub, "stackcontract.yml"),
            "version: 1\n" +
            "project:\n" +
            "  compose: ../outside-compose.yml\n" +
            "env:\n" +
            "  example: ../.env.example\n" +
            "  local: ../.env\n" +
            "config:\n" +
            "  file: ../appsettings.json\n" +
            "rules:\n" +
            "  services:\n" +
            "    required: [api]\n" +
            "  env:\n" +
            "    required: [FOO]\n" +
            "  config:\n" +
            "    required: [App:Key]\n" +
            "  options:\n" +
            "    assemblies: [../escape.dll]\n");

        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = Path.Combine("app", "stackcontract.yml")
        });

        Assert.Contains(report.Findings, f => f.Code == FindingCodes.ComposeParse && f.Message.Contains("escapes", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.ContractInvalid && f.Message.Contains("example", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.ContractInvalid && f.Message.Contains("Local env", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.ConfigParse && f.Message.Contains("escapes", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.OptionsReflection && f.Message.Contains("escapes", StringComparison.OrdinalIgnoreCase));

        // Invalid environment name with traversal/separator
        File.WriteAllText(Path.Combine(sub, "appsettings.json"), """{"App":{"Key":"v"}}""");
        File.WriteAllText(
            Path.Combine(sub, "stackcontract.yml"),
            "version: 1\n" +
            "project: {}\n" +
            "config:\n" +
            "  file: appsettings.json\n" +
            "rules:\n" +
            "  config:\n" +
            "    required: [App:Key]\n");

        var badEnvReport = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = Path.Combine("app", "stackcontract.yml"),
            Environment = "../Prod"
        });
        Assert.Contains(badEnvReport.Findings, f => f.Code == FindingCodes.ConfigParse && f.Message.Contains("Invalid environment name"));
    }

    [Fact]
    public void ContractValidator_overlay_parse_error_blames_overlay_file_and_missing_base_with_optional_only_warns()
    {
        var dir = CreateTempDir();
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), """{"App":{"Key":"v"}}""");
        File.WriteAllText(Path.Combine(dir, "appsettings.Development.json"), "{ invalid json");
        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "project: {}\n" +
            "config:\n" +
            "  file: appsettings.json\n" +
            "rules:\n" +
            "  config:\n" +
            "    required: [App:Key]\n");

        var overlayErrReport = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml",
            Environment = "Development"
        });
        var parseFinding = Assert.Single(overlayErrReport.Findings, f => f.Code == FindingCodes.ConfigParse);
        Assert.Contains("appsettings.Development.json", parseFinding.Path);
        Assert.Contains("appsettings.Development.json", parseFinding.Message);

        // Missing base appsettings.json with optional-only rules emits CONFIG_PATH_OPTIONAL_MISSING
        var dir2 = CreateTempDir();
        File.WriteAllText(
            Path.Combine(dir2, "stackcontract.yml"),
            "version: 1\n" +
            "project: {}\n" +
            "config:\n" +
            "  file: appsettings.json\n" +
            "rules:\n" +
            "  config:\n" +
            "    required: []\n" +
            "    optional: [FeatureFlags:EnableBeta]\n");

        var optionalOnlyReport = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir2,
            ContractPath = "stackcontract.yml"
        });
        Assert.DoesNotContain(optionalOnlyReport.Findings, f => f.Code == FindingCodes.ConfigParse);
        var optFinding = Assert.Single(optionalOnlyReport.Findings, f => f.Code == FindingCodes.ConfigPathOptionalMissing);
        Assert.Equal(Severity.Warn, optFinding.Severity);
        Assert.False(optionalOnlyReport.HasErrors);
    }

    // -----------------------------------------------------------------------
    // InitService
    // -----------------------------------------------------------------------

    [Fact]
    public void InitService_falls_back_to_docker_compose_yml_routes_profiled_services_and_merges_appsettings_environment()
    {
        var dir = CreateTempDir();
        File.WriteAllText(
            Path.Combine(dir, "docker-compose.yml"),
            "services:\n" +
            "  api:\n" +
            "    image: alpine\n" +
            "    environment:\n" +
            "      - API_KEY=dev\n" +
            "  worker:\n" +
            "    image: alpine\n" +
            "    profiles:\n" +
            "      - worker\n");
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), """{"Logging":{"LogLevel":{"Default":"Information"}}}""");
        File.WriteAllText(Path.Combine(dir, "appsettings.Development.json"), """{"FeatureFlags":{"EnableBeta":true}}""");

        var doc = new InitService().Create(dir, composePath: null, environment: "Development");

        Assert.Equal("docker-compose.yml", doc.Project.Compose);
        Assert.Contains("api", doc.Rules.Services.Required);
        Assert.DoesNotContain("worker", doc.Rules.Services.Required);
        Assert.True(doc.Profiles.ContainsKey("worker"));
        Assert.Contains("worker", doc.Profiles["worker"]);
        Assert.Contains("API_KEY", doc.Rules.Env.Required);

        Assert.NotNull(doc.Config);
        Assert.Equal("appsettings.json", doc.Config!.File);
        Assert.Equal("Development", doc.Config.Environment);
        Assert.Contains("Logging:LogLevel:Default", doc.Rules.Config.Optional);
        Assert.Contains("FeatureFlags:EnableBeta", doc.Rules.Config.Optional);
    }

    // -----------------------------------------------------------------------
    // AppSettingsParser
    // -----------------------------------------------------------------------

    [Fact]
    public void AppSettingsParser_allows_json_comments_and_trailing_commas()
    {
        const string json = """
        {
          // line comment
          "ConnectionStrings": {
            /* block comment */
            "Default": "Host=localhost",
          },
          "Logging": {
            "LogLevel": {
              "Default": "Information",
            },
          },
        }
        """;

        var parsed = AppSettingsParser.Parse(json);

        Assert.Contains("ConnectionStrings:Default", parsed.Paths);
        Assert.Contains("Logging:LogLevel:Default", parsed.Paths);
        Assert.Equal(2, parsed.Paths.Count);
    }

    [Fact]
    public void AppSettingsParser_skips_null_empty_whitespace_and_empty_array_values()
    {
        const string json = """
        {
          "NullVal": null,
          "EmptyStr": "",
          "WhitespaceStr": "   \t  ",
          "EmptyArr": [],
          "EmptyObj": {},
          "ArrayOfEmpties": ["", "  ", null],
          "Nested": {
            "Blank": "",
            "Valid": "ok"
          },
          "FalseBool": false,
          "ZeroNum": 0,
          "ValidArr": ["item"]
        }
        """;

        var parsed = AppSettingsParser.Parse(json);

        Assert.DoesNotContain("NullVal", parsed.Paths);
        Assert.DoesNotContain("EmptyStr", parsed.Paths);
        Assert.DoesNotContain("WhitespaceStr", parsed.Paths);
        Assert.DoesNotContain("EmptyArr", parsed.Paths);
        Assert.DoesNotContain("EmptyObj", parsed.Paths);
        Assert.DoesNotContain("ArrayOfEmpties", parsed.Paths);
        Assert.DoesNotContain("Nested:Blank", parsed.Paths);

        Assert.Contains("Nested:Valid", parsed.Paths);
        Assert.Contains("FalseBool", parsed.Paths);
        Assert.Contains("ZeroNum", parsed.Paths);
        Assert.Contains("ValidArr", parsed.Paths);
        Assert.Equal(4, parsed.Paths.Count);
    }

    [Theory]
    [InlineData("\"\"", true)]
    [InlineData("null", true)]
    [InlineData("\"y\"", false)]
    public void Environment_overlay_that_blanks_a_required_value_is_reported(string overlayValue, bool missing)
    {
        var dir = CreateTempDir();
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), """{"Db":{"Conn":"x"},"Tags":["a"]}""");
        // An empty list does not clear the base list in .NET configuration, so Tags must still pass.
        File.WriteAllText(
            Path.Combine(dir, "appsettings.Development.json"),
            "{\"Db\":{\"Conn\":" + overlayValue + "},\"Tags\":[]}");
        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\nrules:\n  config:\n    required: [\"Db:Conn\", Tags]\n");

        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml",
            Environment = "Development"
        });

        if (missing)
            Assert.Contains("Db:Conn", Assert.Single(report.Findings).Message);
        else
            Assert.Empty(report.Findings);
    }

    [Fact]
    public void ContractValidator_treats_empty_null_and_empty_array_appsettings_as_missing()
    {
        var dir = CreateTempDir();
        File.WriteAllText(
            Path.Combine(dir, "appsettings.json"),
            """{"Db":{"Conn":""},"Cache":{"Host":"   "},"Auth":{"Key":null},"Tags":[]}""");
        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "project: {}\n" +
            "config:\n" +
            "  file: appsettings.json\n" +
            "rules:\n" +
            "  config:\n" +
            "    required:\n" +
            "      - Db:Conn\n" +
            "      - Cache:Host\n" +
            "      - Auth:Key\n" +
            "      - Tags\n");

        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });

        Assert.Equal(4, report.Findings.Count(f => f.Code == FindingCodes.ConfigPathMissing));
        Assert.True(report.HasErrors);
    }

    [Fact]
    public void ContractValidator_rejects_unknown_yaml_key_and_unknown_severity_with_CONTRACT_INVALID()
    {
        var dir = CreateTempDir();
        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "sevirty:\n" +
            "  missing_service: warn\n");

        var unknownKeyReport = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });
        var unknownKeyFinding = Assert.Single(unknownKeyReport.Findings, f => f.Code == FindingCodes.ContractInvalid);
        Assert.Contains("sevirty", unknownKeyFinding.Message);

        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "rules:\n" +
            "  service:\n" +
            "    required: [api]\n");

        var nestedTypoReport = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });
        var nestedTypoFinding = Assert.Single(nestedTypoReport.Findings, f => f.Code == FindingCodes.ContractInvalid);
        Assert.Contains("service", nestedTypoFinding.Message);

        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "severity:\n" +
            "  missing_service: fatal\n");

        var badSeverityReport = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });
        var badSeverityFinding = Assert.Single(badSeverityReport.Findings, f => f.Code == FindingCodes.ContractInvalid);
        Assert.Contains("fatal", badSeverityFinding.Message);
    }

    [Fact]
    public void ContractValidator_missing_declared_override_emits_COMPOSE_PARSE_error()
    {
        var dir = CreateTempDir();
        File.WriteAllText(Path.Combine(dir, "compose.yml"), "services:\n  api:\n    image: alpine\n");
        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "project:\n" +
            "  compose: compose.yml\n" +
            "  override: compose.override.yml\n" +
            "rules:\n" +
            "  services:\n" +
            "    required: [api]\n");

        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });

        var finding = Assert.Single(report.Findings, f => f.Code == FindingCodes.ComposeParse);
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Contains("compose.override.yml", finding.Message);
        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.SvcMissing);
    }

    [Fact]
    public void ComposeParser_enforces_nesting_depth_limit()
    {
        var deep = string.Concat(Enumerable.Repeat("[", 70)) + "1" + string.Concat(Enumerable.Repeat("]", 70));
        var yaml = "services:\n  api:\n    environment: " + deep + "\n";

        var ex = Assert.Throws<InvalidOperationException>(() => ComposeParser.Parse(yaml));
        Assert.Contains("nesting depth", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // -----------------------------------------------------------------------
    // ComposeParser & ComposeModel
    // -----------------------------------------------------------------------

    [Fact]
    public void ComposeParser_supports_yaml_anchor_merge_empty_service_body_and_env_profile_shapes()
    {
        const string yaml = """
        x-common: &common
          environment:
            COMMON_KEY: val
          profiles:
            - shared
        services:
          api:
            <<: *common
          worker:
          listsvc:
            environment:
              - =ignored-empty-key
              - FOO=bar
              - BAZ
            profiles: single-profile
        """;

        var parsed = ComposeParser.Parse(yaml);

        Assert.True(parsed.Services.ContainsKey("api"));
        Assert.Contains("COMMON_KEY", parsed.Services["api"].GetEnvKeys());
        Assert.Contains("shared", parsed.Services["api"].GetProfiles());

        // Empty service body (worker:) must still be present
        Assert.True(parsed.Services.ContainsKey("worker"));
        Assert.Empty(parsed.Services["worker"].GetEnvKeys());

        // List environment ignores "=val" and extracts both KEY=val and bare KEY; scalar profile supported
        var listSvc = parsed.Services["listsvc"];
        var envKeys = listSvc.GetEnvKeys();
        Assert.Contains("FOO", envKeys);
        Assert.Contains("BAZ", envKeys);
        Assert.Equal(2, envKeys.Count);
        Assert.Single(listSvc.GetProfiles(), "single-profile");
    }

    // -----------------------------------------------------------------------
    // EnvParser
    // -----------------------------------------------------------------------

    [Fact]
    public void EnvParser_strips_bom_skips_multiline_quoted_values_rejects_invalid_keys_and_parses_export()
    {
        const string content =
            "\uFEFFFIRST_KEY=val1\n" +
            "export EXPORTED_KEY=val2\n" +
            "EXPORT   UPPER_EXPORT=val3\n" +
            "DOUBLE_MULTI=\"line1\n" +
            "FAKE_INSIDE_DOUBLE=should-not-parse\n" +
            "line3\"\n" +
            "SINGLE_MULTI='line1\n" +
            "FAKE_INSIDE_SINGLE=should-not-parse\n" +
            "line3'\n" +
            "123INVALID=nope\n" +
            "not valid=nope\n" +
            "=emptykey\n" +
            "AFTER_KEY=ok\n";

        var parsed = EnvParser.Parse(content);

        Assert.Contains("FIRST_KEY", parsed.Keys);
        Assert.Contains("EXPORTED_KEY", parsed.Keys);
        Assert.Contains("UPPER_EXPORT", parsed.Keys);
        Assert.Contains("DOUBLE_MULTI", parsed.Keys);
        Assert.Contains("SINGLE_MULTI", parsed.Keys);
        Assert.Contains("AFTER_KEY", parsed.Keys);

        Assert.DoesNotContain("FAKE_INSIDE_DOUBLE", parsed.Keys);
        Assert.DoesNotContain("FAKE_INSIDE_SINGLE", parsed.Keys);
        Assert.DoesNotContain("123INVALID", parsed.Keys);
        Assert.DoesNotContain("not valid", parsed.Keys);
        Assert.DoesNotContain("", parsed.Keys);
        Assert.Equal(6, parsed.Keys.Count);
    }

    // -----------------------------------------------------------------------
    // ContractLoader, SeverityParser, ReportFormatter
    // -----------------------------------------------------------------------

    [Fact]
    public void ContractLoader_coalesces_null_sections_uses_case_insensitive_profiles_and_enforces_size_cap()
    {
        const string yaml = """
        version: 0
        project:
        env:
        profiles:
          Worker:
            - worker
        rules:
        severity:
        """;

        var doc = ContractLoader.Deserialize(yaml);

        Assert.Equal(1, doc.Version);
        Assert.NotNull(doc.Project);
        Assert.NotNull(doc.Env);
        Assert.Equal(".env.example", doc.Env.Example);
        Assert.NotNull(doc.Rules);
        Assert.NotNull(doc.Rules.Services);
        Assert.NotNull(doc.Rules.Env);
        Assert.NotNull(doc.Rules.Config);
        Assert.NotNull(doc.Rules.Options);
        Assert.NotNull(doc.Severity);

        // Case-insensitive Profiles + default always ensured
        Assert.True(doc.Profiles.ContainsKey("default"));
        Assert.True(doc.Profiles.ContainsKey("worker"));
        Assert.Contains("worker", doc.Profiles["WORKER"]);

        // Size cap (> 2 MiB)
        var oversized = new string('a', (2 * 1024 * 1024) + 1);
        Assert.Throws<InvalidOperationException>(() => ContractLoader.Deserialize(oversized));
    }

    [Fact]
    public void SeverityParser_parses_known_values_falls_back_for_blank_and_rejects_unknown()
    {
        Assert.Equal(Severity.Error, SeverityParser.Parse("error", Severity.Info));
        Assert.Equal(Severity.Error, SeverityParser.Parse("  ERROR  ", Severity.Info));
        Assert.Equal(Severity.Warn, SeverityParser.Parse("warn", Severity.Error));
        Assert.Equal(Severity.Warn, SeverityParser.Parse("Warning", Severity.Error));
        Assert.Equal(Severity.Info, SeverityParser.Parse("INFO", Severity.Error));
        Assert.Equal(Severity.Warn, SeverityParser.Parse(null, Severity.Warn));
        Assert.Equal(Severity.Info, SeverityParser.Parse("   ", Severity.Info));
        var ex = Assert.Throws<InvalidOperationException>(() => SeverityParser.Parse("bogus", Severity.Error));
        Assert.Contains("bogus", ex.Message);
    }

    [Fact]
    public void ReportFormatter_orders_text_findings_by_severity_then_code_and_formats_json()
    {
        var empty = new ValidationReport();
        Assert.Equal("OK — no findings.\n", ReportFormatter.FormatText(empty));

        var report = new ValidationReport();
        report.Findings.Add(new Finding("Z_INFO", Severity.Info, "info msg", "p1"));
        report.Findings.Add(new Finding("B_ERR", Severity.Error, "err b", "p2"));
        report.Findings.Add(new Finding("A_WARN", Severity.Warn, "warn a", "p3"));
        report.Findings.Add(new Finding("A_ERR", Severity.Error, "err a", "p4"));

        var text = ReportFormatter.FormatText(report);
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.Equal("ERROR A_ERR: err a", lines[0]);
        Assert.Equal("ERROR B_ERR: err b", lines[1]);
        Assert.Equal("WARN A_WARN: warn a", lines[2]);
        Assert.Equal("INFO Z_INFO: info msg", lines[3]);

        var json = ReportFormatter.FormatJson(report);
        using var parsed = JsonDocument.Parse(json);
        Assert.False(parsed.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(4, parsed.RootElement.GetProperty("findings").GetArrayLength());
    }
}
