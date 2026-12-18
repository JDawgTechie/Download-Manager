using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Kraken = "krakenfiles.com";
    private static readonly Uri KrakenOrigin = new("https://krakenfiles.com/");
    private static readonly Regex KrakenFile = new(@"\A/view/(?<id>[a-z0-9]+)/file\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex KrakenProfile = new(
        @"\A/profiles/(?<profile>[a-z0-9_]+)(?:/files(?:/(?<folder>[a-z0-9]+))?)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex KrakenPremiumDays = new(@"\b(?<days>[0-9]+)\s+days?\s+left\b",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string KrakenId(Uri address) => IsPostVideoAddress(address, Kraken)
        ? KrakenFile.Match(address.AbsolutePath).Groups["id"].Value : "";

    private async Task<CookieContainer> OpenKrakenSession(SavedAccount account, CancellationToken token)
    {
        if (account == null) return new CookieContainer();
        if (!account.Enabled || account.Provider != Kraken) throw new IOException("Select an enabled KrakenFiles account.");
        var jar = ReadJBrowserSession(account, KrakenOrigin);
        if (jar.GetCookies(KrakenOrigin).Count == 0)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Secret()))
                throw new IOException("Enter the KrakenFiles credentials or an authorized browser session.");
            var login = new Uri(KrakenOrigin, "login");
            var (page, html) = await ReadScopedMemberPage(KrakenOrigin, login, jar, token, siteName: Kraken);
            if (ShareChallenge.IsMatch(html) || ConexaoChallenge.IsMatch(html))
                throw new IOException("Complete KrakenFiles sign-in in your browser and save the resulting session.");
            var (action, fields) = TakefileLoginForm(KrakenOrigin, page, html, account.Name, account.Secret(), exactLoginPath: "/login");
            if (action == null) throw new IOException("KrakenFiles did not publish a supported sign-in form.");
            fields["valid_form_click"] = "send";
            await ReadScopedMemberPage(KrakenOrigin, action, jar, token, fields, Kraken);
        }
        var (_, profile) = await ReadScopedMemberPage(KrakenOrigin, KrakenOrigin, jar, token, siteName: Kraken);
        if (!MemberLogoutLink.IsMatch(profile) && profile.IndexOf("/logout\"", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("KrakenFiles did not accept the saved account.");
        account.EngineStatus = int.TryParse(KrakenPremiumDays.Match(profile).Groups["days"].Value, out int days) && days > 0
            ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverKraken(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Kraken) || account != null && account.Provider != Kraken) return null;
        string id = KrakenId(source);
        var profile = KrakenProfile.Match(source.AbsolutePath);
        if (id.Length == 0 && (!expand || !profile.Success)) return null;
        var jar = await OpenKrakenSession(account, token);
        var page = new Uri(KrakenOrigin, source.PathAndQuery);
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (id.Length > 0)
        {
            var (_, json) = await ReadScopedMemberPage(KrakenOrigin, new Uri(KrakenOrigin, "json/" + id), jar, token, siteName: Kraken);
            if (!json.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
            var metadata = Parse(json);
            if (!id.Equals(Get(metadata, "hash"), StringComparison.OrdinalIgnoreCase)) return null;
            string name = Get(metadata, "title") ?? id;
            package.Name = FileNames.Safe(name);
            AddKrakenFile(package, page, name, ParseDataHuSize(Get(metadata, "size")), "");
            return package;
        }

        var seenPages = new HashSet<Uri>();
        var seenFiles = new HashSet<(Uri, string)>();
        var pending = new Queue<(Uri Address, string Relative)>();
        string user = profile.Groups["profile"].Value;
        pending.Enqueue((page, ""));
        while (pending.Count > 0)
        {
            var (address, relative) = pending.Dequeue();
            if (!seenPages.Add(address)) continue;
            var (current, html) = await ReadScopedMemberPage(KrakenOrigin, address, jar, token, siteName: Kraken);
            if (package.Name == null) package.Name = EGalleryTitle(current, html);
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string attrs = link.Groups["attributes"].Value;
                var child = ReadMediaLink(current, ReadHtmlAttribute(attrs, "href"));
                if (!IsTakefileOrigin(KrakenOrigin, child)) continue;
                string childId = KrakenId(child);
                if (childId.Length > 0 && seenFiles.Add((child, relative)))
                {
                    string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                    AddKrakenFile(package, child, name.Length > 0 ? name : childId, null, relative);
                }
                else if (ReadHtmlAttribute(attrs, "rel").Split(' ').Contains("next") &&
                    KrakenProfile.Match(child.AbsolutePath).Groups["profile"].Value.Equals(user, StringComparison.OrdinalIgnoreCase) &&
                    child.AbsolutePath.Equals(current.AbsolutePath, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(HttpUtility.ParseQueryString(child.Query)["page"], NumberStyles.None, CultureInfo.InvariantCulture, out int next) &&
                    next > (int.TryParse(HttpUtility.ParseQueryString(current.Query)["page"], out int currentPage) ? currentPage : 1))
                    pending.Enqueue((child, relative));
            }
            foreach (Match tag in FolderTags.Matches(html))
            {
                string attrs = tag.Groups["attrs"].Value;
                string folder = ReadHtmlAttribute(attrs, "data-id");
                string label = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "data-dirname")).Trim();
                if (label.Length == 0 || !JFolderId.IsMatch(folder)) continue;
                var child = new Uri(KrakenOrigin, "profiles/" + user + "/files/" + folder);
                pending.Enqueue((child, Path.Combine(relative, FileNames.Safe(label))));
            }
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddKrakenFile(Package package, Uri page, string name, long? size, string relative)
    {
        AddEGalleryFile(package, page, name, size);
        var file = package.Files.Last();
        file.RelativeFolder = relative;
        file.HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumChunks: 1);
    }

    private async Task<HttpResponseMessage> OpenKrakenFile(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved KrakenFiles account.");
        var jar = await OpenKrakenSession(account?.Provider == Kraken ? account : null, token);
        var start = new Uri(KrakenOrigin, file.Url.AbsolutePath);
        var (page, html) = await ReadScopedMemberPage(KrakenOrigin, start, jar, token, siteName: Kraken);
        Uri delivery = null;
        if (!ShareChallenge.IsMatch(html) && !ConexaoChallenge.IsMatch(html) &&
            html.IndexOf("cf-turnstile-response", StringComparison.OrdinalIgnoreCase) < 0)
        {
            foreach (Match form in TakefileForms.Matches(html))
            {
                string attrs = form.Groups["attributes"].Value;
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "action")), out var action) ||
                    !IsTakefileOrigin(KrakenOrigin, action) || !action.AbsolutePath.StartsWith("/download/", StringComparison.OrdinalIgnoreCase)) continue;
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (Match field in TakefileInputs.Matches(form.Groups["body"].Value))
                {
                    string attributes = field.Groups["attributes"].Value;
                    string name = ReadHtmlAttribute(attributes, "name");
                    if (name.Length > 0 && ReadHtmlAttribute(attributes, "type").Equals("hidden", StringComparison.OrdinalIgnoreCase))
                        fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"));
                }
                var (_, body) = await ReadScopedMemberPage(KrakenOrigin, action, jar, token, fields, Kraken,
                    request => request.Headers.Referrer = page);
                if (body.TrimStart().StartsWith("{", StringComparison.Ordinal))
                    delivery = ReadMediaLink(page, Get(Parse(body), "url"));
                break;
            }
        }
        if (delivery == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected) && selected != page && KrakenId(selected).Length == 0) delivery = selected;
        }
        if (delivery == null) throw new IOException("Complete the KrakenFiles download in your browser.");
        var response = await GetFollowing(delivery, token, (request, address) =>
        {
            if (!IsPublishedFileDelivery(address)) throw new InvalidDataException("The file redirected to an invalid address.");
            if (address.Host == delivery.Host) request.Headers.Referrer = page;
            if (IsTakefileOrigin(KrakenOrigin, address))
            {
                string cookie = jar.GetCookieHeader(address);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("KrakenFiles returned a page instead of the file.");
        }
        return response;
    }
}
