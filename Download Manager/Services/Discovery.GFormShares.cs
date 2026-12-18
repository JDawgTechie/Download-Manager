using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GetShared = "getshared.com";
    private const string GirlShare = "girlshare.ro";
    private static readonly Regex GirlSharePath = new(@"\A/(?<value>[0-9]+(?:\.[0-9]+)*)/?\z");
    private static readonly Regex GirlShareTitle = new("""\btitle\s*=\s*["'](?<value>[^"']+)["']|<title>\s*GirlShare\s*-\s*Download\s+(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GirlShareSize = new(@"</h3>\s*<br\s*/?>\s*(?<value>[^<]+?)\s*,", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private const string Gigabaza = "gigabaza.ru";
    private static readonly Regex GetSharedPath = new(@"\A/(?<value>[a-z0-9]{8})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex GetSharedCount = new("""\bid\s*=\s*["']stats-total["'][^>]*>\s*(?<value>[0-9]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GetSharedName = new("""\bclass\s*=\s*["']name["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GetSharedSize = new("""(?<value>[^<>]+)</b>\s*<br\s*/?>\s*Total size""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GigabazaPath = new(@"\A/download/(?<value>[0-9]{1,18})\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex GigabazaTitle = new(@"<h2\b[^>]*>\s*Страница скачивания\s+(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<Package> DiscoverGFormShare(Uri source, string destination, CancellationToken token)
    {
        string sharedId = IsPostVideoAddress(source, GetShared) ? FilePageValue(GetSharedPath, source.AbsolutePath) : "";
        string gigabazaId = IsPostVideoAddress(source, Gigabaza) ? FilePageValue(GigabazaPath, source.AbsolutePath) : "";
        string girlShareId = IsPostVideoAddress(source, GirlShare) ? FilePageValue(GirlSharePath, source.AbsolutePath) : "";
        if (sharedId.Length == 0 && gigabazaId.Length == 0 && girlShareId.Length == 0) return null;
        string site = sharedId.Length > 0 ? GetShared : gigabazaId.Length > 0 ? Gigabaza : GirlShare;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (_, html) = await ReadScopedMemberPage(start, start, new CookieContainer(), token, siteName: site);
        if (site == GetShared && html.IndexOf("Upload not found", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new FileNotFoundException("GetShared did not find the transfer.");
        string name = site == GetShared && FilePageValue(GetSharedCount, html) == "1" ? FilePageValue(GetSharedName, html) :
            site == Gigabaza ? FilePageValue(GigabazaTitle, html) : site == GirlShare ? FilePageValue(GirlShareTitle, html) : "";
        if (site == Gigabaza) name = name.Length == 0 ? gigabazaId : gigabazaId + "_" + name;
        else if (name.Length == 0) name = site == GirlShare ? girlShareId : "file-" + sharedId;
        if (site != GirlShare && !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) name += ".zip";
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        string sizeLabel = site == GetShared ? FilePageValue(GetSharedSize, html) : site == GirlShare ? FilePageValue(GirlShareSize, html) : "";
        AddEGalleryFile(package, start, name, ParseDataHuSize(sizeLabel));
        var file = package.Files[0];
        file.HasEstimatedSize = file.Size.HasValue &&
            (IsFFileSizeEstimate(sizeLabel) || site == GetShared && FilePageValue(GetSharedCount, html) != "1");
        file.FFilePage = new PublishedFilePage(site, start, null, null);
        file.HttpPolicy = new SavedHttpPolicy(site == GetShared, false, 0, MaximumActiveFiles: site == Gigabaza ? 1 : 0, ProbeRanges: false, MaximumChunks: 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenGFormShare(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowInteraction = true)
    {
        var saved = file.FFilePage;
        bool shared = saved.Provider == GetShared;
        string site = saved.Provider;
        Uri start = saved.Page;
        if (!IsPostVideoAddress(start, site) || start.Scheme != "https" ||
            !(shared ? GetSharedPath : site == GirlShare ? GirlSharePath : GigabazaPath).IsMatch(start.AbsolutePath))
            throw new InvalidDataException("The saved download page is invalid.");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: site);
        string enteredPassword = null;
        if (shared)
        {
            var (verify, credentials) = ReadRegionalForm(start, page, html, (uri, _) => uri.AbsolutePath.EndsWith("/handler/password", StringComparison.OrdinalIgnoreCase));
            if (verify != null)
            {
                if (!allowInteraction && saved.ProtectedPassword == null)
                    throw new IOException("This GetShared transfer requires its original password.");
                enteredPassword = saved.ProtectedPassword == null ? await ReadDropCollectionPassword(file.Name, token) :
                    SavedAccount.ReadProtectedValue(saved.ProtectedPassword);
                credentials["password"] = enteredPassword;
                (page, html) = await ReadScopedMemberPage(start, verify, jar, token, credentials, site);
                if (html.IndexOf("Invalid password", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ReadRegionalForm(start, page, html, (uri, _) => uri.AbsolutePath.EndsWith("/handler/password", StringComparison.OrdinalIgnoreCase)).Address != null)
                {
                    file.FFilePage = saved with { ProtectedPassword = null };
                    throw new IOException("GetShared rejected the download password.");
                }
            }
        }
        var (action, fields) = ReadRegionalForm(start, page, html, (uri, form) => shared
            ? uri.AbsolutePath.EndsWith("/handler/download", StringComparison.OrdinalIgnoreCase)
            : site == GirlShare ? uri.AbsolutePath.EndsWith("/fpa/", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath == start.AbsolutePath
            : uri.AbsolutePath == start.AbsolutePath || form.IndexOf("Скачать", StringComparison.OrdinalIgnoreCase) >= 0);
        if (site == GirlShare && fields != null && fields.TryGetValue("url", out string wrapper))
        {
            var address = ReadEncodedLinks(wrapper).FirstOrDefault(candidate => IsPublishedFileDelivery(candidate) && IsHost(candidate, GirlShare));
            if (address != null) return await GetFollowing(address, token, ConfigureDownload);
        }
        if (site == GirlShare && fields != null)
        {
            fields["x"] = "50";
            fields["y"] = "12";
        }
        if (site == Gigabaza && action != null)
        {
            if (!fields.ContainsKey("submit")) fields["submit"] = "Скачать";
            if (!fields.ContainsKey("doc_type") && html.IndexOf("doc_type", StringComparison.OrdinalIgnoreCase) >= 0) fields["doc_type"] = "docx";
        }

        HttpResponseMessage response;
        if (action == null)
        {
            if (!allowInteraction || RequestBrowserLink == null) throw new IOException($"{site} did not provide a download form.");
            var (address, _) = await RequestBrowserLink(page, token);
            if (!IsPublishedFileDelivery(address)) throw new IOException($"{site} did not provide a download link.");
            response = await GetFollowing(address, token, ConfigureDownload);
        }
        else
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(fields) };
            ConfigureDownload(request, action);
            response = await SendForHeaders(request, token);
            if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location is { } redirect)
            {
                response.Dispose();
                response = await GetFollowing(new Uri(action, redirect), token, ConfigureDownload);
            }
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException($"{site} returned a webpage instead of the file.");
        }
        if (enteredPassword != null && response.IsSuccessStatusCode)
            file.FFilePage = saved with { ProtectedPassword = SavedAccount.ProtectValue(enteredPassword) };
        return RequireSavedDeliverySize(response, file, site);

        void ConfigureDownload(HttpRequestMessage request, Uri address)
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("The download redirected to an invalid address.");
            if (IsTakefileOrigin(start, address))
            {
                string cookie = jar.GetCookieHeader(address);
                if (cookie.Length != 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                request.Headers.Referrer = page;
            }
            range(request, address);
        }
    }
}
