using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string File4Go = "file4go.net";
    internal const string Filecat = "filecat.net";
    private const string FileBig = "filebig.net";
    private const string File2Host = "f2h.io";
    private const string File2Me = "file2.me";
    private static readonly Uri FilecatApi = new("https://api.filecat.net/");
    private static readonly Uri File4GoOrigin = new("https://file4go.net/");
    private static readonly Regex File4GoPath = new(@"\A/[^/]+/[a-z0-9_=]{1,200}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FilecatPath = new(@"\A/f/(?<id>[a-z0-9_-]{1,200})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FileBigPath = new(@"\A/files/[a-z0-9]{1,200}\z", RegexOptions.IgnoreCase);
    private static readonly Regex File2HostAliases = new(@"\Af2h(?:\.nana[0-9]+)?\.co\.il\z", RegexOptions.IgnoreCase);
    private static readonly Regex File2HostPath = new(@"\A/(?:he/)?[a-z0-9]{1,200}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex File2HostDelivery = new("""["'](?<url>(?:(?:https?:)?//[^/"']+)?/files/[a-z0-9]+\|[^"'<>]+)["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex File2MeShare = new(@"\A/d/(?<id>[a-z0-9]{1,200})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex File2MeFile = new(@"\A/Act/fileDown/[a-f0-9]{32}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex File2MeRows = new(@"<tr\b[^>]*>(?<cells>.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex File2MeCell = new(@"<td\b(?<attrs>[^>]*)>(?<value>.*?)</td>", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex File2MeTitle = new("""<h5\b[^>]*class\s*=\s*["']title["'][^>]*>(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex File4GoName = new("""(?:Nome:\s*</b>\s*|<div\b[^>]*id=["']titulo_a["'][^>]*>\s*)(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex File4GoSize = new(@"(?:Tamanho|File size)\s*:\s*</b>\s*(?<value>[^<]+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileBigName = new(@"(?:File:\s*<strong>|<title>\s*Download\s+)(?<value>[^<]+?)(?:</strong>|\s+file\s*</title>)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileBigSize = new(@"Size:\s*<strong>(?<value>[0-9]+)</strong>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex File2HostName = new("""itemprop=["']name["'][^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex File2HostSize = new("""itemprop=["']contentSize["'][^>]*content=["'](?<value>[^"']+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsFile4Go(Uri source) => (IsPostVideoAddress(source, File4Go) || IsPostVideoAddress(source, "file4go.com")) &&
        File4GoPath.IsMatch(source.AbsolutePath);

    private async Task<CookieContainer> OpenFile4GoAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Provider: File4Go, Enabled: true }) throw new IOException("Select an enabled File4Go account.");
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the File4Go password or session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, File4GoOrigin, secret, File4Go);
        else
            await ReadScopedMemberPage(File4GoOrigin, new Uri(File4GoOrigin, "login.html"), jar, token,
                new Dictionary<string, string> { ["acao"] = "logar", ["login"] = account.Name, ["senha"] = secret }, File4Go);
        var (_, profile) = await ReadScopedMemberPage(File4GoOrigin, File4GoOrigin, jar, token, siteName: File4Go);
        if (string.IsNullOrEmpty(jar.GetCookies(File4GoOrigin)["FILE4GO"]?.Value) ||
            profile.IndexOf("Premium Stop:", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("File4Go did not confirm an active premium account.");
        account.EngineStatus = "Signed in (Premium)";
        return jar;
    }

    private async Task<Dictionary<string, object>> ReadFilecat(string path, CookieContainer jar, CancellationToken token, object data = null, Uri page = null)
    {
        Uri target = new(FilecatApi, path);
        using var request = new HttpRequestMessage(data == null ? HttpMethod.Get : HttpMethod.Post, target);
        request.Headers.Accept.ParseAdd("application/json");
        string cookie = jar.GetCookieHeader(target);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (page != null) request.Headers.TryAddWithoutValidation("X-URL", page.AbsoluteUri);
        if (data != null) request.Content = new StringContent(new JavaScriptSerializer().Serialize(data), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (string value in values)
                try { jar.SetCookies(target, value); }
                catch (CookieException) { }
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private async Task<CookieContainer> OpenFilecatAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Filecat }) throw new IOException("Select an enabled Filecat account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the Filecat password or session cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, FilecatApi, secret, Filecat);
        else
        {
            await ReadFilecat("app", jar, token);
            await ReadFilecat("user/signin", jar, token, new { email = account.Name, password = secret });
        }
        var profile = await ReadFilecat("user/get", jar, token);
        if (string.IsNullOrWhiteSpace(account.Name) || !string.Equals(account.Name, Get(profile, "email"), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Filecat did not accept the saved account.");
        account.EngineStatus = ArdFlag(profile, "premium") ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private static string FilePageValue(Regex rule, string html) => WebUtility.HtmlDecode(rule.Match(html).Groups["value"].Value).Trim();

    private static string FFileProvider(Uri source) => IsFile4Go(source) ? File4Go :
            IsPostVideoAddress(source, Filecat) && FilecatPath.IsMatch(source.AbsolutePath) ? Filecat :
            IsPostVideoAddress(source, FileBig) && FileBigPath.IsMatch(source.AbsolutePath) ? FileBig :
            IsWebDestination(source) && source.IsDefaultPort && File2HostPath.IsMatch(source.AbsolutePath) &&
            (IsHost(source, File2Host) || File2HostAliases.IsMatch(source.Host.StartsWith("www.", StringComparison.Ordinal) ? source.Host.Substring(4) : source.Host))
                ? File2Host : null;

    private async Task<Package> DiscoverFFilePage(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string site = FFileProvider(source);
        if (site == null || account != null && (account.Provider != site || !account.Enabled)) return null;
        Uri start = new Uri("https://" + site + source.AbsolutePath);
        string id = null, name;
        long? size;
        bool estimatedSize = false;
        bool premium = false;
        if (site == Filecat)
        {
            id = FilecatPath.Match(start.AbsolutePath).Groups["id"].Value;
            var jar = account == null ? new CookieContainer() : await OpenFilecatAccount(account, token);
            var metadata = await ReadFilecat("file/" + id, jar, token);
            name = Get(metadata, "name");
            size = Number(metadata, "size");
            premium = account?.EngineStatus == "Signed in (Premium)";
            if (ArdFlag(metadata, "premonly") && !premium) throw new IOException("This Filecat file requires a premium account.");
        }
        else
        {
            var jar = account == null ? new CookieContainer() : await OpenFile4GoAccount(account, token);
            var (_, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: site);
            name = FilePageValue(site == File4Go ? File4GoName : site == FileBig ? FileBigName : File2HostName, html);
            string sizeText = FilePageValue(site == File4Go ? File4GoSize : site == FileBig ? FileBigSize : File2HostSize, html);
            size = site == FileBig ? (long.TryParse(sizeText, out var bytes) ? bytes : null) : ParseDataHuSize(sizeText);
            estimatedSize = site != FileBig && size.HasValue && IsFFileSizeEstimate(sizeText);
            premium = account != null;
        }
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = FileNames.Safe(name);
        bool resume = site != FileBig && (site != File4Go || premium);
        var package = new Package { Source = source, Destination = destination, Name = name, Account = account };
        package.Files.Add(new DownloadFile
        {
            Url = start, Name = name, Size = size, HasEstimatedSize = estimatedSize, Category = FileNames.Category(name), RequiresAccount = account != null,
            FFilePage = new PublishedFilePage(site, start, account?.Name, null),
            HttpPolicy = new SavedHttpPolicy(resume, resume && (site != Filecat || premium), 0, MaximumActiveFiles: premium || site == File2Host ? 0 : 1)
        });
        return package;
    }

    private static bool IsFFileSizeEstimate(string text) => DataHuSize.Match(text).Groups["unit"].Value.Length > 1;

    private static (Uri Endpoint, Dictionary<string, string> Fields) ReadFFileForm(Uri origin, Uri page, string html, string actionPrefix,
        Func<Dictionary<string, string>, bool> select = null)
    {
        if (ShareChallenge.IsMatch(html)) return default;
        foreach (Match form in TakefileForms.Matches(html))
        {
            string attrs = form.Groups["attributes"].Value;
            if (!ReadHtmlAttribute(attrs, "method").Equals("post", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "action")), out var endpoint) ||
                !IsTakefileOrigin(origin, endpoint) || !endpoint.AbsolutePath.StartsWith(actionPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string properties = input.Groups["attributes"].Value;
                string field = ReadHtmlAttribute(properties, "name");
                if (field.Length > 0 && (ReadHtmlAttribute(properties, "type").Equals("hidden", StringComparison.OrdinalIgnoreCase) || field.StartsWith("dcode", StringComparison.Ordinal)))
                    fields[field] = WebUtility.HtmlDecode(ReadHtmlAttribute(properties, "value"));
            }
            if (select == null || select(fields)) return (endpoint, fields);
        }
        return default;
    }

    private async Task<(Uri Page, string Html, string Password)> ReadFile2Me(Uri source, CookieContainer jar, string password, bool prompt, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(source, source, jar, token, siteName: File2Me);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var (endpoint, fields) = ReadFFileForm(source, page, html, "/", values =>
                values.ContainsKey("check_pass") && values.Keys.Any(key => key.StartsWith("dcode", StringComparison.Ordinal)));
            if (endpoint == null) return (page, html, password);
            if (password == null && prompt) password = await ReadDropCollectionPassword(File2MeShare.Match(source.AbsolutePath).Groups["id"].Value, token);
            if (password == null) throw new IOException("A password is required for this File2.me share.");
            fields[fields.Keys.First(key => key.StartsWith("dcode", StringComparison.Ordinal))] = password;
            (page, html) = await ReadScopedMemberPage(source, endpoint, jar, token, fields, File2Me);
            if (html.IndexOf("check_pass", StringComparison.OrdinalIgnoreCase) < 0) return (page, html, password);
            if (!prompt) break;
            password = null;
        }
        throw new IOException("File2.me did not accept the share password.");
    }

    private async Task<Package> DiscoverFile2Me(Uri source, string destination, CancellationToken token,
        string protectedPassword = null, bool allowPrompt = true)
    {
        if (!IsPostVideoAddress(source, File2Me) || !File2MeShare.IsMatch(source.AbsolutePath)) return null;
        Uri start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        string storedPassword = protectedPassword == null ? null : SavedAccount.ReadProtectedValue(protectedPassword);
        if (protectedPassword != null && storedPassword == null) return null;
        var (page, html, password) = await ReadFile2Me(start, new CookieContainer(), storedPassword, allowPrompt, token);
        string name = FilePageValue(File2MeTitle, html);
        var package = new Package { Source = start, Name = name.Length == 0 ? File2MeShare.Match(start.AbsolutePath).Groups["id"].Value : FileNames.Safe(name), Destination = destination };
        string saved = password == null ? null : password == storedPassword ? protectedPassword : SavedAccount.ProtectValue(password);
        var found = new HashSet<Uri>();
        foreach (Match row in File2MeRows.Matches(html))
        {
            var cells = File2MeCell.Matches(row.Groups["cells"].Value).Cast<Match>()
                .Where(cell => ReadHtmlAttribute(cell.Groups["attrs"].Value, "class").IndexOf("visible-md", StringComparison.Ordinal) >= 0)
                .Select(cell => WebUtility.HtmlDecode(AlphaMarkupTags.Replace(cell.Groups["value"].Value, "")).Trim()).ToArray();
            foreach (Match link in AlphaEpisodeAnchors.Matches(row.Groups["cells"].Value))
            {
                if (!Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(link.Groups["attributes"].Value, "href")), out var target) ||
                    !IsTakefileOrigin(start, target) || !File2MeFile.IsMatch(target.AbsolutePath) || !found.Add(target)) continue;
                string filename = cells.Length > 1 ? cells[1] : WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim();
                if (filename.Length == 0) filename = target.Segments.Last().Trim('/');
                AddEGalleryFile(package, target, filename, cells.Length > 2 ? ParseDataHuSize(cells[2]) : null);
                var file = package.Files[package.Files.Count - 1];
                file.FFilePage = new PublishedFilePage(File2Me, start, null, saved);
                file.HasEstimatedSize = file.Size.HasValue && IsFFileSizeEstimate(cells[2]);
            }
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedPublishedFile(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string site = saved.EngineHost switch
        {
            "file2hostcom" or "file2host.com" => File2Host,
            "file2me" => File2Me,
            "filebignet" => FileBig,
            "file4go.com" => File4Go,
            "fboom.me" => FileBoom,
            "fileditchcom" or "fileditchalbumsfolder" => FileDitch,
            _ when FileDitchDomains.Contains(saved.EngineHost) => FileDitch,
            "filedonco" => Filedon,
            "filehippocom" or "filehippocomdecrypter" => FileHippo,
            "filehorsecom" => FileHorse,
            "filehostro" => FilehostRo,
            "fileimcom" => FileIm,
            "filemiragecom" => FileMirage,
            "filesharero" => FileShareRo,
            "fileskachatcom" => FileSkachat,
            "filesmonsterdecrypter" or "filesmonsterdecrypted.com" => FilesMonster,
            "filesterme" or "filestermefolder" or "filester.si" or "filester.sh" or "filester.gg" => Filester,
            "fileuploaddotnet" or "fileuploadnetfolder" => FileUploadNet,
            "firestreamto" or "frstream.life" => Firestream,
            "forumxdadeveloperscom" => XdaDevDb,
            "foursynccom" => FourSync,
            "freetporg" => FreeTp,
            "fstorebiz" or "uploadfree.info" or "2speed.net" => Fstore,
            "fuckingfastco" => FastCo,
            "mega.1280.com" => FShare,
            "gamemapscom" => GameMaps,
            "gamesreveurde" => GamesReveur,
            "getsharedcom" => GetShared,
            "gigabazaru" => Gigabaza,
            "girlsharero" => GirlShare,
            "gloriatvdecrypt" => GloriaTv,
            "googlephotos" or "googlephotoscrawler" => GooglePhotos,
            "highpornnet" or "highpornnetcrawler" => HighPornSite(saved.FFilePage?.Page) ?? HighPornSite(saved.Url) ?? HighPornSite(source),
            "hostujenet" => Hostuje,
            "hshoperistame" => Hshop,
            "hotpiccc" or "hotpicccgallery" => IsHost(saved.FFilePage?.Page ?? saved.Url, "hotpic.me") ||
                IsHost(source, "hotpic.me") ? "hotpic.me" : Hotpic,
            "hulksharedecrypted.com" or "hu.lk" => HulkShare,
            "nitrobit.net" => IcerBiz,
            "icloudcom" => Icloud,
            "instagramcom" => Instagram,
            "inboxlv" => InboxFiles,
            "ivooxcom" => Ivoox,
            "genericimgshot" or "genericimgshotcrawler" => ImgShotProvider(saved.FFilePage?.Page) ??
                ImgShotProvider(source) ?? ImgShotProvider(saved.Url),
            "filekareliaru" or "filekareliarudecrypter" or "file.sampo.ru" or "file.kareliadecrypted.ru" => FileKarelia,
            _ => saved.EngineHost
        };
        if (site == null || saved.RequiresAccount && account == null || account != null && account.Provider != site ||
            saved.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool IsPage(Uri address) => site switch
        {
            FileBoom => IsFileBoom(address),
            File2Me => IsPostVideoAddress(address, File2Me) && File2MeShare.IsMatch(address.AbsolutePath),
            FileDitch => IsFileDitchLink(address),
            Filedon => IsPostVideoAddress(address, Filedon) && FiledonPath.IsMatch(address.AbsolutePath),
            FileFactory => IsPostVideoAddress(address, FileFactory) && FactoryFile.IsMatch(address.AbsolutePath),
            FileHippo or FileHorse or FilehostRo or FileIm => CatalogSite(address) == site,
            FileKarelia => IsKarelia(address) && KareliaPath.IsMatch(address.AbsolutePath),
            FileMirage or FileShareRo or FileSkachat => LegacyFileSite(address) == site,
            FilerNet => IsPostVideoAddress(address, FilerNet) && FilerNetFile.IsMatch(address.AbsolutePath),
            FilesMonster => IsMonsterLink(address),
            Filester => IsFilester(address) && FilesterFile.IsMatch(address.AbsolutePath),
            FilestoreTo => IsFilestoreToLink(address),
            FileUploadNet => IsPostVideoAddress(address, FileUploadNet) && UploadNetPage.IsMatch(address.AbsolutePath),
            Firestream => IsFirestream(address) && FirestreamPage.IsMatch(address.AbsolutePath),
            FlashFiles => IsPostVideoAddress(address, FlashFiles) && FlashFilePath.IsMatch(address.AbsolutePath),
            Flickr => IsPostVideoAddress(address, Flickr) && FlickrPhoto.IsMatch(address.AbsolutePath),
            FlyFiles or FourSync or XdaDevDb => FWebFileProvider(address) == site,
            FreeDisc => IsPostVideoAddress(address, FreeDisc) &&
                (FreeDiscPath.Match(address.AbsolutePath).Groups["kind"].Value.Equals("f", StringComparison.OrdinalIgnoreCase) ||
                 FreeDiscEmbed.IsMatch(address.AbsolutePath)),
            FreeTp or Fstore or FastCo => OtherFFileProvider(address) == site,
            FShare => IsFShare(address) && FSharePath.Match(address.AbsolutePath).Groups["kind"].Value.Equals("file", StringComparison.OrdinalIgnoreCase),
            FurAffinity => IsPostVideoAddress(address, FurAffinity) && FurAffinityPost.IsMatch(address.AbsolutePath),
            GameMaps => IsPostVideoAddress(address, GameMaps) && GameMapsPage.IsMatch(address.AbsolutePath),
            GamesReveur => IsPostVideoAddress(address, GamesReveur) && GamesReveurPath.IsMatch(address.AbsolutePath) &&
                GamesReveurId.IsMatch(address.AbsolutePath),
            Gelbooru => IsGelbooruViewingPage(address),
            GetShared => IsPostVideoAddress(address, GetShared) && GetSharedPath.IsMatch(address.AbsolutePath),
            Gigabaza => IsPostVideoAddress(address, Gigabaza) && GigabazaPath.IsMatch(address.AbsolutePath),
            GirlShare => IsPostVideoAddress(address, GirlShare) && GirlSharePath.IsMatch(address.AbsolutePath),
            GigaPeta => IsGigaPeta(address) && GigaPetaFile.IsMatch(address.AbsolutePath),
            GloriaTv => IsPostVideoAddress(address, GloriaTv) && GloriaPath.IsMatch(address.AbsolutePath),
            GooglePhotos => IsPhotosPage(address) && PhotosPath.Match(address.AbsolutePath).Groups["photo"].Success,
            Hatfile => IsHatfilePage(address),
            Foundry => IsPostVideoAddress(address, Foundry) && FoundryWork.IsMatch(address.AbsolutePath),
            HitFile => IsHitFilePage(address),
            Hypnotube => IsHypnotube(address) && IsPostVideoAddress(address, Hypnotube),
            HyperFileShare => IsHyperFilePage(address),
            Hostuje => IsHostujePage(address),
            Hshop => HshopId(address) != null,
            Hotpic or "hotpic.me" => IsHotpic(address) && address.AbsolutePath.StartsWith("/i/", StringComparison.OrdinalIgnoreCase),
            HulkShare => IsHulkShare(address) && (HulkFile.IsMatch(address.AbsolutePath) || HulkSong.IsMatch(address.AbsolutePath)),
            IcerBiz => IsIcerBiz(address),
            IcerBox => IsPostVideoAddress(address, IcerBox) && IcerBoxId.IsMatch(address.AbsolutePath.Trim('/')),
            Icloud => IsIcloudAlbum(address) && address.Fragment.Split(';') is { Length: 2 or 3 } ids &&
                IcloudPhotoId.IsMatch(ids[1]) && (ids.Length == 2 || IcloudChecksum.IsMatch(ids[2])),
            InboxFiles => IsInboxFile(address),
            Ivoox => IsIvooxPage(address),
            IronFiles => IsPostVideoAddress(address, IronFiles) && IronFilePage.IsMatch(address.AbsolutePath),
            Issuu => IsPostVideoAddress(address, Issuu) && IssuuDoc.IsMatch(address.AbsolutePath),
            Iwara => IsIwara(address) && IwaraRoute.Match(address.AbsolutePath).Groups["kind"].Value.ToLowerInvariant() is "video" or "image",
            Instagram => IsPostVideoAddress(address, Instagram) && InstagramPost.IsMatch(address.AbsolutePath),
            Gotporn or GrabItShare => GSignedProvider(address) == site,
            _ when ImgShotHosts.Contains(site) => ImgShotProvider(address) == site && ReadImgShotId(address) != null,
            _ when HighPornHosts.Contains(site) => HighPornSite(address) == site,
            _ => FFileProvider(address) == site
        };
        var page = site is Instagram or Icloud && IsPage(source) ? source :
            IsPage(saved.FFilePage?.Page) ? saved.FFilePage.Page :
            IsPage(saved.Url) ? saved.Url : IsPage(source) ? source : null;
        if (page == null && site == FlashFiles)
        {
            var descriptor = ReadProviderJsonObject(saved.EngineLink);
            var original = DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"));
            var retained = ReadQueuedStreamPages(saved, source, IsPage)
                .Concat(ReadQueuedDescriptorPages(saved, IsPage))
                .Append(original).Where(IsPage)
                .GroupBy(address => address.AbsolutePath.Trim('/'), StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (retained.Length == 1) page = retained[0].First();
            if (retained.Length == 0)
            {
                var ids = new[] { saved.Url, original }.Where(address => IsPostVideoAddress(address, FlashFiles) && address.AbsolutePath == "/pd.php")
                    .Select(address => System.Web.HttpUtility.ParseQueryString(address.Query).GetValues("id"))
                    .Where(values => values?.Length == 1 && Regex.IsMatch(values[0], @"\A[a-zA-Z0-9_-]{3,160}\z"))
                    .Select(values => values[0]).Distinct(StringComparer.Ordinal).Take(2).ToArray();
                if (ids.Length == 1) page = new Uri(FlashFilesOrigin, ids[0]);
            }
        }
        if (page == null) return null;
        if (site == GooglePhotos && saved.Url != null && !IsPhotosMedia(saved.Url) &&
            (!IsPage(saved.Url) || saved.Url.AbsolutePath.TrimEnd('/') != page.AbsolutePath.TrimEnd('/'))) return null;
        if (site == Flickr && IsFlickrAsset(saved.Url) &&
            !saved.Url.Segments.Last().StartsWith(FlickrPhoto.Match(page.AbsolutePath).Groups["id"].Value + "_", StringComparison.Ordinal))
            return null;
        var package = site switch
        {
            FileBoom => await DiscoverFileBoom(page, destination, account, token),
            File2Me => await DiscoverFile2Me(page, destination, token, saved.FFilePage?.ProtectedPassword, allowPrompt: false),
            FileDitch when account == null => await DiscoverFileDitch(page, destination, false, token),
            Filedon when account == null => await DiscoverFiledon(page, destination, token, saved.FFilePage?.ProtectedPassword, allowPrompt: false),
            FileFactory => await DiscoverFileFactory(page, destination, account, false, token),
            FileHippo or FileHorse or FilehostRo or FileIm when account == null => await DiscoverFileCatalog(page, destination, token),
            FileKarelia when account == null => await DiscoverFileKarelia(page, destination, token),
            FileMirage or FileShareRo or FileSkachat when account == null => await DiscoverLegacyFilePage(page, destination, token),
            FilerNet => await DiscoverFilerNet(page, destination, account, false, token),
            FilesMonster => await DiscoverRegionalFilePage(page, destination, account, false, token),
            Filester when account == null => await DiscoverFilester(page, destination, false, token,
                saved.FFilePage?.ProtectedPassword, allowPrompt: false),
            FilestoreTo => await DiscoverRegionalFilePage(page, destination, account, false, token),
            FileUploadNet when account == null => await DiscoverRegionalFilePage(page, destination, null, false, token),
            Firestream when account == null => (await DiscoverFVideoLinks(page, destination, false, token, allowBrowser: false))?.SingleOrDefault(),
            FlashFiles => await DiscoverRegionalFilePage(page, destination, account, false, token),
            Flickr => (await DiscoverFlickr(page, destination, account, false, token))?.SingleOrDefault(),
            FlyFiles or FourSync or XdaDevDb => await DiscoverFlyFilesGroup(page, destination, account, token),
            FreeDisc => await DiscoverFreeDisc(page, destination, account, false, token),
            FreeTp or Fstore or FastCo when account == null => (await DiscoverOtherFLinks(page, destination, false, token))?.SingleOrDefault(),
            FShare => await DiscoverFShare(page, destination, account, false, token),
            FurAffinity => await DiscoverFurAffinity(page, destination, account, false, token),
            GameMaps when account == null => await DiscoverGameMaps(page, destination, token),
            GamesReveur when account == null => await DiscoverGamesReveur(page, destination, token),
            Gelbooru => await DiscoverGelbooru(page, destination, account, false, token),
            GetShared or Gigabaza or GirlShare when account == null => await DiscoverGFormShare(page, destination, token),
            GigaPeta => await DiscoverGigaPeta(page, destination, account, false, token),
            GloriaTv => (await DiscoverGloria(page, destination, account, token))?.FirstOrDefault(group =>
                group.Files.Any(candidate => candidate.FFilePage?.Provider == GloriaTv)),
            GooglePhotos when account == null => await DiscoverGooglePhotos(page, destination, false, token),
            Hatfile when account != null => await DiscoverHatfile(page, destination, account, token),
            Foundry => await DiscoverFoundry(page, destination, account, false, token),
            HitFile => await DiscoverHitFile(page, destination, account, token),
            Hypnotube => await DiscoverHypnotube(page, destination, account, token),
            HyperFileShare => await DiscoverHyperFile(page, destination, account, token),
            Hostuje or Hshop when account == null => await DiscoverHWebFile(page, destination, token),
            Hotpic or "hotpic.me" when account == null => await DiscoverHotpic(page, destination, false, token),
            HulkShare => await DiscoverHulkShare(page, destination, account, false, token),
            IcerBox or IcerBiz when account != null => await DiscoverIcerBox(page, destination, account, false, token),
            Icloud when account == null => await DiscoverIcloud(page, destination, false, token),
            InboxFiles or Ivoox when account == null => await DiscoverIFilePage(page, destination, token),
            IronFiles when account != null => await DiscoverIronFiles(page, destination, account, token),
            Issuu => await DiscoverIssuu(page, destination, account, false, token),
            Iwara => (await DiscoverIwara(page, destination, account, false, token, followMirrors: false))?.SingleOrDefault(),
            Instagram => (await DiscoverInstagram(page, destination, account, false, token))?.SingleOrDefault(),
            Gotporn or GrabItShare => await DiscoverGSignedShare(page, destination, account, token),
            _ when account == null && ImgShotHosts.Contains(site) => await DiscoverImgShot(page, destination, false, token),
            _ when account == null && HighPornHosts.Contains(site) => await DiscoverHighPorn(page, destination, token),
            _ => await DiscoverFFilePage(page, destination, account, token)
        };
        string instagramKey = site == Instagram ? System.Web.HttpUtility.ParseQueryString(page.Fragment.TrimStart('#'))["media"] : null;
        if (site == Instagram && instagramKey == null && package?.Files.Count > 1 && !IsInstagramAsset(saved.Url)) return null;
        var matches = package?.Files.Where(candidate => (string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase) ||
            site == Flickr && saved.Size is > 0 && !saved.HasEstimatedSize && IsFlickrAsset(saved.Url)) &&
            (site != File2Me || saved.Url != null && candidate.Url.AbsolutePath == saved.Url.AbsolutePath) &&
            (site != GloriaTv || !IsPostVideoAddress(saved.Url, GloriaTv) || IsPage(saved.Url) ||
                string.Equals(candidate.Url.AbsolutePath, saved.Url.AbsolutePath, StringComparison.Ordinal)) &&
            (!(HighPornHosts.Contains(site) || site == Iwara) || page.Fragment.Length == 0 ||
                candidate.Url.Fragment == page.Fragment) &&
            (instagramKey == null || System.Web.HttpUtility.ParseQueryString(candidate.Url.Fragment.TrimStart('#'))["media"] == instagramKey)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        bool verifyPhotoAsset = site == GooglePhotos && IsPhotosMedia(saved.Url);
        bool verifyPickedAsset = (site is Hostuje or Hshop or Hotpic or "hotpic.me" or HulkShare or InboxFiles or Ivoox or Issuu or Iwara or Instagram ||
            HighPornHosts.Contains(site)) &&
            IsPublishedFileDelivery(saved.Url) && !IsPage(saved.Url) && (site != Issuu || !IsIssuuEmbedPage(saved.Url));
        if (site == Icloud && saved.Url != null && !IsIcloudAlbum(saved.Url))
        {
            if (!IsIcloudDelivery(saved.Url)) return null;
            verifyPickedAsset = true;
        }
        if ((verifyPhotoAsset || verifyPickedAsset) && (saved.Size is not > 0 || saved.HasEstimatedSize)) return null;
        if (site == GetShared && saved.FFilePage is { Provider: GetShared, ProtectedPassword: not null } previous)
            current.FFilePage = current.FFilePage with { ProtectedPassword = previous.ProtectedPassword };
        bool canProbeLength = site is File2Host or File2Me or File4Go or FileDitch or FileFactory or FileHippo or FileHorse or FilehostRo or FileIm or
            FileKarelia or FileMirage or FileShareRo or FileSkachat or FilesMonster or Filester or FilestoreTo or FileUploadNet or
            Firestream or FlashFiles or Flickr or FlyFiles or FourSync or XdaDevDb or FreeDisc or FreeTp or Fstore or FastCo or FShare or FurAffinity or
            GameMaps or GamesReveur or Gelbooru or GetShared or Gigabaza or GirlShare or GigaPeta or GloriaTv or GooglePhotos or Gotporn or GrabItShare ||
            site is Foundry or HitFile or Hypnotube or HyperFileShare or Hostuje or Hshop or Hotpic or "hotpic.me" or HulkShare or IcerBiz or Icloud ||
            site is InboxFiles or Ivoox or Issuu or Iwara or Instagram || HighPornHosts.Contains(site) || ImgShotHosts.Contains(site);
        if (canProbeLength && saved.Size is > 0 && !saved.HasEstimatedSize &&
            (verifyPhotoAsset || verifyPickedAsset || current.HasEstimatedSize || current.Size != saved.Size))
        {
            current.HasEstimatedSize = true;
            void RequestFirstByte(HttpRequestMessage request, Uri _)
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }
            using var probe = site switch
            {
                FileUploadNet => await OpenFileUploadNet(current, RequestFirstByte, token, allowBrowser: false),
                GetShared or Gigabaza or GirlShare => await OpenGFormShare(current, RequestFirstByte, token, allowInteraction: false),
                GigaPeta => await OpenGigaPeta(current, account, RequestFirstByte, token, allowBrowser: false),
                _ => await OpenFFilePage(current, account, RequestFirstByte, token, allowBrowser: false)
            };
            if (site == Gelbooru && IsPostVideoAddress(saved.Url, Gelbooru) && saved.Url.AbsolutePath != "/index.php" &&
                probe.RequestMessage.RequestUri.AbsolutePath != saved.Url.AbsolutePath) return null;
            if ((verifyPhotoAsset || verifyPickedAsset) && (probe.RequestMessage.RequestUri.Host != saved.Url.Host ||
                probe.RequestMessage.RequestUri.AbsolutePath != saved.Url.AbsolutePath)) return null;
            if (site is FlashFiles or FileFactory &&
                probe.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            current.Size = probe.StatusCode switch
            {
                HttpStatusCode.PartialContent when probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range => range.Length,
                HttpStatusCode.OK => probe.Content.Headers.ContentLength,
                _ => null
            };
            current.HasEstimatedSize = false;
        }
        if (site is FlashFiles or FileFactory or Icloud or Instagram or Issuu)
            current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenFFilePage(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowBrowser = true)
    {
        var saved = file.FFilePage;
        var start = saved.Page;
        string site = saved.Provider;
        if (site == IDrive) return await OpenIDriveFile(file, range, token);
        if (!(site == Iwara && IsIwara(start) || IImageSite(start)?.Name == site || (site == FileDitch ? IsFileDitchLink(start) : site == TwoBay ? IsTwoBay(start) : site == Filester ? IsFilester(start) : site == Firestream ? IsFirestream(start) : IsPostVideoAddress(start, site))) || start.Scheme != "https" ||
            saved.AccountName != null && (account is not { Enabled: true } || account.Provider != site ||
                !string.Equals(account.Name, saved.AccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved page or account is unavailable.");
        var jar = new CookieContainer();
        Uri address = null;
        if (site == File2Me)
        {
            if (!File2MeShare.IsMatch(start.AbsolutePath) || !IsTakefileOrigin(start, file.Url) || !File2MeFile.IsMatch(file.Url.AbsolutePath))
                throw new InvalidDataException("The saved File2.me link is invalid.");
            string password = saved.ProtectedPassword == null ? null : SavedAccount.ReadProtectedValue(saved.ProtectedPassword);
            await ReadFile2Me(start, jar, password, false, token);
            address = file.Url;
        }
        else if (site == FileKarelia)
            address = await ResolveKarelia(file, token);
        else if (site is FileHippo or FileHorse or FilehostRo or FileIm)
        {
            var delivery = await ResolveFileCatalog(file, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (site == FileDitch)
            address = await ResolveFileDitch(start, token);
        else if (site == Filedon)
            address = await ResolveFiledon(saved, token);
        else if (site is FreeTp or Fstore or FastCo)
            address = await ResolveOtherFFile(saved, token);
        else if (site == GamesReveur)
        {
            var delivery = await ResolveGamesReveur(saved, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (site is Gotporn or GrabItShare)
        {
            var delivery = await ResolveGSignedShare(file, saved.AccountName == null ? null : account, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (site == HyperFileShare)
        {
            var delivery = await ResolveHyperFile(start, saved.AccountName == null ? null : account, token);
            address = delivery.Address;
            if (delivery.Session != null) jar = delivery.Session;
        }
        else if (site is Hostuje or Hshop)
            address = await ResolveHWebFile(start, site, token, allowBrowser);
        else if (site == Foundry || IsHypnotube(start))
        {
            if (saved.AccountName != null) jar = await OpenHMember(account, token);
            address = site == Foundry ? await ResolveFoundry(start, jar, token) : (await ReadHypnotube(start, jar, token)).Media;
        }
        else if (site == HiDrive)
            address = await ResolveHiDrive(saved, token);
        else if (site == Hightail && IsHightailFile(start))
        {
            address = start;
            jar.Add(start, new Cookie("sessionId", await HightailSession(token), "/"));
        }
        else if (site == Issuu)
            address = await ResolveIssuu(start, saved.AccountName == null ? null : account, token);
        else if (site == Instagram)
            address = await ResolveInstagram(start, saved.AccountName == null ? null : account, token);
        else if (site == IronFiles)
        {
            var result = await ResolveIronFiles(start, account, token);
            address = result.Address;
            if (result.Cookies != null) jar = result.Cookies;
        }
        else if (site is InboxFiles or Ivoox)
            address = await ResolveIFilePage(start, site, token);
        else if (site == Iwara)
            address = await ResolveIwara(start, saved.AccountName == null ? null : account, token);
        else if (site is IcerBox or IcerBiz)
            address = await ResolveIcerBox(file, account, token);
        else if (site == Icloud)
            address = await ResolveIcloud(start, token);
        else if (IImageSite(start)?.Name == site)
            address = await ResolveIImage(saved, token);
        else if (site == HitFile)
        {
            var result = await ResolveHitFile(start, saved.AccountName == null ? null : account, token, allowBrowser);
            address = result.Address;
            jar = result.Jar;
        }
        else if (HighPornSite(start) == site)
            address = await ResolveHighPorn(start, site, token);
        else if (site == HulkShare)
        {
            var result = await ResolveHulkShare(start, saved.AccountName == null ? null : account, token);
            address = result.Address;
            if (result.Cookies != null) jar = result.Cookies;
        }
        else if (site == HighWay)
            address = await ResolveHighWayCloud(start, account, token);
        else if (site == Hatfile)
            address = await ResolveHatfile(file, account, token);
        else if (IsHotpic(start) && start.AbsolutePath.StartsWith("/i/", StringComparison.OrdinalIgnoreCase))
            address = await ResolveHotpic(start, site, token);
        else if (HMediaSite(start) == site)
            address = (await ReadHMedia(start, site, token)).Address;
        else if (site == GoPro)
            address = await ResolveGoPro(saved, saved.AccountName == null ? null : account, token);
        else if (site == GooglePhotos)
            address = await ResolveGooglePhoto(file, token);
        else if (site == GloriaTv)
        {
            var delivery = await ResolveGloria(file, saved.AccountName == null ? null : account, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (site == Gigafile)
            address = ResolveGigafile(file);
        else if (site == GameMaps)
        {
            var delivery = await ResolveGameMaps(saved, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (ImgShotHosts.Contains(site))
            address = await ResolveImgShot(saved, token);
        else if (site == Gelbooru)
        {
            var delivery = await ResolveGelbooru(saved, saved.AccountName == null ? null : account, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (site is FShare or FurAffinity)
        {
            var selectedAccount = saved.AccountName == null ? null : account;
            var delivery = site == FShare
                ? await ResolveFShare(saved, selectedAccount, token)
                : await ResolveFurAffinity(saved, selectedAccount, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (site == FreeDisc)
        {
            var delivery = await ResolveFreeDisc(saved, saved.AccountName == null ? null : account, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (site == FreeTransfert)
            address = await ResolveFreeTransfert(start, token);
        else if (site is "up.4share.vn" or "www.4shared.com")
            address = await ResolveFourShareItem(saved, token);
        else if (site is FlyFiles or FourSync or XdaDevDb)
        {
            var delivery = await ResolveFlyFilesGroup(saved, saved.AccountName == null ? null : account, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (site == Flickr)
            address = await ResolveFlickr(start, saved.AccountName == null ? null : account, token);
        else if (site == Firestream)
            address = await ResolveFirestream(start, token);
        else if (site == Filester)
            address = await ResolveFilester(saved, token);
        else if (site is FilesMonster or FilestoreTo or FlashFiles)
        {
            var delivery = await ResolveRegionalFilePage(saved, saved.AccountName == null ? null : account, token);
            address = delivery.Address;
            jar = delivery.Cookies;
        }
        else if (site == FilerNet)
            address = await ResolveFilerNet(start, saved.AccountName == null ? null : account, token);
        else if (site is FileMirage or FileShareRo or FileSkachat or TwoBay)
        {
            var delivery = await ResolveLegacyFilePage(start, token, saved.AccountName == null ? null : account);
            address = delivery.Address;
            jar = delivery.Cookies;
        }
        else if (site == FileFactory)
        {
            var delivery = await ResolveFileFactory(start, saved.AccountName == null ? null : account, token);
            address = delivery.Address;
            if (delivery.Cookies != null) jar = delivery.Cookies;
        }
        else if (site == FileBoom)
            address = await ResolveFileBoom(start, saved.AccountName == null ? null : account, token);
        else if (site == Filecat)
        {
            if (saved.AccountName != null) jar = await OpenFilecatAccount(account, token);
            string id = FilecatPath.Match(start.AbsolutePath).Groups["id"].Value;
            if (id.Length == 0) throw new InvalidDataException("The saved Filecat link is invalid.");
            await ReadFilecat("app", jar, token, page: start);
            var data = await ReadFilecat("dwnldreq", jar, token, new { id = (string)null, file_uid = id, captcha_token = (string)null }, start);
            if (!ArdFlag(data, "captcha_needed"))
            {
                long seconds = Number(data, "wait_sec") ?? 0;
                if (seconds is > 0 and <= 120) await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                string link = Get(data, "link");
                if (seconds <= 120 && !string.IsNullOrWhiteSpace(link))
                    Uri.TryCreate(link.IndexOf("://", StringComparison.Ordinal) >= 0 ? link : "https://" + link.TrimStart('/'), UriKind.Absolute, out address);
            }
        }
        else
        {
            if (site == File4Go && saved.AccountName != null) jar = await OpenFile4GoAccount(account, token);
            var (page, html) = await ReadScopedMemberPage(start, start, jar, token, siteName: site);
            if (site == FileBig)
            {
                foreach (Match field in TakefileInputs.Matches(html))
                {
                    string attrs = field.Groups["attributes"].Value;
                    if (ReadHtmlAttribute(attrs, "name") != "t" || ReadHtmlAttribute(attrs, "type") != "hidden") continue;
                    string value = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
                    if (value.Length > 0) address = new UriBuilder(page) { Query = "t=" + Uri.EscapeDataString(value) }.Uri;
                    break;
                }
            }
            else if (site is File4Go or File2Host)
            {
                var (endpoint, fields) = ReadFFileForm(start, page, html, site == File4Go ? "/getdownload" : "/thanks/");
                if (endpoint != null && (site == File2Host || saved.AccountName == null))
                    (page, html) = await ReadScopedMemberPage(start, endpoint, jar, token, fields, site);
                if (site == File2Host && File2HostDelivery.Match(html) is { Success: true } delivery)
                    Uri.TryCreate(page, WebUtility.HtmlDecode(delivery.Groups["url"].Value), out address);
                if (site == File4Go)
                    foreach (Match link in AlphaEpisodeAnchors.Matches(html))
                    {
                        string label = AlphaMarkupTags.Replace(link.Groups["label"].Value, "").Trim();
                        string attrs = link.Groups["attributes"].Value;
                        if (!label.Equals("Download", StringComparison.OrdinalIgnoreCase) &&
                            ReadHtmlAttribute(attrs, "class").IndexOf("novobotao download", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (Uri.TryCreate(page, WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href")), out address) && address != start) break;
                        address = null;
                    }
            }
        }

        if (address == null && allowBrowser && RequestBrowserLink != null && site != File2Me && saved.AccountName == null)
            (address, _) = await RequestBrowserLink(start, token);
        if (!IsPublishedFileDelivery(address)) throw new IOException($"{site} did not provide a downloadable link.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target) || site == GooglePhotos && !IsPhotosMedia(target) || site == Icloud && !IsIcloudDelivery(target) || site == Iwara && !IsIwaraDelivery(target) || site == Instagram && !IsInstagramAsset(target) || site == Issuu && !IsIssuuDelivery(target) || site == Flickr && !IsFlickrAsset(target) || site == Gelbooru && !IsPostVideoAddress(target, Gelbooru) || ImgShotHosts.Contains(site) && !IsPostVideoAddress(target, site))
                throw new InvalidDataException("The download redirected to an invalid address.");
            if (IsTakefileOrigin(start, target) || site == HyperFileShare && IsHost(target, HyperFileShare))
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            if (target.Host == address.Host) request.Headers.Referrer = start;
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException($"{site} returned a page instead of the file.");
        }
        return site is File2Host or File2Me or File4Go or FileBig or FileBoom or Filecat or FileDitch or Filedon or
            FileFactory or FileHippo or FileHorse or FilehostRo or FileIm or FileKarelia or FileMirage or FileShareRo or
            FileSkachat or FilerNet or FilesMonster or Filester or FilestoreTo or Firestream or FlashFiles or Flickr or
            FlyFiles or FourSync or XdaDevDb or FreeDisc or FreeTp or Fstore or FastCo or FShare or FurAffinity or GameMaps or GamesReveur or Gelbooru or Gigafile ||
            ImgShotHosts.Contains(site)
            ? RequireSavedDeliverySize(response, file, site) : response;
    }

    private static bool IsPublishedFileDelivery(Uri target) => target is { Scheme: "https" } && IsDebridPublicLink(target);
}
