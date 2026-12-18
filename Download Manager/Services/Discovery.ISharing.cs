using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MediaCm = "media.cm";
    private const string Udrop = "udrop.com";
    private const string OneCloudFile = "1cloudfile.com";
    private const string OneFileSharing = "1filesharing.com";
    private const string Yetifile = "yetifile.com";
    private const string Xenupload = "xenupload.com";
    private const string Wrzucaj = "wrzucaj.pl";
    private const string UploadGood = "uploadgood.online";
    private const string Ultimbox = "ultimbox.org";
    private const string RapidshareIo = "rapidshare.io";
    private const string SbUpload = "sbupload.com";
    private const string Rapidstone = "rapidstone.com";
    private const string MediaFilesCc = "mediafile.cc";
    private const string Nelion = "nelion.me";
    private const string NetnaijaFiles = "netnaijafiles.xyz";
    private const string MyQloud = "myqloud.org";
    private const string Myfiles = "myfiles.onl";
    private const string Mwdy = "mwdy.cc";
    private const string MundofileCom = "mundofile.com";
    private const string MundofileInfo = "mundofile.info";
    private const string Mp4Plus = "mp4plus.org";
    private const string Mp4Upload = "mp4upload.com";
    private const string Moondl = "moondl.com";
    private const string Modsbase = "modsbase.com";
    private const string MixShared = "mixshared.com";
    private const string Miravd = "miravd.com";
    private const string Mexa = "mexa.sh";
    private const string MegaDb = "megadb.net";
    private const string Mega4Upload = "mega4upload.net";
    private static readonly Regex MediaCmRoute = new(@"\A/(?:d/)?[a-z0-9]{12}/?\z", RegexOptions.IgnoreCase);
    private const string Katfile = "katfile.com";
    private const string Kenfiles = "kenfiles.com";
    private const string Larhu = "larhu.website";
    private const string LoadedFiles = "loadedfiles.net";
    private const string Loadstar = "loadstar.club";
    private const string LuluStream = "lulustream.com";
    private const string Koramaup = "koramaup.com";
    internal const string Iceyfile = "iceyfile.com";
    internal const string Imgnova = "imgnova.cc";
    internal const string Imgporn = "imgporn.to";
    internal const string Iosddl = "iosddl.net";
    internal const string IsraCloud = "isra.cloud";
    internal const string IwaraZip = "iwara.zip";
    internal const string ILoadUsenet = "iload-usenet.com";

    private static readonly Regex IYetiFileCode = new(@"\A/[a-z0-9]{1,120}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex IYetiDownloadLink = new("""["'](?<value>(?:https://[^"']+)?/[^"'<> ]*(?:pt=|download_token=)[^"'<> ]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string IShareCanonical(string host) => host switch
    {
        "katfile.co" or "katfile.biz" or "katfile.space" or "katfile.ws" or "katfile.vip" or "katfile.online" or "katfile.cloud" => Katfile,
        "kfs.space" => Kenfiles,
        "usersdownload.com" => SbUpload,
        "ninefile.com" => Yetifile,
        "shareplace.com" => Shareplace,
        "dirrtyshar.es" or "filesharing.io" => SharingWtf,
        "cloudvideo.tv" => MediaCm,
        "mwdy.org" => Mwdy,
        "uploadfiles.eu" or "modsbasedl.com" => Modsbase,
        "miravid.club" => Miravd,
        "mexashare.com" or "mx-sh.net" or "mexashare" => Mexa,
        "mediafiles.cc" or "mediafile.cloud" or "mediafiles.club" => MediaFilesCc,
        "mega4upload.com" or "mega4up.org" or "mega4up.com" => Mega4Upload,
        "mp4plusorg" => Mp4Plus,
        "larhu.com" => Larhu,
        "loadedfiles.st" or "loadedfiles.org" => LoadedFiles,
        "luluvdo.com" or "luluvid.com" or "lulu.st" or "tnmr.org" or "lulu0.ovh" or "luluvdoo.com" or "cdn1.site" or
            "lulust.com" or "luluvido.com" or "lplaygo.com" => LuluStream,
        "iceyfile.net" => Iceyfile,
        "ultimbox.com" => Ultimbox,
        "thotdrive.com" => Imgporn,
        "isracloud.com" => IsraCloud,
        _ => host
    };

    private static bool IsIYetiShare(string provider) => provider is OneCloudFile or OneFileSharing or Yetifile or Xenupload or Wrzucaj or Udrop or Ultimbox or UploadGood or Veeosync or TransferIoPl or Truefile or SyncsOnline or Iceyfile or Imgporn or Iosddl or IwaraZip or Koramaup or LoadedFiles or MediaFilesCc or NetnaijaFiles or RapidshareIo or Rapidstone or SbUpload or Shareplace or SharingWtf or SqzFile;
    private static bool IsIShareProvider(string provider) => IsIYetiShare(provider) || provider is Imgnova or IsraCloud or Katfile or Kenfiles or Larhu or Loadstar or LuluStream or MediaCm or Mega4Upload or MegaDb or Mexa or Miravd or MixShared or Modsbase or Moondl or Mp4Plus or Mp4Upload or MundofileCom or MundofileInfo or Mwdy or Myfiles or MyQloud or Nelion;
    private static bool IShareFilePath(Uri source, string provider) =>
        (IsIYetiShare(provider) ? IYetiFileCode : provider switch
        {
            Imgnova => GoodstreamPage, Larhu => LarhuPage, LuluStream or Mp4Upload or MyQloud => LuluPage, MediaCm => MediaCmRoute, _ => XFileSharePath
        }).IsMatch(source.AbsolutePath) &&
        source.Segments[1].Trim('/').ToLowerInvariant() is not ("login" or "register" or "folder" or "shared" or "account" or "upgrade" or "faq" or "upload");

    private static readonly Regex LarhuPage = new(@"\A/(?:(?:embed[-/])?[a-z0-9]{12}(?:\.html|/[^/]+)?|play\.php)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex LuluPage = new(@"\A/(?:(?:e/|embed[-/])?[a-z0-9]{12}(?:\.html|/[^/]+)?|d/[a-z0-9]+)/?\z", RegexOptions.IgnoreCase);

    internal static bool IsIShareForAccount(Uri source, string provider) =>
        IsIShareProvider(provider) && AnonymousShareProvider(source) == provider;

    private async Task<(Uri Url, string Name, long? Size)> ReadIShareDownloadSteps(Uri source, string site,
        CookieContainer accountCookies, CancellationToken token)
    {
        bool historical = site == Asdocs && IsHost(source, Asdfiles);
        var origin = new Uri("https://" + (historical ? source.Host : site) + "/");
        if (!IsTakefileOrigin(origin, source)) return default;
        var jar = accountCookies ?? new CookieContainer();
        Uri page;
        string html;
        try
        {
            (page, html) = await ReadScopedMemberPage(origin, source, jar, token, siteName: site, allowMissing: historical);
        }
        catch (Exception error) when (historical && !token.IsCancellationRequested &&
            error is HttpRequestException or InvalidDataException)
        {
            html = null;
            page = source;
        }
        if (html == null && historical)
        {
            var canonical = new UriBuilder(source) { Host = Asdocs }.Uri;
            return await ReadIShareDownloadSteps(canonical, site, jar, token);
        }
        if (html == null) return default;
        var visited = new HashSet<Uri> { page };
        for (int stage = 0; stage < 4; stage++)
        {
            if (ShareChallenge.IsMatch(html) || site == BippUpload && ShareWait.IsMatch(html)) return default;
            if (site == Asdocs && int.TryParse(ShareWait.Match(html).Groups["seconds"].Value, out int seconds) && seconds > 0)
            {
                if (seconds > 120) return default;
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            }
            var address = ReadMediaLink(page, FilePageValue(IYetiDownloadLink, html));
            if (address == null)
                foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
                {
                    string attrs = tag.Groups["attributes"].Value;
                    string classes = ReadHtmlAttribute(attrs, "class");
                    if (classes.IndexOf("btn-free", StringComparison.OrdinalIgnoreCase) < 0 &&
                        classes.IndexOf("download", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    address = ReadMediaLink(page, ReadHtmlAttribute(attrs, "href"));
                    if (address != null) break;
                }
            if (site == RapidshareIo && IsPostVideoAddress(address, "docs.google.com") && address.AbsolutePath == "/gview")
                address = ReadMediaLink(page, System.Web.HttpUtility.ParseQueryString(address.Query)["url"]);
            if (address == null || !IsAnonymousDelivery(address, site) || !visited.Add(address)) return default;
            var referrer = page;
            using var response = await OpenAnonymousShareResponse(address, site, jar, HttpMethod.Get,
                site == Asdocs ? (request, _) => request.Headers.Referrer = referrer : null, token);
            var responseAddress = response.RequestMessage.RequestUri;
            if (site == Asdocs && IsTakefileOrigin(origin, responseAddress) &&
                response.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                foreach (string cookie in cookies)
                {
                    try { jar.SetCookies(responseAddress, cookie); }
                    catch (CookieException) { }
                }
            }
            if (HasAnonymousAttachment(response)) return AnonymousAttachment(response);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/html") return default;
            page = responseAddress;
            html = await ReadText(response.Content, token);
        }
        return default;
    }

    private async Task CheckILoadAccount(SavedAccount account, CancellationToken token)
    {
        if (!string.IsNullOrEmpty(account.NewsServiceUsername) || !string.IsNullOrEmpty(account.ProtectedNewsServicePassword))
        {
            await CheckNativeUsenetAccount(account, token);
            return;
        }
        string password = account.Secret();
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(account.Name)) throw new IOException("Enter the iLoad username and password.");
        var origin = new Uri("https://www.iload-usenet.com/");
        var login = new Uri(origin, "login?_lang=en_US");
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, login, jar, token, siteName: ILoadUsenet);
        var (action, fields) = ReadRegionalForm(origin, page, html, (_, form) =>
            form.IndexOf("j_username", StringComparison.OrdinalIgnoreCase) >= 0 && form.IndexOf("j_password", StringComparison.OrdinalIgnoreCase) >= 0);
        if (action == null) throw new IOException("iLoad did not publish a supported login form.");
        fields["j_username"] = account.Name;
        fields["j_password"] = password;
        var (_, accountPage) = await ReadScopedMemberPage(origin, action, jar, token, fields, ILoadUsenet);
        var cookies = jar.GetCookies(origin);
        if (accountPage.IndexOf("j_password", StringComparison.OrdinalIgnoreCase) >= 0 || cookies["JSESSIONID"] == null ||
            cookies["remember-me"] == null && cookies["SPRING_SECURITY_REMEMBER_ME_COOKIE"] == null)
            throw new IOException("iLoad did not accept the saved account.");
        account.EngineStatus = "Signed in";
    }
}
