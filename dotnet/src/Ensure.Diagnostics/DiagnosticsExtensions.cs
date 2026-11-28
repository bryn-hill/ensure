using Ensure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ensure.Diagnostics;

public static class DiagnosticsExtensions
{
    /// <summary>
    /// Adds the diagnostics backend: trace and log capture, EF Core query spans, health, and Entra ID persona switching.
    /// Pair with <see cref="UseEnsureDiagnostics"/> (after UseAuthentication, before UseAuthorization) and <c>app.MapEnsure()</c>.
    /// </summary>
    public static IEnsureBuilder AddDiagnostics(this IEnsureBuilder builder, Action<DiagnosticsOptions>? configure = null)
    {
        var options = new DiagnosticsOptions();
        configure?.Invoke(options);

        var services = builder.Services;
        services.TryAddSingleton(options);
        services.TryAddSingleton<DiagnosticsStore>();
        services.TryAddSingleton<DiagnosticsGate>();
        services.TryAddSingleton<PersonaSwitcher>();
        services.AddHostedService<GatedActivityCollector>();
        services.TryAddSingleton<ActivityCollector>();

        services.AddLogging(logging =>
        {
            logging.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, GatedLoggerProvider>());
            // Provider-specific rules win over appsettings' generic ones, so EF Core command logs reach the panel
            // even when the app keeps Microsoft.* at Warning for the console.
            logging.AddFilter<GatedLoggerProvider>(null, options.MinimumLogLevel);
            logging.AddFilter<GatedLoggerProvider>(EnsureLoggerProvider.EfCommandCategory, LogLevel.Information);
        });

        builder.AddEndpointModule<DiagnosticsModule>();
        return builder;
    }

    /// <summary>Call after <c>UseAuthentication()</c> and before <c>UseAuthorization()</c>, so personas are applied before policies run.</summary>
    public static IApplicationBuilder UseEnsureDiagnostics(this IApplicationBuilder app) => app.UseMiddleware<DiagnosticsMiddleware>();

    /// <summary>Only starts the listener when diagnostics are enabled, so production pays nothing by default.</summary>
    private sealed class GatedActivityCollector(DiagnosticsGate gate, ActivityCollector collector) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => gate.Enabled ? collector.StartAsync(cancellationToken) : Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => collector.StopAsync(cancellationToken);
    }

    [ProviderAlias("EnsureDiagnostics")]
    private sealed class GatedLoggerProvider(DiagnosticsGate gate, DiagnosticsStore store, IEnsureRedactor redactor) : ILoggerProvider
    {
        private readonly EnsureLoggerProvider _inner = new(store, redactor);

        public ILogger CreateLogger(string categoryName) =>
            gate.Enabled ? _inner.CreateLogger(categoryName) : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose() => _inner.Dispose();
    }
}
