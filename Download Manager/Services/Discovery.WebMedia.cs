using System.Collections;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static void AddPublishedMedia(Package package, string html, Uri page, HashSet<Uri> links)
    {
        foreach (Match script in Regex.Matches(html,
            @"<script\b[^>]*\btype\s*=\s*(?:""application/ld\+json""|'application/ld\+json')[^>]*>(.*?)</script\s*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant))
        {
            Dictionary<string, object> json;
            try
            {
                json = Parse("{\"nodes\":" + script.Groups[1].Value + "}");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { continue; }
            if (json == null || !json.TryGetValue("nodes", out var nodes)) continue;

            foreach (var entry in MediaMetadataNodes(nodes))
            {
                string type = Get(entry, "@type");
                if (type is not ("VideoObject" or "AudioObject") ||
                    !Uri.TryCreate(page, Get(entry, "contentUrl"), out Uri file) || !IsWeb(file) ||
                    !string.IsNullOrEmpty(file.UserInfo))
                    continue;

                string original = Uri.UnescapeDataString(file.Segments.Last());
                var category = FileNames.Category(original);
                if (category != (type == "VideoObject" ? FileCategory.Video : FileCategory.Audio)) continue;

                file = new UriBuilder(file) { Fragment = "" }.Uri;
                if (!links.Add(file)) continue;
                string title = WebUtility.HtmlDecode(Get(entry, "name"))?.Trim();
                string name = string.IsNullOrEmpty(title) ? original : title + FileNames.Extension(original);
                package.Files.Add(new DownloadFile { Name = name, Url = file, Category = category });
            }
        }
    }

    private static IEnumerable<Dictionary<string, object>> MediaMetadataNodes(object value)
    {
        if (value is Dictionary<string, object> node)
        {
            yield return node;
            if (node.TryGetValue("@graph", out var graph))
                foreach (var entry in MediaMetadataNodes(graph))
                    yield return entry;
        }
        else if (value is IEnumerable entries && value is not string)
        {
            foreach (var item in entries)
                foreach (var entry in MediaMetadataNodes(item))
                    yield return entry;
        }
    }
}
