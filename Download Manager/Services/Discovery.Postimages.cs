using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex PostimagesPath = new(
        @"^/(?:(?<gallery>gallery)/)?(?<id>[A-Za-z0-9]+)/?$", RegexOptions.CultureInvariant);

    private static Match PostimagesPage(Uri url)
    {
        return IsPostimagesHost(url) ? PostimagesPath.Match(url.AbsolutePath) : null;
    }

    private static bool IsPostimagesHost(Uri url) => IsPostVideoAddress(url, "postimages.org") ||
        IsPostVideoAddress(url, "postimg.cc") || IsPostVideoAddress(url, "postlmg.cc");

    private async Task DiscoverPostimages(Package package, Match page, CancellationToken token)
    {
        string id = page.Groups["id"].Value;
        if (!page.Groups["gallery"].Success)
        {
            var image = await ReadPostimagesImage(package.Source, null, token);
            package.Name = image.Name;
            package.Files.Add(new DownloadFile
            {
                Name = image.Name, Url = package.Source, PostimagesPage = package.Source,
                Size = image.Size, Category = FileCategory.Images
            });
            return;
        }

        var (address, html) = await GetPostimagesPage(package.Source, token);
        package.Name = id;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match thumbnail in Regex.Matches(html, @"<div\b(?<attributes>[^>]+)>", RegexOptions.IgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            string attributes = thumbnail.Groups["attributes"].Value;
            string imageId = ReadHtmlAttribute(attributes, "data-image");
            if (!Regex.IsMatch(imageId, @"\A[A-Za-z0-9]+\z") || !seen.Add(imageId)) continue;

            string title = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "data-name")).Trim();
            string extension = ReadHtmlAttribute(attributes, "data-ext");
            Uri image = new(address, "/" + imageId);
            package.Files.Add(new DownloadFile
            {
                Name = title.Length > 0 && Regex.IsMatch(extension, @"\A[A-Za-z]+\z")
                    ? title + "." + extension
                    : imageId + ".jpg",
                Url = image, PostimagesPage = image, Category = FileCategory.Images
            });
        }
    }

    internal async Task<DownloadFile> ResolvePostimagesDownload(DownloadFile file, CancellationToken token)
    {
        var image = await ReadPostimagesImage(file.PostimagesPage, file.Name, token);
        if (image.Target == null)
            throw new InvalidDataException("Postimages did not provide a download link.");

        return new DownloadFile
        {
            Name = image.Name, Url = image.Target, PostimagesPage = file.PostimagesPage, Category = FileCategory.Images
        };
    }

    private async Task<DownloadFile> ResolveQueuedPostimages(DownloadFile saved, Uri source, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Hls != null || saved.Dash != null) return null;
        bool IsImagePage(Uri page) => PostimagesPage(page) is { Success: true } match && !match.Groups["gallery"].Success;
        var page = IsImagePage(saved.PostimagesPage) ? saved.PostimagesPage : IsImagePage(saved.Url) ? saved.Url :
            IsImagePage(source) ? source : null;
        if (page == null) return null;
        var image = await ReadPostimagesImage(page, saved.Name, token);
        if (image.Target == null) return null;
        var current = new DownloadFile { Url = page, PostimagesPage = page, Name = image.Name, Category = FileCategory.Images };
        return await ProbeQueuedFile(saved, current,
            (file, range, cancellation) => OpenKFileDelivery(file, image.Target, range, cancellation, page), token,
            !IsImagePage(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }

    private async Task<(string Name, long? Size, Uri Target)> ReadPostimagesImage(Uri page, string fallback, CancellationToken token)
    {
        var (address, html) = await GetPostimagesPage(page, token);
        string name = Regex.Match(html, @"class=""imagename"">([^<""]+)</").Groups[1].Value;
        string button = Regex.Matches(html, @"<a\b(?<attributes>[^>]+)>", RegexOptions.IgnoreCase)
            .Cast<Match>().Select(match => match.Groups["attributes"].Value)
            .FirstOrDefault(attributes => ReadHtmlAttribute(attributes, "id") == "download") ?? "";
        string label = WebUtility.HtmlDecode(ReadHtmlAttribute(button, "title"));
        var details = Regex.Match(label, @"\A\d+ x \d+ - ([A-Za-z]+) ([\d.]+) ([A-Za-z]+)\z");
        string link = ReadHtmlAttribute(button, "href");
        if (link.Length == 0) link = Regex.Match(html, @"(https?://[^<>""\s]+\?dl=1)""").Groups[1].Value;
        Uri target = null;
        if (link.Length > 0 && Uri.TryCreate(address, WebUtility.HtmlDecode(link), out Uri candidate) && IsWeb(candidate) &&
            IsPublishedFileDelivery(JPublicAddress(candidate))) target = JPublicAddress(candidate);
        if (name.Length == 0 && !details.Success && target == null)
            throw new FileNotFoundException("Postimages image not found.");

        string targetName = target == null ? "" : Uri.UnescapeDataString(target.Segments.Last().Trim('/'));
        string filename = name.Length > 0 ? WebUtility.HtmlDecode(name).Trim()
            : fallback ?? (targetName.Length > 0 ? targetName : page.AbsolutePath.Trim('/') + ".jpg");
        if (name.Length > 0 && details.Success)
        {
            string extension = "." + details.Groups[1].Value.ToLowerInvariant();
            string current = FileNames.Extension(filename).ToLowerInvariant();
            bool jpegAlias = current is (".jpg" or ".jpeg") && extension is (".jpg" or ".jpeg");
            if (current != extension && !jpegAlias)
            {
                if (FileNames.Category(filename) == FileCategory.Images)
                    filename = filename.Substring(0, filename.Length - current.Length);
                filename += extension;
            }
        }

        long? size = details.Success ? ReadPublishedSize(details.Groups[2].Value + " " + details.Groups[3].Value) : null;
        return (filename, size, target);
    }

    private async Task<(Uri Address, string Html)> GetPostimagesPage(Uri page, CancellationToken token)
    {
        using var response = await GetFollowing(JPublicAddress(page), token, (_, target) =>
        {
            if (target.Scheme != "https" || !IsPostimagesHost(target))
                throw new InvalidDataException("Postimages redirected outside its image site.");
        });
        if ((int)response.StatusCode is 404 or 405)
            throw new FileNotFoundException("Postimages image or gallery not found.");
        response.EnsureSuccessStatusCode();
        return (response.RequestMessage.RequestUri, await ReadText(response.Content, token));
    }
}

internal sealed class PostimagesUnavailableException(RetryConditionHeaderValue retryAfter)
    : IOException("Postimages returned HTTP 503 (Service Temporarily Unavailable) for the original image.")
{
    public TimeSpan RetryDelay { get; } = retryAfter?.Delta ??
        (retryAfter?.Date is DateTimeOffset retryDate
            ? retryDate - DateTimeOffset.UtcNow
            : TimeSpan.FromSeconds(2));
}
