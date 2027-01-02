# StackContract

[![NuGet](https://img.shields.io/nuget/v/stackcontract.svg)](https://www.nuget.org/packages/stackcontract)

Local-first **.NET stack/config contract checker**. Catch incomplete application setup before runtime by validating required Compose services, environment keys, ASP.NET configuration paths, and options-binding keys. `validate` requires **no Docker daemon**.

Compose is **optional**. Plain C# / ASP.NET apps can validate against `appsettings.json` (+ `appsettings.{Environment}.json`) alone.

StackContract provides a `stackcontract` CLI, an ASP.NET Core startup package, and a GitHub Action for CI. The CLI and engine are designed to run locally without network access after installation, and report missing or invalid contract requirements before the application starts.

Not affiliated with Docker, Inc. Referential mentions of Docker Compose describe the compose-file format this tool can also read.

MIT licensed. Open-core: the engine stays free forever with **zero network** in Core/Engine.

## Migration from ComposeContract

- CLI tool: `composecontract` → `stackcontract`
- Contract file: `composecontract.yml` → `stackcontract.yml` (legacy `composecontract.yml` still accepted as a deprecated alias when the new default is missing)
- Packages / namespaces: `ComposeContract.*` → `StackContract.*`

## Upgrading to 0.2.0

Checks are stricter, so an existing contract may need a small fix:

- Unknown keys and unknown severity names in `stackcontract.yml` are errors (exit `2`).
- If `project.override` is set, that file must exist.
- `rules.config` paths must hold a non-empty value. An environment file that blanks a value counts as missing.
- `rules.options` includes enum properties whose type comes from another library.

## 5-minute path (appsettings, no Docker)

```bash
# requires .NET 10 SDK
dotnet tool install -g stackcontract
cd samples/aspnet-appsettings
stackcontract validate --environment Development --strict
```

Or discover a contract from appsettings:

```bash
stackcontract init --appsettings appsettings.json --environment Development --force
stackcontract validate --environment Development --strict
```

## 5-minute path (Compose + .env)

```bash
cd samples/aspnet-compose
stackcontract init --compose compose.yml --force
stackcontract validate --strict
```

Exit codes: `0` ok/warns · `1` any error · `2` usage/parse. Use `--strict` in CI to promote warnings to errors.

## CLI

```
stackcontract init [--compose PATH] [--override PATH] [--appsettings PATH] [--environment NAME] [--options ASSEMBLY] [--force]
stackcontract validate [--contract PATH] [--profile NAME]* [--env-example PATH] [--env-local PATH] [--environment NAME] [--format text|json] [--strict]
stackcontract version
```

Finding codes: `SVC_MISSING`, `ENV_REQUIRED_MISSING`, `ENV_OPTIONAL_MISSING`, `ENV_EXAMPLE_UNKNOWN`, `CONFIG_PATH_MISSING`, `CONFIG_PATH_OPTIONAL_MISSING`, `CONFIG_PARSE`, `COMPOSE_PARSE`, `CONTRACT_INVALID`, `PROFILE_UNKNOWN`, `OPTIONS_KEY_MISSING`, `OPTIONS_KEY_OPTIONAL_MISSING`, `OPTIONS_ASSEMBLY_MISSING`, `OPTIONS_REFLECTION`.

## Options keys

`init --options MyApp.dll` reflects your `*Options` types and records each binding key under `rules.options`. `validate` then requires every one of those keys to resolve from appsettings, `.env.example`, or the local env file. An empty list or string counts as present.

```
stackcontract init --options ./bin/Release/net10.0/MyApp.dll
stackcontract validate --strict
```

Keys follow the ASP.NET Core convention — `DatabaseOptions.ConnectionString` becomes `Database__ConnectionString`, nested sections add another `__` segment. A declared assembly is re-reflected on every `validate`, so renaming or deleting a property surfaces as a finding rather than drifting silently.

A missing or unloadable assembly reports `OPTIONS_ASSEMBLY_MISSING` / `OPTIONS_REFLECTION` as **warnings** — non-strict `validate` stays green, while `--strict` fails unless `severity.options_reflection: info` is configured. Set `severity.missing_options_required` / `missing_options_optional` / `options_reflection` to change that.

Local `.env` files are checked for **key presence only**. `rules.config` paths must also be non-empty. Values never appear in text or JSON reports.

## AspNetCore

`StackContract.AspNetCore` fails host start when required configuration keys are missing (complements `ValidateOnStart`).

## GitHub Action

See [`action/action.yml`](action/action.yml) — installs the published `stackcontract` tool via `dotnet tool` into an isolated runner temp path and runs `validate`.

```yaml
- uses: munyaimanuwel/stackcontract/action@v0.2.0
  with:
    contract: stackcontract.yml
    strict: 'true'
    environment: Development
    version: '0.2.0'
```

## Sponsors / Pro

MIT core (CLI, engine, libraries, GitHub Action) stays free and local-first — **zero network** in Core/Engine.

**StackContract Pro Kit**: paid templates, CI extras, and kits. Those files are not in this repository.

Pricing and delivery will be linked here when the Polar product is live.

## What it is not

Not a Compose emulator, vault product, K8s/Helm checker, or SaaS. No phone-home in the engine.
