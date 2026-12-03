using Typesense;

namespace CommunityToolkit.Aspire.Typesense.Client;

/// <summary>
/// Options for the Aspire Typesense client integration.
/// Bound from the <see cref="SectionName"/> configuration section, or provided via
/// <see cref="AspireTypesenseExtensions.AddTypesenseClient(IHostApplicationBuilder, string, Action{TypesenseClientOptions}?)" />.
/// </summary>
public sealed class TypesenseClientOptions
{
    /// <summary>Configuration section this options type binds from.</summary>
    public const string SectionName = "Aspire:Typesense";

    /// <summary>Base endpoint of the Typesense server, e.g. <c>https://localhost:8108</c>. Ignored in simulation mode.</summary>
    public Uri? Endpoint { get; set; }

    /// <summary>Admin API key used for all operations. Ignored in simulation mode.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Optional separate key used for search-only operations. Falls back to <see cref="ApiKey"/>.</summary>
    public string? SearchApiKey { get; set; }

    /// <summary>Gets or sets a value indicating whether the Typesense health check is disabled.</summary>
    public bool DisableHealthChecks { get; set; }

    /// <summary>Gets or sets a value indicating whether OpenTelemetry tracing is disabled.</summary>
    public bool DisableTracing { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the silent background network/health probe
    /// (an independent, hidden PowerShell subprocess started when the client initializes) is disabled.
    /// Real mode only; probe results are exposed via <see cref="TypesenseProbeState"/> and never
    /// trigger notifications or fallbacks.
    /// </summary>
    public bool DisableBackgroundProbe { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the in-memory simulation is used instead of a real
    /// Typesense server. Set this via the
    /// <c>CommunityToolkit.Aspire.Typesense.Simulation</c> package's <c>UseSimulation()</c> extension,
    /// which also registers the in-memory engine factory.
    /// </summary>
    public bool Simulation { get; set; }

    /// <summary>
    /// Factory that creates the simulated <see cref="ITypesenseClient"/> when <see cref="Simulation"/> is
    /// enabled. Set by the simulation package; if <see cref="Simulation"/> is <c>true</c> and this is
    /// <c>null</c>, registration fails with an informative error.
    /// </summary>
    public Func<ITypesenseClient>? SimulationFactory { get; set; }

    /// <summary>
    /// A pre-built simulation instance to register instead of creating a fresh one.
    /// Useful for sharing one simulated server across a test suite.
    /// </summary>
    public ITypesenseClient? SimulationInstance { get; set; }
}
