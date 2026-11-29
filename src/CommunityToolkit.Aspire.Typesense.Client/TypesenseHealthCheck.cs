using Microsoft.Extensions.Diagnostics.HealthChecks;
using Typesense;

namespace CommunityToolkit.Aspire.Typesense.Client;

internal sealed class TypesenseHealthCheck(ITypesenseClient client) : IHealthCheck
{
    public const string HealthServiceName = "typesense";

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var health = await client.RetrieveHealth(cancellationToken).ConfigureAwait(false);
            return health.Ok
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("Typesense reported an unhealthy status.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Failed to reach the Typesense server.", ex);
        }
    }
}
