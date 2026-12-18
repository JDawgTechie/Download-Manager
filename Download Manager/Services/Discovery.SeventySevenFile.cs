using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string SeventySevenFile = "77file.com";
    private static readonly Uri SeventySevenOrigin = new("https://www.77file.com/");
    private static readonly Regex SeventySevenPath = Route(@"/(?:(?:s|down)/[a-z0-9]+|(?:file|down)/[^/]+\.html)");
    private static readonly Regex SeventySevenName = new(
        """<div\b[^>]*\bclass=["'][^"']*\bfs-5\b[^"']*["'][^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SeventySevenVip = new(
        """(?:VIP结束时间|VIP\s*(?:expires?|end date))\s*[:：]?\s*(?:<[^>]+>\s*)*(?<value>\d{4}-\d{2}-\d{2})""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsSeventySevenFile(Uri address) =>
        (IsPostVideoAddress(address, SeventySevenFile) || IsPostVideoAddress(address, "77disk.com")) &&
        SeventySevenPath.IsMatch(address.AbsolutePath);

    private async Task<(CookieContainer Jar, bool Vip)> OpenSeventySevenAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: SeventySevenFile }) throw new IOException("Select the saved 77File account.");
        var jar = SCookies(account, SeventySevenOrigin, SeventySevenFile);
        if (jar.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
                throw new IOException("Enter the 77File username and password or authorized browser session.");
            var (page, html) = await ReadScopedMemberPage(SeventySevenOrigin, new Uri(SeventySevenOrigin, "account.php?action=login"),
                jar, token, siteName: SeventySevenFile);
            var (action, fields) = ReadRegionalForm(SeventySevenOrigin, page, html, (target, body) =>
                target.AbsolutePath == "/account.php" && HasPublishedFormField(body, "username") && HasPublishedFormField(body, "password"));
            if (action == null) throw new IOException("77File did not publish a sign-in form. Use a saved browser session.");
            fields["username"] = account.Name;
            fields["password"] = account.Secret();
            await ReadScopedMemberPage(SeventySevenOrigin, action, jar, token, fields, SeventySevenFile);
        }
        var (_, profile) = await ReadScopedMemberPage(SeventySevenOrigin, new Uri(SeventySevenOrigin, "mydisk.php?item=profile&menu=cp"),
            jar, token, siteName: SeventySevenFile);
        if (!profile.Contains("action=logout") && !FourShareSignout.IsMatch(profile))
            throw new IOException("77File did not confirm the saved account.");
        bool vip = DateTime.TryParseExact(FilePageValue(SeventySevenVip, profile), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var expiry) && expiry >= DateTime.UtcNow.Date;
        return (jar, vip);
    }

    private async Task CheckSeventySevenAccount(SavedAccount account, CancellationToken token)
    {
        var (_, vip) = await OpenSeventySevenAccount(account, token);
        account.EngineStatus = vip ? "Signed in (Premium)" : "Signed in";
    }

    private async Task<(Uri Page, string Html, string Name, CookieContainer Jar, bool Vip)> ReadSeventySevenFile(
        Uri source, SavedAccount account, CancellationToken token)
    {
        var (jar, vip) = account == null ? (new CookieContainer(), false) : await OpenSeventySevenAccount(account, token);
        var address = new UriBuilder(JPublicAddress(source)) { Host = SeventySevenOrigin.Host }.Uri;
        var (page, html) = await ReadScopedMemberPage(SeventySevenOrigin, address, jar, token, siteName: SeventySevenFile);
        var (action, fields) = ReadRegionalForm(SeventySevenOrigin, page, html,
            (target, form) => SeventySevenPath.IsMatch(target.AbsolutePath) && HasPublishedFormField(form, "file_pwd") &&
                !Regex.IsMatch(form, """type\s*=\s*["']password["']""", RegexOptions.IgnoreCase));
        if (action != null)
            (page, html) = await ReadScopedMemberPage(SeventySevenOrigin, action, jar, token, fields, SeventySevenFile);
        string name = FilePageValue(SeventySevenName, html);
        return name.Length == 0 ? default : (page, html, FileNames.Safe(name), jar, vip);
    }

    private async Task<Package> DiscoverSeventySevenFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsSeventySevenFile(source) || account != null && account is not { Enabled: true, Provider: SeventySevenFile }) return null;
        var (page, _, name, _, vip) = await ReadSeventySevenFile(source, account, token);
        if (page == null) return null;
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        AddEGalleryFile(package, page, name);
        var file = package.Files.Last();
        file.FFilePage = new PublishedFilePage(SeventySevenFile, page, account?.Name, null);
        file.RequiresAccount = account != null;
        file.HttpPolicy = new SavedHttpPolicy(vip, vip, 0, ProbeRanges: vip, MaximumChunks: vip ? 0 : 1);
        return package;
    }

    private async Task<HttpResponseMessage> OpenSeventySevenFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        if (file.RequiresAccount && (account is not { Enabled: true, Provider: SeventySevenFile } ||
            !string.Equals(file.FFilePage?.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved 77File account for this file.");
        var (page, html, name, jar, vip) = await ReadSeventySevenFile(file.Url, file.RequiresAccount ? account : null, token);
        if (page == null || name != file.Name) throw new IOException("77File did not return the selected file.");
        var asset = vip ? SPageLinks(page, html).FirstOrDefault(link => IsPostVideoAddress(link, SeventySevenFile) &&
            link.Scheme == "https" && link.Host.StartsWith("down.", StringComparison.OrdinalIgnoreCase) && !IsSeventySevenFile(link)) : null;
        if (asset == null && allowBrowser && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected) && selected.Scheme == "https" && !IsSeventySevenFile(selected)) asset = selected;
        }
        if (asset == null) throw new IOException("Complete the download on the 77File website.");
        var response = await GetFollowing(asset, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target) || target.Scheme != "https")
                throw new InvalidDataException("77File redirected to an invalid download.");
            if (IsTakefileOrigin(SeventySevenOrigin, target))
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            if (target.Host == asset.Host) request.Headers.Referrer = page;
            if (vip) range?.Invoke(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("77File returned a page instead of the file.");
        }
        return response;
    }
}
