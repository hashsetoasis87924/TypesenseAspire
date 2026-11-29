using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Typesense;
using Xunit;
using TypesenseAspire = CommunityToolkit.Aspire.Typesense.Client;
using CommunityToolkit.Aspire.Typesense.Simulation;

namespace CommunityToolkit.Aspire.Typesense.Client.Tests;

public record Song(string Id, string Title, string Artist, int Year, double Rating, string[] Tags);

public sealed class AspireTypesenseExtensionsTests
{
    private static IHostApplicationBuilder CreateBuilder(Dictionary<string, string?>? config = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(config);
        return builder;
    }

    private static Song[] Seed =
    [
        new("1", "Hello", "World", 2020, 4.0, ["t"]),
    ];

    [Fact]
    public void AddTypesenseClient_SimulationMode_ResolvesInMemoryClient()
    {
        var builder = CreateBuilder();
        builder.AddTypesenseClient("typesense", options =>
        {
            options.UseSimulation(s => s.WithCollection("songs", Seed));
        });

        var host = builder.Build();
        var client = host.Services.GetRequiredService<ITypesenseClient>();
        Assert.IsType<InMemoryTypesenseClient>(client);
    }

    [Fact]
    public async Task AddTypesenseClient_SimulationMode_SearchesSeededData()
    {
        var builder = CreateBuilder();
        builder.AddTypesenseClient("typesense", options => options.UseSimulation());
        var host = builder.Build();
        var client = host.Services.GetRequiredService<ITypesenseClient>();

        await client.CreateCollection(new Schema(
            "songs",
            new[]
            {
                new Field("id", FieldType.String),
                new Field("title", FieldType.String),
            }));

        await client.CreateDocument("songs", new Song("1", "Hello", "World", 2020, 4.0, ["t"]));
        var result = await client.Search<Song>("songs", new SearchParameters("hello", "title"));
        Assert.Equal(1, result.Found);
    }

    [Fact]
    public async Task HealthCheck_SimulationMode_IsHealthy()
    {
        var builder = CreateBuilder();
        builder.AddTypesenseClient("typesense", options => options.UseSimulation());
        var host = builder.Build();

        var healthCheckService = host.Services.GetRequiredService<HealthCheckService>();
        var report = await healthCheckService.CheckHealthAsync();
        Assert.True(report.Status == HealthStatus.Healthy, "Expected the simulated Typesense health check to be healthy.");
    }

    [Fact]
    public void AddTypesenseClient_ConnectionString_IsParsed()
    {
        var builder = CreateBuilder(new Dictionary<string, string?>
        {
            ["ConnectionStrings:typesense"] = "Endpoint=https://localhost:8108;Key=abc123",
        });
        builder.AddTypesenseClient("typesense");

        var options = builder.Build().Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<TypesenseClientOptions>>().Value;
        Assert.Equal(new Uri("https://localhost:8108"), options.Endpoint);
        Assert.Equal("abc123", options.ApiKey);
    }

    [Fact]
    public void AddTypesenseClient_ConfigSection_IsBound()
    {
        var builder = CreateBuilder(new Dictionary<string, string?>
        {
            ["Aspire:Typesense:Endpoint"] = "https://typesense.example.com:8108",
            ["Aspire:Typesense:ApiKey"] = "from-section",
            ["Aspire:Typesense:DisableHealthChecks"] = "true",
        });
        builder.AddTypesenseClient("typesense");

        var options = builder.Build().Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<TypesenseClientOptions>>().Value;
        Assert.Equal(new Uri("https://typesense.example.com:8108"), options.Endpoint);
        Assert.Equal("from-section", options.ApiKey);
        Assert.True(options.DisableHealthChecks);
    }

    [Fact]
    public async Task AddTypesenseClient_RealMode_MissingApiKey_ThrowsOnResolve()
    {
        var builder = CreateBuilder(new Dictionary<string, string?>
        {
            ["Aspire:Typesense:Endpoint"] = "https://localhost:8108",
        });
        builder.AddTypesenseClient("typesense");

        var host = builder.Build();
        var client = host.Services.GetRequiredService<ITypesenseClient>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RetrieveHealth());
    }

    [Fact]
    public void AddTypesenseClient_SharedSimulationInstance_IsSameInstance()
    {
        var shared = new InMemoryTypesenseClient();
        var builder = CreateBuilder();
        builder.AddTypesenseClient("typesense", options => options.UseSimulation(shared));

        var host = builder.Build();
        Assert.Same(shared, host.Services.GetRequiredService<ITypesenseClient>());
    }
}
