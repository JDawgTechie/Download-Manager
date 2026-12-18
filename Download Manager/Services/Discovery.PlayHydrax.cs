using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const int HydraxChunkSize = 2 * 1024 * 1024;
    private static readonly Uri HydraxPlayer = new("https://playhydrax.com/");
    private static readonly string[] HydraxDomains = { "playhydrax.com", "abyss.to", "abysscdn.com" };
    private static readonly Regex HydraxSlug = new(@"\A[a-z0-9_-]{1,120}\z", RegexOptions.IgnoreCase);
    private static readonly Regex HydraxPlayerData = new("""\b(?:const|let|var)\s+datas\s*=\s*["'](?<value>[a-z0-9+/=_-]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private sealed record HydraxVideo(string Id, long Representation, long Size, Uri Delivery, string Title);

    private static string HydraxId(Uri address)
    {
        if (!HydraxDomains.Any(domain => IsPostVideoAddress(address, domain)) || address.AbsolutePath != "/") return null;
        string value = HttpUtility.ParseQueryString(address.Query)["v"];
        return HydraxSlug.IsMatch(value ?? "") ? value : null;
    }

    private static byte[] HydraxTransform(byte[] bytes, byte[] seed)
    {
        using var digest = MD5.Create();
        byte[] key = Encoding.ASCII.GetBytes(Hex(digest.ComputeHash(seed)));
        var counter = new byte[16];
        Array.Copy(key, counter, counter.Length);
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        using var stream = aes.CreateEncryptor();
        var result = new byte[bytes.Length];
        var mask = new byte[counter.Length];
        for (int offset = 0; offset < bytes.Length; offset += counter.Length)
        {
            stream.TransformBlock(counter, 0, counter.Length, mask, 0);
            for (int index = 0; index < Math.Min(counter.Length, bytes.Length - offset); index++)
                result[offset + index] = (byte)(bytes[offset + index] ^ mask[index]);
            for (int index = counter.Length - 1; index >= 0; index--)
                if (++counter[index] != 0) break;
        }
        return result;
    }

    private async Task<HydraxVideo> ReadHydrax(Uri source, long? preferred, CancellationToken token)
    {
        string slug = HydraxId(source);
        string domain = HydraxDomains.First(name => IsPostVideoAddress(source, name));
        var (_, html) = await ReadPublicVideoPost(JPublicAddress(source), domain, token);
        if (html == null || FilePageValue(HydraxPlayerData, html) is not { Length: > 0 } encoded) return null;
        var latin = Encoding.GetEncoding(28591);
        var config = ReadProviderJsonObject(latin.GetString(DecodeBundleBase64(encoded)));
        string id = Get(config, "md5_id");
        string user = Get(config, "user_id");
        string observedSlug = Get(config, "slug");
        string media = Get(config, "media");
        if (!PixivId.IsMatch(id ?? "") || !PixivId.IsMatch(user ?? "") || observedSlug != slug || string.IsNullOrEmpty(media)) return null;
        var clear = HydraxTransform(latin.GetBytes(media), Encoding.UTF8.GetBytes(user + ":" + observedSlug + ":" + id));
        var video = Map(ReadProviderJsonObject(Encoding.UTF8.GetString(clear)), "mp4");
        if (video == null || !video.TryGetValue("domains", out var names) || names is not System.Collections.IList rows) return null;
        var hosts = rows.OfType<string>().Select(host => Uri.TryCreate("https://" + host, UriKind.Absolute, out var uri) ? uri : null)
            .Where(uri => IsPublishedFileDelivery(uri) && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0).ToArray();
        if (hosts.Length == 0) return null;
        var best = AlfafileRows(video, "sources")
            .Where(item => string.Equals(Get(item, "status"), "true", StringComparison.OrdinalIgnoreCase) &&
                (preferred == null || preferred == Number(item, "res_id")))
            .OrderByDescending(item => Number(item, "size")).FirstOrDefault();
        if (Number(best, "size") is not long size || size <= 0 || Number(best, "res_id") is not long representation) return null;
        string subdomain = Get(best, "sub");
        var delivery = !string.IsNullOrWhiteSpace(subdomain) ?
            hosts.FirstOrDefault(host => host.Host.Split('.').Any(label => label.Equals(subdomain, StringComparison.OrdinalIgnoreCase))) : null;
        string title = WebUtilityTitle(html, slug);
        return new HydraxVideo(id, representation, size, delivery ?? hosts[(int)(size % hosts.Length)], title);
    }

    private static string WebUtilityTitle(string html, string fallback)
    {
        string title = System.Net.WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
        return FileNames.Safe(title.Length > 0 ? title : fallback);
    }

    private async Task<Package> DiscoverHydrax(Uri source, string destination, CancellationToken token, long? representation = null)
    {
        if (HydraxId(source) == null) return null;
        var video = await ReadHydrax(source, representation, token);
        if (video == null || representation.HasValue && video.Representation != representation.Value) return null;
        var package = new Package { Source = source, Name = video.Title, Destination = destination };
        AddEGalleryFile(package, source, video.Title + ".mp4", video.Size);
        package.Files[0].Hls = new HlsFile(source, video.Representation.ToString(CultureInfo.InvariantCulture));
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedHydrax(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize || saved.Dash != null) return null;
        var page = HydraxId(saved.Url) != null ? saved.Url : HydraxId(source) != null ? source : null;
        if (page == null) return null;
        long? representation = null;
        if (saved.Hls != null)
        {
            if (!long.TryParse(saved.Hls.Variant, NumberStyles.None, CultureInfo.InvariantCulture, out long quality)) return null;
            representation = quality;
        }
        var package = await DiscoverHydrax(page, destination, token, representation);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private async Task<MediaSequence> ResolveHydrax(DownloadFile file, CancellationToken token)
    {
        if (!long.TryParse(file.Hls.Variant, NumberStyles.None, CultureInfo.InvariantCulture, out long quality))
            throw new IOException("The saved Hydrax representation is invalid.");
        var video = await ReadHydrax(file.Url, quality, token);
        if (video == null) throw new IOException("Hydrax did not renew the selected video.");
        if (file.Size is long size && size != video.Size) throw new IOException("The Hydrax video changed since it was added.");
        long count = (video.Size - 1) / HydraxChunkSize + 1;
        if (count > 100000) throw new IOException("Hydrax reported an unsupported video size.");
        string sizeText = video.Size.ToString(CultureInfo.InvariantCulture);
        var seed = sizeText.Select(digit => (byte)(digit - '0')).ToArray();
        var parts = new MediaPart[(int)count];
        for (int index = 0; index < parts.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            string path = FormattableString.Invariant($"/mp4/{video.Id}/{video.Representation}/{video.Size}/{HydraxChunkSize}/{index}");
            byte[] encrypted = HydraxTransform(Encoding.UTF8.GetBytes(path), seed);
            string encoded = Convert.ToBase64String(encrypted).TrimEnd('=');
            string chunk = Convert.ToBase64String(Encoding.ASCII.GetBytes(encoded)).TrimEnd('=');
            var uri = new Uri(video.Delivery, "sora/" + sizeText + "/" + Uri.EscapeDataString(chunk));
            parts[index] = new MediaPart(uri, Referrer: HydraxPlayer,
                ExactLength: Math.Min(HydraxChunkSize, video.Size - (long)index * HydraxChunkSize), IncludeOrigin: true);
        }
        var identity = MediaIdentity(FormattableString.Invariant($"hydrax/{HydraxId(file.Url)}/{video.Id}/{video.Representation}/{video.Size}"));
        return new MediaSequence(parts, identity, true, ByteChunks: true);
    }
}
