using StackContract.AppSettings;
using StackContract.Compose;
using StackContract.Core;
using StackContract.Env;
using StackContract.Options;

namespace StackContract.Engine;

public sealed class InitService
{
    public ContractDocument Create(
        string workingDirectory,
        string? composePath = null,
        string? overridePath = null,
        string? optionsAssembly = null,
        string? appsettingsPath = null,
        string? environment = null)
    {
        string composeRel;
        bool composeUsed;
        if (composePath is not null)
        {
            composeRel = composePath;
            var composeFull = Path.IsPathRooted(composeRel) ? composeRel : Path.Combine(workingDirectory, composeRel);
            if (!File.Exists(composeFull))
                throw new FileNotFoundException($"Compose file not found: {composePath}", composeFull);
            composeUsed = true;
        }
        else
        {
            composeRel = "compose.yml";
            if (!File.Exists(Path.Combine(workingDirectory, composeRel)) &&
                File.Exists(Path.Combine(workingDirectory, "docker-compose.yml")))
                composeRel = "docker-compose.yml";
            composeUsed = File.Exists(Path.Combine(workingDirectory, composeRel));
        }

        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var overrideFull = Path.Combine(workingDirectory, overridePath);
            if (!File.Exists(overrideFull))
                throw new FileNotFoundException($"Compose override file not found: {overridePath}", overrideFull);
        }

        string? appsettingsRel = appsettingsPath;
        bool appsettingsUsed;
        if (appsettingsPath is not null)
        {
            var appFull = Path.IsPathRooted(appsettingsPath) ? appsettingsPath : Path.Combine(workingDirectory, appsettingsPath);
            if (!File.Exists(appFull))
                throw new FileNotFoundException($"AppSettings file not found: {appsettingsPath}", appFull);
            appsettingsUsed = true;
        }
        else
        {
            if (File.Exists(Path.Combine(workingDirectory, "appsettings.json")))
                appsettingsRel = "appsettings.json";
            appsettingsUsed = appsettingsRel is not null;
        }

        if (!string.IsNullOrWhiteSpace(optionsAssembly))
        {
            var optFull = Path.IsPathRooted(optionsAssembly) ? optionsAssembly : Path.Combine(workingDirectory, optionsAssembly);
            if (!File.Exists(optFull))
                throw new FileNotFoundException($"Options assembly not found: {optionsAssembly}", optFull);
        }

        var doc = new ContractDocument
        {
            Version = 1,
            Project = new ProjectSection
            {
                Compose = composeUsed ? composeRel : null,
                Override = composeUsed ? overridePath : null
            },
            Env = new EnvSection
            {
                Example = ".env.example",
                Local = File.Exists(Path.Combine(workingDirectory, ".env")) ? ".env" : null
            },
            Config = appsettingsUsed ? new ConfigSection { File = appsettingsRel, Environment = environment } : null,
            Profiles = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["default"] = new List<string>()
            },
            Rules = new RulesSection(),
            Severity = new SeveritySection()
        };

        if (composeUsed) ExtractFromCompose(doc, workingDirectory, composeRel, overridePath);
        if (appsettingsUsed) ExtractFromAppSettings(doc, workingDirectory, appsettingsRel!, environment);
        ExtractFromEnvExample(doc, workingDirectory);
        if (!string.IsNullOrWhiteSpace(optionsAssembly)) ExtractFromOptionsAssembly(doc, workingDirectory, optionsAssembly);

        return doc;
    }

    private static void ExtractFromCompose(ContractDocument doc, string workingDirectory, string composeRel, string? overridePath)
    {
        var main = ParseNamed(composeRel, () => ComposeParser.ParseFile(Path.Combine(workingDirectory, composeRel)));
        var over = string.IsNullOrWhiteSpace(overridePath)
            ? null
            : ParseNamed(overridePath, () => ComposeParser.ParseFile(Path.Combine(workingDirectory, overridePath)));

        var merged = ComposeParser.Merge(main, over);
        foreach (var (name, svc) in merged.Services)
        {
            var profiles = svc.GetProfiles();
            if (profiles.Count == 0)
            {
                doc.Rules.Services.Required.Add(name);
            }
            else
            {
                foreach (var p in profiles)
                {
                    if (!doc.Profiles.TryGetValue(p, out var list))
                    {
                        list = new List<string>();
                        doc.Profiles[p] = list;
                    }
                    if (!list.Contains(name, StringComparer.OrdinalIgnoreCase))
                        list.Add(name);
                }
            }

            foreach (var key in svc.GetEnvKeys())
                if (!doc.Rules.Env.Required.Contains(key, StringComparer.OrdinalIgnoreCase))
                    doc.Rules.Env.Required.Add(key);
        }
    }

    private static void ExtractFromAppSettings(ContractDocument doc, string workingDirectory, string appsettingsRel, string? environment)
    {
        var baseFull = Path.IsPathRooted(appsettingsRel) ? appsettingsRel : Path.Combine(workingDirectory, appsettingsRel);
        var discovered = ParseNamed(appsettingsRel, () => AppSettingsParser.ParseFile(baseFull));
        if (!string.IsNullOrWhiteSpace(environment))
        {
            var envRel = Path.Combine(
                Path.GetDirectoryName(appsettingsRel) ?? string.Empty,
                Path.GetFileNameWithoutExtension(appsettingsRel) + "." + environment + Path.GetExtension(appsettingsRel));
            var envFull = Path.Combine(workingDirectory, envRel);
            discovered = ParseNamed(envRel, () => AppSettingsParser.ParseFile(envFull, discovered));
        }

        foreach (var path in discovered.Paths)
            if (!doc.Rules.Config.Optional.Contains(path, StringComparer.OrdinalIgnoreCase) &&
                !doc.Rules.Config.Required.Contains(path, StringComparer.OrdinalIgnoreCase))
                doc.Rules.Config.Optional.Add(path);
    }

    /// <summary>Parser errors do not say which file they came from, so add its name.</summary>
    private static T ParseNamed<T>(string file, Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to parse '{file}': {ex.Message}", ex);
        }
    }

    private static void ExtractFromEnvExample(ContractDocument doc, string workingDirectory)
    {
        var examplePath = Path.Combine(workingDirectory, doc.Env.Example);
        if (!File.Exists(examplePath)) return;

        foreach (var key in EnvParser.ParseFile(examplePath).Keys)
            if (!doc.Rules.Env.Required.Contains(key, StringComparer.OrdinalIgnoreCase) &&
                !doc.Rules.Env.Optional.Contains(key, StringComparer.OrdinalIgnoreCase))
                doc.Rules.Env.Optional.Add(key);
    }

    /// <summary>
    /// Records the assembly plus every Options key it reflects. Keys land in
    /// <c>rules.options.required</c> so <c>validate</c> actually enforces them.
    /// </summary>
    private static void ExtractFromOptionsAssembly(ContractDocument doc, string workingDirectory, string optionsAssembly)
    {
        var optFull = Path.IsPathRooted(optionsAssembly) ? optionsAssembly : Path.Combine(workingDirectory, optionsAssembly);
        if (!File.Exists(optFull))
            throw new FileNotFoundException($"Options assembly not found: {optionsAssembly}", optFull);

        doc.Rules.Options.Assemblies.Add(optionsAssembly);
        foreach (var key in OptionsKeyExtractor.ExtractFromAssembly(optFull, null))
            if (!doc.Rules.Options.Required.Contains(key, StringComparer.OrdinalIgnoreCase))
                doc.Rules.Options.Required.Add(key);
    }
}
