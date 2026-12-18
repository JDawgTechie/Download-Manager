using System.IO;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly HashSet<string> AdFlyDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "aclabink.com", "activeation.com", "activetect.net", "activeterium.com", "adf.acb.im", "adf.ly", "agileurbia.com",
        "alien.apkmania.co", "anthargo.com", "aporasal.net", "apticirl.com", "atabencot.net", "atharori.net", "atomcurve.com",
        "atominik.com", "ay.gy", "babblecase.com", "barsoocm.com", "battleate.com", "baymaleti.net", "bitigee.com",
        "bluenik.com", "brightvar.bid", "briskgram.net", "briskrange.com", "brisktopia.com", "bullads.net", "casualient.com",
        "cesinthi.com", "chathu.apkmania.co", "chuxoast.com", "cinebo.net", "clearload.bid", "clesolea.com", "coginator.com",
        "cogismith.com", "combostruct.com", "cowner.net", "dapalan.com", "dashsphere.com", "dataurbia.com", "dl.android-zone.org",
        "ecleneue.com", "eloism.net", "ethobleo.com", "evassmat.com", "fainbory.com", "fasttory.com", "favoacew.com",
        "fiaharam.net", "fumacrom.com", "fuyukai-desu.garuda-raws.net", "gatustox.net", "gdanstum.net", "gloyah.net", "hadsucma.com",
        "hideadew.com", "hinafinea.com", "hurirk.net", "infopade.com", "j.gs", "kaitect.com", "keistaru.com",
        "kializer.com", "kibuilder.com", "kimechanic.com", "kudoflow.com", "larati.net", "libittarc.com", "linkjaunt.com",
        "linkup.pro", "lopoteam.com", "lyksoomu.com", "magybu.net", "metastead.com", "microify.com", "mmoity.com",
        "motriael.com", "myurl.in", "neexulro.net", "nimbleinity.com", "oaxyteek.net", "onisedeo.com", "onizatop.net",
        "optitopt.com", "out.unionfansub.com", "packs.redmusic.pl", "packs2.redmusic.pl", "picocurl.com", "pintient.com", "q.gs",
        "quainator.com", "quamiller.com", "queuecosm.bid", "raboninco.com", "rapidteria.com", "rapidtory.com", "regecish.net",
        "restorecosm.bid", "riffhold.com", "scuseami.net", "shycmedi.com", "simizer.com", "skamaker.com", "skamason.com",
        "sluppend.com", "smeartha.com", "sostieni.ilwebmaster21.com", "sprysphere.com", "st.uploadit.host", "stratoplot.com", "streamvoyage.com",
        "swarife.com", "swiftation.com", "swifttopia.com", "swiftviz.net", "thacorag.com", "thouth.net", "threadsphere.bid",
        "tinyical.com", "tinyium.com", "tonancos.com", "turboagram.com", "twineer.com", "twiriock.com", "uclaut.net",
        "uhishado.com", "usfinf.net", "usheethe.com", "velocicosm.com", "velociterium.com", "viahold.com", "vializer.com",
        "viwright.com", "vonasort.com", "wirecellar.com", "xervoo.net", "xterca.net", "yabuilder.com", "yamechanic.com",
        "yoalizer.com", "yobuilder.com", "yoineer.com", "yoitect.com", "zipansion.com", "zipteria.com", "zipvale.com",
        "zo.ee",
    };

    private static readonly Regex BrowserShortCode = new(@"\A/[A-Za-z0-9]{1,160}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BrowserVideoLink = new(@"\A/video/[A-Za-z0-9_-]{1,160}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BrowserPostLink = new(@"\A/[a-z0-9-]{1,200}/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BrowserLinkvertiseLink = new(@"\A/[0-9]{1,18}/[A-Za-z0-9_.-]{1,160}(?:/dynamic)?/?\z",
        RegexOptions.CultureInvariant);
    private const string FrameReviewId = "[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}";
    private static readonly Regex BrowserFrameReview = new(
        @"\A/reviews/" + FrameReviewId + "(?:/" + FrameReviewId + @")?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string BcVcPath = @"/(?:[0-9]+/[^\s]+|[a-zA-Z0-9]{5,7})";
    private static readonly Regex BrowserBcVc = new(@"\A" + BcVcPath + @"/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex BrowserAdPath = new(@"\A/[A-Za-z0-9-]{2,160}/?\z", RegexOptions.CultureInvariant);

    internal Func<Uri, CancellationToken, Task<(Uri Address, SavedAccount Account)>> RequestBrowserLink { get; set; }

    internal static bool IsWebDestination(Uri address) =>
        address != null && IsWeb(address) && address.UserInfo.Length == 0 && address.Host.Length > 0;

    private static bool IsBrowserLink(Uri address)
    {
        if (!IsWebDestination(address) || !address.IsDefaultPort || address.AbsolutePath == "/") return false;
        string host = address.Host.StartsWith("www.", StringComparison.Ordinal) ? address.Host.Substring(4) : address.Host;
        string path = address.AbsolutePath;
        if (AvxSite(address) != null && AvxRelayPath.IsMatch(path)) return true;
        if (IsMightyShortLink(address) || GetShortLinkRule(address) is { BrowserOnPage: true, ReadPublishedRedirect: true }) return true;
        if (IsBurningSeries(address) && BurningSeriesRelay.IsMatch(path)) return true;
        return host switch
        {
            "abdl.st" => BrowserVideoLink.IsMatch(path),
            "adultdb.io" => BrowserPostLink.IsMatch(path) &&
                path.Trim('/') is not ("contact" or "about" or "privacy-policy" or "terms" or "login" or "register"),
            "adfoc.us" => BrowserShortCode.IsMatch(path) &&
                path.Trim('/').ToLowerInvariant() is not ("login" or "register" or "signup" or "advertise" or "visitors" or
                    "contact" or "forum" or "faq" or "terms" or "privacy" or "report" or "support" or "dashboard" or "payouts"),
            "adshort.co" or "adsrt.com" or "adsrt.me" or "adshort.me" or "adshort.im" =>
                BrowserShortCode.IsMatch(path) && path.Trim('/').ToLowerInvariant() is not
                    ("login" or "register" or "signup" or "support" or "contact" or "faq" or "terms" or "privacy" or
                     "payout-rates" or "advertise" or "dashboard" or "api"),
            "mylink.vc" or "mylink.li" or "mylink.how" or "mylink.cx" or "myl.li" => GetShortLinkRule(address) != null,
            "ally.sh" or "al.ly" or "dausel.co" => GetShortLinkRule(address) != null,
            "btcut.io" or "psa.btcut.io" => BrowserShortCode.IsMatch(path),
            "byte.to" => GetShortLinkRule(address) != null,
            "camshowdownload.com" => GetShortLinkRule(address) != null,
            "clicka.cc" or "ez4short.com" or "fc.lc" or "fcc.lc" or "short.fc-lc.com" or "short.articlix.com" or "fc-lc.com" or "fc-lc.xyz" => GetShortLinkRule(address) != null,
            "clicksfly.com" or "clkfly.pw" or "clk.asia" or "enit.in" or "clictune.com" or "mylinks.xyz" or "dlink4.com" or "dlink8.com" =>
                GetShortLinkRule(address) != null,
            "cuttty.com" or "cuty.io" or "cutty.app" or "cety.app" or "cuttlinks.com" =>
                BrowserShortCode.IsMatch(path) && path.Trim('/').ToLowerInvariant() is not
                    ("login" or "register" or "signup" or "contact" or "privacy" or "terms" or "dashboard" or "api"),
            "linkjust.com" or "tei.ai" or "loan2host.com" or "tii.ai" or "tii.la" or "tpi.li" or "wishes2.com" or "ckk.ai" =>
                GetShortLinkRule(address) != null,
            "mdh.to" => GetShortLinkRule(address) != null,
            "linkvertise.com" => BrowserLinkvertiseLink.IsMatch(path),
            "app.frame.io" => BrowserFrameReview.IsMatch(path),
            "bc.vc" or "bcvc.live" or "bcvc.ink" or "bcvc.xyz" or "bcvc2.com" or "bcvcgo.xyz" or "bvmbcvc.com" =>
                BrowserBcVc.IsMatch(path) && path.Trim('/') is not ("privacy" or "signup" or "register" or "contact" or "terms" or "login"),
            "besargaji.com" or "ponselharian.com" or "bahasteknologi.com" or "bestcash2020.com" =>
                BrowserAdPath.IsMatch(path) && path.Trim('/') is not ("privacy" or "signup" or "register" or "contact" or "terms" or "login"),
            _ => AdFlyDomains.Contains(host) &&
                 !Regex.IsMatch(path, @"\A/(?:link-deleted\.php|index|login|static)(?:/|\.|\z)", RegexOptions.IgnoreCase)
        };
    }

    private async Task<(Uri Address, SavedAccount Account)> ReadBrowserLinks(Uri address, SavedAccount account, CancellationToken token)
    {
        if (RequestBrowserLink == null) return (address, account);
        var visited = new HashSet<Uri>();
        while (IsBrowserLink(address))
        {
            if (visited.Count >= 8 || !visited.Add(BrowserLinkIdentity(address)))
                throw new InvalidDataException("The destination points back to a browser step that is already open.");
            var destination = await RequestBrowserLink(address, token);
            token.ThrowIfCancellationRequested();
            if (!IsWebDestination(destination.Address)) throw new IOException("The browser step was canceled.");
            address = await ResolveShortLinks(destination.Address, token);
            account = destination.Account;
        }
        return (address, account);
    }

    private static Uri BrowserLinkIdentity(Uri address)
    {
        string host = address.Host.StartsWith("www.", StringComparison.Ordinal) ? address.Host.Substring(4) : address.Host;
        if (host is not ("adfoc.us" or "adshort.co" or "adsrt.com" or "adsrt.me" or "adshort.me" or "adshort.im" or
            "adultdb.io" or "ally.sh" or "al.ly" or "dausel.co") && !AdFlyDomains.Contains(host)) return address;
        return new UriBuilder(address)
        {
            Host = host, Scheme = "https", Port = -1, Fragment = "", Path = address.AbsolutePath.TrimEnd('/')
        }.Uri;
    }
}
