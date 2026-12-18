using System.Collections;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GirlsReleased = "girlsreleased.com";
    private static readonly Uri GirlsReleasedApi = new("https://www.girlsreleased.com/api/0.3/");
    private static readonly Regex GirlsReleasedSet = new(@"\A/?set/(?<value>[0-9]{1,18})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GirlsReleasedSite = new(@"\A/?sites?/(?<site>[a-z0-9_.-]{1,120})(?:/model/(?<model>[0-9]{1,18})(?:/[^/]+)?)?/?\z", RegexOptions.IgnoreCase);
    private static readonly string[] GoldeselHosts = { "goldesel.bz", "goldesel.to", "goldesel.sx", "saugen.to", "laden.to", "blockbuster.to" };
    private static readonly Regex GoldeselPage = new(@"\A/(?!history/)[a-z0-9]+(?:/[a-z0-9-]+)?/[0-9]+-[^/]{4,}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GoldeselMirror = new("""\bdata\s*=\s*["'](?<value>[a-z0-9_.-]+(?:;[a-z0-9_.-]+){4,8})["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GoldeselFile = new("""\burl\s*=\s*["'](?<url>https?://[^"'<>\s]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<DownloadFile> ResolveQueuedGirlsReleased(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || !IsPublishedFileDelivery(saved.Url) ||
            FileNames.Category(saved.Url.AbsolutePath) != FileCategory.Images) return null;
        string Route(Uri address) => address.Fragment.Length > 1 ? address.Fragment.TrimStart('#') : address.AbsolutePath;
        bool IsGallery(Uri address) => IsPostVideoAddress(address, GirlsReleased) &&
            (GirlsReleasedSet.IsMatch(Route(address)) || GirlsReleasedSite.IsMatch(Route(address)));
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var origins = ReadQueuedStreamPages(saved, source, IsGallery)
            .Concat(ReadQueuedDescriptorPages(saved, IsGallery))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"))).Where(IsGallery).Distinct().ToArray();
        var sets = origins.Where(address => GirlsReleasedSet.IsMatch(Route(address))).ToArray();
        if (sets.Select(address => FilePageValue(GirlsReleasedSet, Route(address))).Distinct(StringComparer.Ordinal).Skip(1).Any())
            return null;
        var collections = origins.Where(address => GirlsReleasedSite.IsMatch(Route(address)))
            .GroupBy(address => Route(address).Trim('/'), StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var gallery = sets.FirstOrDefault() ?? (collections.Length == 1 ? collections[0].First() : null);
        if (gallery == null) return null;
        var listing = await DiscoverGirlsReleased(gallery, destination, token, includeExternal: false);
        bool SameImage(Uri address) => IsPublishedFileDelivery(address) &&
            address.GetLeftPart(UriPartial.Path) == saved.Url.GetLeftPart(UriPartial.Path);
        var matches = listing?.SelectMany(set => set.Files.Where(item => SameImage(item.Url))
            .Select(item => (set.Source, Item: item))).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var match = await RestorePublicListedFile(saved, matches[0].Item, matches[0].Source, SameImage, token, allowUnknownSize: true);
        if (match != null) match.RelativeFolder = saved.RelativeFolder;
        return match;
    }

    private async Task<IReadOnlyList<Package>> DiscoverGirlsReleased(Uri source, string destination, CancellationToken token,
        bool includeExternal = true)
    {
        if (!IsPostVideoAddress(source, GirlsReleased)) return null;
        string path = source.Fragment.Length > 1 ? source.Fragment.TrimStart('#') : source.AbsolutePath;
        string set = FilePageValue(GirlsReleasedSet, path);
        var collection = GirlsReleasedSite.Match(path);
        var sets = new HashSet<string>();
        var external = new HashSet<Uri>();
        if (set.Length != 0) sets.Add(set);
        else if (collection.Success)
        {
            string site = collection.Groups["site"].Value;
            string model = collection.Groups["model"].Value;
            string endpoint = "sets/site/" + Uri.EscapeDataString(site) +
                (model.Length > 0 ? "/model/" + model + "/sort/date" + model : "/sort/date");
            var list = await GetJson(new Uri(GirlsReleasedApi, endpoint), token);
            foreach (var row in GirlsRows(GirlsCell(list, "sets")))
            {
                string id = GirlsString(row, 0);
                if (id != null && GirlsReleasedSet.IsMatch("set/" + id)) sets.Add(id);
                string raw = GirlsString(row, 2);
                if (Uri.TryCreate(raw, UriKind.Absolute, out var address) && IsDebridPublicLink(address) &&
                    !IsHost(address, GirlsReleased)) external.Add(address);
                if (sets.Count >= 500) break;
            }
        }
        else return null;
        var packages = new List<Package>();
        foreach (string id in sets)
        {
            token.ThrowIfCancellationRequested();
            var endpoint = new Uri(GirlsReleasedApi, "set/" + id);
            Dictionary<string, object> data;
            try { data = await GetJson(endpoint, token); }
            catch (System.Net.Http.HttpRequestException) when (sets.Count > 1 && !token.IsCancellationRequested) { continue; }
            var row = GirlsCell(data, "set") as IList;
            if (row == null || row.Count <= 4) continue;
            string website = GirlsString(row, 3);
            string title = GirlsString(row, 1);
            string model = row.Count > 5 ? GirlsRows(row[5]).Select(item => GirlsString(item, 1)).FirstOrDefault() : null;
            string name = FileNames.Safe(string.Join(" - ", new[] { website, model, "Set " + id, title }.Where(text => !string.IsNullOrWhiteSpace(text))));
            var package = new Package { Source = new Uri("https://girlsreleased.com/set/" + id), Destination = destination, Name = name };
            var seen = new HashSet<Uri>();
            foreach (var image in GirlsRows(row[4]))
            {
                var address = ReadMediaLink(endpoint, GirlsString(image, 3));
                if (address == null || !seen.Add(address) ||
                    IsHost(address, GirlsReleased) && GirlsReleasedSet.IsMatch(address.AbsolutePath)) continue;
                AddEGalleryFile(package, address, GirlsString(image, 5));
            }
            if (package.Files.Count > 0) packages.Add(package);
        }
        if (includeExternal && external.Count != 0)
            packages.AddRange(await DiscoverBundleTargets(external.Take(100), destination, token));
        return packages;
    }

    private static object GirlsCell(Dictionary<string, object> values, string key) => values != null && values.TryGetValue(key, out var value) ? value : null;
    private static string GirlsString(IList row, int offset) =>
        row.Count > offset && row[offset] != null ? Convert.ToString(row[offset], System.Globalization.CultureInfo.InvariantCulture) : null;
    private static IEnumerable<IList> GirlsRows(object values) =>
        values is IList cells ? cells.OfType<IList>() : Enumerable.Empty<IList>();

    private async Task<IReadOnlyList<Package>> DiscoverGoldesel(Uri source, string destination, CancellationToken token)
    {
        string domain = GoldeselHosts.FirstOrDefault(host => IsPostVideoAddress(source, host));
        if (domain == null || !GoldeselPage.IsMatch(source.AbsolutePath)) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" };
        if (domain is not ("goldesel.bz" or "goldesel.to")) start.Host = "goldesel.bz";
        var jar = new CookieContainer();
        var origin = new Uri(start.Uri.GetLeftPart(UriPartial.Authority));
        var (page, html) = await ReadScopedMemberPage(origin, start.Uri, jar, token, siteName: "Goldesel");
        var targets = new HashSet<Uri>();
        foreach (string id in GoldeselMirror.Matches(html).Cast<Match>().Select(match => match.Groups["value"].Value).Distinct().Take(100))
        {
            var (_, body) = await ReadScopedMemberPage(origin, new Uri(origin, "/res/links"), jar, token,
                new Dictionary<string, string> { ["data"] = id }, "Goldesel", request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                });
            foreach (Match match in GoldeselFile.Matches(body))
                if (Uri.TryCreate(WebUtility.HtmlDecode(match.Groups["url"].Value), UriKind.Absolute, out var target) && IsDebridPublicLink(target))
                    targets.Add(target);
        }
        if (targets.Count == 0 && RequestBrowserLink != null)
        {
            var (address, _) = await RequestBrowserLink(page, token);
            if (IsDebridPublicLink(address) && !GoldeselHosts.Any(host => IsHost(address, host)))
                targets.Add(address);
        }
        var packages = await DiscoverBundleTargets(targets, destination, token);
        string name = EGalleryTitle(page, html);
        foreach (var package in packages) package.Name = name;
        return packages;
    }
}
