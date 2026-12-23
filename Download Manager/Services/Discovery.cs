using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery : IDisposable
{
    internal const string Archive = "archive.org";
    internal const string GoFile = "gofile.io";
    private const int HttpResponseTimeoutSeconds = 45;
    private const string GoFileAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly Uri ArchiveOrigin = new("https://archive.org/");
    private readonly HttpClient http;
    private readonly SemaphoreSlim guestLock = new(1, 1);
    private string guestToken;
    private ArchiveSession archiveSession;
    private readonly SemaphoreSlim archiveLock = new(1, 1);

    internal Discovery(HttpMessageHandler handler = null)
    {
        http = new HttpClient(handler ?? new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None, UseCookies = false, AllowAutoRedirect = false,
            MaxConnectionsPerServer = int.MaxValue
        });
        http.Timeout = TimeSpan.FromSeconds(HttpResponseTimeoutSeconds);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DownloadManager/1.0");
    }

    public static bool IsHost(Uri uri, string domain) =>
        uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    internal Task<IReadOnlyList<Package>> DiscoverPackages(Uri url, string destination, SavedAccount account,
        ArchiveOrgSettings options, CancellationToken token) =>
        DiscoverPackagesCore(url, destination, account, options, token, expandModSources: true);

    private async Task<IReadOnlyList<Package>> DiscoverPackagesCore(Uri url, string destination, SavedAccount account,
        ArchiveOrgSettings options, CancellationToken token, bool expandModSources)
    {
        if (TryParseFlashGet(url.OriginalString, out var flashGet)) url = flashGet;
        if (TryDecodeMegaLink(url.OriginalString, out var decodedMega)) url = decodedMega;
        if (RetiredDownloadMessage(url) is { } retired) throw new InvalidDataException(retired);
        if (IsRetiredGoogleVideoPage(url)) throw new InvalidDataException("Google Video was retired. Add the current link for the video.");
        if ((account == null || account.Provider == JdLog) && IsJdLogAddress(url)) return new[] { DiscoverJdLog(url, destination, account) };
        if (account == null && await DiscoverIpfs(url, destination, expandModSources, token) is { } ipfs)
            return new[] { ipfs };
        if (account == null && IsHdsInput(url))
            return await DiscoverHds(url, destination, token) is { } explicitHds ? new[] { explicitHds } : Array.Empty<Package>();
        if (account == null && IsHlsInput(url))
            return await DiscoverHlsFile(url, destination, token) is { } explicitHls ? new[] { explicitHls } : Array.Empty<Package>();
        if (account == null && expandModSources)
        {
            if (IsDirectoryIndexInput(url))
                return await DiscoverDirectoryIndex(url, destination, token) is { } directory ? new[] { directory } : Array.Empty<Package>();
            if (await DiscoverEncodedLinks(url, destination, token) is { } encoded) return encoded;
            if (IsEncodedLinkInput(url)) return Array.Empty<Package>();
            if (await DiscoverUploadOnAll(url, destination, token) is { Count: > 0 } mirrors) return mirrors;
            if (await DiscoverRamPlaylist(url, destination, token) is { } ram) return new[] { ram };
        }
        if (IsLegacyLinkPacket(url)) return expandModSources ? await DiscoverLegacyLinkPacket(url, destination, token) : Array.Empty<Package>();
        if (IsDwnldLink(url)) url = await ResolveDwnldLink(url, token);
        if (expandModSources && IsCnlLocation(url)) return await DiscoverCnl(url, destination, token);
        if (expandModSources && account == null && await DiscoverEfukt(url, destination, token) is { } efukt) return efukt;
        if (expandModSources && account == null && await DiscoverEbiblioteca(url, destination, token) is { } books) return books;
        if (expandModSources && IsJdLinkList(url)) return await DiscoverJdLinkList(url, destination, token);
        if (expandModSources && url.Scheme is ("ccf" or "rsdf" or "dlc") && IsNativeContainer(url))
            return await DiscoverNativeContainer(url, destination, token);
        if (account == null && ReadRedirectLink(url) is { } redirectLink)
            return await DiscoverPackagesCore(redirectLink, destination, null, null, token, expandModSources: false);
        if (await DiscoverOneDriveAccount(url, destination, account, token) is { } oneDriveAccount)
            return new[] { oneDriveAccount };
        if (account == null && await DiscoverOneDrive(url, destination, token) is { } oneDrive)
            return new[] { oneDrive };
        if (account == null && await DiscoverOuo(url, destination, token) is { } ouo) return ouo;
        url = await ResolvePinterestShort(url, token);
        url = await ResolveShortLinks(url, token);
        if (account == null && await DiscoverFrameReview(url, destination, token) is { } frameReview)
            return new[] { frameReview };
        var browserLink = await ReadBrowserLinks(url, account, token);
        if (browserLink.Address != url && browserLink.Account != account)
            options = browserLink.Account?.ArchiveOptions;
        (url, account) = browserLink;
        if (RetiredDownloadMessage(url) is { } retiredAfterRedirect) throw new InvalidDataException(retiredAfterRedirect);
        if (IsRetiredAmazonDrive(url)) throw new InvalidDataException(AmazonDriveEnded);
        if (IsRetiredGfycat(url)) throw new InvalidDataException("Gfycat discontinued hosting these clips.");
        if (IsRetiredBato(url)) throw new InvalidDataException(BatoEnded);
        if (IsHost(url, "jd.plugins.hoster.offline.org"))
            throw new InvalidDataException("This saved link was marked offline by its original provider.");
        if (IsAllDebridLinks(url))
            return new[] { await DiscoverAllDebridLinks(url, destination, account, token) };
        if (IsAllDebridMagnetPage(url))
            return await DiscoverAllDebridMagnets(url, destination, account, token);
        if (IsAllDebridMagnetFile(url) && account?.Provider == AllDebrid)
            return await DiscoverViaAllDebrid(url, destination, account, token);
        if (await DiscoverAllDebridDirect(url, destination, token) is { } allDebridDirect)
            return new[] { allDebridDirect };
        if (await DiscoverRapidGatorFolder(url, destination, account, token) is { } rapidGatorFolder)
            return new[] { rapidGatorFolder };
        if (await DiscoverRapidGatorFile(url, destination, account, token) is { } rapidGator)
            return new[] { rapidGator };
        if (await DiscoverNexusMods(url, destination, account, token) is { } nexus)
            return new[] { nexus };
        if (await DiscoverMetalink(url, destination, token) is { } metalink)
            return new[] { metalink };
        if (IsWaybackLink(url, out var capture))
            return new[] { await DiscoverWaybackVideo(url, capture, destination, token) ??
                await DiscoverWaybackCapture(url, capture, destination, token) };
        if (await DiscoverWaybackTimeline(url, destination, token) is { } timeline)
            return new[] { timeline };
        if (IsWeb(url) && IsHost(url, Archive))
        {
            var canonical = ArchiveStorageLink(url);
            var items = await DiscoverArchivePackages(canonical ?? url, destination, account, options, token);
            if (canonical != null)
                foreach (var item in items.Where(item => item.Source == canonical)) item.Source = url;
            return items;
        }
        if (IsWeb(url) && url.Host == CccDomain &&
            url.AbsolutePath.StartsWith("/c/", StringComparison.Ordinal) && url.AbsolutePath.Length > 3)
            return await DiscoverCccConference(url, destination, token);
        if (await DiscoverGoogleDriveAccount(url, destination, account, token) is { } driveAccount)
            return new[] { driveAccount };
        if (GoogleWorkspaceExport(url) is { } export && (account == null || export.Kind == "presentation"))
            return new[] { await DiscoverGoogleWorkspaceFile(url, export, destination, token) };
        if (account == null && await DiscoverGoogleDriveFile(url, destination, token) is { } googleDrive)
            return new[] { googleDrive };
        if (account == null && await DiscoverGoogleDriveFolder(url, destination, token) is { } googleDriveFolder)
            return new[] { googleDriveFolder };
        if (TryBrightcovePlayer(url, out var brightcove))
            return new[] { await DiscoverBrightcove(url, brightcove, destination, token) };
        if (account == null && await DiscoverPeerTube(url, destination, token) is { } peerTube)
            return new[] { peerTube };
        if (IsWeb(url) && IsHost(url, "mdr.de") && url.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase) &&
            await DiscoverMdrVideo(url, destination, token) is { } mdr)
            return new[] { mdr };
        if (IsWeb(url) && IsHost(url, "tagesschau.de") && url.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
            await DiscoverTagesschau(url, destination, token) is { } tagesschau)
            return new[] { tagesschau };
        if (await DiscoverPixeldrain(url, destination, account, token) is { } pixeldrain)
            return new[] { pixeldrain };
        if (IsRealDebridHistory(url))
            return new[] { await DiscoverRealDebridHistory(url, destination, account, token) };
        if (IsRealDebridTorrents(url))
            return new[] { await DiscoverRealDebridTorrents(url, destination, account, token) };
        if (await DiscoverFichier(url, destination, account, token, allowPublic: expandModSources) is { } fichier)
            return new[] { fichier };
        if (await DiscoverPremiumize(url, destination, account, token) is { } premiumize)
            return new[] { premiumize };
        if (await DiscoverTorBoxDownload(url, destination, account, token) is { } torBox)
            return new[] { torBox };
        if (account == null && await DiscoverModDb(url, destination, token) is { } modDb)
            return new[] { modDb };
        if (account == null && await DiscoverGameBananaPackages(url, destination, token, expandModSources) is { } gameBanana)
            return gameBanana;
        if (await DiscoverPCloudShare(url, destination, token) is { } pcloud)
            return new[] { pcloud };
        if (account == null && await DiscoverYandexAlbumPhoto(url, destination, token, expandModSources) is { } yandexPhoto)
            return new[] { yandexPhoto };
        if (account == null && await DiscoverYapVideo(url, destination, token) is { } yapVideo)
            return new[] { yapVideo };
        if (await DiscoverYandexDisk(url, destination, account, token) is { } yandexDisk)
            return new[] { yandexDisk };
        if ((account == null || account.Provider == MediaFireAccount) && await DiscoverMediaFireShare(url, destination, token, account) is { } mediaFire)
            return new[] { mediaFire };
        if (account == null && await DiscoverFilebin(url, destination, token) is { } filebin)
            return new[] { filebin };
        if (await DiscoverSendspaceAccount(url, destination, account, token) is { } memberSendspace)
            return new[] { memberSendspace };
        if (account == null && await DiscoverSendspace(url, destination, token) is { } sendspace)
            return new[] { sendspace };
        if (account == null && await DiscoverSwissTransfer(url, destination, token) is { } swissTransfer)
            return new[] { swissTransfer };
        if (account == null && await DiscoverFileTransferIo(url, destination, token) is { } fileTransfer)
            return new[] { fileTransfer };
        if ((account == null || account.Provider == BoxAccount) && await DiscoverBoxDirectFile(url, destination, token) is { } box)
            return new[] { box };
        if (await DiscoverBoxAccount(url, destination, account, token) is { } boxAccount)
            return new[] { boxAccount };
        if (account == null && expandModSources && await DiscoverBoxPublicFolder(url, destination, token) is { } boxFolder)
            return new[] { boxFolder };
        if (account == null && expandModSources && await DiscoverBoxShareFile(url, destination, token) is { } boxShare)
            return new[] { boxShare };
        if (account == null && await DiscoverWeSendit(url, destination, token) is { } weSendit)
            return new[] { weSendit };
        if ((account == null || account.Provider == WeTransferProvider) && await DiscoverWeTransfer(url, destination, token) is { } weTransfer)
            return new[] { weTransfer };
        if (account == null && await DiscoverWorkupload(url, destination, token) is { } workupload)
            return new[] { workupload };
        if (account == null && await DiscoverIcedrive(url, destination, token) is { } icedrive)
            return new[] { icedrive };
        if (account == null && await DiscoverFilemail(url, destination, token) is { } filemail)
            return new[] { filemail };
        if (await DiscoverPutIo(url, destination, account, token) is { } putIo)
            return new[] { putIo };
        if (account == null && await DiscoverSmash(url, destination, token) is { } smash)
            return new[] { smash };
        if (account == null && await DiscoverUploadEe(url, destination, token) is { } uploadEe)
            return new[] { uploadEe };
        if (account == null && await DiscoverDropMeFiles(url, destination, token) is { } dropMeFiles)
            return new[] { dropMeFiles };
        if (await DiscoverAbbyWinters(url, destination, account, token) is { } abbyWinters)
            return new[] { abbyWinters };
        if (account == null && await DiscoverAbcAustralia(url, destination, token) is { } abcAustralia)
            return new[] { abcAustralia };
        if (await DiscoverAbstream(url, destination, account, token) is { } abstream)
            return new[] { abstream };
        if (account == null && await DiscoverADrive(url, destination, token) is { } aDrive)
            return new[] { aDrive };
        if (await DiscoverAdultEmpire(url, destination, token) is { } adultEmpire)
            return new[] { adultEmpire };
        if (await DiscoverPortal(url, destination, account, token) is { } portal)
            return new[] { portal };
        if (await DiscoverAdultTime(url, destination, account, token) is { } adultTime)
            return new[] { adultTime };
        if (await DiscoverAhMe(url, destination, token) is { } ahMe)
            return new[] { ahMe };
        if (account == null && await DiscoverAkiH(url, destination, token) is { } akiH)
            return new[] { akiH };
        if (account == null && await DiscoverAkwam(url, destination, token, allowBrowserHandoff: expandModSources) is { } akwam)
            return akwam;
        if (account == null && await DiscoverAl4a(url, destination, token) is { } al4a)
            return new[] { al4a };
        if (await DiscoverAlfafile(url, destination, account, token) is { } alfafile)
            return new[] { alfafile };
        if (account == null && await DiscoverPublicAlfafile(url, destination, token) is { } alfafilePublic)
            return new[] { alfafilePublic };
        if (account == null &&
            await RequestPublicAlfafileDownload(url, destination, token) is { } alfafileBrowser)
            return new[] { alfafileBrowser };
        if (account == null && await DiscoverAllsync(url, destination, token) is { } allsync)
            return new[] { allsync };
        if (account == null && await DiscoverAlphaEpisode(url, destination, token) is { } alpha)
            return new[] { alpha };
        if (account == null && await DiscoverAlphaShow(url, destination, token) is { } alphaShow)
            return new[] { alphaShow };
        if (await DiscoverMetArtCollection(url, destination, account, token) is { } metArtCollection)
            return new[] { metArtCollection };
        if (await DiscoverMetArt(url, destination, account, token) is { } metArt)
            return new[] { metArt };
        if (account == null)
        {
            if (expandModSources && await DiscoverFrenzyListing(url, destination, token) is { } frenzyListing)
                return frenzyListing;
            if (expandModSources && await DiscoverArchivebateListing(url, destination, token) is { } archivebate)
                return archivebate;
            if (await DiscoverPublicVideoPost(url, destination, token, allowPublishedRelay: expandModSources) is { } publicVideo)
                return new[] { publicVideo };
            if (AnonymousShareProvider(url) == Anafast &&
                await DiscoverAnonymousShare(url, destination, null, token, allowBrowser: expandModSources) is { } anafast)
                return new[] { anafast };
            if (expandModSources && await DiscoverFrenzyBrowserDestination(url, destination, token) is { } frenzyDestination)
                return frenzyDestination;
        }
        if (await DiscoverPervCity(url, destination, account, token) is { } pervCity)
            return new[] { pervCity };
        if (account == null && await DiscoverAndroidFileHost(url, destination, token) is { } androidFileHost)
            return new[] { androidFileHost };
        if (await DiscoverAnimeUltime(url, destination, account, token) is { } animeUltime)
            return new[] { animeUltime };
        if (account == null && await DiscoverAnimeGallery(url, destination, token) is { } animeGallery)
            return new[] { animeGallery };
        if (await DiscoverAnimeOut(url, destination, account, token) is { } animeOut)
            return new[] { animeOut };
        if (await DiscoverAnonfileDe(url, destination, account, token) is { } anonfile)
            return new[] { anonfile };
        if (expandModSources && await DiscoverDepositFolder(url, destination, account, token) is { } depositFolder)
            return new[] { depositFolder };
        if (account == null && await DiscoverDropCollection(url, destination, token) is { } dropCollection)
            return new[] { dropCollection };
        if (account == null && await DiscoverKemono(url, destination, expandModSources, token) is { Count: > 0 } kemono)
            return kemono;
        if (await DiscoverKinkVideo(url, destination, account, token) is { } kink)
            return new[] { kink };
        if (account == null && await DiscoverKwik(url, destination, token) is { } kwik)
            return new[] { kwik };
        if (account == null && expandModSources && await DiscoverKinoLinks(url, destination, token) is { Count: > 0 } kino)
            return kino;
        if (await DiscoverKeepShare(url, destination, account, expandModSources, token) is { } keepShare)
            return new[] { keepShare };
        if (await DiscoverKshared(url, destination, account, expandModSources, token) is { } kshared)
            return new[] { kshared };
        if (account == null && await DiscoverMicrosoftDownload(url, destination, token) is { } microsoft)
            return new[] { microsoft };
        if (account == null && expandModSources && await DiscoverGoUrl(url, destination, token) is { Count: > 0 } goUrl)
            return goUrl;
        if (account == null && await DiscoverMegaCrypter(url, destination, token) is { } megaCrypter)
            return new[] { megaCrypter };
        if (account == null && await DiscoverMegaPublished(url, destination, expandModSources, token) is { Count: > 0 } megaPublic)
            return megaPublic;
        if (await DiscoverMegaload(url, destination, account, token) is { } megaload)
            return new[] { megaload };
        if (account == null && await DiscoverMediaDelivery(url, destination, token) is { } mediaDelivery)
            return new[] { mediaDelivery };
        if (account == null && await DiscoverMediaset(url, destination, token) is { } mediaset)
            return new[] { mediaset };
        if (await DiscoverManyVids(url, destination, account, expandModSources, token) is { } manyVids)
            return new[] { manyVids };
        if (await DiscoverMassTv(url, destination, account, token) is { Count: > 0 } massTv)
            return massTv;
        if (account == null && await DiscoverManHub(url, destination, token) is { } manHub)
            return new[] { manHub };
        if (account == null && await DiscoverMathWorks(url, destination, token) is { } mathWorks)
            return new[] { mathWorks };
        if (account == null && await DiscoverMangaDex(url, destination, expandModSources, token) is { Count: > 0 } mangaDex)
            return mangaDex;
        if (account == null && await DiscoverMangaReader(url, destination, expandModSources, token) is { Count: > 0 } mangaReader)
            return mangaReader;
        if (await DiscoverMakina(url, destination, account, token) is { } makina)
            return new[] { makina };
        if (await DiscoverNhentai(url, destination, account, token) is { } gallery)
            return new[] { gallery };
        if (await DiscoverNicoVideo(url, destination, account, token) is { } nico)
            return new[] { nico };
        if (account == null && await DiscoverNima4k(url, destination, token) is { Count: > 0 } nima)
            return nima;
        if (account == null && await DiscoverNineCloud(url, destination, token) is { } cloud)
            return new[] { cloud };
        if (account == null && await DiscoverNineGag(url, destination, token) is { } gag)
            return new[] { gag };
        if (await DiscoverNitroFlare(url, destination, account, token) is { } nitro)
            return new[] { nitro };
        if (account == null && await DiscoverNonkTube(url, destination, token) is { } nonk)
            return new[] { nonk };
        if (await DiscoverNovaFile(url, destination, account, token) is { } nova)
            return new[] { nova };
        if (account == null && await DiscoverNovelCool(url, destination, token) is { Count: > 0 } novels)
            return novels;
        if (account == null && await DiscoverNVideo(url, destination, token) is { } nVideo)
            return new[] { nVideo };
        if (account == null && await DiscoverNewAlbumRelease(url, destination, token) is { Count: > 0 } albumReleases)
            return albumReleases;
        if (account == null && await DiscoverOdrive(url, destination, token) is { } odrive)
            return new[] { odrive };
        if (account == null && await DiscoverOdysee(url, destination, token) is { } odysee)
            return new[] { odysee };
        if (account == null && await DiscoverOii(url, destination, token) is { Count: > 0 } oii)
            return oii;
        if (await DiscoverOkRu(url, destination, account, token) is { Count: > 0 } ok)
            return ok;
        if (account == null && await DiscoverOkXxx(url, destination, token) is { } okXxx)
            return new[] { okXxx };
        if (await DiscoverOldGames(url, destination, account, token) is { } oldGames)
            return new[] { oldGames };
        if (account == null && await DiscoverOmfo(url, destination, token) is { } omfo)
            return new[] { omfo };
        if (account == null && await DiscoverFootball(url, destination, token) is { } football)
            return new[] { football };
        if (account == null && await DiscoverOneInk(url, destination, token) is { Count: > 0 } oneInk)
            return oneInk;
        if (account == null && await DiscoverPan123(url, destination, token) is { } pan123)
            return new[] { pan123 };
        if (account == null && await DiscoverOPublishedAsset(url, destination, token) is { } oPublished)
            return new[] { oPublished };
        if (DiscoverOtr(url, destination, account) is { } recording)
            return new[] { recording };
        if (await DiscoverOtrMirror(url, destination, account, token) is { } otrMirror)
            return new[] { otrMirror };
        if (account == null && await DiscoverPhotoRelay(url, destination, token) is { Count: > 0 } photoRelay)
            return photoRelay;
        if (account == null && await DiscoverPalcomix(url, destination, token) is { } palcomix)
            return new[] { palcomix };
        if (await DiscoverBaiduShare(url, destination, account, token) is { } baidu)
            return new[] { baidu };
        if (await DiscoverParteeey(url, destination, account, token) is { } parteeey)
            return new[] { parteeey };
        if (account == null && await DiscoverPasteSite(url, destination, expandModSources, token) is { } pastes)
            return pastes;
        if (account == null && await DiscoverPbsMedia(url, destination, token) is { Count: > 0 } pbsMedia)
            return pbsMedia;
        if (account == null && await DiscoverPdfDrive(url, destination, token) is { } pdfDrive)
            return new[] { pdfDrive };
        if (await DiscoverPeekOrPeeVideo(url, destination, account, token) is { } peekOrPee)
            return new[] { peekOrPee };
        if (account == null && await DiscoverOpen3d(url, destination, token) is { Count: > 0 } open3d)
            return open3d;
        if (await DiscoverOpenDrive(url, destination, account, token) is { } openDrive)
            return new[] { openDrive };
        if (account == null && await DiscoverOpenSubtitles(url, destination, token) is { } subtitles)
            return new[] { subtitles };
        if (await DiscoverOracle(url, destination, account, token) is { Count: > 0 } oracle)
            return oracle;
        if (account == null && await DiscoverOrangeDox(url, destination, token) is { Count: > 0 } orange)
            return orange;
        if (account == null && await DiscoverOrf(url, destination, token) is { } orf)
            return new[] { orf };
        if (await DiscoverOsaka(url, destination, account, token) is { } osaka)
            return new[] { osaka };
        if (account == null && await DiscoverOtakuAttitude(url, destination, token) is { } otaku)
            return new[] { otaku };
        if (await DiscoverNewgrounds(url, destination, account, token) is { Count: > 0 } newgrounds)
            return newgrounds;
        if (account == null && await DiscoverNewLunarRepublic(url, destination, token) is { } lunar)
            return new[] { lunar };
        if (account == null && await DiscoverNfomation(url, destination, token) is { } nfo)
            return new[] { nfo };
        if (account == null && expandModSources && await DiscoverNFile(url, destination, token) is { Count: > 0 } nfile)
            return nfile;
        if (account == null && expandModSources && await DiscoverSceneRelease(url, destination, token) is { Count: > 0 } sceneRelease)
            return sceneRelease;
        if (await DiscoverNaughtyVideo(url, destination, account, token) is { } naughtyVideo)
            return new[] { naughtyVideo };
        if (account == null && expandModSources && await DiscoverNaughtyBlog(url, destination, token) is { Count: > 0 } naughtyBlog)
            return naughtyBlog;
        if ((account == null || account.Provider == NeoDebrid) && await DiscoverNeoDebridFile(url, destination, token) is { } neoHosted)
            return new[] { neoHosted };
        if (account == null && await DiscoverMySpace(url, destination, token) is { } mySpace)
            return new[] { mySpace };
        if (account == null && await DiscoverMySpass(url, destination, token) is { Count: > 0 } mySpass)
            return mySpass;
        if (account == null && expandModSources && await DiscoverMySiterip(url, destination, token) is { Count: > 0 } mySiterip)
            return mySiterip;
        if (await DiscoverMyDirtyHobby(url, destination, account, token) is { } myDirtyHobby)
            return new[] { myDirtyHobby };
        if (account == null && await DiscoverPikPak(url, destination, token) is { } pikPak)
            return new[] { pikPak };
        if (account == null && await DiscoverNetEaseMusic(url, destination, token) is { Count: > 0 } netEase)
            return netEase;
        if (await DiscoverMyMail(url, destination, account, token) is { Count: > 0 } myMail)
            return myMail;
        if (account == null && expandModSources && await DiscoverMyCima(url, destination, token) is { Count: > 0 } myCima)
            return myCima;
        if (account == null && IsMyDaddy(url) && await DiscoverMyDaddy(url, destination, token) is { } myDaddy)
            return new[] { myDaddy };
        if (account == null && await DiscoverMultcloud(url, destination, token) is { } multcloud)
            return new[] { multcloud };
        if (expandModSources && (account == null || account.Provider == Multiup) &&
            await DiscoverMultiup(url, destination, token) is { Count: > 0 } multiup)
            return multiup;
        if (await DiscoverMountFile(url, destination, account, token) is { } mountFile)
            return new[] { mountFile };
        if (account == null && IsMovieFap(url) && await DiscoverMovieFap(url, destination, token) is { } movieFap)
            return new[] { movieFap };
        if (account == null && expandModSources && await DiscoverMovingImageFans(url, destination, token) is { Count: > 0 } movingImage)
            return movingImage;
        if (expandModSources && await DiscoverMetalArea(url, destination, account, token) is { Count: > 0 } metalArea)
            return metalArea;
        if (account == null && IsMuchohentai(url) && await DiscoverMuchohentai(url, destination, token) is { } mucho)
            return new[] { mucho };
        if (account == null && IsModsTo(url) && await DiscoverModsTo(url, destination, token) is { } modsTo)
            return new[] { modsTo };
        if (await DiscoverModTheSims(url, destination, account, token) is { } sims)
            return new[] { sims };
        if (account == null && await DiscoverMoguOrMoje(url, destination, token) is { } moguOrMoje)
            return new[] { moguOrMoje };
        if (await DiscoverMooncloud(url, destination, account, token) is { } mooncloud)
            return new[] { mooncloud };
        if (account == null && await DiscoverMocha(url, destination, token) is { } mocha)
            return new[] { mocha };
        if (await DiscoverModelKartei(url, destination, account, token) is { } modelKartei)
            return new[] { modelKartei };
        if (await DiscoverModsFire(url, destination, account, token) is { } modsFire)
            return new[] { modsFire };
        if (account == null && IsMissavVideo(url) && await DiscoverMissav(url, destination, expandModSources, token) is { Count: > 0 } missav)
            return missav;
        if (await DiscoverMixcloud(url, destination, account, token) is { Count: > 0 } mixcloud)
            return mixcloud;
        if (account == null && IsMixdropVideo(url) && await DiscoverMixdrop(url, destination, token) is { } mixdrop)
            return new[] { mixdrop };
        if (account == null && await DiscoverMixotic(url, destination, token) is { } mixotic)
            return new[] { mixotic };
        if (account == null && IsMixUploadTrack(url) && await DiscoverMixUpload(url, destination, token) is { } mixupload)
            return new[] { mixupload };
        if (account == null && await DiscoverMikseri(url, destination, token) is { } mikseri)
            return new[] { mikseri };
        if (account == null && await DiscoverMilfzr(url, destination, token) is { } milfzr)
            return new[] { milfzr };
        if (account == null && expandModSources && await DiscoverMirrorLinks(url, destination, token) is { Count: > 0 } mirrorPackages)
            return mirrorPackages;
        if (account == null && await DiscoverMAudioAndSoftware(url, destination, expandModSources, token) is { Count: > 0 } mCatalog)
            return mCatalog;
        if (account == null && await DiscoverLibGen(url, destination, token) is { } libGen)
            return new[] { libGen };
        if (account == null && expandModSources && await DiscoverLRelays(url, destination, token) is { Count: > 0 } lRelay)
            return lRelay;
        if (account == null && await DiscoverLReadingAndGallery(url, destination, expandModSources, token) is { Count: > 0 } lMedia)
            return lMedia;
        if (account == null && await DiscoverLCatalog(url, destination, expandModSources, token) is { Count: > 0 } lCatalog)
            return lCatalog;
        if (await DiscoverLiveMixtapes(url, destination, account, expandModSources, token) is { } mixtapes)
            return new[] { mixtapes };
        if (await DiscoverLinkBox(url, destination, account, expandModSources, token) is { } linkBox)
            return new[] { linkBox };
        if (account == null && await DiscoverLiveDrive(url, destination, expandModSources, token) is { } liveDrive)
            return new[] { liveDrive };
        if (account == null && await DiscoverLPublishedFile(url, destination, token) is { } lPublic)
            return new[] { lPublic };
        if (await DiscoverKhMusic(url, destination, account, expandModSources, token) is { } khMusic)
            return new[] { khMusic };
        if (account == null && await DiscoverKBroadcaster(url, destination, token) is { } kBroadcast)
            return new[] { kBroadcast };
        if (account == null && expandModSources && await DiscoverKLinkCollection(url, destination, token) is { Count: > 0 } kCollection)
            return kCollection;
        if (account == null && await DiscoverKoofr(url, destination, expandModSources, token) is { } koofr)
            return new[] { koofr };
        if (await DiscoverKraken(url, destination, account, expandModSources, token) is { } kraken)
            return new[] { kraken };
        if (account == null && IsLegacyTurboVidPage(url) && await DiscoverLegacyTurboVid(url, destination, token) is { } legacyTurboVid)
            return new[] { legacyTurboVid };
        if (await DiscoverAnonymousShare(url, destination, account, token) is { } anonymousShare)
            return new[] { anonymousShare };
        if (IsBoxbitFile(url) && await DiscoverBoxbit(url, destination, account, token) is { } boxbit)
            return new[] { boxbit };
        if (account == null && await DiscoverBoxCa(url, destination, token) is { } boxCa)
            return new[] { boxCa };
        if (await DiscoverJumpLoads(url, destination, account, expandModSources, token) is { } jumpLoads)
            return new[] { jumpLoads };
        if (await DiscoverJordanMedia(url, destination, account, token) is { } jordan)
            return new[] { jordan };
        if (account == null && await DiscoverJioUpload(url, destination, token) is { } jioUpload)
            return new[] { jioUpload };
        if (await DiscoverNutstore(url, destination, account, expandModSources, token) is { } nutstore)
            return new[] { nutstore };
        if (account == null && await DiscoverJpgShare(url, destination, expandModSources, token) is { } jpgShare)
            return new[] { jpgShare };
        if (account == null && await DiscoverJVideoPages(url, destination, expandModSources, token) is { Count: > 0 } jVideoPages)
            return jVideoPages;
        if (account == null && await DiscoverJamendo(url, destination, expandModSources, token) is { Count: > 0 } jamendo)
            return jamendo;
        if (account == null && await DiscoverJumpshare(url, destination, expandModSources, token) is { } jumpshare)
            return new[] { jumpshare };
        if (account == null && await DiscoverJPublishedVideo(url, destination, token) is { } jVideo)
            return new[] { jVideo };
        if (account == null && expandModSources && await DiscoverJPublicLinks(url, destination, token) is { Count: > 0 } jLinks)
            return jLinks;
        if (account == null && expandModSources && await DiscoverShooshRelay(url, destination, token) is { Count: > 0 } shoosh)
            return shoosh;
        if (await DiscoverKvsPublicSite(url, destination, account, expandModSources, token) is { Count: > 0 } publicKvs)
            return publicKvs;
        if (expandModSources && await DiscoverPorntrexCollection(url, destination, account, token) is { Count: > 0 } trexCollection)
            return trexCollection;
        if (account == null && expandModSources && IsProviderBrowserRelay(url))
            return await DiscoverProviderBrowserRelay(url, destination, token) ?? Array.Empty<Package>();
        if (await DiscoverKvsVideo(url, destination, account, token) is { } kvsVideo)
            return new[] { kvsVideo };
        if (account == null && expandModSources && await DiscoverKvsEmbeds(url, destination, token) is { Count: > 0 } publishedEmbeds)
            return publishedEmbeds;
        if (await DiscoverCamVideoListing(url, destination, account, token) is { } camVideo)
            return new[] { camVideo };
        if (await DiscoverCamvault(url, destination, account, token) is { } camvault)
            return new[] { camvault };
        if (await DiscoverWebDlIndex(url, destination, account, token) is { } webDlIndex)
            return new[] { webDlIndex };
        if (await DiscoverCivitai(url, destination, account, token) is { } civitai)
            return new[] { civitai };
        if (account == null && await DiscoverBoysfood(url, destination, token) is { } boysfood)
            return new[] { boysfood };
        if (account == null && await DiscoverAnotepadPackages(url, destination, expandModSources, token) is { } anotepad)
            return anotepad;
        if (account == null && await DiscoverApkMirror(url, destination, token) is { } apkMirror)
            return new[] { apkMirror };
        if (account == null && await DiscoverAnyhentaiFile(url, destination, token) is { } anyhentai)
            return new[] { anyhentai };
        if (account == null && await DiscoverArdAudio(url, destination, token) is { } ardAudio)
            return new[] { ardAudio };
        if (account == null && await DiscoverZdf(url, destination, expandModSources, token) is { } zdf)
            return new[] { zdf };
        if ((account == null || account.Provider == ArdMediathek) &&
            await DiscoverArdPackages(url, destination, account, expandModSources, token) is { } ardVideo)
            return ardVideo;
        if (account == null && await DiscoverSwrEmbed(url, destination, token) is { } swr)
            return new[] { swr };
        if (account == null && await DiscoverArte(url, destination, token) is { } arte)
            return arte;
        if (await DiscoverArtStation(url, destination, account, token) is { } artStation)
            return artStation;
        if (account == null && await DiscoverPublishedAudio(url, destination, token) is { } publishedAudio)
            return new[] { publishedAudio };
        if (account == null && await DiscoverBrPodcast(url, destination, token) is { } brPodcast)
            return new[] { brPodcast };
        if (account == null && await DiscoverBrMediathek(url, destination, expandModSources, token) is { } brMedia)
            return brMedia;
        if (account == null && await DiscoverChanBoard(url, destination, token) is { } boardPackages)
            return boardPackages;
        if (account == null && await DiscoverBrighteon(url, destination, token) is { } brighteon)
            return new[] { brighteon };
        if (account == null && expandModSources && await DiscoverPublishedRelays(url, destination, token) is { } relays)
            return relays;
        if (account == null && expandModSources && await DiscoverDaddyLinks(url, destination, token) is { Count: > 0 } daddyLinks)
            return daddyLinks;
        if (account == null && await DiscoverDeepbridDirect(url, destination, token) is { } deepbrid)
            return new[] { deepbrid };
        if (account == null && await DiscoverDefine(url, destination, expandModSources, token) is { Count: > 0 } define)
            return define;
        if ((account == null || account.Provider == Degoo) &&
            await DiscoverDegoo(url, destination, account, expandModSources, token) is { } degoo)
            return new[] { degoo };
        if (account == null && await DiscoverDesihoes(url, destination, token) is { } desihoes)
            return new[] { desihoes };
        if (expandModSources && await DiscoverStash(url, destination, account, token) is { Count: > 0 } stash)
            return stash;
        if (await DiscoverDeviantArt(url, destination, account, expandModSources, token) is { } deviantArt)
            return new[] { deviantArt };
        if (account == null && expandModSources && await DiscoverDevideosrc(url, destination, token) is { Count: > 0 } devideosrc)
            return devideosrc;
        if (await DiscoverPublishedDownload(url, destination, account, token) is { } publishedDownload)
            return new[] { publishedDownload };
        if (await DiscoverEroScripts(url, destination, account, expandModSources, token) is { } eroScripts)
            return new[] { eroScripts };
        if (account == null && expandModSources)
        {
            var relay = await DiscoverDlcOvh(url, destination, token) ?? await DiscoverDlProtected(url, destination, token) ??
                await DiscoverDancehallArena(url, destination, token);
            if (relay is { Count: > 0 }) return relay;
        }
        if (account == null && await DiscoverDlive(url, destination, token) is { } dlive)
            return new[] { dlive };
        if (account == null && await DiscoverDlShare(url, destination, token) is { } dlShare)
            return new[] { dlShare };
        if (account == null && await DiscoverSharedDocument(url, destination, token) is { } sharedDocument)
            return new[] { sharedDocument };
        if (await DiscoverDoci(url, destination, account, expandModSources, token) is { } doci)
            return new[] { doci };
        if (await DiscoverDoodStream(url, destination, account, expandModSources, token) is { } doodStream)
            return new[] { doodStream };
        if (account == null && await DiscoverDouyin(url, destination, token) is { } douyin)
            return new[] { douyin };
        if (account == null && await DiscoverDownloadGg(url, destination, token) is { } downloadGg)
            return new[] { downloadGg };
        if (account == null && await DiscoverDownloadRu(url, destination, expandModSources, token) is { } downloadRu)
            return new[] { downloadRu };
        if (account == null && expandModSources)
        {
            var relay = await DiscoverDownlink(url, destination, token) ?? await DiscoverDownmagaz(url, destination, token) ??
                await DiscoverDramaCool(url, destination, token);
            if (relay is { Count: > 0 }) return relay;
        }
        if (account == null && expandModSources && await DiscoverDeluxeMusic(url, destination, token) is { Count: > 0 } deluxe)
            return deluxe;
        if (await DiscoverDatoid(url, destination, account, expandModSources, token) is { } datoid)
            return new[] { datoid };
        if (await DiscoverFakku(url, destination, account, token) is { } fakku)
            return new[] { fakku };
        if (await DiscoverFantasyMassage(url, destination, account, token) is { } fantasyMassage)
            return new[] { fantasyMassage };
        if (expandModSources && account == null && await DiscoverFPublishedVideo(url, destination, token) is { } fPublishedVideo)
            return fPublishedVideo;
        if (await DiscoverFastRegional(url, destination, account, token) is { } regional)
            return new[] { regional };
        if (account == null && await DiscoverFex(url, destination, token) is { } fex)
            return new[] { fex };
        if (account == null && expandModSources && await DiscoverFileCrypt(url, destination, token) is { Count: > 0 } crypt)
            return crypt;
        if (account == null && await DiscoverFileDitch(url, destination, expandModSources, token) is { } ditch)
            return new[] { ditch };
        if (account == null && await DiscoverFiledon(url, destination, token) is { } filedon)
            return new[] { filedon };
        if (account == null && expandModSources && await DiscoverHippoListing(url, destination, token) is { Count: > 0 } hippo)
            return hippo;
        if (account == null && await DiscoverFileCatalog(url, destination, token) is { } catalogFile)
            return new[] { catalogFile };
        if (account == null && expandModSources && await DiscoverFileKarelia(url, destination, token) is { } karelia)
            return new[] { karelia };
        if (await DiscoverFileFactory(url, destination, account, expandModSources, token) is { } factory)
            return new[] { factory };
        if (account == null && await DiscoverFVideoLinks(url, destination, expandModSources, token) is { Count: > 0 } fMedia)
            return fMedia;
        if (account == null && await DiscoverFiveHundred(url, destination, expandModSources, token) is { Count: > 0 } fiveHundred)
            return fiveHundred;
        if (account == null && expandModSources && await DiscoverGirlsReleased(url, destination, token) is { Count: > 0 } girlsReleased)
            return girlsReleased;
        if (account == null && expandModSources && await DiscoverGoldesel(url, destination, token) is { Count: > 0 } goldesel)
            return goldesel;
        if (account == null && expandModSources && await DiscoverGirlsWithMuscle(url, destination, token) is { } muscleGallery)
            return new[] { muscleGallery };
        if (account == null && expandModSources && await DiscoverGoogleGroupFiles(url, destination, token) is { } groupFiles)
            return new[] { groupFiles };
        if (account == null && await DiscoverGiphy(url, destination, token) is { } gif)
            return new[] { gif };
        if (await DiscoverGSignedShare(url, destination, account, token) is { } signedShare)
            return new[] { signedShare };
        if (await DiscoverGoPro(url, destination, account, expandModSources, token) is { Count: > 0 } goPro)
            return goPro;
        if ((account == null && expandModSources || DriveIndexMatchesAccount(url, account)) &&
            await DiscoverDriveIndex(url, destination, token, account) is { } driveIndex)
            return new[] { driveIndex };
        if (account == null && await DiscoverGooglePhotos(url, destination, expandModSources, token) is { } googlePhotos)
            return new[] { googlePhotos };
        if (account == null && await DiscoverGoogleGroupAttachment(url, destination, token) is { } googleGroupAttachment)
            return new[] { googleGroupAttachment };
        if (await DiscoverIssuu(url, destination, account, expandModSources, token) is { } issuu)
            return new[] { issuu };
        if (account == null && expandModSources && await DiscoverIRedirects(url, destination, token) is { Count: > 0 } iRedirects)
            return iRedirects;
        if (await DiscoverInstagram(url, destination, account, expandModSources, token) is { Count: > 0 } instagram)
            return instagram;
        if (await DiscoverImgur(url, destination, account, expandModSources, token) is { } imgur)
            return new[] { imgur };
        if (account == null && await DiscoverIEntertainment(url, destination, expandModSources, token) is { Count: > 0 } iEntertainment)
            return iEntertainment;
        if (await DiscoverIronFiles(url, destination, account, token) is { } ironFiles)
            return new[] { ironFiles };
        if (account == null && await DiscoverIFilePage(url, destination, token) is { } iFile)
            return new[] { iFile };
        if (account == null && await DiscoverIDrive(url, destination, expandModSources, token) is { } idrive)
            return new[] { idrive };
        if (await DiscoverIwara(url, destination, account, expandModSources, token) is { Count: > 0 } iwara)
            return iwara;
        if (await DiscoverIcerBox(url, destination, account, expandModSources, token) is { } icerBox)
            return new[] { icerBox };
        if (account == null && await DiscoverIcloud(url, destination, expandModSources, token) is { } iCloud)
            return new[] { iCloud };
        if (account == null && await DiscoverPhotobucket(url, destination, token) is { } photobucket)
            return new[] { photobucket };
        if (account == null && await DiscoverPicdrop(url, destination, token) is { } picdrop)
            return new[] { picdrop };
        if (await DiscoverPinterest(url, destination, account, expandModSources, token) is { } pinterest)
            return new[] { pinterest };
        if (await DiscoverPixabay(url, destination, account, token) is { } pixabay)
            return new[] { pixabay };
        if (await DiscoverPixiv(url, destination, account, expandModSources, token) is { } pixiv)
            return new[] { pixiv };
        if (account == null && await DiscoverPixivSketch(url, destination, token) is { } sketch)
            return new[] { sketch };
        if (account == null && await DiscoverHydrax(url, destination, token) is { } hydrax)
            return new[] { hydrax };
        if (account == null && await DiscoverPlaymate(url, destination, token) is { } playmate)
            return new[] { playmate };
        if (await DiscoverPlayvids(url, destination, account, token) is { } playvids)
            return new[] { playvids };
        if (await DiscoverPluralsight(url, destination, account, token) is { } plural)
            return new[] { plural };
        if (await DiscoverPobieraj(url, destination, account, token) is { } pobieraj)
            return new[] { pobieraj };
        if (account == null && await DiscoverPony(url, destination, token) is { } pony)
            return new[] { pony };
        if (await DiscoverPornCom(url, destination, account, expandModSources, token) is { Count: > 0 } pornCom)
            return pornCom;
        if (account == null && expandModSources && await DiscoverPPostLinks(url, destination, token) is { Count: > 0 } postLinks)
            return postLinks;
        if (await DiscoverPornbox(url, destination, account, token) is { } pornbox)
            return new[] { pornbox };
        if (account == null && expandModSources && await DiscoverPComics(url, destination, token) is { } comicGallery)
            return new[] { comicGallery };
        if (await DiscoverPPublished(url, destination, account, token) is { } publishedVideo)
            return new[] { publishedVideo };
        if (account == null && IsPublishedPLeaf(url) && await DiscoverPublishedPLeaf(url, destination, token) is { } pLeaf)
            return new[] { pLeaf };
        if (account == null && await DiscoverPRegionalMedia(url, destination, token) is { } pRegional)
            return new[] { pRegional };
        if (account == null && await DiscoverRaiPlay(url, destination, expandModSources, token) is { Count: > 0 } raiPlay)
            return raiPlay;
        if (account == null && await DiscoverRappers(url, destination, token) is { } rappers)
            return new[] { rappers };
        if (account == null && expandModSources && await DiscoverRComics(url, destination, token) is { } rComics)
            return new[] { rComics };
        if (account == null && expandModSources && await DiscoverPublishedPRelay(url, destination, token) is { Count: > 0 } pRelay)
            return pRelay;
        if (account == null && expandModSources && await DiscoverPRelayCollection(url, destination, token) is { Count: > 0 } pRelayCollection)
            return pRelayCollection;
        if (account == null && expandModSources && await DiscoverPropStore(url, destination, token) is { } propStore)
            return new[] { propStore };
        if (account == null && await DiscoverPromoDj(url, destination, token) is { } promoDj)
            return new[] { promoDj };
        if (account == null && expandModSources && await DiscoverPornhostCollection(url, destination, token) is { } pornhostCollection)
            return new[] { pornhostCollection };
        if (account == null && expandModSources && PPublishedProvider(url) == Pornozavr &&
            await DiscoverPornozavrEmbed(url, destination, token) is { Count: > 0 } zavrMedia)
            return zavrMedia;
        if (await DiscoverHubSource(url, destination, account, expandModSources, token) is { } hubMedia)
            return new[] { hubMedia };
        if (await DiscoverRecording(url, destination, account, token) is { } recordedClip)
            return new[] { recordedClip };
        if (expandModSources && await DiscoverRecordingProfile(url, destination, account, token) is { } recordingProfile)
            return new[] { recordingProfile };
        if (account == null && expandModSources && await DiscoverSrBox(url, destination, token) is { Count: > 0 } srBox)
            return srBox;
        if (account == null && await DiscoverSrg(url, destination, token) is { Count: > 0 } srg)
            return srg;
        if (account == null && await DiscoverStackStorage(url, destination, expandModSources, token) is { } stackShare)
            return new[] { stackShare };
        if (account == null && expandModSources && await DiscoverStayOnline(url, destination, token) is { Count: > 0 } stayOnline)
            return stayOnline;
        if (account == null && await DiscoverStern(url, destination, token) is { } stern)
            return new[] { stern };
        if (account == null && expandModSources && await DiscoverStile(url, destination, token) is { Count: > 0 } stile)
            return stile;
        if (account == null && expandModSources && await DiscoverStreamMdh(url, destination, token) is { Count: > 0 } streamMdh)
            return streamMdh;
        if (await DiscoverStreamRecorder(url, destination, account, token) is { Count: > 0 } recorder)
            return recorder;
        if (account == null && expandModSources && await DiscoverSubtitles(url, destination, token) is { } subsource)
            return new[] { subsource };
        if (account == null && await DiscoverTransferIt(url, destination, token) is { } transferIt)
            return new[] { transferIt };
        if (account == null && await DiscoverTransferNow(url, destination, token) is { } transferNow)
            return new[] { transferNow };
        if (account == null && await DiscoverTransfiles(url, destination, token) is { } transfiles)
            return new[] { transfiles };
        if (expandModSources && await DiscoverTriniLinks(url, destination, account, token) is { Count: > 0 } trini)
            return trini;
        if (await DiscoverTropicFile(url, destination, account, token) is { } tropic)
            return new[] { tropic };
        if (await DiscoverTikTok(url, destination, account, expandModSources, token) is { } tikTok)
            return tikTok;
        if (account == null && expandModSources && await DiscoverTPublication(url, destination, token) is { Count: > 0 } tPublication)
            return tPublication;
        if (account == null && await DiscoverUploaderJp(url, destination, expandModSources, token) is { } uploaderJp)
            return new[] { uploaderJp };
        if (account == null && await DiscoverUUploadFile(url, destination, token) is { } uploadFile)
            return new[] { uploadFile };
        if (account == null && await DiscoverUpPublicFile(url, destination, expandModSources, token) is { } upPublic)
            return new[] { upPublic };
        if (account == null && expandModSources && await DiscoverVidbasicMirrors(url, destination, token) is { Count: > 0 } vMirrors)
            return vMirrors;
        if (expandModSources && await DiscoverFc2Profile(url, destination, account, token) is { Count: > 0 } fc2Profile)
            return fc2Profile;
        if (Fc2Canonical(url) != null && await DiscoverFc2Video(url, destination, account, token) is { } fc2Video)
            return new[] { fc2Video };
        if (VideoBoxMovie(url) != null && await DiscoverVideoBox(url, destination, account, token) is { } videoBox)
            return new[] { videoBox };
        if (account == null && expandModSources && await DiscoverVideoFloppy(url, destination, token) is { Count: > 0 } videoFloppy)
            return videoFloppy;
        if (account == null && expandModSources && await DiscoverVEmbeddedVideos(url, destination, token) is { Count: > 0 } vEmbeds)
            return vEmbeds;
        if (expandModSources && IsVimeoPro(url) && await DiscoverVimeoPortfolio(url, destination, account, token) is { Count: > 0 } vPortfolio)
            return vPortfolio;
        if (VimeoCanonical(url) != null && await DiscoverVimeoVideo(url, destination, account, token) is { } vimeo)
            return new[] { vimeo };
        if (IsVikingSource(url) && await DiscoverVikingFile(url, destination, account, token) is { } viking)
            return new[] { viking };
        if (account == null && VimmCanonical(url) != null && await DiscoverVimm(url, destination, token) is { } vimm)
            return new[] { vimm };
        if (account == null && await DiscoverViper(url, destination, expandModSources, token) is { Count: > 0 } viper)
            return viper;
        if (account == null && expandModSources && await DiscoverViva(url, destination, token) is { Count: > 0 } viva)
            return viva;
        if (IsVipissySource(url) && await DiscoverVipissy(url, destination, account, token) is { } vipissy)
            return new[] { vipissy };
        if (IsVizReader(url) && await DiscoverVizChapter(url, destination, account, token) is { } viz)
            return new[] { viz };
        if (account == null && expandModSources && await DiscoverVkShort(url, destination, token) is { Count: > 0 } vkShort)
            return vkShort;
        if (expandModSources && await DiscoverVkList(url, destination, account, token) is { Count: > 0 } vkList)
            return vkList;
        if (VkCanonical(url) != null && await DiscoverVkMedia(url, destination, account, token) is { } vkMedia)
            return new[] { vkMedia };
        if (expandModSources && await DiscoverVoeFolder(url, destination, account, token) is { Count: > 0 } voe)
            return voe;
        if (expandModSources && await DiscoverVscoProfile(url, destination, account, token) is { Count: > 0 } vscoProfile)
            return vscoProfile;
        if (VscoCanonical(url) != null && await DiscoverVscoItem(url, destination, account, token) is { } vsco)
            return new[] { vsco };
        if (account == null && await DiscoverVSocialAsset(url, destination, token) is { } vSocial)
            return new[] { vSocial };
        if (await DiscoverWrzuta(url, destination, account, expandModSources, token) is { } wrzuta)
            return new[] { wrzuta };
        if (account == null && await DiscoverWsjVideo(url, destination, token) is { } wsj)
            return new[] { wsj };
        if (account == null && await DiscoverWunschCoupon(url, destination, token) is { } wunschCoupon)
            return new[] { wunschCoupon };
        if (await DiscoverWuShare(url, destination, account, token) is { } wuShare)
            return new[] { wuShare };
        if (await DiscoverWorldClip(url, destination, account, token) is { } worldClip)
            return new[] { worldClip };
        if (account == null && expandModSources && await DiscoverWorldStarRelays(url, destination, token) is { Count: > 0 } worldStarRelays)
            return worldStarRelays;
        if (account == null && expandModSources && await DiscoverWrdprss(url, destination, token) is { Count: > 0 } wordpressLinks)
            return wordpressLinks;
        if (await DiscoverWFormFile(url, destination, account, token) is { } wFormFile)
            return new[] { wFormFile };
        if (account == null && await DiscoverWikiGallery(url, destination, token) is { } wikiGallery)
            return new[] { wikiGallery };
        if (account == null && await DiscoverWistia(url, destination, token) is { } wistia)
            return new[] { wistia };
        if (account == null && await DiscoverWildPornstars(url, destination, expandModSources, token) is { Count: > 0 } wildVideos)
            return wildVideos;
        if (await DiscoverWMemberMedia(url, destination, account, token) is { } wMember)
            return new[] { wMember };
        if (account == null && await DiscoverPlessGallery(url, destination, token) is { } plessGallery)
            return new[] { plessGallery };
        if (account == null && await DiscoverWebtoons(url, destination, expandModSources, token) is { Count: > 0 } webtoons)
            return webtoons;
        if (await DiscoverWallpaper(url, destination, account, expandModSources, token) is { } wallpaper)
            return new[] { wallpaper };
        if (account == null && expandModSources && await DiscoverWcoEpisodes(url, destination, token) is { Count: > 0 } wEpisodes)
            return wEpisodes;
        if (IsWebShareSource(url) && await DiscoverWebShare(url, destination, account, expandModSources, token) is { } webShare)
            return new[] { webShare };
        if (account == null && await DiscoverVPublicAsset(url, destination, token) is { } vPublic)
            return new[] { vPublic };
        if (await DiscoverUMemberShare(url, destination, account, expandModSources, token) is { } uMember)
            return new[] { uMember };
        if (await DiscoverUStorage(url, destination, account, expandModSources, token) is { } uStorage)
            return new[] { uStorage };
        if (account == null && await DiscoverUflash(url, destination, token) is { } uflash)
            return new[] { uflash };
        if (await DiscoverUdemy(url, destination, account, expandModSources, token) is { } udemy)
            return new[] { udemy };
        if (account == null && await DiscoverUaFile(url, destination, token) is { } uaFile)
            return new[] { uaFile };
        if (account == null && expandModSources && await DiscoverUboachan(url, destination, token) is { } uboachan)
            return new[] { uboachan };
        if (account == null && expandModSources && await DiscoverCologneLibrary(url, destination, token) is { } cologne)
            return new[] { cologne };
        if (await DiscoverPan116(url, destination, account, token) is { } pan116)
            return new[] { pan116 };
        if (await DiscoverEighteenVr(url, destination, account, token) is { } eighteenVr)
            return new[] { eighteenVr };
        if (await DiscoverTwentyOneScene(url, destination, account, token) is { } twentyOne)
            return new[] { twentyOne };
        if (account == null && expandModSources && await DiscoverXxxBunkerRelays(url, destination, token) is { Count: > 0 } bunkerRelays)
            return bunkerRelays;
        if (expandModSources && await DiscoverXVideoCollection(url, destination, account, token) is { Count: > 0 } xVideoCollection)
            return xVideoCollection;
        if (await DiscoverXVideo(url, destination, account, token) is { } xnxx)
            return new[] { xnxx };
        if (account == null && expandModSources && await DiscoverXupFolder(url, destination, token) is { Count: > 0 } xupFolder)
            return xupFolder;
        if (account == null && await DiscoverXupFile(url, destination, token) is { } xupFile)
            return new[] { xupFile };
        if (account == null && expandModSources && await DiscoverXPornTo(url, destination, token) is { Count: > 0 } xPornTo)
            return xPornTo;
        if (account == null && await DiscoverXLinkedVideo(url, null, destination, token) is { } xLinkedVideo)
            return new[] { xLinkedVideo };
        if (await DiscoverXHamster(url, destination, account, expandModSources, token) is { Count: > 0 } xHamster)
            return xHamster;
        if (account == null && expandModSources && await DiscoverXiaoshenkeRelay(url, destination, token) is { Count: > 0 } xiaoshenkeRelays)
            return xiaoshenkeRelays;
        if (account == null && await DiscoverXiaoshenkeVideo(url, destination, token) is { } xiaoshenke)
            return new[] { xiaoshenke };
        if (account == null && await DiscoverXImageSharing(url, destination, token) is { } xImage)
            return new[] { xImage };
        if (account == null && await DiscoverXkcd(url, destination, token) is { } comic)
            return new[] { comic };
        if (await DiscoverXArt(url, destination, account, expandModSources, token) is { Count: > 0 } xArt)
            return xArt;
        if (account == null && await DiscoverXChina(url, destination, expandModSources, token) is { Count: > 0 } xChina)
            return xChina;
        if (await DiscoverXPosts(url, destination, account, expandModSources, token) is { Count: > 0 } xMedia)
            return xMedia;
        if (account == null && await DiscoverYouPic(url, destination, token) is { } youPic)
            return new[] { youPic };
        if (account == null && await DiscoverYourFileStore(url, destination, token) is { } yourFileStore)
            return new[] { yourFileStore };
        if (account == null && await DiscoverYourUpload(url, destination, token) is { } yourUpload)
            return new[] { yourUpload };
        if (account == null && expandModSources && await DiscoverYouNowChannel(url, destination, token) is { Count: > 0 } youNowChannel)
            return youNowChannel;
        if (account == null && await DiscoverYouNowReplay(url, destination, token) is { } youNowReplay)
            return new[] { youNowReplay };
        if (account == null && await DiscoverYoukuLegacy(url, destination, token) is { } youkuLegacy)
            return new[] { youkuLegacy };
        if (account == null && expandModSources && await DiscoverYandeTags(url, destination, token) is { Count: > 0 } yandeTags)
            return yandeTags;
        if (account == null && await DiscoverYandePost(url, destination, token) is { } yandePost)
            return new[] { yandePost };
        if (await DiscoverTwitch(url, destination, account, expandModSources, token) is { Count: > 0 } twitch)
            return twitch;
        if (account == null && await DiscoverAdobeTv(url, destination, token) is { } adobeTv)
            return new[] { adobeTv };
        if (account == null && expandModSources && await DiscoverTvShows(url, destination, token) is { Count: > 0 } tvShows)
            return tvShows;
        if (account == null && await DiscoverTvigle(url, destination, token) is { } tvigle)
            return new[] { tvigle };
        if (account == null && expandModSources && await DiscoverPerverPost(url, destination, token) is { Count: > 0 } perver)
            return perver;
        if (await DiscoverTurboBit(url, destination, account, expandModSources, token) is { } turboBit)
            return new[] { turboBit };
        if (await DiscoverTumblr(url, destination, account, expandModSources, token) is { } tumblr)
            return new[] { tumblr };
        if (account == null && await DiscoverTurkceSubtitle(url, destination, token) is { } turkce)
            return new[] { turkce };
        if (account == null && await DiscoverTurboImage(url, destination, expandModSources, token) is { } turboImage)
            return new[] { turboImage };
        if (await DiscoverTThirdAsset(url, destination, token, account) is { } tThirdAsset)
            return new[] { tThirdAsset };
        if (account == null && expandModSources && await DiscoverUVideoEmbeds(url, destination, token) is { Count: > 0 } uVideoEmbeds)
            return uVideoEmbeds;
        if (account == null && expandModSources && await DiscoverThinfi(url, destination, token) is { Count: > 0 } thinfi)
            return thinfi;
        if (account == null && await DiscoverThingiverse(url, destination, expandModSources, token) is { Count: > 0 } things)
            return things;
        if (expandModSources && await DiscoverThisVidCollection(url, destination, account, token) is { Count: > 0 } thisCollection)
            return thisCollection;
        if (account == null && await DiscoverTArchivePage(url, destination, expandModSources, token) is { } tArchive)
            return new[] { tArchive };
        if (account == null && await DiscoverThreeBroadcaster(url, destination, token) is { } threeMedia)
            return new[] { threeMedia };
        if (account == null && expandModSources && await DiscoverTaiwebs(url, destination, token) is { Count: > 0 } taiwebs)
            return taiwebs;
        if (account == null && await DiscoverZerofs(url, destination, token) is { } zerofs)
            return new[] { zerofs };
        if (account == null && await DiscoverZophar(url, destination, expandModSources, token) is { Count: > 0 } zophar)
            return zophar;
        if (account == null && expandModSources && await DiscoverZpaste(url, destination, token) is { Count: > 0 } zpaste)
            return zpaste;
        if (await DiscoverZevera(url, destination, account, false, token) is { } zevera)
            return new[] { zevera };
        if (account == null && await DiscoverZPublication(url, destination, token) is { } zPublication)
            return new[] { zPublication };
        if (await DiscoverZapisz(url, destination, account, false, token) is { } zapisz)
            return new[] { zapisz };
        if (await DiscoverZbigzFile(url, destination, account, token) is { } zbigz)
            return new[] { zbigz };
        if (account == null && await DiscoverZapupload(url, destination, token) is { } zapupload)
            return new[] { zapupload };
        if (account == null && expandModSources && await DiscoverZaycevArtist(url, destination, token) is { Count: > 0 } zaycevArtist)
            return zaycevArtist;
        if (account == null && await DiscoverZaycevTrack(url, destination, token) is { } zaycev)
            return new[] { zaycev };
        if (account == null && expandModSources && await DiscoverYumpuIssue(url, destination, token) is { } yumpu)
            return new[] { yumpu };
        if (await DiscoverYoutv(url, destination, account, expandModSources, token) is { } youTv)
            return new[] { youTv };
        if (IsYoutubeWeb(url) && (account == null || account.Provider == YouTube))
            return await DiscoverYoutubeNative(url, destination, expandModSources, token, account) ?? Array.Empty<Package>();
        if (account == null && await DiscoverTed(url, destination, expandModSources, token) is { Count: > 0 } ted)
            return ted;
        if (account == null && await DiscoverTf1(url, destination, token) is { } tf1)
            return new[] { tf1 };
        if (account == null && await DiscoverTFilePage(url, destination, token) is { } tFile)
            return new[] { tFile };
        if (await DiscoverTeraBox(url, destination, account, expandModSources, token) is { } teraBox)
            return new[] { teraBox };
        if (expandModSources && await DiscoverTeraShort(url, destination, account, token) is { } teraShort)
            return new[] { teraShort };
        if (await DiscoverTerabytezRedirect(url, destination, account, token) is { } teraRedirect)
            return new[] { teraRedirect };
        if (account == null && await DiscoverSwiftUpload(url, destination, expandModSources, token) is { } swift)
            return new[] { swift };
        if (account == null && await DiscoverSvt(url, destination, token) is { } svt)
            return new[] { svt };
        if (account == null && expandModSources && await DiscoverSwrLegacy(url, destination, token) is { } legacySwr)
            return new[] { legacySwr };
        if (account == null && expandModSources && await DiscoverSweetOrSxr(url, destination, token) is { Count: > 0 } publicSRelay)
            return publicSRelay;
        if (account == null && expandModSources && await DiscoverSxyPix(url, destination, token) is { } sxyPix)
            return new[] { sxyPix };
        if (await DiscoverSxyPrn(url, destination, account, expandModSources, token) is { Count: > 0 } sxyPrn)
            return sxyPrn;
        if (account == null && await DiscoverPublishedSFile(url, destination, token) is { } publishedSFile)
            return new[] { publishedSFile };
        if (await DiscoverSuicideGirls(url, destination, account, expandModSources, token) is { Count: > 0 } sg)
            return sg;
        if (await DiscoverSoundCloud(url, destination, account, expandModSources, token) is { Count: > 0 } soundCloud)
            return soundCloud;
        if (account == null && await DiscoverSoundClick(url, destination, expandModSources, token) is { } soundClick)
            return new[] { soundClick };
        if (account == null && await DiscoverSoundGasm(url, destination, token) is { } soundGasm)
            return new[] { soundGasm };
        if (account == null && await DiscoverSoundSnap(url, destination, expandModSources, token) is { } soundSnap)
            return new[] { soundSnap };
        if (await DiscoverSpankBang(url, destination, account, expandModSources, token) is { Count: > 0 } spankBang)
            return spankBang;
        if (account == null && expandModSources && await DiscoverSpaste(url, destination, token) is { Count: > 0 } spaste)
            return spaste;
        if (account == null && expandModSources && await DiscoverSpiegel(url, destination, token) is { Count: > 0 } spiegel)
            return spiegel;
        if (account == null && await DiscoverSprout(url, destination, token) is { } sprout)
            return new[] { sprout };
        if (await DiscoverSketchfab(url, destination, account, token) is { } sketchfab)
            return new[] { sketchfab };
        if (await DiscoverSlideShare(url, destination, account, expandModSources, token) is { Count: > 0 } slideshare)
            return slideshare;
        if (account == null && expandModSources && await DiscoverSlidesLive(url, destination, token) is { Count: > 0 } slidesLive)
            return slidesLive;
        if (account == null && expandModSources && await DiscoverSimpleSGallery(url, destination, token) is { } simpleGallery)
            return new[] { simpleGallery };
        if (account == null && await DiscoverSnipboard(url, destination, token) is { } snipboard)
            return new[] { snipboard };
        if (account == null && await DiscoverSoftpedia(url, destination, token) is { } softpedia)
            return new[] { softpedia };
        if (account == null && expandModSources && await DiscoverSnrl(url, destination, token) is { Count: > 0 } snrl)
            return snrl;
        if (account == null && expandModSources && await DiscoverSolarMovie(url, destination, token) is { Count: > 0 } solar)
            return solar;
        if (await DiscoverShahid(url, destination, account, token) is { } shahid)
            return new[] { shahid };
        if (await DiscoverShutterstock(url, destination, account, token) is { } stock)
            return new[] { stock };
        if (account == null && await DiscoverSimShare(url, destination, expandModSources, token) is { } simShare)
            return new[] { simShare };
        if (account == null && await DiscoverSFile(url, destination, token) is { } sFile)
            return new[] { sFile };
        if (account == null && await DiscoverSMedia(url, destination, token) is { } sMedia)
            return new[] { sMedia };
        if (account == null && expandModSources && await DiscoverSeriesRelay(url, destination, token) is { Count: > 0 } series)
            return series;
        if (account == null && await DiscoverSex3Relay(url, destination, token) is { Count: > 0 } sex3Relay)
            return sex3Relay;
        if (account == null && expandModSources && await DiscoverSexComProfile(url, destination, token) is { Count: > 0 } sexComProfile)
            return sexComProfile;
        if (account == null && expandModSources && await DiscoverSexHdGallery(url, destination, token) is { } sexHdGallery)
            return new[] { sexHdGallery };
        if (account == null && expandModSources && await DiscoverSextb(url, destination, token) is { Count: > 0 } sextb)
            return sextb;
        if (await DiscoverScribd(url, destination, account, expandModSources, token) is { } scribd)
            return new[] { scribd };
        if (await DiscoverSdilej(url, destination, account, token) is { } sdilej)
            return new[] { sdilej };
        if (await DiscoverSeedr(url, destination, account, expandModSources, token) is { Count: > 0 } seedr)
            return seedr;
        if (expandModSources && await DiscoverSendNowFolder(url, destination, account, token) is { } sendNowFolder)
            return new[] { sendNowFolder };
        if (account == null && await DiscoverSendFile(url, destination, token) is { } sendFile)
            return new[] { sendFile };
        if (account == null && await DiscoverSendGb(url, destination, token) is { } sendGb)
            return new[] { sendGb };
        if (account == null && await DiscoverSendvid(url, destination, token) is { } sendvid)
            return new[] { sendvid };
        if (account == null && await DiscoverSaint(url, destination, expandModSources, token) is { } saint)
            return new[] { saint };
        if (await DiscoverSaveTv(url, destination, account, expandModSources, token) is { } saveTv)
            return new[] { saveTv };
        if (await DiscoverSankaku(url, destination, account, expandModSources, token) is { } sankaku)
            return new[] { sankaku };
        if (account == null && expandModSources && await DiscoverSatdl(url, destination, token) is { Count: > 0 } satdl)
            return satdl;
        if (account == null && expandModSources && await DiscoverScnlog(url, destination, token) is { Count: > 0 } scnlog)
            return scnlog;
        if (await DiscoverReddit(url, destination, account, expandModSources, token) is { Count: > 0 } redditMedia)
            return redditMedia;
        if (account == null && await DiscoverRedGifs(url, destination, expandModSources, token) is { } redGifs)
            return new[] { redGifs };
        if (account == null && IsResearchGatePage(url) && await DiscoverResearchGate(url, destination, token) is { } researchDocument)
            return new[] { researchDocument };
        if (account == null && await DiscoverReverb(url, destination, expandModSources, token) is { } reverbMusic)
            return new[] { reverbMusic };
        if (account == null && await DiscoverRokfin(url, destination, token) is { } rokfinProgram)
            return new[] { rokfinProgram };
        if (await DiscoverRomCatalog(url, destination, account, token) is { } romCatalog)
            return new[] { romCatalog };
        if (account == null && await DiscoverRootz(url, destination, expandModSources, token) is { } rootzPackage)
            return new[] { rootzPackage };
        if (account == null && await DiscoverRozhlas(url, destination, token) is { Count: > 0 } rozhlasPrograms)
            return rozhlasPrograms;
        if (account == null && expandModSources && await DiscoverRPublicCollections(url, destination, token) is { Count: > 0 } rPublic)
            return rPublic;
        if (account == null && expandModSources && await DiscoverRpNetShare(url, destination, token) is { } rpnetShare)
            return new[] { rpnetShare };
        if (account == null && expandModSources && await DiscoverHoerbuch(url, destination, token) is { Count: > 0 } hoerbuch)
            return hoerbuch;
        if (account == null && await DiscoverRBroadcaster(url, destination, token) is { Count: > 0 } rBroadcaster)
            return rBroadcaster;
        if (account == null && await DiscoverPaheal(url, destination, expandModSources, token) is { } pahealPosts)
            return new[] { pahealPosts };
        if (account == null && await DiscoverRuleUs(url, destination, token) is { } ruleUs)
            return new[] { ruleUs };
        if (account == null && await DiscoverRuleXxx(url, destination, expandModSources, token) is { } ruleXxx)
            return new[] { ruleXxx };
        if (account == null && expandModSources && await DiscoverRuleVideoListing(url, destination, token) is { } ruleVideos)
            return new[] { ruleVideos };
        if (account == null && await DiscoverIImages(url, destination, expandModSources, token) is { } iImages)
            return new[] { iImages };
        if (account == null && expandModSources && await DiscoverHitomi(url, destination, token) is { } hitomi)
            return new[] { hitomi };
        if (await DiscoverHBrowserMedia(url, destination, account, token) is { } hBrowserMedia)
            return new[] { hBrowserMedia };
        if (account == null && expandModSources && await DiscoverHBrowserLinks(url, destination, token) is { Count: > 0 } hBrowserLinks)
            return hBrowserLinks;
        if (await DiscoverHitFile(url, destination, account, token) is { } hitFile)
            return new[] { hitFile };
        if (account == null && await DiscoverHighPorn(url, destination, token) is { } highPorn)
            return new[] { highPorn };
        if (await DiscoverHulkShare(url, destination, account, expandModSources, token) is { } hulkShare)
            return new[] { hulkShare };
        if (await DiscoverHighWay(url, destination, account, expandModSources, token) is { Count: > 0 } highWay)
            return highWay;
        if (account == null && await DiscoverHuaban(url, destination, expandModSources, token) is { } huaban)
            return new[] { huaban };
        if (account == null && await DiscoverAnimestigma(url, destination, expandModSources, token) is { Count: > 0 } animestigma)
            return animestigma;
        if (account == null && await DiscoverHornOxe(url, destination, expandModSources, token) is { Count: > 0 } hornOxe)
            return hornOxe;
        if (await DiscoverHyperFile(url, destination, account, token) is { } hyperFile)
            return new[] { hyperFile };
        if (account == null && await DiscoverHWebFile(url, destination, token) is { } hWebFile)
            return new[] { hWebFile };
        if (await DiscoverFoundry(url, destination, account, expandModSources, token) is { } foundry)
            return new[] { foundry };
        if (await DiscoverHypnotube(url, destination, account, token) is { } hypnotube)
            return new[] { hypnotube };
        if (account == null && await DiscoverHiDrive(url, destination, expandModSources, token) is { } hiDrive)
            return new[] { hiDrive };
        if (account == null && await DiscoverHightail(url, destination, expandModSources, token) is { } hightail)
            return new[] { hightail };
        if (await DiscoverHatfile(url, destination, account, token) is { } hatfile)
            return new[] { hatfile };
        if (account == null && expandModSources && await DiscoverHReaders(url, destination, token) is { Count: > 0 } readers)
            return readers;
        if (account == null && expandModSources && await DiscoverHideContainer(url, destination, token) is { Count: > 0 } hide)
            return hide;
        if (account == null && expandModSources && await DiscoverHubCloud(url, destination, token) is { Count: > 0 } hubCloud)
            return hubCloud;
        if (account == null && expandModSources && await DiscoverHypem(url, destination, token) is { Count: > 0 } hypem)
            return hypem;
        if (account == null && await DiscoverHotpic(url, destination, expandModSources, token) is { } hotpic)
            return new[] { hotpic };
        if (account == null && await DiscoverHMedia(url, destination, token) is { } hMedia)
            return new[] { hMedia };
        if (account == null && expandModSources && await DiscoverHMediaLinks(url, destination, token) is { Count: > 0 } hMediaLinks)
            return hMediaLinks;
        if (account == null && await DiscoverGronkhOrGx(url, destination, token) is { } gxMedia)
            return new[] { gxMedia };
        if (account == null && expandModSources && await DiscoverGtaMods(url, destination, token) is { Count: > 0 } gtaMods)
            return gtaMods;
        if (account == null && expandModSources && await DiscoverGrosFichiers(url, destination, token) is { } grosFolder)
            return new[] { grosFolder };
        if (await DiscoverGloria(url, destination, account, token) is { Count: > 0 } gloria)
            return gloria;
        if (await DiscoverGigaPeta(url, destination, account, expandModSources, token) is { } gigaPeta)
            return new[] { gigaPeta };
        if (account == null && await DiscoverGigafile(url, destination, token) is { } gigafile)
            return new[] { gigafile };
        if (account == null && await DiscoverGFormShare(url, destination, token) is { } gFormShare)
            return new[] { gFormShare };
        if (account == null && expandModSources && await DiscoverGetComics(url, destination, token) is { Count: > 0 } getComics)
            return getComics;
        if (account == null && expandModSources && await DiscoverGetTo(url, destination, token) is { Count: > 0 } getTo)
            return getTo;
        if (account == null && expandModSources && await DiscoverGenshinManga(url, destination, token) is { } genshinManga)
            return new[] { genshinManga };
        if (account == null && await DiscoverGermanMediathek(url, destination, token) is { } germanMediathek)
            return new[] { germanMediathek };
        if (account == null && await DiscoverGettr(url, destination, token) is { } gettr)
            return new[] { gettr };
        if (account == null && await DiscoverKaltura(url, destination, token) is { } kaltura)
            return new[] { kaltura };
        if (account == null && await DiscoverImgShot(url, destination, expandModSources, token) is { } imgShot)
            return new[] { imgShot };
        if (await DiscoverGelbooru(url, destination, account, expandModSources, token) is { } gelbooru)
            return new[] { gelbooru };
        if (account == null && await DiscoverGayFilesMonster(url, destination, expandModSources, token) is { Count: > 0 } gayFiles)
            return gayFiles;
        if (account == null && await DiscoverGayTube(url, destination, token) is { } gayTube)
            return new[] { gayTube };
        if (account == null && await DiscoverGameMaps(url, destination, token) is { } gameMaps)
            return new[] { gameMaps };
        if (account == null && await DiscoverGamesReveur(url, destination, token) is { } gamesReveur)
            return new[] { gamesReveur };
        if (account == null && await DiscoverGameVideos(url, destination, expandModSources, token) is { Count: > 0 } gameVideos)
            return gameVideos;
        if (await DiscoverFShare(url, destination, account, expandModSources, token) is { } fshare)
            return new[] { fshare };
        if (await DiscoverFurAffinity(url, destination, account, expandModSources, token) is { } furAffinity)
            return new[] { furAffinity };
        if (account == null && await DiscoverFinalFMedia(url, destination, expandModSources, token) is { Count: > 0 } finalFMedia)
            return finalFMedia;
        if (account == null && await DiscoverOtherFLinks(url, destination, expandModSources, token) is { Count: > 0 } otherF)
            return otherF;
        if (await DiscoverFreeDisc(url, destination, account, expandModSources, token) is { } freeDisc)
            return new[] { freeDisc };
        if (account == null && expandModSources && await DiscoverFreeTransfert(url, destination, token) is { } freeTransfer)
            return new[] { freeTransfer };
        if (account == null && expandModSources && await DiscoverFotograf(url, destination, token) is { } fotograf)
            return new[] { fotograf };
        if (await DiscoverFourShareFile(url, destination, account, token) is { } fourFile)
            return new[] { fourFile };
        if (account == null && expandModSources && await DiscoverFourShareFolders(url, destination, token) is { Count: > 0 } fourShare)
            return fourShare;
        if (await DiscoverFlyFilesGroup(url, destination, account, token) is { } fWebFile)
            return new[] { fWebFile };
        if (account == null && await DiscoverFWebVideo(url, destination, token) is { Count: > 0 } fWebVideo)
            return fWebVideo;
        if (await DiscoverFlickr(url, destination, account, expandModSources, token) is { Count: > 0 } flickr)
            return flickr;
        if (account == null && await DiscoverFireFile(url, destination, token) is { } encryptedFile)
            return new[] { encryptedFile };
        if (account == null && expandModSources && await DiscoverFireloadFolder(url, destination, token) is { } fireload)
            return new[] { fireload };
        if (account == null && await DiscoverFilester(url, destination, expandModSources, token) is { } filester)
            return new[] { filester };
        if (await DiscoverRegionalFilePage(url, destination, account, expandModSources, token) is { } regionalFilePage)
            return new[] { regionalFilePage };
        if (await DiscoverFilerNet(url, destination, account, expandModSources, token) is { } filerNet)
            return new[] { filerNet };
        if (account == null && await DiscoverFilesFm(url, destination, expandModSources, token) is { } filesFm)
            return new[] { filesFm };
        if (await DiscoverLegacyFilePage(url, destination, token, account) is { } legacyFilePage)
            return new[] { legacyFilePage };
        if (await DiscoverFileBoom(url, destination, account, token) is { } fileBoom)
            return new[] { fileBoom };
        if (await DiscoverFFilePage(url, destination, account, token) is { } publishedFile)
            return new[] { publishedFile };
        if (account == null && expandModSources && await DiscoverFile2Me(url, destination, token) is { } file2Me)
            return new[] { file2Me };
        if (account == null && expandModSources && await DiscoverFfetish(url, destination, token) is { Count: > 0 } ffetish)
            return ffetish;
        if (account == null && await DiscoverFastImages(url, destination, expandModSources, token) is { } fastImages)
            return new[] { fastImages };
        if (await DiscoverFast2Share(url, destination, account, token) is { } fast2Share)
            return new[] { fast2Share };
        if (expandModSources && await DiscoverF95Zone(url, destination, account, token) is { } f95)
            return f95;
        if (await DiscoverFacebook(url, destination, account, token) is { } facebook)
            return new[] { facebook };
        if (account == null && await DiscoverFacecast(url, destination, token) is { } facecast)
            return new[] { facecast };
        if (await DiscoverEvilAngel(url, destination, account, token) is { } evilAngel)
            return new[] { evilAngel };
        if (account == null && await DiscoverExposure(url, destination, token) is { } exposure)
            return new[] { exposure };
        if (await DiscoverExtMatrix(url, destination, account, token) is { } extMatrix)
            return new[] { extMatrix };
        if (expandModSources && account == null && await DiscoverEroVideo(url, destination, token) is { } eroVideo)
            return eroVideo;
        if (expandModSources && account == null && await DiscoverErotelki(url, destination, token) is { } erotelki)
            return erotelki;
        if (await DiscoverEsoubory(url, destination, account, token) is { } esoubory)
            return esoubory;
        if (account == null && await DiscoverEspafiles(url, destination, token) is { } espafiles)
            return new[] { espafiles };
        if (account == null && await DiscoverEtsy(url, destination, token) is { } etsy)
            return new[] { etsy };
        if (await DiscoverEpubBooks(url, destination, account, token) is { } epubBooks)
            return new[] { epubBooks };
        if (account == null && await DiscoverErome(url, destination, token) is { } erome)
            return erome;
        if (await DiscoverEroProfile(url, destination, account, token) is { } eroProfile)
            return new[] { eroProfile };
        if (await DiscoverEmload(url, destination, account, token) is { } emload)
            return new[] { emload };
        if (account == null && await DiscoverEmpflix(url, destination, token) is { } empflix)
            return new[] { empflix };
        if (await DiscoverEmuCatalog(url, destination, account, token) is { } emuCatalog)
            return new[] { emuCatalog };
        if (await DiscoverEPorner(url, destination, account, token) is { } eporner)
            return new[] { eporner };
        if (await DiscoverEdisk(url, destination, account, token) is { } edisk)
            return new[] { edisk };
        if (account == null && await DiscoverEightChan(url, destination, token) is { } eightChan)
            return new[] { eightChan };
        if (await DiscoverSeventySevenFile(url, destination, account, token) is { } seventySeven)
            return new[] { seventySeven };
        if (await DiscoverEightMuses(url, destination, token, account) is { } eightMuses)
            return new[] { eightMuses };
        if (account == null && await DiscoverEliteBabes(url, destination, token) is { } eliteBabes)
            return new[] { eliteBabes };
        if (account == null && await DiscoverEltrece(url, destination, token) is { } eltrece)
            return new[] { eltrece };
        if (account == null && await DiscoverEasyupload(url, destination, token) is { } easyupload)
            return new[] { easyupload };
        if (account == null && await DiscoverEbayPictures(url, destination, token) is { } ebayPictures)
            return new[] { ebayPictures };
        if (await DiscoverEhGallery(url, destination, account, token) is { } ehGallery)
            return new[] { ehGallery };
        if (await DiscoverDMedia(url, destination, account, token) is { } dMedia)
            return new[] { dMedia };
        if (account == null && await DiscoverDctp(url, destination, token) is { } dctp)
            return new[] { dctp };
        if (await DiscoverDdownload(url, destination, account, token) is { } ddownload)
            return new[] { ddownload };
        if (account == null && IsDebridItaliaDelivery(url) &&
            await DiscoverHttpAttachment(url, url, destination, token, IsDebridItaliaDelivery, getOnUnsupportedHead: true, allowInline: true)
                is { } debridItalia) return new[] { debridItalia };
        if (await DiscoverDataHu(url, destination, account, expandModSources, token) is { } dataHu)
            return new[] { dataHu };
        if (await DiscoverDanbooru(url, destination, account, expandModSources, token) is { } danbooru)
            return new[] { danbooru };
        if (await DiscoverDailyMotion(url, destination, account, expandModSources, token) is { } dailyMotion)
            return new[] { dailyMotion };
        if (await DiscoverCtFile(url, destination, account, token) is { } ctFile)
            return new[] { ctFile };
        if (await DiscoverCzechGallery(url, destination, account, token) is { } czech)
            return new[] { czech };
        if (account == null && await DiscoverCyberdrop(url, destination, token) is { } cyberdrop)
            return new[] { cyberdrop };
        if (account == null && await DiscoverCumcams(url, destination, token) is { } cumcams)
            return new[] { cumcams };
        if (await DiscoverCopyCase(url, destination, account, token) is { } copyCase)
            return new[] { copyCase };
        if (account == null && await DiscoverCoolRom(url, destination, token) is { } rom)
            return new[] { rom };
        if (account == null && expandModSources && await DiscoverContainerCool(url, destination, token) is { Count: > 0 } container)
            return container;
        if (account == null && await DiscoverCoub(url, destination, expandModSources, token) is { } coub)
            return new[] { coub };
        if (account == null && expandModSources && await DiscoverCracked(url, destination, token) is { Count: > 0 } cracked)
            return cracked;
        if (account == null && expandModSources && await DiscoverCript(url, destination, token) is { Count: > 0 } cript)
            return cript;
        if (account == null && expandModSources && await DiscoverCoreNews(url, destination, token) is { Count: > 0 } coreNews)
            return coreNews;
        if (account == null && expandModSources && await DiscoverComicWalker(url, destination, token) is { Count: > 0 } comics)
            return comics;
        if (account == null && expandModSources && await DiscoverPublicLinkList(url, destination, token) is { Count: > 0 } linkList)
            return linkList;
        if (account == null && expandModSources && await DiscoverCdVs(url, destination, token) is { } cdVs)
            return cdVs;
        if (account == null && await DiscoverCehennem(url, destination, token) is { } cehennem)
            return new[] { cehennem };
        if (account == null && await DiscoverBundestag(url, destination, token) is { } bundestag)
            return new[] { bundestag };
        if (account == null && await DiscoverBunkr(url, destination, token) is { } bunkr)
            return new[] { bunkr };
        if (account == null && await DiscoverBuzzheavier(url, destination, token) is { } buzzheavier)
            return new[] { buzzheavier };
        if (account == null && await DiscoverByse(url, destination, token) is { } byse)
            return new[] { byse };
        if (account == null && await DiscoverCadooz(url, destination, token) is { } cadooz)
            return new[] { cadooz };
        if (account == null && await DiscoverChip(url, destination, token) is { } chip)
            return new[] { chip };
        if (account == null && await DiscoverChauThanh(url, destination, token) is { } chauThanh)
            return new[] { chauThanh };
        if (await DiscoverChomikuj(url, destination, account, token) is { } chomikuj)
            return new[] { chomikuj };
        if (await DiscoverCloudGenic(url, destination, account, token) is { } cloudGenic)
            return new[] { cloudGenic };
        if (account == null && await DiscoverCloudFam(url, destination, token) is { } cloudFam)
            return new[] { cloudFam };
        if (account == null && await DiscoverOneAndOneCloud(url, destination, token) is { } oneAndOne)
            return new[] { oneAndOne };
        if (account == null && await DiscoverMailCloud(url, destination, token) is { } mailCloud)
            return new[] { mailCloud };
        if (account == null && await DiscoverCloudup(url, destination, token) is { } cloudup)
            return new[] { cloudup };
        if (account == null && await DiscoverClyp(url, destination, token) is { } clyp)
            return new[] { clyp };
        if (account == null && await DiscoverCnet(url, destination, token) is { } cnet)
            return new[] { cnet };
        if (account == null && await DiscoverAtv(url, destination, token) is { } atv)
            return new[] { atv };
        if (await DiscoverMemberMedia(url, destination, account, token) is { } memberMedia)
            return new[] { memberMedia };
        if (account == null && await DiscoverAvVideo(url, destination, token) is { } avVideo)
            return new[] { avVideo };
        if (expandModSources && await DiscoverAvxRelease(url, destination, account, token) is { } avxRelease)
            return avxRelease;
        if (account == null && await DiscoverBandcamp(url, destination, token, allowBrowser: expandModSources) is { } bandcamp)
            return bandcamp;
        if (expandModSources && account == null && await DiscoverBadJojo(url, destination, token) is { } badJojo)
            return badJojo;
        if (account == null && await DiscoverBbUpload(url, destination, token) is { } bbUpload)
            return new[] { bbUpload };
        if (expandModSources && account == null && await DiscoverBbcSeries(url, destination, token) is { } bbcSeries)
            return bbcSeries;
        if (account == null && await DiscoverBbc(url, destination, token) is { } bbc)
            return new[] { bbc };
        if ((account == null || account.Provider == Bdsmlr) &&
            await DiscoverBdsmlr(url, destination, token, account, expandDestinations: expandModSources) is { } bdsmlr)
            return new[] { bdsmlr };
        if (await DiscoverBentBox(url, destination, account, token) is { } bentBox)
            return new[] { bentBox };
        if (account == null && await DiscoverBeeg(url, destination, token) is { } beeg)
            return new[] { beeg };
        if (account == null && await DiscoverBilibili(url, destination, token) is { } bilibili)
            return new[] { bilibili };
        if (account == null && await DiscoverBibelTv(url, destination, token) is { } bibelTv)
            return new[] { bibelTv };
        if (account == null && await DiscoverBitChute(url, destination, token) is { } bitChute)
            return new[] { bitChute };
        if (account == null && await DiscoverBlockFile(url, destination, token) is { } blockFile)
            return new[] { blockFile };
        if (account == null && await DiscoverBooru(url, destination, token) is { } booru)
            return new[] { booru };
        if (await DiscoverMegaShare(url, destination, account, token) is { } mega)
            return new[] { mega };
        if (await DiscoverDropboxAccount(url, destination, account, token) is { } dropboxAccount)
            return new[] { dropboxAccount };
        if (account == null && await DiscoverDropboxFile(url, destination, token) is { } dropbox)
            return new[] { dropbox };
        if (account == null && await DiscoverSourceForgeFile(url, destination, token) is { } sourceForge)
            return new[] { sourceForge };
        if (account == null && await DiscoverSourceForgeListing(url, destination, token) is { } sourceForgeListing)
            return new[] { sourceForgeListing };
        if (await DiscoverGenericShareFolder(url, destination, account, expandModSources, token) is { } shareFolder)
            return new[] { shareFolder };
        if (account == null && expandModSources && IsNativeContainer(url))
            return await DiscoverNativeContainer(url, destination, token);
        if (account == null && await DiscoverHds(url, destination, token) is { } hds)
            return new[] { hds };
        if (account == null && await DiscoverHlsFile(url, destination, token) is { } hls)
            return new[] { hls };
        if (account == null && await DiscoverDashFile(url, destination, token) is { } dash)
            return new[] { dash };
        if (await DiscoverCommonsCategory(url, destination, token) is { } commonsCategory)
            return new[] { commonsCategory };
        if (await DiscoverWikipediaMedia(url, destination, token) is { } wikipediaMedia)
            return new[] { wikipediaMedia };

        if (account == null && expandModSources && IsDebridPublicLink(url) && url.AbsolutePath.EndsWith("/", StringComparison.Ordinal) &&
            await TryPublicDirectory(url, destination, token) is { } directoryIndex)
            return new[] { directoryIndex };

        if (account == null) await CheckHistoricalDownloadLink(url, token);
        if (IsWeb(url) && !IsHost(url, GoFile) &&
            PostimagesPage(url) is not { Success: true } && !IsCccEvent(url) && CommonsFileTitle(url) == null)
        {
            if (account == null && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 &&
                !IsHost(url, "dropbox.com") && !IsPixeldrainLink(url) &&
                url.Host is not ("sourceforge.net" or "www.sourceforge.net"))
            {
                string name = Uri.UnescapeDataString(url.Segments.Last().Trim('/'));
                if ((FileNames.Category(name) != FileCategory.Other ||
                     FileNames.Extension(name).ToLowerInvariant() is ".exe" or ".bin" or ".iso" or ".dmg") &&
                    await DiscoverHttpAttachment(url, url, destination, token) is { } attachment)
                    return new[] { attachment };
            }
        }
        return new[] { await Discover(url, destination, account, token, options) };
    }

    public async Task<Package> Discover(Uri url, string destination, SavedAccount account, CancellationToken token, ArchiveOrgSettings archiveOptions = null)
    {
        var package = new Package { Source = url, Name = url.Host, Destination = destination, Account = account };
        string[] parts = url.AbsolutePath.Trim('/').Split('/');
        if (url.Scheme == Uri.UriSchemeFtp)
        {
            await DiscoverFtp(package, url, token);
        }
        else if (IsHost(url, Archive) && parts.Length >= 2 && (parts[0] == "details" || parts[0] == "download"))
        {
            var json = await GetJson(new Uri(ArchiveOrigin, "metadata/" + parts[1]), token);
            ReadArchive(package, json, Uri.UnescapeDataString(parts[1]), parts.Length > 2 ? Uri.UnescapeDataString(string.Join("/", parts.Skip(2))) : "", archiveOptions);
        }
        else if (IsHost(url, GoFile) && parts.Length == 2 && parts[0] == "d")
        {
            await DiscoverGoFile(package, parts[1], account, token);
        }
        else if (PostimagesPage(url) is { Success: true } postimages)
        {
            await DiscoverPostimages(package, postimages, token);
        }
        else if (IsCccEvent(url))
        {
            await DiscoverCccEvent(package, token);
        }
        else if (CommonsFileTitle(url) is string title)
        {
            await DiscoverCommonsFile(package, title, token);
        }
        else
        {
            await DiscoverWeb(package, url, token);
        }

        token.ThrowIfCancellationRequested();
        if (package.Files.Count == 0) throw new InvalidDataException("No downloadable files were found.");
        return package;
    }

    internal static void ReadArchive(Package package, Dictionary<string, object> json, string identifier, string selection,
        ArchiveOrgSettings options = null)
    {
        options ??= new ArchiveOrgSettings();
        package.Name = Get(Map(json, "metadata"), "title") ?? identifier;
        if (!json.TryGetValue("files", out object entries) || entries is not System.Collections.IEnumerable files) return;

        var selectedTypes = new HashSet<ArchiveFileType>(options.FileTypes ?? new List<ArchiveFileType>());
        var candidates = new List<(string Path, DownloadFile File)>();
        foreach (var row in files.OfType<Dictionary<string, object>>())
        {
            string path = WebUtility.HtmlDecode(Get(row, "name"));
            if (string.IsNullOrEmpty(path) || IsArchiveFlagSet(Get(row, "old_version"))) continue;
            string[] segments = path.Split('/');
            if (segments.Any(segment => !IsArchiveFileSegment(segment))) continue;
            var url = new Uri(ArchiveOrigin, "download/" + Uri.EscapeDataString(identifier) + "/" +
                string.Join("/", segments.Select(Uri.EscapeDataString)));
            ArchiveFileType? type = ClassifyArchiveFile(row, path);
            bool metadata = type is ArchiveFileType.Metadata or ArchiveFileType.Torrent ||
                segments.Length == 1 && new[] { "_files.xml", "_meta.xml", "_reviews.xml", "_meta.sqlite" }
                    .Any(suffix => path.Equals(identifier + suffix, StringComparison.OrdinalIgnoreCase));
            bool requiresAccount = IsArchiveFlagSet(Get(row, "private"));
            candidates.Add((path, new DownloadFile
            {
                Name = segments.Last(), Url = url, Size = Number(row, "size"), Category = FileNames.Category(path, metadata),
                RelativeFolder = string.Join(Path.DirectorySeparatorChar.ToString(), segments.Take(segments.Length - 1).Select(FileNames.Safe)),
                Checksum = Get(row, "sha1") ?? Get(row, "md5"), RequiresAccount = requiresAccount,
                ArchiveAccountName = requiresAccount && package.Account?.Provider == Archive ? package.Account.Name : null,
                DisabledByCrawler = type.HasValue && selectedTypes.Count > 0 && !selectedTypes.Contains(type.Value)
            }));
        }

        if (!string.IsNullOrEmpty(selection))
        {
            var exactFile = candidates.FirstOrDefault(entry => entry.Path.Equals(selection, StringComparison.Ordinal)).File;
            if (exactFile != null)
            {
                exactFile.DisabledByCrawler = false;
                if (options.FlattenSingleFile) exactFile.RelativeFolder = null;
                package.Files.Add(exactFile);
                return;
            }

            string folder = selection.TrimEnd('/') + "/";
            var matches = candidates.Where(entry => entry.Path.StartsWith(folder, StringComparison.Ordinal)).ToArray();
            if (matches.Length > 0)
            {
                package.Files.AddRange(matches.Select(entry => entry.File)
                    .Where(file => !options.SkipDeselectedTypes || !file.DisabledByCrawler));
                return;
            }
        }

        if (selection.Length == 0 || !options.MissingPathIsOffline)
            package.Files.AddRange(candidates.Select(entry => entry.File)
                .Where(file => !options.SkipDeselectedTypes || !file.DisabledByCrawler));

        if (selection.Length > 0)
        {
            string name = selection.TrimEnd('/').Split('/').Last();
            package.Files.Add(new DownloadFile
            {
                Name = name, Url = package.Source, Category = FileNames.Category(name), Offline = true,
                Error = "Archive.org did not list this file or folder."
            });
        }
    }

    private static bool IsArchiveFlagSet(string flag) =>
        flag == "1" || string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);

    private static ArchiveFileType? ClassifyArchiveFile(Dictionary<string, object> row, string path)
    {
        string source = Get(row, "source")?.ToLowerInvariant();
        string format = Get(row, "format");
        if (string.Equals(format, "Thumbnail", StringComparison.OrdinalIgnoreCase)) return ArchiveFileType.Thumbnail;
        if (string.Equals(format, "Metadata", StringComparison.OrdinalIgnoreCase)) return ArchiveFileType.Metadata;

        return source switch
        {
            "metadata" => path.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) ? ArchiveFileType.Torrent : ArchiveFileType.Metadata,
            "original" => path.EndsWith("__ia_thumb.jpg", StringComparison.OrdinalIgnoreCase) ? ArchiveFileType.Thumbnail : ArchiveFileType.Original,
            "derivative" when format == "Columbia Peaks" => ArchiveFileType.Peaks,
            "derivative" when format == "Spectrogram" => ArchiveFileType.Spectrogram,
            "derivative" when Regex.IsMatch(path, @"\.(png|jpg)$", RegexOptions.IgnoreCase) &&
                Regex.IsMatch(Get(row, "original") ?? "", @"\.(mp3|ogg|flac|mp4|mkv|wav|opus)$", RegexOptions.IgnoreCase) => ArchiveFileType.Cover,
            "derivative" => ArchiveFileType.Derivative,
            _ => null
        };
    }

    private async Task<Package> DiscoverHttpAttachment(Uri source, Uri address, string destination, CancellationToken token,
        Predicate<Uri> validateAddress = null, bool getOnUnsupportedHead = false,
        Dictionary<string, string> savedHeaders = null, bool preferGet = false, bool allowCredentials = false, bool allowInline = false)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (!HasHttpSpacing(address)) probe.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            Action<HttpRequestMessage, Uri> configure = (request, uri) =>
            {
                if (validateAddress != null && !validateAddress(uri))
                    throw new InvalidDataException("The attachment redirected outside the download service.");
                if (savedHeaders != null) ApplySavedHttpHeaders(request, uri, address, savedHeaders, allowCredentials);
            };
            using var initial = await GetFollowing(address, probe.Token, configure, preferGet ? HttpMethod.Get : HttpMethod.Head);
            using var get = !preferGet && getOnUnsupportedHead && initial.StatusCode is (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
                ? await GetFollowing(address, probe.Token, configure) : null;
            var response = get ?? initial;
            var headers = response.Content?.Headers;
            var disposition = headers?.ContentDisposition;
            bool attachment = string.Equals(disposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase);
            bool inline = allowInline && string.Equals(disposition?.DispositionType, "inline", StringComparison.OrdinalIgnoreCase) &&
                headers.ContentType?.MediaType != null && headers.ContentType.MediaType is not ("text/html" or "application/xhtml+xml");
            if (!response.IsSuccessStatusCode || response.RequestMessage.RequestUri.Scheme != Uri.UriSchemeHttps ||
                !attachment && !inline)
                return null;

            string name = disposition.FileNameStar ?? disposition.FileName?.Trim('"') ??
                Uri.UnescapeDataString(address.Segments.Last().Trim('/'));
            var package = new Package { Source = source, Destination = destination };
            AddDirect(package, address, name, headers.ContentLength);
            return package;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    private static string AttributeValue(Match match) => WebUtility.HtmlDecode(match.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value);
    private static string ReadHtmlAttribute(string attributes, string name) =>
        Regex.Match(attributes, @"\s" + name + @"\s*=\s*(?:""([^""]*)""|'([^']*)')",
            RegexOptions.IgnoreCase).Groups.Cast<Group>().Skip(1).FirstOrDefault(group => group.Success)?.Value ?? "";

    private static bool IsWeb(Uri uri) => uri.Scheme is "http" or "https";

    private static void AddDirect(Package package, Uri url, string name, long? size)
    {
        package.Name = string.IsNullOrWhiteSpace(name) ? url.Host : name;
        package.Files.Add(new DownloadFile { Name = package.Name, Url = url, Size = size, Category = FileNames.Category(package.Name) });
    }

    private async Task DiscoverGoFile(Package package, string id, SavedAccount account, CancellationToken token)
    {
        if (account?.Provider != GoFile || !account.Enabled) account = null;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            string credential = await GoFileToken(account, token);
            await ReadGoFileFolder(package, id, "", credential, visited, token);
            if (account != null)
            {
                foreach (var file in package.Files) file.GoFileAccountName = account.Name;
                package.SetAccountStatus(AccountState.Connected);
            }
        }
        catch (Exception ex) when (account != null && ex is HttpRequestException or TimeoutException or InvalidDataException or CryptographicException or FormatException)
        {
            package.SetAccountStatus(AccountState.Attention, $"GoFile could not list files with the saved account. {DescribeAccountRequestError(ex)} Trying as a guest.");
            package.Files.Clear();
            visited.Clear();
            await ReadGoFileFolder(package, id, "", await GoFileToken(null, token), visited, token);
        }
    }

    private const int GoFileFolderPageSize = 100;

    private async Task ReadGoFileFolder(Package package, string id, string relativeFolder, string credential,
        HashSet<string> visited, CancellationToken token, string fileId = null, string protectedPasswordHash = null,
        bool includeSubfolders = true)
    {
        if (!visited.Add(id)) return;
        var seenChildren = new HashSet<string>(StringComparer.Ordinal);
        long? reportedChildCount = null;
        string passwordHash = protectedPasswordHash == null ? null : SavedAccount.ReadProtectedValue(protectedPasswordHash);
        bool prompted = false;
        for (int page = 1; ; page++)
        {
            var data = await GoFileContents(id, page, credential, passwordHash, token);
            if (Get(data, "passwordStatus") is "passwordRequired" or "passwordWrong")
            {
                if (prompted || RequestGoFilePassword == null)
                    throw new GoFilePasswordException("GoFile requires the correct share password.");
                string password = await RequestGoFilePassword(package.Name ?? "GoFile share", token);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(password)) throw new GoFilePasswordException("No GoFile share password was entered.");
                using var hash = SHA256.Create();
                passwordHash = Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(password)));
                protectedPasswordHash = SavedAccount.ProtectValue(passwordHash);
                prompted = true;
                data = await GoFileContents(id, page, credential, passwordHash, token);
                if (Get(data, "passwordStatus") is "passwordRequired" or "passwordWrong")
                    throw new GoFilePasswordException("GoFile rejected the share password.");
            }
            if (page == 1 && relativeFolder.Length == 0) package.Name = Get(data, "name") ?? id;
            if (Get(data, "type") == "file")
            {
                if (fileId == null || Get(data, "id") == fileId)
                    AddGoFile(package, id, relativeFolder, data, protectedPasswordHash);
                break;
            }
            var children = Map(data, "children");
            if (children == null || children.Count == 0) break;
            int previousCount = seenChildren.Count;
            foreach (var child in children.Values.OfType<Dictionary<string, object>>())
            {
                string childId = Get(child, "id");
                if (string.IsNullOrEmpty(childId) || !seenChildren.Add(childId)) continue;
                string name = Get(child, "name");
                if (string.IsNullOrEmpty(name)) continue;
                if (Get(child, "type") == "folder")
                {
                    if (!includeSubfolders || fileId != null) continue;
                    await ReadGoFileFolder(package, childId, Path.Combine(relativeFolder, FileNames.Safe(name)), credential,
                        visited, token, protectedPasswordHash: protectedPasswordHash);
                }
                else if (fileId == null || childId == fileId)
                {
                    int previousFiles = package.Files.Count;
                    AddGoFile(package, id, relativeFolder, child, protectedPasswordHash);
                    if (fileId != null && package.Files.Count > previousFiles) return;
                }
            }
            if (seenChildren.Count == previousCount) break;
            if (Number(data, "childrenCount") is long count && count >= 0)
                reportedChildCount = count;
            if (reportedChildCount is long total)
            {
                if (seenChildren.Count >= total) break;
            }
            else if (children.Count < GoFileFolderPageSize) break;
        }
    }

    private static void AddGoFile(Package package, string folderId, string relativeFolder, Dictionary<string, object> row,
        string protectedPasswordHash)
    {
        string name = Get(row, "name");
        string fileId = Get(row, "id");
        if (string.IsNullOrEmpty(name) || !Uri.TryCreate(Get(row, "link"), UriKind.Absolute, out Uri link) || !IsTrustedGoFile(link)) return;
        if (protectedPasswordHash != null && !IsGoFileId(fileId)) return;
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = link, GoFileFolder = new Uri("https://gofile.io/d/" + Uri.EscapeDataString(folderId)),
            Size = Number(row, "size"), Checksum = ReadHexDigest(row, "md5", 32),
            RelativeFolder = relativeFolder, Category = FileNames.Category(name),
            GoFileAccess = IsGoFileId(folderId) && IsGoFileId(fileId)
                ? new GoFileShareAccess(folderId, fileId, protectedPasswordHash)
                : null
        });
    }

    private async Task<Dictionary<string, object>> GoFileContents(string id, int page, string credential, string passwordHash,
        CancellationToken token)
    {
        string address = "https://api.gofile.io/contents/" + Uri.EscapeDataString(id) +
            "?page=" + page + "&pageSize=" + GoFileFolderPageSize;
        if (passwordHash != null) address += "&password=" + Uri.EscapeDataString(passwordHash);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        SetGoFileHeaders(request, credential);
        return await SendGoFile(request, token);
    }

    private async Task<string> GoFileToken(SavedAccount account, CancellationToken token)
    {
        if (account != null) return account.Secret();
        await guestLock.WaitAsync(token);
        try
        {
            if (!string.IsNullOrEmpty(guestToken)) return guestToken;
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.gofile.io/accounts");
            SetGoFileHeaders(request, "");
            var data = await SendGoFile(request, token);
            guestToken = Get(data, "token") ?? throw new InvalidDataException("GoFile did not provide a guest session.");
            return guestToken;
        }
        finally { guestLock.Release(); }
    }

    private async Task<Dictionary<string, object>> SendGoFile(HttpRequestMessage request, CancellationToken token)
    {
        using var response = await SendForHeaders(request, token);
        var json = Parse(await ReadText(response.Content, token));
        string status = Get(json, "status");
        if (!response.IsSuccessStatusCode || status != "ok") throw new InvalidDataException("GoFile could not list this folder (" + (status ?? "unknown status") + ").");
        return Map(json, "data") ?? throw new InvalidDataException("GoFile did not provide a file listing.");
    }

    private static void SetGoFileHeaders(HttpRequestMessage request, string credential)
    {
        const string siteKey = "12af056dacea0b";
        long slot = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 14400;
        request.Headers.UserAgent.ParseAdd(GoFileAgent);
        request.Headers.Referrer = new Uri("https://gofile.io/");
        request.Headers.AcceptLanguage.ParseAdd("en-US");
        request.Headers.TryAddWithoutValidation("X-BL", "en-US");
        request.Headers.TryAddWithoutValidation("Origin", "https://gofile.io");
        using var sha = SHA256.Create();
        string fingerprint = $"{GoFileAgent}::en-US::{credential}::{slot}::{siteKey}";
        request.Headers.TryAddWithoutValidation("X-Website-Token", Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(fingerprint))));
        if (credential.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
    }

    private static bool IsTrustedGoFile(Uri url) => url.Scheme == "https" && url.IsDefaultPort &&
        url.UserInfo.Length == 0 && IsHost(url, GoFile);

    private async Task<ArchiveSession> ArchiveAccount(SavedAccount account, CancellationToken token, bool checkAgain = false,
        ArchiveSession rejected = null)
    {
        await archiveLock.WaitAsync(token);
        try
        {
            string accountName = account.Name;
            string protectedSecret = account.ProtectedSecret;
            if (archiveSession?.Account == account)
            {
                if (!checkAgain && archiveSession != rejected && archiveSession.ProtectedSecret == protectedSecret &&
                    string.Equals(archiveSession.AccountName, accountName, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(archiveSession.Cookies.GetCookies(ArchiveOrigin)["logged-in-sig"]?.Value))
                    return archiveSession;
                archiveSession = null;
            }

            var pageUrl = new Uri(ArchiveOrigin, "login");
            var csrfUrl = new Uri(ArchiveOrigin, "services/csrf-token");
            var loginUrl = new Uri(ArchiveOrigin, "services/account/login/");
            var cookies = new CookieContainer();
            string credential = SavedAccount.ReadProtectedValue(protectedSecret);
            if (ImportArchiveSession(cookies, credential, accountName))
            {
                await VerifyArchiveSession(cookies, token);
                return archiveSession = new ArchiveSession(account, accountName, protectedSecret, cookies);
            }

            using (var page = new HttpRequestMessage(HttpMethod.Get, pageUrl))
            using (var pageResponse = await SendArchiveRequest(page, cookies, token))
            {
                if (!pageResponse.IsSuccessStatusCode)
                    throw ArchiveLoginHttpError(pageResponse, "opening the sign-in page");
            }

            string csrfToken;
            using (var csrf = new HttpRequestMessage(HttpMethod.Get, csrfUrl))
            {
                csrf.Headers.Referrer = pageUrl;
                csrf.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var csrfResponse = await SendArchiveRequest(csrf, cookies, token);
                if (!csrfResponse.IsSuccessStatusCode)
                    throw ArchiveLoginHttpError(csrfResponse, "requesting the sign-in token");
                var csrfResult = await ReadArchiveLoginResult(csrfResponse, token);
                csrfToken = Get(Map(csrfResult, "value"), "token");
                if (string.IsNullOrWhiteSpace(csrfToken))
                    throw new InvalidDataException("Archive.org did not supply the security token required to sign in.");
            }

            using var login = new HttpRequestMessage(HttpMethod.Post, loginUrl);
            login.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            login.Headers.ExpectContinue = false;
            login.Headers.Referrer = pageUrl;
            login.Headers.TryAddWithoutValidation("Origin", ArchiveOrigin.GetLeftPart(UriPartial.Authority));
            login.Headers.TryAddWithoutValidation("X-CSRF-Token", csrfToken);
            login.Content = new StringContent(new JavaScriptSerializer().Serialize(new
            {
                username = accountName,
                password = credential,
                remember = "true",
                t = csrfToken
            }), Encoding.UTF8, "application/json");
            login.Content.Headers.ContentType.CharSet = null;

            using var response = await SendArchiveRequest(login, cookies, token);
            if ((int)response.StatusCode is >= 300 and < 400 or 429 or >= 500)
                throw ArchiveLoginHttpError(response, "signing in");

            var result = await ReadArchiveLoginResult(response, token);
            if (!response.IsSuccessStatusCode ||
                result?.TryGetValue("success", out object success) != true || success is not true)
            {
                var values = Map(result, "values");
                throw ArchiveLoginFailure(response, Get(values, "reason") ?? Get(result, "value"), Get(result, "error"));
            }
            if (string.IsNullOrEmpty(cookies.GetCookies(ArchiveOrigin)["logged-in-sig"]?.Value))
                throw new InvalidDataException("Archive.org accepted the sign-in but did not supply its sign-in cookie.");

            await VerifyArchiveSession(cookies, token);
            archiveSession = new ArchiveSession(account, accountName, protectedSecret, cookies);
            return archiveSession;
        }
        finally { archiveLock.Release(); }
    }

    private static bool ImportArchiveSession(CookieContainer cookies, string credential, string accountName)
    {
        if (credential == null) return false;
        string header = credential.Trim();
        bool headerPrefix = header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase);
        if (headerPrefix) header = header.Substring("Cookie:".Length).TrimStart();
        if (!headerPrefix && !header.Contains("logged-in-user=") && !header.Contains("logged-in-sig="))
            return false;
        if (header.Length is 0 or > 4096 || !SavedCookiePairs.IsMatch(header))
            throw new InvalidDataException("Enter a valid Archive.org browser cookie.");
        var session = header.Split(';').Select(pair => pair.Trim().Split(new[] { '=' }, 2))
            .Where(pair => pair[0] is "logged-in-user" or "logged-in-sig").ToArray();
        var users = session.Where(pair => pair[0] == "logged-in-user").ToArray();
        var signatures = session.Where(pair => pair[0] == "logged-in-sig").ToArray();
        if (users.Length != 1 || signatures.Length != 1 || signatures[0][1].Trim('"').Length == 0 ||
            !string.Equals(Uri.UnescapeDataString(users[0][1].Trim('"')), accountName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Archive.org cookie needs both sign-in values for this email address.");
        foreach (var pair in session)
            cookies.Add(new Cookie(pair[0], pair[1], "/", ".archive.org") { Secure = true });
        return true;
    }

    private async Task VerifyArchiveSession(CookieContainer cookies, CancellationToken token)
    {
        using var verify = new HttpRequestMessage(HttpMethod.Get, new Uri(ArchiveOrigin, "services/user.php?op=whoami"));
        verify.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendArchiveRequest(verify, cookies, token);
        if (!response.IsSuccessStatusCode)
            throw ArchiveLoginHttpError(response, "verifying the session");
        var verification = await ReadArchiveLoginResult(response, token);
        if (verification?.TryGetValue("success", out object verified) != true || verified is not true)
            throw new InvalidDataException("Archive.org could not verify the sign-in session.");
    }

    private async Task<HttpResponseMessage> GetArchiveSignedIn(Uri uri, SavedAccount account, CancellationToken token,
        Action<HttpRequestMessage, Uri> headers = null)
    {
        var session = await ArchiveAccount(account, token);
        var response = await Send(session);
        var rejectedAt = response.RequestMessage?.RequestUri;
        if (response.StatusCode != HttpStatusCode.Unauthorized || rejectedAt?.Scheme != Uri.UriSchemeHttps ||
            !rejectedAt.IsDefaultPort || rejectedAt.UserInfo.Length != 0 || !IsHost(rejectedAt, Archive) ||
            string.IsNullOrEmpty(session.Cookies.GetCookies(rejectedAt)["logged-in-sig"]?.Value))
            return response;

        response.Dispose();
        var refreshed = await ArchiveAccount(account, token, rejected: session);
        return await Send(refreshed);

        Task<HttpResponseMessage> Send(ArchiveSession current) => GetFollowing(uri, token, (request, address) =>
        {
            headers?.Invoke(request, address);
            AddArchiveCookies(request, address, current);
        });
    }

    private static async Task<Dictionary<string, object>> ReadArchiveLoginResult(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content == null) return null;
        string body = await ReadText(response.Content, token);
        if (!body.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
        try { return Parse(body); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
    }

    private async Task<HttpResponseMessage> SendArchiveRequest(HttpRequestMessage request, CookieContainer cookies, CancellationToken token)
    {
        string header = cookies.GetCookieHeader(request.RequestUri);
        if (header.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", header);
        var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (string value in values)
            {
                try { cookies.SetCookies(request.RequestUri, value); }
                catch (CookieException)
                {
                    response.Dispose();
                    throw new InvalidDataException("Archive.org returned a cookie that Download Manager could not read.");
                }
            }
        }
        return response;
    }

    private static InvalidDataException ArchiveLoginFailure(HttpResponseMessage response, string reason, string error) =>
        reason?.ToLowerInvariant() switch
        {
            "account_not_found" => new InvalidDataException("Archive.org could not find an account with this email address."),
            "account_bad_password" => new InvalidDataException("Archive.org rejected the password for this account."),
            "bad_login" => new InvalidDataException("Archive.org rejected the email address or password."),
            "account_locked" or "account_disabled" or "account_suspended" =>
                new InvalidDataException("Archive.org reported that access to this account is restricted. Sign in on Archive.org to review it."),
            "account_unverified" or "account_not_verified" or "account_max_unverified" =>
                new InvalidDataException("Archive.org requires account verification. Sign in on Archive.org to review it."),
            _ when error?.IndexOf("csrf", StringComparison.OrdinalIgnoreCase) >= 0 =>
                new InvalidDataException("Archive.org rejected the sign-in security token. Check the account again to request a fresh token."),
            _ when error != null && Regex.IsMatch(error, @"invalid (username|password|credentials)|incorrect password|wrong password", RegexOptions.IgnoreCase) =>
                new InvalidDataException("Archive.org rejected the email address or password."),
            _ => !response.IsSuccessStatusCode
                ? ArchiveLoginHttpError(response, "signing in")
                : new InvalidDataException("Archive.org did not create a sign-in session or return a recognized reason. Check sign-in on Archive.org in your browser.")
        };

    private static InvalidDataException ArchiveLoginHttpError(HttpResponseMessage response, string step)
    {
        int status = (int)response.StatusCode;
        return new InvalidDataException(status switch
        {
            >= 300 and < 400 => $"Archive.org redirected the request while {step} (HTTP {status}).",
            401 => $"Archive.org returned HTTP 401 while {step}. The request was unauthorized.",
            403 => $"Archive.org returned HTTP 403 while {step}. The site blocked the request.",
            429 => "Archive.org returned HTTP 429. Wait before checking again.",
            >= 500 => $"Archive.org returned a server error (HTTP {status}) while {step}.",
            _ => $"Archive.org returned HTTP {status} while {step}."
        });
    }

    private sealed record ArchiveSession(SavedAccount Account, string AccountName, string ProtectedSecret, CookieContainer Cookies);

    internal async Task CheckAccount(SavedAccount account, CancellationToken token)
    {
        if (IsPaidCaptchaService(account.Provider))
            throw new InvalidDataException("Paid CAPTCHA services have been removed. Complete site verification in your browser.");
        if (account.Provider == Archive) await ArchiveAccount(account, token, checkAgain: true);
        else if (account.Provider == GoFile)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.gofile.io/accounts/website");
            SetGoFileHeaders(request, account.Secret());
            await SendGoFile(request, token);
        }
        else if (account.Provider == Pixeldrain) await CheckPixeldrainAccount(account, token);
        else if (account.Provider == ArdMediathek)
            await CheckArdMediathekAccount(account, token);
        else if (account.Provider == Issuu) await CheckIssuu(account, token);
        else if (account.Provider == Instagram) await CheckInstagram(account, token);
        else if (account.Provider == Imgur) await CheckImgurAccount(account, token);
        else if (account.Provider == JdLog)
        {
            if (JdLogAuthorization(account) == null) throw new IOException("Enter the user name and password authorized for this log service.");
            account.EngineStatus = "Credentials saved";
        }
        else if (account.Provider == IronFiles) await OpenIronFiles(account, token);
        else if (account.Provider == Iwara) await CheckIwara(account, token);
        else if (account.Provider == IcerBiz) CheckIcerBiz(account);
        else if (account.Provider == IcerBox) await CheckIcerBox(account, token);
        else if (account.Provider == SnelUsenet) await CheckSnelUsenet(account, token);
        else if (account.Provider == StreamRecorder) await CheckStreamRecorder(account, token);
        else if (account.Provider == SuicideGirls) await CheckSuicideGirls(account, token);
        else if (account.Provider == TriniMix) await OpenTriniMix(account, token);
        else if (account.Provider == TropicShare) await OpenTropicSession(account, token);
        else if (account.Provider == TikTok) await CheckTikTokAccount(account, token);
        else if (account.Provider == TeraBox) await CheckTeraBox(account, token);
        else if (account.Provider == SxyPrn) await OpenSxyPrnSession(account, true, token);
        else if (account.Provider == SunnyUsenet) await CheckSunnyUsenet(account, token);
        else if (account.Provider == ThunderNews) await CheckThunderNews(account, token);
        else if (account.Provider == TweakNews) await CheckTweakNews(account, token);
        else if (account.Provider == Tube8) await CheckTube8(account, token);
        else if (account.Provider == Tumblr) await CheckTumblr(account, token);
        else if (account.Provider == Twitch) await CheckTwitch(account, token);
        else if (account.Provider == Udemy) await CheckUdemy(account, token);
        else if (account.Provider == Vimeo) await CheckVimeoAccount(account, token);
        else if (account.Provider == Viz) await CheckVizAccount(account, token);
        else if (account.Provider == Vk) await CheckVkAccount(account, token);
        else if (account.Provider == Vsco) await OpenVscoSession(account, token);
        else if (account.Provider == Wallhaven) await OpenWallhavenAccount(account, token);
        else if (account.Provider == Windfiles) await OpenWindfilesAccount(account, token);
        else if (account.Provider == DriveIndexProvider) CheckDriveIndexAccount(account);
        else if (account.Provider == Wrzuta) await CheckWrzutaAccount(account, token);
        else if (account.Provider == WuShare) await OpenWuShareAccount(account, token);
        else if (account.Provider == WorldClips) await OpenWorldClipsAccount(account, token);
        else if (account.Provider is WhatBoysWant or Whoreshub or WorldSex or XFreeHd) await OpenWMemberAccount(account, token);
        else if (account.Provider == WeTransferProvider) await CheckWeTransferAccount(account, token);
        else if (account.Provider == WebShare) await OpenWebShareAccount(account, token);
        else if (account.Provider == Vipissy) await OpenVipissySession(account, token);
        else if (account.Provider == Vikingfile) await OpenVikingAccount(account, token);
        else if (IsVVideoMemberProvider(account.Provider)) await OpenVVideoSession(account, token);
        else if (IsUMemberProvider(account.Provider)) await OpenUMemberSession(account, token);
        else if (account.Provider is Ufile or Uloz) await OpenUStorageSession(account.Provider, account, token);
        else if (account.Provider is Xnxx or XnxxGold or XVideos) await OpenXVideoAccount(account, token);
        else if (account.Provider == XHamster) await OpenXHamsterSession(account, token);
        else if (account.Provider == XArt) await OpenXArtAccount(account, token);
        else if (account.Provider == XPosts) await CheckXAccount(account, token);
        else if (account.Provider == TurboBit) await OpenTurboBitSession(account, token);
        else if (account.Provider == ILoadUsenet) await CheckILoadAccount(account, token);
        else if (account.Provider == Astraweb) await CheckAstrawebAccount(account, token);
        else if (IsAdditionalUsenetProvider(account.Provider) || account.Provider is Eweka or FreeDiscussions or GenericUsenet or Giganews or HitNews or MaximumUsenet or NewsDemon or NewsGroupDirect or NewsHosting or PureUsenet or XsNews or XsUsenet or FiveEuroUsenet)
            await CheckNativeUsenetAccount(account, token);
        else if (account.Provider is BaixarPremium or ComprarPremium) await CheckBaixarAccount(account, token);
        else if (account.Provider == Boxbit) await CheckBoxbitAccount(account, token);
        else if (account.Provider == BestDebrid) await CheckBestDebridAccount(account, token);
        else if (account.Provider is FourShareVn or FourShared) await CheckFourShareAccount(account, token);
        else if (account.Provider == TwoBay) await CheckTwoBayAccount(account, token);
        else if (account.Provider == Hanime) await CheckHanimeAccount(account, token);
        else if (account.Provider == SeventySevenFile) await CheckSeventySevenAccount(account, token);
        else if (account.Provider == EightMuses) await CheckEightMusesAccount(account, token);
        else if (account.Provider == Pan116) await CheckPan116Account(account, token);
        else if (account.Provider is BabeVr or BadoinkVr or KinkVr or Povr or VrCosplayX or EighteenVr) await CheckHereSphereAccount(account, token);
        else if (account.Provider == Kink) await OpenKinkSession(account, token);
        else if (account.Provider == Bdsmlr) await CheckBdsmlrAccount(account, token);
        else if (account.Provider == BentBox) await CheckBentBoxAccount(account, token);
        else if (IsShareSiteAccount(account)) await CheckShareSiteAccount(account, token);
        else if (account.Provider is Recordbate or Recu) await CheckRecordingAccount(account, token);
        else if (account.Provider == SoundCloud) await CheckSoundCloudAccount(account, token);
        else if (account.Provider == SpankBang) await OpenSpankBangAccount(account, true, token);
        else if (account.Provider == SlideShare) await CheckSlideShare(account, token);
        else if (account.Provider == Sketchfab) await CheckSketchfabAccount(account, token);
        else if (account.Provider == ShahidProvider) await CheckShahidAccount(account, token);
        else if (account.Provider == ShutterstockProvider) await CheckShutterstockAccount(account, token);
        else if (account.Provider == ScribdProvider) await CheckScribdAccount(account, token);
        else if (account.Provider == SdilejProvider) await CheckSdilejAccount(account, token);
        else if (account.Provider == SeedrProvider) await CheckSeedrAccount(account, token);
        else if (account.Provider == Sendspace) await CheckSendspaceAccount(account, token);
        else if (account.Provider == SaveTvProvider) await CheckSaveTvAccount(account, token);
        else if (account.Provider == SankakuProvider) await CheckSankakuAccount(account, token);
        else if (account.Provider == Reddit) await CheckRedditAccount(account, token);
        else if (account.Provider is RomHustler or Romulation) await CheckRomAccount(account, token);
        else if (ArtStationCookie(account) is { } artStationCookie) await CheckArtStationAccount(account, artStationCookie, token);
        else if (account.Provider is BoyzTube or Javbangers or MulheresVip or Pornbimbo or Porntn or Porntrex or TheyAreHuge or ThisVid or ThotHub) await CheckKvsWebsiteAccount(account, token);
        else if (account.Provider is JumpLoads or GoLoady) await OpenJumpLoadsSession(account, token);
        else if (JordanSites.Contains(account.Provider)) await OpenJordanSession(account, token);
        else if (account.Provider != FileBoom && KeepShareAccountHost(account.Provider) != null) await OpenKeepShareAccount(account, token);
        else if (SimsHosts.Contains(account.Provider, StringComparer.OrdinalIgnoreCase)) await OpenSimsAccount(account, token);
        else if (account.Provider == Newgrounds) await OpenNewgrounds(account, token);
        else if (account.Provider is NhentaiTo or NhentaiXxx) await CheckNhentai(account, token);
        else if (account.Provider == NicoVideo) await CheckNicoAccount(account, token);
        else if (account.Provider == NitroFlare) await CheckNitroAccount(account, token);
        else if (account.Provider == NovaFile) await ReadNovaAccount(account, token);
        else if (account.Provider == Offcloud) await CheckOffcloudAccount(account, token);
        else if (account.Provider == OkRu) await CheckOkRuAccount(account, token);
        else if (account.Provider == OldGames) await CheckOldGamesAccount(account, token);
        else if (account.Provider == OnlineTvRecorder) await CheckOtrAccount(account, token);
        else if (account.Provider == OtrFiles) await CheckOtrFilesAccount(account, token);
        else if (account.Provider == OtrDatenkeller) await CheckDatenkellerAccount(account, token);
        else if (account.Provider == PanBaidu) await CheckPanBaidu(account, token);
        else if (account.Provider == Parteeey) await CheckParteeey(account, token);
        else if (account.Provider == OpenDrive) await CheckOpenDriveAccount(account, token);
        else if (account.Provider == Oracle) await CheckOracleAccount(account, token);
        else if (account.Provider is OsakaMotion or TokyoMotion) await CheckOsakaAccount(account, token);
        else if (SupportsPervCityPassword(account.Provider))
            await CheckPervCityAccount(account, await OpenPervCitySession(account, token), token);
        else if (account.Provider == PeekVids) await CheckPeekVids(account, token);
        else if (account.Provider == Pinterest) await CheckPinterest(account, token);
        else if (account.Provider == Pixabay) await CheckPixabay(account, token);
        else if (account.Provider == Pixiv) await CheckPixiv(account, token);
        else if (account.Provider == Pluralsight) await CheckPluralsight(account, token);
        else if (account.Provider == PornCom) await CheckPornCom(account, token);
        else if (account.Provider == Pornbox) await CheckPornbox(account, token);
        else if (account.Provider == HubMedia) await CheckHubMedia(account, token);
        else if (account.Provider is Pobieraj or Twojplik) await PobierajProfile(account, token);
        else if (account.Provider is Playvids or "pornflip.com") await CheckPlayvids(account, token);
        else if (account.Provider is NaughtyAmerica or NaughtyMachinima) await OpenNaughtyVideoAccount(account, account.Provider, token);
        else if (account.Provider == MyDirtyHobby) await OpenMyDirtyHobby(account, token);
        else if (account.Provider == MyMail) await OpenMyMail(account, token);
        else if (account.Provider == MountFile) await OpenMountFile(account, token);
        else if (account.Provider == MetalArea) await OpenMetalArea(account, token);
        else if (account.Provider == Mooncloud) await OpenMooncloud(account, token);
        else if (account.Provider == ModelKartei) await OpenModelKartei(account, token);
        else if (account.Provider == ModsFire) await OpenModsFire(account, token);
        else if (account.Provider == Mixcloud) await OpenMixcloudAccount(account, token);
        else if (account.Provider == Megaload) await OpenMegaloadAccount(account, token);
        else if (account.Provider == MediaFireAccount) await CheckMediaFireAccount(account, token);
        else if (account.Provider == ManyVids) await CheckManyVidsAccount(account, token);
        else if (account.Provider == MassTv) await OpenMassTvAccount(account, token);
        else if (account.Provider == MakinaMania) await OpenMakinaAccount(account, token);
        else if (account.Provider == LiveMixtapes) await OpenMixtapesAccount(account, token);
        else if (account.Provider == LinkBox) await OpenLinkBoxAccount(account, token);
        else if (account.Provider == Kshared) await OpenKsharedSession(account, token);
        else if (account.Provider == KhInsider) await OpenKhSession(account, token);
        else if (account.Provider == Kraken) await OpenKrakenSession(account, token);
        else if (account.Provider == Nutstore) await OpenNutstoreSession(account, token);
        else if (account.Provider == Camvault) await CheckCamvaultAccount(account, token);
        else if (account.Provider == WebDlIndex) await CheckWebDlIndexAccount(account, token);
        else if (account.Provider == DailyLeech) await CheckDailyLeechAccount(account, token);
        else if (account.Provider == Degoo) await CheckDegooAccount(account, token);
        else if (account.Provider == DeviantArt) await CheckDeviantAccount(account, token);
        else if (account.Provider is Dfxtra or ComicMuseum or Dj1234) await OpenPublishedDownloadSession(account, token);
        else if (account.Provider == EroScripts) await OpenEroSession(account, token);
        else if (account.Provider == Doci) await OpenDociSession(account, token);
        else if (account.Provider is Fakku or FantasyMassage) await CheckFMemberAccount(account, token);
        else if (account.Provider is FilesMonster or FilestoreTo or FlashFiles) await OpenRegionalFileAccount(account, token);
        else if (account.Provider is Gotporn or GrabItShare) await OpenGSignedAccount(account, token);
        else if (account.Provider == GoPro) await CheckGoProAccount(account, token);
        else if (account.Provider == GloriaTv) await OpenGloriaAccount(account, token);
        else if (account.Provider == GigaPeta) await OpenGigaPetaAccount(account, token);
        else if (account.Provider == Gelbooru) await OpenGelbooruAccount(account, token);
        else if (account.Provider == FShare) await OpenFShareAccount(account, token);
        else if (account.Provider == FurAffinity) await OpenFurAffinityAccount(account, token);
        else if (account.Provider == "fil.su") throw new IOException("Fil.su supports public downloads. This provider has no sign-in method.");
        else if (account.Provider == FreeDisc) await OpenFreeDiscAccount(account, token);
        else if (account.Provider == FlyFiles) await OpenFlyFiles(account, token);
        else if (account.Provider == Flickr) await OpenFlickrSession(account, token);
        else if (account.Provider == FilerNet) await OpenFilerNetAccount(account, token);
        else if (account.Provider == FileFactory) await OpenFileFactoryAccount(account, token);
        else if (account.Provider == FileBoom) await OpenFileBoomAccount(account, token);
        else if (account.Provider == File4Go) await OpenFile4GoAccount(account, token);
        else if (account.Provider == Filecat) await OpenFilecatAccount(account, token);
        else if (account.Provider is FastShare or Feemoo) await OpenFastRegionalAccount(account, token);
        else if (account.Provider == Fast2Share) await OpenFast2ShareAccount(account, token);
        else if (account.Provider == F95Zone) await OpenF95Account(account, token);
        else if (account.Provider == Facebook) await CheckFacebookAccount(account, token);
        else if (account.Provider is XEmpire or Wicked or EvilAngel or EvilAngelLegacy or FilthyKings or GangBangCreampie or GenderXFilms or GirlfriendsFilms or GloryHoleSecrets or LethalHardcore or InterracialVision or MyPervyFamily or TabooHeat or TouchMyWife or ZeroToleranceFilms) await CheckEvilAngelAccount(account, token);
        else if (account.Provider == ExtMatrix) await OpenExtMatrixAccount(account, token);
        else if (account.Provider == EpubBooks) await OpenEpubAccount(account, token);
        else if (account.Provider == EroProfile) await OpenEroProfileAccount(account, token);
        else if (account.Provider == Emload) await OpenEmloadAccount(account, token);
        else if (account.Provider == EmuParadise) await OpenEmuAccount(account, token);
        else if (account.Provider == EPorner) await OpenEPornerAccount(account, token);
        else if (account.Provider == Edisk) await OpenEdiskAccount(account, token);
        else if (account.Provider == HitFile) await OpenHitFileAccount(account, token);
        else if (account.Provider == HulkShare) await OpenHulkAccount(account, token);
        else if (account.Provider == HyperFileShare) await OpenHyperFileAccount(account, token);
        else if (account.Provider is Foundry or Hypnotube or Shesfreaky) await OpenHMember(account, token);
        else if (account.Provider == Hatfile) await CheckHatfile(account, token);
        else if (account.Provider == EHentai) await CheckEhAccount(account, token);
        else if (account.Provider is DrTuber or DuFile) await OpenDMediaAccount(account, token);
        else if (account.Provider is GoogleDrive or Dropbox) await CheckCloudShareAccount(account, token);
        else if (account.Provider == BoxAccount) await CheckBoxAccount(account, token);
        else if (account.Provider == OneDrive) await CheckOneDriveAccount(account, token);
        else if (account.Provider == DoodStream) await CheckDoodAccount(account, token);
        else if (account.Provider == Zevera) await CheckZeveraAccount(account, token);
        else if (account.Provider == Zapisz) await CheckZapiszAccount(account, token);
        else if (account.Provider == Zbigz) await CheckZbigzAccount(account, token);
        else if (account.Provider == YouTube) await CheckYoutubeAccount(account, token);
        else if (account.Provider == Youtv) await CheckYoutvAccount(account, token);
        else if (account.Provider == YandexDisk) await CheckYandexDiskAccount(account, token);
        else if (account.Provider is Datoid or Pornoid) await CheckDatoidAccount(account, token);
        else if (account.Provider == Pornone)
        {
            await OpenPornoneSession(account, token);
            account.EngineStatus = "Signed in";
        }
        else if (account.Provider == DataHu) await CheckDataHuAccount(account, token);
        else if (account.Provider == Danbooru) await CheckDanbooruAccount(account, token);
        else if (account.Provider == DailyMotion) await CheckDailyMotionAccount(account, token);
        else if (account.Provider == CtFile) await CheckCtFileAccount(account, token);
        else if (account.Provider == CzechAv) await CheckCzechAccount(account, token);
        else if (account.Provider is CopyCase or Uxlo) await CheckCopyCaseAccount(account, token);
        else if (IsGeneratedLinkProvider(account.Provider)) await CheckGeneratedLinkAccount(account, token);
        else if (account.Provider == Cboxera) await CheckCboxeraAccount(account, token);
        else if (account.Provider == Civitai) await CheckCivitaiAccount(account, token);
        else if (account.Provider == Chomikuj) await CheckChomikujAccount(account, token);
        else if (account.Provider == CloudGenic) await CheckCloudGenicAccount(account, token);
        else if (account.Provider == AvxHomeAccount)
        {
            await OpenAvxSession(account, token);
            account.EngineStatus = "Signed in";
        }
        else if (account.Provider is AshemaleTube or BigCamTube)
            await CheckVideoSiteAccount(account, token);
        else if (account.Provider is AvEntertainment or AvImageAccount)
            await CheckMemberMediaAccount(account, await OpenAvEntertainmentSession(account, token), token);
        else if (IsBangMembership(account.Provider))
        {
            if (MemberMediaCookie(account) is { } bangCookie) await CheckMemberMediaAccount(account, bangCookie, token);
            else await OpenBangSession(account, token);
        }
        else if (MemberMediaCookie(account) is { } memberMediaCookie)
            await CheckMemberMediaAccount(account, memberMediaCookie, token);
        else if (FichierApiKey(account) is { } fichierKey) await CheckFichierAccount(account, fichierKey, token);
        else if (account.Provider == Fichier) await OpenFichierWebsiteAccount(account, token, verify: true);
        else if (account.Provider == Premiumize) await CheckPremiumizeAccount(account, token);
        else if (account.Provider == TorBox) await CheckTorBoxAccount(account, token);
        else if (account.Provider == AllDebrid) await CheckAllDebridAccount(account, token);
        else if (account.Provider == RapidGator) await CheckRapidGatorAccount(account, token);
        else if (account.Provider == NexusMods) await CheckNexusAccount(account, token);
        else if (account.Provider == PCloud) await CheckPCloudAccount(account, token);
        else if (account.Provider == Mega) await CheckMegaAccount(account, token);
        else if (account.Provider == RealDebrid) await CheckRealDebridAccount(account, token);
        else if (PutIoAccountToken(account) is { } putIoToken) await CheckPutIoAccount(account, putIoToken, token);
        else if (account.Provider == AbbyWinters)
        {
            string abbyWintersSession = AbbyWintersSession(account) ??
                throw new IOException("Sign in to Abby Winters in your browser and paste the Cookie header into the saved account.");
            await CheckAbbyWintersAccount(account, abbyWintersSession, token);
        }
        else if (AbstreamKey(account) is { } abstreamKey) await CheckAbstreamAccount(account, abstreamKey, token);
        else if (account.Provider == Abstream) await CheckShareSiteAccount(account, token);
        else if (account.Provider == AdultEmpire) await CheckAdultEmpireAccount(account, token);
        else if (PortalDomain(account.Provider) is { } portalDomain)
            await CheckPortalAccount(account, portalDomain, await OpenPortalAccountCookie(account, portalDomain, token), token);
        else if (AdultTimeCookie(account) is { } adultTimeCookie) await CheckAdultTimeAccount(account, adultTimeCookie, token);
        else if (IsAlfafileAccount(account)) await CheckAlfafileAccount(account, token);
        else if (IsTakefileAccount(account)) await CheckTakefileAccount(account, token);
        else if (MetArtDomains.Contains(account.Provider)) await CheckMetArtAccount(account, MetArtSession(account), token);
        else if (PervCityCookie(account) is { } pervCityCookie) await CheckPervCityAccount(account, pervCityCookie, token);
        else if (IsUltimeAccount(account)) await CheckAnimeUltimeAccount(account, token);
        else if (IsAnimeOutAccount(account)) await CheckAnimeOutAccount(account, token);
        else if (IsAnonfileDeAccount(account)) await CheckAnonfileDeAccount(account, token);
        else if (IsAnonzipAccount(account)) await CheckAnonzipAccount(account, token);
        else if (account.Provider == Ddownload) await CheckDdownloadAccount(account, token);
        else throw new InvalidDataException("This account provider is no longer supported.");
    }

    private async Task<Dictionary<string, object>> ReadAccountApi(Uri endpoint, string secret, CancellationToken token,
        HttpContent body = null)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Content = body;
        using var response = await SendForHeaders(request, token);
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token));
    }

    internal Task<HttpResponseMessage> OpenHttp(DownloadFile file, SavedAccount account, Action<AccountTransferStatus> status,
        CancellationToken token, RangeHeaderValue range = null, EntityTagHeaderValue validator = null,
        Action<string> activity = null, bool reportSuccess = true) =>
        OpenHttpCore(file, account, status, token, range, validator, activity, reportSuccess, false);

    internal Task<HttpResponseMessage> OpenRepresentationProbe(DownloadFile file, SavedAccount account, CancellationToken token) =>
        OpenHttpCore(file, account, _ => { }, token, new RangeHeaderValue(0, 0), null, null, false, true);

    internal async Task<HttpResponseMessage> OpenRepresentationHead(Uri uri, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, uri);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        request.Headers.TryAddWithoutValidation("Want-Repr-Digest", "sha-512=10, sha-256=9");
        return await SendForHeaders(request, token);
    }

    private async Task<HttpResponseMessage> OpenHttpCore(DownloadFile file, SavedAccount account, Action<AccountTransferStatus> status,
        CancellationToken token, RangeHeaderValue range, EntityTagHeaderValue validator, Action<string> activity,
        bool reportSuccess, bool askForDigest)
    {
        void SetRange(HttpRequestMessage request, Uri uri)
        {
            if (file.BookPage != null && uri.Scheme == "https" && IsHost(uri, Archive))
            {
                request.Headers.Referrer = ArchiveOrigin;
                request.Headers.Accept.ParseAdd("image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
            }
            if (range == null) return;
            request.Headers.Range = range;
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (askForDigest) request.Headers.TryAddWithoutValidation("Want-Repr-Digest", "sha-512=10, sha-256=9");
            if (validator != null) request.Headers.IfRange = new RangeConditionHeaderValue(validator);
        }

        HttpResponseMessage Observe(HttpResponseMessage response)
        {
            if (activity != null)
            {
                if (reportSuccess || !response.IsSuccessStatusCode)
                {
                    string line = TransferActivity.HttpResponse((int)response.StatusCode, response.ReasonPhrase);
                    string host = response.RequestMessage?.RequestUri?.Host ?? file.Url.Host;
                    activity($"{host} returned {line}.");
                }
                if (response.Headers.RetryAfter != null)
                    activity($"The server sent Retry-After of {response.Headers.RetryAfter}.");
            }
            return response;
        }

        RegisterHttpSpacing(file.Url, file.HttpPolicy);
        if (file.GeneratedLinkProvider == Zevera) return Observe(await OpenZevera(file, account, SetRange, token));
        if (file.BrowserRelayFileName != null && IsProviderBrowserRelay(file.Url))
            return Observe(await OpenProviderBrowserRelay(file, SetRange, token));
        if (file.GeneratedLinkProvider == Zapisz) return Observe(await OpenZapiszFile(file, account, SetRange, token));
        if (file.GeneratedLinkProvider is WorldDebrid or Transload or Tb7 or Xt7 or StoragePortal or SimplyDebrid or SimplyPremium or NoPremium or Opdeb or Pliko or Pobierz or Prembox or RpNet or PremiumTo or Proleech or Rapidb ||
            IsRapidProvider(file.GeneratedLinkProvider))
            return Observe(await OpenGeneratedLink(file, account, SetRange, token));
        if (file.CloudShareFile != null) return Observe(await OpenCloudShareFile(file, account, SetRange, token));
        if (file.FMemberPage != null) return Observe(await OpenFMemberAsset(file, account, SetRange, token));
        if (file.FFilePage == null && IsPostVideoAddress(file.Url, "file.kareliadecrypted.ru") &&
            KareliaPath.Match(file.Url.AbsolutePath) is { Success: true } legacyKarelia)
            file.FFilePage = new PublishedFilePage(FileKarelia, new Uri("https://" + FileKarelia + "/" + legacyKarelia.Groups["id"].Value + "/"), null, null);
        if (file.FireFile != null) return Observe(await OpenFireFile(file, SetRange, token));
        if (file.FFilePage?.Provider == FileUploadNet) return Observe(await OpenFileUploadNet(file, SetRange, token));
        if (file.FFilePage?.Provider == Bilibili) return Observe(await OpenBilibili(file, SetRange, token));
        if (file.FFilePage?.Provider == OneAndOneCloud) return Observe(await OpenOneAndOneFile(file, SetRange, token));
        if (file.FFilePage?.Provider == CtFile) return Observe(await OpenCtShareFile(file, account, SetRange, token));
        if (file.FFilePage?.Provider == FilesFm) return Observe(await OpenFilesFm(file, SetRange, token));
        if (file.FFilePage?.Provider == GigaPeta) return Observe(await OpenGigaPeta(file, account, SetRange, token));
        if (MikseriTrack.IsMatch(file.Url.Fragment) && IsPostVideoAddress(file.Url, Mikseri))
            return Observe(await OpenMikseri(file, SetRange, token));
        if (MixcloudPage(file.Url) != null && MixcloudRoute.Match(file.Url.AbsolutePath).Groups["slug"].Length > 0)
            return Observe(await OpenMixcloud(file, account, SetRange, token));
        if (IsNewgroundsMedia(file.Url)) return Observe(await OpenNewgroundsFile(file, account, SetRange, token));
        if (NhentaiSelection(file.Url) is { Success: true } galleryPage && galleryPage.Groups["page"].Length > 0)
            return Observe(await OpenNhentaiImage(file, account?.Provider is NhentaiTo or NhentaiXxx ? account : null, SetRange, token));
        if (IsNicoWatch(file.Url)) return Observe(await OpenNicoVideo(file, account, SetRange, token));
        if (IsNineCloudPage(file.Url)) return Observe(await OpenNineCloud(file, SetRange, token));
        if (IsNineGagPost(file.Url)) return Observe(await OpenNineGag(file, SetRange, token));
        if (NitroId(file.Url).Length > 0) return Observe(await OpenNitroFlare(file, account, SetRange, token));
        if (IsNonkWatch(file.Url)) return Observe(await OpenNonkTube(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && NovaId(file.Url).Length > 0)
            return Observe(await OpenNovaFile(file, account, SetRange, token));
        if (file.GeneratedLinkProvider == null && NovelSelection(file.Url) is { Success: true })
            return Observe(await OpenNovelCool(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && NVideoProvider(file.Url) is { } nVideo)
            return Observe(await OpenNVideo(file, nVideo, SetRange, token));
        if (file.OdriveEntry != null) return Observe(await OpenOdriveFile(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && OdyseeClaimUrl(file.Url) != null)
            return Observe(await OpenOdysee(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && OkVideoId(file.Url).Length > 0)
            return Observe(await OpenOkVideo(file, account, SetRange, token));
        if (file.OneDriveEntry != null) return Observe(await OpenOneDrive(file, SetRange, token));
        if (file.Pan123Entry != null) return Observe(await OpenPan123(file, SetRange, token));
        if (IsOtrRecording(file.Url)) return Observe(await OpenOtr(file, account, SetRange, token));
        if (IsOtrFilesRecording(file.Url)) return Observe(await OpenOtrFilesMirror(file, account, SetRange, token));
        if (IsDatenkellerRecording(file.Url)) return Observe(await OpenDatenkellerFile(file, account, SetRange, token));
        if (PalcomixSelection(file.Url)?.Success == true) return Observe(await OpenPalcomixImage(file, token));
        if (IsBaiduShare(file.Url)) return Observe(await OpenBaiduFile(file, account, SetRange, token));
        if (ParteeeyPhotoId(file.Url) != null) return Observe(await OpenParteeeyPhoto(file, account, SetRange, token));
        if (PasteSelection(file.Url).Site != null) return Observe(await OpenPasteSite(file, token));
        if (IsPbsPlayerItem(file.Url)) return Observe(await OpenPbsMedia(file, SetRange, token));
        if (PdfDriveSelection(file.Url)?.Success == true) return Observe(await OpenPdfDrive(file, SetRange, token));
        if (IsPeekVideo(file.Url)) return Observe(await OpenPeekVideo(file, account, SetRange, token));
        if (IsPhotobucketLegacyImage(file.Url) || PhotobucketSelection(file.Url)?.Groups["item"].Length > 0)
            return Observe(await OpenPhotobucketFile(file, SetRange, token));
        if (PicdropFileKey(file.Url) != null) return Observe(await OpenPicdropFile(file, SetRange, token));
        if (IsPinterestItem(file.Url)) return Observe(await OpenPinterest(file, account, SetRange, token));
        if (IsPixabayItem(file.Url)) return Observe(await OpenPixabay(file, account, SetRange, token));
        if (IsPixivSource(file.Url)) return Observe(await OpenPixiv(file, account, SetRange, token));
        if (IsPixivDelivery(file.Url)) return Observe(await OpenKFileDelivery(file, file.Url, SetRange, token, PixivOrigin));
        if (IsPluralsightSource(file.Url)) return Observe(await OpenPluralsight(file, account, SetRange, token));
        if (PobierajProvider(file.Url) != null) return Observe(await OpenPobieraj(file, account, SetRange, token));
        if (IsPonySource(file.Url) && PonyItem.IsMatch(file.Url.Fragment)) return Observe(await OpenPony(file, SetRange, token));
        if (IsPornComVideo(file.Url) && PornComSaved.IsMatch(file.Url.Fragment))
        {
            if (file.RequiresAccount && account is not { Enabled: true, Provider: PornCom })
                throw new IOException("Select the saved account for this video.");
            return Observe(await OpenKFileDelivery(file, await RenewPornCom(file, account, token), SetRange, token, file.Url));
        }
        if (IsPornboxScene(file.Url) && PornboxSaved.IsMatch(file.Url.Fragment))
            return Observe(await OpenKFileDelivery(file, await RenewPornbox(file, account, token), SetRange, token, file.Url));
        if (PPublishedProvider(file.Url) is { } pMediaProvider)
            return Observe(await OpenPPublished(file, pMediaProvider, account, SetRange, token));
        if (IsPublishedPLeaf(file.Url))
            return Observe(await OpenPublishedPLeaf(file, SetRange, token));
        if (IsPuls4Page(file.Url) || IsPrzeklejFile(file.Url))
            return Observe(await OpenPRegionalMedia(file, SetRange, token));
        if (IsRaiEpisode(file.Url))
            return Observe(await OpenRaiPlay(file, SetRange, token));
        if (IsPostVideoAddress(file.Url, Rappers) && RappersTrack.IsMatch(file.Url.AbsolutePath) && RappersFile.IsMatch(file.Url.Fragment))
            return Observe(await OpenRappers(file, SetRange, token));
        if (IsHubSource(file.Url) && HubAsset.IsMatch(file.Url.Fragment))
        {
            if (file.RequiresAccount && account is not { Enabled: true, Provider: HubMedia })
                throw new IOException("Select the saved account for this media.");
            return Observe(await OpenKFileDelivery(file, await RenewHubItem(file, account, token), SetRange, token, file.Url));
        }
        if (RecordingProvider(file.Url) is { } recordingProvider)
            return Observe(await OpenRecording(file, recordingProvider, account, SetRange, token));
        if (RedGifsClip(file.Url) is { Length: > 0 } redGifsId)
            return Observe(await OpenRedGifs(file, redGifsId, SetRange, token));
        if (IsStackShare(file.Url) && file.StackRemoteName != null)
            return Observe(await OpenStackStorage(file, SetRange, token));
        if (IsSrgSource(file.Url) && SrgSelection.IsMatch(file.Url.Fragment) && file.Hls == null)
        {
            var delivery = await RenewSrg(file, token);
            return Observe(await OpenKFileDelivery(file, delivery, SetRange, token, JPublicAddress(file.Url)));
        }
        if (!file.RequiresAccount && IsLegacyTurboVidPage(file.Url))
            return Observe(await OpenLegacyTurboVid(file, SetRange, token));
        if (file.Url.Host == SoundCloudApi.Host && SoundCloudTrack.IsMatch(file.Url.AbsolutePath))
            return Observe(await OpenSoundCloud(file, account, SetRange, token));
        if (SoundClickId(file.Url).Length > 0) return Observe(await OpenSoundClick(file, SetRange, token));
        if (IsSoundGasm(file.Url)) return Observe(await OpenSoundGasm(file, SetRange, token));
        if (IsSoundSnapNode(file.Url)) return Observe(await OpenSoundSnap(file, SetRange, token));
        if (IsSpankBangSource(file.Url) && SpankBangSaved.IsMatch(file.Url.Fragment) && file.Hls == null)
        {
            var refreshed = await RenewSpankBang(file, account, token);
            if (IsPlaylist(refreshed.Delivery)) throw new IOException("The saved SpankBang video format changed.");
            return Observe(await OpenKFileDelivery(file, refreshed.Delivery, SetRange, token, refreshed.Page));
        }
        if (IsSproutSource(file.Url) && file.Hls == null) return Observe(await OpenSprout(file, SetRange, token));
        if (IsSketchfabSource(file.Url)) return Observe(await OpenSketchfab(file, account, SetRange, token));
        if (IsSlideShareSource(file.Url) && file.Url.Fragment is "#slideshare-original" or "#slideshare-video")
            return Observe(await OpenSlideShare(file, account, SetRange, token));
        if (IsSoftpediaSource(file.Url)) return Observe(await OpenSoftpedia(file, SetRange, token));
        if (IsShahidSource(file.Url) && file.Hls == null) return Observe(await OpenShahid(file, account, SetRange, token));
        if (IsShutterstockSource(file.Url)) return Observe(await OpenShutterstock(file, account, SetRange, token));
        if (IsSimShareFile(file.Url)) return Observe(await OpenSimShare(file, SetRange, token));
        if (IsSFileShare(file.Url)) return Observe(await OpenSFile(file, SetRange, token));
        if (IsTransferIt(file.Url) && TransferItNode.IsMatch(file.Url.Fragment))
            return Observe(await OpenTransferIt(file, SetRange, token));
        if (TransferNowSelection(file.Url).Id != null)
            return Observe(await OpenTransferNow(file, SetRange, token));
        if (IsTransfiles(file.Url))
            return Observe(await OpenTransfiles(file, SetRange, token));
        if (IsTropicFile(file.Url))
            return Observe(await OpenTropicFile(file, account, SetRange, token));
        if (TikTokSelection.IsMatch(file.Url.Fragment) && IsTikTokSource(file.Url))
            return Observe(await OpenTikTokFile(file, account, SetRange, token));
        if (IsTurboBitSource(file.Url) && !TurboBitFolder.IsMatch(file.Url.AbsolutePath))
            return Observe(await OpenTurboBit(file, account, SetRange, token));
        if (IsTwitchSource(file.Url))
            return Observe(await OpenTwitchVideo(file, account, SetRange, token));
        if (IsUdemyCourse(file.Url) && file.Url.Fragment.Length > 0)
            return Observe(await OpenUdemy(file, account, SetRange, token));
        if (IsUploaderJpFile(file.Url))
            return Observe(await OpenUploaderJp(file, token));
        if (UUploadFileSite(file.Url) != null)
            return Observe(await OpenUUploadFile(file, SetRange, token));
        if (IsUpPublicFile(file.Url))
            return Observe(await OpenUpPublicFile(file, SetRange, token));
        if (VimeoCanonical(file.Url) != null) return Observe(await OpenVimeoVideo(file, account, SetRange, token));
        if (IsVikingSource(file.Url)) return Observe(await OpenVikingFile(file, account, SetRange, token));
        if (VimmCanonical(file.Url) != null) return Observe(await OpenVimm(file, SetRange, token));
        if (IsVipissySource(file.Url)) return Observe(await OpenVipissy(file, account, SetRange, token));
        if (IsVizReader(file.Url) && file.Url.Fragment.StartsWith("#viz-page=", StringComparison.Ordinal))
            return Observe(await OpenVizPage(file, account, SetRange, token));
        if (file.Hls == null && (VkCanonical(file.Url) != null || IsVkAsset(file.Url)))
            return Observe(await OpenVkMedia(file, account, SetRange, token));
        if (file.Hls == null && (VscoCanonical(file.Url) != null || IsVscoAsset(file.Url)))
            return Observe(await OpenVscoItem(file, account, SetRange, token));
        if (file.Hls == null && (Fc2Canonical(file.Url) != null || VideoBoxMovie(file.Url) != null))
            return Observe(await OpenVVideoMember(file, account, SetRange, token));
        if (file.Hls == null && VPublicProvider(file.Url) != null)
            return Observe(await OpenVPublicAsset(file, SetRange, token));
        if (UMemberProvider(file.Url) != null) return Observe(await OpenUMemberFile(file, account, SetRange, token));
        if (IsUStorageSource(file.Url, UStorageProvider(file.Url)))
            return Observe(await OpenUStorage(file, account, SetRange, token));
        if (IsUflashVideo(file.Url))
            return Observe(await OpenUflash(file, SetRange, token));
        if (IsUaFile(file.Url))
            return Observe(await OpenUaFile(file, SetRange, token));
        if (IsTvigleSource(file.Url))
            return Observe(await OpenTvigle(file, SetRange, token));
        if (IsTurkceSubtitle(file.Url))
            return Observe(await OpenTurkceSubtitle(file, SetRange, token));
        if (IsTumblrAsset(file.Url))
            return Observe(await OpenTumblrAsset(file, SetRange, token));
        if (IsTurboImagePage(file.Url))
            return Observe(await OpenTurboImage(file, SetRange, token));
        if (file.Hls == null && (TThirdMediaProvider(file.Url) != null || TThirdFileProvider(file.Url) != null))
            return Observe(await OpenTThirdAsset(file, account, SetRange, token));
        if (TArchiveHost(file.Url) is { } tArchive && file.Hls == null)
            return Observe(await OpenTArchiveFile(file, tArchive, SetRange, token));
        if ((IsThreeCatSource(file.Url) || IsThreeQSource(file.Url)) && TMediaFragment.IsMatch(file.Url.Fragment) && file.Hls == null)
            return Observe(await OpenKFileDelivery(file, await RenewThreeMedia(file.Url, token), SetRange, token));
        if (TFileHost(file.Url) != null)
            return Observe(await OpenTFilePage(file, SetRange, token));
        if (IsTeraBoxLink(file.Url))
            return Observe(await OpenTeraFile(file, account, SetRange, token));
        if (IsYoutvRecording(file.Url) && YoutvQuality.IsMatch(file.Url.Fragment))
            return Observe(await OpenYoutvFile(file, account, SetRange, token));
        if (TMediaFragment.IsMatch(file.Url.Fragment) && (IsTedTalk(file.Url) || IsTf1Video(file.Url) || YoutubeMediaId(file.Url) != null) && file.Hls == null)
        {
            if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved account for this media.");
            return Observe(await OpenKFileDelivery(file, await RenewTPublicMedia(file.Url, token, account, file.RequiresAccount), SetRange, token));
        }
        if (IsSwiftFile(file.Url)) return Observe(await OpenSwiftFile(file, SetRange, token));
        if (IsSxyPrnDomain(file.Url) && SxyPrnPost.IsMatch(file.Url.AbsolutePath))
            return Observe(await OpenSxyPrnFile(file, account, SetRange, token));
        if (IsStreamRecorder(file.Url)) return Observe(await OpenRecorderFile(file, account, SetRange, token));
        if (SPublishedProvider(file.Url) is { } publishedSFile)
            return Observe(await OpenPublishedSFile(file, publishedSFile, SetRange, token));
        if (IsSuicideGirls(file.Url) && file.Hls == null)
            return Observe(await OpenSgFile(file, account, SetRange, token));
        if (!file.AnonymousShare && SMediaProvider(file.Url) != null && file.Hls == null) return Observe(await OpenSMedia(file, SetRange, token));
        if (IsScribdSource(file.Url) && ScribdDocument.IsMatch(file.Url.AbsolutePath))
            return Observe(await OpenScribd(file, account, SetRange, token));
        if (IsSdilejSource(file.Url)) return Observe(await OpenSdilej(file, account, SetRange, token));
        if (IsSeedrSource(file.Url)) return Observe(await OpenSeedr(file, account, SetRange, token));
        if (IsSendFileSource(file.Url)) return Observe(await OpenSendFile(file, SetRange, token));
        if (IsSendGbSource(file.Url)) return Observe(await OpenSendGb(file, SetRange, token));
        if (IsSendvidSource(file.Url)) return Observe(await OpenSendvid(file, SetRange, token));
        if (IsSaintFile(file.Url)) return Observe(await OpenSaint(file, SetRange, token));
        if (IsSaveTvSource(file.Url)) return Observe(await OpenSaveTv(file, account, SetRange, token));
        if (IsSankakuSource(file.Url) && SankakuPost.IsMatch(file.Url.AbsolutePath))
            return Observe(await OpenSankaku(file, account, SetRange, token));
        if (IsRedditSource(file.Url) && file.Url.Fragment == "#reddit-text")
            return Observe(await OpenRedditText(file, account, token));
        if (file.FFilePage?.Provider == XPosts && file.Url.Fragment == "#x-post-text")
            return Observe(OpenXPostText(file));
        if (IsResearchGatePage(file.Url))
            return Observe(await OpenResearchGate(file, SetRange, token));
        if (IsRootzFile(file.Url))
            return Observe(await OpenRootz(file, SetRange, token));
        if (IsReverbSong(file.Url) || IsRokfin(file.Url))
            return Observe(await OpenRPublishedMedia(file, SetRange, token));
        if (RomParts.IsMatch(file.Url.Fragment) && RomProvider(file.Url) is { } romProvider)
            return Observe(await OpenRomCatalog(file, romProvider, account, SetRange, token));
        if (RBroadcastAsset.IsMatch(file.Url.Fragment) && RBroadcaster(file.Url) is { } rBroadcastProvider)
        {
            var (rPage, rMedia) = await RenewRBroadcast(file.Url, rBroadcastProvider, token);
            return Observe(await OpenKFileDelivery(file, rMedia, SetRange, token, rPage));
        }
        if (IsRuleUsPost(file.Url))
            return Observe(await OpenRuleUs(file, SetRange, token));
        if (IsPlayvidsVideo(file.Url))
        {
            if (file.RequiresAccount && account is not { Enabled: true, Provider: Playvids or "pornflip.com" })
                throw new IOException("Select the saved Playvids account for this video.");
            return Observe(await OpenKFileDelivery(file, await RenewPlayvids(file, account, false, token), SetRange, token, file.Url));
        }
        if (file.Open3dMirrors is { Length: > 0 })
            return Observe(await OpenOpen3dFile(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && OpenDriveShareId(file.Url, false) != null)
            return Observe(await OpenOpenDrive(file, account, SetRange, token));
        if (file.GeneratedLinkProvider == null && SubtitleSelection(file.Url) is { Success: true })
            return Observe(await OpenSubtitleFile(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && (OracleDownloadName(file.Url) != null || file.OracleLearningImage))
            return Observe(await OpenOracleFile(file, account, SetRange, token));
        if (file.GeneratedLinkProvider == null && IsOrangeDox(file.Url))
            return Observe(await OpenOrangeDox(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && IsOrfPublication(file.Url) && OrfSelection.IsMatch(file.Url.Fragment))
            return Observe(await OpenOrfMedia(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && IsOsakaVideo(file.Url))
            return Observe(await OpenOsakaVideo(file, account, SetRange, token));
        if (file.GeneratedLinkProvider == null && IsOtakuFile(file.Url))
            return Observe(await OpenOtakuFile(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && OPublishedSite(file.Url) is { } oPublished)
            return Observe(await OpenOPublishedAsset(file, oPublished, SetRange, token));
        if (file.GeneratedLinkProvider == null && OkXxxId(file.Url).Length > 0)
            return Observe(await OpenOkXxx(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && OldGamesId(file.Url).Length > 0)
            return Observe(await OpenOldGames(file, account, SetRange, token));
        if (file.GeneratedLinkProvider == null && OmfoId(file.Url).Length > 0)
            return Observe(await OpenOmfo(file, SetRange, token));
        if (file.GeneratedLinkProvider == null && FootballSelection(file.Url) is { Success: true } && FootballItem.IsMatch(file.Url.Fragment))
            return Observe(await OpenFootballFile(file, SetRange, token));
        if (IsNfomation(file.Url)) return Observe(await OpenNfomation(file, SetRange, token));
        if (IsNaughtyAmerica(file.Url) || IsNaughtyMachinima(file.Url))
            return Observe(await OpenNaughtyVideo(file, account, SetRange, token));
        if (file.GeneratedLinkProvider == null && IsNeoDebridFile(file.Url))
            return Observe(await OpenNeoDebridFile(file, SetRange, token));
        if (MySpassId(file.Url) != null) return Observe(await OpenMySpass(file, SetRange, token));
        if (IsMyDirtyVideo(file.Url)) return Observe(await OpenMyDirtyDownload(file, account, SetRange, token));
        if (PikPakShare(file.Url)?.Success == true && System.Web.HttpUtility.ParseQueryString(file.Url.Query)["fileid"] != null)
            return Observe(await OpenPikPak(file, SetRange, token));
        if (NetEaseSelection(file.Url).Kind is "song" or "mv")
            return Observe(await OpenNetEaseMusic(file, SetRange, token));
        if (IsMyMailInput(file.Url)) return Observe(await OpenMyMailFile(file, account, SetRange, token));
        if (IsMyDaddy(file.Url)) return Observe(await OpenMyDaddy(file, SetRange, token));
        if (file.MultcloudFileId != null || IsMultcloudDirect(file.Url))
            return Observe(await OpenMultcloud(file, SetRange, token));
        if (IsMountFile(file.Url)) return Observe(await OpenMountFileDownload(file, account, SetRange, token));
        if (IsMovieFap(file.Url)) return Observe(await OpenMovieFap(file, SetRange, token));
        if (IsMuchohentai(file.Url)) return Observe(await OpenMuchohentai(file, SetRange, token));
        if (IsModsTo(file.Url)) return Observe(await OpenModsTo(file, SetRange, token));
        if (IsSimsFile(file.Url)) return Observe(await OpenSimsFile(file, account, SetRange, token));
        if (IsMoguWp(file.Url) || IsMojeVideo(file.Url)) return Observe(await OpenMoguOrMoje(file, SetRange, token));
        if (file.MooncloudKey != null && MooncloudFolder(file.Url) != null)
            return Observe(await OpenMooncloudFile(file, account, SetRange, token));
        if (MochaSelection(file.Url) is { Success: true }) return Observe(await OpenMocha(file, SetRange, token));
        if (IsModelKarteiItem(file.Url)) return Observe(await OpenModelKarteiItem(file, account, SetRange, token));
        if (ModsFireSelection(file.Url) != null) return Observe(await OpenModsFireFile(file, account, SetRange, token));
        if (IsMixdropVideo(file.Url)) return Observe(await OpenMixdrop(file, SetRange, token));
        if (IsMixUploadTrack(file.Url)) return Observe(await OpenMixUpload(file, SetRange, token));
        if (IsMilfzr(file.Url)) return Observe(await OpenMilfzr(file, SetRange, token));
        if (IsMegaDpDownload(file.Url)) return Observe(await OpenMegaDpFile(file, SetRange, token));
        if (IsMegaGames(file.Url) || IsMegaWrzuta(file.Url)) return Observe(await OpenMegaPublishedFile(file, SetRange, token));
        if (file.FFilePage?.Provider is GetShared or Gigabaza or GirlShare) return Observe(await OpenGFormShare(file, SetRange, token));
        if (file.Hls == null && file.FFilePage?.Provider is (Xnxx or XnxxGold or XVideos))
            return Observe(await OpenXVideo(file, account, SetRange, token));
        if (IsXupFile(file.Url)) return Observe(await OpenXupFile(file, SetRange, token));
        if (file.Hls == null && (IsXtremeStream(file.Url) || IsXpornium(file.Url)))
            return Observe(await OpenXLinkedVideo(file, SetRange, token));
        if (file.Hls == null && file.FFilePage?.Provider == XHamster)
            return Observe(await OpenXHamsterVideo(file, account, SetRange, token));
        if (file.FFilePage?.Provider is FourShareVn or FourShared) return Observe(await OpenFourShareFile(file, account, SetRange, token));
        if (file.FFilePage?.Provider == ArdMediathek)
            return Observe(await OpenArdMediathekFile(file, account, SetRange, token));
        if (file.FFilePage?.Provider == Arte)
            return Observe(await OpenArteProgressive(file, SetRange, token));
        if (file.FFilePage?.Provider == Ddownload)
            return Observe(await OpenDdownload(file, account, SetRange, token));
        if (file.FFilePage?.Provider is DlUpload or DnbShare)
            return Observe(await OpenDlShare(file, SetRange, token));
        if (file.FFilePage?.Provider == Empflix)
            return Observe(await OpenEmpflix(file, SetRange, token));
        if (file.FFilePage?.Provider == GoPro && GoProLibrary.IsMatch(file.Url.AbsolutePath))
            return Observe(await OpenGoProBrowserDownload(file, account, SetRange, token));
        if (file.FFilePage?.Provider == Hanime) return Observe(await OpenHanimeFile(file, account, SetRange, token));
        if (file.FFilePage?.Provider == SeventySevenFile) return Observe(await OpenSeventySevenFile(file, account, SetRange, token));
        if (file.FFilePage?.Provider == EightMuses) return Observe(await OpenEightMusesFile(file, account, SetRange, token));
        if (file.FFilePage?.Provider == Pan116) return Observe(await OpenPan116(file, account, SetRange, token));
        if (file.FFilePage?.Provider == EighteenVr) return Observe(await OpenEighteenVr(file, account, SetRange, token));
        if (ZPublicationProvider(file.Url) != null) return Observe(await OpenZPublication(file, SetRange, token));
        if (file.FFilePage?.Provider == Zerofs) return Observe(await OpenZerofs(file, SetRange, token));
        if (file.Hls == null && ZdfKey.IsMatch(file.Url.Fragment) && ZdfSite(file.Url) != null)
            return Observe(await OpenZdfFile(file, SetRange, token));
        if (file.FFilePage?.Provider == Zbigz) return Observe(await OpenZbigzFile(file, account, SetRange, token));
        if (IsZapupload(file.Url)) return Observe(await OpenZapupload(file, SetRange, token));
        if (IsZaycevTrack(file.Url)) return Observe(await OpenZaycevTrack(file, SetRange, token));
        if (IsYumpuIssue(file.Url)) return Observe(await OpenYumpuFile(file, SetRange, token));
        if (IsYouPic(file.Url)) return Observe(await OpenYouPic(file, SetRange, token));
        if (IsYourFileStore(file.Url)) return Observe(await OpenYourFileStore(file, token));
        if (IsYourUpload(file.Url)) return Observe(await OpenYourUpload(file, SetRange, token));
        if (IsYandexAlbumPhoto(file.Url)) return Observe(await OpenYandexAlbumPhoto(file, SetRange, token));
        if (IsYapFile(file.Url)) return Observe(await OpenYapVideo(file, SetRange, token));
        if (IsYandePost(file.Url)) return Observe(await OpenYandeOriginal(file, SetRange, token));
        if (IsXImageSharing(file.Url)) return Observe(await OpenXImageSharing(file, SetRange, token));
        if (IsXiaoshenkeVideo(file.Url)) return Observe(await OpenXiaoshenkeVideo(file, SetRange, token));
        if (file.FFilePage?.Provider == XArt) return Observe(await OpenXArtFile(file, account, SetRange, token));
        if (file.FFilePage?.Provider == WunschCoupon) return Observe(await OpenWunschCoupon(file, token));
        if (file.Hls == null && WsjVideoId(file.Url) != null) return Observe(await OpenWsjVideo(file, SetRange, token));
        if (IsWrzutaSource(file.Url) && WrzutaFile.IsMatch(file.Url.AbsolutePath))
            return Observe(await OpenWrzutaFile(file, account, SetRange, token));
        if (IsWuShare(file.Url)) return Observe(await OpenWuShareFile(file, account, SetRange, token));
        if (file.FFilePage?.Provider == DriveIndexProvider) return Observe(await OpenDriveIndexFile(file, account, SetRange, token));
        if (IsWorldClip(file.Url)) return Observe(await OpenWorldClip(file, account, SetRange, token));
        if (IsWindShare(file.Url) || IsWikiFortio(file.Url)) return Observe(await OpenWFormFile(file, account, SetRange, token));
        if (file.Hls == null && WistiaId(file.Url).Length > 0) return Observe(await OpenWistia(file, SetRange, token));
        if (file.Hls == null && WMemberProvider(file.Url) != null) return Observe(await OpenWMemberMedia(file, account, SetRange, token));
        if (WeSenditSelection(file.Url).Transfer != null && WeSenditFileFragment.IsMatch(file.Url.Fragment))
            return Observe(await OpenWeSenditFile(file, SetRange, token));
        if (WebtoonSelection(file.Url).Episode != null && WebtoonPanel.IsMatch(file.Url.Fragment))
            return Observe(await OpenWebtoonPanel(file, SetRange, token));
        if (IsWallhavenSource(file.Url) || IsWallpaperCraftSource(file.Url)) return Observe(await OpenWallpaper(file, account, SetRange, token));
        if (WebShareSelection(file.Url).Kind == "file") return Observe(await OpenWebShareFile(file, account, SetRange, token));
        if (file.FFilePage?.Provider is Asdocs or Asfile or Beatexs or Bezsms or Bigwarp or BippUpload)
            return Observe(await OpenAnonymousShare(file, account, SetRange, token));
        if (file.FFilePage?.Provider is (AshemaleTube or BigCamTube) && IsPostVideoAddress(file.Url, file.FFilePage.Provider))
            return Observe(await OpenMemberMedia(file, file.FFilePage.Provider, account, SetRange, token));
        if (file.FFilePage is { Provider: Bang or EroticaVip } bang && IsBangPublishedFile(file.Url, bang.Provider))
            return Observe(await OpenMemberMedia(file, bang.Provider, account, SetRange, token));
        if (file.FFilePage?.Provider is AuntJudys or AvEntertainment or AvImageAccount or Bang or EroticaVip)
        {
            if (MemberDeliveryProvider(file.Url) is not { } provider)
                throw new IOException("The saved member download address is unavailable.");
            return Observe(await OpenMemberMedia(file, provider, account, SetRange, token));
        }
        if (NutstoreShareId(file.Url).Length > 0) return Observe(await OpenNutstoreFile(file, account, token));
        if (JpgFileId(file.Url).Length > 0) return Observe(await OpenJpgShare(file, SetRange, token));
        if (IsKemonoPostText(file.Url)) return Observe(await OpenKemonoText(file, token));
        if (file.FFilePage?.Provider == Fichier) return Observe(await OpenFichierPublic(file, SetRange, token, !askForDigest, account));
        if (file.FFilePage?.Provider == Bandcamp) return Observe(await OpenBandcampReceipt(file, SetRange, token));
        if (file.FFilePage != null) return Observe(await OpenFFilePage(file, account, SetRange, token));
        if (file.FexFile != null) return Observe(await OpenFexFile(file, SetRange, token));
        if (file.FastRegionalProvider != null) return Observe(await OpenFastRegionalFile(file, account, SetRange, token));
        if (file.Fast2ShareFileId != null) return Observe(await OpenFast2ShareFile(file, account, SetRange, token));
        if (file.FacebookPage != null) return Observe(await OpenFacebookAsset(file, account, SetRange, token));
        if (file.EvilAngelAsset) return Observe(await OpenEvilAngelFile(file, account, SetRange, token));
        if (file.ExtMatrixId != null) return Observe(await OpenExtMatrixFile(file, account, SetRange, token));
        if (file.EspafilesReferrer != null) return Observe(await OpenEspafiles(file, SetRange, token));
        if (file.EpubBookPage != null) return Observe(await OpenEpubBook(file, account, token));
        if (file.EromeReferrer != null) return Observe(await OpenEromeAsset(file, SetRange, token));
        if (file.EroProfilePage != null) return Observe(await OpenEroProfileAsset(file, account, SetRange, token));
        if (file.EmloadShare) return Observe(await OpenEmloadFile(file, account, SetRange, token));
        if (file.EmuDownloadPage != null) return Observe(await OpenEmuFile(file, account, SetRange, token));
        if (file.EPornerPage != null) return Observe(await OpenEPornerFile(file, account, SetRange, token));
        if (file.EdiskShare) return Observe(await OpenEdiskFile(file, account, SetRange, token));
        if (file.EasyuploadShare) return Observe(await OpenEasyupload(file, SetRange, token));
        if (file.EhImage) return Observe(await OpenEhImage(file, account, SetRange, token));
        if (file.DMediaSource != null) return Observe(await OpenDMedia(file, account, SetRange, token));
        if (file.DropMbShare != null) return Observe(await OpenDropMb(file, SetRange, token));
        if (SavedAkwamReferrer(file) is { } akwamPage)
            return Observe(await OpenAkwamDelivery(file, akwamPage, file.Url, SetRange, token));
        if (PublishedAudiomackReferrer(file) is { } audiomackPage)
            return Observe(await OpenPublishedAudiomack(file, audiomackPage, SetRange, token));
        if (file.FileAccount?.Provider == Bdsmlr && IsBdsmlrAsset(file.Url))
            return Observe(await OpenBdsmlrMemberAsset(file, account, SetRange, token));
        if (file.SavedHttpHeaders != null || file.ProtectedHttpHeaders != null || file.HttpPolicy?.UsePost == true)
        {
            var (savedHeaders, form) = ReadSavedHttpRequest(file);
            if (form != null)
            {
                if (range != null) throw new InvalidDataException("The saved POST download does not support file ranges.");
                return Observe(await OpenSavedHttpForm(file.Url, savedHeaders, form, token));
            }
            return Observe(await GetFollowing(file.Url, token, (request, address) =>
            {
                ApplySavedHttpHeaders(request, address, file.Url, savedHeaders, file.ProtectedHttpHeaders != null);
                SetRange(request, address);
            }));
        }

        if (file.RapidGatorFile != null)
            return Observe(await GetFollowing(file.Url, token, (request, address) =>
            {
                if (!RapidGatorMirror(address)) throw new InvalidDataException("Rapidgator redirected outside its download service.");
                SetRange(request, address);
            }));

        if (file.NexusMod != null)
            return Observe(await GetFollowing(file.Url, token, (request, address) =>
            {
                if (!NexusMirror(address)) throw new InvalidDataException("Nexus Mods redirected outside its download service.");
                SetRange(request, address);
            }));

        if (file.ModDbStart != null)
            return Observe(await OpenModDbDownload(file, SetRange, token));

        if (file.BookPage?.RequiresLoan == true)
            throw new InvalidDataException("Open the book on Archive.org to read the loan or download an encrypted copy when offered.");

        if (file.MegaPublicFile)
            return Observe(await OpenMegaContent(file, range, token));

        if (file.FichierApiFile)
            return Observe(await OpenFichierDownload(file.Url, SetRange, token));
        if (file.WaybackCapture)
            return Observe(await OpenWaybackCapture(file.Url, SetRange, token, exactReplay: true));
        if (file.PeerTube != null)
            return Observe(await GetFollowing(file.Url, token, (request, address) =>
            {
                if (!PeerTubeHttps(address)) throw new InvalidDataException("PeerTube redirected to an insecure address.");
                SetRange(request, address);
            }));

        if (file.PremiumizeExternalFile)
            return Observe(await OpenPremiumizeExternal(file.Url, SetRange, token));
        if (file.AllDebridFile != null)
            return Observe(await OpenAllDebridDownload(file.Url, SetRange, token));
        if (AllDebridDirectAddress(file.Url) is { } directAllDebrid)
            return Observe(await OpenAllDebridDownload(directAllDebrid, SetRange, token));
        if (file.SwissTransferFile != null)
            return Observe(await OpenSwissTransferFile(file.SwissTransferFile, SetRange, token));
        if (file.WeTransferFile != null)
            return Observe(await OpenWeTransferFile(file, SetRange, token));
        if (IsWorkuploadFile(file.Url))
            return Observe(await OpenWorkupload(file, SetRange, token));
        if (file.IcedriveFile != null)
            return Observe(await OpenIcedrive(file, SetRange, token));
        if (file.FilemailArchive != null)
            return Observe(await OpenFilemail(file, SetRange, token));
        if (file.PutIoFile != null)
            return Observe(await OpenPutIo(file, account, SetRange, token));
        if (file.SmashFile != null)
            return Observe(await OpenSmashFile(file, SetRange, token));
        if (UploadEePage(file.Url) != null)
            return Observe(await OpenUploadEe(file, SetRange, token));
        if (DropMeFilesPage(file.Url) != null)
            return Observe(await OpenDropMeFiles(file, SetRange, token));
        if (file.AbbyWintersFile != null)
            return Observe(await OpenAbbyWintersFile(file, account, SetRange, token));
        if (file.AbcMedia)
            return Observe(await OpenAbcMedia(file.Url, SetRange, token));
        if (file.AbstreamFile != null)
            return Observe(await OpenAbstream(file, account, SetRange, token));
        if (file.ADriveFile != null)
            return Observe(await OpenADrive(file, SetRange, token));
        if (IsADriveDelivery(file.Url))
            return Observe(await GetFollowing(file.Url, token, (request, target) =>
            {
                if (!IsADriveDelivery(target)) throw new IOException("ADrive redirected outside its public download service.");
                SetRange(request, target);
            }));
        if (IsAhMeOriginal(file.Url))
            return Observe(await GetFollowing(file.Url, token, (request, target) =>
            {
                if (!IsAhMeImageHost(target) || target.Scheme != "https")
                    throw new IOException("The image redirected outside the Ah-Me download service.");
                SetRange(request, target);
            }));
        if (file.PortalFile != null)
            return Observe(await OpenPortalFile(file, account, SetRange, token));
        if (file.AdultTimeAccount != null)
            return Observe(await OpenAdultTimeFile(file, account, SetRange, token));
        if (AkwamDownloadId(file.Url).Length > 0)
            return Observe(await OpenAkwam(file, SetRange, token));
        if (Al4aId(file.Url).Length > 0)
            return Observe(await OpenAl4a(file, SetRange, token));
        if (file.AlfafileAccountName != null)
            return Observe(await OpenAlfafile(file, account, SetRange, token));
        if (!file.RequiresAccount && AlfafileSelection(file.Url).Kind == "file")
            return Observe(await OpenPublicAlfafile(file, SetRange, token));
        if (IsAlfafilePublicDelivery(file.Url))
            return Observe(await OpenPublicAlfafileDelivery(file.Url, SetRange, token));
        if (file.Allsync != null)
            return Observe(await OpenAllsync(file, SetRange, token));
        if (IsAlphaEpisode(file.Url))
            return Observe(await OpenAlphaEpisode(file, SetRange, token));
        if (file.MetArtAccountName != null)
            return Observe(await (MetArtImageMarker.IsMatch(file.Url.Fragment)
                ? OpenMetArtCollectionImage(file, account, SetRange, token)
                : OpenMetArt(file, account, SetRange, token)));
        if (file.PervCity != null)
            return Observe(await OpenPervCity(file, account, SetRange, token));
        if (AndroidShareId(file.Url) != null)
            return Observe(await OpenAndroidFileHost(file, SetRange, token));
        if (UltimeSelection(file.Url)?.Success == true)
            return Observe(await OpenAnimeUltime(file, account, SetRange, token));
        if (AnimeGallerySelection(file.Url)?.Groups["kind"].Value == "img")
            return Observe(await OpenAnimeGalleryImage(file, SetRange, token));
        if (file.AnimeOutPublicFile != null)
            return Observe(await OpenAnimeOutPublicFile(file, SetRange, token));
        if (file.AnimeOutAccountName != null)
            return Observe(await OpenAnimeOut(file, account, SetRange, token));
        if (file.AnonfileAccountName != null || IsAnonfileDeSource(file.Url))
            return Observe(await OpenAnonfileDe(file, account, SetRange, token));
        if (file.AnonymousShare)
            return Observe(await OpenAnonymousShare(file, account, SetRange, token));
        if (file.AnotepadText || NotepadSelection(file.Url)?.Groups["kind"].Value == "note/download")
            return Observe(await OpenAnotepad(file, SetRange, token));
        if (IsApkMirrorPage(file.Url))
            return Observe(await OpenApkMirror(file, SetRange, token));
        if (file.FrameReviewFile != null)
            return Observe(await OpenFrameReview(file, SetRange, token));
        if (file.ArdAudioFile != null)
            return Observe(await OpenArdAudio(file, SetRange, token));
        if (file.BandcampTrack != null)
            return Observe(await OpenBandcamp(file, SetRange, token));
        if (file.DailyLeechFile != null)
            return Observe(await OpenDailyLeech(file, account, SetRange, token));
        if (IsDefinePage(file.Url))
            return Observe(await OpenDefine(file, SetRange, token));
        if (IsDesihoesPage(file.Url))
            return Observe(await OpenDesihoes(file, SetRange, token));
        if (file.DeviantArtFile != null)
            return Observe(await OpenDeviantArtwork(file, account, SetRange, token));
        if (PublishedDownloadProvider(file.Url) != null)
            return Observe(await OpenPublishedDownload(file, account, SetRange, token));
        if (IsEroUpload(file.Url))
            return Observe(await OpenEroUpload(file, account, SetRange, token));
        if (file.DociFileId != null)
            return Observe(await OpenDoci(file, account, SetRange, token));
        if (SharedDocumentSite(file.Url) != null)
            return Observe(await OpenSharedDocument(file, SetRange, token));
        if (IsDoodShare(file.Url))
            return Observe(await OpenDoodStream(file, account, SetRange, token));
        if (IsDouyinVideo(file.Url))
            return Observe(await OpenDouyin(file, SetRange, token));
        if (IsDownloadGgFile(file.Url))
            return Observe(await OpenDownloadGg(file, token));
        if (DownloadRuSelection(file.Url).Groups["kind"].Value == "files")
            return Observe(await OpenDownloadRu(file, SetRange, token));
        if (DegooSelection(file.Url) is { Share: not null, Item: not null })
            return Observe(await OpenDegoo(file, account, range, SetRange, token));
        if (file.DatoidFile != null)
            return Observe(await OpenDatoid(file, account, SetRange, token));
        if (IsDataHuFile(file.Url) || IsDataHuDirect(file.Url))
            return Observe(await OpenDataHu(file, account, SetRange, token));
        if (file.DanbooruFile != null)
            return Observe(await OpenDanbooru(file, account, SetRange, token));
        if (file.DailyMotionFile != null)
            return Observe(await OpenDailyMotion(file, account, SetRange, token));
        if (IsPublicDailyMotion(file.Url))
            return Observe(await OpenPublicDailyMotion(file, account, SetRange, token));
        if (file.CtDavAccountName != null)
            return Observe(await OpenCtDav(file, account, SetRange, token));
        if (file.CzechMedia != null)
            return Observe(await OpenCzechMedia(file, account, SetRange, token));
        if (file.CyberdropReferrer != null || IsCyberdropPageFile(file.Url) || IsCyberdropDirect(file.Url))
            return Observe(await OpenCyberdrop(file, SetRange, token));
        if (file.CopyCaseFile != null)
            return Observe(await OpenCopyCase(file, account, SetRange, token));
        if (file.GeneratedLinkAccountName != null)
            return Observe(await OpenGeneratedLink(file, account, SetRange, token));
        if (file.BaixarAccountName != null)
            return Observe(await OpenBaixar(file, account, SetRange, token));
        if (file.BoxbitAccountName != null || IsBoxbitFile(file.Url))
            return Observe(await OpenBoxbit(file, account, SetRange, token));
        if (BoxCaId(file.Url) is { Length: > 0 } boxCaId)
            return Observe(await OpenBoxCa(file, boxCaId, SetRange, token));
        if (IsBuzzShare(file.Url))
            return Observe(await OpenBuzzheavier(file, SetRange, token));
        if (IsBunkrFile(file.Url))
            return Observe(await OpenBunkr(file, SetRange, token));
        if (ByseId(file.Url) is { Length: > 0 } byseId)
            return Observe(await OpenByse(file, byseId, SetRange, token));
        if (IsCadoozDelivery(file.Url) && (IsCadoozVoucher(file.Url) ||
            FileNames.Extension(file.Name).Equals(".pdf", StringComparison.OrdinalIgnoreCase)))
            return Observe(await OpenCadooz(file, SetRange, token));
        if (CoubId(file.Url) is { Length: > 0 } coubId)
            return Observe(await OpenCoub(file, coubId, SetRange, token));
        if (JumpLoadsId(file.Url, "file").Length > 0)
            return Observe(await OpenJumpLoadsFile(file, account, SetRange, token));
        if (JordanSite(file.Url) != null && JordanScene.IsMatch(file.Url.AbsolutePath))
            return Observe(await OpenJordanMedia(file, account, SetRange, token));
        if (JioUploadId(file.Url).Length > 0) return Observe(await OpenJioUpload(file, SetRange, token));
        if (KinkShootId(file.Url).Length > 0) return Observe(await OpenKinkVideo(file, account, SetRange, token));
        if (KwikId(file.Url).Length > 0) return Observe(await OpenKwikFile(file, SetRange, token));
        if (KeepShareSite(file.Url) != null && !IsFileBoom(file.Url) && KeepShareFile.Match(file.Url.AbsolutePath).Success)
            return Observe(await OpenKeepShare(file, account, SetRange, token));
        if (KsharedId(file.Url, "file").Length > 0) return Observe(await OpenKsharedFile(file, account, SetRange, token));
        if (MixtapesTrackId(file.Url).Length > 0 || MixtapesAlbumId(file.Url).Length > 0)
            return Observe(await OpenMixtapesFile(file, account, SetRange, token));
        if (LinkBoxFileId(file.Url).Length > 0) return Observe(await OpenLinkBoxFile(file, account, SetRange, token));
        if (LiveDriveFileRoute(file.Url) is { } liveFile) return Observe(await OpenLiveDriveFile(file, liveFile, token));
        if (IsPostVideoAddress(file.Url, ManyVids) && ManyVidsVariant.IsMatch(file.Url.Fragment))
            return Observe(await OpenManyVidsFile(file, account, SetRange, token));
        if (IsMassTvFile(file.Url) || MassTvClipId(file.Url).Length > 0 && MassTvMarker.IsMatch(file.Url.Fragment))
            return Observe(await OpenMassTvFile(file, account, SetRange, token));
        if (IsMediaset(file.Url)) return Observe(await OpenMediasetFile(file, SetRange, token));
        if (IsManHub(file.Url)) return Observe(await OpenManHub(file, SetRange, token));
        if (IsMangaDex(file.Url) && MangaDexPage.IsMatch(file.Url.Fragment)) return Observe(await OpenMangaDexImage(file, SetRange, token));
        if (IsMangaReaderFile(file.Url)) return Observe(await OpenMangaReaderFile(file, SetRange, token));
        if (IsMakinaMania(file.Url)) return Observe(await OpenMakinaFile(file, account, SetRange, token));
        if (IsMaisUol(file.Url) || IsMajorGeeks(file.Url)) return Observe(await OpenMAudioAndSoftware(file, SetRange, token));
        if (IsLibGenFile(file.Url)) return Observe(await OpenLibGen(file, SetRange, token));
        if (IsLStoryPage(file.Url) && file.Url.Fragment == LStoryMarker) return Observe(await OpenLStory(file.Url, token));
        if (IsLGalleryItem(file.Url)) return Observe(await OpenLGalleryItem(file, SetRange, token));
        if (IsLCatalogDelivery(file.Url)) return Observe(await OpenLCatalogDelivery(file, SetRange, token));
        if (LFileProvider(file.Url) != null) return Observe(await OpenLPublishedFile(file, SetRange, token));
        if (IsKhArchive(file.Url)) return Observe(await OpenKhArchive(file, account, SetRange, token));
        if (IsKoofrFile(file.Url)) return Observe(await OpenKoofrFile(file.Url, SetRange, token));
        if (KrakenId(file.Url).Length > 0) return Observe(await OpenKrakenFile(file, account, token));
        if (IsJdLogAddress(file.Url)) return Observe(await OpenJdLog(file, account, token));
        if (IsJavHdPage(file.Url)) return Observe(await OpenJavHdTrailer(file, SetRange, token));
        if (JamendoRoute(file.Url)?.Groups["kind"].Value is "track" or "t")
            return Observe(await OpenJamendoTrack(file, SetRange, token));
        if (JumpshareFileId(file.Url).Length > 0)
            return Observe(await OpenJumpshareFile(file, SetRange, token));
        if (PublicKvsRoute(file.Url) != null)
            return Observe(await OpenPublicKvsVideo(file, account, SetRange, token));
        if (KvsProvider(file.Url) is { } kvsProvider)
            return Observe(await OpenKvsVideo(file, kvsProvider, account, SetRange, token));
        if (IsCamvaultPage(file.Url))
            return Observe(await OpenCamvault(file, account, SetRange, token));
        if (IsTakefileOrigin(WebDlOrigin, file.Url))
            return Observe(await OpenWebDlIndex(file, account, SetRange, token));
        if (CehennemId(file.Url) is { Length: > 0 } cehennemId)
            return Observe(await OpenCehennem(file, cehennemId, SetRange, token));
        if (file.CboxeraAccountName != null)
            return Observe(await OpenCboxera(file, account, SetRange, token));
        if (IsCivitaiDownload(file.Url))
            return Observe(await OpenCivitai(file, account, SetRange, token));
        if (ChipKind(file.Url) is "download" or "downloads")
            return Observe(await OpenChip(file, SetRange, token));
        if (IsChauFilePage(file.Url))
            return Observe(await OpenChauFile(file, SetRange, token));
        if (IsChomikujFilePage(file.Url))
            return Observe(await OpenChomikuj(file, account, SetRange, token));
        if (IsCloudGenicFile(file.Url))
            return Observe(await OpenCloudGenic(file, account, SetRange, token));
        if (file.Url.Fragment == CloudFamSavedShare && IsCloudFamShare(file.Url))
            return Observe(await OpenCloudFam(file, SetRange, token));
        if (ClypId(file.Url) is { Length: > 0 } clypId)
            return Observe(await OpenClyp(file, clypId, SetRange, token));
        if (MailCloudShare(file.Url) is { } mailCloudId)
            return Observe(await OpenMailCloud(file, mailCloudId, SetRange, token));
        if (CloudupId(file.Url) is { Length: > 0 } cloudupId && cloudupId[0] == 'i')
            return Observe(await OpenCloudup(file, cloudupId, SetRange, token));
        if (IsCnetProduct(file.Url))
            return Observe(await OpenCnet(file, SetRange, token));
        if (file.Url.Fragment == CoolRomSavedPage && CoolRomDomain(file.Url) != null)
            return Observe(await OpenCoolRom(file, SetRange, token));
        if (file.BestDebridFile != null)
            return Observe(await OpenBestDebrid(file, account, SetRange, token));
        if (file.BentBoxFile != null)
            return Observe(await OpenBentBox(file, account, SetRange, token));
        if (file.BilibiliFile != null)
            return Observe(await OpenBilibili(file, SetRange, token));
        if (BitChuteVideoId(file.Url) is { Length: > 0 } bitChuteId)
            return Observe(await OpenBitChute(file, bitChuteId, SetRange, token));
        if (BlockFileId(file.Url) is { } blockFileId)
            return Observe(await OpenBlockFile(file, blockFileId, SetRange, token));
        if (BooruDomain(file.Url) is { } booru && BooruPostId(file.Url).HasValue)
            return Observe(await OpenBooruPost(file, booru, SetRange, token));
        if (BbUploadId(file.Url) is { Length: > 0 } bbUploadId)
            return Observe(await OpenBbUpload(file, bbUploadId, SetRange, token));
        if (file.RequiresAccount && MemberDeliveryProvider(file.Url) is { } memberProvider)
            return Observe(await OpenMemberMedia(file, memberProvider, account, SetRange, token));
        if (IsArtStationAsset(file.Url) && file.Url.Scheme == "https")
            return Observe(await GetFollowing(file.Url, token, (request, address) =>
            {
                if (address.Scheme != "https" || !IsArtStationAsset(address))
                    throw new InvalidDataException("The portfolio file redirected outside ArtStation.");
                SetRange(request, address);
            }));
        if (IsAnyhentaiFile(file.Url) && file.Url.Scheme == "https")
            return Observe(await GetFollowing(file.Url, token, (request, address) =>
            {
                if (address.Scheme != "https" || !IsAnyhentaiFile(address))
                    throw new InvalidDataException("The video redirected outside its file service.");
                SetRange(request, address);
            }));
        if (IsFileTransferIoDownload(file.Url))
            return Observe(await OpenFileTransferIo(file.Url, SetRange, token));
        if (file.BoxShareFile != null) return Observe(await OpenBoxShareFile(file, SetRange, token));
        if (IsBoxDirectFile(file.Url) && file.Url.Scheme == Uri.UriSchemeHttps)
            return Observe(await OpenBoxDirectFile(file.Url, SetRange, token));
        if (file.RealDebrid != null)
            return Observe(await OpenRealDebridDownload(file.Url, SetRange, token));

        if (file.MetalinkMirrors != null)
            return Observe(await GetFollowing(file.Url, token, (request, uri) =>
            {
                if (uri.UserInfo.Length != 0 || file.Url.Scheme == Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException("The Metalink mirror redirected to an insecure address.");
                SetRange(request, uri);
            }));

        if (file.PostimagesPage != null)
        {
            var response = Observe(await GetFollowing(file.Url, token, (request, uri) =>
            {
                if (!IsPublishedFileDelivery(uri)) throw new InvalidDataException("Postimages redirected to an invalid address.");
                SetRange(request, uri);
                request.Headers.Referrer = file.PostimagesPage;
            }));
            if ((int)response.StatusCode is 403 or 404)
            {
                using (response) throw new InvalidDataException($"Server error {(int)response.StatusCode}");
            }
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                using (response) throw new PostimagesUnavailableException(response.Headers.RetryAfter);
            }
            return response;
        }

        if (file.GoFileFolder != null)
        {
            if (!CanUseGoFileAccount(file, account))
                throw new IOException("Select the saved GoFile account for this file.");
            if (file.RequiresAccount)
            {
                var response = Observe(await OpenGoFile(file, await GoFileToken(account, token), SetRange, token));
                status(response.IsSuccessStatusCode ? new AccountTransferStatus(AccountState.Connected) :
                    new AccountTransferStatus(AccountState.Attention, DescribeAccountResponse(response)));
                return response;
            }
            if (account != null)
            {
                try
                {
                    var response = Observe(await OpenGoFile(file, await GoFileToken(account, token), SetRange, token));
                    if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file))
                    {
                        status(new AccountTransferStatus(AccountState.Connected));
                        return response;
                    }
                    using (response) ReportAccountFallback(account, status, DescribeAccountResponse(response));
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException or CryptographicException or FormatException)
                {
                    ReportAccountFallback(account, status, DescribeAccountRequestError(ex));
                }
            }
            return Observe(await OpenGoFile(file, await GoFileToken(null, token), SetRange, token));
        }

        if (IsPixeldrainDownload(file.Url))
            return await OpenPixeldrain(file, account, SetRange, Observe, status, token);

        if (IsFilebinDownload(file.Url))
            return Observe(await OpenFilebin(file.Url, SetRange, token));
        if (IsSendspaceFile(file.Url) && account is { Enabled: true, Provider: Sendspace })
            return Observe(await OpenSendspaceAccount(file, account, SetRange, token));
        if (IsSendspaceFile(file.Url))
            return Observe(await OpenSendspace(file.Url, range == null ? null : SetRange, token));
        if (file.Url != null && file.Url == GoogleDriveDownloadAddress(file.Url))
            return Observe(await OpenGoogleDriveFile(file.Url, SetRange, token));
        if (GoogleWorkspaceExport(file.Url) is { Explicit: true } export)
            return Observe(await OpenGoogleWorkspaceFile(export, SetRange, token));
        if (IsDropboxDownloadAddress(file.Url) &&
            System.Web.HttpUtility.ParseQueryString(file.Url.Query)["dl"] == "1")
            return Observe(await GetFollowing(file.Url, token, (request, uri) =>
            {
                if (!IsDropboxDownloadAddress(uri))
                    throw new InvalidDataException("Dropbox redirected outside its HTTPS download service.");
                SetRange(request, uri);
            }));

        bool archiveFile = IsHost(file.Url, Archive);
        if (archiveFile && file.RequiresAccount && !CanUseArchiveAccount(file, account))
            throw new IOException("Select the saved Archive.org account for this file.");
        if (archiveFile && account?.Provider == Archive && account.Enabled)
        {
            try
            {
                var response = Observe(await GetArchiveSignedIn(file.Url, account, token, SetRange));
                if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file))
                {
                    status(new AccountTransferStatus(AccountState.Connected));
                    return response;
                }
                if (file.RequiresAccount)
                {
                    string error = DescribeAccountResponse(response);
                    status(new AccountTransferStatus(AccountState.Attention, error));
                    if (!response.IsSuccessStatusCode) return response;
                    using (response) throw new IOException(error);
                }
                using (response) ReportAccountFallback(account, status, DescribeAccountResponse(response));
            }
            catch (Exception ex) when (!file.RequiresAccount &&
                (ex is HttpRequestException or TimeoutException or InvalidDataException or CryptographicException or FormatException or CookieException))
            {
                ReportAccountFallback(account, status, DescribeAccountRequestError(ex));
            }
        }
        if (IsGameBananaDownload(file.Url))
            return Observe(await GetFollowing(file.Url, token, (request, address) =>
            {
                if (!IsGameBananaDownload(address))
                    throw new InvalidDataException("The GameBanana download redirected outside GameBanana.");
                SetRange(request, address);
            }));
        return Observe(await GetFollowing(file.Url, token, SetRange, cookies: new CookieContainer()));
    }

    private static void ReportAccountFallback(SavedAccount account, Action<AccountTransferStatus> status, string error)
    {
        status(new AccountTransferStatus(AccountState.Attention,
            $"The signed-in request to {account.Provider} failed. {error} Trying without the account."));
    }

    private static string DescribeAccountResponse(HttpResponseMessage response) => (int)response.StatusCode switch
    {
        401 => "The server returned HTTP 401 (authentication required).",
        403 => "The server returned HTTP 403 (access denied).",
        429 => "The server returned HTTP 429 (too many requests).",
        _ when response.IsSuccessStatusCode => "The server returned a web page instead of the file.",
        _ => $"The server returned HTTP {(int)response.StatusCode}."
    };

    private static string DescribeAccountRequestError(Exception error) => error switch
    {
        InvalidDataException or TimeoutException => error.Message,
        CookieException => "The site's sign-in cookie could not be read.",
        CryptographicException or FormatException => "The saved credential could not be read. Edit the account and re-enter it.",
        HttpRequestException { InnerException: WebException networkError } => $"The network request failed ({networkError.Status}).",
        _ => "The connection failed before the request returned a response."
    };

    private async Task<HttpResponseMessage> OpenGoFile(DownloadFile file, string credential,
        Action<HttpRequestMessage, Uri> setRange, CancellationToken token)
    {
        var response = await Send(file.Url);
        var access = file.GoFileAccess;
        if (access?.ProtectedPasswordHash != null ||
            (int)response.StatusCode is not (403 or 404 or 410))
            return response;
        DownloadFile current;
        try
        {
            current = access != null
                ? await FindCurrentGoFile(file, credential, token)
                : await FindGoFileBySavedDigest(file, credential, token);
        }
        catch
        {
            response.Dispose();
            throw;
        }
        if (current == null || current.Url == file.Url) return response;
        response.Dispose();
        return await Send(current.Url);

        Task<HttpResponseMessage> Send(Uri address) => GetFollowing(address, token, (request, uri) =>
        {
            setRange(request, uri);
            if (!IsTrustedGoFile(uri)) return;
            request.Headers.Referrer = file.GoFileFolder;
            request.Headers.UserAgent.ParseAdd(GoFileAgent);
            request.Headers.TryAddWithoutValidation("Cookie", "accountToken=" + credential);
        });
    }

    private async Task<HttpResponseMessage> SendForHeaders(HttpRequestMessage request, CancellationToken token)
    {
        try
        {
            Task<HttpResponseMessage> Send() => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            return savedHttpSpacing.TryGetValue(request.RequestUri.IdnHost.TrimEnd('.'), out var spacing)
                ? await spacing.Send(Send, token) : await Send();
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"No HTTP response arrived within {HttpResponseTimeoutSeconds} seconds.", ex);
        }
    }

    private async Task<HttpResponseMessage> GetFollowing(Uri uri, CancellationToken token,
        Action<HttpRequestMessage, Uri> headers = null, HttpMethod method = null, CookieContainer cookies = null)
    {
        Uri original = uri;
        for (int redirect = 0; redirect <= 12; redirect++)
        {
            using var request = new HttpRequestMessage(method ?? HttpMethod.Get, uri);
            headers?.Invoke(request, uri);
            if (cookies != null && uri.Scheme == Uri.UriSchemeHttps)
            {
                string value = cookies.GetCookieHeader(uri);
                if (IsSupportedSavedHttpHeader("Cookie", value, allowCredentials: true) && !request.Headers.Contains("Cookie"))
                    request.Headers.TryAddWithoutValidation("Cookie", value);
            }
            var response = await SendForHeaders(request, token);
            if (cookies != null && uri.Scheme == Uri.UriSchemeHttps && response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (string update in updates)
                    try { cookies.SetCookies(uri, update); }
                    catch (CookieException) { }
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null)
                return response;
            Uri target = new Uri(uri, response.Headers.Location);
            response.Dispose();
            if (!IsWeb(target) || cookies != null && !IsDiscoveryDestination(original, target))
                throw new InvalidDataException("The server redirected to an unsupported download address.");
            uri = target;
        }
        throw new InvalidDataException("The download address redirected too many times.");
    }

    internal static bool IsUnexpectedHtml(HttpResponseMessage response, DownloadFile file) =>
        response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml" &&
        FileNames.Extension(file.Name).ToLowerInvariant() is not (".html" or ".htm" or ".xhtml");

    internal static FtpWebRequest Ftp(Uri uri, string method, bool useTls = false)
    {
        var clean = new UriBuilder(uri) { UserName = "", Password = "" }.Uri;
        var request = (FtpWebRequest)WebRequest.Create(clean);
        request.Method = method;
        request.EnableSsl = useTls;
        request.UseBinary = true;
        request.KeepAlive = false;
        request.ServicePoint.ConnectionLimit = int.MaxValue;
        request.Timeout = 45000;
        request.ReadWriteTimeout = 45000;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            string[] user = uri.UserInfo.Split(new[] { ':' }, 2);
            request.Credentials = new NetworkCredential(Uri.UnescapeDataString(user[0]), user.Length > 1 ? Uri.UnescapeDataString(user[1]) : "");
        }
        return request;
    }

    private async Task<Dictionary<string, object>> GetJson(Uri uri, CancellationToken token)
    {
        using var response = await GetFollowing(uri, token);
        response.EnsureSuccessStatusCode();
        return Parse(await ReadText(response.Content, token));
    }

    private static async Task<string> ReadText(HttpContent content, CancellationToken token)
    {
        const long maximum = 64L * 1024 * 1024;
        using var stream = await content.ReadAsStreamAsync();
        using var data = new MemoryStream();
        var buffer = new byte[32768];
        int bytes;
        while ((bytes = await stream.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
        {
            if (data.Length + bytes > maximum) throw new InvalidDataException("This listing is larger than 64 MB.");
            data.Write(buffer, 0, bytes);
        }
        data.Position = 0;
        string charset = content.Headers.ContentType?.CharSet?.Trim('"');
        Encoding encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try { encoding = Encoding.GetEncoding(charset); }
            catch (ArgumentException) { }
        }
        using var reader = new StreamReader(data, encoding);
        return reader.ReadToEnd();
    }

    internal static Dictionary<string, object> Parse(string input) =>
        new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(input);
    private static Dictionary<string, object> Map(Dictionary<string, object> parent, string key) =>
        parent != null && parent.TryGetValue(key, out object value) ? value as Dictionary<string, object> : null;
    private static string Get(Dictionary<string, object> parent, string key) =>
        parent != null && parent.TryGetValue(key, out object value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
    private static long? Number(Dictionary<string, object> parent, string key) =>
        long.TryParse(Get(parent, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? Length(value) : null;
    internal static long? Length(long value) => value >= 0 ? value : null;
    internal static string Hex(byte[] data) => BitConverter.ToString(data).Replace("-", "").ToLowerInvariant();

    public void Dispose()
    {
        http.Dispose();
        megaSessionLock.Dispose();
        smashSessionLock.Dispose();
    }
}
