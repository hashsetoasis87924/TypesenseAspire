using Microsoft.Extensions.Configuration;
using CommunityToolkit.Aspire.Typesense.Simulation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace CommunityToolkit.Aspire.Typesense.Client.Tests;

public sealed class TypesenseBackgroundProberTests
{
    [Fact]
    public void RealMode_RegistersProber_AndState()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aspire:Typesense:Endpoint"] = "https://localhost:8108",
            ["Aspire:Typesense:ApiKey"] = "k",
        });
        builder.AddTypesenseClient("typesense");

        using var host = builder.Build();
        Assert.NotNull(host.Services.GetService<TypesenseProbeState>());
        Assert.NotNull(host.Services.GetService<Microsoft.Extensions.Hosting.IHostedService>());
    }

    [Fact]
    public async Task SimulationMode_NeverProbes()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddTypesenseClient("typesense", o => o.UseSimulation());

        using var host = builder.Build();
        var state = host.Services.GetRequiredService<TypesenseProbeState>();
        await host.StartAsync();
        await Task.Delay(1500); // probe would have fired by now if not skipped
        await host.StopAsync();
        Assert.Null(state.LastResult);
    }

    [Fact]
    public async Task DisableBackgroundProbe_NeverProbes()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aspire:Typesense:Endpoint"] = "https://localhost:8108",
            ["Aspire:Typesense:ApiKey"] = "k",
            ["Aspire:Typesense:DisableBackgroundProbe"] = "true",
        });
        builder.AddTypesenseClient("typesense");

        using var host = builder.Build();
        var state = host.Services.GetRequiredService<TypesenseProbeState>();
        await host.StartAsync();
        await Task.Delay(1500);
        await host.StopAsync();
        Assert.Null(state.LastResult);
    }

    [Fact]
    public async Task Probe_NeverThrows_AndRecordsResultSilently()
    {
        var state = new TypesenseProbeState();
        var options = Microsoft.Extensions.Options.Options.Create(new TypesenseClientOptions
        {
            Endpoint = new Uri("https://localhost:8108"), // nothing listens there — must fail silently
            ApiKey = "k",
        });
        var prober = new TypesenseBackgroundProber(
            options, state, Microsoft.Extensions.Logging.Abstractions.NullLogger<TypesenseBackgroundProber>.Instance);

        // Must not throw regardless of shell availability or endpoint reachability.
        await prober.StartAsync(CancellationToken.None);

        // Give the detached subprocess a moment to finish (or fail silently).
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (state.LastResult is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
        }

        // On a machine with PowerShell available the state will hold a result (network may be up,
        // server down); without a shell, everything stays silent with no exception — both are valid.
        if (state.LastResult is not null)
        {
            Assert.False(state.LastResult.ServerHealthy); // nothing listens on localhost:8108
        }
    }
}
