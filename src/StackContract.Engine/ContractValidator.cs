using StackContract.AppSettings;
using StackContract.Compose;
using StackContract.Core;
using StackContract.Env;
using StackContract.Options;

namespace StackContract.Engine;

public sealed class ContractValidator
{
    private static readonly HashSet<string> EmptyPaths = new(StringComparer.OrdinalIgnoreCase);

    private sealed record LoadedEnv(
        string ExampleRel,
        bool ExampleExists,
        HashSet<string> ExampleKeys,
        HashSet<string> LocalKeys);

    private sealed record LoadedAppSettings(
        AppSettingsFile? File,
        string SourceLabel,
        bool ParseFailed);

    public ValidationReport Validate(ValidationOptions options)
    {
        var report = new ValidationReport();
        var root = options.WorkingDirectory;
        var contractPath = ResolveContractPath(root, options.ContractPath);
        ContractDocument contract;
        try
        {
            if (!File.Exists(contractPath))
            {
                report.Findings.Add(new Finding(FindingCodes.ContractInvalid, Severity.Error, $"Contract file not found: {options.ContractPath}", options.ContractPath));
                return ApplyStrict(report, options.Strict);
            }
            contract = ContractLoader.Load(contractPath);
        }
        catch (Exception ex)
        {
            report.Findings.Add(new Finding(FindingCodes.ContractInvalid, Severity.Error, $"Failed to parse contract: {ex.Message}", options.ContractPath));
            return ApplyStrict(report, options.Strict);
        }

        var contractDir = Path.GetDirectoryName(contractPath) ?? root;
        var profilesByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (profileKey, profileServices) in contract.Profiles)
        {
            if (!profilesByName.TryGetValue(profileKey, out var list))
            {
                list = new List<string>();
                profilesByName[profileKey] = list;
            }
            if (profileServices is not null)
                list.AddRange(profileServices);
        }
        var requested = options.Profiles.Count > 0 ? options.Profiles.ToList() : new List<string> { "default" };
        foreach (var p in requested)
            if (!profilesByName.ContainsKey(p) && !string.Equals(p, "default", StringComparison.OrdinalIgnoreCase))
                report.Findings.Add(new Finding(FindingCodes.ProfileUnknown, Severity.Error, $"Unknown profile '{p}'.", options.ContractPath));

        var envName = options.Environment ?? contract.Config?.Environment;
        var envNameValid = string.IsNullOrWhiteSpace(envName) || IsValidEnvironmentName(envName);
        if (!envNameValid)
        {
            var cfgLabel = contract.Config?.File ?? "appsettings.json";
            report.Findings.Add(new Finding(
                FindingCodes.ConfigParse,
                Severity.Error,
                $"Invalid environment name '{envName}': path separators and '..' are not allowed.",
                cfgLabel));
        }

        var mergedCompose = ValidateServices(contract, contractDir, root, profilesByName, requested, report);
        var loadedEnv = ValidateEnv(contract, contractDir, root, options, report);

        var hasConfigRules = contract.Rules.Config.Required.Count > 0 || contract.Rules.Config.Optional.Count > 0;
        var hasOptionsRules = contract.Rules.Options.Assemblies.Count > 0 ||
                              contract.Rules.Options.Types.Count > 0 ||
                              contract.Rules.Options.Required.Count > 0 ||
                              contract.Rules.Options.Optional.Count > 0;

        LoadedAppSettings? loadedAppSettings = null;
        if (hasConfigRules || hasOptionsRules)
        {
            loadedAppSettings = LoadAppSettings(
                contract,
                contractDir,
                root,
                options,
                report,
                emitMissingBaseAsError: contract.Rules.Config.Required.Count > 0,
                envNameValid: envNameValid);
        }

        if (hasConfigRules)
            ValidateConfig(contract, loadedAppSettings!, report);
        if (hasOptionsRules)
            ValidateOptions(contract, contractDir, root, options, loadedAppSettings, loadedEnv, mergedCompose, report);

        return ApplyStrict(report, options.Strict);
    }

    private static ComposeFile? ValidateServices(
        ContractDocument contract,
        string contractDir,
        string workspaceRoot,
        Dictionary<string, List<string>> profilesByName,
        List<string> requested,
        ValidationReport report)
    {
        var requiredServices = new List<string>();
        var seenServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in contract.Rules.Services.Required)
            if (!string.IsNullOrWhiteSpace(s) && seenServices.Add(s))
                requiredServices.Add(s);

        foreach (var p in requested)
        {
            if (profilesByName.TryGetValue(p, out var profileServices) && profileServices is not null)
            {
                foreach (var s in profileServices)
                    if (!string.IsNullOrWhiteSpace(s) && seenServices.Add(s))
                        requiredServices.Add(s);
            }
        }

        var composeInUse = requiredServices.Count > 0 ||
                           contract.Profiles.Values.Any(v => v is { Count: > 0 }) ||
                           !string.IsNullOrWhiteSpace(contract.Project.Compose);
        if (!composeInUse) return null;

        var composeRel = contract.Project.Compose ?? "compose.yml";
        if (!TryResolveContainedPath(contractDir, workspaceRoot, composeRel, out var composePath))
        {
            report.Findings.Add(new Finding(
                FindingCodes.ComposeParse,
                Severity.Error,
                $"Compose path escapes contract directory: {composeRel}",
                composeRel));
            return null;
        }

        ComposeFile? merged = null;
        try
        {
            if (!File.Exists(composePath))
            {
                report.Findings.Add(new Finding(FindingCodes.ComposeParse, Severity.Error, $"Compose file not found: {composeRel}", composeRel));
            }
            else
            {
                var main = ComposeParser.ParseFile(composePath);
                ComposeFile? over = null;
                if (!string.IsNullOrWhiteSpace(contract.Project.Override))
                {
                    var overRel = contract.Project.Override;
                    if (!TryResolveContainedPath(contractDir, workspaceRoot, overRel, out var overPath))
                    {
                        report.Findings.Add(new Finding(
                            FindingCodes.ComposeParse,
                            Severity.Error,
                            $"Compose override path escapes contract directory: {overRel}",
                            overRel));
                        return null;
                    }

                    if (!File.Exists(overPath))
                    {
                        report.Findings.Add(new Finding(
                            FindingCodes.ComposeParse,
                            Severity.Error,
                            $"Compose override file not found: {overRel}",
                            overRel));
                        return null;
                    }

                    over = ComposeParser.ParseFile(overPath);
                }
                merged = ComposeParser.Merge(main, over);
            }
        }
        catch (Exception ex)
        {
            report.Findings.Add(new Finding(FindingCodes.ComposeParse, Severity.Error, $"Failed to parse compose: {ex.Message}", composeRel));
        }

        if (merged is null) return null;

        var activeProfiles = new HashSet<string>(requested, StringComparer.OrdinalIgnoreCase);
        var missingSev = SeverityParser.Parse(contract.Severity.MissingService, Severity.Error);
        foreach (var name in requiredServices)
        {
            if (!merged.Services.TryGetValue(name, out var svcDef))
            {
                report.Findings.Add(new Finding(FindingCodes.SvcMissing, missingSev, $"Required service '{name}' is missing from compose.", composeRel));
            }
            else
            {
                var svcProfiles = svcDef.GetProfiles();
                if (svcProfiles.Count > 0 && !svcProfiles.Overlaps(activeProfiles))
                    report.Findings.Add(new Finding(FindingCodes.SvcMissing, missingSev, $"Required service '{name}' is not active for profile(s): {string.Join(',', activeProfiles)}.", composeRel));
            }
        }

        return merged;
    }

    private static LoadedEnv ValidateEnv(
        ContractDocument contract,
        string contractDir,
        string workspaceRoot,
        ValidationOptions options,
        ValidationReport report)
    {
        var sev = contract.Severity;
        var reqSev = SeverityParser.Parse(sev.MissingEnvRequired, Severity.Error);
        var optSev = SeverityParser.Parse(sev.MissingEnvOptional, Severity.Warn);
        var unkSev = SeverityParser.Parse(sev.UnknownEnvInExample, Severity.Warn);

        var exampleRel = options.EnvExamplePath ?? contract.Env.Example ?? ".env.example";
        var exampleKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exampleExists = false;
        string? examplePath = null;

        if (options.EnvExamplePath is not null)
        {
            examplePath = Path.GetFullPath(Path.Combine(options.WorkingDirectory, options.EnvExamplePath));
        }
        else if (!string.IsNullOrWhiteSpace(exampleRel))
        {
            if (!TryResolveContainedPath(contractDir, workspaceRoot, exampleRel, out var resolved))
            {
                report.Findings.Add(new Finding(
                    FindingCodes.ContractInvalid,
                    Severity.Error,
                    $"Env example path escapes contract directory: {exampleRel}",
                    exampleRel));
            }
            else
            {
                examplePath = resolved;
            }
        }

        if (examplePath is not null)
        {
            if (File.Exists(examplePath))
            {
                exampleExists = true;
                try
                {
                    exampleKeys = EnvParser.ParseFile(examplePath).Keys;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    report.Findings.Add(new Finding(
                        FindingCodes.EnvRequiredMissing,
                        Severity.Error,
                        $"Failed to read env example file '{exampleRel}': {ex.Message}",
                        exampleRel));
                }
            }
            else if (options.EnvExamplePath is not null || contract.Rules.Env.Required.Count > 0)
            {
                report.Findings.Add(new Finding(
                    FindingCodes.EnvRequiredMissing,
                    options.EnvExamplePath is not null ? Severity.Error : reqSev,
                    $"Env example file not found: {exampleRel}",
                    exampleRel));
            }
        }

        foreach (var key in contract.Rules.Env.Required)
            if (!exampleKeys.Contains(key))
                report.Findings.Add(new Finding(FindingCodes.EnvRequiredMissing, reqSev, $"Required env key '{key}' missing from {exampleRel}.", exampleRel));

        foreach (var key in contract.Rules.Env.Optional)
            if (!exampleKeys.Contains(key))
                report.Findings.Add(new Finding(FindingCodes.EnvOptionalMissing, optSev, $"Optional env key '{key}' missing from {exampleRel}.", exampleRel));

        var known = new HashSet<string>(contract.Rules.Env.Required, StringComparer.OrdinalIgnoreCase);
        foreach (var k in contract.Rules.Env.Optional) known.Add(k);
        foreach (var key in exampleKeys)
            if (!known.Contains(key) && known.Count > 0)
                report.Findings.Add(new Finding(FindingCodes.EnvExampleUnknown, unkSev, $"Env key '{key}' in {exampleRel} is not listed in contract rules.", exampleRel));

        var localKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var localRel = options.EnvLocalPath ?? contract.Env.Local;
        if (!string.IsNullOrWhiteSpace(localRel))
        {
            string? localPath = null;
            if (options.EnvLocalPath is not null)
            {
                localPath = Path.GetFullPath(Path.Combine(options.WorkingDirectory, options.EnvLocalPath));
            }
            else if (!TryResolveContainedPath(contractDir, workspaceRoot, localRel, out var resolved))
            {
                report.Findings.Add(new Finding(
                    FindingCodes.ContractInvalid,
                    Severity.Error,
                    $"Local env path escapes contract directory: {localRel}",
                    localRel));
            }
            else
            {
                localPath = resolved;
            }

            if (localPath is not null)
            {
                if (File.Exists(localPath))
                {
                    try
                    {
                        localKeys = EnvParser.ParseFile(localPath).Keys;
                        foreach (var key in contract.Rules.Env.Required)
                            if (!localKeys.Contains(key))
                                report.Findings.Add(new Finding(FindingCodes.EnvRequiredMissing, reqSev, $"Required env key '{key}' missing from local env file '{localRel}'.", localRel));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        report.Findings.Add(new Finding(
                            FindingCodes.EnvRequiredMissing,
                            Severity.Error,
                            $"Failed to read local env file '{localRel}': {ex.Message}",
                            localRel));
                    }
                }
                else if (options.EnvLocalPath is not null)
                {
                    report.Findings.Add(new Finding(
                        FindingCodes.EnvRequiredMissing,
                        Severity.Error,
                        $"Local env file not found: {localRel}",
                        localRel));
                }
            }
        }

        return new LoadedEnv(exampleRel, exampleExists, exampleKeys, localKeys);
    }

    private static LoadedAppSettings LoadAppSettings(
        ContractDocument contract,
        string contractDir,
        string workspaceRoot,
        ValidationOptions options,
        ValidationReport report,
        bool emitMissingBaseAsError,
        bool envNameValid)
    {
        var fileRel = contract.Config?.File ?? "appsettings.json";
        if (!envNameValid)
            return new LoadedAppSettings(null, fileRel, ParseFailed: true);

        if (!TryResolveContainedPath(contractDir, workspaceRoot, fileRel, out var basePath))
        {
            report.Findings.Add(new Finding(
                FindingCodes.ConfigParse,
                Severity.Error,
                $"Configuration path escapes contract directory: {fileRel}",
                fileRel));
            return new LoadedAppSettings(null, fileRel, ParseFailed: true);
        }

        var baseExists = File.Exists(basePath);
        if (!baseExists && emitMissingBaseAsError)
        {
            report.Findings.Add(new Finding(FindingCodes.ConfigParse, Severity.Error, $"Configuration file not found: {fileRel}", fileRel));
            return new LoadedAppSettings(null, fileRel, ParseFailed: false);
        }

        var currentRel = fileRel;
        var sourceLabel = fileRel;
        try
        {
            var cfg = baseExists ? AppSettingsParser.ParseFile(basePath) : new AppSettingsFile();
            var envName = options.Environment ?? contract.Config?.Environment;
            if (!string.IsNullOrWhiteSpace(envName))
            {
                var envRel = Path.Combine(
                    Path.GetDirectoryName(fileRel) ?? string.Empty,
                    Path.GetFileNameWithoutExtension(fileRel) + "." + envName + Path.GetExtension(fileRel));
                if (!TryResolveContainedPath(contractDir, workspaceRoot, envRel, out var envPath))
                {
                    report.Findings.Add(new Finding(
                        FindingCodes.ConfigParse,
                        Severity.Error,
                        $"Configuration overlay path escapes contract directory: {envRel}",
                        envRel));
                    return new LoadedAppSettings(null, envRel, ParseFailed: true);
                }

                if (File.Exists(envPath))
                {
                    currentRel = envRel;
                    cfg = AppSettingsParser.ParseFile(envPath, cfg);
                    sourceLabel = baseExists ? $"{fileRel}, {envRel}" : envRel;
                }
            }

            return new LoadedAppSettings(cfg, sourceLabel, ParseFailed: false);
        }
        catch (Exception ex)
        {
            report.Findings.Add(new Finding(
                FindingCodes.ConfigParse,
                Severity.Error,
                $"Failed to parse configuration '{currentRel}': {ex.Message}",
                currentRel));
            return new LoadedAppSettings(null, currentRel, ParseFailed: true);
        }
    }

    private static void ValidateConfig(
        ContractDocument contract,
        LoadedAppSettings loaded,
        ValidationReport report)
    {
        var cfgRules = contract.Rules.Config;
        if (loaded.ParseFailed) return;
        if (loaded.File is null && cfgRules.Required.Count > 0) return;

        var paths = loaded.File?.Paths ?? EmptyPaths;
        var sev = contract.Severity;
        var cfgReqSev = SeverityParser.Parse(sev.MissingConfigRequired, Severity.Error);
        foreach (var path in cfgRules.Required)
            if (!paths.Contains(ConfigPath.Normalize(path)))
                report.Findings.Add(new Finding(FindingCodes.ConfigPathMissing, cfgReqSev, $"Required configuration path '{path}' missing from {loaded.SourceLabel}.", loaded.SourceLabel));

        var cfgOptSev = SeverityParser.Parse(sev.MissingConfigOptional, Severity.Warn);
        foreach (var path in cfgRules.Optional)
            if (!paths.Contains(ConfigPath.Normalize(path)))
                report.Findings.Add(new Finding(FindingCodes.ConfigPathOptionalMissing, cfgOptSev, $"Optional configuration path '{path}' missing from {loaded.SourceLabel}.", loaded.SourceLabel));
    }

    /// <summary>
    /// Validates rules.options by reflecting declared assemblies and checking required/optional
    /// Options keys against appsettings, env files, and compose service environment keys.
    /// Presence only, never values.
    /// </summary>
    private static void ValidateOptions(
        ContractDocument contract,
        string contractDir,
        string workspaceRoot,
        ValidationOptions options,
        LoadedAppSettings? loadedAppSettings,
        LoadedEnv loadedEnv,
        ComposeFile? mergedCompose,
        ValidationReport report)
    {
        var rules = contract.Rules.Options;
        var sev = contract.Severity;
        var reflSev = SeverityParser.Parse(sev.OptionsReflection, Severity.Warn);

        var optionalNormalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var optionalKeys = new List<string>();
        foreach (var key in rules.Optional)
        {
            var norm = ConfigPath.Normalize(key);
            if (norm.Length > 0 && optionalNormalized.Add(norm))
                optionalKeys.Add(key);
        }

        var requiredNormalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiredKeys = new List<string>();

        var requestedTypes = rules.Types
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var foundTypes = new HashSet<string>(StringComparer.Ordinal);
        var anyAssemblyLoaded = false;

        foreach (var asmRel in rules.Assemblies)
        {
            if (!TryResolveContainedPath(contractDir, workspaceRoot, asmRel, out var asmPath))
            {
                report.Findings.Add(new Finding(
                    FindingCodes.OptionsReflection,
                    Severity.Error,
                    $"Options assembly path escapes contract directory: {asmRel}",
                    asmRel));
                continue;
            }

            if (!File.Exists(asmPath))
            {
                report.Findings.Add(new Finding(
                    FindingCodes.OptionsAssemblyMissing,
                    reflSev,
                    $"Options assembly not found: {asmRel}",
                    asmRel));
                continue;
            }

            OptionsExtractionResult extracted;
            try
            {
                extracted = OptionsKeyExtractor.ExtractFromAssemblyDetailed(asmPath, rules.Types);
                anyAssemblyLoaded = true;
            }
            catch (Exception ex)
            {
                report.Findings.Add(new Finding(
                    FindingCodes.OptionsReflection,
                    reflSev,
                    $"Failed to reflect Options keys from '{asmRel}': {ex.Message}",
                    asmRel));
                continue;
            }

            if (requestedTypes.Count > 0)
            {
                var missingInAsm = new HashSet<string>(extracted.MissingTypes, StringComparer.Ordinal);
                foreach (var typeName in requestedTypes)
                    if (!missingInAsm.Contains(typeName))
                        foundTypes.Add(typeName);
            }

            foreach (var warning in extracted.Warnings)
            {
                report.Findings.Add(new Finding(
                    FindingCodes.OptionsReflection,
                    reflSev,
                    warning,
                    asmRel));
            }

            foreach (var key in extracted.Keys)
            {
                var norm = ConfigPath.Normalize(key);
                if (norm.Length > 0 && !optionalNormalized.Contains(norm) && requiredNormalized.Add(norm))
                    requiredKeys.Add(key);
            }
        }

        if (requestedTypes.Count > 0 && (rules.Assemblies.Count == 0 || anyAssemblyLoaded))
        {
            foreach (var typeName in requestedTypes)
            {
                if (!foundTypes.Contains(typeName))
                {
                    report.Findings.Add(new Finding(
                        FindingCodes.OptionsReflection,
                        reflSev,
                        $"Options type '{typeName}' was not found in any declared assembly.",
                        options.ContractPath));
                }
            }
        }

        foreach (var key in rules.Required)
        {
            var norm = ConfigPath.Normalize(key);
            if (norm.Length > 0)
            {
                if (optionalNormalized.Remove(norm))
                    optionalKeys.RemoveAll(k => string.Equals(ConfigPath.Normalize(k), norm, StringComparison.OrdinalIgnoreCase));
                if (requiredNormalized.Add(norm))
                    requiredKeys.Add(key);
            }
        }

        if (requiredKeys.Count == 0 && optionalKeys.Count == 0) return;

        var resolvable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (loadedAppSettings?.File is not null)
        {
            // An empty list or string is a valid option value, so blank paths resolve too.
            foreach (var path in loadedAppSettings.File.Paths.Concat(loadedAppSettings.File.BlankPaths))
                AddResolvableKey(resolvable, path);
        }

        foreach (var key in loadedEnv.ExampleKeys)
            AddResolvableKey(resolvable, key);

        foreach (var key in loadedEnv.LocalKeys)
            AddResolvableKey(resolvable, key);

        if (mergedCompose is not null)
        {
            foreach (var svc in mergedCompose.Services.Values)
                foreach (var key in svc.GetEnvKeys())
                    AddResolvableKey(resolvable, key);
        }

        string findingPath;
        if (!loadedEnv.ExampleExists && !string.IsNullOrWhiteSpace(contract.Config?.File))
            findingPath = contract.Config.File.Replace('\\', '/');
        else if (!string.IsNullOrWhiteSpace(loadedEnv.ExampleRel))
            findingPath = loadedEnv.ExampleRel.Replace('\\', '/');
        else
            findingPath = options.ContractPath.Replace('\\', '/');

        var requiredSev = SeverityParser.Parse(sev.MissingOptionsRequired, Severity.Error);
        foreach (var key in requiredKeys)
        {
            var normalized = ConfigPath.Normalize(key);
            if (normalized.Length == 0) continue;
            if (!resolvable.Contains(normalized))
                report.Findings.Add(new Finding(
                    FindingCodes.OptionsKeyMissing,
                    requiredSev,
                    $"Options key '{key}' does not resolve from appsettings, {loadedEnv.ExampleRel}, or the local env file.",
                    findingPath));
        }

        var optionalSev = SeverityParser.Parse(sev.MissingOptionsOptional, Severity.Warn);
        foreach (var key in optionalKeys)
        {
            var normalized = ConfigPath.Normalize(key);
            if (normalized.Length == 0) continue;
            if (!resolvable.Contains(normalized))
                report.Findings.Add(new Finding(
                    FindingCodes.OptionsKeyOptionalMissing,
                    optionalSev,
                    $"Optional Options key '{key}' does not resolve from appsettings, {loadedEnv.ExampleRel}, or the local env file.",
                    findingPath));
        }
    }

    private static void AddResolvableKey(HashSet<string> resolvable, string rawKey)
    {
        var normalized = ConfigPath.Normalize(rawKey);
        if (normalized.Length == 0) return;

        resolvable.Add(normalized);
        var idx = normalized.LastIndexOf(':');
        while (idx > 0)
        {
            normalized = normalized[..idx];
            if (!resolvable.Add(normalized))
                break;
            idx = normalized.LastIndexOf(':');
        }
    }

    internal static bool TryResolveContainedPath(string baseDir, string workspaceRoot, string relativeOrPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativeOrPath) || Path.IsPathRooted(relativeOrPath))
            return false;

        var baseFull = Path.GetFullPath(baseDir);
        var workspaceFull = Path.GetFullPath(workspaceRoot);
        var candidate = Path.GetFullPath(Path.Combine(baseFull, relativeOrPath));

        if (!IsUnderDirectory(candidate, baseFull))
            return false;

        if (IsUnderDirectory(baseFull, workspaceFull) && !IsUnderDirectory(candidate, workspaceFull))
            return false;

        fullPath = candidate;
        return true;
    }

    private static bool IsUnderDirectory(string candidateFull, string dirFull)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trimmedDir = dirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var trimmedCandidate = candidateFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(trimmedCandidate, trimmedDir, comparison))
            return true;
        var prefix = trimmedDir.Length == 0
            ? Path.DirectorySeparatorChar.ToString()
            : trimmedDir + Path.DirectorySeparatorChar;
        return candidateFull.StartsWith(prefix, comparison);
    }

    private static bool IsValidEnvironmentName(string envName) =>
        !string.IsNullOrWhiteSpace(envName) &&
        envName.IndexOfAny(new[] { '/', '\\' }) < 0 &&
        !envName.Contains("..", StringComparison.Ordinal) &&
        envName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>Resolves stackcontract.yml, falling back to deprecated composecontract.yml when the default path is used.</summary>
    internal static string ResolveContractPath(string root, string contractPath)
    {
        var full = Path.GetFullPath(Path.Combine(root, contractPath));
        if (File.Exists(full)) return full;
        if (string.Equals(Path.GetFileName(contractPath), "stackcontract.yml", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(full) ?? root;
            var legacy = Path.GetFullPath(Path.Combine(dir, "composecontract.yml"));
            if (File.Exists(legacy)) return legacy;
        }
        return full;
    }

    private static ValidationReport ApplyStrict(ValidationReport report, bool strict)
    {
        if (!strict) return report;
        for (var i = 0; i < report.Findings.Count; i++)
            if (report.Findings[i].Severity == Severity.Warn)
                report.Findings[i] = report.Findings[i] with { Severity = Severity.Error };
        return report;
    }
}
