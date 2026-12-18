using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Anonzip = "anonzip.com";
    private const string Anafast = "anafast.org";
    internal const string Apkadmin = "apkadmin.com";
    private const string Asfile = "asfile.al";
    private const string Asdocs = "asdocs.net";
    private const string Asdfiles = "asdfiles.com";
    private const string Axfc = "axfc.net";
    private const string Beatexs = "beatexs.com";
    private const string BestFile = "bestfile.io";
    private const string Bezsms = "bezsms.org";
    private const string Bigwarp = "bigwarp.pro";
    internal const string BippUpload = "bippupload.com";
    private const string Cnubis = "cnubis.com";
    private const string BowFile = "bowfile.com";
    private const string Brainzaps = "brainzaps.tv";
    private const string BrFiles = "brfiles.com";
    private const string BrUpload = "brupload.net";
    private const string BtaFile = "btafile.com";
    private const string BytShare = "byt.su";
    private const string CdnPlus = "cdnplus.org";
    private const string ClickNPlay = "clicknplay.to";
    private const string Cloubix = "cloubix.com";
    private const string CloudShare = "cloud-share.in";
    internal const string CloudGhost = "cloudghost.net";
    private const string CosmoBox = "cosmobox.org";
    internal const string DaoFile = "daofile.com";
    private const string Dasan = "dasan.co";
    private const string DashFile = "dashfile.net";
    private const string DataNodes = "datanodes.to";
    private const string Deltabit = "deltabit.co";
    private const string Depic = "depic.me";
    private const string Dosya = "dosya.co";
    private const string DosyaTc = "dosya.tc";
    private const string DosyaUpload = "dosyaupload.com";
    internal const string DoUploads = "douploads.net";
    private const string Doodrive = "doodrive.com";
    private const string DownloadAni = "downloadani.me";
    private const string Downloadwella = "downloadwella.com";
    internal const string Downup = "downup.me";
    internal const string Dupload = "dupload.net";
    internal const string Dz4up = "dz4up1.com";
    private static readonly string[] Dz4upDomains = { Dz4up, "dz4up.com", "speed4up.net", "speed4up.com" };
    private const string Fappic = "fappic.com";
    private const string Fastbit = "fastbit.cc";
    internal const string GulfUp = "gulf-up.com";
    internal const string Goodstream = "goodstream.one";
    internal const string Harefile = "harefile.com";
    internal const string HdVk = "hd-vk.com";
    internal const string Hexload = "hexload.com";
    internal const string Hot4Share = "hot4share.com";
    internal const string Hotlink = "hotlink.cc";
    internal const string Prefiles = "prefiles.com";
    internal const string PubgFile = "pubg-file.si";
    internal const string QtyFiles = "qtyfiles.com";
    internal const string RapidCloud = "rapidcloud.cc";
    internal const string RapidFileShare = "rapidfileshare.net";
    internal const string RapidXCloud = "rapidx.cloud";
    internal const string RareFile = "rarefile.net";
    internal const string Rarlink = "rarlink.com";
    internal const string RepackCloud = "repackcloud.com";
    internal const string Robofile = "robofile.net";
    internal const string SendNow = "send.now";
    internal const string Seedgrabber = "seedgrabber.com";
    private static readonly HashSet<string> SendNowDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        SendNow, "send.cm", "sendit.cloud", "usersfiles.com", "tusfiles.com", "tusfiles.net", "userscloud.com", "usercdn.com"
    };
    internal const string Safedock = "safedock.io";
    internal const string Sakurafile = "sakurafile.com";
    internal const string Savefiles = "savefiles.com";
    internal static bool IsRShareForAccount(Uri source, string provider) =>
        (provider is QtyFiles or RapidCloud or RapidFileShare or RapidXCloud or RareFile or Rarlink or RepackCloud or Robofile or Safedock or Sakurafile or Savefiles) && AnonymousShareProvider(source) == provider;
    internal static bool IsPubgShare(Uri address) => AnonymousShareProvider(address) == PubgFile;
    internal static bool IsPrefilesShare(Uri address) => AnonymousShareProvider(address) == Prefiles;
    internal const string HxFile = "hxfile.co";
    private static readonly string[] HexloadDomains = { Hexload, "hexupload.net", "hexupload.com" };
    internal static bool IsHexload(Uri source) => AnonymousShareProvider(source) == Hexload;
    internal static bool IsHotlink(Uri source) => AnonymousShareProvider(source) == Hotlink;
    internal const string HdVid = "hdbestvd.online";
    private static readonly string[] HdVidDomains = { HdVid, "hdvid.tv", "hdvid.fun", "hdthevid.online" };
    internal static bool IsHdVid(Uri source) => AnonymousShareProvider(source) == HdVid;
    private static readonly Regex GoodstreamPage = new(@"\A/(?:embed-)?(?<id>[a-z0-9]{12})(?:\.html|/[^/]+)?/?\z", RegexOptions.IgnoreCase);
    internal static bool IsGoodstream(Uri source) => AnonymousShareProvider(source) == Goodstream;
    internal const string GfxFile = "gfxfile.com";
    private const string Fastfile = "fastfile.cc";
    private const string Fastream = "fastream.to";
    private const string Fastt = "fastt.gg";
    private const string Fastupload = "fastupload.io";
    private const string Fhscript = "fhscript.com";
    private const string FileAl = "file.al";
    private const string FileAxa = "fileaxa.com";
    private const string Fileblade = "fileblade.com";
    private const string Filedd = "filedd.com";
    private const string Filedot = "filedot.sc";
    private const string Filefox = "filefox.cc";
    private const string Filekeeper = "filekeeper.net";
    private const string Fileknot = "fileknot.io";
    private const string Fileland = "fileland.io";
    private const string FileMe = "file-me.top";
    private const string FilePv = "filepv.com";
    private const string FileQ = "fileq.net";
    private const string Fileris = "fileris.com";
    private const string FileServe = "fileserve.com";
    private const string FileSpace = "filespace.com";
    private const string FilePayout = "filespayout.com";
    private const string FileStank = "filestank.com";
    private const string FilestoreMe = "filestore.me";
    private const string FileuploadPw = "fileupload.pw";
    private const string Filextras = "filextras.com";
    private const string Filezz = "filezz.cloud";
    private const string Filoz = "filoz.net";
    private const string Filezog = "filezog.com";
    private const string Forafile = "forafile.com";
    private const string Freedl = "freedl.ink";
    private static readonly string[] FreedlDomains = { Freedl, "frdl.to", "frdl.io", "frdl.is", "frdl.my" };
    private const string AflamWatch = "fs.aflam.watch";
    private const string Fsvid = "fsvid.lol";
    private const string Firefiles = "firefiles.org";
    private const string Fireget = "fireget.com";
    private const string Fireload = "fireload.com";
    private const string Flashbit = "flashbit.cc";
    private const string Flexy = "flexy.stream";
    private const string Florenfile = "florenfile.com";
    private static readonly string[] FiledotDomains = { Filedot, "filedot.st", "filedot.to", "filedot.top", "filedot.xyz" };
    private static readonly Regex FappicThumbnail = new(@"\A/i/[0-9]+/(?<id>[a-z0-9]{12})_t\.jpg\z", RegexOptions.IgnoreCase);
    private const string ExLoad = "ex-load.com";
    private const string Ezvn = "ezvn.net";
    private static readonly Regex ExLoadId = new(@"\A[a-z0-9]{12}\z", RegexOptions.IgnoreCase);
    internal const string EliteFile = "elitefile.net";
    private const string Europeup = "europeup.com";
    private const string Embedrise = "embedrise.com";
    private const string Earnvids = "earnvids.com";
    private const string Easybytez = "easybytez.org";
    private const string DriveSgpedia = "drive.sgpedia.com";
    internal const string Dropload = "dropload.io";
    private const string Dropnshare = "dropnshare.me";
    private static readonly string[] DroploadDomains = { Dropload, "dropload.tv", "dropload.pro", "dropload.co", "dr0pstream.com" };
    private static readonly Regex DroploadPath = new(@"\A/(?:(?:[dveg]/)?(?<id>[a-z0-9]{12})(?:/[^/]+)?/?|embed-(?<id>[a-z0-9]{12})\.html)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string DrFarfar = "dr-farfar.net";
    private static readonly string[] DoUploadsDomains = { DoUploads, "douploads.com", "douploads.me" };
    private static readonly string[] DownupDomains = { Downup, "downup.space", "dwp.la" };
    private static readonly Regex DosyaTcPage = new(@"\A/(?!index)[^/]+(?:/[^/]+)*\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex DosyaTcWindow = new(
        """\bwindow\.open\s*\(\s*["'](?<url>https://[^'"]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private const string DataVaults = "datavaults.co";
    internal const string DailyUploads = "dailyuploads.net";
    private static readonly string[] DailyUploadsDomains =
        { DailyUploads, "dailyuploads.cc", "dailyuploads.im", "dailyuploads.in", "dailyuploads.io", "dailyuploads.vip" };
    internal const string Cyberfile = "cyberfile.me";
    private const string CrockDown = "crockdown.com";
    private const string CloudHunger = "cloudhunger.com";
    internal const string ClickNUpload = "clicknupload.click";
    private static readonly Regex ClickNUploadAliases = new(
        @"\A(?:clicknupload\.(?:click|link|red|to|cc|co|org|com|me|club|online|download|vip|site|xyz|one|name|space|cfd)|" +
        @"clickndownload\.(?:org|space|click|link|site|online|cloud|cfd))\z", RegexOptions.CultureInvariant);
    private static readonly string[] BigwarpDomains = { Bigwarp, "bigwarp.io", "bigwarp.art", "bigwarp.cc" };
    private static readonly string[] AnonymousShareDomains =
        { "anonymfile.com", "filefa.st", "anonfiles.me", "anonfilesnew.com", "anonym.ninja", Anonzip, Apkadmin, Asfile, Asdocs,
            "asdfiles.com", Beatexs, BestFile, "zippyshare.day", Bezsms, Bigwarp, "bigwarp.io", "bigwarp.art", "bigwarp.cc",
            BippUpload, BowFile, Cnubis, Brainzaps, BrFiles, BrUpload, BtaFile, BytShare, CdnPlus, ClickNPlay, ClickNUpload, Cloubix,
            CloudShare, CloudGhost, "elephantafiles.com", CloudHunger, CosmoBox, CrockDown };
    private static readonly Regex AnonymousSharePath = new(
        @"\A/[a-z0-9_-]{6,64}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnonymFileSharePath = new(
        @"\A/[a-z0-9_-]{3,64}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NinjaSharePath = new(
        @"\A/download/[a-z0-9]{1,64}/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnonzipSharePath = new(
        @"\A/(?:file/)?[a-z0-9]{2,64}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string TurboVid = "turbovid.me";
    private const string Ubiqfile = "ubiqfile.com";
    private const string UpLoadIo = "up-load.io";
    private const string Up4fun = "up4fun.top";
    private const string Up4stream = "up4stream.com";
    private const string Upbolt = "upbolt.to";

    private const string Up4ever = "upload-4ever.com";
    private const string UploadTn = "upload.tn";
    private const string Upload42 = "upload42.com";
    private const string UploadAo = "uploadao.com";
    private const string UploadCloud = "uploadcloud.pro";
    private const string UploadFlix = "uploadflix.cc";
    private const string UploadHive = "uploadhive.com";
    private const string UploadHub = "uploadhub.dad";
    private const string UploadKing = "uploadking.net";
    private const string UploadMall = "uploadmall.com";
    private const string UploadsCloud = "uploadscloud.com";
    private const string UplodIr = "uplod.ir";
    private const string UploadRar = "uploadrar.com";
    private const string Uploady = "uploady.io";
    private const string Uptomega = "uptomega.net";
    private const string Upzur = "upzur.com";
    private const string Uqload = "uqload.vc";
    private const string Usersdrive = "usersdrive.com";

    private static string StagedShareCanonical(string host) => host switch
    {
        "ups2up.fun" => Up4stream,
        "up-4ever.org" or "up-4ever.com" or "up-4ever.net" or "up-4.net" => Up4ever,
        "uploadflix.com" or "dl.uploadflix.cc" or "dl.uploadflix.com" or "1uploadflix.net" => UploadFlix,
        "uploadhub.wf" or "uploadhub.ws" => UploadHub,
        "uploadrar.net" or "cloud.getpczone.com" => UploadRar,
        "uploadydl.com" or "uploady.to" => Uploady,
        "uptomega.me" or "uptomega.com" => Uptomega,
        "uqload.is" or "uqload.bz" or "uqload.cx" or "uqload.net" or "uqload.ws" or "uqload.to" or
            "uqload.io" or "uqload.co" or "uqload.com" or "uqload.cc" => Uqload,
        "salefiles.com" => Wupfile,
        _ => VShareCanonical(host)
    };

    private const string Wayshare = "wayshare.cc";
    private const string TenGb = "10gb.com";
    private const string OneVid = "1vid.xyz";
    private const string XVideosSharing = "xvideosharing.com";
    private const string Xubster = "xubster.com";
    private const string XFileSharing = "xfilesharing.com";
    private const string Xdisk = "xdisk.site";
    private const string WorldFiles = "world-files.com";
    private const string Wupfile = "wupfile.com";
    private const string Wipfiles = "wipfiles.net";
    private const string Wetafiles = "wetafiles.com";

    private static bool IsStagedShareFamily(string provider) => IsVShareProvider(provider) || TakefileProviders.Contains(provider) ||
        provider is TenGb or OneVid or Wayshare or Wetafiles or Wipfiles or Wupfile or WorldFiles or Xdisk or XFileSharing or Xubster or XVideosSharing ||
        provider is UpLoadIo or Up4fun or Up4stream or Upbolt or Up4ever or UploadTn or Upload42 or UploadAo or UploadCloud or UploadFlix or
            UploadHive or UploadHub or UploadKing or UploadMall or UploadRar or UploadsCloud or Uploady or UplodIr or
            Uptomega or Upzur or Uqload or Usersdrive;

    private static string ShareSiteRootHost(string site) => site == Up4ever ? "www." + site : site;
    private static bool UsesAnonymousShareForms(string site) =>
        UsesStagedShare(site) || site is Anafast or Apkadmin or Asfile or Beatexs or Bezsms or Bigwarp;

    private static bool BindsAnonymousShareAccount(string site) => IsVShareProvider(site) || TakefileProviders.Contains(site) ||
        site is Veeosync or Wayshare or Wetafiles or Wipfiles or WorldFiles or Wrzucaj or Wupfile or Yetifile or
            TenGb or OneCloudFile or OneFileSharing or OneVid or
            Xdisk or Xenupload or XFileSharing or Xubster or XVideosSharing or
            DepositFiles or DesiUpload or Devdrive or DlFile or Dosya or DosyaUpload or DoUploads or
            DownloadAni or Downloadwella or Downup or DrFarfar or DriveSgpedia or Dropload or Dupload or Dz4up or
            Earnvids or Easybytez or EliteFile or Embedrise or Europeup or ExLoad or Ezvn or
            Fappic or Fastbit or Fastfile or Fastream or Fastt or Fastupload or Fhscript or FileAl or FileAxa or Fileblade or
            Filedd or Filedot or Filefox or Filekeeper or Fileknot or Fileland or FileMe or FilePv or FileQ or Fileris or
            FileServe or FileSpace or FilePayout or FileStank or FilestoreMe or FileuploadPw or Filextras or Filezog or Filezz or Filoz or
            Firefiles or Fireget or Fireload or Flashbit or Flexy or Florenfile or Forafile or Freedl or AflamWatch or Fsvid or GfxFile or Goodstream or GulfUp or
            Harefile or HdVk or HdVid or Hexload or Hot4Share or Hotlink or HxFile or Iceyfile or Imgnova or Imgporn or
            Iosddl or IsraCloud or IwaraZip or Katfile or Kenfiles or Koramaup or Larhu or LoadedFiles or Loadstar or LuluStream or
            MediaCm or MediaFilesCc or Mega4Upload or MegaDb or Mexa or Miravd or MixShared or Modsbase or Moondl or Mp4Upload or
            MundofileCom or MundofileInfo or Mwdy or Myfiles or MyQloud or Nelion or NetnaijaFiles or NowPlay or NxtFileDrop or
            Obligao or OkPrime or OkStream or QtyFiles or RapidCloud or RapidFileShare or RapidshareIo or
            Rapidstone or RapidXCloud or RareFile or Rarlink or RepackCloud or Robofile or Safedock or Sakurafile or Savefiles or
            SbUpload or Seedgrabber or SendNow or Sharemods or Shareplace or SharingWtf or Silkfile or SqzFile or
            StreamA2z or StreamHb or StreamRuby or StreamWish or Subyshare or SuperVideo or SyncsOnline or TenStream or Terabytez or TheTube or
            TheFilesLocker or TheUserCloud or Transfaze or TransferIoPl or Truefile or Tstorage or TurboVid or Ubiqfile or Udrop or Ultimbox or
            UpLoadIo or Up4fun or Up4stream or Upbolt or Up4ever or UploadTn or Upload42 or UploadAo or UploadCloud or UploadFlix or
            UploadGood or UploadHive or UploadHub or UploadKing or UploadMall or UploadRar or UploadsCloud or Uploady or UplodIr or
            Uptomega or Upzur or Uqload or Usersdrive;

    private static Uri CanonicalAnonymousFormPage(Uri page, string site)
    {
        if (!page.Host.StartsWith("www.", StringComparison.Ordinal)) return page;
        string host = page.Host.Substring(4);
        if (site == Bigwarp && BigwarpDomains.Contains(host) || site == Asdocs && host == Asdfiles ||
            site is (Apkadmin or Asdocs or Asfile or Beatexs or Bezsms or BippUpload or Devdrive or DosyaUpload or DrFarfar) && host == site)
            return new UriBuilder(page) { Host = host }.Uri;
        return page;
    }
    private static readonly Regex XFileSharePath = new(
        @"\A/[a-z0-9]{12}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AsdocsSharePath = new(
        @"\A/[a-z0-9]{2,64}(?:/[^/]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AsdocsSignOut = new(
        """\bhref\s*=\s*["'][^"']*/(?:account/logout|logout\.html)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex AxfcFilePath = new(
        @"\A/(?:u|uploader/[^/]+/so)/[0-9]+[^/]*/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AxfcChecksumField = new(
        """["'](?<algorithm>SHA-256|SHA-1|MD5) HASH["']\s*,\s*["'](?<hash>[a-f0-9]{32,64})["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex AxfcFileHeading = new(
        @"<h2\b[^>]*>\s*Download\s+[0-9]+\.[^(<]*\((?<name>[^<]+)\)\s*</h2>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BestFilePath = new(
        @"\A/(?:[a-z]{2}/)?[a-z0-9]+/file/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BestFileCountdown = new(
        @">\s*Please\s+Wait\s+(?:<span\b[^>]*>\s*)?[1-9][0-9]*(?:\s*</span>)?\s+Seconds?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string AnonymousShareProvider(Uri source)
    {
        if (source is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } || !IsWeb(source)) return null;
        string site = source.Host.StartsWith("www.", StringComparison.Ordinal) ? source.Host.Substring(4) : source.Host;
        if (site == Anafast && AnafastPostPath.IsMatch(source.AbsolutePath)) return Anafast;
        if (IsHost(source, Axfc) && AxfcFilePath.IsMatch(source.AbsolutePath)) return Axfc;
        if (SendNowDomains.Contains(site)) return XFileSharePath.IsMatch(source.AbsolutePath) ? SendNow : null;
        if (site == Seedgrabber) return XFileSharePath.IsMatch(source.AbsolutePath) ? Seedgrabber : null;
        if (site is Silkfile or "silkfiles.com") return XFileSharePath.IsMatch(source.AbsolutePath) ? Silkfile : null;
        if (site is StreamA2z or "streama2z.xyz" or "streama2z.pro")
            return XFileSharePath.IsMatch(source.AbsolutePath) || NShareEmbed.IsMatch(source.AbsolutePath) ? StreamA2z : null;
        if (site is Transfaze or Tstorage) return XFileSharePath.IsMatch(source.AbsolutePath) ? site : null;
        string stagedProvider = StagedShareCanonical(site);
        if (IsStagedShareFamily(stagedProvider))
            return XFileSharePath.IsMatch(source.AbsolutePath) || NShareEmbed.IsMatch(source.AbsolutePath) ||
                IsVShareVariant(stagedProvider, source) ? stagedProvider : null;
        if (site is TurboVid or Ubiqfile) return XFileSharePath.IsMatch(source.AbsolutePath) || NShareEmbed.IsMatch(source.AbsolutePath) ? site : null;
        if (site is TheFilesLocker or TheUserCloud) return XFileSharePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site == Terabytez) return XFileSharePath.IsMatch(source.AbsolutePath) ? Terabytez : null;
        if (site is TenStream or "wavehd.com" or "bigwings.io")
            return XFileSharePath.IsMatch(source.AbsolutePath) || NShareEmbed.IsMatch(source.AbsolutePath) ? TenStream : null;
        if (site is TheTube or "they.tube")
            return XFileSharePath.IsMatch(source.AbsolutePath) || NShareEmbed.IsMatch(source.AbsolutePath) ? TheTube : null;
        if (site is StreamRuby or Subyshare) return XFileSharePath.IsMatch(source.AbsolutePath) || NShareEmbed.IsMatch(source.AbsolutePath) ? site : null;
        if (IsWishVideo(source)) return StreamWish;
        if (IsSuperVideo(source)) return SuperVideo;
        if (site == StreamHb) return XFileSharePath.IsMatch(source.AbsolutePath) || NShareEmbed.IsMatch(source.AbsolutePath) ? StreamHb : null;
        if (site == Sharemods) return XFileSharePath.IsMatch(source.AbsolutePath) ? Sharemods : null;
        if (IsOldShareplace(source)) return Shareplace;
        if (site is DaoFile or "dsht.link") return XFileSharePath.IsMatch(source.AbsolutePath) ? DaoFile : null;
        if (site is NowPlay or NxtFileDrop or Obligao or OkPrime or OkStream)
            return XFileSharePath.IsMatch(source.AbsolutePath) || NShareEmbed.IsMatch(source.AbsolutePath) ? site : null;
        if (site is DashFile or DataNodes or DataVaults or Deltabit or Depic or DesiUpload or DlFile or Dosya or DownloadAni or Downloadwella)
            return XFileSharePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site is Dupload or "dupload.org" or "dupload.com") return XFileSharePath.IsMatch(source.AbsolutePath) ? Dupload : null;
        if (Dz4upDomains.Contains(site)) return DevdrivePath.IsMatch(source.AbsolutePath) ? Dz4up : null;
        if (site is EliteFile or "elfile.net") return XFileSharePath.IsMatch(source.AbsolutePath) ? EliteFile : null;
        if (site is Embedrise or Fastream) return DroploadPath.IsMatch(source.AbsolutePath) ? site : null;
        if (site == ExLoad && source.AbsolutePath == "/dl")
            return System.Web.HttpUtility.ParseQueryString(source.Query)["op"] == "download1" &&
                ExLoadId.IsMatch(System.Web.HttpUtility.ParseQueryString(source.Query)["id"] ?? "") ? site : null;
        if (IsHost(source, Fappic) && FappicThumbnail.IsMatch(source.AbsolutePath)) return Fappic;
        if (site is Easybytez or Europeup or ExLoad or Ezvn or Fappic or Fastbit or Fastfile or Fastt or Prefiles or PubgFile or QtyFiles or RapidCloud or RapidFileShare or RapidXCloud or RareFile or Rarlink or RepackCloud or Robofile or Safedock or Sakurafile or Savefiles) return XFileSharePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site == Earnvids) return DroploadPath.IsMatch(source.AbsolutePath) ? site : null;
        if (site == DriveSgpedia) return XFileSharePath.IsMatch(source.AbsolutePath) ? site : null;
        if (DroploadDomains.Contains(site)) return DroploadPath.IsMatch(source.AbsolutePath) ? Dropload : null;
        if (site == Dropnshare && source.AbsolutePath == "/")
            return Regex.IsMatch(System.Web.HttpUtility.ParseQueryString(source.Query)["d"] ?? "", @"\A[A-Za-z0-9]{10,128}\z") ? site : null;
        if (DoUploadsDomains.Contains(site)) return XFileSharePath.IsMatch(source.AbsolutePath) ? DoUploads : null;
        if (DownupDomains.Contains(site)) return XFileSharePath.IsMatch(source.AbsolutePath) ? Downup : null;
        if (DepositDomains.Contains(site)) return DepositFilePath.IsMatch(source.AbsolutePath) ? DepositFiles : null;
        if (site is FileAl or "1f.al") return XFileSharePath.IsMatch(source.AbsolutePath) ? FileAl : null;
        if (FiledotDomains.Contains(site)) return XFileSharePath.IsMatch(source.AbsolutePath) ? Filedot : null;
        if (site == "lafile.com") return XFileSharePath.IsMatch(source.AbsolutePath) ? Florenfile : null;
        if (site is Flexy or Fsvid) return DroploadPath.IsMatch(source.AbsolutePath) ? site : null;
        if (FreedlDomains.Contains(site)) return XFileSharePath.IsMatch(source.AbsolutePath) ? Freedl : null;
        if (site is Firefiles or Fireget or Flashbit or Florenfile or Forafile) return XFileSharePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site == "spaceforfiles.com") return XFileSharePath.IsMatch(source.AbsolutePath) ? FileSpace : null;
        if (site == "filespayouts.com") return XFileSharePath.IsMatch(source.AbsolutePath) ? FilePayout : null;
        if (site is FileAxa or Fileblade or Filedd or Filefox or Filekeeper or Fileland or FileMe or FilePv or FileQ or Fileris or FileServe or FileSpace or FilePayout or FilestoreMe or FileuploadPw or Filextras or Filezz or Filoz)
            return XFileSharePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site is Harefile or Hot4Share) return XFileSharePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site is HdVk or HxFile) return GoodstreamPage.IsMatch(source.AbsolutePath) ? site : null;
        if (HexloadDomains.Contains(site)) return XFileSharePath.IsMatch(source.AbsolutePath) ? Hexload : null;
        if (site is Hotlink or "redirect.codes") return GoodstreamPage.IsMatch(source.AbsolutePath) ? Hotlink : null;
        string iProvider = IShareCanonical(site);
        if (IsIShareProvider(iProvider)) return IShareFilePath(source, iProvider) ? iProvider : null;
        if (HdVidDomains.Contains(site)) return GoodstreamPage.IsMatch(source.AbsolutePath) ? HdVid : null;
        if (site == GulfUp) return XFileSharePath.IsMatch(source.AbsolutePath) ? GulfUp : null;
        if (site is Goodstream or "goodstream.uno") return GoodstreamPage.IsMatch(source.AbsolutePath) ? Goodstream : null;
        if (site is GfxFile or Devdrive or DosyaUpload or DrFarfar or Fastupload or Fhscript or Fileknot or FileStank or Filezog or Fireload or AflamWatch) return DevdrivePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site == DosyaTc) return DosyaTcPage.IsMatch(source.AbsolutePath) ? site : null;
        if (site == Doodrive) return Regex.IsMatch(source.AbsolutePath, @"\A/f/[a-z0-9]{1,80}/?\z", RegexOptions.IgnoreCase) ? site : null;
        if (site == Dasan)
            return AsdocsSharePath.IsMatch(source.AbsolutePath) &&
                source.Segments[1].Trim('/').ToLowerInvariant() is not ("folder" or "account" or "register" or "login" or "upgrade" or "faq" or "upload")
                ? Dasan : null;
        if (DailyUploadsDomains.Contains(site)) return XFileSharePath.IsMatch(source.AbsolutePath) ? DailyUploads : null;
        if (ClickNUploadAliases.IsMatch(site)) return XFileSharePath.IsMatch(source.AbsolutePath) ? ClickNUpload : null;
        if (site is CloudGhost or "elephantafiles.com") return XFileSharePath.IsMatch(source.AbsolutePath) ? CloudGhost : null;
        if (site is CosmoBox or CrockDown)
            return XFileSharePath.IsMatch(source.AbsolutePath) || site == CosmoBox && ContainerShare.IsMatch(source.AbsolutePath) ? site : null;
        if (site is Cyberfile or "cyberfile.su")
            return AsdocsSharePath.IsMatch(source.AbsolutePath) &&
                source.Segments[1].Trim('/').ToLowerInvariant() is not ("folder" or "account" or "register" or "login" or "upgrade" or "faq" or "upload")
                ? Cyberfile : null;
        if (!AnonymousShareDomains.Contains(site)) return null;
        if (site is Apkadmin or Asfile or Beatexs or Bezsms or Brainzaps or BrUpload or BtaFile or CdnPlus or ClickNPlay or Cloubix or
            CloudShare or CloudHunger)
            return XFileSharePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site == BytShare)
            return Regex.IsMatch(source.PathAndQuery, @"\A/(?:\??[a-fA-F0-9]{4,}|v/[A-Za-z0-9]+|db/[0-9]+/files/[^/?]+)/?\z") ? site : null;
        if (BigwarpDomains.Contains(site)) return XFileSharePath.IsMatch(source.AbsolutePath) ? Bigwarp : null;
        if (site == BrFiles) return Regex.IsMatch(source.AbsolutePath, @"\A/f/[a-zA-Z0-9]+(?:/[^/]+)?/?\z") ? site : null;
        if (site is BippUpload or BowFile or Cnubis)
            return AsdocsSharePath.IsMatch(source.AbsolutePath) &&
                source.Segments[1].Trim('/').ToLowerInvariant() is not ("folder" or "account" or "register" or "login" or "upgrade" or "faq" or "upload")
                ? site : null;
        if (site is BestFile or "zippyshare.day") return BestFilePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site is Asdocs or "asdfiles.com") return AsdocsSharePath.IsMatch(source.AbsolutePath) &&
            source.Segments[1].Trim('/').ToLowerInvariant() is not ("folder" or "shared" or "account" or "upgrade" or "faq" or "register" or "login")
            ? Asdocs : null;
        if (site == "anonym.ninja") return NinjaSharePath.IsMatch(source.AbsolutePath) ? site : null;
        if (site == "anonymfile.com")
            return AnonymFileSharePath.IsMatch(source.AbsolutePath) &&
                source.Segments[1].Trim('/').ToLowerInvariant() is not
                    ("api" or "faq" or "about" or "terms" or "copyright" or "privacy" or "feedback" or "abuse" or "upload" or "contact" or "register" or "support")
                ? site : null;
        if (site == Anonzip)
            return AnonzipSharePath.IsMatch(source.AbsolutePath) &&
                source.AbsolutePath.Trim('/') is not ("about" or "login" or "register" or "premium" or "upload" or "terms" or "privacy" or "contact")
                ? site : null;
        return AnonymousSharePath.IsMatch(source.AbsolutePath) &&
            source.AbsolutePath.Trim('/') is not ("privacy" or "contact" or "upload" or "register" or "support") ? site : null;
    }

    private static bool IsAnonzipAccount(SavedAccount account) => account is { Enabled: true, Provider: Anonzip } &&
        !string.IsNullOrWhiteSpace(account.Name) && !string.IsNullOrWhiteSpace(account.ProtectedSecret);
    private static readonly Uri AnonzipOrigin = new("https://anonzip.com/");
    private static readonly Regex AnonzipPublicOnly = new(
        @"Share\s+a\s+file\.\s*No\s+account\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsShareSiteAccount(SavedAccount account) =>
        account is { Enabled: true } && (IsIShareProvider(account.Provider) ||
            IsShareSiteLoginProvider(account.Provider) && !string.IsNullOrWhiteSpace(account.Name) &&
            !string.IsNullOrWhiteSpace(account.ProtectedSecret));

    private static bool IsShareSiteLoginProvider(string provider) =>
        IsStagedShareFamily(provider) || provider is Abstream or NowPlay or NxtFileDrop or Obligao or OkPrime or OkStream or Apkadmin or Asfile or Asdocs or Beatexs or Bezsms or Bigwarp or BippUpload or BowFile or Cnubis or
            Brainzaps or BrFiles or BrUpload or BtaFile or BytShare or CdnPlus or ClickNPlay or ClickNUpload or Cloubix or
            CloudShare or CloudGhost or CloudHunger or CosmoBox or CrockDown or Cyberfile or DailyUploads or DaoFile or Dasan or DashFile or DataNodes or DataVaults or Deltabit or Depic or
            DepositFiles or DesiUpload or GfxFile or Devdrive or DlFile or Dosya or DosyaUpload or DoUploads or DownloadAni or Downloadwella or Downup or DrFarfar or DriveSgpedia or Dropload or Dupload or Dz4up or Easybytez or Earnvids or EliteFile or Embedrise or Europeup or ExLoad or Ezvn or Fappic or Fastbit or Fastfile or Fastt or Fastream or Fastupload or Fhscript or Katfile or Kenfiles or FileAl or FileAxa or Fileblade or Filedd or Filedot or Filefox or Filekeeper or Fileland or Fileknot or FileQ or Fileris or FileServe or FileSpace or FilePayout or FileStank or Filezog or FilestoreMe or FileuploadPw or Filextras or Filezz or Filoz or Firefiles or Fireget or Flashbit or Flexy or Florenfile or Forafile or Freedl or AflamWatch or Fsvid or Goodstream or GulfUp or Harefile or HdVid or HdVk or Hexload or Hot4Share or Hotlink or HxFile or Prefiles or PubgFile or QtyFiles or RapidCloud or RapidFileShare or RapidXCloud or RareFile or Rarlink or RepackCloud or Robofile or Safedock or Sakurafile or Savefiles or SendNow or Seedgrabber or Sharemods or Silkfile or Transfaze or Tstorage or TurboVid or Ubiqfile or TheFilesLocker or TheUserCloud or TenStream or TheTube or Terabytez or SuperVideo or StreamRuby or StreamWish or Subyshare or StreamA2z or StreamHb;

    internal static bool IsBigwarpShare(Uri source) => AnonymousShareProvider(source) == Bigwarp;
    internal static bool IsBippUploadShare(Uri source) => AnonymousShareProvider(source) == BippUpload;
    internal static bool IsClickNUploadShare(Uri source) => AnonymousShareProvider(source) == ClickNUpload;
    internal static bool IsDaoFileShare(Uri source) => AnonymousShareProvider(source) == DaoFile;
    internal static bool IsDailyUploadsShare(Uri source) => AnonymousShareProvider(source) == DailyUploads;
    internal static bool IsLegacyShareAccountHost(string provider, string host) =>
        provider == DoUploads && DoUploadsDomains.Contains(host, StringComparer.OrdinalIgnoreCase) ||
        provider == Downup && DownupDomains.Contains(host, StringComparer.OrdinalIgnoreCase) ||
        provider == Dropload && DroploadDomains.Contains(host, StringComparer.OrdinalIgnoreCase) ||
        provider == Dz4up && Dz4upDomains.Contains(host, StringComparer.OrdinalIgnoreCase) ||
        provider == Dupload && host is ("dupload.org" or "dupload.com") ||
        provider == EliteFile && host == "elfile.net" ||
        provider == Filedot && FiledotDomains.Contains(host, StringComparer.OrdinalIgnoreCase) ||
        provider == FilePayout && host == "filespayouts.com" ||
        provider == Florenfile && host == "lafile.com" ||
        provider == Freedl && FreedlDomains.Contains(host, StringComparer.OrdinalIgnoreCase);
    internal static bool IsCyberfileShare(Uri source) => AnonymousShareProvider(source) == Cyberfile;
    internal static bool IsCloudGhostShare(Uri source) => AnonymousShareProvider(source) == CloudGhost;
    internal static bool IsDoUploadsShare(Uri source) => AnonymousShareProvider(source) == DoUploads;
    internal static bool IsEliteFileShare(Uri source) => AnonymousShareProvider(source) == EliteFile;
    internal static bool IsDuploadShare(Uri source) => AnonymousShareProvider(source) == Dupload;
    internal static bool IsDz4upShare(Uri source) => AnonymousShareProvider(source) == Dz4up;
    internal static bool IsDroploadShare(Uri source) => AnonymousShareProvider(source) == Dropload;
    internal static bool IsDownupShare(Uri source) => AnonymousShareProvider(source) == Downup;

    private static bool IsAnonymousDelivery(Uri address, string site) =>
        address is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsHost(address, site) || IsStagedShareFamily(site) && StagedShareCanonical(address.Host.StartsWith("www.", StringComparison.Ordinal) ? address.Host.Substring(4) : address.Host) == site || site is ("anonymfile.com" or "anonfiles.me" or "filefa.st") && IsHost(address, "filefa.st") ||
            site == Asdocs && IsHost(address, "asdfiles.com") || site == Bigwarp && BigwarpDomains.Any(host => IsHost(address, host)) ||
            site == DailyUploads && DailyUploadsDomains.Any(domain => IsHost(address, domain)) ||
            site == DaoFile && IsHost(address, "dsht.link") || site == Goodstream && IsHost(address, "goodstream.uno") ||
            IsIShareProvider(site) && IShareCanonical(address.Host.StartsWith("www.", StringComparison.Ordinal) ? address.Host.Substring(4) : address.Host) == site ||
            site == HdVid && HdVidDomains.Any(domain => IsHost(address, domain)) ||
            site == Hexload && HexloadDomains.Any(domain => IsHost(address, domain)) || site == Hotlink && IsHost(address, "redirect.codes") ||
            site == DepositFiles && DepositDomains.Any(domain => IsHost(address, domain)) ||
            site == DoUploads && DoUploadsDomains.Any(domain => IsHost(address, domain)) ||
            site == EliteFile && IsHost(address, "elfile.net") ||
            site == Dz4up && Dz4upDomains.Any(domain => IsHost(address, domain)) ||
            site == Filedot && FiledotDomains.Any(domain => IsHost(address, domain)) ||
            site == Freedl && FreedlDomains.Any(domain => IsHost(address, domain)) ||
            site == Florenfile && IsHost(address, "lafile.com") ||
            site == FileSpace && IsHost(address, "spaceforfiles.com") ||
            site == FilePayout && IsHost(address, "filespayouts.com") ||
            site == FileAl && IsHost(address, "1f.al") ||
            site == Dropload && DroploadDomains.Any(domain => IsHost(address, domain)) ||
            site == Dupload && (IsHost(address, "dupload.org") || IsHost(address, "dupload.com")) ||
            site == Downup && DownupDomains.Any(domain => IsHost(address, domain)) ||
            site == Cyberfile && IsHost(address, "cyberfile.su") ||
            site == NovaFile && IsHost(address, "novafile.com") ||
            site == CloudGhost && IsHost(address, "elephantafiles.com") ||
            site == ClickNUpload && ClickNUploadAliases.IsMatch(address.Host.StartsWith("www.", StringComparison.Ordinal) ?
                address.Host.Substring(4) : address.Host));

    private async Task<CookieContainer> OpenAnonzipSession(SavedAccount account, CancellationToken token, bool allowPublic = false)
    {
        if (!IsAnonzipAccount(account)) throw new IOException("Select an enabled Anonzip account.");
        var origin = AnonzipOrigin;
        var jar = new CookieContainer();
        string credential = account.Secret();
        string cookie = credential.TrimStart().StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)
            ? ReadAbbyWintersCookieHeader(credential) : null;
        if (cookie != null)
        {
            if (!IsAbbyWintersCookie(cookie)) throw new InvalidDataException("Enter a valid Anonzip browser Cookie header.");
            ImportTakefileSession(jar, origin, cookie, Anonzip);
        }
        var profileAddress = new Uri(origin, "account_home.html");
        var initial = cookie == null ? new Uri(origin, "login.html") : profileAddress;
        var (page, html) = await ReadScopedMemberPage(origin, initial, jar, token, siteName: "Anonzip", allowMissing: true);
        if (html == null)
        {
            (_, html) = await ReadScopedMemberPage(origin, origin, new CookieContainer(), token, siteName: "Anonzip");
            if (!AnonzipPublicOnly.IsMatch(html)) throw new InvalidDataException("Anonzip did not publish the historical sign-in page.");
        }
        if (AnonfilePublishedLogout.IsMatch(html)) return jar;
        if (AnonzipPublicOnly.IsMatch(html))
        {
            if (allowPublic) return null;
            throw new InvalidDataException("Anonzip now offers account-free sharing. The historical account is still saved.");
        }
        if (cookie != null || ShareChallenge.IsMatch(html))
            throw new InvalidDataException("Complete sign-in on the Anonzip website and update the saved browser Cookie header.");
        var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, credential, allowLoginHtml: true);
        if (action == null) throw new IOException("Anonzip did not publish a supported sign-in form.");
        var (_, profile) = await ReadScopedMemberPage(origin, action, jar, token, fields, "Anonzip");
        if (!AnonfilePublishedLogout.IsMatch(profile))
        {
            var accountPage = await ReadScopedMemberPage(origin, profileAddress, jar, token, siteName: "Anonzip");
            if (!AnonfilePublishedLogout.IsMatch(accountPage.Html)) throw new IOException("Anonzip did not accept the saved credentials.");
        }
        return jar;
    }

    private async Task CheckAnonzipAccount(SavedAccount account, CancellationToken token)
    {
        await OpenAnonzipSession(account, token);
        account.EngineStatus = "Signed in";
    }

    private async Task<CookieContainer> OpenShareSiteSession(SavedAccount account, CancellationToken token)
    {
        if (!IsShareSiteAccount(account)) throw new IOException("Select an enabled account for this sharing service.");
        string site = account.Provider;
        if (IsTakefileAccount(account)) return await OpenTakefileSession(account, token);
        if (site == DepositFiles) return await OpenDepositSession(account, token);
        var origin = new Uri("https://" + ShareSiteRootHost(site) + "/");
        var jar = new CookieContainer();
        bool staged = site == Abstream || UsesStagedShare(site);
        var profileAddress = new Uri(origin, IsStagedShareFamily(site) ? "?op=my_account" : site switch
        {
            Asdocs => "account",
            Prefiles => "my-account",
            OneCloudFile or OneFileSharing or Yetifile or Iceyfile or Imgporn or Iosddl or IwaraZip or Koramaup or LoadedFiles or MediaFilesCc or NetnaijaFiles or RapidshareIo or Rapidstone or SbUpload or Shareplace or SharingWtf or SqzFile or SyncsOnline or TransferIoPl or Truefile or Udrop or Ultimbox or UploadGood or Veeosync or Wrzucaj or Xenupload => "account_home.html",
            BippUpload or BowFile or Cnubis or BrFiles or Cyberfile or Dasan or GfxFile or Devdrive or DosyaUpload or DrFarfar or Dz4up or Fastupload or Fhscript or Fileknot or FileStank or Filezog or AflamWatch => "account_home.html",
            BytShare => "",
            _ => "?op=my_account"
        });
        bool yetiShare = IsIYetiShare(site) || site is GfxFile or Devdrive or DosyaUpload or DrFarfar or Fastupload or Fhscript or Dz4up or Fileknot or FileStank or Filezog or AflamWatch;
        var signOut = site == Vidzy ? VidzySignOut : site == Asdocs || yetiShare ? AsdocsSignOut : AnonfilePublishedLogout;
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException($"Enter the {site} password or session cookies.");
        bool explicitAbstreamCookie = site == Abstream && secret.TrimStart().StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase);
        if (explicitAbstreamCookie)
        {
            secret = ReadAbbyWintersCookieHeader(secret);
            if (!IsAbbyWintersCookie(secret)) throw new IOException("Enter a valid Abstream browser cookie.");
        }
        if (site == Asdocs && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal) && IsAbbyWintersCookie(secret))
        {
            foreach (string item in secret.Split(';'))
            {
                string pair = item.TrimStart();
                int equals = pair.IndexOf('=');
                jar.Add(origin, new Cookie(pair.Substring(0, equals), pair.Substring(equals + 1), "/"));
            }
        }
        else if (explicitAbstreamCookie || (yetiShare || site == BippUpload) && IsAbbyWintersCookie(secret) || IsTakefileCookieHeader(secret) ||
            secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            ImportTakefileSession(jar, origin, secret, yetiShare || site == Abstream || IsStagedShareFamily(site) ||
                site is Apkadmin or Asdocs or Asfile or Beatexs or Bezsms or Bigwarp or BippUpload ? site : null);
        }
        else
        {
            var loginAddress = new Uri(origin, site == Vidzy ? "auth/login" : site == Abstream || IsStagedShareFamily(site) ? "?op=login" : site switch
            {
                Asdocs => "account/login",
                Asfile or Beatexs or Bezsms or Bigwarp or Brainzaps or BrUpload or BtaFile or CdnPlus or ClickNPlay or ClickNUpload or
                    Cloubix or CloudShare or CloudGhost or CloudHunger or DailyUploads or DaoFile or DashFile or DataNodes or DataVaults or Deltabit or Depic or DesiUpload or DlFile or Dosya or DoUploads or
                    DownloadAni or Downloadwella or Downup or DriveSgpedia or Dropload or Dupload or Easybytez or Earnvids or EliteFile or Embedrise or Europeup or ExLoad or Ezvn or Fappic or Fastbit or Fastfile or Fastt or Fastream or FileAl or FileAxa or Fileblade or Filedd or Filedot or Filefox or Filekeeper or Fileland or FileQ or Fileris or FileServe or FileSpace or FilePayout or FilestoreMe or FileuploadPw or Filextras or Filezz or Filoz or Firefiles or Fireget or Flashbit or Flexy or Florenfile or Forafile or Freedl or Fsvid or Goodstream or GulfUp or Harefile or HdVid or HdVk or Hexload or Hot4Share or Hotlink or HxFile or Imgnova or IsraCloud => "?op=login",
                Katfile or Kenfiles or Loadstar or LuluStream or MediaCm or Mega4Upload or MegaDb or Mexa or Miravd or Modsbase or Moondl or Mp4Upload or MundofileCom or MundofileInfo or Mwdy or Myfiles or MyQloud or Nelion => "?op=login",
                MixShared => "sign-in.html",
                SendNow or Seedgrabber or Sharemods or Silkfile or Transfaze or Tstorage or TurboVid or Ubiqfile or TheFilesLocker or TheUserCloud or TenStream or TheTube or Terabytez or SuperVideo or StreamRuby or StreamWish or Subyshare or StreamA2z or StreamHb => "?op=login",
                Prefiles or PubgFile or QtyFiles or RapidCloud or RapidFileShare or RapidXCloud or RareFile or Rarlink or RepackCloud or Robofile or Safedock or Sakurafile or Savefiles => "?op=login",
                NowPlay or NxtFileDrop or Obligao or OkPrime or OkStream => "?op=login",
                BytShare => "",
                _ => "login.html"
            });
            var (page, html) = await ReadScopedMemberPage(origin, loginAddress, jar, token, siteName: site);
            if (!staged && signOut.IsMatch(html))
            {
                if (site != BippUpload) return jar;
            }
            else
            {
                if ((site == Abstream && ShareChallenge.IsMatch(html)) ||
                    Regex.IsMatch(html, @"\bdata-sitekey\s*=", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                    throw new IOException($"Sign in to {site} in your browser and enter the resulting session cookies.");
                var (action, fields) = TakefileLoginForm(origin, page, html, account.Name, secret, allowLoginHtml: true,
                    exactLoginPath: site == Vidzy ? "/auth/login" : null);
                if (action == null) throw new IOException($"{site} did not publish a supported sign-in form.");
                var (_, login) = await ReadScopedMemberPage(origin, action, jar, token, fields, site);
                if (!staged && site != BippUpload && signOut.IsMatch(login)) return jar;
            }
        }
        var (_, profile) = await ReadScopedMemberPage(origin, profileAddress, jar, token, siteName: site);
        if (!signOut.IsMatch(profile) && !(staged && TakefileAccountLinks.IsMatch(profile)) &&
            !(site == BippUpload && AsdocsSignOut.IsMatch(profile)) &&
            !(site == Prefiles && jar.GetCookies(origin)["login"]?.Value is { Length: > 0 } &&
                jar.GetCookies(origin)["xfss"]?.Value is { Length: > 0 })) throw new IOException($"{site} did not accept the saved account.");
        if (staged || site == BippUpload) account.EngineStatus = ShareAccountStatus(profile);
        return jar;
    }

    private async Task CheckShareSiteAccount(SavedAccount account, CancellationToken token)
    {
        await OpenShareSiteSession(account, token);
        if (account.Provider is not (Abstream or DepositFiles or BippUpload) && !UsesStagedShare(account.Provider)) account.EngineStatus = "Signed in";
    }

    private Task<HttpResponseMessage> OpenAnonymousShareResponse(Uri address, string site, CookieContainer session,
        HttpMethod method, Action<HttpRequestMessage, Uri> range, CancellationToken token) =>
        GetFollowing(address, token, (request, target) =>
        {
            if (!IsAnonymousDelivery(target, site)) throw new InvalidDataException("The file redirected outside its sharing service.");
            if (session != null && (target.Host == ShareSiteRootHost(site) || site == Axfc && target.Host == address.Host ||
                site == Asdocs && IsHost(target, Asdfiles) ||
                site == Bigwarp && target.Host == address.Host && BigwarpDomains.Contains(target.Host)))
            {
                string cookie = session.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, target);
        }, method);

    private static bool HasAnonymousAttachment(HttpResponseMessage response) => response.IsSuccessStatusCode &&
        string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase);

    private static Uri AxfcStart(Uri page)
    {
        int parameter = page.AbsolutePath.IndexOf("&key=", StringComparison.OrdinalIgnoreCase);
        string path = parameter < 0 ? page.AbsolutePath : page.AbsolutePath.Substring(0, parameter);
        return new UriBuilder(page) { Path = path, Query = "", Fragment = "" }.Uri;
    }

    private static string AxfcLinkPassword(Uri page)
    {
        string secret = System.Web.HttpUtility.ParseQueryString(page.Query)["key"];
        int parameter = page.AbsolutePath.IndexOf("&key=", StringComparison.OrdinalIgnoreCase);
        return secret ?? (parameter < 0 ? null : System.Web.HttpUtility.ParseQueryString(page.AbsolutePath.Substring(parameter + 1))["key"]);
    }

    private async Task<(Uri Page, string Html, Uri Action, Dictionary<string, string> Fields, bool Password, string Name)>
        ReadAxfcForm(Uri source, CookieContainer session, CancellationToken token)
    {
        var start = AxfcStart(source);
        var (page, html) = await ReadScopedMemberPage(start, start, session, token, siteName: Axfc);
        bool password = false;
        var (action, fields) = ReadRegionalForm(start, page, html, (address, markup) =>
        {
            if (!address.AbsolutePath.EndsWith("/dl2.pl", StringComparison.OrdinalIgnoreCase)) return false;
            var names = TakefileInputs.Matches(markup).Cast<Match>()
                .Select(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name")).ToArray();
            password = names.Contains("keyword", StringComparer.OrdinalIgnoreCase);
            return !names.Contains("cpt", StringComparer.OrdinalIgnoreCase);
        });
        string name = WebUtility.HtmlDecode(AxfcFileHeading.Match(html).Groups["name"].Value).Trim();
        return (page, html, action, fields, password, name.Length == 0 ? "" : FileNames.Safe(name));
    }

    private async Task<(Uri Address, string Password)> FollowAxfcForm(Uri source, DownloadFile file, CookieContainer session,
        CancellationToken token)
    {
        var (page, html, action, fields, password, _) = await ReadAxfcForm(source, session, token);
        if (action == null || html.IndexOf("/u/captcha.pl", StringComparison.OrdinalIgnoreCase) >= 0) return default;
        string secret = null;
        if (password)
        {
            secret = SavedAccount.ReadProtectedValue(file.ProtectedAxfcPassword) ?? AxfcLinkPassword(source) ??
                Get(ReadQueuedProperties(file), "pass");
            if (string.IsNullOrEmpty(secret) && RequestPastePassword != null)
                secret = await RequestPastePassword(file.Name, token);
            if (string.IsNullOrEmpty(secret)) return default;
            fields["keyword"] = secret;
        }
        var start = AxfcStart(source);
        var referrer = page;
        (page, html) = await ReadScopedMemberPage(start, action, session, token, fields, Axfc,
            request => request.Headers.Referrer = referrer);
        for (int step = 0; step < 2; step++)
        {
            Uri continuation = null;
            foreach (Match item in AlphaEpisodeAnchors.Matches(html))
            {
                string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")).Trim();
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(item.Groups["attributes"].Value, "href"));
                if (href.Length == 0 || !Uri.TryCreate(page, href, out var address) ||
                    !IsTakefileOrigin(start, address) || address == page) continue;
                if (label.StartsWith("To start download", StringComparison.OrdinalIgnoreCase)) return (address, secret);
                if (label.TrimStart('＜', '<', ' ').StartsWith("Download", StringComparison.OrdinalIgnoreCase) &&
                    (label.StartsWith("＜", StringComparison.Ordinal) || label.StartsWith("<", StringComparison.Ordinal)))
                    continuation = address;
            }
            if (step == 1 || continuation == null) break;
            referrer = page;
            (page, html) = await ReadScopedMemberPage(start, continuation, session, token, siteName: Axfc,
                headers: request => request.Headers.Referrer = referrer);
        }
        return default;
    }

    private async Task<(Uri Url, string Name, long? Size)> ReadAnonymousShare(Uri source, string site,
        CookieContainer session, CancellationToken token, Action<string> readChecksum = null)
    {
        HttpResponseMessage initial;
        try
        {
            initial = await OpenAnonymousShareResponse(source, site, session, HttpMethod.Get, null, token);
        }
        catch (Exception error) when (site == Asdocs && IsHost(source, Asdfiles) && !token.IsCancellationRequested &&
            error is HttpRequestException or InvalidDataException)
        {
            return default;
        }
        using var response = initial;
        if (HasAnonymousAttachment(response) || (site is Depic or Fappic) && IsDepicImage(response)) return AnonymousAttachment(response);
        string mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || mediaType != "text/html" && !(site == Hexload && mediaType == "application/json")) return default;
        string html = await ReadText(response.Content, token);
        var page = response.RequestMessage.RequestUri;
        if (site == Axfc && readChecksum != null && AnonymousShareProvider(page) == Axfc)
        {
            string checksum = AxfcChecksumField.Matches(html).Cast<Match>()
                .Where(match => match.Groups["hash"].Length == (match.Groups["algorithm"].Value.ToUpperInvariant() switch
                {
                    "SHA-256" => 64, "SHA-1" => 40, _ => 32
                }))
                .Select(match => match.Groups["hash"].Value.ToLowerInvariant()).Distinct().ToArray()
                .GroupBy(value => value.Length).OrderByDescending(group => group.Key)
                .Select(group => group.Count() == 1 ? group.Single() : null).FirstOrDefault();
            readChecksum(checksum);
        }
        if (site is (Anafast or Asdocs or Asfile or Axfc or Beatexs or BestFile or Bezsms or Bigwarp or BippUpload) && ShareChallenge.IsMatch(html) ||
            site == BestFile && BestFileCountdown.IsMatch(html) ||
            site == Asdocs && ShareWait.IsMatch(html) ||
            site == Uploady && (ShareChallenge.IsMatch(html) || UploadyCountdown.IsMatch(html)) ||
            site == UploadRar && HasUploadRarConfirmation(html)) return default;
        if (site == Hexload && (await ProbeHexloadDelivery(page, html, session, token)) is { Url: not null } hex)
            return hex;
        if ((IsStagedShareFamily(site) && site is not (Wayshare or Wetafiles or Wipfiles or Wupfile or WorldFiles or Xdisk or XFileSharing or Xubster)) || site is Transfaze or Tstorage or TurboVid or Ubiqfile or TheFilesLocker or TheUserCloud or TenStream or TheTube or Terabytez or SuperVideo or StreamRuby or StreamWish or Subyshare or StreamA2z or StreamHb or NowPlay or NxtFileDrop or Obligao or OkPrime or OkStream or Dropload or Earnvids or Embedrise or Fastream or Flexy or Fsvid or Goodstream or HdVid or HdVk or Hotlink or HxFile or Imgnova or Larhu or LuluStream or MediaCm or Mp4Plus or Mp4Upload or MyQloud)
        {
            foreach (Match media in Regex.Matches(html, @"<(?:source|video)\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                string src = WebUtility.HtmlDecode(ReadHtmlAttribute(media.Groups["attrs"].Value, "src"));
                if (!Uri.TryCreate(page, src, out var selected) || selected == page || !IsAnonymousDelivery(selected, site)) continue;
                using var video = await OpenAnonymousShareResponse(selected, site, session, HttpMethod.Head, null, token);
                if (video.IsSuccessStatusCode && video.Content.Headers.ContentType?.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true)
                    return AnonymousAttachment(video);
            }
        }
        if (site is Depic or Fappic)
        {
            foreach (Match image in Regex.Matches(html, @"<img\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                string attrs = image.Groups["attrs"].Value;
                if (!ReadHtmlAttribute(attrs, "class").Split(' ').Any(value => value.StartsWith("pic", StringComparison.OrdinalIgnoreCase)) &&
                    !(site == Fappic && ReadHtmlAttribute(attrs, "id") is "img" or "image"))
                    continue;
                string uri = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "src"));
                if (!Uri.TryCreate(page, uri, out var selected) || selected == page || !IsAnonymousDelivery(selected, site))
                    continue;
                using var picture = await OpenAnonymousShareResponse(selected, site, session, HttpMethod.Head, null, token);
                if (IsDepicImage(picture)) return AnonymousAttachment(picture);
            }
        }
        foreach (Match item in AlphaEpisodeAnchors.Matches(html))
        {
            string attributes = item.Groups["attributes"].Value;
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
            string label = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(item.Groups["label"].Value, "")).Trim();
            if (!Regex.IsMatch(attributes, @"\sdownload(?:\s|=|\z)", RegexOptions.IgnoreCase) &&
                !label.StartsWith("Download File", StringComparison.OrdinalIgnoreCase) &&
                !(site == Asdocs && label.StartsWith("Fazer download", StringComparison.OrdinalIgnoreCase)) &&
                !(site == BestFile && label.Equals("Download", StringComparison.OrdinalIgnoreCase)) &&
                !(site == Axfc && label.StartsWith("To start download", StringComparison.OrdinalIgnoreCase)) &&
                !(site == DepositFiles && label.StartsWith("Download", StringComparison.OrdinalIgnoreCase)) &&
                !(site == DosyaTc && ReadHtmlAttribute(attributes, "id").Equals("download", StringComparison.OrdinalIgnoreCase)) &&
                !(site == HxFile && ReadHtmlAttribute(attributes, "class").Split(' ').Contains("btn-dow")) &&
                !(site == Wayshare && Regex.IsMatch(item.Groups["label"].Value, """\bdata-feather\s*=\s*["']download["']""",
                    RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))) &&
                !(site == Prefiles && label.Equals("Click here to Download", StringComparison.OrdinalIgnoreCase)) &&
                !label.Equals("Download", StringComparison.OrdinalIgnoreCase) &&
                !(site == "anonym.ninja" && href.StartsWith("/download/file/request/", StringComparison.Ordinal))) continue;
            if (href.Length == 0 || !Uri.TryCreate(page, href, out var address) || !IsWeb(address) || !address.IsDefaultPort ||
                address.UserInfo.Length != 0 || address == page) continue;
            var secure = new UriBuilder(address) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            if (!IsAnonymousDelivery(secure, site) || site == Wayshare && secure.AbsolutePath.EndsWith("/video.mp4", StringComparison.OrdinalIgnoreCase) &&
                html.IndexOf("Preview video", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            Action<HttpRequestMessage, Uri> referrer = site == Axfc ? (request, _) => request.Headers.Referrer = page : null;
            using var attachment = await OpenAnonymousShareResponse(secure, site, session, HttpMethod.Head, referrer, token);
            bool useRangeProbe = site is "anonymfile.com" or "anonym.ninja" or Anonzip or Axfc or BowFile or Brainzaps or BrFiles or BrUpload or
                BtaFile or BytShare or CdnPlus or ClickNPlay or ClickNUpload or Cloubix or CloudShare or CloudGhost or CloudHunger or Cnubis or
                CosmoBox or CrockDown or Cyberfile or DailyUploads or DaoFile or Dasan or DashFile or DataNodes or DataVaults or Deltabit or
                DepositFiles or DesiUpload or Devdrive or DlFile or Doodrive or Dosya or DosyaTc or DosyaUpload or DoUploads or
                DownloadAni or Downloadwella or Downup or DrFarfar or DriveSgpedia or Dropload or Dropnshare or Dupload or Dz4up or
                Earnvids or Easybytez or EliteFile or Embedrise or Europeup or ExLoad or Ezvn or
                Fastbit or Fastfile or Fastream or Fastt or Fastupload or Fhscript or FileAl or FileAxa or Fileblade or
                Filedd or Filedot or Filefox or Filekeeper or Fileknot or Fileland or FileMe or FilePv or FileQ or Fileris or
                FileServe or FileSpace or FilePayout or FileStank or FilestoreMe or FileuploadPw or Filextras or Filezog or Filezz or Filoz or
                Firefiles or Fireget or Fireload or Flashbit or Flexy or Florenfile or Forafile or Freedl or AflamWatch or Fsvid or GfxFile or Goodstream or GulfUp or
                Harefile or HdVk or HdVid or Hexload or Hot4Share or Hotlink or HxFile or Iceyfile or Imgnova or Imgporn or
                Iosddl or IsraCloud or IwaraZip or Katfile or Kenfiles or Koramaup or Larhu or LoadedFiles or Loadstar or LuluStream or
                MediaCm or MediaFilesCc or Mega4Upload or MegaDb or Mexa or Miravd or MixShared or Modsbase or Moondl or Mp4Plus or Mp4Upload or
                MundofileCom or MundofileInfo or Mwdy or Myfiles or MyQloud or Nelion or NetnaijaFiles or NowPlay or NxtFileDrop or
                Obligao or OkPrime or OkStream;
            if (HasAnonymousAttachment(attachment) && (!useRangeProbe || attachment.Content.Headers.ContentLength != null))
                return AnonymousAttachment(attachment);
            if (useRangeProbe && (HasAnonymousAttachment(attachment) ||
                attachment.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented))
            {
                using var firstByte = await OpenAnonymousShareResponse(secure, site, session, HttpMethod.Get, (request, target) =>
                {
                    referrer?.Invoke(request, target);
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }, token);
                if (firstByte.StatusCode == HttpStatusCode.PartialContent && HasAnonymousAttachment(firstByte) &&
                    firstByte.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: > 0 } range)
                {
                    var file = AnonymousAttachment(firstByte);
                    return (file.Url, file.Name, range.Length);
                }
            }
        }
        if (site == DosyaTc)
        {
            string value = WebUtility.HtmlDecode(DosyaTcWindow.Match(html).Groups["url"].Value);
            if (Uri.TryCreate(value, UriKind.Absolute, out var address) && IsAnonymousDelivery(address, site) && address != page)
            {
                using var attachment = await OpenAnonymousShareResponse(address, site, session, HttpMethod.Head, null, token);
                if (HasAnonymousAttachment(attachment)) return AnonymousAttachment(attachment);
            }
        }
        return default;
    }

    private static bool IsDepicImage(HttpResponseMessage response) => response.IsSuccessStatusCode &&
        response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true &&
        response.Headers.ETag?.Tag.Trim('"') != "4c686360-1060";

    private static (Uri Url, string Name, long? Size) AnonymousAttachment(HttpResponseMessage response)
    {
        var headers = response.Content.Headers;
        var url = response.RequestMessage.RequestUri;
        string name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"') ??
            Uri.UnescapeDataString(url.Segments.Last().Trim('/'));
        return (url, FileNames.Safe(name), headers.ContentLength);
    }

    private async Task<Package> DiscoverAnonymousShare(Uri source, string destination, SavedAccount account, CancellationToken token,
        bool allowBrowser = true)
    {
        string site = AnonymousShareProvider(source);
        if (site == null || account != null && !(site == Anonzip && IsAnonzipAccount(account) ||
            site == account.Provider && IsShareSiteAccount(account))) return null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        page = CanonicalAnonymousFormPage(page, site);
        if (account != null && site is Bigwarp or BippUpload or BowFile or Cnubis or Brainzaps or BrFiles or BrUpload or BtaFile or BytShare or
            CdnPlus or ClickNPlay or ClickNUpload or Cloubix or CloudShare or CloudGhost or CloudHunger or CosmoBox or CrockDown or Cyberfile or Dasan or GfxFile or Devdrive or DosyaUpload or DrFarfar)
            page = new UriBuilder(page) { Host = site }.Uri;
        var session = account == null ? null : site == Anonzip
            ? await OpenAnonzipSession(account, token, allowPublic: true) : await OpenShareSiteSession(account, token);
        if (site == Anonzip && session == null) account = null;
        if (site == Asdocs && account != null && IsHost(page, Asdfiles))
            page = new UriBuilder(page) { Host = Asdocs }.Uri;
        if (site == Anafast)
        {
            page = AnafastDownloadPage(page);
            session ??= new CookieContainer();
        }
        if (site is Apkadmin or Asdocs or Asfile or Beatexs or Bezsms or Bigwarp or BippUpload) session ??= new CookieContainer();
        if (site == Dz4up || UsesStagedShare(site) && site != Dropnshare)
            page = new UriBuilder(page) { Host = ShareSiteRootHost(site) }.Uri;
        if ((IsStagedShareFamily(site) || site is Transfaze or Tstorage or TurboVid or Ubiqfile or TheFilesLocker or TheUserCloud or TenStream or TheTube or Terabytez or SuperVideo or StreamRuby or StreamWish or Subyshare or StreamA2z or StreamHb or NowPlay or NxtFileDrop or Obligao or OkPrime or OkStream) && NShareEmbed.Match(page.AbsolutePath) is { Success: true } nShare)
            page = new UriBuilder(page) { Path = "/" + nShare.Groups["id"].Value, Query = "" }.Uri;
        if (site is (Embedrise or Fastream) && page.AbsolutePath.StartsWith("/v/", StringComparison.Ordinal))
            page = new UriBuilder(page) { Path = page.AbsolutePath.Substring(2) }.Uri;
        if (site == Fappic && FappicThumbnail.Match(page.AbsolutePath) is { Success: true } thumbnail)
            page = new UriBuilder(page) { Path = "/" + thumbnail.Groups["id"].Value, Query = "" }.Uri;
        if (site == ExLoad && page.AbsolutePath == "/dl")
            page = new UriBuilder(page) { Path = "/" + System.Web.HttpUtility.ParseQueryString(page.Query)["id"], Query = "" }.Uri;
        if (site == Larhu && page.AbsolutePath == "/play.php")
        {
            string id = System.Web.HttpUtility.ParseQueryString(page.Query)["id"];
            if (id == null || !XFileSharePath.IsMatch("/" + id)) return null;
            page = new UriBuilder(page) { Path = "/" + id, Query = "" }.Uri;
        }
        if (site == Mp4Upload && LuluPage.Match(page.AbsolutePath).Success && page.AbsolutePath.StartsWith("/embed-", StringComparison.OrdinalIgnoreCase))
            page = new UriBuilder(page) { Path = "/" + page.AbsolutePath.Substring(7).TrimEnd('/').Replace(".html", ""), Query = "" }.Uri;
        if (site == SuperVideo) page = new UriBuilder(page) { Path = "/" + FilePageValue(SuperVideoPath, page.AbsolutePath), Query = "" }.Uri;
        if (site == StreamWish && (page.AbsolutePath.StartsWith("/f/", StringComparison.OrdinalIgnoreCase) ||
            page.AbsolutePath.StartsWith("/e/", StringComparison.OrdinalIgnoreCase)))
            page = new UriBuilder(page) { Path = page.AbsolutePath.Substring(2) }.Uri;
        if (site == Vipr && ViprImage.IsMatch(page.AbsolutePath))
            page = new UriBuilder(page) { Path = "/" + page.Segments.Last().Trim('/'), Query = "" }.Uri;
        if (site == DepositFiles) page = DepositCanonical(page);
        string checksum = null;
        var (address, name, size) = await ReadAnonymousShare(site == Axfc ? AxfcStart(page) : page,
            site, session, token, value => checksum = value);
        if (address == null && site == Axfc)
        {
            var (_, _, action, _, _, fileName) = await ReadAxfcForm(page, new CookieContainer(), token);
            if (action != null && fileName.Length > 0)
            {
                address = page;
                name = fileName;
            }
        }
        if (address == null && (IsIYetiShare(site) || site is Asdocs or BippUpload or DepositFiles or Devdrive or DosyaUpload or DrFarfar or Dz4up))
            (address, name, size) = await ReadIShareDownloadSteps(page, site, session, token);
        else if (address == null && UsesAnonymousShareForms(site))
            (address, name, size) = await FollowPublishedShareForms(page, site, session, token,
                expectedFileId: site == Anafast ? AnafastPostPath.Match(page.AbsolutePath).Groups["id"].Value : null);
        if (address == null && site == Sharemods)
            (address, name, size) = await ReadShareModsButton(page, session, token);
        if (address == null && UsesPublishedSharePlaylist(site))
        {
            var (player, playlist, title, markup) = await ReadVSharePlaylist(page, site, session, token);
            if (playlist != null && await DiscoverHlsPackage(page, playlist, title, destination, token, player) is { } stream)
            {
                stream.Account = account;
                foreach (var file in stream.Files)
                {
                    file.RequiresAccount = account != null;
                    if (account != null && BindsAnonymousShareAccount(site))
                        file.FileAccount = new DownloadAccount(account.Provider, account.Name);
                }
                if (site == Voe) AddVoeCaptions(stream, player, markup);
                return stream;
            }
        }
        if (address == null && (account == null || site is DepositFiles or Devdrive) && allowBrowser && RequestBrowserLink != null)
        {
            var (delivery, _) = await RequestBrowserLink(page, token);
            token.ThrowIfCancellationRequested();
            if (!IsAnonymousDelivery(delivery, site)) return null;
            var completed = await DiscoverHttpAttachment(page, delivery, destination, token,
                target => IsAnonymousDelivery(target, site), getOnUnsupportedHead: true);
            if (completed != null && HasSharePolicy(site)) completed.Files[0].HttpPolicy = SharePolicy(site, account);
            if (completed != null && checksum != null) completed.Files[0].Checksum = checksum;
            return completed;
        }
        if (address == null) return null;
        if (site == Mp4Upload && (string.IsNullOrWhiteSpace(name) || name == ".mp4"))
            name = page.Segments.Last().Trim('/') + ".mp4";
        string axfcPassword = site == Axfc ? AxfcLinkPassword(page) : null;
        if (site == Axfc) page = AxfcStart(page);
        var package = new Package { Source = page, Destination = destination, Name = name, Account = account };
        package.Files.Add(new DownloadFile
        {
            Url = page, Name = name, Category = FileNames.Category(name), Size = size, Checksum = checksum,
            ProtectedAxfcPassword = string.IsNullOrEmpty(axfcPassword) ? null : SavedAccount.ProtectValue(axfcPassword),
            HttpPolicy = HasSharePolicy(site) ? SharePolicy(site, account) : site == Dasan
                ? new SavedHttpPolicy(Resume: true, Parallel: true, RequestIntervalMilliseconds: 0) : site is Cyberfile or Axfc
                ? new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0) : null,
            AnonymousShare = true, AnonzipAccountName = site == Anonzip ? account?.Name : null, RequiresAccount = account != null,
            FileAccount = account != null && BindsAnonymousShareAccount(site)
                ? new DownloadAccount(account.Provider, account.Name) : null,
            ApkadminAccountName = site == Apkadmin ? account?.Name : null,
            FFilePage = account != null && site is (Asdocs or Asfile or Beatexs or Bezsms or Bigwarp or BippUpload)
                ? new PublishedFilePage(site, page, account.Name, null) : null
        });
        return package;
    }

    private async Task<HttpResponseMessage> OpenAnonymousShare(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        string site = AnonymousShareProvider(file.Url);
        if (BindsAnonymousShareAccount(site) && file.FileAccount is { } binding &&
            (account is not { Enabled: true } ||
            account.Provider != binding.Provider || !string.Equals(account.Name, binding.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved account for this sharing service.");
        if (file.FFilePage?.Provider is Asdocs or Asfile or Beatexs or Bezsms or Bigwarp or BippUpload &&
            (site != file.FFilePage.Provider || account?.Provider != site ||
                !string.Equals(file.FFilePage.AccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved account for this sharing service.");
        if (file.ApkadminAccountName != null && (site != Apkadmin || account?.Provider != Apkadmin ||
            !string.Equals(file.ApkadminAccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved Apkadmin account for this download.");
        if (site == null || file.AnonzipAccountName != null && (!IsAnonzipAccount(account) ||
            !string.Equals(file.AnonzipAccountName, account.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved share or account is unavailable.");
        var session = file.AnonzipAccountName != null ? await OpenAnonzipSession(account, token) :
            IsShareSiteAccount(account) && site == account.Provider && file.RequiresAccount
                ? await OpenShareSiteSession(account, token) : null;
        if (file.RequiresAccount && session == null) throw new IOException("Select the account for this sharing service.");
        if (site is Apkadmin or Asdocs or Asfile or Beatexs or Bezsms or Bigwarp or BippUpload) session ??= new CookieContainer();
        var page = CanonicalAnonymousFormPage(file.Url, site);
        if (site == Asdocs && file.RequiresAccount && IsHost(page, Asdfiles))
            page = new UriBuilder(page) { Host = Asdocs }.Uri;
        if (site == Anafast)
        {
            page = AnafastDownloadPage(page);
            session ??= new CookieContainer();
        }
        if (site == Bigwarp && file.RequiresAccount && page.Host != Bigwarp)
            page = new UriBuilder(page) { Host = Bigwarp }.Uri;
        if (site == DepositFiles &&
            Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            IsAnonymousDelivery(cached, site) && !IsDepositShare(cached))
        {
            var cachedResponse = await OpenAnonymousShareResponse(cached, site, session, HttpMethod.Get, range, token);
            bool expired = cachedResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
                HttpStatusCode.NotFound or HttpStatusCode.Gone || cachedResponse.IsSuccessStatusCode && IsUnexpectedHtml(cachedResponse, file);
            if (!expired) return RequireSavedDeliverySize(cachedResponse, file, site);
            cachedResponse.Dispose();
            file.GeneratedLinkProtectedDelivery = null;
        }
        var (address, _, size) = await ReadAnonymousShare(site == Axfc ? AxfcStart(page) : page, site, session, token);
        string axfcPassword = null;
        if (address == null && site == Axfc)
        {
            session = new CookieContainer();
            (address, axfcPassword) = await FollowAxfcForm(page, file, session, token);
        }
        if (address == null && (IsIYetiShare(site) || site is Asdocs or BippUpload or DepositFiles or Devdrive or DosyaUpload or DrFarfar or Dz4up))
            (address, _, size) = await ReadIShareDownloadSteps(page, site, session, token);
        else if (address == null && UsesAnonymousShareForms(site))
            (address, _, size) = await FollowPublishedShareForms(page, site, session, token,
                expectedFileId: site == Anafast ? AnafastPostPath.Match(page.AbsolutePath).Groups["id"].Value : null);
        if (address == null && site == Sharemods)
            (address, _, size) = await ReadShareModsButton(file.Url, session, token);
        if (address == null && (IsStagedShareFamily(site) || site is OneCloudFile or OneFileSharing or Yetifile or TurboVid or Ubiqfile or Udrop or Ultimbox or UploadGood or Veeosync or NowPlay or NxtFileDrop or Obligao or OkPrime or OkStream or Katfile or Kenfiles or Koramaup or Larhu or LoadedFiles or Loadstar or LuluStream or MediaCm or MediaFilesCc or Mega4Upload or MegaDb or Mexa or Miravd or MixShared or Modsbase or Moondl or Mp4Plus or Mp4Upload or MundofileCom or MundofileInfo or Mwdy or Myfiles or MyQloud or Nelion or NetnaijaFiles or DepositFiles or Devdrive ||
            site is (Anafast or Asdocs or Asfile or Axfc or Beatexs or BestFile or Bezsms or Bigwarp or BippUpload) && !file.RequiresAccount) && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsAnonymousDelivery(selected, site)) address = selected;
        }
        if (address == null || file.Size.HasValue && size.HasValue && size != file.Size)
            throw new IOException("The share did not return a matching downloadable file.");
        var response = await OpenAnonymousShareResponse(address, site, session, HttpMethod.Get, (request, target) =>
        {
            if (site == Axfc) request.Headers.Referrer = AxfcStart(file.Url);
            if (site == Anafast) request.Headers.Referrer = page;
            if (site == Asdocs) request.Headers.Referrer = page;
            range?.Invoke(request, target);
        }, token);
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The sharing service returned a page instead of the file.");
        }
        if (response.IsSuccessStatusCode && axfcPassword != null && file.ProtectedAxfcPassword == null)
            file.ProtectedAxfcPassword = SavedAccount.ProtectValue(axfcPassword);
        return BindsAnonymousShareAccount(site) || site is Axfc or Doodrive or DosyaTc or Dropnshare
            ? RequireSavedDeliverySize(response, file, site) : response;
    }

    private async Task<DownloadFile> ResolveQueuedAnonymousShare(DownloadFile file, string destination, SavedAccount account,
        CancellationToken token, Uri source = null)
    {
        try
        {
            string provider = file.EngineHost == "anafastorg" ? Anafast :
                file.EngineHost is Asdfiles or "asdfilescom" ? Asdocs :
                file.EngineHost == "elephantafiles.com" ? CloudGhost : file.EngineHost == "cyberfile.su" ? Cyberfile :
                file.EngineHost == "dsht.link" ? DaoFile :
                IsDepositHost(file.EngineHost) ? DepositFiles :
                DoUploadsDomains.Contains(file.EngineHost) ? DoUploads :
                DownupDomains.Contains(file.EngineHost) ? Downup :
                DroploadDomains.Contains(file.EngineHost) ? Dropload :
                Dz4upDomains.Contains(file.EngineHost) ? Dz4up :
                file.EngineHost is ("dupload.org" or "dupload.com") ? Dupload :
                file.EngineHost == "dropnshareme" ? Dropnshare :
                file.EngineHost == "elfile.net" ? EliteFile :
                file.EngineHost == "1f.al" ? FileAl :
                FiledotDomains.Contains(file.EngineHost) ? Filedot :
                file.EngineHost == "filemetop" ? FileMe :
                file.EngineHost == "filepvcom" ? FilePv :
                file.EngineHost == "filespayouts.com" ? FilePayout :
                file.EngineHost is "fireloadcom" or "fireloadcomfolder" ? Fireload :
                file.EngineHost == "lafile.com" ? Florenfile :
                file.EngineHost == "goodstream.uno" ? Goodstream :
                file.EngineHost == "redirect.codes" ? Hotlink :
                file.EngineHost == "larhucom" ? Larhu :
                HdVidDomains.Contains(file.EngineHost) ? HdVid :
                HexloadDomains.Contains(file.EngineHost) ? Hexload :
                file.EngineHost is "iceyfile.net" or "thotdrive.com" or "isracloud.com" ? IShareCanonical(file.EngineHost) :
                file.EngineHost == "uqloadcom" ? Uqload :
                file.EngineHost == "vidnestio" ? Vidnest :
                file.EngineHost == "vidrobacom" ? Vidroba :
                file.EngineHost == "vinovoto" ? Vinovo :
                file.EngineHost == "tengbdownload" ? TenGb :
                file.EngineHost == "voesxcrawler" ? Voe :
                FreedlDomains.Contains(file.EngineHost) ? Freedl :
                file.EngineHost == "dosyatc" ? DosyaTc :
                file.EngineHost is "doodrivecom" or "doodrive.com" ? Doodrive :
                DailyUploadsDomains.Contains(file.EngineHost) ? DailyUploads :
                BigwarpDomains.Contains(file.EngineHost) ? Bigwarp :
                ClickNUploadAliases.IsMatch(file.EngineHost ?? "") ? ClickNUpload : IShareCanonical(file.EngineHost);
            if (BindsAnonymousShareAccount(provider) &&
                (file.RequiresAccount && account?.Provider != provider || account != null && account.Provider != provider ||
                    file.FileAccount is { } binding &&
                    (account?.Provider != binding.Provider || !string.Equals(account?.Name, binding.Name, StringComparison.OrdinalIgnoreCase))))
                return null;
            bool savedDelivery = IsAnonymousDelivery(file.Url, provider) &&
                (AnonymousShareProvider(file.Url) == null ||
                    provider is (Asdocs or Devdrive or DosyaUpload or DrFarfar or Dz4up or Fastupload or Fhscript or Fileknot or FileStank or Filezog or Fireload or AflamWatch or GfxFile) &&
                    file.Url.AbsolutePath.StartsWith("/files/", StringComparison.OrdinalIgnoreCase));
            var page = savedDelivery && source != null && AnonymousShareProvider(source) == provider ? source : file.Url;
            if (provider == Dz4up && (savedDelivery || !IsDz4upShare(page)))
            {
                var properties = ReadQueuedProperties(file);
                bool IsSharePage(Uri address) => IsDz4upShare(address) &&
                    !address.AbsolutePath.StartsWith("/files/", StringComparison.OrdinalIgnoreCase);
                var pages = ReadQueuedStreamPages(file, source, IsSharePage)
                    .Append(DirectHttpAddress(Get(properties, "mainlink"))).Where(IsSharePage)
                    .GroupBy(address => address.AbsolutePath.Split('/')[1], StringComparer.Ordinal)
                    .Take(2).ToArray();
                if (pages.Length != 1) return null;
                page = pages[0].First();
            }
            if (provider is Earnvids or Embedrise)
            {
                bool IsShare(Uri address) => AnonymousShareProvider(address) == provider;
                var pages = ReadQueuedStreamPages(file, source, IsShare).Concat(ReadQueuedDescriptorPages(file, IsShare))
                    .GroupBy(address => DroploadPath.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.OrdinalIgnoreCase)
                    .Take(2).ToArray();
                if (pages.Length != 1) return null;
                page = IsShare(page) ? page : pages[0].First();
            }
            if (provider == Goodstream)
            {
                var pages = ReadQueuedStreamPages(file, source, IsGoodstream).Concat(ReadQueuedDescriptorPages(file, IsGoodstream))
                    .GroupBy(address => GoodstreamPage.Match(address.AbsolutePath).Groups["id"].Value, StringComparer.Ordinal)
                    .Take(2).ToArray();
                if (pages.Length != 1) return null;
                if (!IsGoodstream(page)) page = pages[0].First();
            }
            if (provider == Voe)
            {
                bool IsVoePage(Uri address) => AnonymousShareProvider(address) == Voe;
                var descriptor = ReadProviderJsonObject(file.EngineLink);
                var retained = ReadSavedCrawlerValues(descriptor, Map(descriptor, "properties"), "URL", "url", "mainlink",
                    "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER").Select(DirectHttpAddress).Where(IsVoePage);
                var pages = ReadQueuedStreamPages(file, source, IsVoePage).Concat(retained)
                    .GroupBy(address => address.AbsolutePath.TrimEnd('/').Split('/').Last(), StringComparer.Ordinal)
                    .Take(2).ToArray();
                if (pages.Length != 1) return null;
                page = pages[0].First();
            }
            var package = await DiscoverAnonymousShare(page, destination, account, token, allowBrowser: false);
            if (UsesPublishedSharePlaylist(provider) && (!file.RequiresAccount || package?.Account != null))
            {
                if (provider is Earnvids or Embedrise && TryRestoreRetainedHls(file, package, out var stream)) return stream;
                if (provider == Goodstream && TryRestoreRetainedHls(file, package, out var rendition) && rendition != null) return rendition;
                if (provider == Voe && file.Hls == null && TryRestoreRetainedHls(file, package, out var voeStream)) return voeStream;
                if (file.Hls != null) return MatchQueuedHlsVariant(file, package);
                var previous = DirectHttpAddress(file.Url?.OriginalString);
                bool legacyPlaylist = IsAnonymousDelivery(previous, provider) &&
                    previous.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
                if (provider == Voe && previous != null && IsPlaylist(previous))
                    return MatchQueuedHlsVariant(file, package);
                var mediaProperties = provider == Goodstream && AnonymousShareProvider(file.Url) == Goodstream &&
                    package?.Files.Any(item => item.Hls != null) == true ? ReadQueuedProperties(file) : null;
                bool legacyRendition = Number(mediaProperties, "hlsBandwidth") is > 0 || Number(mediaProperties, "height") is > 0;
                if (provider is Earnvids or Embedrise or Goodstream && (legacyPlaylist || legacyRendition))
                {
                    return MatchQueuedHlsVariant(file, package);
                }
            }
            var candidates = package?.Files.Where(item => item.Hls == null).Take(2).ToArray();
            var candidate = candidates?.Length == 1 ? candidates[0] : null;
            if (provider == Anonzip && file.RequiresAccount && candidate?.RequiresAccount != true) return null;
            if (BindsAnonymousShareAccount(provider) ||
                provider is DaoFile or Dasan or DashFile or DataNodes or DataVaults or Deltabit or Depic or DosyaTc or Doodrive or Dropnshare)
            {
                if (candidate != null && provider == Dz4up) candidate.RelativeFolder = file.RelativeFolder ?? candidate.RelativeFolder;
                return string.Equals(file.Name, candidate?.Name, StringComparison.OrdinalIgnoreCase)
                    ? RestoreIdentifiedQueuedFile(file, candidate, ReadQueuedChecksum(file)) : null;
            }
            string checksum = ReadQueuedChecksum(file);
            if (provider == Axfc && candidate is { Size: null } && checksum != null &&
                string.Equals(candidate.Checksum, checksum, StringComparison.OrdinalIgnoreCase) && !file.HasEstimatedSize)
                candidate.Size = file.Size;
            if (!MatchesQueuedMetadata(file, candidate, null) ||
                !string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)) return null;
            if (provider == Axfc && checksum != null && checksum.Length == candidate.Checksum?.Length &&
                !string.Equals(checksum, candidate.Checksum, StringComparison.OrdinalIgnoreCase)) return null;
            candidate.Checksum = checksum ?? candidate.Checksum;
            if (provider == Axfc && candidate.ProtectedAxfcPassword == null)
            {
                string password = Get(ReadQueuedProperties(file), "pass");
                candidate.ProtectedAxfcPassword = file.ProtectedAxfcPassword ??
                    (string.IsNullOrEmpty(password) ? null : SavedAccount.ProtectValue(password));
            }
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or HttpRequestException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
