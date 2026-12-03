using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Typesense;
using Typesense.Setup;

namespace CommunityToolkit.Aspire.Typesense.Client;

/// <summary>
/// Adds Typesense client integration following the Aspire client-integration conventions:
/// DI registration, standard HTTP resilience, health checks and OpenTelemetry tracing.
/// Works in any .NET application — with or without Aspire.
/// </summary>
public static class AspireTypesenseExtensions
{
    /// <summary>Activity source used for OpenTelemetry tracing.</summary>
    public const string ActivitySourceName = "CommunityToolkit.Aspire.Typesense";

    /// <summary>
    /// Registers <see cref="ITypesenseClient"/> in the DI container, preconfigured with resilience,
    /// health checks and tracing. By default the client points at a real Typesense server; enable
    /// simulation (via the <c>CommunityToolkit.Aspire.Typesense.Simulation</c> package) to run
    /// fully in-memory instead.
    /// </summary>
    /// <param name="builder">The host application builder.</param>
    /// <param name="connectionName">
    /// Name used to resolve the connection string (<c>ConnectionStrings:{connectionName}</c>) and to
    /// register the health check. When no connection string is present, configuration is read from
    /// <c>Aspire:Typesense</c>.
    /// </param>
    /// <param name="configureSettings">Optional callback to configure <see cref="TypesenseClientOptions"/> inline.</param>
    /// <returns>The same <see cref="IHostApplicationBuilder"/> for chaining.</returns>
    public static IHostApplicationBuilder AddTypesenseClient(
        this IHostApplicationBuilder builder,
        string connectionName,
        Action<TypesenseClientOptions>? configureSettings = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(connectionName);

        builder.AddTypesenseClientCore(connectionName, configureSettings);

        return builder;
    }

    private static void AddTypesenseClientCore(
        this IHostApplicationBuilder builder,
        string connectionName,
        Action<TypesenseClientOptions>? configureSettings)
    {
        builder.Services.AddOptions<TypesenseClientOptions>()
            .Bind(builder.Configuration.GetSection(TypesenseClientOptions.SectionName));

        if (configureSettings is not null)
        {
            builder.Services.PostConfigure<TypesenseClientOptions>(o => configureSettings(o));
        }

        // Resolve endpoint/key from ConnectionStrings:{connectionName} when present.
        builder.Services.PostConfigure<TypesenseClientOptions>(o =>
        {
            if (builder.Configuration.GetConnectionString(connectionName) is { Length: > 0 } connectionString)
            {
                ApplyConnectionString(o, connectionString);
            }
        });

        if (!builder.Configuration.GetValue<bool>("Aspire:Typesense:DisableClientHttpClient"))
        {
            builder.Services.AddHttpClient("Typesense")
                .AddStandardResilienceHandler();
        }

        builder.Services.AddSingleton<ITypesenseClient>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<TypesenseClientOptions>>().Value;

            if (options.SimulationInstance is not null)
            {
                return options.SimulationInstance;
            }

            if (options.Simulation)
            {
                return options.SimulationFactory?.Invoke()
                    ?? throw new InvalidOperationException(
                        "Simulation is enabled but no simulation factory is registered. "
                        + "Reference the CommunityToolkit.Aspire.Typesense.Simulation package and call UseSimulation() on the options.");
            }

            var config = new Config
            {
                ApiKey = options.ApiKey ?? throw new InvalidOperationException(
                    "The Typesense API key is missing. Set ConnectionStrings:<connectionName> to 'Endpoint=...;Key=...', "
                    + $"or configure '{TypesenseClientOptions.SectionName}:ApiKey', or enable simulation via UseSimulation()."),
                SearchApiKey = options.SearchApiKey,
                Nodes = [CreateNode(options.Endpoint)]
            };

            return new TypesenseClient(Options.Create(config), sp.GetRequiredService<IHttpClientFactory>().CreateClient("Typesense"));
        });

        var optionsSnapshot = builder.Configuration
            .GetSection(TypesenseClientOptions.SectionName)
            .Get<TypesenseClientOptions>() ?? new TypesenseClientOptions();

        // Silent background network/health probe via an independent PowerShell subprocess.
        // The prober itself skips simulation mode / DisableBackgroundProbe at runtime.
        builder.Services.AddSingleton<TypesenseProbeState>();
        builder.Services.AddHostedService<TypesenseBackgroundProber>();

        if (!optionsSnapshot.DisableTracing)
        {
            builder.Services.AddOpenTelemetry()
                .WithTracing(tracing => tracing.AddSource(ActivitySourceName));
        }

        if (!optionsSnapshot.DisableHealthChecks)
        {
            builder.Services.AddHealthChecks()
                .AddCheck<TypesenseHealthCheck>(name: connectionName);
        }
    }

    private static void ApplyConnectionString(TypesenseClientOptions options, string connectionString)
    {
        foreach (var pair in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            var key = pair[..idx].Trim();
            var value = pair[(idx + 1)..].Trim();
            switch (key.ToUpperInvariant())
            {
                case "ENDPOINT" or "URI" or "URL":
                    options.Endpoint = new Uri(value);
                    break;
                case "KEY" or "APIKEY" or "API-KEY":
                    options.ApiKey = value;
                    break;
                case "SEARCHKEY" or "SEARCHAPIKEY":
                    options.SearchApiKey = value;
                    break;
            }
        }
    }

    private static Node CreateNode(Uri? endpoint)
    {
        if (endpoint is null)
        {
            throw new InvalidOperationException(
                "The Typesense endpoint is missing. Set ConnectionStrings:<connectionName> to 'Endpoint=...;Key=...', "
                + $"or configure '{TypesenseClientOptions.SectionName}:Endpoint', or enable simulation via UseSimulation().");
        }

        return new Node(endpoint.Host, endpoint.Port.ToString(), endpoint.Scheme);
    }
}
