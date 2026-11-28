using Ensure.Flags.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ensure.Flags.Tests;

public class ClientRegistrationTests
{
    [Fact]
    public async Task Consumers_get_the_started_singleton_and_shutdown_is_clean()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddEnsureFlagsClient(o =>
        {
            o.BaseUrl = "http://127.0.0.1:9";   // nothing listens: the sync loop just backs off
            o.SdkKey = "srv-test";
            o.SendEvents = false;
        });
        using var host = builder.Build();
        await host.StartAsync();

        var client = host.Services.GetRequiredService<FeatureFlagsClient>();
        Assert.Same(client, host.Services.GetRequiredService<IFeatureFlags>());
        Assert.Contains(host.Services.GetServices<IHostedService>(), s => ReferenceEquals(s, client));
        using (var scope = host.Services.CreateScope())
        {
            var request = scope.ServiceProvider.GetRequiredService<IRequestFlags>();
            Assert.False(request.IsEnabled("missing"));
        }

        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();   // disposes the client once per registration: must not throw
    }
}
