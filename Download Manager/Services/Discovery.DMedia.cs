using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Eachporn = "eachporn.com";
    private static readonly Regex EachpornPath = new(@"\A/(?:(?:[a-z]{2}/)?video|embed)/(?<id>[0-9]{1,18})(?:/[-_a-z0-9]+)?/?\z", RegexOptions.IgnoreCase);
    private const string DrTuber = "drtuber.com";
    private const string DuFile = "dufile.com";
    private const string Dzen = "dzen.ru";
    private const string DwVideo = "dw.com";
    private static readonly Regex DrVideoPath = new(@"\A/(?:embed|video)/(?<id>[0-9]{1,18})(?:[-_a-z0-9]+|/[-_a-z0-9]+)?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DuFilePath = new(@"\A/(?:file|down|vip)/(?<id>[a-z0-9]{1,128})\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex DzenPath = new(@"\A/video/watch/[a-f0-9]{24}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DwVideoPath = new(@"\A/[a-z]{2}/[^/]+/(?:av|video)-[0-9]+/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex DMediaAddresses = new("""https://[^\s<>"'\\]+?\.(?:m3u8|mp4|mp3|3gp|webm)(?:\?[^\s<>"'\\]*)?(?=[\s<>"'\\]|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static string DMediaProvider(Uri source)
    {
        if (IsPostVideoAddress(source, Eachporn) && EachpornPath.IsMatch(source.AbsolutePath)) return Eachporn;
        if (IsPostVideoAddress(source, DrTuber) && DrVideoPath.IsMatch(source.AbsolutePath)) return DrTuber;
        if (IsPostVideoAddress(source, DuFile) && DuFilePath.IsMatch(source.AbsolutePath)) return DuFile;
        if (IsPostVideoAddress(source, DwVideo) && DwVideoPath.IsMatch(source.AbsolutePath)) return DwVideo;
        if (IsPostVideoAddress(source, Dzen) && DzenPath.IsMatch(source.AbsolutePath)) return Dzen;
        return null;
    }

    private static Uri DMediaOrigin(string provider) => new("https://www." + provider + "/");

    private async Task<CookieContainer> OpenDMediaAccount(SavedAccount account, CancellationToken token)
    {
        var origin = DMediaOrigin(account.Provider);
        var session = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException($"Enter your {account.Provider} credentials or saved session.");
        string cookie = ReadSiteCookieHeader(secret, account.Provider, origin.Host);
        if (cookie != null)
        {
            foreach (string pair in cookie.Split(';'))
            {
                string item = pair.Trim();
                int separator = item.IndexOf('=');
                if (separator > 0) session.Add(origin, new Cookie(item.Substring(0, separator), item.Substring(separator + 1), "/"));
            }
        }
        bool video = account.Provider == DrTuber;
        if (cookie == null)
        {
            var fields = video ? new Dictionary<string, string> { ["username"] = account.Name, ["password"] = secret,
                ["submit_login"] = "true", ["login_remember"] = "true" } :
                new Dictionary<string, string> { ["type"] = "login", ["nick"] = account.Name, ["pwd"] = secret };
            var (_, reply) = await ReadScopedMemberPage(origin, new Uri(origin, video ? "ajax/login" : "post.php"), session, token,
                fields, account.Provider, request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
            if (video ? !ArdFlag(Parse(reply), "success") : reply.Trim() != "1")
                throw new IOException($"Sign in on {account.Provider} and enter your session cookies if the site requests verification.");
        }
        var (_, profile) = await ReadScopedMemberPage(origin, new Uri(origin, video ? "" : "member/userinfo.php"),
            session, token, siteName: account.Provider);
        bool active = video ? session.GetCookies(origin)["remember"]?.Value is { Length: > 0 } value && value != "deleted" :
            profile.IndexOf("/logout.php", StringComparison.OrdinalIgnoreCase) >= 0;
        if (!active) throw new IOException($"{account.Provider} did not confirm the saved sign-in.");
        account.EngineStatus = !video && profile.IndexOf("到期时间", StringComparison.Ordinal) >= 0 &&
            profile.IndexOf("upvip.php", StringComparison.Ordinal) < 0 ? "Signed in (Premium)" : "Signed in";
        return session;
    }

    private static bool IsDMediaDelivery(Uri address, string provider) => address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsHost(address, provider) || provider == Eachporn && IsHost(address, "eachporn.net") || provider == DuFile && IsHost(address, "sufile.net") ||
            provider == DwVideo && address.Host is "tvdownloaddw-a.akamaihd.net" or "dwstream1-lh.akamaihd.net" ||
            provider == Dzen && (IsHost(address, "strm.yandex.ru") || IsHost(address, "strm.yandex.net") || IsHost(address, "yandex.net")));

    private static void ApplyDMediaRequest(HttpRequestMessage request, Uri target, Uri page, string provider, CookieContainer session)
    {
        if (!IsDMediaDelivery(target, provider)) throw new InvalidDataException("The download redirected outside its file service.");
        request.Headers.Referrer = page;
        if (session != null && target.Host == page.Host && target.Port == page.Port)
        {
            string cookie = session.GetCookieHeader(target);
            if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }
    }

    private async Task<Package> DiscoverDMedia(Uri source, string destination, SavedAccount account,
        CancellationToken token, bool allowBrowser = true)
    {
        string provider = DMediaProvider(source);
        if (provider == null || account != null && (account.Provider != provider || !account.Enabled)) return null;
        var origin = DMediaOrigin(provider);
        string id = provider == DrTuber ? DrVideoPath.Match(source.AbsolutePath).Groups["id"].Value :
            provider == DuFile ? DuFilePath.Match(source.AbsolutePath).Groups["id"].Value :
            provider == Eachporn ? EachpornPath.Match(source.AbsolutePath).Groups["id"].Value : null;
        var page = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        if (provider == DuFile) page = new Uri(origin, "file/" + id + ".html");
        if (provider == DrTuber) page = new Uri(origin, "video/" + id + "/");
        var session = account == null ? null : await OpenDMediaAccount(account, token);
        using var response = await GetFollowing(page, token, (request, target) =>
        {
            if (!IsPostVideoAddress(target, provider)) throw new InvalidDataException("The file page redirected outside its site.");
            ApplyDMediaRequest(request, target, page, provider, session);
        });
        if (!response.IsSuccessStatusCode) return null;
        string html = await ReadText(response.Content, token);
        page = response.RequestMessage.RequestUri;
        if (provider == Eachporn && EachpornPath.Match(page.AbsolutePath).Groups["id"].Value != id) return null;
        string title = FileNames.Safe(WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim());
        if (string.IsNullOrWhiteSpace(title)) title = id ?? page.Segments.Last().Trim('/');
        var package = new Package { Source = source, Name = title, Destination = destination, Account = account };
        if (provider == DuFile)
        {
            if (await AddDuFileAttachment(package, html, page, session, account, token)) return package;
            if (account == null && allowBrowser && RequestBrowserLink != null)
            {
                var (chosen, _) = await RequestBrowserLink(new Uri(origin, "down/" + id + ".html"), token);
                if (!IsDMediaDelivery(chosen, provider)) return null;
                return await DiscoverHttpAttachment(source, chosen, destination, token, candidate => IsDMediaDelivery(candidate, provider),
                    getOnUnsupportedHead: true);
            }
            return null;
        }

        var resources = ReadDMediaAddresses(html, page, provider).ToList();
        if (provider == DrTuber && resources.Count == 0)
        {
            var (_, configuration) = await ReadScopedMemberPage(origin, new Uri(origin, "player_config_json/?vid=" + id),
                session ?? new CookieContainer(), token, siteName: provider);
            resources.AddRange(ReadDMediaAddresses(configuration, page, provider));
        }
        foreach (var asset in resources.Distinct())
        {
            string extension = FileNames.Extension(asset.AbsolutePath).ToLowerInvariant();
            if (extension == ".m3u8")
            {
                var stream = await DiscoverHlsPackage(page, asset, title, destination, token, page);
                if (stream != null)
                {
                    if (provider is DrTuber or DwVideo or Dzen or Eachporn)
                        foreach (var item in stream.Files)
                        {
                            item.DMediaSource = page;
                            item.DMediaAccountName = account?.Name;
                            item.RequiresAccount = account != null;
                        }
                    package.Files.AddRange(stream.Files);
                }
                if (provider == Dzen && package.Files.Count > 0) break;
                continue;
            }
            string name = provider == DwVideo ? FileNames.Safe(Uri.UnescapeDataString(asset.Segments.Last())) : title + extension;
            var file = new DownloadFile { Url = asset, Name = name, Category = FileNames.Category(name) };
            if (account != null || provider is DrTuber or DwVideo or Dzen or Eachporn)
            {
                file.DMediaSource = page;
                file.DMediaAccountName = account?.Name;
                file.RequiresAccount = account != null;
            }
            package.Files.Add(file);
            if (provider == DrTuber) break;
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static IEnumerable<Uri> ReadDMediaAddresses(string html, Uri page, string provider)
    {
        string text = WebUtility.HtmlDecode(html).Replace(@"\/", "/").Replace(@"\u0026", "&");
        foreach (Match link in DMediaAddresses.Matches(text))
            if (Uri.TryCreate(link.Value, UriKind.Absolute, out var address) && IsDMediaDelivery(address, provider)) yield return address;
        foreach (Match match in PostMediaTags.Matches(text))
        {
            string attributes = match.Groups["attributes"].Value;
            string value = ReadHtmlAttribute(attributes, "src");
            if (value.Length == 0) continue;
            if (Uri.TryCreate(page, value, out var address) && IsDMediaDelivery(address, provider) &&
                FileNames.Extension(address.AbsolutePath).ToLowerInvariant() is ".m3u8" or ".mp4" or ".mp3" or ".3gp" or ".webm")
                yield return address;
        }
    }

    private async Task<bool> AddDuFileAttachment(Package package, string html, Uri page, CookieContainer session, SavedAccount account,
        CancellationToken token)
    {
        foreach (Match link in AlphaEpisodeAnchors.Matches(html))
        {
            var attributes = link.Groups["attributes"].Value;
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "href"));
            if (!Uri.TryCreate(page, href, out var address) || !IsDMediaDelivery(address, DuFile) ||
                !address.AbsolutePath.StartsWith("/down/", StringComparison.Ordinal) || DuFilePath.IsMatch(address.AbsolutePath)) continue;
            using var response = await GetFollowing(address, token, (request, target) => ApplyDMediaRequest(request, target, page, DuFile, session), HttpMethod.Head);
            using var probe = response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
                ? await GetFollowing(address, token, (request, target) =>
                {
                    ApplyDMediaRequest(request, target, page, DuFile, session);
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }) : null;
            var metadata = probe ?? response;
            if (!HasAnonymousAttachment(metadata) ||
                metadata.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) continue;
            var (_, name, size) = AnonymousAttachment(metadata);
            if (metadata.StatusCode == HttpStatusCode.PartialContent)
            {
                if (metadata.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0, Length: > 0 } range) continue;
                size = range.Length;
            }
            bool premium = account?.EngineStatus == "Signed in (Premium)";
            package.Files.Add(new DownloadFile
            {
                Url = address, Name = name, Size = size, Category = FileNames.Category(name), DMediaSource = page,
                DMediaAccountName = account?.Name, RequiresAccount = account != null,
                HttpPolicy = new SavedHttpPolicy(premium || metadata.StatusCode == HttpStatusCode.PartialContent, false, 0,
                    MaximumActiveFiles: premium ? 10 : 1)
            });
            package.Name = name;
            return true;
        }
        return false;
    }

    private async Task<DownloadFile> ResolveQueuedDMedia(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false ||
            saved.DMediaAccountName is { } accountName && !string.Equals(account?.Name, accountName, StringComparison.OrdinalIgnoreCase))
            return null;
        string provider = saved.EngineHost switch
        {
            "dwcom" => DwVideo,
            "dzenru" => Dzen,
            "eachporncom" or "eachporn.net" => Eachporn,
            _ => saved.EngineHost
        };
        var properties = ReadQueuedProperties(saved);
        bool IsProviderPage(Uri address) => DMediaProvider(address) == provider;
        var pages = ReadQueuedStreamPages(saved, source, IsProviderPage)
            .Concat(provider == Eachporn ? ReadQueuedDescriptorPages(saved, IsProviderPage) : Array.Empty<Uri>())
            .Prepend(saved.DMediaSource)
            .Append(DirectHttpAddress(Get(properties, "mainlink"))).Where(IsProviderPage)
            .GroupBy(address => provider == Eachporn ? EachpornPath.Match(address.AbsolutePath).Groups["id"].Value :
                address.PathAndQuery, StringComparer.Ordinal).Take(2).ToArray();
        var page = provider != Eachporn && IsProviderPage(saved.DMediaSource) ? saved.DMediaSource :
            pages.Length == 1 ? pages[0].First() : null;
        if (page == null) return null;
        var package = await DiscoverDMedia(page, destination, account, token, allowBrowser: false);
        if (provider == Eachporn && TryRestoreRetainedHls(saved, package, out var stream)) return stream;
        var original = DirectHttpAddress(saved.Url?.OriginalString);
        if (saved.Hls != null || IsDMediaDelivery(original, provider) &&
            original.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var streams = package?.Files.Where(file => IsMatchingPublishedHls(file.Hls, saved.Hls, original)).Take(2).ToArray();
            if (streams?.Length != 1) return null;
            streams[0].Name = saved.Name;
            streams[0].RelativeFolder = saved.RelativeFolder;
            streams[0].Checksum = ReadQueuedChecksum(saved);
            return streams[0];
        }
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var matches = package?.Files.Where(file => file.Hls == null &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        if (current.Size == null)
        {
            using var response = await OpenDMedia(current, account, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token, allowRenewal: false);
            if (!response.IsSuccessStatusCode ||
                response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                IsUnexpectedHtml(response, current)) return null;
            current.Size = response.StatusCode switch
            {
                HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range
                    => range.Length,
                HttpStatusCode.OK when provider == DuFile => response.Content.Headers.ContentLength,
                _ => null
            };
        }
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<Uri> RenewDMediaPlaylist(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (file.DMediaSource != null) RequireDMediaProvider(file, account);
        var package = await DiscoverDMedia(file.DMediaSource ?? file.Url, null, file.RequiresAccount ? account : null, token,
            allowBrowser: false);
        var matches = package?.Files.Where(candidate => candidate.Hls != null && candidate.Hls.Variant == file.Hls.Variant)
            .Take(2).ToArray();
        if (matches?.Length != 1) throw new IOException("The selected playlist rendition is no longer available.");
        return matches[0].Hls.Playlist;
    }

    private static string RequireDMediaProvider(DownloadFile file, SavedAccount account)
    {
        string provider = DMediaProvider(file.DMediaSource);
        if (provider == null || file.RequiresAccount && (account is not { Enabled: true } || account.Provider != provider ||
            !string.Equals(account.Name, file.DMediaAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the account used to add this file.");
        return provider;
    }

    private async Task<HttpResponseMessage> OpenDMedia(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowRenewal = true)
    {
        string provider = RequireDMediaProvider(file, account);
        var session = file.RequiresAccount ? await OpenDMediaAccount(account, token) : null;
        Task<HttpResponseMessage> Send(Uri address) => GetFollowing(address, token, (request, target) =>
        {
            ApplyDMediaRequest(request, target, file.DMediaSource, provider, session);
            range(request, target);
        });
        var response = await Send(file.Url);
        if (allowRenewal && provider is (DrTuber or DuFile or DwVideo or Dzen or Eachporn) &&
            response.StatusCode is (HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
        {
            Package package;
            try
            {
                package = await DiscoverDMedia(file.DMediaSource, null, file.RequiresAccount ? account : null, token,
                    allowBrowser: false);
            }
            catch
            {
                response.Dispose();
                throw;
            }
            var matches = package?.Files.Where(item => item.Hls == null &&
                string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
                (!item.Size.HasValue || !file.Size.HasValue || item.Size == file.Size)).Take(2).ToArray();
            if (matches?.Length == 1 && matches[0].Url != file.Url)
            {
                response.Dispose();
                response = RequireSavedDeliverySize(await Send(matches[0].Url), file, provider);
                if (response.IsSuccessStatusCode && !IsUnexpectedHtml(response, file)) file.Url = matches[0].Url;
            }
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The site returned a page instead of the saved file.");
        }
        return RequireSavedDeliverySize(response, file, provider);
    }
}
