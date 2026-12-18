using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri VivaFeed = new("https://media.mtvnservices.com/pmt/e1/access/index.html");
    private static readonly string[] VivaDomains =
    {
        "mtv.de", "mtv.com", "mtv.com.au", "mtv.co.uk", "mtviggy.com", "mtvdesi.com", "mtvk.com", "mtvu.com",
        "southpark.de", "southpark.cc.com", "southparkstudios.com", "cc.com", "funnyclips.cc", "comedycentral.tv",
        "nick.de", "tvland.com", "spike.com"
    };
    private static readonly Regex VivaId = new(@"\Amgid:[a-zA-Z]+:[a-zA-Z0-9_-]+:[a-zA-Z0-9.-]+:[a-zA-Z0-9_-]+\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex VivaData = new(@"\bwindow\.__DATA__\s*=\s*(?<start>\{)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string VivaLegacyId(Uri source) => source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(source) && source.Host == "viacommgid" && VivaId.IsMatch(source.AbsolutePath.Trim('/'))
        ? source.AbsolutePath.Trim('/') : null;

    private static string VivaProvider(Uri source) => VivaDomains.FirstOrDefault(domain => IsPostVideoAddress(source, domain));

    private static bool VivaMediaEndpoint(Uri address) => IsPublishedFileDelivery(address) &&
        (IsHost(address, "mtvnservices.com") || IsHost(address, "mtvi.com"));

    private sealed record VivaPart(string Id, int Index, Uri Asset, string Name, Uri Poster, Uri[] Captions);

    private async Task<List<VivaPart>> ReadVivaParts(Uri source, CancellationToken token, string chosen = null)
    {
        if (VivaLegacyId(source) is { } legacy) return await ReadVivaFeed(legacy, null, token);
        string provider = VivaProvider(source);
        if (provider == null) return new List<VivaPart>();
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), provider, token);
        if (html == null || ShareChallenge.IsMatch(html)) return new List<VivaPart>();
        var roots = IJsonObjects(ReadScriptObject(html, VivaData)).Select(node => Get(node, "uri"))
            .Where(value => VivaId.IsMatch(value ?? "") && (chosen == null || value == chosen)).Distinct().Take(16);
        var results = new List<VivaPart>();
        foreach (string id in roots) results.AddRange(await ReadVivaFeed(id, page, token));
        return results;
    }

    private async Task<List<VivaPart>> ReadVivaFeed(string id, Uri referrer, CancellationToken token)
    {
        var query = HttpUtility.ParseQueryString("");
        query["uri"] = id;
        query["configtype"] = "edge";
        if (referrer != null) query["ref"] = referrer.GetLeftPart(UriPartial.Path) + referrer.Query;
        var data = await ReadSProviderJson(new UriBuilder(VivaFeed) { Query = query.ToString() }.Uri, token) as Dictionary<string, object>;
        var feed = Map(data, "feed");
        string title = Get(feed, "title");
        var parts = ArdObjects(feed, "items");
        var result = new List<VivaPart>();
        if (string.IsNullOrWhiteSpace(title)) return result;
        var poster = ReadMediaLink(VivaFeed, Get(Map(feed, "image"), "url"));
        for (int index = 0; index < parts.Length; index++)
        {
            var group = Map(parts[index], "group");
            var address = ReadMediaLink(VivaFeed, Get(group, "content"));
            if (!VivaMediaEndpoint(address)) continue;
            var options = HttpUtility.ParseQueryString(address.Query);
            options["acceptMethods"] = "hls";
            options["format"] = "json";
            var media = await ReadSProviderJson(new UriBuilder(address) { Query = options.ToString() }.Uri, token);
            var rows = IJsonObjects(media).ToList();
            var playlist = rows.Where(row => string.Equals(Get(row, "method"), "hls", StringComparison.OrdinalIgnoreCase))
                .Select(row => ReadMediaLink(address, Get(row, "src")))
                .FirstOrDefault(link => link != null && IsPlaylist(link));
            if (playlist == null) continue;
            var captions = rows.Where(row => string.Equals(Get(row, "format"), "vtt", StringComparison.OrdinalIgnoreCase))
                .Select(row => ReadMediaLink(address, Get(row, "src"))).Where(IsPublishedFileDelivery).Distinct().ToArray();
            string name = FileNames.Safe(WebUtility.HtmlDecode(parts.Length > 1 ? $"{title} Part {index + 1:00}" : title));
            result.Add(new VivaPart(id, index, playlist, name, poster, captions));
        }
        return result;
    }

    private async Task<IReadOnlyList<Package>> DiscoverViva(Uri source, string destination, CancellationToken token)
    {
        if (VivaLegacyId(source) == null && VivaProvider(source) == null) return null;
        var parts = await ReadVivaParts(source, token);
        var packages = new List<Package>();
        foreach (var part in parts)
        {
            var selection = HttpUtility.ParseQueryString("");
            selection["viva"] = part.Id;
            selection["part"] = part.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var saved = new UriBuilder(source) { Fragment = selection.ToString() }.Uri;
            var package = await DiscoverHlsPackage(saved, part.Asset, part.Name, destination, token,
                VivaLegacyId(source) == null ? source : null);
            if (package == null) continue;
            if (part.Index == 0 && part.Poster != null) AddEGalleryFile(package, part.Poster, part.Name + "-thumb.jpg");
            for (int index = 0; index < part.Captions.Length; index++)
                AddEGalleryFile(package, part.Captions[index], part.Name + $"-{index + 1}.vtt");
            packages.Add(package);
        }
        return packages.Count == 0 ? null : packages;
    }

    private static bool IsVivaSelection(Uri address) => (VivaLegacyId(address) != null || VivaProvider(address) != null) &&
        HttpUtility.ParseQueryString(address.Fragment.TrimStart('#'))["viva"] != null;

    private async Task<DownloadFile> ResolveQueuedViva(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Dash != null || saved.Hds != null) return null;
        var page = IsVivaSelection(saved.Url) || VivaLegacyId(saved.Url) != null ? saved.Url : source;
        if (VivaLegacyId(page) == null && VivaProvider(page) == null) return null;
        var packages = await DiscoverViva(page, destination, token);
        if (packages == null) return null;
        if (saved.Hls != null || IsVivaSelection(saved.Url) || saved.Size is not > 0)
        {
            var matching = packages.Select(package => MatchQueuedHlsVariant(saved, package)).OfType<DownloadFile>()
                .Where(file => !IsVivaSelection(saved.Url) || file.Url.Fragment == saved.Url.Fragment).Take(2).ToArray();
            if (matching.Length == 1) return matching[0];
        }
        return await MatchQueuedSCollection(saved, page, packages, probeDirect: true, token);
    }

    private async Task<Uri> RenewVivaSelection(Uri address, CancellationToken token)
    {
        var selection = HttpUtility.ParseQueryString(address.Fragment.TrimStart('#'));
        string id = selection["viva"];
        if (!VivaId.IsMatch(id ?? "") || !int.TryParse(selection["part"], out int index) || index < 0)
            throw new IOException("The saved video selection is invalid.");
        var parts = await ReadVivaParts(new UriBuilder(address) { Fragment = "" }.Uri, token, id);
        return parts.FirstOrDefault(part => part.Id == id && part.Index == index)?.Asset ??
            throw new IOException("The video service did not renew the selected part.");
    }
}
