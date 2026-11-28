using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Ensure.Core;

/// <summary>Entry point every Ensure tool extends (AddDiagnostics, AddFlags, AddBugReports).</summary>
public interface IEnsureBuilder
{
    IServiceCollection Services { get; }
    EnsureOptions Options { get; }
}

public sealed class EnsureBuilder : IEnsureBuilder
{
    internal EnsureBuilder(IServiceCollection services, EnsureOptions options)
    {
        Services = services;
        Options = options;
    }

    public IServiceCollection Services { get; }
    public EnsureOptions Options { get; }
}

/// <summary>A tool's HTTP surface, mapped under <c>{BasePath}/{Name}</c> by <see cref="EnsureServiceCollectionExtensions.MapEnsure"/>.</summary>
public interface IEnsureEndpointModule
{
    string Name { get; }
    void Map(RouteGroupBuilder group);
}

public static class EnsureHeaders
{
    public const string TraceId = "x-ensure-trace-id";
    public const string Persona = "x-ensure-persona";
    public const string Session = "x-ensure-session";
}

public static class EnsureServiceCollectionExtensions
{
    public static IEnsureBuilder AddEnsure(this IServiceCollection services, Action<EnsureOptions>? configure = null)
    {
        var existing = services.FirstOrDefault(d => d.ServiceType == typeof(EnsureBuilderMarker))?.ImplementationInstance as EnsureBuilderMarker;
        if (existing is not null)
        {
            configure?.Invoke(existing.Builder.Options);
            return existing.Builder;
        }

        var options = new EnsureOptions();
        configure?.Invoke(options);
        var builder = new EnsureBuilder(services, options);

        services.AddSingleton(new EnsureBuilderMarker(builder));
        services.AddSingleton(options);
        services.AddSingleton<IOptions<EnsureOptions>>(Microsoft.Extensions.Options.Options.Create(options));
        services.TryAddSingleton<IEnsureRedactor, EnsureRedactor>();
        services.AddHttpContextAccessor();
        return builder;
    }

    public static IEnsureBuilder AddEndpointModule<T>(this IEnsureBuilder builder) where T : class, IEnsureEndpointModule
    {
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IEnsureEndpointModule, T>());
        return builder;
    }

    /// <summary>Maps every registered tool under <see cref="EnsureOptions.BasePath"/>.</summary>
    public static RouteGroupBuilder MapEnsure(this IEndpointRouteBuilder app)
    {
        var options = app.ServiceProvider.GetRequiredService<EnsureOptions>();
        var root = app.MapGroup(options.BasePath).WithTags("Ensure");
        foreach (var module in app.ServiceProvider.GetServices<IEnsureEndpointModule>())
        {
            module.Map(root.MapGroup("/" + module.Name.Trim('/')));
        }
        return root;
    }

    internal sealed record EnsureBuilderMarker(EnsureBuilder Builder);
}
