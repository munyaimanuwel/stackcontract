using System.Diagnostics;
using System.Text.Json;
using StackContract.Cli;
using StackContract.Core;
using Xunit;

namespace StackContract.Tests;

public class CliTests : IDisposable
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
        var dir = Path.Combine(Path.GetTempPath(), "sc-cli-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(string[] args, string? cwd = null)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = CliApp.Run(args, stdout, stderr, cwd);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void Version_command_and_flag_print_expected_version_and_return_0()
    {
        var (code1, out1, err1) = RunCli(new[] { "version" });
        Assert.Equal(0, code1);
        Assert.Equal("stackcontract 0.2.0", out1.Trim());
        Assert.Equal(string.Empty, err1);

        var (code2, out2, err2) = RunCli(new[] { "--version" });
        Assert.Equal(0, code2);
        Assert.Equal("stackcontract 0.2.0", out2.Trim());
        Assert.Equal(string.Empty, err2);
    }

    [Fact]
    public void Validate_returns_0_for_clean_and_warnings_and_1_for_errors_or_strict_warnings()
    {
        var dir = CreateTempDir();
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), """{"ConnectionStrings":{"Default":"Host=localhost"}}""");
        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "project: {}\n" +
            "config:\n" +
            "  file: appsettings.json\n" +
            "rules:\n" +
            "  config:\n" +
            "    required:\n" +
            "      - ConnectionStrings:Default\n" +
            "    optional: []\n");

        // Clean -> 0
        var clean = RunCli(new[] { "validate" }, dir);
        Assert.Equal(0, clean.ExitCode);
        Assert.Contains("OK", clean.StdOut);

        // Warning only (missing optional key) -> 0 non-strict, 1 under --strict
        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "project: {}\n" +
            "config:\n" +
            "  file: appsettings.json\n" +
            "rules:\n" +
            "  config:\n" +
            "    required:\n" +
            "      - ConnectionStrings:Default\n" +
            "    optional:\n" +
            "      - FeatureFlags:EnableBeta\n");

        var warn = RunCli(new[] { "validate" }, dir);
        Assert.Equal(0, warn.ExitCode);
        Assert.Contains("WARN CONFIG_PATH_OPTIONAL_MISSING", warn.StdOut);

        var strictWarn = RunCli(new[] { "validate", "--strict" }, dir);
        Assert.Equal(1, strictWarn.ExitCode);
        Assert.Contains("ERROR CONFIG_PATH_OPTIONAL_MISSING", strictWarn.StdOut);

        // Error (missing required key) -> 1
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), "{}");
        var err = RunCli(new[] { "validate" }, dir);
        Assert.Equal(1, err.ExitCode);
        Assert.Contains("ERROR CONFIG_PATH_MISSING", err.StdOut);
    }

    [Fact]
    public void Validate_returns_2_on_missing_or_invalid_contract_invalid_format_or_unknown_flag()
    {
        var dir = CreateTempDir();

        // Missing contract -> CONTRACT_INVALID -> exit 2
        var missing = RunCli(new[] { "validate" }, dir);
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains(FindingCodes.ContractInvalid, missing.StdOut);

        // Invalid YAML contract -> CONTRACT_INVALID -> exit 2
        File.WriteAllText(Path.Combine(dir, "stackcontract.yml"), "version: [not: valid: yaml");
        var invalid = RunCli(new[] { "validate" }, dir);
        Assert.Equal(2, invalid.ExitCode);
        Assert.Contains(FindingCodes.ContractInvalid, invalid.StdOut);

        // Invalid --format yaml -> exit 2
        var badFormat = RunCli(new[] { "validate", "--format", "yaml" }, dir);
        Assert.Equal(2, badFormat.ExitCode);
        Assert.Contains("Invalid value 'yaml' for '--format'", badFormat.StdErr);

        // Unknown flag -> exit 2
        var badFlag = RunCli(new[] { "validate", "--unknown-flag" }, dir);
        Assert.Equal(2, badFlag.ExitCode);
        Assert.Contains("Unknown option", badFlag.StdErr);
    }

    [Fact]
    public void Validate_format_json_outputs_valid_json_schema()
    {
        var dir = CreateTempDir();
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), "{}");
        File.WriteAllText(
            Path.Combine(dir, "stackcontract.yml"),
            "version: 1\n" +
            "project: {}\n" +
            "config:\n" +
            "  file: appsettings.json\n" +
            "rules:\n" +
            "  config:\n" +
            "    required:\n" +
            "      - ConnectionStrings:Default\n");

        var (code, stdout, stderr) = RunCli(new[] { "validate", "--format", "json" }, dir);

        Assert.Equal(1, code);
        Assert.Equal(string.Empty, stderr);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        var findings = root.GetProperty("findings");
        Assert.Equal(JsonValueKind.Array, findings.ValueKind);
        Assert.True(findings.GetArrayLength() >= 1);

        var first = findings[0];
        Assert.Equal(FindingCodes.ConfigPathMissing, first.GetProperty("code").GetString());
        Assert.Equal("error", first.GetProperty("severity").GetString());
        Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("message").GetString()));
        Assert.Equal("appsettings.json", first.GetProperty("path").GetString());
    }

    [Fact]
    public void Validate_resolves_cli_env_flags_from_working_directory_and_fails_on_missing_explicit_env_local()
    {
        var dir = CreateTempDir();
        var sub = Path.Combine(dir, "sub");
        Directory.CreateDirectory(sub);

        File.WriteAllText(
            Path.Combine(sub, "stackcontract.yml"),
            "version: 1\n" +
            "project: {}\n" +
            "rules:\n" +
            "  env:\n" +
            "    required:\n" +
            "      - API_KEY\n");

        // Place env files in WorkingDirectory (dir), NOT in sub/.
        File.WriteAllText(Path.Combine(dir, "custom.env.example"), "API_KEY=\n");
        File.WriteAllText(Path.Combine(dir, "custom.env.local"), "API_KEY=present\n");

        var ok = RunCli(
            new[]
            {
                "validate",
                "--contract", "sub/stackcontract.yml",
                "--env-example", "custom.env.example",
                "--env-local", "custom.env.local"
            },
            dir);

        Assert.Equal(0, ok.ExitCode);
        Assert.Contains("OK", ok.StdOut);

        // Explicit --env-local that does not exist must fail (exit 1 with ENV_REQUIRED_MISSING).
        var missingLocal = RunCli(
            new[]
            {
                "validate",
                "--contract", "sub/stackcontract.yml",
                "--env-example", "custom.env.example",
                "--env-local", "does-not-exist.env"
            },
            dir);

        Assert.Equal(1, missingLocal.ExitCode);
        Assert.Contains(FindingCodes.EnvRequiredMissing, missingLocal.StdOut);
        Assert.Contains("does-not-exist.env", missingLocal.StdOut);
    }

    [Fact]
    public void Init_refuses_overwrite_without_force_overwrites_with_force_and_fails_cleanly_on_missing_explicit_inputs()
    {
        var dir = CreateTempDir();
        File.WriteAllText(Path.Combine(dir, "appsettings.json"), """{"FeatureFlags":{"EnableBeta":false}}""");

        // Initial init succeeds
        var first = RunCli(new[] { "init", "--appsettings", "appsettings.json" }, dir);
        Assert.Equal(0, first.ExitCode);
        Assert.True(File.Exists(Path.Combine(dir, "stackcontract.yml")));

        // Second init without --force refuses overwrite with exit 2
        var refuse = RunCli(new[] { "init", "--appsettings", "appsettings.json" }, dir);
        Assert.Equal(2, refuse.ExitCode);
        Assert.Contains("--force", refuse.StdErr);

        // With --force overwrites and returns 0
        var overwrite = RunCli(new[] { "init", "--appsettings", "appsettings.json", "--force" }, dir);
        Assert.Equal(0, overwrite.ExitCode);

        // Missing explicit --compose, --options, --appsettings fail cleanly with exit 2 (no crash)
        var missingCompose = RunCli(new[] { "init", "--compose", "no-such-compose.yml", "--force" }, dir);
        Assert.Equal(2, missingCompose.ExitCode);
        Assert.Contains("no-such-compose.yml", missingCompose.StdErr);

        var missingOptions = RunCli(new[] { "init", "--options", "no-such.dll", "--force" }, dir);
        Assert.Equal(2, missingOptions.ExitCode);
        Assert.Contains("no-such.dll", missingOptions.StdErr);

        var missingAppSettings = RunCli(new[] { "init", "--appsettings", "no-such.json", "--force" }, dir);
        Assert.Equal(2, missingAppSettings.ExitCode);
        Assert.Contains("no-such.json", missingAppSettings.StdErr);
    }

    [Fact]
    public void Init_with_broken_compose_yaml_fails_with_exit_2_without_writing_contract()
    {
        var dir = CreateTempDir();
        File.WriteAllText(Path.Combine(dir, "compose.yml"), "services: [unclosed: yaml");

        var result = RunCli(new[] { "init", "--compose", "compose.yml" }, dir);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("compose.yml", result.StdErr);
        Assert.False(File.Exists(Path.Combine(dir, "stackcontract.yml")));
    }

    [Fact]
    public void Init_with_missing_override_fails_with_exit_2_without_writing_contract()
    {
        var dir = CreateTempDir();
        File.WriteAllText(Path.Combine(dir, "compose.yml"), "services:\n  api:\n    image: alpine\n");

        var result = RunCli(new[] { "init", "--compose", "compose.yml", "--override", "compose.overide.yml" }, dir);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("compose.overide.yml", result.StdErr);
        Assert.False(File.Exists(Path.Combine(dir, "stackcontract.yml")));
    }

    [Fact]
    public void Cli_subprocess_smoke_test_prints_version_and_exits_0()
    {
        var cliDll = Path.Combine(AppContext.BaseDirectory, "StackContract.Cli.dll");
        Assert.True(File.Exists(cliDll), $"Expected StackContract.Cli.dll at '{cliDll}'.");

        var psi = new ProcessStartInfo("dotnet", $"\"{cliDll}\" version")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        Assert.True(proc.WaitForExit(15_000), "CLI subprocess timed out.");

        Assert.Equal(0, proc.ExitCode);
        Assert.Equal("stackcontract 0.2.0", stdout.Trim());
        Assert.Equal(string.Empty, stderr);
    }
}
