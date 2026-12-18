using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string GamesReveur = "games.reveur.de";
    private static readonly Uri GamesReveurOrigin = new("https://games.reveur.de/");
    private static readonly Regex GamesReveurPath = new(@"\A/(?:en|de)/[a-z0-9_/-]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex GamesReveurId = new(@"/single/(?<value>[0-9]{1,18})/", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GamesReveurInfo = new("""\b(?<key>dlType|gameId|gameShort)\s*=\s*["'](?<value>[a-z0-9_-]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex GamesReveurName = new("""<h2\b[^>]*>(?<value>[^<]+)</h2>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<Package> DiscoverGamesReveur(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, GamesReveur) || !GamesReveurPath.IsMatch(source.AbsolutePath) ||
            !GamesReveurId.IsMatch(source.AbsolutePath)) return null;
        var start = new Uri(GamesReveurOrigin, source.PathAndQuery);
        var (page, html) = await ReadScopedMemberPage(GamesReveurOrigin, start, new CookieContainer(), token, siteName: GamesReveur);
        string name = FilePageValue(GamesReveurName, html);
        if (name.Length == 0) name = EGalleryTitle(page, html).Replace(" zum Download", "");
        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) name += ".zip";
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name) };
        AddEGalleryFile(package, start, name);
        var file = package.Files[0];
        file.FFilePage = new PublishedFilePage(GamesReveur, start, null, null);
        file.HttpPolicy = new SavedHttpPolicy(false, false, 0, MaximumActiveFiles: 1);
        return package;
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveGamesReveur(PublishedFilePage saved, CancellationToken token)
    {
        if (!IsTakefileOrigin(GamesReveurOrigin, saved.Page) || !GamesReveurPath.IsMatch(saved.Page.AbsolutePath)) return default;
        string id = FilePageValue(GamesReveurId, saved.Page.AbsolutePath);
        if (id.Length == 0) return default;
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(GamesReveurOrigin, saved.Page, jar, token, siteName: GamesReveur);
        if (ShareChallenge.IsMatch(html)) return (null, jar);
        var info = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match entry in GamesReveurInfo.Matches(html)) info[entry.Groups["key"].Value] = entry.Groups["value"].Value;
        if (!info.TryGetValue("dlType", out string type) || !info.TryGetValue("gameId", out string gameId) ||
            !info.TryGetValue("gameShort", out string game)) return (null, jar);
        var values = await ReadTicket("includes/ajax/getDlValues.php", new Dictionary<string, string>());
        string sign = Get(values, "arithmethicSign");
        if (sign is not ("+" or "-") || !int.TryParse(Get(values, "value1"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int first) ||
            !int.TryParse(Get(values, "value2"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int second)) return (null, jar);
        long result = sign == "+" ? (long)first + second : (long)first - second;
        string payload = FormattableString.Invariant($"{{\"val1\":{first},\"val2\":{second},\"result\":\"{result}\"}}");
        var confirmation = await ReadTicket("includes/ajax/checkUserInput.php", new Dictionary<string, string> { ["params"] = payload });
        string ticket = Get(confirmation, "ticket");
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 2048) return (null, jar);
        var address = new Uri(GamesReveurOrigin, "Download.php?intDlId=" + id + "&strDlType=" + Uri.EscapeDataString(type) +
            "&strFileType=zip&intGameId=" + Uri.EscapeDataString(gameId) + "&strGameShort=" + Uri.EscapeDataString(game) +
            "&strTicket=" + Uri.EscapeDataString(ticket));
        return (address, jar);

        async Task<Dictionary<string, object>> ReadTicket(string route, Dictionary<string, string> fields)
        {
            var (_, body) = await ReadScopedMemberPage(GamesReveurOrigin, new Uri(GamesReveurOrigin, route), jar, token, fields, GamesReveur,
                request =>
                {
                    request.Headers.Referrer = page;
                    request.Headers.Accept.ParseAdd("application/json");
                    request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                });
            return body.TrimStart().StartsWith("{", StringComparison.Ordinal) ? Parse(body) : new Dictionary<string, object>();
        }
    }
}
