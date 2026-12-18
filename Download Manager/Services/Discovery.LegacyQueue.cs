using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string DirectHttpWrapper = "directhttp://";

    internal async Task<DownloadFile> ResolveQueuedCloudFile(DownloadFile file, string destination,
        SavedAccount account, CancellationToken token, Uri source)
    {
        if (file.EngineLink == null || file.Offline || file.DisabledByCrawler) return null;
        if (account?.Provider == BentBox && (GetBentBoxId(source).Length != 0 ||
            IsPostVideoAddress(DirectHttpAddress(file.Url?.OriginalString) ?? file.Url, BentBox)))
            return await ResolveQueuedBentBox(file, source, account, token);
        if ((JordanSites.Contains(file.EngineHost) || file.EngineHost == "julesjordancom") &&
            !(file.EngineHost == AuntJudys && MemberDeliveryProvider(file.Url) == AuntJudys))
        {
            var jordan = await ResolveQueuedJFile(file, source, destination, account, token);
            if (jordan != null || file.EngineHost != AuntJudys) return jordan;
        }
        if (IsLegacyUsenetJob(file) || file.EngineHost is Astraweb or Eweka or FreeDiscussions or FreeDiscussionsLegacy or GenericUsenet or Giganews or HitNews or ILoadUsenet or
            MaximumUsenet or NewsDemon or NewsGroupDirect or NewsHosting or PureUsenet or SnelUsenet or SunnyUsenet or ThunderNews or
            TweakNews or UsenetFarm or UsenetBucket or UsenetNow or Usenext or XsNews or XsUsenet or FiveEuroUsenet ||
            file.EngineHost == SimplyPremium && (IsDirectNzb(source) || IsDirectNzb(file.Url)))
            return await ResolveQueuedUsenet(file, source, destination, account, token);
        if (file.EngineHost is BaixarPremium or ComprarPremium || file.BaixarAccountProvider is BaixarPremium or ComprarPremium)
            return await ResolveQueuedBaixar(file, source, destination, account, token);
        if (file.EngineHost == BestDebrid || file.BestDebridFile != null)
            return await ResolveQueuedBestDebrid(file, source, account, token);
        if (account == null && file.EngineHost is TransferIt or "transferit" or "transferitcrawler") return RestoreQueuedTransferIt(file);
        if (file.EngineHost == AllDebrid && AllDebridDirectAddress(file.Url) != null)
        {
            var direct = await ResolveQueuedAllDebridDirect(file, destination, token);
            if (direct != null || account?.Provider != AllDebrid) return direct;
            return await ResolveQueuedAllDebrid(file, account, source, token, restoreDirect: true);
        }
        if (account?.Provider == AllDebrid && (file.EngineHost == AllDebrid || HasSavedAllDebridLink(file)))
            return await ResolveQueuedAllDebrid(file, account, source, token);
        if (account == null && IsSwissTransferQueue(file))
            return await ResolveQueuedSwissTransfer(file, source, destination, token);
        if (account == null && IsDirectHttpHost(file.EngineHost))
            return await ResolveQueuedChanFile(file, destination, token, retiredAddressOnly: true) ??
                (BandcampShowId(source).HasValue || BandcampShowId(file.SourceOverride).HasValue
                    ? await ResolveQueuedBandcamp(file, file.SourceOverride ?? source, destination, token) : null) ??
                await ResolveQueuedHttpAttachment(file, destination, source, token);

        var replacement = file.EngineHost switch
        {
            "palcomixcom" when account == null => await ResolveQueuedPalcomix(file, source, destination, token),
            PanBaidu => await ResolveQueuedBaidu(file, source, destination, account, token),
            Parteeey => await ResolveQueuedParteeey(file, source, destination, account, token),
            "paste2org" or "paste2orgcrawler" or "pastebincom" or "pastebincomcrawler" or "pastedco" or "pastehillcom" when account == null =>
                await ResolveQueuedPaste(file, source, destination, token),
            "pbsorg" or "pdfdrivecom" when account == null => await ResolveQueuedPbsOrPdf(file, source, destination, token),
            PeekVids or "peestreamcom" => await ResolveQueuedPeekOrPee(file, source, destination, account, token),
            "perfectgirlsxxx" or "pervclipscom" when account == null => await ResolveQueuedPublicKvs(file, source, destination, token),
            "photobucketcom" or "photobucketcomalbum" or "photobucketcomdirectimages" when account == null =>
                await ResolveQueuedPhotobucket(file, source, destination, token),
            "picbaroncom" or "pichostbiz" or "picstatecom" or "pimpandhostcom" or "pimpandhostcomalbum" or "pixhostto" or "pixhosttogallery"
                when account == null =>
                await ResolveQueuedIImage(file, source, destination, token),
            "picdropcom" or "picdropcomalbum" when account == null => await ResolveQueuedPicdrop(file, source, destination, token),
            Pinterest or "pinterestcomshorturl" => await ResolveQueuedPinterest(file, source, destination, account, token),
            Pixabay => await ResolveQueuedPixabay(file, source, destination, account, token),
            Pixiv or "pixivnetsketch" => await ResolveQueuedPixiv(file, source, destination, account, token),
            "playhydraxcom" when account == null => await ResolveQueuedHydrax(file, source, destination, token),
            "playmateto" when account == null => await ResolveQueuedPlaymate(file, source, destination, token),
            Playvids => await ResolveQueuedPlayvids(file, source, destination, account, token),
            Pliko or Pobierz => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            Pluralsight => await ResolveQueuedPluralsight(file, source, destination, account, token),
            Pobieraj => await ResolveQueuedPobieraj(file, source, destination, account, token),
            "ponyfm" when account == null => await ResolveQueuedPony(file, source, destination, token),
            "poopeegirlscom" or "porncideonline" when account == null =>
                await ResolveQueuedOPublishedAsset(file, source, destination, token),
            PornCom => await ResolveQueuedPornCom(file, source, destination, account, token),
            Pornbimbo => await ResolveQueuedKvsVideo(file, source, account, token),
            Pornbox => await ResolveQueuedPornbox(file, source, destination, account, token),
            "porn00org" or "pornalincom" or "porngemcom" or "porngocom" or "pornhatcom" when account == null =>
                await ResolveQueuedPublicKvs(file, source, destination, token),
            "porncomixinfo" or "porncomixinfonet" or "porncomixinfopornilikecomixcom" or "pornpicscom" when account == null =>
                await ResolveQueuedPComics(file, source, destination, token),
            "porndigcom" or "porndoecom" or "pornhdcom" or "pornhexcom" or "pornhitscom" or "pornhostcom" or
                "pornktube" or "pornlibcom" or Pornone or "pornoscc" or "pornozavrnet" =>
                await ResolveQueuedPPublished(file, source, destination, account, token),
            HubMedia or "pornhubcomvideocrawler" => await ResolveQueuedHub(file, source, destination, account, token),
            "pornflip.com" => await ResolveQueuedPlayvids(file, source, destination, account, token),
            "pornroleplay.org" or "pornroleplayorg" when account == null =>
                await ResolveQueuedBrowserRelay(file, source, destination, IsRoleplayPost, token),
            Porntn or Porntrex => await ResolveQueuedPublicKvs(file, source, destination, token, account),
            "porntrycom" or "porrfilmerbiz" when account == null => await ResolveQueuedPublicKvs(file, source, destination, token),
            "pornse" or "pornxpnet" when account == null => await ResolveQueuedPPublished(file, source, destination, account, token),
            "postimagesorg" or "postimagesorggallery" when account == null => await ResolveQueuedPostimages(file, source, token),
            Prefiles or PubgFile => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Prembox or RpNet or Proleech => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            "premiumizemezeverafolder" when account?.Provider == Zevera => await ResolveQueuedZCloud(file, source, destination, account, token),
            "premiumizemezeverafolder" when account?.Provider == Premiumize => await ResolveQueuedPremiumizeFile(file, source, account, token),
            PremiumTo => await ResolveQueuedPremiumTo(file, source, destination, account, token),
            "primeplus.pro" or "primepluspro" when account == null =>
                await ResolveQueuedBrowserRelay(file, source, destination, IsPrimePlusPage, token),
            "primemusicru" or "prntsc" when account == null => await ResolveQueuedPublishedPLeaf(file, source, destination, token),
            "privaterecordscom" or "privaterecords.com" or "private-records.com" or "privaterecords.life" or
                "webcamvau.com" or "privat-zapisi.biz" when account == null =>
                await ResolveQueuedPrivateRecords(file, source, destination, token),
            "przeklejorg" or "pscptv" or "puls4com" when account == null =>
                await ResolveQueuedPRegionalMedia(file, source, destination, token),
            "q32pw" when account == null => await ResolveQueuedQ32(file, source, destination, token),
            QtyFiles => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "raiplayitcrawler" when account == null => await ResolveQueuedRai(file, source, destination, token),
            Rapidb or Rapideo or Rapids or Rapidox or Rapidtraffic =>
                await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            RapidCloud or RapidFileShare or RapidshareIo or Rapidstone or RapidXCloud or RareFile or Rarlink =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "rappersin" when account == null => await ResolveQueuedRappers(file, source, destination, token),
            "readallcomics" or "readcomicsonlineru" when account == null => await ResolveQueuedRComic(file, source, destination, token),
            "realgfporncom" when account == null => await ResolveQueuedPPublished(file, source, destination, account, token),
            Recordbate or "recordbatecomprofile" or Recu or "recurbatecomprofile" or "rectubecom" or "redtubecom" =>
                await ResolveQueuedRecording(file, source, destination, account, token),
            Reddit or "redditcomcrawlerredditmedia" or "reddxxxcom" => await ResolveQueuedReddit(file, source, destination, account, token),
            "redgifscom" or "redgifscomcrawler" when account == null => await ResolveQueuedRedGifs(file, source, destination, token),
            RepackCloud or Robofile => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "researchgatenet" when account == null => await ResolveQueuedResearchGate(file, source, destination, token),
            "reverbnationcom" or "reverbnationcomhoster" or "rokfincom" when account == null =>
                await ResolveQueuedRPublishedMedia(file, source, destination, token),
            RomHustler or Romulation or "romhustlercrawler" or "romsgamesnet" =>
                await ResolveQueuedRomCatalog(file, source, destination, account, token),
            "rootzso" or "rootzsofolder" when account == null => await ResolveQueuedRootz(file, source, destination, token),
            "rozhlascz" or "rpnetbiz" or "rshrbchn" or "rule34pahealnet" or "rule34xxx" when account == null =>
                await ResolveQueuedRPublishedCollection(file, source, destination, token),
            "rtlbe" or "rtl.be" or "rtlcms" or "rtl.de" or "vox.de" or "frauenzimmer.de" or "vip.de" or "wetter.de" or
                "sport.de" or "kochbar.de" or "rtvees" or "rtve.es" or "rufoxru" or "rumblecom" or "rutuberu" or "rutuberudecrypter" when account == null =>
                await ResolveQueuedRBroadcaster(file, source, destination, token),
            "rule34us" when account == null => await ResolveQueuedRuleUs(file, source, destination, token),
            "rule34videocom" or "rule34videoplaylist" when account == null => await ResolveQueuedPublicKvs(file, source, destination, token),
            Safedock or Sakurafile or Savefiles or SbUpload =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Sharemods or Shareplace or SharingWtf or Silkfile or SendNow or Seedgrabber or StreamA2z or StreamHb or
                StreamRuby or StreamWish or Subyshare or SuperVideo or SyncsOnline =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "saintto" or "sainttofolder" when account == null => await ResolveQueuedSaint(file, source, destination, token),
            SankakuProvider => await ResolveQueuedSankaku(file, source, destination, account, token),
            SaveTvProvider => await ResolveQueuedSaveTv(file, source, destination, account, token),
            "satdlcom" or "scnlogeu" when account == null => await ResolveQueuedSRelay(file, source, destination, token),
            "servuscom" or "seventwodjcom" or "sex3com" or "sexalarabcom" or "sexbotcom" or "sextube6com" or "sextvxcom" or
                "sexucom" or "sexvidxxx" or "sexyandfunnycom" or "sexcomshortscrawler" or "sigmatvcom" or "sfilemobi" or
                _ when account == null && IsQueuedSPlayerHost(file.EngineHost) => await ResolveQueuedSMedia(file, source, destination, token),
            "serienstreamto" or "sex3comcrawler" or "sexcomcrawler" or "sexhdpics" or "sextbnet" or "shooshtimecomcrawler"
                when account == null => await ResolveQueuedSCollection(file, source, destination, token),
            ShahidProvider => await ResolveQueuedShahid(file, source, destination, account, token),
            ShutterstockProvider => await ResolveQueuedShutterstock(file, source, destination, account, token),
            "simfilesharenet" or "simfilesharenetfolder" when account == null =>
                await ResolveQueuedSimShare(file, token, source),
            "shortam" or "shortes" or "shortjamboink" or "shortpayorg" or "shortxlinkscom" or "shotzoncom" or "shrinkeme" or
                "shrinkserviceit" or "shrtflyvip" when account == null =>
                await ResolveQueuedShortFile(file, source, destination, token),
            SimplyDebrid or SimplyPremium => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            "sketchfab" or Sketchfab => await ResolveQueuedSketchfab(file, source, destination, account, token),
            SlideShare => await ResolveQueuedSlideShare(file, source, destination, account, token),
            "slideslivecom" or "simplehtmlbasedgalleryplugin" or "slushecomcrawler" or "smaletubecomgallery" or
                "snrlcm" or "solarmoviecr" when account == null => await ResolveQueuedSCatalog(file, source, destination, token),
            "simpletubes" or "eyny.com" or "eynycom" or "sledujtetocz" or "snotrcom" or "snipboardio" or "softpediacom" when account == null =>
                await ResolveQueuedSMedia(file, source, destination, token),
            "soundclickcom" or "soundclickcomcrawler" or "soundgasmnet" or "soundsnapcom" or "soundsnapcomcrawler"
                when account == null => await ResolveQueuedSAudio(file, source, destination, token),
            "soundcloudcom" or "soundcloudcomdecryptershorturls" => await ResolveQueuedSoundCloud(file, source, destination, account, token),
            SpankBang => await ResolveQueuedSpankBang(file, source, destination, account, token),
            "spastecom" or "spiegelde" when account == null => await ResolveQueuedSPublished(file, source, destination, token),
            "sproutvideocom" when account == null => await ResolveQueuedSprout(file, source, destination, token),
            "srfch" or "srfchcrawler" when account == null => await ResolveQueuedSrg(file, source, destination, token),
            "stashdecrypter" or "sta.sh" => await ResolveQueuedStash(file, source, destination, account, token),
            "stackstoragecom" or "stackstoragecomcrawler" when account == null => await ResolveQueuedStack(file, source, destination, token),
            StoragePortal => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            "streamablecom" or "streamcashto" or "streamclclick" or "streamflashsx" or "streamtapecom" or "stileprojectcom"
                when account == null => await ResolveQueuedSMedia(file, source, destination, token),
            "srbox" or "stayonlinepro" or "sternde" or "stileprojectcomdecrypter" or "streammdh" when account == null =>
                await ResolveQueuedSRegionalCollection(file, source, destination, token),
            StreamRecorder => await ResolveQueuedRecorder(file, source, destination, account, token),
            "studfilesnet" or "subsourcenet" or "subsourcenetcrawler" or "sugarsynccom" or "sunocom" when account == null =>
                await ResolveQueuedSPublishedFile(file, source, destination, token),
            SuicideGirls => await ResolveQueuedSuicideGirls(file, source, destination, account, token),
            "sunpornocom" or "superporncom" when account == null => await ResolveQueuedSMedia(file, source, destination, token),
            "svtse" or "sweetpornorg" or "swrmediathekdedecrypter" or "sxrnt" or "sxypixcom" when account == null =>
                await ResolveQueuedSNordic(file, source, destination, token),
            "swiftuploadscom" or "swiftuploadscomfolder" when account == null =>
                await ResolveQueuedSwiftFile(file, source, destination, token),
            SxyPrn => await ResolveQueuedSxyPrn(file, source, destination, account, token),
            TabooHeat => await ResolveQueuedEvilAngel(file, source, destination, account, token),
            "taiwebscom" or "taiwebscombr0wserscom" when account == null =>
                await ResolveQueuedTaiwebs(file, source, destination, token),
            Tb7 => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            "tedcom" or "tf1fr" => await ResolveQueuedTPublicMedia(file, source, destination, account, token),
            "tbcmv2" => await ResolveQueuedYoutube(file, source, destination, account, token),
            "tempsh" or "tendrivescom" or "tenfilescom" when account == null =>
                await ResolveQueuedTFilePage(file, source, destination, token),
            TeraBox or "teraboxurlshortener" => await ResolveQueuedTera(file, source, destination, account, token),
            TenStream or Terabytez or TheTube =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "terabytezorghelper" => await ResolveQueuedTerabytezRedirect(file, source, destination, account, token),
            "textupfr" when account == null => await ResolveQueuedPaste(file, source, destination, token),
            TezFiles => await ResolveQueuedTezFiles(file, source, destination, account, token),
            TheFilesLocker or TheUserCloud => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            TheyAreHuge or ThisVid or ThotHub => await ResolveQueuedPublicKvs(file, source, destination, token, account),
            "thisvidcomalbums" => await ResolveQueuedThisVidCollection(file, source, destination, account, token),
            "thinficom" or "thingiversecom" when account == null => await ResolveQueuedTCollection(file, source, destination, token),
            "thotporntv" or "threeadiskcom" or "ti1cacom" or "ti1cacomdecrypter" when account == null =>
                await ResolveQueuedTArchive(file, source, destination, token),
            "threecatcat" or "threeqvideo" when account == null => await ResolveQueuedThreeMedia(file, source, destination, token),
            TikTok => await ResolveQueuedTikTok(file, source, destination, account, token),
            "tinycc" or "tinyurlcom" when account == null => await ResolveQueuedShortFile(file, source, destination, token),
            "tktubecom" when account == null => await ResolveQueuedPublicKvs(file, source, destination, token),
            "tistorycom" or "topdocumentaryfilmscom" or "topkysk" when account == null =>
                await ResolveQueuedTPublication(file, source, destination, token),
            "titulkycom" or "tmzcom" or "tnaflixcom" or "tokyvideocom" or "tookapiccom" or "top4topio" or "toplikpl" or
                "trannyone" or "trannytubetv" when account == null => await ResolveQueuedTThirdAsset(file, source, destination, token),
            TouchMyWife => await ResolveQueuedEvilAngel(file, source, destination, account, token),
            TurboVid when account == null => await ResolveQueuedLegacyTurboVid(file, source, destination, token) ??
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Transfaze or TransferIoPl or Truefile or Tstorage or TurboVid =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "transfernownet" or "transfilesru" when account == null => await ResolveQueuedTTransferPage(file, source, destination, token),
            Transload or TwojLimit => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            "trendyporncom" or "turboviplaycom" when account == null => await ResolveQueuedTThirdAsset(file, source, destination, token),
            TriniMix or "trnmxzncm" => await ResolveQueuedTrini(file, source, destination, account, token),
            "trlink" when account == null => await ResolveQueuedShortFile(file, source, destination, token),
            TropicShare => await ResolveQueuedTropic(file, source, destination, account, token),
            Tube8 => await ResolveQueuedTThirdAsset(file, source, destination, token, account),
            "tubewolfcom" or "txxxcom" when account == null => await ResolveQueuedPublicKvs(file, source, destination, token),
            "tubeperverzijacom" or "tvshowsclub" when account == null =>
                await ResolveQueuedTEpisodeLinks(file, source, destination, token),
            "tvadbcm" or "tv.adobe.com" when account == null => await ResolveQueuedAdobeTv(file, source, destination, token),
            "turboimagehostcom" when account == null => await ResolveQueuedTurboImage(file, source, destination, token),
            "turkcealtyaziorg" or "tvigleru" when account == null => await ResolveQueuedTSubtitleOrVideo(file, source, destination, token),
            XPosts or "twitter.com" or "twittercomcrawler" or "twittercomshorturls" =>
                await ResolveQueuedXPost(file, source, destination, account, token),
            "twntnmmbrscm" => await ResolveQueuedTwentyOne(file, source, destination, account, token),
            "uafilecom" or UaFile or "uflashtv" or Uflash when account == null =>
                await ResolveQueuedUFileOrVideo(file, source, destination, token),
            "uboachannet" or Uboachan or "ubunikoelnde" or CologneLibrary when account == null =>
                await ResolveQueuedUPublicCollection(file, source, destination, token),
            "uiiio" when account == null => await ResolveQueuedShortFile(file, source, destination, token),
            "uiporncom" when account == null => await ResolveQueuedPublicKvs(file, source, destination, token),
            "unknownpornscript1" or "unknownpornscript1crawler" or "unknownpornscript4" or "unknownpornscript8" or
                "unknownpornscript8crawler" or "unknownpornscript9" when account == null =>
                await ResolveQueuedUVideo(file, source, destination, token),
            UpLoadIo or Up4fun or Up4stream or Upbolt =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "up2share" or Up2Share or "upcloudsto" or UpClouds or "upfilesio" or "upfilesiofolder" or UpFiles or
                "uploadgcom" or "uploadgcomfolder" or Uploadg or "uploadsru" or UploadsRu or "uplodashcom" or Uplodash or
                "upskirttv" or Upskirt or "uuploadir" or Uupload
                when account == null => await ResolveQueuedUpPublicFile(file, destination, token, source),
            "upfilevn" or UpFileVn or "uploadcafecom" or UploadCafe or "uploadcity" or UploadCity when account == null =>
                await ResolveQueuedUUploadFile(file, source, destination, token),
            "upload18to" or Upload18 when account == null => await ResolveQueuedTThirdAsset(file, source, destination, token),
            Up4ever or UploadTn or Upload42 or UploadAo or UploadCloud or UploadFlix or UploadHive or UploadHub or UploadKing or
                UploadMall or UploadRar or UploadsCloud or Uploady or UplodIr or Uptomega or Upzur or Uqload or "uqloadcom" or
                "uqload.com" or Usersdrive => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            UploadedPremiumLink => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            "uploaderjp" or "uploaderjpfolder" or UploaderJp when account == null =>
                await ResolveQueuedUploaderJp(file, source, destination, token),
            "vdiskweibocom" or "veryfreeporncom" or "vexfilecom" or "vidarato" or "vidblecom" or
                "vidcloudstreameeeeee" or "videacesky" or "videocelebsnet" or "videogoogle" or "videohaberturkcom" or
                "videopresscom" or "videosectioncom" or "videossapo" or "videqcom" or "vidsmyspacecom" or "vidsonicnet" or
                "vidsst" or "vidyardcom" or "vixeoio" or "vizeyco" or "vjavcom" or "vocaroocom" or "vpornotv" or "vxxxcom"
                when account == null =>
                await ResolveQueuedVPublicAsset(file, source, destination, token),
            "vidbasictop" or "videofloppycom" when account == null =>
                await ResolveQueuedVVideoMirrors(file, source, destination, token),
            Vedbam or Veev or Vidello or Vidhide or Vidmoly or Vidnest or "vidnestio" or Vidoza or Vidshar or
                Vidroba or "vidrobacom" or VidSpeed or Vidzy or Vinovo or "vinovoto" or Vipfile or Vipr or Voe or
                "voesxcrawler" or Vtube or Vudeo =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "vidsrccrawler" or "viet69net" when account == null =>
                await ResolveQueuedVEmbedded(file, source, destination, token),
            "vipergirlsto" or "vipergirlstoboard" when account == null =>
                await ResolveQueuedViper(file, source, destination, token),
            "vivatv" or "vivatvdecrypt" when account == null => await ResolveQueuedViva(file, source, destination, token),
            Wallhaven or "wallpaperscraftcom" or "watchmdhto" or "wcoforever" or "wcostream" or "webcamsbabecom" or "webde" or
                "webmsharecom" or "weltdemediathek" or "wickedsicktv" or "worldstarhiphopcom" or "worldstarhiphopcomdecrypter" =>
                await ResolveQueuedWMedia(file, source, destination, account, token),
            "webtoonscom" or "wiadomosciplesspl" or "wikifeetcom" or "wildpornstarscomcrawler" or "wrdprss" when account == null =>
                await ResolveQueuedWCollection(file, source, destination, token),
            "webarchiveorg" when account == null =>
                await ResolveQueuedHttpAttachment(file, destination, source, token),
            Wayshare or Wetafiles or Wipfiles or WorldFiles or Wrzucaj or Wupfile =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            WhatBoysWant or Whoreshub or WorldSex => await ResolveQueuedWMemberMedia(file, source, destination, account, token),
            Wicked => await ResolveQueuedEvilAngel(file, source, destination, account, token),
            "wikifortiocom" or WikiFortio or Windfiles => await ResolveQueuedWFormFile(file, source, destination, account, token),
            "wistiacom" or Wistia or "wsjcom" when account == null => await ResolveQueuedWPlayer(file, source, destination, token),
            WorldDebrid => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            WorldClips or Wrzuta or "wrzutanetfolder" or WuShare =>
                await ResolveQueuedWRegionalFile(file, source, destination, account, token),
            "wunschgutscheincouponcrawler" or "wunschgutscheincoupondownload" when account == null =>
                await ResolveQueuedWunschCoupon(file, source, destination, token),
            XArt or "xart" => await ResolveQueuedXArt(file, source, destination, account, token),
            "xboorucom" or "xbooru.com" when account == null => await ResolveQueuedBooru(file, source, destination, token),
            "xbabecom" or "xcafecom" or "xchinaco" or "xcumcom" or "xeroticacom" or "xfreecom" or "xtitscom" or
                "xxxbunkercom" or "xxxsexzoocom" or "xxxtube" when account == null =>
                await ResolveQueuedXPublicMedia(file, source, destination, token),
            "xchinacocrawler" or "xiaoshenkenetcrawler" or "xpornto" when account == null =>
                await ResolveQueuedXCollection(file, source, destination, token),
            Xdisk or Xenupload or XFileSharing or Xubster or XVideosSharing =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            XEmpire => await ResolveQueuedEvilAngel(file, source, destination, account, token),
            XFreeHd => await ResolveQueuedWMemberMedia(file, source, destination, account, token),
            XHamster or "xhamstergallery" or "xhamstershorturls" =>
                await ResolveQueuedXHamster(file, source, destination, account, token),
            "xiaoshenkenet" or Xiaoshenke or "ximagesharingcom" or XImageSharing or "xporniumnet" or "xtremestreamco" or XtremeStream
                when account == null => await ResolveQueuedXPlayerOrImage(file, source, destination, token),
            "xkcdcom" or "xkcd.com" when account == null => await ResolveQueuedXkcd(file, source, destination, token),
            Xnxx or XnxxGold or XVideos or "xvideoscomprofile" =>
                await ResolveQueuedXVideo(file, source, destination, account, token),
            Xt7 => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            Xup or "xupin" or "xpnfldr" when account == null => await ResolveQueuedXup(file, source, destination, token),
            "yandere" or YandeRe when account == null => await ResolveQueuedYande(file, source, destination, token),
            "yandexalbum" or "yapfilesru" or "youpiccom" or "yourfilestorecom" or "youruploadcom" when account == null =>
                await ResolveQueuedYFile(file, source, destination, token),
            Yetifile or "ninefile.com" => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "yogapornnet" or "youjizzcom" or "youkucom" or "youporncom" or "youramateurporncom" or "yourlustcom" or
                "yourporntubecom" or "yuvutucom" when account == null => await ResolveQueuedYMedia(file, source, destination, token),
            "younowcom" or "younowcomchannel" when account == null => await ResolveQueuedYouNow(file, source, destination, token),
            YouTube or "youtubedashv2" => await ResolveQueuedYoutube(file, source, destination, account, token),
            Youtv => await ResolveQueuedYoutv(file, source, destination, account, token),
            "yumpucom" or Yumpu when account == null => await ResolveQueuedYumpu(file, source, destination, token),
            Zapisz or Zevera or Zbigz =>
                await ResolveQueuedZCloud(file, source, destination, account, token),
            "zapuploadtop" or Zapupload or "zaycevnet" or "zaycevnetcrawler" or Zaycev or "zerofslink" or Zerofs when account == null =>
                await ResolveQueuedZPublicFile(file, source, destination, token),
            "zdfdemediathek" or "zdf.de" or "zdfmediathekdecrypter" or "zdfmediathekshorturlskurzzdf" or
                "zdfmediathekshorturlsmaithinkx" when account == null => await ResolveQueuedZdf(file, source, destination, token),
            ZeroToleranceFilms => await ResolveQueuedEvilAngel(file, source, destination, account, token),
            "zincdrivecom" or "zmagscom" or "zoomus" when account == null =>
                await ResolveQueuedZPublication(file, source, destination, token),
            "zopharnet" or "zopharnetcrawler" or "zpastenet" when account == null =>
                await ResolveQueuedZCollection(file, source, destination, token),
            "zovoink" when account == null => await ResolveQueuedShortFile(file, source, destination, token),
            TenGb or "tengbdownload" or OneCloudFile or OneFileSharing or OneVid =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Pan116 or "onehundretsixteenpanxyz" or EighteenVr or "badoinkvrcom" or TwoBay or FourShareVn or FourShared or SeventySevenFile =>
                await ResolveQueuedNumberedFile(file, source, destination, account, token),
            _ when TakefileProviders.Contains(file.EngineHost) =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            EightMuses => await ResolveQueuedEightMuses(file, source, destination, account, token),
            Odysee or "odyseecom" when account == null => await ResolveQueuedOdysee(file, source, destination, token),
            OkRu => await ResolveQueuedOkVideo(file, source, destination, account, token),
            "okxxx" or "omfospace" when account == null => await ResolveQueuedOHostedFile(file, source, destination, token),
            OldGames => await ResolveQueuedOldGames(file, source, destination, account, token),
            "onefootballcom" when account == null => await ResolveQueuedFootball(file, source, destination, token),
            "onetwothreevideonl" or "onexcom" or "onfca" when account == null =>
                await ResolveQueuedOPublishedAsset(file, source, destination, token),
            OnlineTvRecorder or OtrFiles or OtrDatenkeller => await ResolveQueuedOtr(file, source, destination, account, token),
            Opdeb => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            "open3dlabcom" or "open3dlabcomcrawler" when account == null =>
                await ResolveQueuedOpen3d(file, source, destination, token),
            OpenDrive => await ResolveQueuedOpenDrive(file, source, destination, account, token),
            "opensubtitlesorg" when account == null => await ResolveQueuedOpenSubtitles(file, source, destination, token),
            Oracle => await ResolveQueuedOracle(file, source, destination, account, token),
            "orangedoxcom" when account == null => await ResolveQueuedOrangeDox(file, source, token),
            "orfat" or "orfmediathek" when account == null => await ResolveQueuedOrf(file, source, destination, token),
            OsakaMotion => await ResolveQueuedOsaka(file, source, destination, account, token),
            "otakuattitudenet" or "otakuattitudenetcrawler" or "otakuattitudenetsinglevideo" when account == null =>
                await ResolveQueuedOtaku(file, source, destination, token),
            NaughtyAmerica or NaughtyMachinima => await ResolveQueuedNaughtyVideo(file, source, destination, account, token),
            NhentaiTo or NhentaiXxx or "nhentainetcrawler" => await ResolveQueuedNhentaiImage(file, source, destination, account, token),
            NicoVideo or "nicovideojp" => await ResolveQueuedNico(file, source, destination, account, token),
            "nnmt" when account == null => await ResolveQueuedNnm(file, source, destination, token),
            "ninecloudus" or "ninegagcom" or "nonktubecom" or "ntvde" or "nubilefilmscom" when account == null =>
                await ResolveQueuedNPublishedMedia(file, source, destination, token),
            NoPremium => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            NovaFile => await ResolveQueuedNovaFile(file, source, destination, account, token),
            "novelcoolcom" or "novelcoolcomcrawler" when account == null => await ResolveQueuedNovelCool(file, source, destination, token),
            "nzbindexcom" or "nzbkingcom" => await ResolveQueuedNzbIndexEntry(file, source, destination, account, token),
            Newgrounds => await ResolveQueuedNewgrounds(file, source, destination, account, token),
            NeoDebrid => await ResolveQueuedNeoDebrid(file, source, destination, account, token),
            "newlunarrepublicfr" when account == null => await ResolveQueuedLunarMedia(file, source, destination, token),
            "nformationnet" when account == null => await ResolveQueuedNfomation(file, source, destination, token),
            Nelion or NetnaijaFiles => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            MagentaMusic or "magentamusikde" or MaisUol or "maisuolcombr" or MajorGeeks or "majorgeekscom" or "majorgeekscomcrawler"
                when account == null => await ResolveQueuedMAudioAndSoftware(file, source, destination, token),
            ManHub or "manhubcom" or "mediadelivery.net" or "mediadeliverynet" when account == null =>
                await ResolveQueuedMPublicVideo(file, source, destination, token),
            "mangafox" or "mangahomecomcrawler" or "mangakakalot" or "mangatowncom" or "mangatowncomcrawler" when account == null =>
                await ResolveQueuedMangaImage(file, source, destination, token),
            "mambahuyambacom" when account == null => await ResolveQueuedPublicKvs(file, source, destination, token),
            MakinaMania => await ResolveQueuedMakina(file, source, destination, account, token),
            "mangadexorg" when account == null => await ResolveQueuedMangaDex(file, source, destination, token),
            ManyVids => await ResolveQueuedManyVids(file, source, destination, account, token),
            MassTv => await ResolveQueuedMassTv(file, source, destination, account, token),
            MathWorks or "mathworkscom" when account == null => await ResolveQueuedMathWorks(file, source, destination, token),
            "mediacccde" or CccDomain when account == null => await ResolveQueuedCcc(file, source, destination, token),
            "mediasetplaymediasetit" when account == null => await ResolveQueuedMediaset(file, source, destination, token),
            MegaDebrid or Mobilism or Multiup or MultiVip or MyDebrid =>
                await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            MulheresVip => await ResolveQueuedKvsVideo(file, source, account, token),
            "multcloudcom" when account == null => await ResolveQueuedMultcloud(file, source, destination, token),
            "music163com" or NetEaseMusic when account == null => await ResolveQueuedNetEaseMusic(file, source, destination, token),
            MyMail => await ResolveQueuedMyMail(file, source, destination, account, token),
            "mydaddycc" or "myspassde" or "myspassdecrawler" when account == null =>
                await ResolveQueuedMyVideo(file, source, destination, token),
            MyDirtyHobby => await ResolveQueuedMyDirtyHobby(file, source, destination, account, token),
            MyPervyFamily => await ResolveQueuedEvilAngel(file, source, destination, account, token),
            "mypikpakcom" or "mypikpakcomcrawler" when account == null => await ResolveQueuedPikPak(file, source, destination, token),
            "myspacecom" or "mysiteripcom" when account == null => await ResolveQueuedMyGallery(file, source, destination, token),
            "mikserinet" when account == null => await ResolveQueuedMikseri(file, source, destination, token),
            "milffoxcom" when account == null => await ResolveQueuedPublicKvs(file, source, destination, token),
            "milfzrcom" or "missavcom" or "missavcomcrawler" or "mixdropco" or "mixuploadorg" when account == null =>
                await ResolveQueuedMixMedia(file, source, destination, token),
            "mixoticnet" when account == null => await ResolveQueuedMixotic(file, source, destination, token),
            Mixcloud => await ResolveQueuedMixcloud(file, source, destination, account, token),
            "mochamy" or "mochamyfolder" when account == null => await ResolveQueuedMocha(file, source, destination, token),
            ModelKartei => await ResolveQueuedModelKartei(file, source, destination, account, token),
            ModsFire => await ResolveQueuedModsFire(file, source, destination, account, token),
            "modsto" or ModsTo when account == null => await ResolveQueuedModsTo(file, source, destination, token),
            ModTheSims when account == null || SimsHosts.Contains(account.Provider, StringComparer.OrdinalIgnoreCase) =>
                await ResolveQueuedSims(file, source, destination, account, token),
            "moguwpcom" or "mojevideosk" when account == null => await ResolveQueuedMoguOrMoje(file, source, destination, token),
            Mooncloud => await ResolveQueuedMooncloud(file, source, destination, account, token),
            MountFile => await ResolveQueuedMountFile(file, source, destination, account, token),
            "moviefapcom" or "muchohentaicom" when account == null => await ResolveQueuedMovingMedia(file, source, destination, token),
            "mtlnk" when account == null => await ResolveQueuedMetalink(file, source, destination, token),
            MegaCrypter or "megacrypter" when account == null => await ResolveQueuedMegaCrypter(file, source, destination, token),
            GoUrl or "mfs_shorturlscript" when account == null => await ResolveQueuedGoUrl(file, source, destination, token),
            "megadpua" or "megadpuafolder" or "megagamescom" or "megawrzutapl" when account == null =>
                await ResolveQueuedMegaPublished(file, source, destination, token),
            Megaload => await ResolveQueuedMegaload(file, source, destination, account, token),
            "metartcrawler" => await ResolveQueuedMetArtCollection(file, source, destination, account, token),
            "microsoftcom" or "microsoftcomcrawler" or "microsoftcomshorturlcrawler" when account == null =>
                await ResolveQueuedMicrosoftDownload(file, source, destination, token),
            _ when IShareCanonical(file.EngineHost) is MediaCm or MediaFilesCc or Mega4Upload or MegaDb or Mexa or Miravd or MixShared or
                Modsbase or Moondl or Mp4Plus or Mp4Upload or MundofileCom or MundofileInfo or Mwdy or Myfiles or MyQloud =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            LeechAll or Linkgen or LinkSnappy or LinksVip =>
                await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            LinkBox or "linkboxtocrawlershorturls" =>
                await ResolveQueuedLinkBox(file, source, destination, account, token),
            LiveMixtapes => await ResolveQueuedLiveMixtapes(file, source, destination, account, token),
            LiveDrive or "livedrivecom" or "livedrivecomfolder" when account == null =>
                await ResolveQueuedLiveDrive(file, source, destination, token),
            LoadMe or "loadmecc" or Hostr or "localhostr.com" or "localhostrcom" or Loadvid or "loadvidcom" when account == null =>
                await ResolveQueuedLPublishedFile(file, source, destination, token),
            "libgeninfo" or "libgencrawler" when account == null => await ResolveQueuedLibGen(file, source, destination, token),
            LezLegacy or "lezlezlezcom" or LhTranslation or "lhtranslation" or Likee or "likeevideo" or Listal or "listalcom" or
                LiteApks or "liteapkscom" or "liteapkscomcrawler" when account == null =>
                await ResolveQueuedLCatalog(file, source, destination, token),
            LStorySite or "literoticacom" or LGallerySite or "lusciousnet" or "lusciousnetalbum" when account == null =>
                await ResolveQueuedLReading(file, source, destination, token),
            "linkcrawlerdeephelper" when account == null && (HasExplicitDirectHttpAddress(file) ||
                file.Size is > 0 && !file.HasEstimatedSize || ReadQueuedChecksum(file) != null) =>
                await ResolveQueuedHttpAttachment(file, destination, source, token),
            "linktl" or "locknexcom" when account == null =>
                await ResolveQueuedLRelay(file, source, destination, token),
            Larhu or "larhucom" or "larhu.com" or LoadedFiles or Loadstar or LuluStream =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when IShareCanonical(file.EngineHost) is LoadedFiles or LuluStream =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "kamababacom" or "kamababacomcrawler" or "kvsdemocom" when account == null =>
                await ResolveQueuedPublicKvs(file, source, destination, token),
            _ when account == null && file.EngineHost?.StartsWith("kernelvideosharing", StringComparison.Ordinal) == true =>
                await ResolveQueuedPublicKvs(file, source, destination, token),
            KeepShare or "keep2share.cc" or "keep2shareccdecrypter" or "k2share.cc" or "keep2s.cc" or "keep2.cc" or
                Kshared or Kraken or "krakenfilescom" or "koofrnet" or "koofrnetfolder" or "koofr.net" =>
                await ResolveQueuedKShare(file, source, destination, account, token),
            Katfile or Kenfiles or Koramaup or "kfs.space" =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when IShareCanonical(file.EngineHost) == Katfile =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "katholischde" or Katholisch or "kikadecrawler" or Kika when account == null =>
                await ResolveQueuedKBroadcaster(file, source, destination, token),
            _ when account == null && (file.EngineHost is "kemonoparty" or "kemonopartycrawler" || KemonoDomains.Contains(file.EngineHost)) =>
                await ResolveQueuedKemono(file, source, destination, token),
            KhInsider => await ResolveQueuedKhMusic(file, source, destination, account, token),
            Kink => await ResolveQueuedKinkVideo(file, source, destination, account, token),
            "kwikcx" or "kwik.cx" or "kwik.si" when account == null =>
                await ResolveQueuedKwik(file, source, destination, token),
            "jamendocom" or "jamendocomcrawler" or "jamendo.com" or Jumpshare or "jumpsharecom" or "jumpsharecomcrawler" or "jmp.sh" or
                "jpgchurch" or "jpgchurchcrawler" or "jpg.church" or "goonbox.cr" or "jiouploadxyz" or "jioupload.xyz" or
                "javhdcom" or "javhdcomcrawler" or JavHd or JavyNow or "javynowcom" or
                "jizzbunkercom" or "jizzbunker.com" or "joyreactor" or "jdlog" or Nutstore or JumpLoads or GoLoady =>
                await ResolveQueuedJFile(file, source, destination, account, token),
            Javbangers or "japanwhorescom" or "javwhores.com" =>
                await ResolveQueuedKvsVideo(file, source, account, token, Javbangers),
            JubaGet or JubaGetAlias => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            "justpasteit" or "justpaste.it" or "jpst.it" when account == null =>
                await ResolveQueuedJustPaste(file, source, destination, token),
            "googledrivedirectoryindexcrawler" or DriveIndexProvider =>
                await ResolveQueuedDriveIndex(file, source, account, token),
            "googlephotos" or "googlephotoscrawler" or GooglePhotos when account == null =>
                await ResolveQueuedPublishedFile(file, source, destination, null, token),
            "gronkhtv" or Gronkh or "gxplayerxyz" or GxPlayer when account == null =>
                await ResolveQueuedGStream(file, source, destination, token),
            "grosfichierscomfolder" or "gta5modscom" when account == null =>
                await ResolveQueuedGAttachment(file, source, destination, token),
            HamburgOne or "hamburg1de" or HdPorn92 or "hdporn92com" or HqMatureTube or "hqmaturetubecom" or
                HqPorner or "hqpornercom" or "hqpornerpro.com" when account == null =>
                await ResolveQueuedHMediaArticle(file, source, destination, token),
            Hanime or "hanimetvcrawler" => await ResolveQueuedHBrowserMedia(file, source, destination, account, token),
            HotPornFile or "hotpornfileorg" when account == null =>
                await ResolveQueuedHotPornFile(file, source, destination, token),
            "hubcloud.foo" or "hubcloudfoo" when account == null =>
                await ResolveQueuedHubCloud(file, source, destination, token),
            "hqqtv" or "hqq.tv" or "hqq.watch" or "waaw.tv" when account == null =>
                await ResolveQueuedHBrowserMedia(file, source, destination, null, token),
            Harefile or HdVk or Hot4Share or Hotlink or HxFile or "redirect.codes" =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when HdVidDomains.Contains(file.EngineHost) || HexloadDomains.Contains(file.EngineHost) =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Hatfile => await ResolveQueuedPublishedFile(file, source, destination, account, token),
            Foundry or HitFile or Hypnotube or HyperFileShare =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            HiDrive or "hidrivecom" or "hidrivecomcrawler" when account == null =>
                await ResolveQueuedHiDrive(file, source, destination, token),
            Hightail or "hightailcom" or "hightailcomdecrypter" when account == null =>
                await ResolveQueuedHightail(file, source, destination, token),
            HighWay or "highwaymefolder2" or "highwaymefolder3" =>
                await ResolveQueuedHighWay(file, source, destination, account, token),
            Hentai2Read or HentaiRead or "hentai2readcom" or "hentaireadcom" or "hitomila" when account == null =>
                await ResolveQueuedHReader(file, source, destination, token),
            Animestigma or "hentaianimestigmacom" or "hentaianimestigmacomcrawler" when account == null =>
                await ResolveQueuedAnimestigma(file, source, destination, token),
            "highpornnet" or "highpornnetcrawler" when account == null =>
                await ResolveQueuedPublishedFile(file, source, destination, null, token),
            "hogtv" or "hog.tv" or "hog.mobi" or "hoodamateurscom" or "hoodamateurs.com" or "hotscopetv" or "hotscope.tv" or
                "hqwocc" or "hqwo.cc" when account == null =>
                await ResolveQueuedHMedia(file, source, destination, token),
            Hostuje or "hostujenet" or Hshop or "hshoperistame" or Hotpic or "hotpic.me" or "hotpiccc" or "hotpicccgallery"
                when account == null => await ResolveQueuedPublishedFile(file, source, destination, null, token),
            HulkShare or "hulksharedecrypted.com" or "hu.lk" =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            HornOxe or "hornoxedecrypted.com" or "hornoxecom" or "hornoxecomcrawler" or Huaban or "huabancom" or "huabancomdecrypter"
                when account == null => await ResolveQueuedHCatalogFile(file, source, destination, token),
            Hypem or "hypemcom" when account == null => await ResolveQueuedHypem(file, source, destination, token),
            Icedrive or "icedrivenet" or "icedrivenetfolder" when account == null =>
                await ResolveQueuedIcedrive(file, source, token),
            IcerBox or IcerBiz or "nitrobit.net" =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            Icloud or "icloudcom" when account == null =>
                await ResolveQueuedIcloud(file, source, destination, token),
            IDrive or "idrivecom" or "idrivecomfolder" when account == null =>
                await ResolveQueuedIDrive(file, source, destination, token),
            Imdb or Ign or "imdbcom" or "imdbcomcrawler" or "igncom" when account == null =>
                await ResolveQueuedIEntertainment(file, source, destination, token),
            "imagebamcom" or "imagefap" or "imagefapcrawler" or "imagenetzde" or "imagenetzdecrawler" or "imagepondnet" or
                "imagepondnetgallery" or "imageshackcom" or "imageshackcomcrawler" or "imagetwistcom" or "imagetwistcomgallery" or
                "imagevenuecom" or "imagevenuecomgallery" or "imgbankcz" or "imgbaroncom" or "imgbbco" or "imgboxcomgallery" or
                "imgpvcom" or "imgspicecom" when account == null => await ResolveQueuedIImage(file, source, destination, token),
            _ when account == null && ImageSites.Any(site => site.Name == file.EngineHost) =>
                await ResolveQueuedIImage(file, source, destination, token),
            Iceyfile or Imgnova or Imgporn or "iceyfile.net" or "thotdrive.com" =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "imgsrcru" or "imgsrcrucrawler" or "imxto" or "imxtogallery" when account == null =>
                await ResolveQueuedIImage(file, source, destination, token),
            Imgur or "imgurcom" => await ResolveQueuedImgur(file, source, destination, account, token),
            "in91vipwin" or "in91vip.win" or "lnk2.cc" when account == null =>
                await ResolveQueuedIn91(file, source, destination, token),
            Instagram or "instagramcom" => await ResolveQueuedInstagram(file, source, destination, account, token),
            InboxFiles or "inboxlv" or Ivoox or "ivooxcom" or IronFiles or Iwara =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            Issuu => await ResolveQueuedIssuu(file, source, destination, account, token),
            "ipfs" or "ipfs.io" when account == null => await ResolveQueuedIpfs(file, source, token),
            "incstflixcom" or "incestflix.com" or "incestflix.org" when account == null =>
                await ResolveQueuedIEntertainment(file, source, destination, token),
            Iosddl or IsraCloud or IwaraZip or "isracloud.com" =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Hearthis or "hearthisat" or "hdpussyxxx" or "hdpussy.xxx" or "hdsexorg" or "hdsex.org" or "hdsex2.com" or
                "hdtubeporn" or "hdtube.porn" or "heavyrcom" or "heavy-r.com" when account == null =>
                await ResolveQueuedHMedia(file, source, destination, token),
            RapidGator => await ResolveQueuedRapidGator(file, source, destination, account, token),
            BoxAccount or "box.net" when account == null => await ResolveQueuedBoxFile(file, source, destination, token),
            BoxAccount or "box.net" when account.Provider == BoxAccount => await ResolveQueuedBoxAccount(file, source, destination, account, token),
            Cboxera => await ResolveQueuedCboxera(file, source, destination, account, token),
            WebDlIndex => await ResolveQueuedWebDlIndex(file, source, destination, account, token),
            Civitai or "civitai.red" => await ResolveQueuedCivitai(file, source, destination, account, token),
            Chomikuj => await ResolveQueuedChomikuj(file, source, destination, account, token),
            Cocoleech or Conexao or ContasTurbo or CoolDebrid => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            CopyCase or Uxlo => await ResolveQueuedCopyCase(file, source, destination, account, token),
            CtFile or "ctdisk.com" or "ctdiskcomfolder" => await ResolveQueuedCtFile(file, source, destination, account, token),
            CzechAv => await ResolveQueuedCzechMedia(file, source, account, token),
            DailyLeech => await ResolveQueuedDailyLeech(file, source, destination, account, token),
            DailyMotion or "dai.ly" or "dmcdn.net" or "dailymotioncom" or "dailymotioncomv2" =>
                await ResolveQueuedDailyMotion(file, source, destination, account, token),
            Danbooru when account == null || account.Provider == Danbooru =>
                await ResolveQueuedDanbooru(file, source, destination, account, token),
            _ when IsDoodAccountHost(file.EngineHost) =>
                await ResolveQueuedDoodStream(file, source, destination, account, token),
            "doublejnetau" or "doublej.net.au" when account == null =>
                await ResolveQueuedDoubleJ(file, source, destination, token),
            "douyincom" or "douyin.com" or "iesdouyin.com" when account == null =>
                await ResolveQueuedDouyin(file, source, token),
            "downloadgg" or DownloadGg when account == null =>
                await ResolveQueuedDownloadGg(file, source, destination, token),
            DaoFile or "dsht.link" or Dasan or DashFile or DataNodes or DataVaults =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            DataHu => await ResolveQueuedDataHu(file, source, destination, account, token),
            Datoid or Pornoid or "datoid.sk" or "datoid.com" or "pornoid.sk" =>
                await ResolveQueuedDatoid(file, source, destination, account, token),
            Dctp or "dctptv" when account == null => await ResolveQueuedDctp(file, source, destination, token),
            Ddownload or "ddl.to" or "ddl.ch" =>
                await ResolveQueuedDdownload(file, source, destination, account, token),
            Deepbrid when account != null => await ResolveQueuedDeepbrid(file, source, destination, account, token),
            DebridLink or DebridItalia or DebridPlanet when account != null =>
                await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            DebridItalia or Deepbrid when account == null =>
                await ResolveQueuedDirectDebrid(file, destination, token),
            "definebabecom" or "definebabe.com" or "definebabes.com" or "definefetish.com" when account == null =>
                await ResolveQueuedDefine(file, source, destination, token),
            Degoo => await ResolveQueuedDegoo(file, source, destination, account, token),
            Deltabit or Depic => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "deluxemusictvplaylist" or DeluxeMusic or "deluxemusic.tv" when account == null =>
                await ResolveQueuedDeluxeMusic(file, source, destination, token),
            CloudGenic => await ResolveQueuedCloudGenic(file, source, destination, account, token),
            MailCloud or "datacloudmail.ru" or "cloudmailru" when account == null => await ResolveQueuedMailCloud(file, source, token),
            NexusMods or "nexusmodscomcrawler" => await ResolveQueuedNexusMod(file, source, destination, account, token),
            NitroFlare => await ResolveQueuedNitroFlare(file, source, destination, account, token),
            SoundCloud => await ResolveQueuedSoundCloud(file, source, destination, account, token),
            _ when IsStagedShareFamily(file.EngineHost) || IsIYetiShare(file.EngineHost) => await ResolveQueuedAnonymousShare(file, destination, account, token),
            Ubiqfile or Udrop or Ultimbox or UploadGood or Veeosync or SqzFile => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            ScribdProvider or SdilejProvider or SeedrProvider or SendGbProvider or SendFileProvider or SendvidProvider or
                "sendgbcom" or "sendgbcomfolder" or "sendfilesu" or "sendvidcom" =>
                await ResolveQueuedSTransfer(file, destination, account, token, source),
            NowPlay or NxtFileDrop or Obligao or OkPrime or OkStream =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Odrive or "odrivecom" or "odrivecomcrawler" when account == null => await ResolveQueuedOdrive(file, source, token),
            OneDrive or "onedrivelivecom" or "onedrivelivecomcrawler" when account == null => await ResolveQueuedOneDrive(file, source, token),
            OneDrive or "onedrivelivecom" or "onedrivelivecomcrawler" when account?.Provider == OneDrive =>
                await ResolveQueuedOneDriveAccount(file, account, source, token),
            Pan123 or "onetwothreepancom" or "onetwothreepancomfolder" when account == null => ResolveQueuedPan123(file),
            PCloud or "pcloudcomfoldershorturl" when account == null || account.Provider == PCloud =>
                await ResolveQueuedPCloud(file, destination, source, token),
            ModDb or "moddbdecrypted.com" or "moddbcom" or "moddbcomdecrypter" when account == null =>
                await ResolveQueuedModDb(file, token),
            GoFile => await ResolveQueuedGoFile(file, source, account, token),
            Pixeldrain => await ResolveQueuedPixeldrainFile(file, destination, account, token),
            Premiumize => await ResolveQueuedPremiumizeFile(file, source, account, token),
            TorBox => await ResolveQueuedTorBoxFile(file, destination, account, token),
            Mega or "megaencdecrypter" => await ResolveQueuedMegaFile(file, source, destination, account, token),
            Fichier or "onefichiercomfolder" => await ResolveQueuedFichierFile(file, source, destination, account, token),
            Archive or "archiveorg" or "subdomain.archive.org" => await ResolveQueuedArchiveFile(file, account, token),
            "commons.wikimedia.org" or "upload.wikimedia.org" when account == null =>
                await ResolveQueuedWikimediaFile(file, source, token),
            MediaFireAccount or "mediafirecomfolder" when account == null || account.Provider == MediaFireAccount =>
                await ResolveQueuedMediaFireFile(file, source, destination, token, account),
            Filebin or "filebinnet" when account == null => await ResolveQueuedFilebinFile(file, destination, token),
            Sendspace when account == null => await ResolveQueuedSendspaceFile(file, token),
            Sendspace when account.Provider == Sendspace => await ResolveQueuedSTransfer(file, destination, account, token),
            FileTransferIo or "filetransferio" when account == null => await ResolveQueuedFileTransferIo(file, destination, source, token),
            Dropbox or "dropboxusercontent.com" or "dl.dropboxusercontent.com" or "dropboxdecrypted.com" =>
                await ResolveQueuedDropboxFile(file, destination, source, account, token),
            WeSendit or "wesenditcom" or "wesenditcomcrawler" when account == null =>
                await ResolveQueuedWeSendit(file, source, destination, token),
            WeTransferProvider when account == null || account.Provider == WeTransferProvider => await ResolveQueuedWeTransfer(file, source, destination, token),
            Workupload or "workuploadcom" or "workuploadcomfolder" when account == null => await ResolveQueuedWorkupload(file, source, token),
            Filemail or "filemailcom" or "fil.email" when account == null => await ResolveQueuedFilemail(file, source, token),
            PutIo => await ResolveQueuedPutIo(file, source, destination, account, token),
            Smash or "fromsmashcom" or "fromsmashcomfolder" when account == null => await ResolveQueuedSmash(file, source, destination, token),
            UploadEe or "uploadee" when account == null => await ResolveQueuedUploadEe(file, token),
            AbbyWinters => await ResolveQueuedAbbyWinters(file, source, account, token),
            Abstream or "abstreamto" => await ResolveQueuedAbstream(file, source, account, token),
            AdultEmpire or "adultempirecom" or "adultempirecomcrawler" when account == null =>
                await ResolveQueuedAdultEmpirePreview(file, source, destination, token),
            ADrive when account == null => await ResolveQueuedADrive(file, source, destination, token),
            DropMeFiles or DropMeFilesUkraine or "dropmefiles.net" or "dropmefiles.top" or "dropmefilescom" or "dropmefilescomua" when account == null =>
                await ResolveQueuedDropMeFiles(file, source, token),
            GoogleDrive => await ResolveQueuedGoogleDriveFile(file, destination, source, account, token),
            YandexDisk or "disk.yandex.ru" or "disk.yandex.com" or "yadi.sk" =>
                await ResolveQueuedYandexDiskFile(file, source, account, token),
            SourceForge or "sourceforgenet" or "sourceforgenetcrawler" when account == null =>
                await ResolveQueuedSourceForgeFile(file, destination, token),
            "joinpeertube.org" or "joinpeertubeorg" or "peertubecrawler" when account == null =>
                await ResolveQueuedPeerTubeFile(file, source, token),
            RealDebrid => await ResolveQueuedRealDebridFile(file, source, destination, account, token),
            "ftp" when account == null => ResolveQueuedFtpFile(file),
            Tumblr or "tumblrcomshorturls" => ResolveQueuedTumblr(file),
            Twitch or "twitchtvdecrypt" => await ResolveQueuedTwitch(file, source, destination, account, token),
            Udemy => await ResolveQueuedUdemy(file, source, account, token),
            Ufile or Uloz => await ResolveQueuedUStorage(file, destination, account, token),
            _ when IsUMemberProvider(file.EngineHost) || file.EngineHost == "upstorefolder" || UMemberProvider(file.Url) != null =>
                await ResolveQueuedUMember(file, source, destination, account, token),
            _ when file.EngineHost is Vimeo or "vimeocomdecrypterplay" or "vimeoprocomdecrypter" or Vikingfile or Vipissy or
                "vimmnet" or "vimmnetcrawler" || VimeoCanonical(file.Url) != null || IsVikingSource(file.Url) ||
                IsVipissySource(file.Url) || account == null && VimmCanonical(file.Url) != null =>
                await ResolveQueuedVFileCatalog(file, source, destination, account, token),
            _ when IsWallhavenSource(file.Url) || IsWallpaperCraftSource(file.Url) ||
                SMediaProvider(file.Url) is { } wMedia && WMediaPath(wMedia) != null =>
                await ResolveQueuedWMedia(file, source, destination, account, token),
            _ when file.EngineHost == WebShare || WebShareSelection(file.Url).Kind == "file" =>
                await ResolveQueuedWebShare(file, source, destination, account, token),
            _ when file.EngineHost == "videofc2comprofilecrawler" || IsVVideoMemberProvider(file.EngineHost) ||
                Fc2Canonical(file.Url) != null || VideoBoxMovie(file.Url) != null =>
                await ResolveQueuedVVideoMember(file, source, destination, account, token),
            _ when file.EngineHost is Viz or "vizcom" or Vk or Vsco or "vkontakteru" or "vkontakterushorturls" ||
                IsVizReader(file.Url) || VkCanonical(file.Url) != null ||
                VscoCanonical(file.Url) != null || IsVkAsset(file.Url) || IsVscoAsset(file.Url) =>
                await ResolveQueuedVSocial(file, source, destination, account, token),
            _ when account == null && VPublicProvider(file.Url) != null => await ResolveQueuedVPublicAsset(file, source, destination, token),
            _ when account == null && IsUpPublicFile(file.Url) => await ResolveQueuedUpPublicFile(file, destination, token, source),
            TwentyOneMembers => await ResolveQueuedTwentyOne(file, source, destination, account, token),
            TurboBit => await ResolveQueuedTurboBit(file, destination, account, token),
            AdultTime or Blowpass => await ResolveQueuedAdultTime(file, source, destination, account, token),
            AkiH or "akihcom" when account == null => await ResolveQueuedAkiH(file, source, destination, token),
            Al4a when account == null => await ResolveQueuedAl4a(file, destination, token),
            Alfafile when account == null => await ResolveQueuedPublicAlfafile(file, source, destination, token),
            Alfafile => await ResolveQueuedAlfafile(file, source, account, token),
            Asdocs or Asdfiles or "asdfilescom" => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            AlphaTv when account == null => await ResolveQueuedAlphaEpisode(file, destination, token),
            Anafast or "anafastorg" when account == null =>
                await ResolveQueuedPublicVideo(file, destination, token, source) ??
                await ResolveQueuedAnonymousShare(file, destination, null, token, source),
            "ancensored.com" or "animegg.org" or "ani-stream.com" or "anyporn.com" or "anysex.com" when account == null =>
                await ResolveQueuedPublicVideo(file, destination, token),
            "anyhentai.com" when account == null => await ResolveQueuedAnyhentai(file, destination, token),
            AnimeOut or "animeout.com" or "animeoutcom" => await ResolveQueuedAnimeOut(file, source, destination, account, token),
            AnonfileDe => await ResolveQueuedAnonfileDe(file, destination, account, token),
            Anotepad when account == null => await ResolveQueuedAnotepad(file, destination, token),
            _ when account == null && (IsFrameReviewLink(file.Url) ||
                file.EngineHost is ("frame.io" or "app.frame.io" or "appframeio") && IsFrameReviewLink(source)) =>
                await ResolveQueuedFrameReview(file, source, destination, token),
            AnalOverdose => await ResolveQueuedAnalOverdose(file, account, token),
            AndroidFileHost when account == null => await ResolveQueuedAndroidFileHost(file, token),
            AnimeUltime => await ResolveQueuedUltime(file, account, token),
            AnimeGalleries when account == null => await ResolveQueuedAnimeGallery(file, destination, token),
            "apkmirror.com" when account == null => await ResolveQueuedApkMirror(file, source, token),
            "aporntv.com" when account == null => await ResolveQueuedPublicVideo(file, destination, token),
            "archivebate.com" or "archivebate.cc" when account == null => await ResolveQueuedPublicVideo(file, destination, token),
            Arte or "arte.fr" when account == null => await ResolveQueuedArte(file, source, destination, token),
            ArtStation => await ResolveQueuedArtStation(file, source, destination, account, token),
            AshemaleTube or BigCamTube when account == null =>
                await ResolveQueuedPublicVideo(file, destination, token, source),
            AshemaleTube or BigCamTube => await ResolveQueuedMemberAttachment(file, source, destination, account, token),
            Atv or "multiscreen.atv.cdn.tvnext.tv" when account == null =>
                await ResolveQueuedAtv(file, source, destination, token),
            Audiomack or "audiomackcomhoster" or "audiomackcomdecrypter" or AudioNow or RtlPodcast when account == null =>
                await ResolveQueuedPublishedAudio(file, source, destination, token),
            AuntJudys =>
                await ResolveQueuedMemberAttachment(file, source, destination, account, token),
            AvEntertainment or AvImageAccount or "aventertainmentscom" =>
                await ResolveQueuedAvEntertainment(file, source, destination, account, token),
            "av-th.xyz" or "avthxyz" or "loadx.ws" when account == null =>
                await ResolveQueuedAvPlayer(file, source, destination, token),
            AvxHomeAccount or "avxhmewcrawler" => await ResolveQueuedAvxRelease(file, source, destination, account, token),
            BadJojo or "badjojocom" or "media.badjojo.com" when account == null =>
                await ResolveQueuedBadJojo(file, source, destination, token),
            Bandcamp or "bandcampcom" or "bandcampcomdecrypter" when account == null =>
                await ResolveQueuedBandcamp(file, source, destination, token),
            Bang or EroticaVip or "videosz.com" or "bangcom" => await ResolveQueuedBang(file, source, destination, account, token),
            "bbc.com" or "bbc.co.uk" or "bbci.co.uk" or "bbcmedia.co.uk" or "bbccom" or "bbccomdecrypter" or "bbccomiplayercrawler"
                when account == null =>
                await ResolveQueuedBbc(file, source, destination, token),
            BbUpload or "bbupload.cc" or "bbupload.com" or "bbuploadto" when account == null =>
                await ResolveQueuedBbUpload(file, source, destination, token),
            Bdsmlr or "bdsmlrcomcrawler" => await ResolveQueuedBdsmlr(file, source, destination, account, token),
            "bdsmstreak.com" or "bdsmstreakcom" when account == null =>
                await ResolveQueuedBdsmstreak(file, source, destination, token),
            Beeg or "beegcom" when account == null => await ResolveQueuedBeeg(file, source, destination, token),
            BentBox => await ResolveQueuedBentBox(file, source, account, token),
            "bestcam.tv" when account == null => await ResolveQueuedPublicVideo(file, destination, token, source),
            BestFile or "zippyshare.day" when account == null =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Bezsms or Bigwarp or "bigwarp.io" or "bigwarp.art" or "bigwarp.cc" =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            BibelTv when account == null => await ResolveQueuedBibelTv(file, source, destination, token),
            Bilibili or "bilibilicom" when account == null => await ResolveQueuedBilibili(file, source, destination, token),
            BippUpload => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when account == null && BiqleVideoDomains.Contains(file.EngineHost) =>
                await ResolveQueuedPublicVideo(file, destination, token, source),
            BitChute or "bitchute.net" when account == null => ResolveQueuedBitChute(file, source),
            BlockFileStore when account == null => await ResolveQueuedBlockFile(file, source, token),
            _ when account == null && BooruDomains.Contains(file.EngineHost) =>
                await ResolveQueuedBooru(file, source, destination, token),
            BootyExpo or BoundHub or BoyfriendTv or BoyzTube => await ResolveQueuedKvsVideo(file, source, account, token),
            BowFile => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Boxbit => await ResolveQueuedBoxbit(file, source, destination, account, token),
            BoxCa when account == null => await ResolveQueuedBoxCa(file, source, destination, token),
            Boysfood when account == null => await ResolveQueuedBoysfood(file, source, destination, token),
            Brainzaps => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            BravoPorn or "bravoporncom" when account == null => await ResolveQueuedKvsVideo(file, source, account, token, BravoPorn),
            "br.de" or "brdemediathekcrawler" when account == null => await ResolveQueuedBrMedia(file, source, destination, token),
            "4chan.org" or "4channel.org" or "4cdn.org" or "i.4cdn.org" when account == null =>
                await ResolveQueuedChanFile(file, destination, token),
            BrFiles or BrUpload => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "brightcove.com" or "brightcove.net" or "players.brightcove.net" or "brightcovedecrypter" when account == null =>
                await ResolveQueuedBrightcove(file, source, token),
            Brighteon or "brighteoncom" when account == null => await ResolveQueuedBrighteon(file, source, destination, token),
            BtaFile or BytShare => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Bundestag or "dbtg.tv" or "bundestagde" when account == null => await ResolveQueuedBundestag(file, source, destination, token),
            _ when account == null && (file.EngineHost == "bunkr" || BunkrDomains.Contains(file.EngineHost)) =>
                await ResolveQueuedBunkr(file, source, destination, token),
            _ when account == null && (BuzzHosts.Contains(file.EngineHost) || file.EngineHost == "buzzheaviercomfolder") =>
                await ResolveQueuedBuzzheavier(file, source, destination, token),
            _ when account == null && (ByseHosts.Contains(file.EngineHost) || file.EngineHost == "bysejikuarcom") =>
                await ResolveQueuedByse(file, source, token),
            Cadooz or "ecard.cadooz.com" when account == null => await ResolveQueuedCadooz(file, source, destination, token),
            "camhub.cc" or "camhub.world" or "camhub.one" or "camhub.tv" or "zzpornozz.xyz" or "caminspector.net" when account == null =>
                await ResolveQueuedCamListing(file, source, destination, token),
            Camvault or "camvault.to" => await ResolveQueuedCamvault(file, source, destination, account, token),
            CamVideos => await ResolveQueuedKvsVideo(file, source, account, token),
            CamWhores or CamWhoresBay or "camwhoreshd.com" or "cwtvembeds.com" or CartoonTube =>
                await ResolveQueuedKvsVideo(file, source, account, token),
            _ when file.EngineHost != null && CamWhoresAliases.IsMatch(file.EngineHost) =>
                await ResolveQueuedKvsVideo(file, source, account, token, CamWhores),
            CdnPlus => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            CdVs when account == null => await ResolveQueuedCdVs(file, source, destination, token),
            CehennemPass or "cehennempasspw" when account == null => await ResolveQueuedCehennem(file, source, destination, token),
            Chip when account == null => await ResolveQueuedChip(file, source, destination, token),
            ChauThanh when account == null => await ResolveQueuedChauThanh(file, source, destination, token),
            ClickNPlay or ClickNUpload or Cloubix => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when file.EngineHost != null && ClickNUploadAliases.IsMatch(file.EngineHost) =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            CloudShare or CloudGhost or "elephantafiles.com" or CloudHunger =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            OneAndOneCloud or "cloud1und1de" when account == null => await ResolveQueuedOneAndOneCloud(file, source, destination, token),
            CloudFam when account == null => await ResolveQueuedCloudFam(file, source, destination, token),
            Cloudup or "cldup.com" when account == null => await ResolveQueuedCloudup(file, source, destination, token),
            Clyp when account == null => await ResolveQueuedClyp(file, source, token),
            CnetDownload or "cnet.com" or "cnetcom" when account == null => await ResolveQueuedCnet(file, source, destination, token),
            Cnubis => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "collectionofbestporn.com" when account == null => await ResolveQueuedPublicVideo(file, destination, token, source),
            ComicWalker or "comicwalkercom" when account == null => await ResolveQueuedComicWalker(file, source, destination, token),
            "coolrom.com" or "coolrom.com.au" when account == null => await ResolveQueuedCoolRom(file, source, destination, token),
            CosmoBox or CrockDown => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "coub.com" when account == null => await ResolveQueuedCoub(file, source, token),
            Cracked or "crackedcom" when account == null => await ResolveQueuedCracked(file, source, destination, token),
            CrazyPorn or "crazypornxxx" when account == null => await ResolveQueuedKvsVideo(file, source, account, token, CrazyPorn),
            "crazyshit.com" when account == null => await ResolveQueuedPublicVideo(file, destination, token, source),
            Cumcams or "cumcamscc" when account == null => await ResolveQueuedCumcams(file, source, destination, token),
            Cyberfile or "cyberfile.su" => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when account == null && CyberdropDomains.Contains(file.EngineHost) =>
                await ResolveQueuedCyberdrop(file, source, destination, token),
            _ when DailyUploadsDomains.Contains(file.EngineHost) =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            "bigholestube.com" or "bigshare.io" or "biguz.net" when account == null =>
                await ResolveQueuedPublicVideo(file, destination, token, source),
            DesiUpload or Devdrive or DlFile =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when IsDepositHost(file.EngineHost) =>
                await ResolveQueuedDeposit(file, source, destination, account, token),
            Dosya or DosyaTc or "dosyatc" or DosyaUpload or Doodrive or "doodrivecom" or
                DownloadAni or Downloadwella or DrFarfar => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when DoUploadsDomains.Contains(file.EngineHost) || DownupDomains.Contains(file.EngineHost) =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            DownloadRu or "downloadru" when account == null => await ResolveQueuedDownloadRu(file, source, token),
            DeviantArt or "fav.me" => await ResolveQueuedDeviantArt(file, source, destination, account, token),
            "desihoescom" or Desihoes when account == null => await ResolveQueuedDesihoes(file, source, token),
            Dfxtra or ComicMuseum or "directuploadnet" or "directupload.net" or DirectUpload or "dirtyshipcom" or Dirtyship or Dj1234 or "mvpdj.com" or "mvpdj.cn" =>
                await ResolveQueuedPublishedDownload(file, source, destination, account, token),
            EroScripts => await ResolveQueuedEroScripts(file, source, destination, account, token),
            Dlive or "dlivetv" when account == null => await ResolveQueuedDlive(file, source, destination, token),
            "dluploadcom" or "dnbsharecom" or DnbShare when account == null =>
                await ResolveQueuedDlShare(file, source, destination, token),
            _ when account == null && DlUploadDomains.Contains(file.EngineHost) =>
                await ResolveQueuedDlShare(file, source, destination, token),
            "docdroidnet" or DocDroid or "docdro.id" or "docworkspacecom" or DocWorkspace when account == null =>
                await ResolveQueuedSharedDocument(file, source, destination, token),
            Doci => await ResolveQueuedDoci(file, source, destination, account, token),
            DriveSgpedia or Dropnshare or "dropnshareme" or Dupload or "dupload.org" or "dupload.com" =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when DroploadDomains.Contains(file.EngineHost) || Dz4upDomains.Contains(file.EngineHost) =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Dropx => await ResolveQueuedDropx(file, source, destination, account, token),
            "dropden.com" or "dropdencom" or "dropmb.com" or "dropmbcomfolder" or "dropmeafile.com" or "dropmeafilecom" when account == null =>
                await ResolveQueuedDropCollection(file, source, destination, token),
            DrTuber or DuFile or DwVideo or "dwcom" or Dzen or "dzenru" =>
                await ResolveQueuedDMedia(file, source, destination, account, token),
            EHentai or ExHentai => await ResolveQueuedEhImage(file, source, account, token),
            Eachporn or "eachporncom" or "eachporn.net" =>
                await ResolveQueuedDMedia(file, source, destination, account, token),
            Earnvids or Easybytez or EliteFile or "elfile.net" or Embedrise =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Easyupload or "easyuploadus" when account == null =>
                await ResolveQueuedEasyupload(file, source, destination, token),
            Edisk or "edisk.sk" or "edisk.eu" => await ResolveQueuedEdisk(file, source, destination, account, token),
            Efukt or "efuktcom" when account == null => await ResolveQueuedEfukt(file, source, destination, token),
            Eltrece or "eltrecetvcomar" when account == null => await ResolveQueuedEltrece(file, source, destination, token),
            _ when IsEmloadAccountHost(file.EngineHost) =>
                await ResolveQueuedEmload(file, source, destination, account, token),
            Empflix or "empflixcom" when account == null =>
                await ResolveQueuedEmpflix(file, source, destination, token),
            EmuParadise => await ResolveQueuedEmu(file, source, destination, account, token),
            EPorner => await ResolveQueuedEPorner(file, source, destination, account, token),
            EpubBooks => await ResolveQueuedEpubBook(file, source, destination, account, token),
            Erome or "eromecomcrawler" when account == null =>
                await ResolveQueuedErome(file, source, destination, token),
            EroProfile => await ResolveQueuedEroProfile(file, source, destination, account, token),
            EvilAngel or EvilAngelLegacy or "evilangellegacy" => await ResolveQueuedEvilAngel(file, source, destination, account, token),
            EroVideo or "erovideonet" => await ResolveQueuedEroVideo(file, source, destination, token),
            Esoubory => await ResolveQueuedEsoubory(file, source, destination, account, token),
            Espafiles or Bajafiles or "espafilescom" when account == null =>
                await ResolveQueuedEspafiles(file, source, destination, token),
            Europeup or ExLoad or Ezvn => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            ExtMatrix => await ResolveQueuedExtMatrix(file, source, destination, account, token),
            Facebook or "facebookcomvideos" or "facebookcomgallery" =>
                await ResolveQueuedFacebook(file, source, destination, account, token),
            Facecast or "facecastnet" when account == null => await ResolveQueuedFacecast(file, source, destination, token),
            FakirDebrid => await ResolveQueuedFakir(file, source, destination, account, token),
            Fakku or FantasyMassage => await ResolveQueuedFMember(file, source, destination, account, token),
            Fapality or "fapalitycom" or Fapbox or "fapboxcomcrawler" when account == null =>
                await ResolveQueuedFPublishedVideo(file, source, destination, token),
            Fappic or Fastbit or Fastfile or Fastream => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Fast2Share or "f2s.im" => await ResolveQueuedFast2Share(file, source, destination, account, token),
            "fastpicru" or "fastpic.ru" or "fastpic.org" when account == null =>
                await ResolveQueuedFastPic(file, source, destination, token),
            _ when FastShareDomains.Contains(file.EngineHost) || file.EngineHost is Feemoo or "feimaoyun.com" =>
                await ResolveQueuedFastRegional(file, source, destination, account, token),
            Fastt or Fastupload or Fhscript => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Fex or "fexnet" or "fexnetcrawler" when account == null =>
                await ResolveQueuedFex(file, source, destination, token),
            "ffetishphotos" or "ffetish.photos" or "ffetish.video" when account == null =>
                await ResolveQueuedFfetish(file, source, destination, token),
            FileAl or "1f.al" or FileAxa or Fileblade => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            File2Host or "file2hostcom" or "file2host.com" or File2Me or "file2me" or File4Go or "file4go.com" or
                FileBig or "filebignet" or FileBoom or "fboom.me" or Filecat =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            FileBit => await ResolveQueuedFileBit(file, source, destination, account, token),
            "filecryptcc" or "filecrypt.cc" or "filecrypt.co" or "filecrypt.to" when account == null =>
                await ResolveQueuedFileCrypt(file, source, destination, token),
            _ when FiledotDomains.Contains(file.EngineHost) => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Filedd or Filefox or Filekeeper or Fileknot or Fileland =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            FileMe or "filemetop" or FilePv or "filepvcom" or FileQ or Fileris or FileServe or
                FileSpace or FilePayout or "filespayouts.com" or FileStank =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            _ when FileDitchDomains.Contains(file.EngineHost) =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            FileFactory => await ResolveQueuedFileFactory(file, source, destination, account, token),
            "fileditchcom" or "fileditchalbumsfolder" or Filedon or "filedonco" or
                FileHippo or "filehippocom" or "filehippocomdecrypter" or FileHorse or "filehorsecom" or
                FilehostRo or "filehostro" or FileIm or "fileimcom" or FileKarelia or "filekareliaru" or
                "filekareliarudecrypter" or "file.kareliadecrypted.ru" or "file.sampo.ru" =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            FileMirage or "filemiragecom" or FileShareRo or "filesharero" or FileSkachat or "fileskachatcom" or
                FilerNet or FilesMonster or "filesmonsterdecrypter" or "filesmonsterdecrypted.com" =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            FilesFm or "filesfm" or "filesfmfolder" when account == null =>
                await ResolveQueuedFilesFm(file, source, destination, token),
            "filemoonsxcrawler" when account == null => await ResolveQueuedByse(file, source, token),
            Filester or "filesterme" or "filestermefolder" or "filester.si" or "filester.sh" or "filester.gg" or
                FilestoreTo or FileUploadNet or "fileuploaddotnet" or "fileuploadnetfolder" =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            FilestoreMe or FileuploadPw or Filextras or Filezog or Filezz or Filoz =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            BildFilm or "filmbildde" or FiveSing or "fivesingcom" when account == null =>
                await ResolveQueuedFPublicMedia(file, source, destination, token),
            FilthyKings or GangBangCreampie or GenderXFilms or GirlfriendsFilms or GloryHoleSecrets or InterracialVision or LethalHardcore =>
                await ResolveQueuedEvilAngel(file, source, destination, account, token),
            FireFile or "firefilecc" when account == null => await ResolveQueuedFireFile(file, source, destination, token),
            Firefiles or Fireget or Fireload or "fireloadcom" or "fireloadcomfolder" or Flashbit or Flexy or Florenfile or "lafile.com" =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Firestream or "firestreamto" or "frstream.life" or FlashFiles or Flickr =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            FiveHundred or "fivehundretpxcom" or "fivehundretpxcomcrawler" when account == null =>
                await ResolveQueuedFiveHundred(file, source, destination, token),
            FlyFiles or FourSync or "foursynccom" or XdaDevDb or "forumxdadeveloperscom" or FreeDisc =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            Flyfile or "flyfileapp" or Flyflv or "flyflvcom" or FocusDe or "focusde" or Fondsfinanz or "fondsfinanzde" when account == null =>
                await ResolveQueuedFWebVideo(file, source, destination, token),
            Forafile or AflamWatch or Fsvid => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Fotograf or "fotografde" when account == null => await ResolveQueuedFotograf(file, source, destination, token),
            _ when FreedlDomains.Contains(file.EngineHost) =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            FreeTransfert or "freefrfolder" when account == null => await ResolveQueuedFreeTransfert(file, source, destination, token),
            FreeVidz or "freefuckvidzcom" when account == null => await ResolveQueuedFreeVidz(file, source, destination, token),
            FreeTp or "freetporg" or Fstore or "fstorebiz" or "uploadfree.info" or "2speed.net" or FastCo or "fuckingfastco"
                when account == null => await ResolveQueuedPublishedFile(file, source, destination, account, token),
            FShare or "mega.1280.com" or FurAffinity => await ResolveQueuedPublishedFile(file, source, destination, account, token),
            GameMaps or "gamemapscom" or GamesReveur or "gamesreveurde" or Gelbooru =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            GameStar or "gamestardecrawler" or Gaskrank or "gaskrank" or "gaskranktv" when account == null =>
                await ResolveQueuedGameVideo(file, source, destination, token),
            GayTube or "gaytubecom" when account == null => await ResolveQueuedGayTube(file, source, destination, token),
            Gb7 => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            "f4m" or "m3u8" or "genericf4m" or "genericf4mdecrypter" or "genericm3u8" or "genericm3u8decrypter" when account == null =>
                await ResolveQueuedAdultEmpirePreview(file, source, destination, token) ??
                await ResolveQueuedManifest(file, source, destination, token),
            "genericautocontainer" when account == null => await ResolveQueuedNativeContainer(file, source, destination, token),
            "generichttpdirectoryindexcrawler" or "genericramdecrypter" when account == null =>
                await ResolveQueuedPublicListing(file, source, destination, token),
            "genericimgshot" or "genericimgshotcrawler" when account == null =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            "generickalturavideoplatformcrawler" when account == null =>
                await ResolveQueuedKaltura(file, source, destination, token),
            "genshinmanga" or "germantvchannelmediathek" when account == null =>
                await ResolveQueuedGPublicMedia(file, source, destination, token),
            Get24 => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            GetShared or "getsharedcom" or Gigabaza or "gigabazaru" or GirlShare or "girlsharero" or GigaPeta =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            "gamebananacom" or GameBanana when account == null =>
                await RestoreGameBananaDownload(file, DirectHttpAddress(file.Url?.OriginalString), source, destination,
                    ReadQueuedChecksum(file), token),
            Gettr or "gettrcom" when account == null => await ResolveQueuedGettr(file, source, destination, token),
            GfxFile => await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Gigafile or "gigafilenu" or "gigafilenufoldercrawler" or "gigafilenushorturlcrawler" when account == null =>
                await ResolveQueuedGigafile(file, source, destination, token),
            Giphy or "giphycom" when account == null => await ResolveQueuedGiphy(file, source, destination, token),
            "gglgrps" or "googlegroups" when account == null => await ResolveQueuedGroupFile(file, source, destination, token),
            GirlsReleased or "girlsreleasedcom" when account == null =>
                await ResolveQueuedGirlsReleased(file, source, destination, token),
            GirlsWithMuscle or "girlswithmusclecom" when account == null =>
                await ResolveQueuedMuscleImage(file, source, destination, token),
            GloriaTv or "gloriatvdecrypt" or Gotporn or GrabItShare =>
                await ResolveQueuedPublishedFile(file, source, destination, account, token),
            Goodstream or "goodstream.uno" or GulfUp =>
                await ResolveQueuedAnonymousShare(file, destination, account, token, source),
            Grab8 => await ResolveQueuedGeneratedLink(file, source, destination, account, token),
            Fuqer or "fuqercom" or Fux or "fuxcom" or Fyptt or "fypttto" or Fuskator or "fuskatorcom" when account == null =>
                await ResolveQueuedFinalFMedia(file, source, destination, token),
            _ when account == null && LibGenDomains.Contains(file.EngineHost) => await ResolveQueuedLibGen(file, source, destination, token),
            _ when account == null && IsSimShareFile(file.Url) => await ResolveQueuedSimShare(file, token),
            _ when account == null && (SMediaProvider(file.Url) != null || IsSFileShare(file.Url) ||
                IsSnipboardSource(file.Url) || IsSoftpediaSource(file.Url) || IsTurkceSubtitle(file.Url) || IsTvigleSource(file.Url) || IsUaFile(file.Url) || IsUflashVideo(file.Url) || UUploadFileSite(file.Url) != null || IsUploaderJpFile(file.Url) || TThirdMediaProvider(file.Url) != null ||
                TThirdFileProvider(file.Url) != null) =>
                await ResolveQueuedSPublic(file, destination, token),
            _ when file.EngineHost != null && (AnonymousShareDomains.Contains(file.EngineHost) || file.EngineHost == Axfc) =>
                await ResolveQueuedAnonymousShare(file, destination, account, token),
            _ when MetArtDomains.Contains(file.EngineHost) => MetArtFileAddress(file.Url) != null
                ? await ResolveQueuedMetArt(file, destination, account, token)
                : await ResolveQueuedMetArtCollection(file, source, destination, account, token),
            _ when account == null && AkwamDownloadId(file.Url).Length > 0 => await ResolveQueuedAkwam(file, token),
            _ when PortalDomain(file.EngineHost) != null => await ResolveQueuedPortal(file, source, account, token),
            _ => await ResolveQueuedRecentProvider(file, source, destination, account, token)
        };
        if (replacement != null || account != null || file.RequiresAccount ||
            (file.Size == null || file.HasEstimatedSize) && ReadQueuedChecksum(file) == null ||
            !HasExplicitDirectHttpAddress(file))
            return replacement;
        return await ResolveQueuedHttpAttachment(file, destination, source, token);
    }

    private async Task<DownloadFile> ResolveQueuedHttpAttachment(DownloadFile file, string destination, Uri source, CancellationToken token)
    {
        Dictionary<string, object> descriptor;
        try { descriptor = Parse(file.EngineLink); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
        var properties = Map(descriptor, "properties");
        if (SavedHttpFlag(properties, "bpCfBgj")) return null;
        string streamMode = Get(properties, "streamMod");
        bool knownStreamingServer = streamMode?.StartsWith("X-Mod-H264-Streaming", StringComparison.OrdinalIgnoreCase) == true ||
            streamMode?.StartsWith("x-swarmify", StringComparison.OrdinalIgnoreCase) == true;
        if (streamMode is not (null or "limitedRangeLength") && !knownStreamingServer) return null;
        string schedulingHost = ReadSavedHttpSchedulingHost(properties);
        if (!string.IsNullOrWhiteSpace(Get(properties, "PROPERTY_CUSTOM_HOST")) && schedulingHost == null) return null;
        var options = new HashSet<string>(StringComparer.Ordinal);
        if (properties?.TryGetValue("optionSet", out var rawOptions) == true)
        {
            if (rawOptions is not System.Collections.IList entries || entries.Count > 16) return null;
            foreach (var option in entries)
            {
                if (option is not ("PROPERTY_AVOID_HEAD_REQUEST" or "disable_autoReferer" or "enable_selfReferer" or "avoidOpenRange" or "streamMod"))
                    return null;
                options.Add((string)option);
            }
        }
        if (options.Contains("streamMod") && streamMode == null) return null;
        if (!TryReadSavedHttpHeaders(descriptor, properties, !options.Contains("disable_autoReferer"), out var savedHeaders))
            return null;

        string retainedAddress = Get(descriptor, "URL") ?? Get(descriptor, "url");
        bool deepHelper = file.EngineHost == "linkcrawlerdeephelper";
        bool directHttp = IsDirectHttpHost(file.EngineHost);
        if (deepHelper)
        {
            var addresses = ReadSavedCrawlerValues(descriptor, properties, "URL", "url")
                .Select(DirectHttpAddress).Distinct().Take(2).ToArray();
            if (addresses.Length > 1 || addresses.Length == 1 && addresses[0] == null) return null;
            retainedAddress = addresses.SingleOrDefault()?.AbsoluteUri;
        }
        var originalAddress = DirectHttpAddress(file.Url?.OriginalString);
        Uri address = DirectHttpAddress(retainedAddress);
        if (deepHelper && string.IsNullOrWhiteSpace(retainedAddress)) address = originalAddress;
        var recoveredDirect = (directHttp || deepHelper) && file.Url == null ? ReadSavedDirectJobAddress(file) : null;
        if (recoveredDirect != null)
            address = recoveredDirect;
        else if (directHttp && string.IsNullOrWhiteSpace(retainedAddress))
            address = ReadSavedDirectJobAddress(file);
        bool recoveredReplay = false;
        if (file.EngineHost == "webarchiveorg")
        {
            if (address == null && string.IsNullOrWhiteSpace(retainedAddress)) address = originalAddress;
            if (!IsWaybackLink(address, out var replay)) return null;
            recoveredReplay = replay.Timestamp.Length == 14 &&
                (originalAddress == replay.Original ||
                    originalAddress == null && (file.Size is > 0 && !file.HasEstimatedSize || ReadQueuedChecksum(file) != null));
        }
        if (address == null || recoveredDirect == null && !recoveredReplay && address != originalAddress ||
            RetiredDownloadMessage(address) != null || RetiredDownloadMessage(source) != null)
            return null;
        if (options.Contains("enable_selfReferer"))
        {
            string referer = new UriBuilder(address) { Fragment = "" }.Uri.AbsoluteUri;
            if (!IsSupportedSavedHttpHeader("Referer", referer)) return null;
            savedHeaders["Referer"] = referer;
        }
        if (!savedHeaders.ContainsKey("Origin") && Get(properties, "allowOrigin") is { Length: > 0 } allowOrigin &&
            savedHeaders.TryGetValue("Referer", out string originSource) && Uri.TryCreate(originSource, UriKind.Absolute, out var referringPage))
        {
            string origin = referringPage.GetLeftPart(UriPartial.Authority);
            if (allowOrigin == "*" || string.Equals(allowOrigin, origin, StringComparison.OrdinalIgnoreCase))
                savedHeaders["Origin"] = origin;
        }

        string method = Get(properties, "requestType") ?? (deepHelper ? Get(descriptor, "requestType") : null);
        if (deepHelper && (ReadSavedCrawlerValues(descriptor, properties, "requestType")
                .Any(value => !value.Equals("GET", StringComparison.OrdinalIgnoreCase)) || properties?.ContainsKey("post") == true ||
            descriptor?.ContainsKey("post") == true)) return null;
        if (deepHelper && method != null) method = "GET";
        string form = null;
        if (properties?.TryGetValue("post", out var body) == true)
        {
            if (body is not string text || !IsSavedHttpForm(text) || address.Scheme != Uri.UriSchemeHttps)
                return null;
            form = text;
        }
        if (method != null && method is not ("GET" or "HEAD") && (method != "POST" || form == null))
            return null;

        if (!ReadSavedHttpLimit(properties, "PROPERTY_RATE_LIMIT", out int intervalMilliseconds) ||
            !ReadSavedHttpLimit(properties, "PROPERTY_MAX_CONCURRENT", out int maximumActiveFiles))
            return null;
        bool legacyUnverified = SavedHttpFlag(properties, "forcenoverifiedfilesize");
        bool estimated = file.HasEstimatedSize || legacyUnverified;
        string expectedChecksum = QueuedChecksum(file, properties);
        if (legacyUnverified && expectedChecksum == null) return null;
        bool resume = form == null && !legacyUnverified &&
            !string.Equals(Get(properties, "PROPERTY_RESUMEABLE"), "false", StringComparison.OrdinalIgnoreCase) &&
            !SavedHttpFlag(properties, "nochunkload") && !SavedHttpFlag(properties, "forcenochunkload") &&
            Get(properties, "ServerComaptibleForByteRangeRequest")?.Equals("false", StringComparison.OrdinalIgnoreCase) != true;
        bool parallel = resume && !SavedHttpFlag(properties, "nochunk") && !SavedHttpFlag(properties, "forcenochunk");
        bool shortRanges = resume && streamMode == "limitedRangeLength";
        bool singleConnection = shortRanges || knownStreamingServer;
        if (singleConnection) parallel = false;
        SavedHttpPolicy policy = parallel && intervalMilliseconds == 0 && maximumActiveFiles == 0 && schedulingHost == null ? null :
            new SavedHttpPolicy(resume, parallel, intervalMilliseconds, maximumActiveFiles, form != null,
                MaximumChunks: singleConnection ? 1 : 0, AcceptShortRanges: shortRanges, SchedulingHost: schedulingHost);

        Package package;
        bool isWayback = IsWaybackLink(address, out var capture);
        if (savedHeaders.Count > 0 && address.Scheme != Uri.UriSchemeHttps) return null;
        if (isWayback && (policy != null || savedHeaders.Keys.Any(name => !name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))))
            return null;

        string protectedHeaders = null;
        if (HasSavedHttpCredentials(savedHeaders) || form != null)
        {
            try { protectedHeaders = ProtectSavedHttpRequest(address, savedHeaders, form); }
            catch (CryptographicException) { return null; }
        }

        if (form != null)
        {
            long? size = estimated ? null : file.Size;
            if (size == null && expectedChecksum == null) return null;
            return new DownloadFile
            {
                Name = file.Name, Category = file.Category, Url = address, Size = size, Checksum = expectedChecksum,
                RelativeFolder = file.RelativeFolder,
                ProtectedHttpHeaders = protectedHeaders, HttpPolicy = policy
            };
        }

        if (policy == null && savedHeaders.Count == 0 && IsGameBananaDownload(address))
        {
            var hosted = await RestoreGameBananaDownload(file, address, source, destination, expectedChecksum, token);
            if (hosted != null || GameBananaModId(source).HasValue) return hosted;
        }
        if (policy == null && protectedHeaders == null && (IsHubCloudDrive(source) ||
            new[] { "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
                .Any(key => IsHubCloudDrive(DirectHttpAddress(Get(properties, key))) ||
                    IsHubCloudDrive(DirectHttpAddress(Get(descriptor, key))))))
        {
            var hubFile = await ResolveQueuedHubCloud(file, source, destination, token);
            if (hubFile != null) return hubFile;
        }
        if (policy == null && protectedHeaders == null && (IsJustPastePost(source) ||
            new[] { "URL_CONTENT", "URL_ORIGIN", "URL_REFERRER", "URL_CONTAINER" }
                .Any(key => IsJustPastePost(DirectHttpAddress(Get(properties, key))) ||
                    IsJustPastePost(DirectHttpAddress(Get(descriptor, key))))))
        {
            var articleFile = await ResolveQueuedJustPaste(file, source, destination, token);
            if (articleFile != null) return articleFile;
        }
        if (isWayback)
        {
            try { package = await DiscoverWaybackCapture(address, capture, destination, token, includePageLinks: false); }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
            {
                return null;
            }
        }
        else
        {
            RegisterHttpSpacing(address, policy);
            package = await DiscoverHttpAttachment(address, address, destination, token,
                uri => uri.UserInfo.Length == 0 && (address.Scheme != "https" || uri.Scheme == "https"),
                getOnUnsupportedHead: true, savedHeaders: savedHeaders.Count == 0 ? null : savedHeaders,
                preferGet: method == "GET" || options.Contains("PROPERTY_AVOID_HEAD_REQUEST") ||
                    SavedHttpFlag(properties, "PROPERTY_AVOID_HEAD_REQUEST"),
                allowCredentials: protectedHeaders != null);
        }
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null && !isWayback && (IsDirectHttpHost(file.EngineHost) || file.EngineHost == "linkcrawlerdeephelper") &&
            file.Size is > 0 && !estimated && IsDebridPublicLink(address))
            candidate = await ProbeQueuedDirectBinary(file, address, savedHeaders, protectedHeaders != null, token);
        if (candidate == null || candidate.Offline || !estimated && !MatchesQueuedMetadata(file, candidate, null)) return null;
        if (recoveredReplay)
        {
            candidate = RestoreIdentifiedQueuedFile(file, candidate, expectedChecksum);
            if (candidate == null) return null;
            candidate.Name = file.Name;
        }
        candidate.Checksum = expectedChecksum;
        candidate.RelativeFolder = file.RelativeFolder ?? candidate.RelativeFolder;
        if (!isWayback && protectedHeaders == null && savedHeaders.Count > 0) candidate.SavedHttpHeaders = savedHeaders;
        candidate.ProtectedHttpHeaders = protectedHeaders;
        candidate.HttpPolicy = policy;
        return candidate;
    }

    private async Task<DownloadFile> ProbeQueuedDirectBinary(DownloadFile saved, Uri address,
        Dictionary<string, string> headers, bool allowCredentials, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var response = await GetFollowing(address, timeout.Token, (request, target) =>
            {
                if (!IsDebridPublicLink(target) || address.Scheme == "https" && target.Scheme != "https")
                    throw new InvalidDataException("The saved download redirected outside the allowed service.");
                if (headers.Count > 0) ApplySavedHttpHeaders(request, target, address, headers, allowCredentials);
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.Clear();
                request.Headers.AcceptEncoding.ParseAdd("identity");
            });
            var metadata = response.Content?.Headers;
            string media = metadata?.ContentType?.MediaType ?? "";
            bool binary = media is "application/octet-stream" or "application/zip" or "application/x-zip-compressed" or
                "application/pdf" or "application/x-7z-compressed" or "application/vnd.rar" or "application/gzip" ||
                media.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                media.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                media.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
            if (response.StatusCode != HttpStatusCode.PartialContent || !binary ||
                metadata.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range ||
                range.Length != saved.Size || metadata.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            return new DownloadFile { Url = address, Name = saved.Name, Category = saved.Category, Size = range.Length };
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            return null;
        }
    }

    internal static int SavedHttpFileLimit(DownloadFile file)
    {
        if (file.HttpPolicy is { } policy) return Math.Max(0, policy.MaximumActiveFiles);
        if (file.EngineLink == null || (!IsDirectHttpHost(file.EngineHost) && !HasExplicitDirectHttpAddress(file)))
            return 0;
        return ReadSavedHttpLimit(ReadQueuedProperties(file), "PROPERTY_MAX_CONCURRENT", out int limit) ? limit : 0;
    }

    internal static string SavedHttpSchedulingHost(DownloadFile file)
    {
        if (file.HttpPolicy?.SchedulingHost is { } host) return host;
        bool legacyDirect = file.EngineLink != null && (IsDirectHttpHost(file.EngineHost) || HasExplicitDirectHttpAddress(file));
        if (legacyDirect && ReadSavedHttpSchedulingHost(ReadQueuedProperties(file)) is { } savedHost) return savedHost;
        var address = legacyDirect ? DirectHttpAddress(file.Url?.OriginalString) : file.Url;
        return address is { IsAbsoluteUri: true } && IsWeb(address) ? address.IdnHost : "";
    }

    private static string ReadSavedHttpSchedulingHost(Dictionary<string, object> properties)
    {
        string host = Get(properties, "PROPERTY_CUSTOM_HOST")?.Trim().TrimEnd('.');
        return host is { Length: > 0 and <= 253 } && Uri.CheckHostName(host) == UriHostNameType.Dns &&
            Uri.TryCreate("https://" + host + "/", UriKind.Absolute, out var address)
            ? address.IdnHost : null;
    }

    private static bool ReadSavedHttpLimit(Dictionary<string, object> properties, string key, out int limit)
    {
        limit = 0;
        if (Get(properties, key) is not { } value) return true;
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) return false;
        limit = Math.Max(0, parsed);
        return true;
    }

    private static bool SavedHttpFlag(Dictionary<string, object> properties, string name) =>
        Get(properties, name)?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsDirectHttpHost(string name) =>
        string.Equals(name, "DirectHTTP", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "http links", StringComparison.OrdinalIgnoreCase);

    private static bool HasExplicitDirectHttpAddress(DownloadFile file)
    {
        string address = file.Url?.OriginalString;
        if (address?.StartsWith(DirectHttpWrapper, StringComparison.OrdinalIgnoreCase) == true) return true;
        try
        {
            var descriptor = Parse(file.EngineLink);
            string savedAddress = Get(descriptor, "URL") ?? Get(descriptor, "url");
            return savedAddress?.StartsWith(DirectHttpWrapper, StringComparison.OrdinalIgnoreCase) == true &&
                DirectHttpAddress(address) is { } original && original == DirectHttpAddress(savedAddress);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    private static Uri DirectHttpAddress(string text)
    {
        if (text?.StartsWith(DirectHttpWrapper, StringComparison.OrdinalIgnoreCase) == true)
            text = text.Substring(DirectHttpWrapper.Length);
        return Uri.TryCreate(text, UriKind.Absolute, out Uri uri) && IsWeb(uri) && uri.UserInfo.Length == 0 ? uri : null;
    }

    internal static Uri ReadSavedDirectJobAddress(DownloadFile file)
    {
        if (file.RequiresAccount || file.FileAccount != null || file.Offline || file.DisabledByCrawler ||
            !IsDirectHttpHost(file.EngineHost) && file.EngineHost != "linkcrawlerdeephelper") return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        if (QueuedChecksum(file, properties) == null &&
            (file.HasEstimatedSize || file.Size is not > 0 || SavedHttpFlag(properties, "forcenoverifiedfilesize"))) return null;
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url").ToArray();
        if (retained.Length == 0) return null;
        var references = retained.Append(file.Url?.OriginalString).Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(DirectHttpAddress).Distinct().Take(2).ToArray();
        return references is { Length: 1 } && IsDebridPublicLink(references[0]) && RetiredDownloadMessage(references[0]) == null
            ? references[0] : null;
    }

    private static Dictionary<string, object> ReadQueuedProperties(DownloadFile file)
    {
        try { return Map(Parse(file.EngineLink), "properties"); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
    }

    internal static Uri ReadCrawlerRetryAddress(DownloadFile file, Uri packageSource = null)
    {
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        bool IsRetrySource(Uri candidate) => IsPublishedFileDelivery(candidate) && RetiredDownloadMessage(candidate) == null;
        var original = DirectHttpAddress(file.Url?.OriginalString);
        var explicitSources = ReadSavedCrawlerValues(descriptor, properties, "URL", "url")
            .Select(DirectHttpAddress).Where(IsRetrySource).Distinct().Take(2).ToArray();
        if (explicitSources.Length == 1) return explicitSources[0];
        if (explicitSources.Length > 1) return null;
        if (IsRetrySource(original)) return original;
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL_ORIGIN", "URL_CONTENT", "mainlink")
            .Select(DirectHttpAddress).Where(IsRetrySource).Distinct().Take(2).ToArray();
        return retained.Length == 1 ? retained[0] : retained.Length == 0 && IsRetrySource(packageSource) ? packageSource : null;
    }

    private static IEnumerable<string> ReadSavedCrawlerValues(Dictionary<string, object> descriptor,
        Dictionary<string, object> properties, params string[] keys) =>
        keys.SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) })
            .Where(value => !string.IsNullOrWhiteSpace(value));

    internal static string ReadQueuedChecksum(DownloadFile file) => QueuedChecksum(file, ReadQueuedProperties(file));

    private static string QueuedChecksum(DownloadFile file, Dictionary<string, object> properties)
    {
        string saved = file.Checksum;
        if (DropboxContentHash.IsDigest(saved)) return saved;
        if (saved?.Length == WhirlpoolPrefix.Length + 128 && saved.StartsWith(WhirlpoolPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string hex = QueuedHexDigest(saved.Substring(WhirlpoolPrefix.Length), 128);
            if (hex != null) return WhirlpoolPrefix + hex;
        }
        else if (saved?.Length is 32 or 40 or 64 or 96 or 128 && saved.All(Uri.IsHexDigit)) return saved;

        var exported = Get(properties, "HASHINFO")?.Split('|');
        if (exported?.Length == 4)
        {
            int length = exported[0].ToUpperInvariant() switch
            {
                "MD5" => 32,
                "SHA1" => 40,
                "SHA256" => 64,
                "SHA384" => 96,
                "SHA512" or "WHIRLPOOL" => 128,
                _ => 0
            };
            if (QueuedHexDigest(exported[3], length) is { } hash)
                return exported[0].Equals("WHIRLPOOL", StringComparison.OrdinalIgnoreCase) ? WhirlpoolPrefix + hash : hash;
        }

        return QueuedHexDigest(Get(properties, "SHA512"), 128) ??
            QueuedHexDigest(Get(properties, "SHA384"), 96) ??
            QueuedHexDigest(Get(properties, "SHA256"), 64) ??
            QueuedHexDigest(Get(properties, "SHA1"), 40) ??
            QueuedHexDigest(Get(properties, "MD5"), 32);
    }

    private static string QueuedHexDigest(string value, int length) =>
        length > 0 && value?.Length == length && value.All(Uri.IsHexDigit) ? value : null;

    private static string PreferredQueuedDigest(string saved, params string[] current) =>
        current.FirstOrDefault(digest => digest != null && digest.Length == saved?.Length) ??
        current.FirstOrDefault(digest => digest != null);

    private static DownloadFile RestoreIdentifiedQueuedFile(DownloadFile saved, DownloadFile current, string checksum)
    {
        if (!MatchesQueuedMetadata(saved, current, null)) return null;
        if (checksum == null) return current;
        if (current.Checksum?.Length == checksum.Length)
            return string.Equals(current.Checksum, checksum, StringComparison.OrdinalIgnoreCase) ? current : null;
        if (saved.HasEstimatedSize || current.HasEstimatedSize || !saved.Size.HasValue || current.Size != saved.Size) return null;

        current.Checksum = checksum;
        return current;
    }

    private static bool MatchesQueuedMetadata(DownloadFile file, DownloadFile current, string expected) =>
        current != null && !current.Offline &&
        (file.HasEstimatedSize || file.Size == null || file.Size == current.Size) &&
        (expected == null || string.Equals(expected, current.Checksum, StringComparison.OrdinalIgnoreCase));
}
