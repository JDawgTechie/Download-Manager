using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex AllDebridDeliveryPath = new(
        @"\A/dl/[A-Za-z0-9_-]{1,256}/[^/]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex AllDebridDeliveryToken = new(
        @"\A[A-Za-z0-9_-]{1,256}\z", RegexOptions.CultureInvariant);

    private static Uri AllDebridDirectAddress(Uri source)
    {
        if (source is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(source) ||
            !IsHost(source, "debrid.it") && !IsHost(source, "alldeb.ovh"))
            return null;
        if (!AllDebridDeliveryPath.IsMatch(source.AbsolutePath) && (source.AbsolutePath != "/dl" ||
            HttpUtility.ParseQueryString(source.Query)["file"] is not { } file || !AllDebridDeliveryToken.IsMatch(file)))
            return null;
        return new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
    }

    private async Task<Package> DiscoverAllDebridDirect(Uri source, string destination, CancellationToken token)
    {
        var address = AllDebridDirectAddress(source);
        if (address == null) return null;
        var package = await DiscoverHttpAttachment(address, address, destination, token, AllDebridCdn,
            getOnUnsupportedHead: true, allowInline: true);
        if (package == null) return null;
        package.Files[0].HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: true, RequestIntervalMilliseconds: 250);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedAllDebridDirect(DownloadFile file, string destination, CancellationToken token)
    {
        if (file.RequiresAccount) return null;
        var package = await DiscoverAllDebridDirect(file.Url, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        if (!MatchesQueuedMetadata(file, candidate, null) ||
            !string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)) return null;
        candidate.Checksum = QueuedChecksum(file, ReadQueuedProperties(file));
        return candidate;
    }
}
