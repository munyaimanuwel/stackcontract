using System.Reflection;
using StackContract.Cli;
using StackContract.Core;
using StackContract.Engine;

return CliApp.Run(args, Console.Out, Console.Error);

namespace StackContract.Cli
{
    public static class CliApp
    {
        public static int Run(string[] args, TextWriter stdout, TextWriter stderr, string? workingDirectory = null)
        {
            if (args.Length == 0)
            {
                WriteRootHelp(stderr);
                return 2;
            }

            var cmd = args[0];
            if (IsHelpFlag(cmd))
            {
                WriteRootHelp(stdout);
                return 0;
            }

            if (string.Equals(cmd, "--version", StringComparison.OrdinalIgnoreCase))
            {
                stdout.WriteLine($"stackcontract {GetVersion()}");
                return 0;
            }

            var rest = args.AsSpan(1);
            return cmd.ToLowerInvariant() switch
            {
                "init" => RunInit(rest, stdout, stderr, workingDirectory),
                "validate" => RunValidate(rest, stdout, stderr, workingDirectory),
                "version" => RunVersion(rest, stdout, stderr),
                _ => Fail(stderr, $"Unknown command '{cmd}'. Run 'stackcontract --help' for usage.")
            };
        }

        private static int RunInit(ReadOnlySpan<string> args, TextWriter stdout, TextWriter stderr, string? workingDirectory)
        {
            string? compose = null;
            string? ov = null;
            string? optionsAsm = null;
            string? appsettings = null;
            string? env = null;
            var force = false;

            for (var i = 0; i < args.Length; i++)
            {
                var token = args[i];
                if (IsHelpFlag(token))
                {
                    WriteInitHelp(stdout);
                    return 0;
                }

                if (TryMatchOption(args, ref i, "--compose", out var composeVal, out var err))
                {
                    if (err is not null) return Fail(stderr, err);
                    compose = composeVal;
                }
                else if (TryMatchOption(args, ref i, "--override", out var ovVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    ov = ovVal;
                }
                else if (TryMatchOption(args, ref i, "--options", out var optVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    optionsAsm = optVal;
                }
                else if (TryMatchOption(args, ref i, "--appsettings", out var appVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    appsettings = appVal;
                }
                else if (TryMatchOption(args, ref i, "--environment", out var envVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    env = envVal;
                }
                else if (TryMatchBoolFlag(token, "--force", out var forceVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    force = forceVal;
                }
                else
                {
                    return Fail(stderr, $"Unknown option or argument '{token}'. Run 'stackcontract init --help' for usage.");
                }
            }

            try
            {
                var cwd = workingDirectory ?? Directory.GetCurrentDirectory();
                var outPath = Path.Combine(cwd, "stackcontract.yml");
                if (File.Exists(outPath) && !force)
                {
                    stderr.WriteLine("stackcontract.yml already exists (use --force).");
                    return 2;
                }

                var doc = new InitService().Create(cwd, compose, ov, optionsAsm, appsettings, env);
                ContractLoader.Save(outPath, doc);
                stdout.WriteLine($"Wrote {outPath}");
                return 0;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(ex.Message);
                return 2;
            }
        }

        private static int RunValidate(ReadOnlySpan<string> args, TextWriter stdout, TextWriter stderr, string? workingDirectory)
        {
            var contract = "stackcontract.yml";
            var profiles = new List<string>();
            string? envExample = null;
            string? envLocal = null;
            string? environment = null;
            var format = "text";
            var strict = false;

            for (var i = 0; i < args.Length; i++)
            {
                var token = args[i];
                if (IsHelpFlag(token))
                {
                    WriteValidateHelp(stdout);
                    return 0;
                }

                if (TryMatchOption(args, ref i, "--contract", out var contractVal, out var err))
                {
                    if (err is not null) return Fail(stderr, err);
                    contract = contractVal!;
                }
                else if (string.Equals(token, "--profile", StringComparison.OrdinalIgnoreCase))
                {
                    var added = 0;
                    while (i + 1 < args.Length && !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                    {
                        i++;
                        profiles.Add(args[i]);
                        added++;
                    }
                    if (added == 0)
                        return Fail(stderr, "Option '--profile' requires a value.");
                }
                else if (token.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
                {
                    var val = token["--profile=".Length..];
                    if (string.IsNullOrWhiteSpace(val))
                        return Fail(stderr, "Option '--profile' requires a value.");
                    profiles.Add(val);
                }
                else if (TryMatchOption(args, ref i, "--env-example", out var envExVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    envExample = envExVal;
                }
                else if (TryMatchOption(args, ref i, "--env-local", out var envLocVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    envLocal = envLocVal;
                }
                else if (TryMatchOption(args, ref i, "--environment", out var envVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    environment = envVal;
                }
                else if (TryMatchOption(args, ref i, "--format", out var formatVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    format = formatVal!;
                }
                else if (TryMatchBoolFlag(token, "--strict", out var strictVal, out err))
                {
                    if (err is not null) return Fail(stderr, err);
                    strict = strictVal;
                }
                else
                {
                    return Fail(stderr, $"Unknown option or argument '{token}'. Run 'stackcontract validate --help' for usage.");
                }
            }

            if (!string.Equals(format, "text", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(stderr, $"Invalid value '{format}' for '--format'. Expected 'text' or 'json'.");
            }

            try
            {
                var cwd = workingDirectory ?? Directory.GetCurrentDirectory();
                var report = new ContractValidator().Validate(new ValidationOptions
                {
                    ContractPath = contract,
                    Profiles = profiles,
                    EnvExamplePath = envExample,
                    EnvLocalPath = envLocal,
                    Environment = environment,
                    Strict = strict,
                    WorkingDirectory = cwd
                });

                stdout.Write(string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
                    ? ReportFormatter.FormatJson(report)
                    : ReportFormatter.FormatText(report));

                if (report.Findings.Any(f => f.Code == FindingCodes.ContractInvalid))
                    return 2;

                return report.HasErrors ? 1 : 0;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(ex.Message);
                return 2;
            }
        }

        private static int RunVersion(ReadOnlySpan<string> args, TextWriter stdout, TextWriter stderr)
        {
            if (args.Length == 1 && IsHelpFlag(args[0]))
            {
                stdout.WriteLine("Usage: stackcontract version");
                stdout.WriteLine("Print tool version.");
                return 0;
            }

            if (args.Length > 0)
                return Fail(stderr, $"Unknown option or argument '{args[0]}'.");

            stdout.WriteLine($"stackcontract {GetVersion()}");
            return 0;
        }

        private static bool TryMatchOption(ReadOnlySpan<string> args, ref int index, string name, out string? value, out string? error)
        {
            var token = args[index];
            value = null;
            error = null;

            if (string.Equals(token, name, StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    error = $"Option '{name}' requires a value.";
                    return true;
                }
                index++;
                value = args[index];
                return true;
            }

            if (token.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                var v = token[(name.Length + 1)..];
                if (string.IsNullOrEmpty(v))
                {
                    error = $"Option '{name}' requires a value.";
                    return true;
                }
                value = v;
                return true;
            }

            return false;
        }

        private static bool TryMatchBoolFlag(string token, string name, out bool value, out string? error)
        {
            value = false;
            error = null;

            if (string.Equals(token, name, StringComparison.OrdinalIgnoreCase))
            {
                value = true;
                return true;
            }

            if (token.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                var raw = token[(name.Length + 1)..];
                if (!bool.TryParse(raw, out value))
                    error = $"Invalid boolean value '{raw}' for '{name}'.";
                return true;
            }

            return false;
        }

        private static bool IsHelpFlag(string token) =>
            string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "-?", StringComparison.Ordinal);

        private static int Fail(TextWriter stderr, string message)
        {
            stderr.WriteLine(message);
            return 2;
        }

        private static string GetVersion()
        {
            var asm = typeof(CliApp).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }

            return asm.GetName().Version?.ToString(3) ?? "unknown";
        }

        private static void WriteRootHelp(TextWriter writer)
        {
            writer.WriteLine("StackContract — local-first stack/config contract checker");
            writer.WriteLine();
            writer.WriteLine("Usage:");
            writer.WriteLine("  stackcontract <command> [options]");
            writer.WriteLine();
            writer.WriteLine("Commands:");
            writer.WriteLine("  init       Write stackcontract.yml from compose / appsettings / options");
            writer.WriteLine("  validate   Validate compose + env + appsettings + options against contract");
            writer.WriteLine("  version    Print tool version");
            writer.WriteLine();
            writer.WriteLine("Options:");
            writer.WriteLine("  -h, --help     Show help");
            writer.WriteLine("  --version      Print tool version");
        }

        private static void WriteInitHelp(TextWriter writer)
        {
            writer.WriteLine("Usage: stackcontract init [options]");
            writer.WriteLine();
            writer.WriteLine("Options:");
            writer.WriteLine("  --compose <PATH>       Path to compose YAML");
            writer.WriteLine("  --override <PATH>      Path to compose override YAML");
            writer.WriteLine("  --options <PATH>       Path to Options assembly for reflection");
            writer.WriteLine("  --appsettings <PATH>   Path to appsettings.json");
            writer.WriteLine("  --environment <NAME>   Environment name (appsettings.{Environment}.json)");
            writer.WriteLine("  --force                Overwrite existing contract");
            writer.WriteLine("  -h, --help             Show help");
        }

        private static void WriteValidateHelp(TextWriter writer)
        {
            writer.WriteLine("Usage: stackcontract validate [options]");
            writer.WriteLine();
            writer.WriteLine("Options:");
            writer.WriteLine("  --contract <PATH>      Contract path (default: stackcontract.yml)");
            writer.WriteLine("  --profile <NAME...>    Active compose profile(s) (repeatable)");
            writer.WriteLine("  --env-example <PATH>   Override path to .env.example");
            writer.WriteLine("  --env-local <PATH>     Override path to local .env file");
            writer.WriteLine("  --environment <NAME>   Environment name (appsettings.{Environment}.json)");
            writer.WriteLine("  --format <text|json>   Output format (default: text)");
            writer.WriteLine("  --strict               Promote warnings to errors");
            writer.WriteLine("  -h, --help             Show help");
        }
    }
}
