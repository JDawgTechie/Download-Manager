using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string PornCom = "porn.com";
    private static readonly Uri PornComOrigin = new("https://www.porn.com/");
    private static readonly Regex PornComPath = Route(@"/videos/(?:embed/|[a-z0-9-]+-)?(?<value>[0-9]{1,18})(?:\.html)?");
    private static readonly Regex PornComRelay = Route(@"/out/[a-z]/[^/]+/(?<value>[a-z0-9_/+=%\-]+)");
    private static readonly Regex PornComQuality = new(
        """["'](?<quality>[0-9]{3,4}p|low|med|hq|hd)["']\s*,\s*["']?url["']?\s*:\s*["'](?<url>https?://[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex PornComSaved = new(@"\A#quality=(?<value>[0-9]{3,4}p|low|med|hq|hd|published[0-9]+)\z", RegexOptions.IgnoreCase);

    internal static bool IsPornComVideo(Uri source) => IsPostVideoAddress(source, PornCom) && PornComPath.IsMatch(source.AbsolutePath);

    private async Task<CookieContainer> PornComSession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: PornCom }) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, PornComOrigin, secret, PornCom);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0)
                throw new IOException("Enter the account username and password.");
            var (page, html) = await ReadScopedMemberPage(PornComOrigin, PornComOrigin, jar, token, siteName: PornCom);
            var (action, fields) = ReadRegionalForm(PornComOrigin, page, html, (target, body) => target.AbsolutePath == "/login" &&
                HasPublishedFormField(body, "username") && HasPublishedFormField(body, "password"));
            if (action == null)
            {
                if (ShareChallenge.IsMatch(html)) throw new IOException("Sign in in your browser and save the account session cookies.");
                action = new Uri(PornComOrigin, "login");
                fields = new() { ["form_id"] = "login", ["remember"] = "yes" };
            }
            fields["username"] = account.Name;
            fields["password"] = secret;
            await ReadScopedMemberPage(PornComOrigin, action, jar, token, fields, PornCom,
                request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        }
        await ReadScopedMemberPage(PornComOrigin, PornComOrigin, jar, token, siteName: PornCom);
        if (string.IsNullOrWhiteSpace(jar.GetCookies(PornComOrigin)["auth"]?.Value))
            throw new IOException("The site did not accept the saved account.");
        return jar;
    }

    private async Task CheckPornCom(SavedAccount account, CancellationToken token)
    {
        await PornComSession(account, token);
        account.EngineStatus = "Signed in";
    }

    private async Task<(Uri Page, string Title, Dictionary<string, Uri> Media)> ReadPornCom(Uri source, SavedAccount account,
        CancellationToken token)
    {
        var jar = await PornComSession(account, token);
        var address = new Uri(PornComOrigin, source.PathAndQuery);
        var (page, html) = await ReadScopedMemberPage(PornComOrigin, address, jar, token, siteName: PornCom);
        string title = WebUtilityTitle(html, address.Segments.Last());
        var media = Parse(page, html);
        if (media.Count == 0 && !address.AbsolutePath.StartsWith("/videos/embed/", StringComparison.OrdinalIgnoreCase))
        {
            string id = FilePageValue(PornComPath, address.AbsolutePath);
            var (embed, player) = await ReadScopedMemberPage(PornComOrigin, new Uri(PornComOrigin, "videos/embed/" + id),
                jar, token, siteName: PornCom, headers: request => request.Headers.Referrer = page);
            media = Parse(embed, player);
        }
        return (page, title, media);

        static Dictionary<string, Uri> Parse(Uri pageUri, string markup)
        {
            var result = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
            foreach (Match item in PornComQuality.Matches(markup))
            {
                Uri uri = ReadMediaLink(pageUri, item.Groups["url"].Value);
                string quality = item.Groups["quality"].Value;
                if (IsPublishedFileDelivery(uri) && !result.ContainsKey(quality)) result[quality] = uri;
            }
            if (result.Count == 0)
                foreach (var uri in HPublishedVideo(pageUri, markup))
                    if (IsPublishedFileDelivery(uri) && !result.ContainsValue(uri)) result["published" + result.Count] = uri;
            return result;
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverPornCom(Uri source, string destination, SavedAccount account,
        bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, PornCom) || account != null && account.Provider != PornCom) return null;
        if (expand && PornComRelay.IsMatch(source.AbsolutePath))
        {
            string data = Uri.UnescapeDataString(FilePageValue(PornComRelay, source.AbsolutePath).TrimEnd('/'));
            int padding = data.IndexOf('=');
            if (padding >= 0) data = data.Substring(0, padding);
            string clear;
            try { clear = Encoding.UTF8.GetString(DecodeBundleBase64(data)); }
            catch (FormatException) { return null; }
            var targets = PasteTargets.Matches(clear).Cast<Match>()
                .Select(match => Uri.TryCreate(match.Value, UriKind.Absolute, out var address) ? address : null)
                .Where(address => IsPublicBundleTarget(address) && !IsPostVideoAddress(address, PornCom)).Distinct().Take(12);
            return await DiscoverBundleTargets(targets, destination, token);
        }
        if (!IsPornComVideo(source)) return null;
        var (page, title, media) = await ReadPornCom(source, account, token);
        var package = new Package { Name = title, Source = source, Destination = destination, Account = account };
        foreach (var item in media)
        {
            string extension = FileNames.Extension(item.Value.AbsolutePath).ToLowerInvariant();
            var address = new UriBuilder(page) { Fragment = "quality=" + item.Key }.Uri;
            string name = item.Key.StartsWith("published", StringComparison.OrdinalIgnoreCase) ? title : title + " - " + item.Key;
            if (extension == ".m3u8")
            {
                var hls = await DiscoverHlsPackage(address, item.Value, name, destination, token, page);
                if (hls != null) package.Files.AddRange(hls.Files);
            }
            else AddEGalleryFile(package, address, name + (extension is ".mp4" or ".webm" or ".flv" ? extension : ".mp4"));
        }
        foreach (var file in package.Files) BindFileToAccount(file, account);
        return package.Files.Count > 0 ? new[] { package } : null;
    }

    private async Task<DownloadFile> ResolveQueuedPornCom(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != PornCom) return null;
        var page = IsPornComVideo(saved.Url) ? saved.Url : IsPornComVideo(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverPornCom(page, destination, account, false, token);
        return await ResolveQueuedPVariant(saved, packages?.SingleOrDefault(),
            PornComSaved.IsMatch(page.Fragment) ? page.Fragment : null,
            !IsPornComVideo(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null,
            (file, cancellation) => RenewPornCom(file, account, cancellation), token);
    }

    private async Task<Uri> RenewPornCom(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, PornCom);
        var source = file.Url;
        var (_, _, media) = await ReadPornCom(source, account, token);
        string selected = FilePageValue(PornComSaved, source.Fragment);
        if (!media.TryGetValue(selected, out var result)) throw new IOException("The selected video quality is no longer published.");
        return result;
    }
}
