using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MountFile = "mountfile.net";
    private static readonly Uri MountFileOrigin = new("https://mountfile.net/");
    private static readonly Regex MountFileRoute = new(@"\A/(?<id>[a-z0-9]{3,120})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MountFileFolder = new(@"\A/d/[a-z0-9]{1,120}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MountFileName = new(
        """<h2\b[^>]*style=["']margin:\s*0;?["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MountFileSize = new(
        """<div\b[^>]*class=["']comment["'][^>]*>\s*(?<value>[0-9.,]+\s*[A-Za-z]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MountFileWait = new(@"\bvar\s+sec\s*=\s*(?<value>[0-9]+)", RegexOptions.IgnoreCase);
    private static readonly Regex MountFileDeliveryHost = new(@"\Ad[0-9]+\.mountfile\.net\z", RegexOptions.IgnoreCase);
    private static readonly Regex MountFilePremium = new(@"\b(?:premium till|eternal premium)\b", RegexOptions.IgnoreCase);
    private static readonly Regex MountFileFolderName = new(
        """<h2\b[^>]*>\s*Download files from folder\s+(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsMountFile(Uri source) => IsPostVideoAddress(source, MountFile) &&
        MountFileRoute.IsMatch(source.AbsolutePath) && source.AbsolutePath.Trim('/').ToLowerInvariant() is not
            ("login" or "register" or "terms" or "premium" or "account" or "stat" or "upload" or "support" or "captcha");
    private static bool IsMountFileDelivery(Uri address) => IsPublishedFileDelivery(address) &&
        MountFileDeliveryHost.IsMatch(address.Host);
    private static Uri MountFilePage(Uri source) => new(MountFileOrigin, source.PathAndQuery);

    private async Task<CookieContainer> OpenMountFile(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        if (account == null) return jar;
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, MountFileOrigin, secret, MountFile);
        else
        {
            var (page, html) = await ReadScopedMemberPage(MountFileOrigin, new Uri(MountFileOrigin, "account/login/"), jar, token, siteName: MountFile);
            var (address, fields) = ReadRegionalForm(MountFileOrigin, page, html ?? "",
                (_, form) => HasPublishedFormField(form, "email") && HasPublishedFormField(form, "password"));
            if (address == null) throw new IOException("Sign in to MountFile in your browser and enter the session cookies.");
            fields["email"] = account.Name;
            fields["password"] = secret;
            await ReadScopedMemberPage(MountFileOrigin, address, jar, token, fields, MountFile);
        }
        var (_, home) = await ReadScopedMemberPage(MountFileOrigin, MountFileOrigin, jar, token, siteName: MountFile);
        if (home == null || home.IndexOf("/account/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("MountFile did not accept the saved account.");
        account.EngineStatus = MountFilePremium.IsMatch(home) ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverMountFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, MountFile) || account != null && account.Provider != MountFile) return null;
        bool folder = MountFileFolder.IsMatch(source.AbsolutePath);
        if (!folder && !IsMountFile(source)) return null;
        var jar = await OpenMountFile(account, token);
        var (page, html) = await ReadScopedMemberPage(MountFileOrigin, MountFilePage(source), jar, token, siteName: MountFile);
        if (html == null) return null;
        string title = FilePageValue(folder ? MountFileFolderName : MountFileName, html);
        if (title.Length == 0) title = folder ? EGalleryTitle(page, html) : "";
        if (title.Length == 0) return null;
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        var policy = new SavedHttpPolicy(premium, premium, 0, ProbeRanges: premium,
            MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 0 : 1);
        var package = new Package { Source = source, Destination = destination, Name = title, Account = account };
        if (!folder)
            AddEGalleryFile(package, page, title, ParseDataHuSize(FilePageValue(MountFileSize, html)));
        else
        {
            var known = new HashSet<Uri>();
            foreach (Match link in MirrorAnchors.Matches(html))
            {
                string attrs = link.Groups["attrs"].Value;
                var file = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                if (!IsMountFile(file) || ReadHtmlAttribute(attrs, "target") != "_blank" || !known.Add(file)) continue;
                string name = WebUtility.HtmlDecode(Regex.Replace(link.Groups["label"].Value, "<[^>]*>", "")).Trim();
                AddEGalleryFile(package, MountFilePage(file), name.Length == 0 ? null : name);
            }
        }
        foreach (var file in package.Files)
        {
            file.HttpPolicy = policy;
            file.RequiresAccount = premium;
            if (premium) file.FileAccount = new DownloadAccount(account.Provider, account.Name);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static Uri MountFileLink(Uri page, string html) => MirrorAnchors.Matches(html ?? "").Cast<Match>()
        .Select(match => ReadMediaLink(page, ReadHtmlAttribute(match.Groups["attrs"].Value, "href")))
        .FirstOrDefault(IsMountFileDelivery);

    private async Task<DownloadFile> ResolveQueuedMountFile(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != MountFile ||
            saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = IsMountFile(saved.Url) ? saved.Url :
            IsPostVideoAddress(source, MountFile) && (IsMountFile(source) || MountFileFolder.IsMatch(source.AbsolutePath)) ? source : null;
        if (page == null) return null;
        var package = await DiscoverMountFile(page, destination, account, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        return await ProbeQueuedFile(saved, matches[0],
            (file, range, cancellation) => OpenMountFileDownload(file, account, range, cancellation, allowInteractive: false),
            token, IsMountFileDelivery(saved.Url) && !IsMountFile(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenMountFileDownload(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowInteractive = true)
    {
        if (account?.Provider != MountFile) account = null;
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account == null)
            throw new IOException("Select the saved MountFile account for this file.");
        var jar = await OpenMountFile(account, token);
        var start = MountFilePage(file.Url);
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        Uri page;
        string html;
        if (premium)
        {
            var response = await GetFollowing(start, token, (request, address) =>
            {
                if (!IsTakefileOrigin(MountFileOrigin, address) && !IsMountFileDelivery(address))
                    throw new InvalidDataException("MountFile redirected outside its download service.");
                range(request, address);
            }, cookies: jar);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml"))
                return response;
            using (response)
            {
                page = response.RequestMessage.RequestUri;
                html = response.IsSuccessStatusCode ? await ReadText(response.Content, token) : null;
            }
        }
        else (page, html) = await ReadScopedMemberPage(MountFileOrigin, start, jar, token, siteName: MountFile);
        Uri delivery = MountFileLink(page, html);
        if (delivery == null && html != null && premium)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(MountFileOrigin, "load/premium/"));
            request.Headers.Referrer = start;
            request.Headers.TryAddWithoutValidation("Cookie", jar.GetCookieHeader(start));
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Headers.Accept.ParseAdd("application/json");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["js"] = "1", ["hash"] = MountFileRoute.Match(start.AbsolutePath).Groups["id"].Value
            });
            using var response = await SendForHeaders(request, token);
            if (response.IsSuccessStatusCode)
            {
                string json = await ReadText(response.Content, token);
                if (json.TrimStart().StartsWith("{", StringComparison.Ordinal))
                    delivery = ReadMediaLink(start, Get(Parse(json), "ok"));
            }
        }
        if (delivery == null && html != null && !premium && allowInteractive)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int step = 0; step < 3 && delivery == null; step++)
            {
                var (action, fields) = ReadRegionalForm(MountFileOrigin, page, html,
                    (_, form) => HasPublishedFormField(form, "free") && HasPublishedFormField(form, "hash"));
                if (action == null || !fields.TryGetValue("free", out string operation) || !seen.Add(operation)) break;
                if (int.TryParse(FilePageValue(MountFileWait, html), out int wait) && wait > 0)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(wait, 600)), token);
                (page, html) = await ReadScopedMemberPage(MountFileOrigin, action, jar, token, fields, MountFile);
                if (html == null) break;
                delivery = MountFileLink(page, html);
            }
        }
        if (!IsMountFileDelivery(delivery) && allowInteractive && RequestBrowserLink != null)
            delivery = (await RequestBrowserLink(start, token)).Address;
        if (!IsMountFileDelivery(delivery))
            throw new IOException("MountFile did not publish a download link. Complete any required step on its download page.");
        return await OpenKFileDelivery(file, delivery, range, token, start);
    }
}
