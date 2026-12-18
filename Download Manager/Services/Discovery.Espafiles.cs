using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Espafiles = "espafiles.com";
    private const string Bajafiles = "bajafiles.com";
    private static readonly Regex EspafilesPath = new(@"\A/f/(?<id>[a-zA-Z0-9_-]{1,128})/?\z", RegexOptions.CultureInvariant);

    private async Task<Package> DiscoverEspafiles(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Espafiles) && !IsPostVideoAddress(source, Bajafiles)) return null;
        var match = EspafilesPath.Match(source.AbsolutePath);
        if (!match.Success) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(page, token, (_, target) =>
        {
            if (!IsEspafilesDelivery(target)) throw new InvalidDataException("Espafiles redirected outside its site.");
        });
        if (!response.IsSuccessStatusCode) return null;
        var actual = response.RequestMessage.RequestUri;
        var delivery = new Uri(actual, "/get/" + match.Groups["id"].Value);
        var package = await DiscoverHttpAttachment(page, delivery, destination, token, IsEspafilesDelivery, getOnUnsupportedHead: true,
            savedHeaders: new Dictionary<string, string> { ["Referer"] = actual.AbsoluteUri });
        if (package != null)
        {
            var file = package.Files[0];
            file.Url = delivery;
            file.EspafilesReferrer = actual;
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 2);
        }
        return package;
    }

    private static bool IsEspafilesDelivery(Uri uri) => uri is { Scheme: "https" } &&
        (IsPostVideoAddress(uri, Espafiles) || IsPostVideoAddress(uri, Bajafiles));

    private async Task<DownloadFile> ResolveQueuedEspafiles(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        bool IsShare(Uri uri) => IsEspafilesDelivery(uri) && EspafilesPath.IsMatch(uri.AbsolutePath);
        var page = IsShare(file.Url) ? file.Url : IsShare(source) ? source : null;
        if (page == null || file.RequiresAccount) return null;
        if (file.Url != page && (!IsEspafilesDelivery(file.Url) ||
            file.Url.AbsolutePath != "/get/" + EspafilesPath.Match(page.AbsolutePath).Groups["id"].Value))
            return null;
        var current = (await DiscoverEspafiles(page, destination, token))?.Files.SingleOrDefault();
        return string.Equals(current?.Name, file.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file)) : null;
    }

    private Task<HttpResponseMessage> OpenEspafiles(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(file.Url, token, (request, target) =>
        {
            if (!IsEspafilesDelivery(target) || !IsEspafilesDelivery(file.EspafilesReferrer))
                throw new InvalidDataException("Espafiles redirected outside its file service.");
            request.Headers.Referrer = file.EspafilesReferrer;
            range(request, target);
        });
}
