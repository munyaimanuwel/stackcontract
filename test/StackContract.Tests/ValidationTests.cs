using StackContract.AppSettings;
using StackContract.Core;
using StackContract.Engine;
using StackContract.Env;
using Xunit;

namespace StackContract.Tests;

public class ValidationTests : IDisposable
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
        var dir = Path.Combine(Path.GetTempPath(), "sc-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static void CopyFixture(string name, string dest)
    {
        var src = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        Assert.True(Directory.Exists(src), $"Fixture directory not found at '{src}'.");
        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file);
            var target = Path.Combine(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    [Fact]
    public void Missing_required_service_returns_SVC_MISSING()
    {
        var dir = CreateTempDir();
        CopyFixture("missing-service", dir);
        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.SvcMissing && f.Severity == Severity.Error);
        Assert.True(report.HasErrors);
    }

    [Fact]
    public void Missing_required_env_in_example_returns_ENV_REQUIRED_MISSING()
    {
        var dir = CreateTempDir();
        CopyFixture("missing-env", dir);
        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.EnvRequiredMissing);
        Assert.True(report.HasErrors);
    }

    [Fact]
    public void Local_env_values_never_appear_in_reports()
    {
        var dir = CreateTempDir();
        CopyFixture("override", dir);

        // Require an additional missing key and introduce an unknown key + multi-line secret value
        // so findings are actually generated and formatted while real secrets exist on disk.
        var contractPath = Path.Combine(dir, "stackcontract.yml");
        var contractYaml = File.ReadAllText(contractPath)
            .Replace(
                "required: [ASPNETCORE_ENVIRONMENT, ConnectionStrings__Default]",
                "required: [ASPNETCORE_ENVIRONMENT, ConnectionStrings__Default, MISSING_REQUIRED_KEY]");
        File.WriteAllText(contractPath, contractYaml);

        File.WriteAllText(
            Path.Combine(dir, ".env.example"),
            "ASPNETCORE_ENVIRONMENT=Development\n" +
            "ConnectionStrings__Default=Host=localhost;Password=s3cret-example-value\n" +
            "UNDOCUMENTED_SECRET_KEY=s3cret-unknown-value\n");

        File.WriteAllText(
            Path.Combine(dir, ".env"),
            "ASPNETCORE_ENVIRONMENT=Development\n" +
            "ConnectionStrings__Default=Host=localhost;Password=s3cret-local-password\n" +
            "PRIVATE_KEY=\"-----BEGIN SECRET-----\nSUPER_SECRET_MULTILINE_TOKEN=never-leak-this\n-----END SECRET-----\"\n");

        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });

        Assert.NotEmpty(report.Findings);
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.EnvRequiredMissing && f.Message.Contains("MISSING_REQUIRED_KEY"));
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.EnvExampleUnknown && f.Message.Contains("UNDOCUMENTED_SECRET_KEY"));

        var text = ReportFormatter.FormatText(report);
        var json = ReportFormatter.FormatJson(report);

        foreach (var forbidden in new[]
        {
            "s3cret",
            "Password=",
            "BEGIN SECRET",
            "SUPER_SECRET_MULTILINE_TOKEN",
            "never-leak-this"
        })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Profile_worker_service_absent_without_flag()
    {
        var dir = CreateTempDir();
        CopyFixture("profiles", dir);
        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.SvcMissing && f.Message.Contains("worker"));
    }

    [Fact]
    public void Profile_worker_service_present_with_flag()
    {
        var dir = CreateTempDir();
        CopyFixture("profiles", dir);
        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml",
            Profiles = new[] { "default", "worker" }
        });
        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.SvcMissing);
    }

    [Fact]
    public void Override_merges_service_env_keys_and_services()
    {
        var dir = CreateTempDir();
        CopyFixture("override", dir);
        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });
        Assert.False(report.HasErrors, ReportFormatter.FormatText(report));
    }

    [Fact]
    public void Init_writes_valid_contract_from_compose()
    {
        var dir = CreateTempDir();
        CopyFixture("override", dir);
        File.Delete(Path.Combine(dir, "stackcontract.yml"));
        var doc = new InitService().Create(dir, "compose.yml", "compose.override.yml");
        var path = Path.Combine(dir, "stackcontract.yml");
        ContractLoader.Save(path, doc);
        Assert.True(File.Exists(path));
        var loaded = ContractLoader.Load(path);
        Assert.Equal(1, loaded.Version);
        Assert.Contains("api", loaded.Rules.Services.Required);
        Assert.Contains("db", loaded.Rules.Services.Required);
    }

    [Fact]
    public void Env_parser_keeps_keys_only()
    {
        var env = EnvParser.Parse("FOO=bar\n# c\nBAZ=super-secret\n");
        Assert.Contains("FOO", env.Keys);
        Assert.Contains("BAZ", env.Keys);
        Assert.Equal(2, env.Keys.Count);
    }

    [Fact]
    public void Missing_required_config_path_returns_CONFIG_PATH_MISSING()
    {
        var dir = CreateTempDir();
        CopyFixture("missing-config", dir);
        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml"
        });
        Assert.Contains(report.Findings, f => f.Code == FindingCodes.ConfigPathMissing && f.Severity == Severity.Error);
        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.ComposeParse || f.Code == FindingCodes.SvcMissing);
        Assert.True(report.HasErrors);
    }

    [Fact]
    public void Appsettings_environment_overlay_satisfies_required_paths_without_compose()
    {
        var dir = CreateTempDir();
        CopyFixture("appsettings-ok", dir);
        var report = new ContractValidator().Validate(new ValidationOptions
        {
            WorkingDirectory = dir,
            ContractPath = "stackcontract.yml",
            Environment = "Development"
        });
        Assert.False(report.HasErrors, ReportFormatter.FormatText(report));
        Assert.DoesNotContain(report.Findings, f => f.Code == FindingCodes.ComposeParse || f.Code == FindingCodes.SvcMissing);
    }

    [Fact]
    public void AppSettings_parser_keeps_paths_only_not_values()
    {
        var file = AppSettingsParser.Parse("""{"ConnectionStrings":{"Default":"Host=localhost;Password=s3cret"}}""");
        Assert.Contains("ConnectionStrings:Default", file.Paths);
        Assert.DoesNotContain("s3cret", string.Join(',', file.Paths));
    }

    [Fact]
    public void ConfigPath_normalize_accepts_double_underscore_alias()
    {
        Assert.Equal("ConnectionStrings:Default", ConfigPath.Normalize("ConnectionStrings__Default"));
    }
}
