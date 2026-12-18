using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string MakinaMania = "makinamania.net";
    private static readonly Uri MakinaOrigin = new("https://www.makinamania.net/");
    private static readonly Regex MakinaPage = new(@"\A/(?:download/|descargar-)[^/].*\z", RegexOptions.IgnoreCase);
    private static readonly Regex MakinaAttachment = new(@"\A/index\.php\?action=dlattach;topic=[0-9]+(?:\.0)?;attach=[0-9]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex MakinaDownload = new("""
        download\(\s*["'](?<url>https?://[^"']+)["']\s*\)|["'](?<url>https?://machines\.[^/"']+/descargas/descarga\.php\?id=[^"']+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MakinaSize = new("""Tama.o\s*:\s*(?<size>[0-9][^<]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex MakinaMember = new(@"\baction=logout\b", RegexOptions.IgnoreCase);

    internal static bool IsMakinaMania(Uri source) => (IsPostVideoAddress(source, MakinaMania) || IsPostVideoAddress(source, "makinamania.com")) &&
        (MakinaPage.IsMatch(source.AbsolutePath) || MakinaAttachment.IsMatch(source.PathAndQuery));

    private async Task<CookieContainer> OpenMakinaAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: MakinaMania } ||
            string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
            throw new IOException("Enter the MakinaMania username and password.");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(MakinaOrigin, new Uri(MakinaOrigin, "index.php?action=login2"), jar, token,
            new Dictionary<string, string>
            {
                ["user"] = account.Name, ["passwrd"] = account.Secret(), ["cookielength"] = "999", ["hash_passwrd"] = ""
            }, "MakinaMania", request => request.Headers.Referrer = MakinaOrigin);
        if (!MakinaMember.IsMatch(html) && (page.Query.IndexOf("sa=check", StringComparison.OrdinalIgnoreCase) < 0 ||
            jar.GetCookies(MakinaOrigin).Count == 0))
            throw new IOException("MakinaMania did not confirm sign-in.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverMakina(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsMakinaMania(source) || account != null && account.Provider != MakinaMania) return null;
        var start = new Uri(MakinaOrigin, source.PathAndQuery);
        var jar = account == null ? new CookieContainer() : await OpenMakinaAccount(account, token);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (MakinaAttachment.IsMatch(start.PathAndQuery))
        {
            var cookie = jar.GetCookieHeader(start);
            var headers = cookie.Length == 0 ? null : new Dictionary<string, string> { ["Cookie"] = cookie };
            package = await DiscoverHttpAttachment(source, start, destination, token, IsPublishedFileDelivery,
                getOnUnsupportedHead: true, savedHeaders: headers, allowCredentials: true, allowInline: true);
            if (package != null)
            {
                package.Account = account;
                package.Files[0].Url = start;
                package.Files[0].SavedHttpHeaders = null;
            }
        }
        else
        {
            var (page, html) = await ReadScopedMemberPage(MakinaOrigin, start, jar, token, siteName: "MakinaMania");
            if (!IsMakinaMania(page)) return null;
            string title = EGalleryTitle(page, html);
            package.Name = title;
            AddEGalleryFile(package, page, title, ParseDataHuSize(WebUtility.HtmlDecode(MakinaSize.Match(html).Groups["size"].Value)));
        }
        if (package != null)
        {
            package.Files[0].RequiresAccount = account != null;
            package.Files[0].FileAccount = account == null ? null : new DownloadAccount(account.Provider, account.Name);
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedMakina(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != MakinaMania) return null;
        var page = IsMakinaMania(saved.Url) ? saved.Url : IsMakinaMania(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverMakina(page, destination, account, token);
        var previousAsset = !IsMakinaMania(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        return await ProbeQueuedFile(saved, package?.Files.SingleOrDefault(),
            (file, range, cancellation) => OpenMakinaFile(file, account, range, cancellation), token, previousAsset);
    }

    private async Task<HttpResponseMessage> OpenMakinaFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (account != null && account.Provider != MakinaMania) account = null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account == null)
            throw new IOException("Select the MakinaMania account to continue this download.");
        var jar = account == null ? new CookieContainer() : await OpenMakinaAccount(account, token);
        var page = new Uri(MakinaOrigin, file.Url.PathAndQuery);
        Uri delivery = page;
        if (!MakinaAttachment.IsMatch(page.PathAndQuery))
        {
            var (landing, html) = await ReadScopedMemberPage(MakinaOrigin, page, jar, token, siteName: "MakinaMania");
            string raw = MakinaDownload.Match(html).Groups["url"].Value;
            if (Uri.TryCreate(landing, WebUtility.HtmlDecode(raw), out var resolved) && resolved.Scheme == Uri.UriSchemeHttp &&
                (IsHost(resolved, MakinaMania) || IsHost(resolved, "makinamania.com")))
                raw = JPublicAddress(resolved).AbsoluteUri;
            delivery = ReadMediaLink(landing, raw);
            if (delivery == null) throw new IOException("MakinaMania did not publish a file link for this download.");
        }

        var result = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("The MakinaMania download redirected to an unsupported address.");
            if (address.Host == delivery.Host) request.Headers.Referrer = page;
            range(request, address);
        }, cookies: jar);
        if (result.IsSuccessStatusCode && IsUnexpectedHtml(result, file))
        {
            using (result) throw new IOException("MakinaMania returned a page instead of the file.");
        }
        return result;
    }
}
