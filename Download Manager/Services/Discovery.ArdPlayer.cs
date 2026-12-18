using System.Collections;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<Package> DiscoverMdrVideo(Uri url, string destination, CancellationToken token)
    {
        using var response = await GetFollowing(url, token);
        response.EnsureSuccessStatusCode();
        string html = await ReadText(response.Content, token);
        string title = WebUtility.HtmlDecode(Regex.Match(html, @"<title\b[^>]*>(.*?)</title>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline).Groups[1].Value).Trim();
        const string siteSuffix = " | mdr.de";
        if (title.EndsWith(siteSuffix, StringComparison.OrdinalIgnoreCase))
            title = title.Substring(0, title.Length - siteSuffix.Length).TrimEnd();
        if (string.IsNullOrWhiteSpace(title)) title = url.Host;

        foreach (var config in ReadArdPlayerConfigs(html, @"\bdata-config=""([^""]*mdr-progressive\.ard-mcdn\.de[^""]*)"""))
        {
            var package = new Package { Source = url, Name = title, Destination = destination };
            var seen = new HashSet<Uri>();
            var streams = Map(config, "mc");
            if (streams == null || !streams.TryGetValue("streams", out var entries) ||
                entries is not IEnumerable candidates) continue;
            foreach (var stream in candidates.OfType<Dictionary<string, object>>())
            {
                if (!stream.TryGetValue("media", out var media) || media is not IEnumerable variants) continue;
                foreach (var file in variants.OfType<Dictionary<string, object>>())
                {
                    if (Get(file, "mimeType") != "video/mp4" ||
                        !Uri.TryCreate(Get(file, "url"), UriKind.Absolute, out var source) ||
                        source.Scheme != Uri.UriSchemeHttps || source.Host != "mdr-progressive.ard-mcdn.de" ||
                        !source.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || !seen.Add(source))
                        continue;

                    string variant = Regex.Match(source.AbsolutePath, @"\.avc([0-9]+)\.mp4$").Groups[1].Value;
                    string name = variant.Length == 0
                        ? Uri.UnescapeDataString(source.Segments.Last())
                        : $"{title} [{variant}p].mp4";
                    package.Files.Add(new DownloadFile { Name = name, Url = source, Category = FileCategory.Video });
                }
            }
            if (package.Files.Count > 0) return package;
        }
        return null;
    }

    private async Task<Package> DiscoverTagesschau(Uri url, string destination, CancellationToken token)
    {
        using var response = await GetFollowing(url, token);
        response.EnsureSuccessStatusCode();
        string html = await ReadText(response.Content, token);
        foreach (var config in ReadArdPlayerConfigs(html, @"\bdata-v=""([^""]*download@web[^""]*)"""))
        {
            var player = Map(config, "mc");
            var download = Map(Map(player, "pluginData"), "download@web");
            if (download == null) continue;
            if (!download.TryGetValue("isEnabled", out var enabled) || enabled is not true)
                throw new InvalidDataException("Tagesschau disabled downloads for this video.");
            if (!download.TryGetValue("sources", out var sources) || sources is not IEnumerable entries) continue;

            string title = Get(Map(player, "meta"), "title") ?? "Tagesschau";
            var package = new Package { Source = url, Name = title, Destination = destination };
            foreach (var file in entries.OfType<Dictionary<string, object>>())
            {
                if (!Uri.TryCreate(Get(file, "url"), UriKind.Absolute, out var media) ||
                    media.Scheme != Uri.UriSchemeHttps ||
                    media.Host is not ("tagesschau-progressive.ard-mcdn.de" or "tagesschau-podcast.ard-mcdn.de"))
                    continue;
                string extension = FileNames.Extension(media.AbsolutePath);
                if (extension is not (".mp4" or ".mp3")) continue;

                string variant = Get(file, "title");
                string name = string.IsNullOrWhiteSpace(variant) ? title + extension : $"{title} [{variant}]{extension}";
                package.Files.Add(new DownloadFile { Name = name, Url = media, Category = FileNames.Category(name) });
            }
            if (package.Files.Count > 0) return package;
        }
        return null;
    }

    private static IEnumerable<Dictionary<string, object>> ReadArdPlayerConfigs(string html, string pattern)
    {
        foreach (Match player in Regex.Matches(html, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            Dictionary<string, object> config;
            try { config = Parse(WebUtility.HtmlDecode(player.Groups[1].Value)); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { continue; }
            if (config != null) yield return config;
        }
    }
}
