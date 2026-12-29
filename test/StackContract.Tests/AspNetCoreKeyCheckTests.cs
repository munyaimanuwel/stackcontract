using System.Collections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using StackContract.AspNetCore;
using Xunit;

namespace StackContract.Tests;

public class AspNetCoreKeyCheckTests
{
    [Fact]
    public async Task Colon_key_present_passes_host_start()
    {
        var config = new TestConfiguration()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=app"
            });

        var host = new TestHostBuilder(config)
            .UseStackContractKeyCheck(new[] { "ConnectionStrings:Default" })
            .Build();

        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task Spaces_around_a_required_key_are_ignored()
    {
        var config = new TestConfiguration()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Conn"] = "x" });

        var host = new TestHostBuilder(config)
            .UseStackContractKeyCheck(new[] { " Db:Conn " })
            .Build();

        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task Double_underscore_key_satisfied_by_colon_in_memory_collection_passes()
    {
        // Regression guard for Finding #1: IConfiguration stores keys with ':' hierarchy separators,
        // so requiring ConnectionStrings__Default must resolve ConnectionStrings:Default.
        var config = new TestConfiguration()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=app"
            });

        var host = new TestHostBuilder(config)
            .UseStackContractKeyCheck(new[] { "ConnectionStrings__Default" })
            .Build();

        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task Double_underscore_key_satisfied_by_environment_variables_passes()
    {
        const string envVar = "SC_TEST_KEYCHECK__ConnectionStrings__Default";
        var previous = Environment.GetEnvironmentVariable(envVar);
        try
        {
            Environment.SetEnvironmentVariable(envVar, "Host=env-db;Database=app");
            var config = new TestConfiguration().AddEnvironmentVariables();

            var host = new TestHostBuilder(config)
                .UseStackContractKeyCheck(new[] { envVar })
                .Build();

            await host.StartAsync();
            await host.StopAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, previous);
        }
    }

    [Fact]
    public async Task Collection_section_key_with_non_empty_child_passes_while_whitespace_fails()
    {
        var validConfig = new TestConfiguration()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["My:Tags:0"] = "alpha",
                ["My:Tags:1"] = "beta"
            });

        var validHost = new TestHostBuilder(validConfig)
            .UseStackContractKeyCheck(new[] { "My__Tags" })
            .Build();
        await validHost.StartAsync();
        await validHost.StopAsync();

        var whitespaceScalarConfig = new TestConfiguration()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["My:Tags"] = "   "
            });

        var whitespaceScalarHost = new TestHostBuilder(whitespaceScalarConfig)
            .UseStackContractKeyCheck(new[] { "My__Tags" })
            .Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() => whitespaceScalarHost.StartAsync());

        var whitespaceChildConfig = new TestConfiguration()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["My:Tags:0"] = "  \t "
            });

        var whitespaceChildHost = new TestHostBuilder(whitespaceChildConfig)
            .UseStackContractKeyCheck(new[] { "My__Tags" })
            .Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() => whitespaceChildHost.StartAsync());
    }

    [Fact]
    public async Task Missing_key_throws_during_StartingAsync_before_hosted_services_start_logs_Critical_and_never_logs_secrets()
    {
        const string secretValue = "ultra-secret-password-999";
        var sentinel = new SentinelHostedService();
        var logger = new CapturingLogger();
        var config = new TestConfiguration()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = secretValue
            });

        var host = new TestHostBuilder(config, logger)
            // Registered BEFORE StackContract key check to prove StartingAsync runs before StartAsync.
            .ConfigureServices((_, services) => services.AddSingleton<IHostedService>(sentinel))
            .UseStackContractKeyCheck(new[] { "Database__ConnectionString", "Telemetry__ApiKey" })
            .Build();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.False(sentinel.StartCalled, "StackContractKeyCheckService.StartingAsync must abort startup before other IHostedService.StartAsync methods run.");
        Assert.Contains("Telemetry__ApiKey", ex.Message);
        Assert.DoesNotContain(secretValue, ex.Message, StringComparison.OrdinalIgnoreCase);

        var criticalEntry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains("ENV_REQUIRED_MISSING", criticalEntry.Message);
        Assert.Contains("Telemetry__ApiKey", criticalEntry.Message);

        foreach (var entry in logger.Entries)
            Assert.DoesNotContain(secretValue, entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Multiple_key_check_registrations_accumulate_keys_without_overwriting()
    {
        var partialConfig = new TestConfiguration()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Second:Key"] = "present",
                ["Third:Key"] = "present"
            });

        var missingFirstHost = new TestHostBuilder(partialConfig)
            .UseStackContractKeyCheck(new[] { "First__Key" })
            .UseStackContractKeyCheck(new[] { "Second__Key" })
            .ConfigureServices((_, services) => services.AddStackContractKeyCheck(new[] { "Third__Key" }))
            .Build();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => missingFirstHost.StartAsync());
        Assert.Contains("First__Key", ex.Message);
        Assert.DoesNotContain("Second__Key", ex.Message);
        Assert.DoesNotContain("Third__Key", ex.Message);

        var fullConfig = new TestConfiguration()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["First:Key"] = "present",
                ["Second:Key"] = "present",
                ["Third:Key"] = "present"
            });

        var validHost = new TestHostBuilder(fullConfig)
            .UseStackContractKeyCheck(new[] { "First__Key" })
            .UseStackContractKeyCheck(new[] { "Second__Key" })
            .ConfigureServices((_, services) => services.AddStackContractKeyCheck(new[] { "Third__Key" }))
            .Build();

        await validHost.StartAsync();
        await validHost.StopAsync();
    }

    [Fact]
    public async Task Disabled_option_skips_validation()
    {
        var emptyConfig = new TestConfiguration();

        var disabledHost = new TestHostBuilder(emptyConfig)
            .UseStackContractKeyCheck(new[] { "Missing__Key" }, o => o.Enabled = false)
            .Build();

        await disabledHost.StartAsync();
        await disabledHost.StopAsync();

        // A disabled set must not suppress another enabled set.
        var mixedHost = new TestHostBuilder(emptyConfig)
            .UseStackContractKeyCheck(new[] { "Disabled__Key" }, o => o.Enabled = false)
            .UseStackContractKeyCheck(new[] { "Enabled__Key" }, o => o.Enabled = true)
            .Build();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => mixedHost.StartAsync());
        Assert.Contains("Enabled__Key", ex.Message);
        Assert.DoesNotContain("Disabled__Key", ex.Message);
    }

    [Fact]
    public void Null_arguments_throw_ArgumentNullException()
    {
        IServiceCollection services = new TestServiceCollection();
        IHostBuilder hostBuilder = new TestHostBuilder(new TestConfiguration());

        Assert.Throws<ArgumentNullException>(() =>
            StackContractHostExtensions.AddStackContractKeyCheck(null!, new[] { "A" }));
        Assert.Throws<ArgumentNullException>(() =>
            services.AddStackContractKeyCheck(null!));
        Assert.Throws<ArgumentNullException>(() =>
            StackContractHostExtensions.UseStackContractKeyCheck(null!, new[] { "A" }));
        Assert.Throws<ArgumentNullException>(() =>
            hostBuilder.UseStackContractKeyCheck(null!));
    }

    // -----------------------------------------------------------------------
    // Lightweight in-memory hosting / configuration / logging test harness
    // matching .NET 8 Microsoft.Extensions.Hosting lifecycle semantics.
    // -----------------------------------------------------------------------

    private sealed class SentinelHostedService : IHostedService
    {
        public bool StartCalled { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            StartCalled = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class CapturingLogger : ILogger
    {
        public List<LogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new LogEntry(logLevel, formatter(state, exception)));
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly CapturingLogger _inner;

        public CapturingLogger(CapturingLogger inner) => _inner = inner;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private sealed class TestServiceCollection : List<ServiceDescriptor>, IServiceCollection
    {
    }

    private sealed class TestHostBuilder : IHostBuilder
    {
        private readonly IConfiguration _config;
        private readonly CapturingLogger _logger;
        private readonly List<Action<HostBuilderContext, IServiceCollection>> _configureServices = new();

        public TestHostBuilder(IConfiguration config, CapturingLogger? logger = null)
        {
            _config = config;
            _logger = logger ?? new CapturingLogger();
        }

        public IDictionary<object, object> Properties { get; } = new Dictionary<object, object>();

        public IHost Build()
        {
            var services = new TestServiceCollection();
            var context = new HostBuilderContext(Properties) { Configuration = _config };
            foreach (var action in _configureServices)
                action(context, services);

            var hostedServices = ResolveHostedServices(services, _config, _logger);
            return new TestHost(hostedServices);
        }

        public IHostBuilder ConfigureAppConfiguration(Action<HostBuilderContext, IConfigurationBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureContainer<TContainerBuilder>(Action<HostBuilderContext, TContainerBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureHostConfiguration(Action<IConfigurationBuilder> configureDelegate) => this;

        public IHostBuilder ConfigureServices(Action<HostBuilderContext, IServiceCollection> configureDelegate)
        {
            _configureServices.Add(configureDelegate);
            return this;
        }

        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(IServiceProviderFactory<TContainerBuilder> factory) where TContainerBuilder : notnull => this;
        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(Func<HostBuilderContext, IServiceProviderFactory<TContainerBuilder>> factory) where TContainerBuilder : notnull => this;

        private static List<IHostedService> ResolveHostedServices(
            TestServiceCollection services,
            IConfiguration config,
            CapturingLogger logger)
        {
            var result = new List<IHostedService>();
            foreach (var descriptor in services)
            {
                if (descriptor.ServiceType != typeof(IHostedService)) continue;

                if (descriptor.ImplementationInstance is IHostedService instance)
                {
                    result.Add(instance);
                    continue;
                }

                if (descriptor.ImplementationType is not null)
                {
                    var implType = descriptor.ImplementationType;
                    var ctor = implType.GetConstructors().Single();
                    var parameters = ctor.GetParameters();
                    var args = new object[parameters.Length];
                    for (var i = 0; i < parameters.Length; i++)
                    {
                        var pType = parameters[i].ParameterType;
                        if (pType == typeof(IConfiguration))
                        {
                            args[i] = config;
                        }
                        else if (pType.IsGenericType && pType.GetGenericTypeDefinition() == typeof(ILogger<>))
                        {
                            var loggerType = typeof(CapturingLogger<>).MakeGenericType(pType.GetGenericArguments()[0]);
                            args[i] = Activator.CreateInstance(loggerType, logger)!;
                        }
                        else if (pType.IsGenericType && pType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                        {
                            var elemType = pType.GetGenericArguments()[0];
                            var items = services
                                .Where(d => d.ServiceType == elemType && d.ImplementationInstance is not null)
                                .Select(d => d.ImplementationInstance!)
                                .ToArray();
                            var typedArray = Array.CreateInstance(elemType, items.Length);
                            Array.Copy(items, typedArray, items.Length);
                            args[i] = typedArray;
                        }
                        else
                        {
                            throw new InvalidOperationException($"Unsupported test DI parameter type: {pType.FullName}");
                        }
                    }

                    result.Add((IHostedService)ctor.Invoke(args));
                }
            }

            return result;
        }
    }

    private sealed class TestHost : IHost
    {
        private readonly List<IHostedService> _hostedServices;

        public TestHost(List<IHostedService> hostedServices) => _hostedServices = hostedServices;

        public IServiceProvider Services => throw new NotSupportedException();

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            foreach (var svc in _hostedServices.OfType<IHostedLifecycleService>())
                await svc.StartingAsync(cancellationToken);

            foreach (var svc in _hostedServices)
                await svc.StartAsync(cancellationToken);

            foreach (var svc in _hostedServices.OfType<IHostedLifecycleService>())
                await svc.StartedAsync(cancellationToken);
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            foreach (var svc in _hostedServices.OfType<IHostedLifecycleService>())
                await svc.StoppingAsync(cancellationToken);

            foreach (var svc in _hostedServices)
                await svc.StopAsync(cancellationToken);

            foreach (var svc in _hostedServices.OfType<IHostedLifecycleService>())
                await svc.StoppedAsync(cancellationToken);
        }

        public void Dispose()
        {
        }
    }

    private sealed class TestConfiguration : IConfiguration
    {
        private readonly Dictionary<string, string?> _data = new(StringComparer.OrdinalIgnoreCase);

        public TestConfiguration AddInMemoryCollection(IEnumerable<KeyValuePair<string, string?>> values)
        {
            foreach (var (k, v) in values)
                _data[k] = v;
            return this;
        }

        public TestConfiguration AddEnvironmentVariables()
        {
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key)
                    _data[key.Replace("__", ":")] = entry.Value?.ToString();
            }
            return this;
        }

        public string? this[string key]
        {
            get => _data.TryGetValue(key, out var val) ? val : null;
            set => _data[key] = value;
        }

        public IEnumerable<IConfigurationSection> GetChildren() => GetChildrenForPrefix(string.Empty);

        public IChangeToken GetReloadToken() => NullChangeToken.Instance;

        public IConfigurationSection GetSection(string key) => new TestConfigurationSection(this, key);

        internal IEnumerable<IConfigurationSection> GetChildrenForPrefix(string prefix)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var prefixWithColon = string.IsNullOrEmpty(prefix) ? string.Empty : prefix + ":";

            foreach (var key in _data.Keys)
            {
                if (prefixWithColon.Length > 0 && !key.StartsWith(prefixWithColon, StringComparison.OrdinalIgnoreCase))
                    continue;

                var remainder = key[prefixWithColon.Length..];
                if (remainder.Length == 0) continue;

                var colon = remainder.IndexOf(':');
                var segment = colon >= 0 ? remainder[..colon] : remainder;
                if (seen.Add(segment))
                {
                    var childPath = string.IsNullOrEmpty(prefix) ? segment : $"{prefix}:{segment}";
                    yield return new TestConfigurationSection(this, childPath);
                }
            }
        }
    }

    private sealed class TestConfigurationSection : IConfigurationSection
    {
        private readonly TestConfiguration _root;

        public TestConfigurationSection(TestConfiguration root, string path)
        {
            _root = root;
            Path = path;
            var lastColon = path.LastIndexOf(':');
            Key = lastColon >= 0 ? path[(lastColon + 1)..] : path;
        }

        public string Key { get; }
        public string Path { get; }

        public string? Value
        {
            get => _root[Path];
            set => _root[Path] = value;
        }

        public string? this[string key]
        {
            get => _root[$"{Path}:{key}"];
            set => _root[$"{Path}:{key}"] = value;
        }

        public IEnumerable<IConfigurationSection> GetChildren() => _root.GetChildrenForPrefix(Path);
        public IChangeToken GetReloadToken() => NullChangeToken.Instance;
        public IConfigurationSection GetSection(string key) => new TestConfigurationSection(_root, $"{Path}:{key}");
    }

    private sealed class NullChangeToken : IChangeToken
    {
        public static readonly NullChangeToken Instance = new();
        public bool HasChanged => false;
        public bool ActiveChangeCallbacks => false;
        public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => EmptyDisposable.Instance;

        private sealed class EmptyDisposable : IDisposable
        {
            public static readonly EmptyDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
