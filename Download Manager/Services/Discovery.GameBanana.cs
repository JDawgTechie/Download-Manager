using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GameBanana = "gamebanana.com";

    private static bool IsGameBananaDownload(Uri url) => url != null && url.Scheme == Uri.UriSchemeHttps &&
        url.IsDefaultPort && url.UserInfo.Length == 0 && IsHost(url, GameBanana);

    private static long? GameBananaModId(Uri source)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            source.Host is not (GameBanana or "www.gamebanana.com"))
            return null;

        var parts = source.AbsolutePath.Trim('/').Split('/');
        if (parts[0] != "mods" || parts.Length != 2 && (parts.Length != 3 || parts[1] != "download"))
            return null;
        return long.TryParse(parts.Last(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;
    }

    private static Uri GameBananaExternalAddress(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || !IsWeb(url) || !url.IsDefaultPort ||
            url.UserInfo.Length != 0 || url.IsLoopback || url.HostNameType != UriHostNameType.Dns ||
            !url.Host.Contains('.') || IsHost(url, GameBanana))
            return null;
        return url;
    }

    private async Task<DownloadFile> RestoreGameBananaDownload(DownloadFile saved, Uri address, Uri source, string destination,
        string checksum, CancellationToken token)
    {
        if (saved.RequiresAccount) return null;
        bool hasDelivery = IsGameBananaDownload(address) && GameBananaModId(address) == null;
        bool hasFileIdentity = checksum is { Length: 32 };
        if (!hasDelivery && !hasFileIdentity) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var pages = ReadQueuedStreamPages(saved, source, page => GameBananaModId(page).HasValue)
            .Concat(ReadQueuedDescriptorPages(saved, page => GameBananaModId(page).HasValue))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Where(page => GameBananaModId(page).HasValue).ToArray();
        if (pages.Length == 0 || pages.Select(GameBananaModId).Distinct().Skip(1).Any()) return null;
        var mod = await DiscoverGameBananaMod(pages[0], destination, token);
        var files = mod?.Files.Where(file => MatchesQueuedMetadata(saved, file, checksum) &&
            (hasDelivery && file.Url == address ||
                string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
                (hasFileIdentity || hasDelivery && saved.Size is > 0 && !saved.HasEstimatedSize &&
                    file.Url.GetLeftPart(UriPartial.Path) == address.GetLeftPart(UriPartial.Path)))).Take(2).ToArray();
        if (files?.Length != 1) return null;
        files[0].RelativeFolder = saved.RelativeFolder ?? files[0].RelativeFolder;
        return files[0];
    }

    private async Task<IReadOnlyList<Package>> DiscoverGameBananaPackages(Uri source, string destination,
        CancellationToken token, bool expandSources)
    {
        if (GameBananaModId(source) == null)
        {
            if (expandSources && IsWeb(source) && source.IsDefaultPort && source.UserInfo.Length == 0 &&
                source.Host is (GameBanana or "www.gamebanana.com") && source.AbsolutePath == "/linkfilter" &&
                GameBananaExternalAddress(HttpUtility.ParseQueryString(source.Query)["url"]) is { } linked)
                return await DiscoverPackagesCore(linked, destination, null, null, token, expandModSources: false);
            return null;
        }

        var alternate = expandSources ? new HashSet<Uri>() : null;
        var hosted = await DiscoverGameBananaMod(source, destination, token, alternate, allowBrowser: expandSources);
        var packages = new List<Package>();
        if (hosted != null) packages.Add(hosted);
        if (alternate != null)
            foreach (var link in alternate)
                try
                {
                    packages.AddRange(await DiscoverPackagesCore(link, destination, null, null, token, expandModSources: false));
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is HttpRequestException or IOException or InvalidDataException or TimeoutException or ArgumentException or InvalidOperationException)
                {
                }
        return packages.Count > 0 ? packages : null;
    }

    private async Task<Package> DiscoverGameBananaMod(Uri source, string destination, CancellationToken token,
        HashSet<Uri> alternate = null, bool allowBrowser = false)
    {
        if (GameBananaModId(source) is not long id) return null;

        Dictionary<string, object> profile;
        try
        {
            var endpoint = new Uri("https://gamebanana.com/apiv12/Mod/" + id.ToString(CultureInfo.InvariantCulture) + "/ProfilePage");
            using var response = await GetFollowing(endpoint, token, (_, address) =>
            {
                if (!IsGameBananaDownload(address))
                    throw new InvalidDataException("The GameBanana profile redirected outside GameBanana.");
            });
            if (!response.IsSuccessStatusCode)
            {
                if (!allowBrowser || RequestBrowserLink == null ||
                    response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)) return null;
                var (delivery, _) = await RequestBrowserLink(source, token);
                return IsGameBananaDownload(delivery) && delivery != source
                    ? await DiscoverHttpAttachment(source, delivery, destination, token, IsGameBananaDownload,
                        getOnUnsupportedHead: true)
                    : null;
            }
            profile = Parse(await ReadText(response.Content, token));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or ArgumentException or InvalidOperationException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(Get(profile, "_sName"))) return null;
        if (alternate != null && profile.TryGetValue("_aAlternateFileSources", out var sources) && sources is IList rows)
            foreach (var row in rows.OfType<Dictionary<string, object>>())
                if (GameBananaExternalAddress(Get(row, "url")) is { } link) alternate.Add(link);
        if (!profile.TryGetValue("_aFiles", out var entries) || entries is not IList files) return null;

        var package = new Package { Source = source, Destination = destination, Name = Get(profile, "_sName") };
        var seen = new HashSet<Uri>();
        foreach (var file in files.OfType<Dictionary<string, object>>())
        {
            string name = Get(file, "_sFile");
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') ||
                name.Any(char.IsControl) || !Uri.TryCreate(Get(file, "_sDownloadUrl"), UriKind.Absolute, out var url) ||
                !IsGameBananaDownload(url) || !seen.Add(url))
                continue;

            string version = Get(file, "_sVersion");
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = url, Size = Number(file, "_nFilesize"), Category = FileNames.Category(name),
                Checksum = ReadHexDigest(file, "_sMd5Checksum", 32),
                RelativeFolder = string.IsNullOrWhiteSpace(version) ? null : FileNames.Safe(package.Name + "_v" + version)
            });
        }

        return package.Files.Count > 0 ? package : null;
    }
}
