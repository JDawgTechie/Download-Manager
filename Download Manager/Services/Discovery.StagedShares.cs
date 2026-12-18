using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex ShareWait = new(
        """<span\b[^>]*class\s*=\s*["'][^"']*\bseconds[^"']*["'][^>]*>\s*(?<seconds>[0-9]{1,6})""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Up4streamWait = new(
        """\bWait\s*<span\b[^>]*>\s*(?<seconds>[0-9]{1,6})\s*</span>\s*seconds""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ShareChallenge = new(
        """data-sitekey\s*=|name\s*=\s*["'](?:captcha|code|h-captcha-response|g-recaptcha-response)["']|challenges\.cloudflare\.com""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex SharePremium = new(
        """(?:account\s*type|account\s*status|membership)\s*:?\s*(?:</?[^>]+>\s*){0,5}(?:premium|lifetime)\b""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex UploadyCountdown = new(
        """\bstart_countdown\b|\bvar\s+timeleft\s*=|\bid\s*=\s*["']wait-time["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool HasUploadRarConfirmation(string html) =>
        TakefileForms.Matches(html).Cast<Match>().Any(form =>
            TakefileInputs.Matches(form.Groups["body"].Value).Cast<Match>().Any(input =>
                ReadHtmlAttribute(input.Groups["attributes"].Value, "name") == "op" &&
                ReadHtmlAttribute(input.Groups["attributes"].Value, "value") == "download2"));

    private const string DlFile = "dl-file.com";

    private static bool UsesStagedShare(string site) => IsIShareProvider(site) || IsStagedShareFamily(site) || site is Transfaze or Tstorage or TurboVid or Ubiqfile or TheFilesLocker or TheUserCloud or TenStream or TheTube or Terabytez or SuperVideo or NowPlay or NxtFileDrop or Obligao or OkPrime or OkStream or CosmoBox or CrockDown or DailyUploads or DaoFile or DashFile or DataNodes or DataVaults or Deltabit or Depic or DesiUpload or DlFile or Dosya or DoUploads or DownloadAni or Downloadwella or Downup or DriveSgpedia or Dropload or Dropnshare or Dupload or Easybytez or Earnvids or EliteFile or Embedrise or Europeup or ExLoad or Ezvn or Fappic or Fastbit or Fastfile or Fastream or Fastt or FileAl or FileAxa or Fileblade or Filedd or Filedot or Filefox or Filekeeper or Fileland or FileMe or FilePv or FileQ or Fileris or FileServe or FileSpace or FilePayout or FilestoreMe or FileuploadPw or Filextras or Filezz or Filoz or Firefiles or Fireget or Flashbit or Flexy or Florenfile or Forafile or Freedl or Fsvid or Goodstream or GulfUp or Harefile or HdVid or HdVk or Hexload or Hot4Share or Hotlink or HxFile or Prefiles or PubgFile or QtyFiles or RapidCloud or RapidFileShare or RapidXCloud or RareFile or Rarlink or RepackCloud or Robofile or Safedock or Sakurafile or Savefiles or SendNow or Seedgrabber or Sharemods or Silkfile or StreamRuby or StreamWish or Subyshare or StreamA2z or StreamHb;
    private static bool HasSharePolicy(string site) => UsesStagedShare(site) || site is Anafast or BippUpload or DepositFiles or GfxFile or Devdrive or Doodrive or DosyaTc or DosyaUpload or DrFarfar or Dz4up or Fastupload or Fhscript or Fileknot or FileStank or Filezog or Fireload or AflamWatch;
    private static string ShareAccountStatus(string profile) => SharePremium.IsMatch(profile) ? "Signed in (Premium)" : "Signed in";

    private static SavedHttpPolicy SharePolicy(string site, SavedAccount account)
    {
        if (site == Anafast) return new SavedHttpPolicy(true, true, 0);
        if (site == Obligao) return new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        if (site is NowPlay or NxtFileDrop or OkPrime or OkStream) return new SavedHttpPolicy(true, true, 0);
        if (site == Harefile) return new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1, MaximumChunks: 1);
        if (site == HdVid) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 1, MaximumChunks: 2);
        if (site == GulfUp) return new SavedHttpPolicy(false, false, 0, MaximumChunks: 1);
        if (site == Goodstream) return new SavedHttpPolicy(true, true, 0);
        if (site == GfxFile) return new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 6, MaximumChunks: 1);
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        if (site == BippUpload) return new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 0 : 1);
        if (site == QtyFiles) return new SavedHttpPolicy(premium, premium, 0, ProbeRanges: premium, MaximumChunks: premium ? 10 : 1);
        if (site == Sakurafile) return new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumActiveFiles: 1, MaximumChunks: 1);
        if (site == SendNow) return new SavedHttpPolicy(true, premium, 0, MaximumActiveFiles: 10, MaximumChunks: premium ? 10 : 1);
        if (site is TransferIoPl or Truefile) return new SavedHttpPolicy(true, true, 0);
        if (site is Transfaze or Tstorage) return new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 0 : 1);
        if (site == TheFilesLocker) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 1, MaximumChunks: 8);
        if (site == TheUserCloud) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: premium ? 0 : 1);
        if (site == Ubiqfile) return new SavedHttpPolicy(premium, false, 0, MaximumActiveFiles: premium ? 0 : 1, ProbeRanges: premium, MaximumChunks: 1);
        if (site is Up4ever or Upload42) return new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1, MaximumChunks: 1);
        if (site == UploadTn) return new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 0 : 1);
        if (site == UploadCloud) return new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        if (site == UploadGood) return new SavedHttpPolicy(true, true, 0, MaximumChunks: premium ? 0 : 2);
        if (site == UploadsCloud) return new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 0 : 1);
        if (site == UplodIr || site == Vidshar) return new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        if (site == WorldFiles) return new SavedHttpPolicy(false, account != null, 0, MaximumActiveFiles: account == null ? 1 : 0,
            ProbeRanges: false, MaximumChunks: account == null ? 1 : 0);
        if (site == Wupfile) return new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        if (site == XVideosSharing) return new SavedHttpPolicy(true, true, 0, MaximumChunks: 2);
        if (site == Xubster) return new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 2 : 1);
        if (site is Xdisk or Xenupload or XFileSharing) return new SavedHttpPolicy(true, true, 0);
        if (site is OneCloudFile or OneFileSharing) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: site == OneFileSharing && account == null ? 1 : 0);
        if (site is TenGb or OneVid) return new SavedHttpPolicy(true, true, 0);
        if (site is Wrzucaj or Yetifile) return new SavedHttpPolicy(true, true, 0);
        if (site == Wipfiles) return new SavedHttpPolicy(true, true, 0, MaximumChunks: 2);
        if (site == Wayshare) return new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        if (site == Veeosync) return new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1, MaximumChunks: 1);
        if (site is Vidmoly or VidSpeed) return new SavedHttpPolicy(true, true, 0, MaximumChunks: 2);
        if (site == Vidroba) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 1, MaximumChunks: 2);
        if (site == Vipfile) return new SavedHttpPolicy(premium, false, 0, ProbeRanges: premium, MaximumChunks: 1);
        if (site == Vipr) return new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        if (site == Vtube) return new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 0 : 1);
        if (site == Vidoza) return new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 5, MaximumChunks: 1);
        if (site == Uploady) return new SavedHttpPolicy(false, false, 0, MaximumActiveFiles: premium ? 0 : 1,
            ProbeRanges: false, MaximumChunks: 1);
        if (site == Uptomega) return new SavedHttpPolicy(true, true, 0, MaximumChunks: 5);
        if (site == Uqload) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: account == null ? 2 : 0,
            MaximumChunks: account == null ? 2 : 0);
        if (site == Usersdrive) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: premium ? 5 : 1, MaximumChunks: 2);
        if (IsStagedShareFamily(site) || site is Udrop or Ultimbox or TurboVid or TenStream or TheTube or Terabytez) return new SavedHttpPolicy(true, true, 0);
        if (site == SyncsOnline) return new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1, MaximumChunks: 1);
        if (site == SuperVideo) return new SavedHttpPolicy(true, premium, 0, MaximumActiveFiles: premium ? 0 : 7, MaximumChunks: premium ? 2 : 1);
        if (site == Subyshare) return new SavedHttpPolicy(true, false, 0, MaximumChunks: 1, MaximumActiveFiles: premium ? 0 : 3);
        if (site is StreamRuby or StreamWish or StreamA2z or StreamHb or Seedgrabber or Silkfile) return new SavedHttpPolicy(true, true, 0);
        if (site == Sharemods) return new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        if (site == SqzFile) return new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        if (site == SharingWtf) return new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1, MaximumActiveFiles: 1);
        if (site == Shareplace) return new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 10 : 1, MaximumActiveFiles: premium ? 10 : 1);
        if (site is Safedock or Savefiles or SbUpload) return new SavedHttpPolicy(true, true, 0);
        if (site == Robofile) return new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 0 : 1);
        if (site == RareFile) return new SavedHttpPolicy(premium, premium, 0, ProbeRanges: premium, MaximumChunks: premium ? 0 : 1);
        if (site == Rarlink) return new SavedHttpPolicy(false, false, 0, ProbeRanges: false,
            MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: 1);
        if (site == RapidCloud) return new SavedHttpPolicy(premium, false, 0, ProbeRanges: premium, MaximumChunks: 1);
        if (site == RapidFileShare) return new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1, MaximumChunks: 1);
        if (site == Rapidstone) return new SavedHttpPolicy(premium, premium, 0, ProbeRanges: premium,
            MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 0 : 1);
        if (site is HdVk or HxFile) return new SavedHttpPolicy(true, true, 0);
        if (site is Prefiles or PubgFile or RapidXCloud or RapidshareIo or RepackCloud) return new SavedHttpPolicy(true, true, 0);
        if (site == Hexload) return new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        if (site == Hot4Share) return new SavedHttpPolicy(premium, false, 0, MaximumActiveFiles: premium ? 10 : 1, MaximumChunks: 1);
        if (site == IsraCloud) return new SavedHttpPolicy(premium, premium, 0, MaximumActiveFiles: premium ? 5 : 1, MaximumChunks: premium ? 2 : 1);
        if (site == Iosddl) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: account == null ? 0 : 1, MaximumChunks: 2);
        if (site == IwaraZip) return new SavedHttpPolicy(true, account != null, 0, MaximumChunks: account == null ? 1 : 0);
        if (site is Iceyfile or Imgnova or Imgporn) return new SavedHttpPolicy(true, true, 0);
        if (site is Katfile or Kenfiles)
            return new SavedHttpPolicy(premium, premium, 0, MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 2 : 1);
        if (site is Koramaup or Larhu or LuluStream) return new SavedHttpPolicy(true, true, 0);
        if (site == Loadstar) return new SavedHttpPolicy(account != null, account != null, 0,
            MaximumActiveFiles: account == null ? 1 : 0, MaximumChunks: account == null ? 1 : 0);
        if (site == MediaCm) return new SavedHttpPolicy(true, true, 0);
        if (site == MediaFilesCc) return new SavedHttpPolicy(true, premium, 0, MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 0 : 1);
        if (site == Nelion) return new SavedHttpPolicy(premium, false, 0, ProbeRanges: premium, MaximumActiveFiles: 10, MaximumChunks: 1);
        if (site == NetnaijaFiles) return new SavedHttpPolicy(true, true, 0);
        if (site == MyQloud) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 1, MaximumChunks: 5);
        if (site is Mwdy or Myfiles) return new SavedHttpPolicy(true, true, 0);
        if (site is MundofileCom or MundofileInfo) return new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 1, MaximumChunks: 1);
        if (site == Mp4Plus) return new SavedHttpPolicy(true, true, 0);
        if (site == Mp4Upload) return new SavedHttpPolicy(true, true, 0, MaximumActiveFiles: 1, MaximumChunks: 2);
        if (site == Moondl) return new SavedHttpPolicy(premium, premium, 0, ProbeRanges: premium,
            MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 0 : 1);
        if (site == Modsbase) return new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        if (site is Miravd or MixShared) return new SavedHttpPolicy(true, true, 0);
        if (site == Mexa) return new SavedHttpPolicy(true, premium, 0, MaximumActiveFiles: premium ? 0 : 1, MaximumChunks: premium ? 10 : 1);
        if (site == MegaDb) return new SavedHttpPolicy(true, true, 0, MaximumChunks: premium ? 0 : 10);
        if (site == Mega4Upload) return new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
        if (site == LoadedFiles) return new SavedHttpPolicy(true, premium, 0,
            MaximumActiveFiles: premium ? 0 : 5, MaximumChunks: premium ? 0 : 1);
        if (site == Hotlink) return new SavedHttpPolicy(true, premium, 0, MaximumChunks: premium ? 10 : 1);
        bool parallel = site != Europeup && (site is DashFile or DataNodes or DataVaults or Deltabit or DesiUpload or Devdrive or Doodrive or Dosya or DosyaUpload or DoUploads or Downloadwella or Downup or DriveSgpedia or Dropload or Dupload or Easybytez or Earnvids or Embedrise or ExLoad or Ezvn or Fastream or Fastt or Fastupload or Fhscript or Fileblade or Filekeeper or Fileland or FileStank or FileMe or FilePv or FileQ or Fileris or FileServe or FilePayout or FileuploadPw or Filextras or Filezz or Filoz or Firefiles or Fireload or Flexy or Forafile or AflamWatch or Fsvid ||
            premium && site is CrockDown or DepositFiles or DownloadAni or Fastbit or FileAl or FileAxa or Filedot or Filefox or Fileknot or Florenfile or Flashbit or Freedl);
        bool resume = site is not (Depic or Dz4up or EliteFile or Fappic or Filedd or Filezog) && (premium || parallel || site is Freedl or Fireload or Flashbit or FilestoreMe or FileAxa or Filedot or Fileknot or FileSpace or DailyUploads or DepositFiles or DlFile or DosyaTc or DrFarfar or Dropnshare or Europeup);
        int simultaneous = site switch
        {
            DailyUploads => 8,
            Europeup => 4,
            ExLoad => premium ? 10 : 1,
            Ezvn or Fappic or Fastream or Fastt or Fastupload => 0,
            Fastbit => premium ? 10 : 1,
            Fastfile => premium ? 4 : 1,
            Fhscript or FileAl or FileAxa or Fileblade or Filedot or Filekeeper or Fileland or FileStank or FileMe or FilePv or FileQ or Fileris or FilePayout or Filezog or FilestoreMe or FileuploadPw or Filextras or Filezz or Filoz => 0,
            FileServe => premium ? 0 : 1,
            FileSpace => premium ? 10 : 1,
            Fireget => premium ? 0 : 1,
            Firefiles or Fireload or Flashbit or Flexy or Florenfile or Forafile or Freedl or AflamWatch or Fsvid => 0,
            Filedd => 1,
            Filefox => premium ? 8 : 1,
            Fileknot => premium ? 0 : 1,
            DaoFile => premium ? 10 : 1,
            DashFile or DataNodes or DataVaults or Deltabit or Depic or DesiUpload or Devdrive or DlFile or Doodrive or Dosya or DosyaTc or DosyaUpload or
                DownloadAni or Downloadwella or Downup or DrFarfar or DriveSgpedia or Dropload or Dupload or Easybytez or Earnvids or EliteFile or Embedrise => 0,
            DoUploads => premium ? 0 : account == null ? 1 : 2,
            _ => premium || site == CosmoBox && account != null ? 0 : 1
        };
        return new SavedHttpPolicy(Resume: resume, Parallel: parallel, RequestIntervalMilliseconds: site == Fastfile ? 500 : 0,
            MaximumActiveFiles: simultaneous, ProbeRanges: resume,
            MaximumChunks: site is Filedd or FileSpace or FilestoreMe or Filezog or Fireget ||
                !premium && site is (Flashbit or Florenfile or Freedl) || !premium && site is (FileAl or Filedot or Filefox or Fileknot) ? 1 :
                site is Filefox or Florenfile && premium ? 4 : site == Flashbit && premium ? 3 : site == FileAxa && !premium ? 2 : site is Deltabit or ExLoad || site == Fastbit && premium || site == DoUploads && !premium ? 2 : 0);
    }

    private async Task<(Uri Url, string Name, long? Size)> FollowPublishedShareForms(Uri source, string site,
        CookieContainer cookies, CancellationToken token, string expectedFileId = null)
    {
        string host = site == Bigwarp && BigwarpDomains.Contains(source.Host) ? source.Host : ShareSiteRootHost(site);
        var origin = new Uri("https://" + host + "/");
        if (!IsTakefileOrigin(origin, source)) return default;
        var session = cookies ?? new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, source, session, token, siteName: site);
        for (int stage = 0; stage < 3; stage++)
        {
            if (ShareChallenge.IsMatch(html) || site == Uploady && UploadyCountdown.IsMatch(html) ||
                site == DataNodes && html.IndexOf("<download-countdown", StringComparison.OrdinalIgnoreCase) >= 0)
                return default;
            (Uri Address, Dictionary<string, string> Fields, string Operation) step = default;
            foreach (Match form in TakefileForms.Matches(html))
            {
                string attributes = form.Groups["attributes"].Value;
                if (!string.Equals(ReadHtmlAttribute(attributes, "method"), "post", StringComparison.OrdinalIgnoreCase)) continue;
                string action = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "action"));
                if (!Uri.TryCreate(page, action, out var endpoint) || !IsTakefileOrigin(origin, endpoint)) continue;
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
                {
                    string attrs = input.Groups["attributes"].Value;
                    string name = ReadHtmlAttribute(attrs, "name");
                    string kind = ReadHtmlAttribute(attrs, "type");
                    if (name.Length > 0 && (kind.Equals("hidden", StringComparison.OrdinalIgnoreCase) || name == "method_free"))
                        fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
                }
                if (fields.TryGetValue("op", out string operation) && operation is "download1" or "download2" &&
                    (expectedFileId == null || fields.TryGetValue("id", out string id) && id == expectedFileId))
                {
                    step = (endpoint, fields, operation);
                    break;
                }
            }
            if (step.Address == null) return default;
            var wait = ShareWait.Match(html);
            if (!wait.Success && site == Up4stream) wait = Up4streamWait.Match(html);
            if (step.Operation == "download2" && int.TryParse(wait.Groups["seconds"].Value, out int seconds) && seconds > 0)
            {
                if (seconds > 120) throw new IOException($"{site} requests a longer wait. Open the file page in your browser to continue.");
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, step.Address);
            string cookie = session.GetCookieHeader(step.Address);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Content = new FormUrlEncodedContent(step.Fields);
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            if (response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (string update in updates)
                    try { session.SetCookies(step.Address, update); }
                    catch (CookieException) { }
            if (HasAnonymousAttachment(response)) return AnonymousAttachment(response);
            if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location is { } location)
            {
                var delivery = new Uri(step.Address, location);
                if (!IsAnonymousDelivery(delivery, site)) return default;
                if ((site == Abstream && AbstreamPage(delivery).Id == null || site == Anafast && AnonymousShareProvider(delivery) != Anafast))
                {
                    using var video = await OpenAnonymousShareResponse(delivery, site, session, HttpMethod.Head,
                        (request, _) => request.Headers.Referrer = page, token);
                    if (HasAnonymousAttachment(video) || video.IsSuccessStatusCode &&
                        video.Content.Headers.ContentType?.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true)
                        return AnonymousAttachment(video);
                    return default;
                }
                var found = await ReadAnonymousShare(delivery, site, session, token);
                if (found.Url != null) return found;
                if (!IsTakefileOrigin(origin, delivery)) return default;
                (page, html) = await ReadScopedMemberPage(origin, delivery, session, token, siteName: site);
            }
            else
            {
                string mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!response.IsSuccessStatusCode || mediaType != "text/html" && !(site == Hexload && mediaType == "application/json")) return default;
                page = step.Address;
                html = await ReadText(response.Content, token);
                if (site == Hexload && (await ProbeHexloadDelivery(page, html, session, token)) is { Url: not null } hex)
                    return hex;
            }
            if (site == UploadRar && HasUploadRarConfirmation(html)) continue;
            foreach (Match link in AlphaEpisodeAnchors.Matches(html))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
                if (href.Length == 0 || !Uri.TryCreate(page, href, out var address) || address == page ||
                    !IsAnonymousDelivery(address, site)) continue;
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                if (!label.StartsWith("Download", StringComparison.OrdinalIgnoreCase)) continue;
                Action<HttpRequestMessage, Uri> referrer = site is Abstream or Anafast ? (request, _) => request.Headers.Referrer = page : null;
                using var attachment = await OpenAnonymousShareResponse(address, site, session, HttpMethod.Head, referrer, token);
                if (HasAnonymousAttachment(attachment) || site is (Abstream or Anafast) && attachment.IsSuccessStatusCode &&
                    attachment.Content.Headers.ContentType?.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true)
                    return AnonymousAttachment(attachment);
            }
        }
        return default;
    }
}
