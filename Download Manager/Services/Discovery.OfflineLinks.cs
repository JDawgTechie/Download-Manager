using System.IO;
using System.Net;
using System.Net.Http;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Lazy<HashSet<string>> HistoricalDownloadHosts = new(() =>
    {
        using var stream = typeof(Discovery).Assembly.GetManifestResourceStream("DownloadManager.HistoricalDownloadHosts.txt");
        using var reader = new StreamReader(stream);
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } host) hosts.Add(host);
        return hosts;
    });

    private async Task CheckHistoricalDownloadLink(Uri address, CancellationToken token)
    {
        if (!IsDebridPublicLink(address) || address.AbsolutePath.Length <= 1) return;
        string host = address.IdnHost.TrimEnd('.');
        int dot = host.IndexOf('.');
        if (!HistoricalDownloadHosts.Value.Contains(host) &&
            (dot < 0 || !HistoricalDownloadHosts.Value.Contains(host.Substring(dot + 1)))) return;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                throw new FileNotFoundException("The original download host reports that this file is offline.");
        }
        catch (HttpRequestException)
        {
            token.ThrowIfCancellationRequested();
        }
    }
}
