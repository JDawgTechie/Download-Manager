using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly byte[] RtvePngPrefix = { 137, 80, 78, 71, 13, 10, 26, 10 };

    private async Task<IReadOnlyList<(int Height, Uri Media)>> ReadRtvePublishedThumbnails(Uri page, string kind,
        string id, CancellationToken token)
    {
        var results = new List<(int Height, Uri Media)>();
        var seen = new HashSet<Uri>();
        foreach (string feed in new[] { "rtveplayw", "default" })
        {
            token.ThrowIfCancellationRequested();
            var address = new Uri($"https://www.rtve.es/ztnr/movil/thumbnail/{feed}/{kind}/{id}.png?q=v2");
            using var response = await GetFollowing(address, token, (request, target) =>
            {
                if (!IsPublishedFileDelivery(target) || !IsPostVideoAddress(target, "rtve.es"))
                    throw new InvalidDataException("The RTVE thumbnail redirected outside the broadcaster.");
                request.Headers.Referrer = page;
            });
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                throw new IOException("RTVE denied access to the published program.");
            const int limit = 2 * 1024 * 1024;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > limit) continue;
            using var stream = await response.Content.ReadAsStreamAsync();
            using var buffer = new MemoryStream();
            byte[] block = new byte[16384];
            int length;
            while ((length = await stream.ReadAsync(block, 0, block.Length, token)) != 0)
            {
                if (buffer.Length + length > limit) break;
                buffer.Write(block, 0, length);
            }
            if (length != 0) continue;
            byte[] png = buffer.ToArray();
            if (!png.Take(RtvePngPrefix.Length).SequenceEqual(RtvePngPrefix))
            {
                try { png = Convert.FromBase64String(Encoding.ASCII.GetString(png)); }
                catch (FormatException) { continue; }
            }
            foreach (var (quality, link) in ReadRtveThumbnailLinks(png))
            {
                var media = ReadMediaLink(page, link);
                if (!IsPublishedFileDelivery(media) || FileNames.Extension(media.AbsolutePath).ToLowerInvariant() is
                    not (".mp4" or ".mp3" or ".m4a" or ".m3u8") || !seen.Add(media)) continue;
                int height = kind == "audios" ? 0 : quality.ToUpperInvariant() switch
                {
                    "HD_FULL" => 1080,
                    "HD_READY" => 720,
                    _ => 0
                };
                results.Add((height, media));
            }
            if (results.Count > 0) break;
        }
        return results;
    }

    private static IEnumerable<(string Quality, string Link)> ReadRtveThumbnailLinks(byte[] image)
    {
        if (!image.Take(RtvePngPrefix.Length).SequenceEqual(RtvePngPrefix)) yield break;
        for (int cursor = RtvePngPrefix.Length; image.Length - cursor >= 12;)
        {
            long chunkSize = ((long)image[cursor] << 24) | ((long)image[cursor + 1] << 16) |
                ((long)image[cursor + 2] << 8) | image[cursor + 3];
            if (chunkSize > image.Length - cursor - 12) yield break;
            string type = Encoding.ASCII.GetString(image, cursor + 4, 4);
            if (type == "IEND") yield break;
            if (type == "tEXt" && chunkSize is > 0 and <= 16384)
            {
                string text = Encoding.ASCII.GetString(image, cursor + 8, (int)chunkSize);
                int split = text.IndexOf('#');
                if (split < 0) split = text.IndexOf('\0');
                if (split > 0)
                {
                    string alphabet = text.Substring(0, split).Replace("\0", "");
                    string packed = text.Substring(split + 1).Replace("\0", "");
                    int qualityEnd = packed.LastIndexOf("%%", StringComparison.Ordinal);
                    string quality = qualityEnd < 0 ? "" : packed.Substring(0, qualityEnd);
                    string digits = qualityEnd < 0 ? packed : packed.Substring(qualityEnd + 2);
                    var link = DecodeRtveThumbnailUrl(alphabet, digits);
                    if (link != null) yield return (quality, link);
                }
            }
            cursor += 12 + (int)chunkSize;
        }
    }

    private static string DecodeRtveThumbnailUrl(string alphabet, string digits)
    {
        var letters = new List<char>(100);
        for (int offset = 0; offset < alphabet.Length && letters.Count < 100;)
        {
            letters.Add(alphabet[offset]);
            offset += 1 + letters.Count % 4;
        }
        if (letters.Count == 0 || digits.Length == 0) return null;
        var link = new StringBuilder();
        int filler = 3;
        for (int start = 0; start < digits.Length;)
        {
            int end = start + filler + 1;
            if (end >= digits.Length || digits[start] is < '0' or > '9' || digits[end] is < '0' or > '9') return null;
            int index = (digits[start] - '0') * 10 + digits[end] - '0';
            if (index >= letters.Count || char.IsControl(letters[index])) return null;
            link.Append(letters[index]);
            filler = (link.Length + 3) % 4;
            start = end + 1;
        }
        string result = link.ToString();
        return result.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? result : null;
    }
}
