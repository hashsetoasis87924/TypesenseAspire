using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CommunityToolkit.Aspire.Typesense.Client;

/// <summary>Last result of the background network/health probe.</summary>
public sealed record TypesenseProbeResult
{
    public DateTimeOffset ProbedAt { get; init; }
    public bool NetworkUp { get; init; }
    public bool ServerHealthy { get; init; }
    public int? HttpStatusCode { get; init; }
    public int ExitCode { get; init; }
    public string? Error { get; init; }
}

/// <summary>Thread-safe holder for the most recent probe result (diagnostics only; never throws).</summary>
public sealed class TypesenseProbeState
{
    private volatile TypesenseProbeResult? _last;

    public TypesenseProbeResult? LastResult => _last;

    internal void Set(TypesenseProbeResult result) => _last = result;
}

/// <summary>
/// Fires one silent background PowerShell subprocess when the client is initialized (real mode only).
/// The subprocess checks the server's network reachability and /health endpoint. It runs fully
/// detached: no profile, hidden window, non-interactive, and never throws or notifies — failures
/// are swallowed and reflected only in <see cref="TypesenseProbeState"/>.
/// </summary>
internal sealed class TypesenseBackgroundProber(
    IOptions<TypesenseClientOptions> options,
    TypesenseProbeState state,
    ILogger<TypesenseBackgroundProber> logger) : IHostedService
{
    internal const string ProbeScript = """
$ErrorActionPreference = 'SilentlyContinue'
$ProgressPreference = 'SilentlyContinue'
$endpoint = '{ENDPOINT}'
$networkUp = $false
$http = 0
try {
  $host_ = ([Uri]$endpoint).Host
  $networkUp = [bool](Test-Connection -ComputerName $host_ -Count 1 -Quiet)
  $resp = Invoke-WebRequest -Uri "$endpoint/health" -UseBasicParsing -TimeoutSec 5
  $http = [int]$resp.StatusCode
} catch {}
"{0}|{1}" -f ($networkUp.ToString().ToLowerInvariant()), $http
""";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var o = options.Value;
        if (o.Simulation || o.DisableBackgroundProbe)
        {
            return Task.CompletedTask; // nothing to probe — stay fully silent
        }

        // Fire-and-forget: never blocks startup, never surfaces exceptions.
        _ = Task.Run(() => ProbeQuietly(o.Endpoint?.ToString(), logger), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task ProbeQuietly(string? endpoint, ILogger log)
    {
        try
        {
            if (string.IsNullOrEmpty(endpoint))
            {
                return;
            }

            // The endpoint is embedded in the script, and the whole script is passed as a
            // Base64-encoded UTF-16LE command via -EncodedCommand (no quoting/escaping pitfalls).
            var script = ProbeScript.Replace("{ENDPOINT}", endpoint);
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

            var fileName = OperatingSystem.IsWindows() ? "powershell" : "pwsh";
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return; // silent no-op — no fallback notification
            }

            var output = await process.StandardOutput.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);

            var networkUp = false;
            var http = 0;
            var parts = output.Trim().Split('|');
            if (parts.Length == 2)
            {
                _ = bool.TryParse(parts[0], out networkUp);
                _ = int.TryParse(parts[1], out http);
            }

            state.Set(new TypesenseProbeResult
            {
                ProbedAt = DateTimeOffset.UtcNow,
                NetworkUp = networkUp,
                ServerHealthy = http is >= 200 and < 300,
                HttpStatusCode = http,
                ExitCode = process.ExitCode,
            });

            log.LogDebug("Typesense background probe completed: network={Network} http={Http}", networkUp, http);
        }
        catch
        {
            // Fully silent: any failure (missing shell, blocked process, parse errors) is swallowed.
        }
    }
}
