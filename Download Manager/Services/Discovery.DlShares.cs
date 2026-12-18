using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string DlUpload = "dlupload.com";
    private const string DnbShare = "dnbshare.com";
    private static readonly string[] DlUploadDomains = { DlUpload, "khabarbabal.online", "dlsharefile.com" };
    private static readonly Regex DlUploadPath = new(
        @"\A/(?:download/)?file(?:detail)?/(?<id>[a-z0-9]+)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DnbPagePath = new(@"\A/download/[^/]+\.(?:mp3|html)\z", RegexOptions.IgnoreCase);
    private static readonly Regex DnbCountdown = new(@"\bvar\s+c\s*=\s*(?<seconds>[0-9]+)\s*;", RegexOptions.CultureInvariant);
    private readonly ConditionalWeakTable<DownloadFile, SemaphoreSlim> dlShareRenewals = new();

    private static string DlShareProvider(Uri address)
    {
        if (IsPostVideoAddress(address, DnbShare) && DnbPagePath.IsMatch(address.AbsolutePath)) return DnbShare;
        return DlUploadDomains.Any(domain => IsPostVideoAddress(address, domain)) && DlUploadPath.IsMatch(address.AbsolutePath) ? DlUpload : null;
    }

    private static bool IsDlShareDelivery(Uri target, string provider) =>
        target is { Scheme: "https" } && IsDebridPublicLink(target) &&
        (provider == DlUpload ? DlUploadDomains.Any(domain => IsHost(target, domain)) : IsHost(target, DnbShare));

    private static SavedHttpPolicy DlSharePolicy(string provider) => provider == DnbShare
        ? new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 1, ProbeRanges: true, MaximumChunks: 2)
        : new SavedHttpPolicy(false, false, 0);

    private static bool IsDlShareFile(HttpResponseMessage response, string provider) => response.IsSuccessStatusCode &&
        (HasAnonymousAttachment(response) || provider == DnbShare &&
            response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true);

    private static Uri DnbDownloadMode(Uri target)
    {
        var values = HttpUtility.ParseQueryString(target.Query);
        if (values["play"] != "1") return target;
        values["play"] = "0";
        return new UriBuilder(target) { Query = values.ToString() }.Uri;
    }

    private async Task<(Uri Address, string Title)> ResolveDlShare(Uri source, string provider, bool allowBrowser, CancellationToken token)
    {
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        using var response = await GetFollowing(page, token, (_, target) =>
        {
            if (!IsDlShareDelivery(target, provider)) throw new InvalidDataException("The share redirected outside its file service.");
        });
        if (IsDlShareFile(response, provider)) return (response.RequestMessage.RequestUri, AnonymousAttachment(response).Name);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
        page = response.RequestMessage.RequestUri;
        string html = await ReadText(response.Content, token);
        string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) title = Uri.UnescapeDataString(page.Segments.Last().Trim('/'));
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority));
        if (!ShareChallenge.IsMatch(html))
        {
            var link = ReadDlShareLink(html, page, provider);
            if (link != null) return (link, FileNames.Safe(title));
            foreach (Match form in TakefileForms.Matches(html))
            {
                string attributes = form.Groups["attributes"].Value;
                bool expected = provider == DnbShare ? ReadHtmlAttribute(attributes, "id") == "dlform" :
                    ReadHtmlAttribute(attributes, "action").IndexOf("/Download/", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!expected || !ReadHtmlAttribute(attributes, "method").Equals("post", StringComparison.OrdinalIgnoreCase) ||
                    !Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "action")), out var action) ||
                    !IsTakefileOrigin(origin, action)) continue;
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
                {
                    string attrs = input.Groups["attributes"].Value;
                    string name = ReadHtmlAttribute(attrs, "name");
                    if (name.Length == 0 || ReadHtmlAttribute(attrs, "type") is ("submit" or "button")) continue;
                    if (provider == DnbShare && name.StartsWith("dlform-", StringComparison.Ordinal)) name = name.Substring(7);
                    fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
                }
                int delay = 0;
                if (provider == DnbShare && !int.TryParse(DnbCountdown.Match(html).Groups["seconds"].Value, out delay)) delay = 10;
                if (delay > 120) break;
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), token);
                using var submit = new HttpRequestMessage(HttpMethod.Post, action);
                if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
                {
                    var session = new CookieContainer();
                    foreach (string cookie in cookies)
                        try { session.SetCookies(page, cookie); }
                        catch (CookieException) { }
                    string header = session.GetCookieHeader(action);
                    if (header.Length > 0) submit.Headers.TryAddWithoutValidation("Cookie", header);
                }
                submit.Headers.Referrer = page;
                submit.Content = new FormUrlEncodedContent(fields);
                using var result = await SendForHeaders(submit, token);
                if ((int)result.StatusCode is 301 or 302 or 303 && result.Headers.Location != null)
                {
                    var target = new Uri(action, result.Headers.Location);
                    if (IsDlShareDelivery(target, provider) && target != page)
                        return (provider == DnbShare ? DnbDownloadMode(target) : target, FileNames.Safe(title));
                }
                if (result.IsSuccessStatusCode && result.Content.Headers.ContentType?.MediaType == "text/html" &&
                    ReadDlShareLink(await ReadText(result.Content, token), action, provider) is { } delivered)
                    return (delivered, FileNames.Safe(title));
                break;
            }
        }
        if (!allowBrowser || RequestBrowserLink == null) return default;
        var (selected, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        return IsDlShareDelivery(selected, provider) && selected != page ? (selected, FileNames.Safe(title)) : default;
    }

    private static Uri ReadDlShareLink(string html, Uri page, string provider)
    {
        foreach (Match row in AlphaEpisodeAnchors.Matches(html))
        {
            string attrs = row.Groups["attributes"].Value;
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href"));
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(row.Groups["label"].Value, "")).Trim();
            if (href.Length == 0 || !Uri.TryCreate(page, href, out var link) || link == page || !IsDlShareDelivery(link, provider)) continue;
            bool play = provider == DnbShare && HttpUtility.ParseQueryString(link.Query)["play"] is "0" or "1";
            if (play || Regex.IsMatch(attrs, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase) ||
                label.Equals("Download file", StringComparison.OrdinalIgnoreCase))
                return play ? DnbDownloadMode(link) : link;
        }
        return null;
    }

    private async Task<Package> DiscoverDlShare(Uri source, string destination, CancellationToken token, bool allowBrowser = true)
    {
        string provider = DlShareProvider(source);
        if (provider == null) return null;
        var (address, title) = await ResolveDlShare(source, provider, allowBrowser, token);
        if (address == null) return null;
        var package = await DiscoverHttpAttachment(source, address, destination, token,
            target => IsDlShareDelivery(target, provider), getOnUnsupportedHead: true, allowInline: true);
        if (package == null && provider == DnbShare)
        {
            using var media = await GetFollowing(address, token, (_, target) =>
            {
                if (!IsDlShareDelivery(target, provider)) throw new InvalidDataException("DNB Share redirected outside its file service.");
            }, HttpMethod.Head);
            if (!IsDlShareFile(media, provider)) return null;
            package = new Package { Source = source, Destination = destination };
            string audioName = FileNames.Safe(Path.HasExtension(title) ? title : title + ".mp3");
            AddDirect(package, media.RequestMessage.RequestUri, audioName, media.Content.Headers.ContentLength);
        }
        if (package == null) return null;
        var file = package.Files[0];
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(file.Url.AbsoluteUri);
        file.Url = page;
        file.FFilePage = new PublishedFilePage(provider, page, null, null);
        file.HttpPolicy = DlSharePolicy(provider);
        if (!Path.HasExtension(file.Name))
        {
            if (provider == DnbShare) title = Path.GetFileNameWithoutExtension(title) + ".mp3";
            file.Name = package.Name = FileNames.Safe(title);
            file.Category = FileNames.Category(file.Name);
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedDlShare(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        string provider = saved.EngineHost is "dnbsharecom" or DnbShare ? DnbShare : DlUpload;
        var page = DlShareProvider(saved.Url) == provider ? saved.Url :
            DlShareProvider(source) == provider && IsDlShareDelivery(saved.Url, provider) ? source : null;
        if (page == null) return null;
        var package = await DiscoverDlShare(page, destination, token, allowBrowser: false);
        var candidate = package?.Files.SingleOrDefault();
        return candidate != null && string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved)) : null;
    }

    private async Task<HttpResponseMessage> OpenDlShare(DownloadFile file, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        string provider = file.FFilePage.Provider;
        Uri page = file.FFilePage.Page;
        if (DlShareProvider(page) != provider) throw new InvalidDataException("The saved share page is invalid.");
        async Task<HttpResponseMessage> Open(Uri address)
        {
            var response = await OpenAdditionalUFile(file, page, address, target => IsDlShareDelivery(target, provider), range, token);
            return RequireSavedDeliverySize(response, file, provider);
        }
        var gate = dlShareRenewals.GetValue(file, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(token);
        try
        {
            if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var saved) &&
                IsDlShareDelivery(saved, provider))
            {
                var response = await Open(saved);
                if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                    return response;
                response.Dispose();
            }
            var package = await DiscoverDlShare(page, null, token);
            var current = package?.Files.SingleOrDefault();
            if (current == null || file.Size.HasValue && file.Size != current.Size ||
                !Uri.TryCreate(SavedAccount.ReadProtectedValue(current.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var address))
                throw new IOException("The share did not return the saved file.");
            var renewed = await Open(address);
            if (renewed.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = current.GeneratedLinkProtectedDelivery;
            return renewed;
        }
        finally { gate.Release(); }
    }
}
