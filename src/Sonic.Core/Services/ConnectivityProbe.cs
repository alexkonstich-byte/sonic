using Microsoft.Extensions.Logging;
using Sonic.Core.Abstractions;

namespace Sonic.Core.Services;

/// <summary>Is there a working internet connection at all (not just to YouTube)?</summary>
public interface IConnectivityProbe
{
    Task<bool> IsOnlineAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Asks a few well-known sites at once; any HTTP answer means the computer is online. YouTube is deliberately not
/// one of them: when only YouTube fails (blocked, throttled) downloads should fail and suggest zapret, not wait.
/// </summary>
public sealed class ConnectivityProbe(IHttpClientFactory httpFactory, ILogger<ConnectivityProbe> logger) : IConnectivityProbe
{
    private static readonly string[] Targets =
    [
        "https://www.google.com/generate_204",
        "https://ya.ru/",
        "https://cloudflare.com/cdn-cgi/trace",
    ];

    public async Task<bool> IsOnlineAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var http = httpFactory.CreateClient(DependencyService.HttpClientName);
        var tasks = Targets.Select(async url =>
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, url);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                return false;
            }
        }).ToList();

        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks).ConfigureAwait(false);
            if (await done.ConfigureAwait(false))
            {
                timeout.Cancel();
                return true;
            }

            tasks.Remove(done);
        }

        logger.LogInformation("No internet connection: none of {Count} sites answered", Targets.Length);
        return false;
    }
}
