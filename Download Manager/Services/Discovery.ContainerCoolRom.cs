using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string ContainerCool = "container.cool";
    private const string CoolRomSavedPage = "#download-manager-coolrom";
    private static readonly Regex ContainerShare = new(@"\A/d/[a-zA-Z0-9]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ContainerFileId = new(@"\A[a-z0-9]{12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex CoolRomPage = new(@"\A/roms/[^/]+/(?<id>[0-9]+)/[^/]+\.php\z", RegexOptions.IgnoreCase);
    private static readonly Regex CoolRomLink = new(
        """(?:https?:)?//[^/"'\s]+/dli?/[0-9]+/[^<>"'\s]+|/dli?/[0-9]+/[^<>"'\s]+""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<IReadOnlyList<Package>> DiscoverContainerCool(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, ContainerCool) || !ContainerShare.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(new UriBuilder(source) { Scheme = "https", Port = -1 }.Uri, ContainerCool, token);
        if (html == null) return null;
        var seen = new HashSet<Uri>();
        var packages = new List<Package>();
        foreach (Match form in TakefileForms.Matches(html))
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string attrs = input.Groups["attributes"].Value;
                string name = ReadHtmlAttribute(attrs, "name");
                if (!string.IsNullOrEmpty(name)) fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
            }
            if (!fields.TryGetValue("op", out string operation) || operation != "download1" ||
                !fields.TryGetValue("id", out string id) || string.IsNullOrEmpty(id) || !ContainerFileId.IsMatch(id)) continue;
            string action = WebUtility.HtmlDecode(ReadHtmlAttribute(form.Groups["attributes"].Value, "action"));
            if (!Uri.TryCreate(page, action, out var target) || !IsDebridPublicLink(target)) continue;
            var file = new UriBuilder(target) { Scheme = "https", Port = -1, Path = "/" + id, Query = "", Fragment = "" }.Uri;
            if (!seen.Add(file)) continue;
            try
            {
                var attachment = await DiscoverHttpAttachment(source, file, destination, token,
                    next => next is { Scheme: "https" } && IsDebridPublicLink(next), getOnUnsupportedHead: true);
                if (attachment != null) packages.Add(attachment);
                else packages.AddRange(await DiscoverBundleTargets(new[] { file }, destination, token));
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or TimeoutException or InvalidDataException) { }
        }
        return packages.Count > 0 ? packages : null;
    }

    private static readonly Regex CoreNewsPage = new(@"\A/[a-zA-Z0-9-]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CoreNewsLinks = new(
        """<div\b[^>]*class\s*=\s*["'][^"']*\bcontenttext\b[^"']*["'][^>]*>(?<content>.*?)(?:<strong>\s*Tracklist\s*:|</article>|\z)""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<IReadOnlyList<Package>> DiscoverCoreNews(Uri source, string destination, CancellationToken token)
    {
        const string site = "corenews.me";
        if (!IsPostVideoAddress(source, site) || !CoreNewsPage.IsMatch(source.AbsolutePath)) return null;
        var (page, html) = await ReadPublicVideoPost(new UriBuilder(source) { Scheme = "https", Port = -1 }.Uri, site, token);
        if (html == null) return null;
        string content = CoreNewsLinks.Match(html).Groups["content"].Value;
        var targets = AlphaEpisodeAnchors.Matches(content).Cast<Match>()
            .Select(anchor => WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href")))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => Uri.TryCreate(page, value, out var address) ? address : null)
            .Where(address => IsDebridPublicLink(address) && !IsHost(address, site));
        var packages = await DiscoverBundleTargets(targets, destination, token);
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        foreach (var package in packages)
            if (title.Length > 0) package.Name = FileNames.Safe(title);
        return packages;
    }

    private static string CoolRomDomain(Uri address) => IsPostVideoAddress(address, "coolrom.com") ? "coolrom.com" :
        IsPostVideoAddress(address, "coolrom.com.au") ? "coolrom.com.au" : null;

    private static bool IsCoolRomFile(Uri address, string id) => address is { Scheme: "https" } &&
        CoolRomDomain(address) != null &&
        (address.AbsolutePath.StartsWith("/dl/" + id + "/", StringComparison.Ordinal) ||
         address.AbsolutePath.StartsWith("/dli/" + id + "/", StringComparison.Ordinal));

    private async Task<Package> DiscoverCoolRom(Uri source, string destination, CancellationToken token)
    {
        var package = await FindCoolRomDownload(source, destination, token);
        if (package != null)
            package.Files.Single().Url = new UriBuilder(package.Source) { Fragment = CoolRomSavedPage.Substring(1) }.Uri;
        return package;
    }

    private async Task<Package> FindCoolRomDownload(Uri source, string destination, CancellationToken token)
    {
        string domain = CoolRomDomain(source);
        if (domain == null) return null;
        var match = CoolRomPage.Match(source.AbsolutePath);
        if (!match.Success) return null;
        string id = match.Groups["id"].Value;
        var address = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, html) = await ReadPublicVideoPost(address, domain, token);
        if (html == null || page.AbsolutePath.EndsWith("/removed.php", StringComparison.OrdinalIgnoreCase)) return null;
        var (popup, markup) = await ReadPublicVideoPost(new Uri(page, "/dlpop.php?id=" + id), domain, token);
        if (markup == null) return null;
        foreach (Match link in CoolRomLink.Matches(WebUtility.HtmlDecode(markup)))
        {
            if (!Uri.TryCreate(popup, link.Value, out var target) || CoolRomDomain(target) == null) continue;
            var file = new UriBuilder(target) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            if (!IsCoolRomFile(file, id)) continue;
            var package = await DiscoverHttpAttachment(address, file, destination, token, candidate => IsCoolRomFile(candidate, id),
                getOnUnsupportedHead: true, allowInline: true);
            if (package == null) continue;
            package.Files[0].HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0);
            return package;
        }
        return null;
    }

    private async Task<DownloadFile> ResolveQueuedCoolRom(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (CoolRomDomain(saved.Url) == null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var original = CoolRomPage.IsMatch(saved.Url.AbsolutePath) ? saved.Url : source;
        if (CoolRomDomain(original) == null) return null;
        string id = CoolRomPage.Match(original.AbsolutePath).Groups["id"].Value;
        if (id.Length == 0 || !CoolRomPage.IsMatch(saved.Url.AbsolutePath) && !IsCoolRomFile(saved.Url, id)) return null;
        var package = await DiscoverCoolRom(original, destination, token);
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenCoolRom(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string id = CoolRomPage.Match(file.Url.AbsolutePath).Groups["id"].Value;
        var package = await FindCoolRomDownload(file.Url, null, token);
        var candidate = package?.Files.SingleOrDefault();
        if (id.Length == 0 || !MatchesQueuedMetadata(file, candidate, null))
            throw new IOException("CoolROM did not publish a file matching the saved download.");
        var response = await GetFollowing(candidate.Url, token, (request, target) =>
        {
            if (!IsCoolRomFile(target, id)) throw new InvalidDataException("The file redirected outside the selected CoolROM entry.");
            request.Headers.Referrer = package.Source;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("CoolROM returned a page instead of the saved download.");
        }
        return response;
    }
}
