# StackContract.AspNetCore

Fails ASP.NET Core host startup before Kestrel starts when required configuration keys are missing. Complements `ValidateOnStart`; it does not replace the `stackcontract` CLI.

## Install

```bash
dotnet add package StackContract.AspNetCore
```

## Usage

Register via `IServiceCollection.AddStackContractKeyCheck` or `IHostBuilder.UseStackContractKeyCheck` (multiple calls accumulate):

```csharp
using StackContract.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddStackContractKeyCheck(new[]
{
    "ConnectionStrings:Default",
    "ConnectionStrings__ReadOnly",
    "ASPNETCORE_ENVIRONMENT"
});
// Or: builder.Host.UseStackContractKeyCheck(new[] { "ConnectionStrings__Default" });
var app = builder.Build();
```

Both `:` and `__` key formats are supported (including nested sections and collections). Validation runs during `IHostedLifecycleService.StartingAsync` — before Kestrel and other hosted services start — logging `ENV_REQUIRED_MISSING` and throwing `InvalidOperationException` for missing or whitespace-only keys. Disable a registration with `opts => opts.Enabled = false`.

The CLI (`dotnet tool install -g stackcontract`) still checks Compose services and env files in CI. This package only checks **process configuration** at host start.

MIT. Not affiliated with Docker, Inc. Repo: https://github.com/munyaimanuwel/stackcontract
