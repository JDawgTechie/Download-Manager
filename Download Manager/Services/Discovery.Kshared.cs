using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Kshared = "kshared.com";
    private static readonly Uri KsharedOrigin = new("https://www.kshared.com/");
    private static readonly Regex KsharedRoute = new(
        @"\A/(?<kind>file|folder)/(?<id>[a-z0-9]+)(?:/(?<slug>[^/]+))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KsharedBearer = new(
        """(?:\bhash\s*:\s*|\bwindow\.___ha\s*=\s*)["'](?<bearer>[a-zA-Z0-9_.~+/-]+=*)["']""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private sealed record KsharedSession(string Bearer, string UserToken = null, string UserData = null, bool Premium = false);

    private static string KsharedId(Uri source, string kind)
    {
        if (!IsPostVideoAddress(source, Kshared)) return "";
        var match = KsharedRoute.Match(source.AbsolutePath);
        return match.Groups["kind"].Value.Equals(kind, StringComparison.OrdinalIgnoreCase) ? match.Groups["id"].Value : "";
    }

    private async Task<KsharedSession> OpenKsharedSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Kshared }) throw new IOException("Select an enabled Kshared account.");
        var jar = ReadJBrowserSession(account, KsharedOrigin);
        var (page, html) = await ReadScopedMemberPage(KsharedOrigin, new Uri(KsharedOrigin, "account/signin"), jar, token, siteName: Kshared);
        string bearer = KsharedBearer.Match(html).Groups["bearer"].Value;
        if (bearer.Length == 0 || ShareChallenge.IsMatch(html))
            throw new IOException("Complete Kshared sign-in in the browser and save the resulting session.");
        var cookies = jar.GetCookies(KsharedOrigin);
        string user = cookies["ut"]?.Value ?? cookies["__ut"]?.Value;
        string session = cookies["ud"]?.Value ?? cookies["__ud"]?.Value ?? cookies["accesstoken"]?.Value;
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(session))
        {
            string password = account.Secret();
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(password) || cookies.Count > 0)
                throw new IOException("Enter the Kshared credentials or an authorized browser session.");
            var login = await PostKFileJson(KsharedOrigin, "v1/account/signin",
                new Dictionary<string, object> { ["email"] = account.Name, ["passw"] = password }, token, bearer, page);
            user = Get(login, "ut");
            session = Get(login, "accesstoken");
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(session))
                throw new IOException(KFileNeedsBrowser(login)
                    ? "Complete Kshared sign-in in the browser and save the resulting session."
                    : "Kshared did not accept the saved login.");
        }
        var profile = await PostKFileJson(KsharedOrigin, "v1/account/is_user",
            new Dictionary<string, object> { ["ut"] = user, ["ud"] = session }, token, bearer, page);
        var info = Map(profile, "me");
        if (info == null || KFileTrue(profile, "error")) throw new IOException("Kshared did not accept the saved account.");
        var bandwidth = Map(info, "bandwidth");
        if (Number(bandwidth, "total") is { } total && Number(bandwidth, "used") is { } used)
            account.EngineTraffic = Math.Max(0, total - used);
        bool premium = KFileTrue(info, "hasPremium");
        account.EngineStatus = premium ? "Signed in (Premium)" : "Signed in";
        return new KsharedSession(bearer, user, session, premium);
    }

    private async Task<KsharedSession> ReadPublicKsharedSession(Uri page, CancellationToken token)
    {
        var (_, html) = await ReadScopedMemberPage(KsharedOrigin, page, new CookieContainer(), token, siteName: Kshared);
        string bearer = KsharedBearer.Match(html).Groups["bearer"].Value;
        return bearer.Length == 0 ? null : new KsharedSession(bearer);
    }

    private static Dictionary<string, object> KsharedRequest(string id, KsharedSession session)
    {
        var request = new Dictionary<string, object> { ["fileid"] = id };
        if (session.UserToken != null)
        {
            request["ut"] = session.UserToken;
            request["ud"] = session.UserData;
        }
        return request;
    }

    private async Task<Package> DiscoverKshared(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        string id = KsharedId(source, "file");
        string folder = KsharedId(source, "folder");
        if (id.Length == 0 && (!expand || folder.Length == 0) || account != null && account.Provider != Kshared) return null;
        var page = new Uri(KsharedOrigin, source.PathAndQuery);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (id.Length > 0)
        {
            var session = account == null ? await ReadPublicKsharedSession(page, token) : await OpenKsharedSession(account, token);
            if (session == null) return null;
            var response = await PostKFileJson(KsharedOrigin, "v1/drive/get_download", KsharedRequest(id, session), token, session.Bearer, page);
            var metadata = Map(response, "file");
            if (metadata == null || KFileTrue(response, "error")) return null;
            string name = Get(metadata, "name") ?? id;
            package.Name = FileNames.Safe(name);
            AddKsharedFile(package, page, name, Number(metadata, "size"), Get(metadata, "locked") == "premium");
            return package;
        }
        var (current, html) = await ReadScopedMemberPage(KsharedOrigin, page, new CookieContainer(), token, siteName: Kshared);
        package.Name = EGalleryTitle(current, html);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            var published = ReadMediaLink(current, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            string child = KsharedId(published, "file");
            if (child.Length == 0 || !seen.Add(child)) continue;
            string markup = link.Groups["label"].Value;
            string label = JumpLabel(markup, "file-name-") ?? WebUtility.HtmlDecode(AlphaMarkupTags.Replace(markup, "")).Trim();
            if (label.Length == 0) label = Uri.UnescapeDataString(KsharedRoute.Match(published.AbsolutePath).Groups["slug"].Value);
            if (label.Length == 0) label = child;
            AddKsharedFile(package, new Uri(KsharedOrigin, published.AbsolutePath), label,
                ParseDataHuSize(JumpLabel(markup, "s14 c777 font")), false);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddKsharedFile(Package package, Uri address, string name, long? size, bool premiumRequired)
    {
        AddEGalleryFile(package, address, name, size);
        var file = package.Files.Last();
        file.RequiresAccount = premiumRequired;
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
    }

    private async Task<HttpResponseMessage> OpenKsharedFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved Kshared account.");
        var page = new Uri(KsharedOrigin, file.Url.PathAndQuery);
        string id = KsharedId(page, "file");
        var session = account?.Provider == Kshared ? await OpenKsharedSession(account, token) : await ReadPublicKsharedSession(page, token);
        Uri delivery = null;
        if (session != null)
        {
            var fields = KsharedRequest(id, session);
            var metadata = Map(await PostKFileJson(KsharedOrigin, "v1/drive/get_download", fields, token, session.Bearer, page), "file");
            if (Get(metadata, "locked") == "premium" && !session.Premium)
                throw new IOException("Select an authorized premium Kshared account.");
            if (KFileTrue(metadata, "hasPassword") && session.Premium)
                fields["passw"] = await ReadDropCollectionPassword(id, token);
            if (session.Premium)
            {
                var result = await PostKFileJson(KsharedOrigin, "v1/drive/get_download_link", fields, token, session.Bearer, page);
                delivery = ReadMediaLink(page, Get(result, "link"));
            }
        }
        if (delivery == null && RequestBrowserLink != null)
        {
            var (chosen, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(chosen) && KsharedId(chosen, "file").Length == 0) delivery = chosen;
        }
        if (delivery == null) throw new IOException("Complete Kshared’s download step in your browser.");
        return await OpenKFileDelivery(file, delivery, range, token);
    }
}
