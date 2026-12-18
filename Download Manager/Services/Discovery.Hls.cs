using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed class HlsKey
{
    internal HlsKey(Uri address, string initializationVector, Uri referrer = null, Action<HttpRequestMessage, Uri> configure = null)
    {
        Address = address;
        InitializationVector = initializationVector;
        Referrer = referrer;
        Configure = configure;
    }

    internal Uri Address { get; }
    internal Uri Referrer { get; }
    internal string InitializationVector { get; }
    internal Action<HttpRequestMessage, Uri> Configure { get; }

    internal ICryptoTransform CreateDecryptor(byte[] key, ulong sequence, PaddingMode padding = PaddingMode.PKCS7)
    {
        string hex = InitializationVector ?? sequence.ToString("X32", CultureInfo.InvariantCulture);
        var iv = new byte[16];
        for (int index = 0; index < iv.Length; index++)
            iv[index] = Convert.ToByte(hex.Substring(index * 2, 2), 16);
        using var aes = Aes.Create();
        aes.Padding = padding;
        return aes.CreateDecryptor(key, iv);
    }
}

internal sealed record MediaPart(Uri Address, long? Offset = null, long? Length = null, decimal Start = 0, bool Audio = false,
    string Validator = null, HlsKey Key = null, ulong Sequence = 0, Uri Referrer = null, long? ExactLength = null, bool IncludeOrigin = false,
    Action<HttpRequestMessage, Uri> Configure = null);
internal sealed record MediaSequence(MediaPart[] Parts, string Identity, bool Resumable, MediaPart AudioInitialization = null,
    bool TransportStream = false, bool ByteChunks = false)
{
    internal MediaPart[] SubtitleParts { get; init; }
    internal bool SubtitleHasHeaderPart { get; init; }
    internal string SubtitleLanguage { get; init; }
    internal string SubtitleName { get; init; }
}

internal sealed partial class Discovery
{
    private sealed record HlsVariant(string Id, string Label, Uri Playlist, Uri Audio = null, long Bandwidth = 0)
    {
        internal int? FrameRate { get; init; }
        internal long? AverageBandwidth { get; init; }
        internal string AudioGroup { get; init; }
        internal string AudioLanguage { get; init; }
        internal string AudioName { get; init; }
        internal Uri Subtitle { get; init; }
        internal string SubtitleLanguage { get; init; }
        internal string SubtitleName { get; init; }
    }
    private sealed record HlsManifest(Uri Address, string Text, string[] Lines, Uri Referrer, Action<HttpRequestMessage, Uri> Configure);

    private static bool IsMediaAddress(Uri address) =>
        address is { IsAbsoluteUri: true, UserInfo.Length: 0 } && IsWeb(address);

    internal static bool TryParseHlsInput(string value, out Uri address)
    {
        address = null;
        const string prefix = "m3u8://";
        return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(value.Substring(prefix.Length), UriKind.Absolute, out var native) && IsDebridPublicLink(native) &&
            Uri.TryCreate("nativehls:" + value.Substring(prefix.Length), UriKind.Absolute, out address);
    }

    internal static bool IsHlsInput(Uri source) => source is { IsAbsoluteUri: true, Scheme: "nativehls" };

    private static (Uri Playlist, Uri Referrer) HlsInput(Uri source)
    {
        if (IsHlsInput(source) && !Uri.TryCreate(source.OriginalString.Substring("nativehls:".Length), UriKind.Absolute, out source))
            return default;
        if (!IsMediaAddress(source)) return default;
        var builder = new UriBuilder(source) { Fragment = "" };
        var fields = source.Query.TrimStart('?').Split('&');
        string raw = fields.Concat(source.Fragment.TrimStart('#').Split('&')).FirstOrDefault(field =>
            field.StartsWith("forced_referer=", StringComparison.OrdinalIgnoreCase));
        if (raw == null) return (builder.Uri, null);
        builder.Query = string.Join("&", fields.Where(field => !field.StartsWith("forced_referer=", StringComparison.OrdinalIgnoreCase)));
        string value = Uri.UnescapeDataString(raw.Substring("forced_referer=".Length));
        if (!Uri.TryCreate(value, UriKind.Absolute, out var referrer) || !IsDebridPublicLink(referrer))
        {
            try { value = new UTF8Encoding(false, true).GetString(DecodeBundleBase64(value)); }
            catch (Exception error) when (error is FormatException or DecoderFallbackException) { return (builder.Uri, null); }
            if (!Uri.TryCreate(value, UriKind.Absolute, out referrer) || !IsDebridPublicLink(referrer)) referrer = null;
        }
        return (builder.Uri, referrer);
    }

    private async Task<Package> DiscoverHlsFile(Uri source, string destination, CancellationToken token, Uri savedReferrer = null,
        bool includeAlternateAudio = false)
    {
        var (playlist, referrer) = HlsInput(source);
        if (playlist == null || !IsHlsInput(source) && !playlist.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            return null;
        string title = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(playlist.Segments.Last()));
        return await DiscoverHlsPackage(playlist, playlist, title, destination, token, savedReferrer ?? referrer,
            includeAlternateAudio: includeAlternateAudio);
    }

    private async Task<Package> DiscoverHlsPackage(Uri source, Uri playlist, string title, string destination,
        CancellationToken token, Uri referrer = null, Action<HttpRequestMessage, Uri> configure = null, bool includeAlternateAudio = false)
    {
        var manifest = await ReadHlsManifest(playlist, token, referrer, configure);
        var package = new Package { Source = source, Name = title, Destination = destination };
        bool arte = IsArteVideo(source);
        foreach (var variant in ReadHlsVariants(manifest, arte || includeAlternateAudio, includeSubtitles: arte))
        {
            token.ThrowIfCancellationRequested();
            var sequence = await ReadHlsSequence(manifest, variant, token);
            if (sequence == null || sequence.TransportStream && !await ProbeTransportStream(sequence.Parts[0], token))
                continue;
            package.Files.Add(new DownloadFile
            {
                Name = title + variant.Label + ".mp4", Url = source, Category = FileCategory.Video,
                Hls = new HlsFile(playlist, variant.Id) { Referrer = referrer, RenditionPlaylist = variant.Playlist,
                    ArteSubtitle = variant.Subtitle, FrameRate = variant.FrameRate, AverageBandwidth = variant.AverageBandwidth,
                    AudioGroup = variant.AudioGroup, AudioLanguage = variant.AudioLanguage, AudioName = variant.AudioName,
                    IncludeAlternateAudio = includeAlternateAudio }
            });
        }
        return package.Files.Count == 0 ? null : package;
    }

    internal async Task<MediaSequence> ResolveHlsSequenceForAccount(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (HydraxId(file.Url) != null) return await ResolveHydrax(file, token);
        var playlist = file.Hls.Brightcove ? await ResolveBrightcovePlaylist(file, token) : file.Hls.Playlist;
        Uri renewedReferrer = null;
        Action<HttpRequestMessage, Uri> configure = null;
        if (IsDeluxeStream(file.Url)) playlist = await RenewDeluxeStream(file, false, token);
        if (file.FFilePage is { Provider: AshemaleTube or BigCamTube } memberVideo)
        {
            if (!IsMemberDownloadAccount(memberVideo.Provider, account) || file.FileAccount?.Matches(account) == false ||
                !string.Equals(memberVideo.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Select the saved account for this member video.");
            string cookie = await OpenVideoSiteSession(account, token);
            var package = await DiscoverMemberMedia(memberVideo.Page, "", account, token, cookie);
            var matches = package?.Files.Where(candidate => IsMatchingPublishedHls(candidate.Hls, file.Hls, null)).Take(2).ToArray();
            if (matches?.Length != 1) throw new IOException("The selected member video quality is no longer available.");
            playlist = matches[0].Hls.Playlist;
            file.Hls = file.Hls with { Referrer = matches[0].Hls.Referrer };
            configure = MemberVideoHlsScope(memberVideo.Provider, cookie);
        }
        if (IsAdultTimePlaylistJob(file)) playlist = await RenewAdultTimeStream(file, account, playlist: true, token);
        if (file.EroProfilePage != null) (playlist, configure) = await RenewEroProfilePlaylist(file, account, token);
        if (file.EvilAngelAsset) (playlist, configure) = await RenewEvilAngelPlaylist(file, account, token);
        if (IsEroVideoPage(file.Url) && !file.RequiresAccount)
        {
            var renewedVideo = await ResolveQueuedEroVideo(file, file.Url, "", token);
            if (renewedVideo?.Hls == null) throw new IOException("The video site did not renew the selected playlist.");
            playlist = renewedVideo.Hls.Playlist;
            configure = EroVideoPlaylistScope;
        }
        if (file.Url.Fragment == KvsSavedPlaylist && KvsProvider(file.Url) is { } kvsSite)
        {
            string cookie = null;
            if (file.RequiresAccount)
            {
                if (!KvsUsesMemberPlaylists(kvsSite) || file.MemberVideoAccount?.Matches(account) != true)
                    throw new IOException("Select the saved account for this member video.");
                cookie = await KvsDownloadCookie(account, token);
                if (cookie == null) throw new IOException("Sign in to the video site and save the authorized browser session.");
                configure = KvsPlaylistHeaders(kvsSite, cookie);
            }
            playlist = await RenewKvsPlaylist(file, kvsSite, cookie, token);
        }
        bool atv = IsAtvPage(file.Url);
        if (atv || IsAvPlayerPage(file.Url) || IsBeegVideoPage(file.Url) || IsBibelTvPage(file.Url) || IsBiqlePage(file.Url) ||
            IsBoysfoodVideo(file.Url) || IsBrighteonPage(file.Url) || IsBundestagPage(file.Url) || IsCamInspectorListing(file.Url) ||
            IsCdVsEmbed(file.Url) || ChipKind(file.Url) == "video" || IsDctpPage(file.Url) || IsDliveReplay(file.Url) ||
            IsDoubleJProgram(file.Url) || IsEltrecePage(file.Url) || IsEmpflixPage(file.Url) ||
            IsRenewablePublicVideoPage(file.Url, "collectionofbestporn.com") ||
            IsCrackedVideo(file.Url) || IsRenewablePublicVideoPage(file.Url, "crazyshit.com") ||
            IsRenewablePublicVideoPage(file.Url, "bigholestube.com") ||
            IsRenewablePublicVideoPage(file.Url, "bigshare.io") || IsBiguzVideoPage(file.Url) ||
            IsRenewablePublicVideoPage(file.Url, "bdsmstreak.com") || IsRenewablePublicVideoPage(file.Url, "bestcam.tv") ||
            IsRenewablePublicVideoPage(file.Url, "animegg.org") || IsRenewablePublicVideoPage(file.Url, "ani-stream.com") ||
            IsRenewablePublicVideoPage(file.Url, "anyporn.com") || IsRenewablePublicVideoPage(file.Url, "anysex.com") ||
            IsRenewablePublicVideoPage(file.Url, "aporntv.com") ||
            !file.RequiresAccount && (IsBangPublicWatchPage(file.Url) || IsRenewablePublicVideoPage(file.Url, AshemaleTube) ||
                IsRenewablePublicVideoPage(file.Url, BigCamTube)) ||
            ArchivebateSite(file.Url) is { } archivebate && ArchivebateVideoPath.IsMatch(file.Url.AbsolutePath))
            playlist = await RenewPublicVideoPlaylist(file, token);
        if (IsAlphaEpisode(file.Url))
        {
            var (media, _) = await ReadAlphaEpisode(file.Url, token);
            if (media == null || !IsPlaylist(media))
                throw new IOException("Alpha TV did not renew the selected playlist.");
            playlist = media;
        }
        if (IsArteVideo(file.Url)) playlist = await RenewArteManifest(file, playlist, token);
        if (IsFacecastRecording(file.Url))
        {
            playlist = await RenewFacecastPlaylist(file, token);
            configure = ValidateFacecast;
        }
        if (FPublishedVideoProvider(file.Url) == Fapality)
            playlist = await RenewFPublishedVideoPlaylist(file, token);
        if (file.Hls.BbcVersion != null)
            playlist = await RenewBbcPlaylist(file, token);
        if (file.AbstreamFile != null)
            playlist = await RenewAbstreamPlaylist(file, account, token);
        if (IsDoodShare(file.Url) && !IsDoodFolder(file.Url))
            playlist = await RenewDoodPlaylist(file, account, token);
        if (DMediaProvider(file.DMediaSource ?? file.Url) is DrTuber or DwVideo or Dzen or Eachporn)
            playlist = await RenewDMediaPlaylist(file, account, token);
        if (IsEPornerPage(file.EPornerPage ?? file.Url))
            playlist = await RenewEPornPlaylist(file, account, token);
        if (IsAdultEmpireSavedPreview(file.Url))
            playlist = await RenewAdultEmpirePreview(file.Url, token);
        if (file.FFilePage?.Provider == Hanime)
            playlist = await RenewHanimeMedia(file, account, token);
        if (!file.RequiresAccount && HqqPage(file.Url) != null && !IsPlaylist(file.Url))
            playlist = await RenewHqqPlaylist(file, token);
        if (file.FFilePage?.Provider == ArdMediathek)
            playlist = await RenewArdPlaylist(file, account, token);
        if (ZdfKey.IsMatch(file.Url.Fragment) && ZdfSite(file.Url) != null)
            playlist = (await RenewZdf(file.Url, token)).Asset ?? throw new IOException("ZDF did not renew the selected playlist.");
        if (TMediaFragment.IsMatch(file.Url.Fragment) && (IsTedTalk(file.Url) || IsTf1Video(file.Url)))
            playlist = await RenewTPublicMedia(file.Url, token);
        if ((IsThreeCatSource(file.Url) || IsThreeQSource(file.Url)) && TMediaFragment.IsMatch(file.Url.Fragment))
            playlist = await RenewThreeMedia(file.Url, token);
        if (IsTube8Source(file.Url) && file.RequiresAccount && account is not { Enabled: true, Provider: Tube8 })
            throw new IOException("Select the enabled Tube8 account for this download.");
        if (IsTwitchSource(file.Url))
            playlist = (await ReadPublicTwitchMedia(JPublicAddress(file.Url), token)).Media ??
                throw new IOException("Twitch did not renew this playlist.");
        if (Fc2Canonical(file.Url) != null)
        {
            if (file.FileAccount?.Matches(account) == false ||
                file.RequiresAccount && (account is not { Enabled: true } || account.Provider != Fc2VideoProvider(file.Url)))
                throw new IOException("Select the saved account for this playlist.");
            var refreshed = await ReadFc2Video(file.Url, file.RequiresAccount ? account : null, token);
            if (refreshed.Asset == null || !IsPlaylist(refreshed.Asset))
                throw new IOException("The video service did not renew the saved playlist.");
            playlist = refreshed.Asset;
        }
        if (IsVivaSelection(file.Url)) playlist = await RenewVivaSelection(file.Url, token);
        if (VkCanonical(file.Url) != null)
        {
            if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Vk })
                throw new IOException("Select the saved VK account for this playlist.");
            var selected = await ReadVkMedia(file.Url, file.RequiresAccount ? account : null, token);
            if (selected.Asset == null || !IsPlaylist(selected.Asset))
                throw new IOException("VK did not renew the selected playlist.");
            playlist = selected.Asset;
        }
        if (VscoCanonical(file.Url) != null)
        {
            if (file.FileAccount?.Matches(account) == false || file.RequiresAccount && account is not { Enabled: true, Provider: Vsco })
                throw new IOException("Select the saved VSCO account for this playlist.");
            var selected = await ReadVscoItem(file.Url, file.RequiresAccount ? account : null, token);
            if (selected.Asset == null || !IsPlaylist(selected.Asset))
                throw new IOException("VSCO did not renew the selected playlist.");
            playlist = selected.Asset;
        }
        if (file.FFilePage?.Provider is Xnxx or XnxxGold or XVideos)
            playlist = (await RenewXVideo(file, account, token)).Asset;
        if (IsXtremeStream(file.Url) || IsXpornium(file.Url))
            playlist = (await RenewXLinkedVideo(file, token)).Asset;
        if (file.FFilePage?.Provider == XHamster)
            playlist = (await RenewXHamsterVideo(file, account, token)).Asset;
        if (WsjVideoId(file.Url) != null)
        {
            var selected = await ReadWsjVideo(file.Url, token);
            if (selected.Address == null || !IsPlaylist(selected.Address)) throw new IOException("The publisher did not renew the selected playlist.");
            playlist = selected.Address;
        }
        if (WistiaId(file.Url).Length > 0)
        {
            var selected = await ReadWistia(file.Url, token);
            if (selected.Media == null || !IsPlaylist(selected.Media)) throw new IOException("Wistia did not renew the published playlist.");
            playlist = selected.Media;
        }
        if (WMemberProvider(file.Url) != null)
            playlist = (await RenewWMemberMedia(file, account, token)).Asset;
        if (VPublicProvider(file.Url) is { } vPublic)
        {
            var refreshed = await ReadVPublicAsset(file.Url, vPublic, token,
                VidcloudDomains.Contains(vPublic) ? ReadVidcloudReferrer(file) : null);
            if (refreshed.Asset == null || !IsPlaylist(refreshed.Asset))
                throw new IOException("The video service did not renew the published playlist.");
            playlist = refreshed.Asset;
        }
        if (AnonymousShareProvider(file.Url) is { } vShare && UsesPublishedSharePlaylist(vShare))
        {
            if (file.RequiresAccount && (account is not { Enabled: true } || account.Provider != vShare ||
                file.FileAccount is { } bound && !string.Equals(account.Name, bound.Name, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Select the saved account for this playlist.");
            var cookies = file.RequiresAccount ? await OpenShareSiteSession(account, token) : null;
            var (_, asset, _, _) = await ReadVSharePlaylist(file.Url, vShare, cookies, token);
            playlist = asset ?? throw new IOException("The sharing service did not renew the published playlist.");
        }
        if (TThirdMediaProvider(file.Url) is { } tThird)
        {
            if (file.FileAccount?.Matches(account) == false ||
                tThird == Tube8 && file.RequiresAccount && account is not { Enabled: true, Provider: Tube8 })
                throw new IOException("Select the saved account for this playlist.");
            var renewed = await ReadTThirdMedia(file.Url, tThird, token, account);
            playlist = renewed.Media ?? throw new IOException("The provider did not renew this playlist.");
            if (tThird == Upload18)
            {
                renewedReferrer = renewed.Page;
                configure = Upload18PlaylistHeaders(renewedReferrer, playlist);
            }
        }
        if (TArchiveHost(file.Url) == ThotPorn)
            playlist = (await ReadTArchivePage(file.Url, ThotPorn, token)).Asset ??
                throw new IOException("The video site did not renew the selected playlist.");
        if (IsSvtPage(file.Url))
        {
            playlist = (await ReadSvtVideo(file.Url, token)).Media ??
                throw new IOException("SVT did not renew the selected playlist.");
        }
        if (IsSrgSource(file.Url) && SrgSelection.IsMatch(file.Url.Fragment))
            playlist = await RenewSrg(file, token);
        if (IsSpankBangSource(file.Url) && SpankBangSaved.IsMatch(file.Url.Fragment))
        {
            var refreshed = await RenewSpankBang(file, account, token);
            if (!IsPlaylist(refreshed.Delivery)) throw new IOException("The saved SpankBang playlist format changed.");
            playlist = refreshed.Delivery;
        }
        if (IsSproutSource(file.Url))
        {
            var refreshed = await ResolveSprout(file.Url, SavedAccount.ReadProtectedValue(file.ProtectedSproutPassword), false, token);
            if (refreshed.Delivery == null || !IsPlaylist(refreshed.Delivery))
                throw new IOException("SproutVideo did not renew the saved playlist.");
            playlist = refreshed.Delivery;
        }
        if (IsSlidesLiveSource(file.Url))
        {
            var refreshed = await ReadSlidesLive(file.Url, token);
            playlist = SlidesLivePlaylist(refreshed.Page, refreshed.Player) ??
                throw new IOException("SlidesLive did not renew the selected video.");
        }
        if (IsShahidSource(file.Url))
        {
            var selected = SelectBoundProviderAccount(file, account, ShahidProvider);
            var refreshed = await ResolveShahid(file.Url, selected, file.RequiresAccount, token);
            if (refreshed.Media == null || !IsPlaylist(refreshed.Media)) throw new IOException("Shahid did not renew the video playlist.");
            playlist = refreshed.Media;
        }
        if (IsSuicideGirls(file.Url) && SgVideo.IsMatch(file.Url.AbsolutePath))
        {
            playlist = await RenewSgVideo(file.Url, SelectBoundProviderAccount(file, account, SuicideGirls), token);
            if (playlist == null || !IsPlaylist(playlist)) throw new IOException("SuicideGirls did not renew the selected playlist.");
        }
        if (IsYouNowReplay(file.Url))
            playlist = (await ReadYouNowReplay(file.Url, token)).Media ?? throw new IOException("YouNow did not renew the replay.");
        if (SMediaProvider(file.Url) is { } sMediaProvider)
        {
            var refreshed = await ReadSMedia(file.Url, sMediaProvider, token);
            if (refreshed.Media == null || !IsPlaylist(refreshed.Media))
                throw new IOException("The provider did not renew the selected video playlist.");
            playlist = refreshed.Media;
        }
        if (IsPlaymateVideo(file.Url))
            playlist = (await ReadPlaymate(file.Url, token)).Playlist ?? throw new IOException("Playmate did not renew the video playlist.");
        if (IsPlayvidsVideo(file.Url) && (!file.RequiresAccount || account != null))
            playlist = await RenewPlayvids(file, account, true, token);
        if (PPublishedProvider(file.Url) is { } pMediaProvider)
        {
            var member = SelectBoundProviderAccount(file, account, Pornone);
            playlist = (await ReadPPublished(file.Url, pMediaProvider, true, token, file.RequiresAccount ? member : null)).Media?.Address ??
                throw new IOException("The provider did not renew the video playlist.");
        }
        if (IsHubSource(file.Url) && HubAsset.IsMatch(file.Url.Fragment))
        {
            if (file.RequiresAccount && account is not { Enabled: true, Provider: HubMedia })
                throw new IOException("Select the saved account for this playlist.");
            playlist = await RenewHubItem(file, account, token);
        }
        if (IsNonkWatch(file.Url))
            playlist = (await ReadNonkTube(file.Url, token)).Media ?? throw new IOException("NonkTube did not renew its playlist.");
        if (NVideoProvider(file.Url) is { } nVideo)
            playlist = (await ReadNVideo(file.Url, nVideo, token)).Media ?? throw new IOException($"{nVideo} did not renew its playlist.");
        if (IsNicoWatch(file.Url))
            (playlist, configure) = await RenewNicoPlaylist(file, account, token);
        if (OdyseeClaimUrl(file.Url) != null)
            playlist = (await ReadOdysee(file.Url, token)).Media ?? throw new IOException("Odysee did not renew its playlist.");
        if (OkVideoId(file.Url).Length > 0)
            playlist = await RenewOkPlaylist(file, account, token);
        if (OkXxxId(file.Url).Length > 0)
            playlist = (await ReadOkXxx(file.Url, token)).Media ?? throw new IOException("OK.XXX did not renew its playlist.");
        if (FootballSelection(file.Url) is { Success: true } && FootballItem.IsMatch(file.Url.Fragment))
            playlist = await ResolveFootballItem(file.Url, token) ?? throw new IOException("OneFootball did not renew its playlist.");
        if (OPublishedSite(file.Url) is { } oPublished)
            playlist = (await ReadOPublishedAsset(file.Url, oPublished, token)).Media ??
                throw new IOException($"{oPublished} did not renew its playlist.");
        if (IsPornComVideo(file.Url) && PornComSaved.IsMatch(file.Url.Fragment))
            playlist = await RenewPornCom(file, account, token);
        if (IsPornboxScene(file.Url) && PornboxSaved.IsMatch(file.Url.Fragment) && !file.RequiresAccount)
            playlist = await RenewPornbox(file, account, token);
        if (IsPinterestItem(file.Url))
            playlist = (await ReadPinterestItem(file.Url, PinterestJar(SelectBoundProviderAccount(file, account, Pinterest)), token)).Media ??
                throw new IOException("Pinterest did not renew the video playlist.");
        if (IsPbsPlayerItem(file.Url))
            playlist = (await ReadPbsPlayer(file.Url, token)).Media ?? throw new IOException("PBS did not renew the video playlist.");
        if (IsPeeVideo(file.Url))
            playlist = (await ReadPeeVideo(file.Url, token)).Media ?? throw new IOException("PeeStream did not renew the video playlist.");
        if (IsPeekVideo(file.Url))
            playlist = await RenewPeekPlaylist(file, account, token);
        if (IsOrfPublication(file.Url) && OrfSelection.IsMatch(file.Url.Fragment))
            playlist = await ResolveOrfMedia(file.Url, token);
        if (IsOsakaVideo(file.Url))
            playlist = await RenewOsakaPlaylist(file, account, token);
        bool akiH = AkiHVideoId(file.Url).Length > 0;
        if (akiH && (await ReadAkiHVideo(file.Url, token)).Playlist is { } current)
            playlist = current;
        if (IsAlphaEpisode(file.Url) && (await ReadAlphaEpisode(file.Url, token)).Media is { } alpha &&
            FileNames.Extension(alpha.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            playlist = alpha;
        if (CumcamsId(file.Url).Length > 0)
            playlist = (await ReadCumcamsPlaylist(file.Url, token)).Playlist ??
                throw new InvalidDataException("The selected video is no longer available.");
        if (IsPostVideoAddress(file.Url, Flyfile) && FlyfilePath.IsMatch(file.Url.AbsolutePath))
            playlist = await ResolveFlyfilePlaylist(file.Url, await ReadFlyfileMetadata(file.Url, token), token) ??
                throw new IOException("Flyfile did not renew the video stream.");
        if (IsPostVideoAddress(file.Url, Gettr) && GettrPath.IsMatch(file.Url.AbsolutePath))
            playlist = (await GettrReplay(file.Url, token)).Playlist ??
                throw new IOException("GETTR did not renew the replay playlist.");
        if (IsPostVideoAddress(file.Url, Gronkh) && GronkhEpisode.IsMatch(file.Url.AbsolutePath))
            playlist = (await ReadGronkhVideo(file.Url, token)).Playlist ?? throw new IOException("Gronkh did not renew the stream playlist.");
        if (IsGxPlayer(file.Url))
            playlist = (await ReadGxVideo(file.Url, token)).Playlist ?? throw new IOException("GXPlayer did not renew the stream playlist.");
        if (IsMediaDelivery(file.Url))
            playlist = (await ReadMediaDelivery(file.Url, token)).Playlist ?? throw new IOException("The player did not renew the video playlist.");
        if (MassTvClipId(file.Url).Length > 0 && MassTvMarker.IsMatch(file.Url.Fragment))
            playlist = await RenewMassTvPlaylist(file, account, token);
        if (IsMediaset(file.Url))
            playlist = (await ReadMediasetMedia(file.Url, token)).Media ?? throw new IOException("Mediaset did not renew the playlist.");
        if (IsMissavVideo(file.Url))
            playlist = (await ReadMissav(file.Url, token)).Playlist ?? throw new IOException("The video site did not renew the playlist.");
        if (IsMixcloudTrack(file.Url))
            playlist = (await RenewMixcloudSources(file, account, token)).Hls ?? throw new IOException("Mixcloud did not renew the playlist.");
        if (IsNewgroundsMedia(file.Url))
            playlist = await RenewNewgroundsPlaylist(file, account, token);
        if (IsNaughtyAmerica(file.Url) && (await ReadNaughtyAmerica(file.Url, new System.Net.CookieContainer(), false, token)).Files is { Length: > 0 } trailers)
            playlist = trailers[0];
        if (MySpassId(file.Url) != null)
            playlist = (await ReadMySpass(file.Url, token)).Media ?? throw new IOException("MySpass did not renew its playlist.");
        if (IsMyDaddy(file.Url))
            playlist = (await ReadMyDaddy(file.Url, token)).Media ?? throw new IOException("The video site did not renew its playlist.");
        if (IsMovieFap(file.Url))
            playlist = (await ReadMovieFap(file.Url, token)).Media ?? throw new IOException("MovieFap did not renew its playlist.");
        if (IsMojeVideo(file.Url))
            playlist = (await ReadMojeVideo(file.Url, token)).Media ?? throw new IOException("MojeVideo did not renew its playlist.");
        if (IsMixdropVideo(file.Url))
            playlist = (await ReadMixdrop(file.Url, token)).Media ?? throw new IOException("Mixdrop did not renew the playlist.");
        if (IsMilfzr(file.Url))
            playlist = (await ReadMilfzr(file.Url, token)).Media ?? throw new IOException("The video site did not renew the playlist.");
        if (IsManHub(file.Url))
            playlist = (await ReadManHub(file.Url, token)).Delivery ?? throw new IOException("The site did not renew the video stream.");
        if (IsMagentaMusic(file.Url))
            playlist = await RefreshMagentaPlaylist(file.Url, token) ?? throw new IOException("MagentaMusik did not renew the selected stream.");
        if (IsMaisUol(file.Url))
            playlist = (await ReadMaisUol(file.Url, token)).Delivery ?? throw new IOException("UOL did not renew the stream playlist.");
        if (IsLoadvid(file.Url))
            playlist = (await ReadLoadvid(file.Url, token, file.Hls.Playlist)).Playlist ??
                throw new IOException("Loadvid did not renew its playlist.");
        if (IsKatholischVideo(file.Url))
            playlist = (await ReadKatholischVideo(file.Url, token)).Playlist ?? throw new IOException("The broadcaster did not renew the playlist.");
        if (IsPeriscopePage(file.Url))
            playlist = (await ReadPeriscope(file.Url, token)).Media ?? throw new IOException("Periscope did not renew the replay.");
        if (IsPuls4Page(file.Url))
            playlist = (await ReadPuls4(file.Url, token)).Media ?? throw new IOException("Puls 4 did not renew the playlist.");
        if (IsRaiEpisode(file.Url))
            playlist = (await ReadRaiMedia(file.Url, token)).Media ?? throw new IOException("Rai did not renew the published episode.");
        if (IsRokfin(file.Url))
            playlist = (await ReadRokfin(file.Url, token))?.Address ?? throw new IOException("Rokfin did not renew the published stream.");
        if (RBroadcastAsset.IsMatch(file.Url.Fragment) && RBroadcaster(file.Url) is { } rBroadcastProvider)
            playlist = (await RenewRBroadcast(file.Url, rBroadcastProvider, token)).Media;
        if (RecordingProvider(file.Url) is { } recordingProvider)
        {
            if (file.FileAccount?.Matches(account) == false ||
                file.RequiresAccount && (account is not { Enabled: true } || account.Provider != recordingProvider))
                throw new IOException("Select the saved recording account.");
            playlist = (await ReadRecording(file.Url, recordingProvider, file.RequiresAccount ? account : null, true, token)).Media ??
                throw new IOException("The recording provider did not renew its playlist.");
        }
        if (PublicKvsRoute(file.Url) is { } publicSite)
            playlist = (await ReadPublicKvsMedia(file.Url, publicSite, token, PublicKvsDownloadAccount(file, account))).Pick(playlist: true)?.Address ??
                throw new IOException("The video site did not renew its stream playlist.");
        if (IsJavyNowPage(file.Url))
            playlist = (await ReadJavyNowPlaylist(file.Url, token, file.Hls.Playlist)).Playlist ??
                throw new IOException("The provider did not renew the video playlist.");
        if (HMediaSite(file.Url) is { } hMediaSite)
            playlist = (await ReadHMedia(file.Url, hMediaSite, token)).Address ?? throw new IOException("The video site did not renew the stream playlist.");
        var referrer = akiH ? AkiHReferrer(file.Url) : renewedReferrer ?? file.Hls.Referrer ?? (atv ? file.Url : null);
        HlsManifest master;
        bool renewedHanime = false;
        try { master = await ReadHlsManifest(playlist, token, referrer, configure); }
        catch (Exception error) when (!token.IsCancellationRequested && file.FFilePage is { Provider: Hanime, BrowserDelivery: true } &&
            error is HttpRequestException or IOException)
        {
            playlist = await RenewHanimeMedia(file, account, token, refreshBrowserDelivery: true);
            master = await ReadHlsManifest(playlist, token, referrer, configure);
            renewedHanime = true;
        }
        bool arte = IsArteVideo(file.Url);
        var variants = ReadHlsVariants(master, arte || file.Hls.IncludeAlternateAudio, includeSubtitles: arte).ToArray();
        var variant = variants.SingleOrDefault(candidate => candidate.Id == file.Hls.Variant);
        if (variant == null && akiH)
        {
            var matches = variants.Where(candidate => MatchesAkiHRenewedRendition(file.Hls.Variant, candidate.Id)).Take(2).ToArray();
            if (matches.Length == 1) variant = matches[0];
        }
        if (variant == null) throw new InvalidDataException("The selected stream quality is unavailable.");
        var sequence = await ReadHlsSequence(master, variant, token) ??
            throw new InvalidDataException("The stream no longer offers a supported MP4 playlist.");
        if (renewedHanime) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(playlist.AbsoluteUri);
        return sequence;
    }

    private async Task<MediaSequence> ReadHlsSequence(HlsManifest master, HlsVariant variant, CancellationToken token)
    {
        var media = variant.Playlist == master.Address ? master : await ReadHlsManifest(variant.Playlist, token, master.Referrer, master.Configure);
        var video = ParseHlsSequence(media);
        if (video == null) return null;
        var sequence = video;
        if (variant.Audio != null)
        {
            if (video.TransportStream) return null;
            var audio = ParseHlsSequence(await ReadHlsManifest(variant.Audio, token, master.Referrer, master.Configure));
            if (audio == null || audio.TransportStream) return null;
            sequence = CombineMediaSequences(video, audio);
        }
        if (variant.Subtitle == null) return sequence;
        MediaSequence subtitle;
        try { subtitle = ParseHlsSequence(await ReadHlsManifest(variant.Subtitle, token, master.Referrer, master.Configure)); }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is IOException or InvalidDataException or HttpRequestException or TimeoutException)
        {
            return null;
        }
        return subtitle is not { Parts.Length: > 0 and <= 4096 } ? null : sequence with
        {
            SubtitleParts = subtitle.Parts,
            SubtitleHasHeaderPart = !subtitle.TransportStream,
            SubtitleLanguage = variant.SubtitleLanguage,
            SubtitleName = variant.SubtitleName,
            Identity = MediaIdentity(sequence.Identity + "\n" + subtitle.Identity + "\n" + variant.SubtitleLanguage + "\n" + variant.SubtitleName),
            Resumable = sequence.Resumable && subtitle.Resumable
        };
    }

    private async Task<bool> ProbeTransportStream(MediaPart part, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        byte[] key = null;
        try
        {
            if (part.Key != null) key = await ReadHlsKey(part.Key, deadline.Token);
            using var response = await OpenMediaPart(part, deadline.Token);
            response.EnsureSuccessStatusCode();
            using var input = await response.Content.ReadAsStreamAsync();
            using var abortRead = deadline.Token.Register(input.Dispose);
            using var cipher = part.Key?.CreateDecryptor(key, part.Sequence, PaddingMode.None);
            using var prefix = cipher == null ? null : new CryptoStream(input, cipher, CryptoStreamMode.Read, true);
            return await MpegTransportStream.IsSupported(prefix ?? input, deadline.Token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or
            OperationCanceledException or ObjectDisposedException or CryptographicException)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
        finally
        {
            if (key != null) Array.Clear(key, 0, key.Length);
        }
    }

    internal async Task<byte[]> ReadHlsKey(HlsKey key, CancellationToken token)
    {
        using var response = await OpenMediaPart(new MediaPart(key.Address, Referrer: key.Referrer, Configure: key.Configure), token);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync();
        using var abortRead = token.Register(input.Dispose);
        var buffer = new byte[17];
        int count = 0;
        try
        {
            while (count < buffer.Length)
            {
                int read = await input.ReadAsync(buffer, count, buffer.Length - count, token);
                if (read == 0) break;
                count += read;
            }
            token.ThrowIfCancellationRequested();
            if (count != 16) throw new InvalidDataException("An HLS AES-128 key must be exactly 16 bytes.");
            var result = new byte[16];
            Buffer.BlockCopy(buffer, 0, result, 0, result.Length);
            return result;
        }
        finally { Array.Clear(buffer, 0, buffer.Length); }
    }

    private static MediaSequence CombineMediaSequences(MediaSequence video, MediaSequence audio)
    {
        var parts = video.Parts.Skip(1).Concat(audio.Parts.Skip(1).Select(part => part with { Audio = true }))
            .OrderBy(part => part.Start).ThenBy(part => part.Audio);
        return new MediaSequence(parts.Prepend(video.Parts[0]).ToArray(),
            MediaIdentity(video.Identity + "\n" + audio.Identity), video.Resumable && audio.Resumable, audio.Parts[0]);
    }

    private async Task<HlsManifest> ReadHlsManifest(Uri address, CancellationToken token, Uri referrer = null,
        Action<HttpRequestMessage, Uri> configure = null)
    {
        if (!IsMediaAddress(address)) throw new InvalidDataException("The streaming playlist address is invalid.");
        using var response = await GetFollowing(address, token, (request, target) =>
        {
            if (AkiHVideoId(referrer).Length > 0 && (!IsAkiHAddress(target) || target.Scheme != "https"))
                throw new IOException("Aki-H redirected outside its streaming service.");
            if (AdultTimeProvider(referrer) is { } adultTime && IsAdultTimeMemberAddress(referrer, adultTime) &&
                !IsAdultTimeDelivery(target, adultTime))
                throw new InvalidDataException("The member playlist left its delivery service.");
            if (target.Host == address.Host && IsDebridPublicLink(referrer)) request.Headers.Referrer = referrer;
            configure?.Invoke(request, target);
        });
        response.EnsureSuccessStatusCode();
        var resolved = response.RequestMessage.RequestUri;
        string text = IsUpload18Host(referrer) ? await ReadUpload18Playlist(response.Content, resolved, token) :
            await ReadText(response.Content, token);
        string[] lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        if (!IsMediaAddress(resolved) || address.Scheme == Uri.UriSchemeHttps && resolved.Scheme != Uri.UriSchemeHttps ||
            lines.FirstOrDefault() != "#EXTM3U")
            throw new InvalidDataException("The server did not return an HLS playlist.");
        return new HlsManifest(resolved, text, lines, referrer, configure);
    }

    private static IEnumerable<HlsVariant> ReadHlsVariants(HlsManifest manifest, bool includeAlternateAudio = false,
        bool includeSubtitles = false)
    {
        if (manifest.Lines.Any(line => line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal))) yield break;
        if (!manifest.Lines.Any(line => line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)))
        {
            yield return new HlsVariant("", "", manifest.Address);
            yield break;
        }

        const string rendition = "#EXT-X-MEDIA:";
        var media = manifest.Lines.Where(line => line.StartsWith(rendition, StringComparison.Ordinal))
            .Select(line => line.Substring(rendition.Length)).ToArray();
        var audioGroups = media
            .Where(fields => HlsAttribute(fields, "TYPE") == "AUDIO")
            .ToLookup(fields => HlsAttribute(fields, "GROUP-ID"), StringComparer.Ordinal);
        var subtitleGroups = media.Where(fields => HlsAttribute(fields, "TYPE") == "SUBTITLES")
            .ToLookup(fields => HlsAttribute(fields, "GROUP-ID"), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index + 1 < manifest.Lines.Length; index++)
        {
            string line = manifest.Lines[index];
            const string tag = "#EXT-X-STREAM-INF:";
            if (!line.StartsWith(tag, StringComparison.Ordinal)) continue;
            string attributes = line.Substring(tag.Length);
            if (HlsAttribute(attributes, "VIDEO") != null || MediaResource(manifest.Address, manifest.Lines[index + 1]) is not { } address)
                continue;
            string[] audioSelections = { null };
            if (HlsAttribute(attributes, "AUDIO") is { } group)
            {
                audioSelections = audioGroups[group]
                    .OrderByDescending(fields => HlsAttribute(fields, "DEFAULT") == "YES")
                    .ThenByDescending(fields => HlsAttribute(fields, "AUTOSELECT") == "YES")
                    .Take(includeAlternateAudio ? int.MaxValue : 1).ToArray();
            }
            string resolution = HlsAttribute(attributes, "RESOLUTION");
            string bandwidth = HlsAttribute(attributes, "BANDWIDTH");
            long? average = long.TryParse(HlsAttribute(attributes, "AVERAGE-BANDWIDTH"), NumberStyles.None,
                CultureInfo.InvariantCulture, out long averageRate) && averageRate > 0 ? averageRate : null;
            int? frameRate = decimal.TryParse(HlsAttribute(attributes, "FRAME-RATE"), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out decimal rate) && rate is >= 1 and <= 1000 ? (int)rate : null;
            string videoId = $"{resolution}|{bandwidth}|{HlsAttribute(attributes, "CODECS")}|{address.AbsolutePath}";
            string label = resolution != null && Regex.IsMatch(resolution, @"\A\d+x\d+\z") ? "_" + resolution : "";
            if (long.TryParse(bandwidth, NumberStyles.None, CultureInfo.InvariantCulture, out long bits))
                label += "_" + (bits / 1000).ToString(CultureInfo.InvariantCulture) + "kbps";
            for (int audioIndex = 0; audioIndex < audioSelections.Length; audioIndex++)
            {
                string selection = audioSelections[audioIndex];
                Uri audio = null;
                if (selection != null && HlsAttribute(selection, "URI") is { } uri &&
                    (audio = MediaResource(manifest.Address, uri)) == null) continue;
                string id = audio == null ? videoId : videoId + "|" + audio.GetLeftPart(UriPartial.Path);
                if (!seen.Add(id)) continue;
                string audioLabel = audioIndex == 0 ? "" : "_" + FileNames.Safe(HlsAttribute(selection, "NAME") ?? "Audio") + "_" + (audioIndex + 1);
                yield return new HlsVariant(id, label + audioLabel, address, audio, bits)
                {
                    FrameRate = frameRate, AverageBandwidth = average, AudioGroup = HlsAttribute(attributes, "AUDIO"),
                    AudioLanguage = selection == null ? null : HlsAttribute(selection, "LANGUAGE"),
                    AudioName = selection == null ? null : HlsAttribute(selection, "NAME")
                };
                if (!includeSubtitles || HlsAttribute(attributes, "SUBTITLES") is not { } subtitles) continue;
                int subtitleIndex = 0;
                foreach (string track in subtitleGroups[subtitles])
                {
                    if (MediaResource(manifest.Address, HlsAttribute(track, "URI")) is not { } subtitle) continue;
                    string subtitleId = id + (audio == null ? "||" : "|") + subtitle.GetLeftPart(UriPartial.Path);
                    if (!seen.Add(subtitleId)) continue;
                    string subtitleName = HlsAttribute(track, "NAME") ?? "Subtitles";
                    string subtitleLabel = FileNames.Safe(subtitleName);
                    yield return new HlsVariant(subtitleId, label + audioLabel + "_" + subtitleLabel + "_sub" + ++subtitleIndex,
                        address, audio, bits)
                    {
                        Subtitle = subtitle, SubtitleName = subtitleName, SubtitleLanguage = HlsAttribute(track, "LANGUAGE"),
                        FrameRate = frameRate
                    };
                }
            }
        }
    }

    private static string HlsAttribute(string attributes, string name)
    {
        foreach (Match item in Regex.Matches(attributes, @"(?:\A|,)(?<name>[A-Z0-9-]+)=(?:""(?<quoted>[^""]*)""|(?<plain>[^,]*))",
            RegexOptions.CultureInvariant))
        {
            if (item.Groups["name"].Value == name)
                return item.Groups["quoted"].Success ? item.Groups["quoted"].Value : item.Groups["plain"].Value;
        }
        return null;
    }

    private static Uri MediaResource(Uri origin, string value) =>
        !string.IsNullOrWhiteSpace(value) && value[0] != '#' &&
        Uri.TryCreate(origin, value, out var address) && IsMediaAddress(address) &&
        (origin.Scheme != Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttps) ? address : null;

    private static MediaPart ReadHlsPart(Uri address, string range, MediaPart preceding)
    {
        if (address == null) return null;
        if (range == null) return new MediaPart(address);
        string[] fields = range.Split('@');
        if (fields.Length > 2 || !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out long length) ||
            length <= 0)
            return null;
        long offset;
        if (fields.Length == 2)
        {
            if (!long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out offset)) return null;
        }
        else if (preceding?.Address == address && preceding.Offset is long start && preceding.Length is long previousLength)
            offset = start + previousLength;
        else return null;
        return offset <= long.MaxValue - length ? new MediaPart(address, offset, length) : null;
    }

    private static MediaSequence ParseHlsSequence(HlsManifest manifest)
    {
        if (!manifest.Lines.Contains("#EXT-X-ENDLIST")) return null;
        var parts = new List<MediaPart>();
        MediaPart initialization = null;
        MediaPart preceding = null;
        string range = null;
        decimal time = 0;
        decimal? duration = null;
        ulong mediaSequence = 0;
        bool hasMediaSequence = false;
        bool transport = false;
        HlsKey key = null;
        bool ended = false;
        foreach (string line in manifest.Lines.Skip(1))
        {
            if (line is "#EXT-X-DISCONTINUITY" or "#EXT-X-GAP" or "#EXT-X-I-FRAMES-ONLY" ||
                line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
                return null;

            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                string attributes = line.Substring(11);
                string method = HlsAttribute(attributes, "METHOD");
                if (method == "NONE")
                    key = null;
                else
                {
                    if (method != "AES-128" || HlsAttribute(attributes, "KEYFORMAT") is { } format && format != "identity" ||
                        HlsAttribute(attributes, "KEYFORMATVERSIONS") is { } versions && versions != "1" ||
                        MediaResource(manifest.Address, HlsAttribute(attributes, "URI")) is not { } address)
                        return null;
                    string iv = HlsAttribute(attributes, "IV");
                    if (iv != null && (iv.Length < 3 || iv.Length > 34 ||
                        !iv.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || !iv.Skip(2).All(Uri.IsHexDigit)))
                        return null;
                    key = new HlsKey(address, iv?.Substring(2).PadLeft(32, '0'), manifest.Referrer, manifest.Configure);
                }
            }
            else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                if (hasMediaSequence || parts.Count != 0 || !ulong.TryParse(line.Substring(22), NumberStyles.None,
                    CultureInfo.InvariantCulture, out mediaSequence))
                    return null;
                hasMediaSequence = true;
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                if (transport) return null;
                string attributes = line.Substring(11);
                var map = ReadHlsPart(MediaResource(manifest.Address, HlsAttribute(attributes, "URI")),
                    HlsAttribute(attributes, "BYTERANGE"), null);
                if (map == null || key != null && key.InitializationVector == null) return null;
                map = map with { Key = key, Referrer = manifest.Referrer, Configure = manifest.Configure };
                if (initialization != null && initialization != map) return null;
                initialization = map;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                int comma = line.IndexOf(',');
                if (duration.HasValue || ended || comma < 0 || !decimal.TryParse(line.Substring(8, comma - 8),
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds) || seconds < 0 ||
                    seconds > decimal.MaxValue - time)
                    return null;
                duration = seconds;
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                if (!duration.HasValue || range != null) return null;
                range = line.Substring(17);
            }
            else if (line == "#EXT-X-ENDLIST")
                ended = true;
            else if (line[0] != '#')
            {
                if (!duration.HasValue || ended) return null;
                var part = ReadHlsPart(MediaResource(manifest.Address, line), range, preceding);
                if (part == null) return null;
                if (initialization == null) transport = true;
                if (mediaSequence > ulong.MaxValue - (ulong)parts.Count) return null;
                parts.Add(part with
                {
                    Start = time, Key = key, Sequence = mediaSequence + (ulong)parts.Count,
                    Referrer = manifest.Referrer, Configure = manifest.Configure
                });
                preceding = part;
                time += duration.Value;
                duration = null;
                range = null;
            }
        }

        if (parts.Count == 0 || duration.HasValue) return null;
        if (initialization != null) parts.Insert(0, initialization);
        return new MediaSequence(parts.ToArray(), MediaIdentity(manifest.Address.AbsoluteUri + "\n" + manifest.Text),
            manifest.Lines.Contains("#EXT-X-PLAYLIST-TYPE:VOD"), TransportStream: transport);
    }

    private static string MediaIdentity(string input)
    {
        using var hash = SHA256.Create();
        return Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(input)));
    }

    internal async Task<HttpResponseMessage> OpenMediaPart(MediaPart part, CancellationToken token)
    {
        var response = await GetFollowing(part.Address, token, (request, target) =>
        {
            if (AkiHVideoId(part.Referrer).Length > 0 && (!IsAkiHAddress(target) || target.Scheme != "https"))
                throw new IOException("Aki-H redirected outside its streaming service.");
            if (AdultTimeProvider(part.Referrer) is { } adultTime && IsAdultTimeMemberAddress(part.Referrer, adultTime) &&
                !IsAdultTimeDelivery(target, adultTime))
                throw new InvalidDataException("The member stream left its delivery service.");
            if (IsPostVideoAddress(part.Referrer, Bilibili) && !IsBilibiliDelivery(target))
                throw new IOException("The video redirected outside Bilibili's delivery service.");
            if (target.Host == part.Address.Host && IsDebridPublicLink(part.Referrer))
            {
                request.Headers.Referrer = part.Referrer;
                if (part.IncludeOrigin) request.Headers.TryAddWithoutValidation("Origin", part.Referrer.GetLeftPart(UriPartial.Authority));
            }
            if (part.Offset is long offset)
                request.Headers.Range = new RangeHeaderValue(offset, offset + part.Length.Value - 1);
            if (part.Validator != null) request.Headers.IfMatch.ParseAdd(part.Validator);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            part.Configure?.Invoke(request, target);
        });
        var address = response.RequestMessage.RequestUri;
        var range = response.Content.Headers.ContentRange;
        if (response.IsSuccessStatusCode &&
            (!IsMediaAddress(address) || part.Address.Scheme == Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttps ||
             response.Content.Headers.ContentEncoding.Any(value => value != "identity") ||
             part.Validator != null && response.Headers.ETag != null && response.Headers.ETag.ToString() != part.Validator ||
             part.Length.HasValue && (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
             range.From != part.Offset || range.To != part.Offset + part.Length - 1) ||
             part.Length == null && response.StatusCode != HttpStatusCode.OK ||
             part.ExactLength is long expected && response.Content.Headers.ContentLength is long actual && expected != actual))
        {
            response.Dispose();
            throw new InvalidDataException("The server returned an invalid streaming segment.");
        }
        return response;
    }
}
