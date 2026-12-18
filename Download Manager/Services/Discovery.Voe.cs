using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Voe = "voe.sx";
    private static readonly HashSet<string> VoeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "voe.sx", "voe-unblock.com", "voe-unblock.net", "voeunblock.com",
        "voeunblk.com", "voeunblck.com", "voe-un-block.com", "un-block-voe.net",
        "voeunbl0ck.com", "voeunblock1.com", "voeunblock2.com", "voeunblock3.com",
        "voeunblock4.com", "voeunblock5.com", "voeunblock6.com", "voeun-block.net",
        "v-o-e-unblock.com", "audaciousdefaulthouse.com", "launchreliantcleaverriver.com", "reputationsheriffkennethsand.com",
        "fittingcentermondaysunday.com", "housecardsummerbutton.com", "fraudclatterflyingcar.com", "bigclatterhomesguideservice.com",
        "uptodatefinishconferenceroom.com", "realfinanceblogcenter.com", "tinycat-voe-fashion.com", "20demidistance9elongations.com",
        "telyn610zoanthropy.com", "toxitabellaeatrebates306.com", "greaseball6eventual20.com", "745mingiestblissfully.com",
        "19turanosephantasia.com", "30sensualizeexpression.com", "321naturelikefurfuroid.com", "449unceremoniousnasoseptal.com",
        "cyamidpulverulence530.com", "boonlessbestselling244.com", "antecoxalbobbing1010.com", "matriculant401merited.com",
        "scatch176duplicities.com", "35volitantplimsoles5.com", "tummulerviolableness.com", "tubelessceliolymph.com",
        "availedsmallest.com", "counterclockwisejacky.com", "monorhinouscassaba.com", "urochsunloath.com",
        "simpulumlamerop.com", "wolfdyslectic.com", "metagnathtuggers.com", "gamoneinterrupted.com",
        "chromotypic.com", "crownmakermacaronicism.com", "generatesnitrosate.com", "yodelswartlike.com",
        "figeterpiazine.com", "cigarlessarefy.com", "valeronevijao.com", "apinchcaseation.com",
        "nectareousoverelate.com", "phenomenalityuniform.com", "nonesnanking.com", "troyyourlead.com",
        "stevenimaginelittle.com", "edwardarriveoften.com", "lukecomparetwo.com", "bradleyviewdoctor.com",
        "jamiesamewalk.com", "seanshowcould.com", "sandrataxeight.com", "jayservicestuff.com",
        "graceaddresscommunity.com", "loriwithinfamily.com", "roberteachfinal.com", "erikcoldperson.com",
        "jasminetesttry.com", "heatherdiscussionwhen.com", "robertplacespace.com", "alleneconomicmatter.com",
        "josephseveralconcern.com", "donaldlineelse.com", "bethshouldercan.com", "thomasalthoughhear.com",
        "richardstorehalf.com", "brittneystandardwestern.com", "sandratableother.com", "robertordercharacter.com",
        "maxfinishseveral.com", "alejandrocenturyoil.com", "heatherwholeinvolve.com", "kristiesoundsimply.com",
        "adrianmissionminute.com", "nathanfromsubject.com", "jennifercertaindevelopment.com", "richardsignfish.com",
        "diananatureforeign.com", "jonathansociallike.com", "sarahnewspaperbeat.com", "johnalwayssame.com",
        "kellywhatcould.com", "jilliandescribecompany.com", "lukesitturn.com", "mikaylaarealike.com",
        "christopheruntilpoint.com", "walterprettytheir.com", "crystaltreatmenteast.com", "lauradaydo.com",
        "lancewhosedifficult.com", "dianaavoidthey.com", "jefferycontrolmodel.com", "marissasharecareer.com",
        "charlestoughrace.com", "timmaybealready.com", "richardquestionbuilding.com", "charlessheimprove.com",
        "maryspecialwatch.com", "kathyinformationwhether.com", "bryantenunder.com", "vickisaveworker.com",
        "rebeccacostthousand.com", "lindalastattack.com", "jessicayeahcatch.com", "jeanprofessorcentral.com",
        "juliewomanwish.com", "garylargeavailable.com", "jennifereconomicgive.com", "pamelachangemission.com",
        "ellenpoliticalfollow.com", "matthewhotelscience.com", "nicolehappyoutside.com", "rebeccapracticeloss.com",
        "eugenemakedraw.com", "johnfullwonder.com", "katherineschoolphone.com", "jamesbornmain.com",
        "teresapoliticallearn.com", "megankiddifference.com", "derricknationtop.com", "shanelocaldog.com",
        "caseyseemavoid.com", "arianathankspecial.com", "loritrainingstate.com", "goofy-banana.com"
    };
    private static readonly Regex VoeFolderPath = Route(@"/folder/[a-zA-Z0-9]+");
    private static readonly Regex VoeEmbedPath = Route(@"/e/[a-zA-Z0-9]{12}");
    private static readonly Regex VoeHlsValue = new("""["']hls["']\s*:\s*["'](?<value>[^"'<>]+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VoeCaptionTag = new(@"<track\b(?<attrs>[^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VoeJsonScript = new("""<script\b(?=[^>]*\btype\s*=\s*["']application/json["'])[^>]*>\s*(?<value>[\s\S]*?)\s*</script\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VoeEncodedConfig = new("""\bMKGMa\s*=\s*(?<quote>["'])(?<value>[^"']{1,262144})\k<quote>""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VoeMarkers = new("""=\s*\[(?<markers>\s*(?:'[^'\r\n]{2,12}'\s*,?\s*){5,8})\]\s*,""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VoeMarker = new(@"'(?<value>[^']+)'", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VoeLoader = new("""<script\b[^>]*\bsrc\s*=\s*["'](?<value>/js/loader[.a-z0-9_-]{1,100}\.js)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static bool IsVoeFolder(Uri source) => source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        IsWeb(source) && VoeAliases.Contains(FolderDomain(source)) && VoeFolderPath.IsMatch(source.AbsolutePath);

    private static Uri VoePublishedPlaylist(Uri page, string html)
    {
        foreach (Match match in VoeHlsValue.Matches(html))
        {
            string value = WebUtility.HtmlDecode(match.Groups["value"].Value).Replace("\\/", "/");
            if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && value.Length is > 0 and <= 4096)
            {
                try { value = Encoding.UTF8.GetString(Convert.FromBase64String(value)); }
                catch (FormatException) { continue; }
            }
            var playlist = ReadMediaLink(page, value);
            if (playlist != null && IsPlaylist(playlist)) return playlist;
        }
        return null;
    }

    private async Task<Uri> ReadVoePlayerPlaylist(Uri page, string html, CancellationToken token)
    {
        var published = VoePublishedPlaylist(page, html);
        if (published != null) return published;
        string encoded = FilePageValue(VoeEncodedConfig, html);
        var parser = new JavaScriptSerializer { MaxJsonLength = 262144 };
        foreach (Match script in VoeJsonScript.Matches(html))
        {
            string text = script.Groups["value"].Value;
            if (text.Length is 0 or > 262144) continue;
            try
            {
                object content = parser.DeserializeObject(text);
                if (content is Dictionary<string, object> config && VoeConfigPlaylist(page, config) is { } clear) return clear;
                if (encoded.Length == 0 && content is System.Collections.IList entries && entries.Count == 1 && entries[0] is string payload)
                    encoded = payload;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        if (encoded.Length is 0 or > 262144) return null;

        string markers = VoeMarkers.Match(html).Groups["markers"].Value;
        if (markers.Length == 0 && ReadMediaLink(page, FilePageValue(VoeLoader, html)) is { } scriptAddress && IsTakefileOrigin(page, scriptAddress))
        {
            using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, scriptAddress);
            request.Headers.Referrer = page;
            using var response = await SendForHeaders(request, token);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is not > 1048576)
            {
                string loader = await ReadText(response.Content, token);
                if (loader.Length <= 1048576 && !ShareChallenge.IsMatch(loader)) markers = VoeMarkers.Match(loader).Groups["markers"].Value;
            }
        }
        if (markers.Length == 0) return null;

        try
        {
            string stage = new string(encoded.Select(value => value switch
            {
                >= 'A' and <= 'Z' => (char)('A' + (value - 'A' + 13) % 26),
                >= 'a' and <= 'z' => (char)('a' + (value - 'a' + 13) % 26),
                _ => value
            }).ToArray());
            foreach (Match marker in VoeMarker.Matches(markers)) stage = stage.Replace(marker.Groups["value"].Value, "");
            var inner = Convert.FromBase64String(stage.Replace("_", ""));
            var base64 = new char[inner.Length];
            for (int index = 0; index < inner.Length; index++) base64[index] = (char)(inner[inner.Length - index - 1] - 3);
            string json = new UTF8Encoding(false, true).GetString(Convert.FromBase64CharArray(base64, 0, base64.Length));
            return VoeConfigPlaylist(page, ReadProviderJsonObject(json));
        }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Uri VoeConfigPlaylist(Uri page, Dictionary<string, object> config)
    {
        if (IsArchiveFlagSet(Get(config, "encrypted")) || IsArchiveFlagSet(Get(config, "drm"))) return null;
        return new[] { Get(config, "file"), Get(config, "source"), Get(config, "hls") }
            .Concat(AlfafileRows(config, "sources").Select(row => Get(row, "file") ?? Get(row, "src")))
            .Select(value => ReadMediaLink(page, value)).FirstOrDefault(address => IsPublishedFileDelivery(address) && IsPlaylist(address));
    }

    private static void AddVoeCaptions(Package package, Uri page, string html)
    {
        var seen = new HashSet<Uri>();
        foreach (Match track in VoeCaptionTag.Matches(html))
        {
            string attrs = track.Groups["attrs"].Value;
            if (ReadHtmlAttribute(attrs, "kind") is not ("subtitles" or "captions")) continue;
            var link = ReadMediaLink(page, ReadHtmlAttribute(attrs, "src"));
            if (link == null || FileNames.Extension(link.AbsolutePath).ToLowerInvariant() is not (".srt" or ".vtt") ||
                !seen.Add(link)) continue;
            string label = ReadHtmlAttribute(attrs, "srclang");
            if (label.Length == 0) label = seen.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            AddEGalleryFile(package, link, package.Name + "-" + label + FileNames.Extension(link.AbsolutePath));
        }
    }

    private async Task<IReadOnlyList<Package>> DiscoverVoeFolder(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsVoeFolder(source) || account != null && account is not { Enabled: true, Provider: Voe }) return null;
        var origin = new Uri("https://voe.sx/");
        var jar = account == null ? new CookieContainer() : await OpenShareSiteSession(account, token);
        var seen = new HashSet<Uri>();
        var media = new HashSet<Uri>();
        var entries = new List<Package>();
        var page = new Uri(origin, source.PathAndQuery);
        string path = page.AbsolutePath.TrimEnd('/');
        for (; page != null && seen.Count < 50 && seen.Add(page);)
        {
            var (listing, html) = await ReadScopedMemberPage(origin, page, jar, token, siteName: Voe);
            if (ShareChallenge.IsMatch(html)) break;
            var links = SPageLinks(listing, html).Where(IsPublishedFileDelivery).ToList();
            foreach (var target in links.Where(link => AnonymousShareProvider(link) == Voe))
            {
                if (!media.Add(target)) continue;
                var package = await DiscoverAnonymousShare(target, destination, account, token, allowBrowser: false);
                if (package != null) entries.Add(package);
            }
            page = links.FirstOrDefault(link => IsTakefileOrigin(origin, link) && link.AbsolutePath.TrimEnd('/') == path &&
                HttpUtility.ParseQueryString(link.Query)["page"] != null && !seen.Contains(link));
        }
        return entries.Count > 0 ? entries : null;
    }
}
