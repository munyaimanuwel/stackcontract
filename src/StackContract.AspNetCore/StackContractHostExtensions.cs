using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace StackContract.AspNetCore;

public static class StackContractHostExtensions
{
    public static IServiceCollection AddStackContractKeyCheck(
        this IServiceCollection services,
        IEnumerable<string> requiredKeys,
        Action<StackContractKeyCheckOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(requiredKeys);

        var opts = new StackContractKeyCheckOptions();
        configure?.Invoke(opts);

        services.AddSingleton(new RequiredKeySet(requiredKeys.ToArray(), opts.Enabled));
        services.AddHostedService<StackContractKeyCheckService>();
        return services;
    }

    public static IHostBuilder UseStackContractKeyCheck(
        this IHostBuilder host,
        IEnumerable<string> requiredKeys,
        Action<StackContractKeyCheckOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(requiredKeys);

        var keys = requiredKeys.ToArray();
        return host.ConfigureServices((_, services) =>
            services.AddStackContractKeyCheck(keys, configure));
    }
}

public sealed class StackContractKeyCheckOptions
{
    public bool Enabled { get; set; } = true;
}

internal sealed record RequiredKeySet(IReadOnlyList<string> Keys, bool Enabled);

internal sealed class StackContractKeyCheckService : IHostedLifecycleService
{
    private const string EnvRequiredMissingCode = "ENV_REQUIRED_MISSING";

    private readonly IConfiguration _config;
    private readonly IReadOnlyList<RequiredKeySet> _keySets;
    private readonly ILogger<StackContractKeyCheckService> _logger;

    public StackContractKeyCheckService(
        IConfiguration config,
        IEnumerable<RequiredKeySet> keySets,
        ILogger<StackContractKeyCheckService> logger)
    {
        _config = config;
        _keySets = keySets as IReadOnlyList<RequiredKeySet> ?? keySets.ToArray();
        _logger = logger;
    }

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var set in _keySets)
        {
            if (!set.Enabled) continue;

            foreach (var key in set.Keys)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;

                var norm = key.Replace("__", ":").Trim();
                if (!HasNonEmptyValue(_config.GetSection(norm)) && seen.Add(norm))
                {
                    missing.Add(key);
                }
            }
        }

        if (missing.Count == 0) return Task.CompletedTask;

        var msg = $"StackContract: missing required configuration keys: {string.Join(", ", missing)}";
        _logger.LogCritical("{Code}: {Message}", EnvRequiredMissingCode, msg);
        throw new InvalidOperationException(msg);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static bool HasNonEmptyValue(IConfigurationSection section) =>
        !string.IsNullOrWhiteSpace(section.Value) || section.GetChildren().Any(HasNonEmptyValue);
}
