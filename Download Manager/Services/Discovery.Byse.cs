using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri ByseOrigin = new("https://bysejikuar.com/");
    private static readonly string[] ByseHosts =
    {
        "bysejikuar.com", "bysedikamoum.com", "byse.sx", "byseraguci.com", "bysezejataos.com", "filemoon.sx", "filemoon.to",
        "filemoon.eu", "filemooon.link", "morgan0928-6v7c14vs.fun", "bf0skv.org", "ghajini-emtftw1o.lol", "f51rm.com",
        "bysekoze.com", "bysesayeveum.com", "bysesukior.com", "bysefujedu.com"
    };
    private static readonly Regex BysePath = new(
        @"\A/(?:d|e|dl|[a-zA-Z]{4}|download)/(?<id>[a-zA-Z0-9]{12})(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ByseToken = new(@"\A[a-zA-Z0-9_.=-]{1,4096}\z", RegexOptions.CultureInvariant);

    private static string ByseId(Uri source) => ByseHosts.Any(host => IsPostVideoAddress(source, host)) ?
        BysePath.Match(source.AbsolutePath).Groups["id"].Value : "";

    private async Task<Dictionary<string, object>> ReadByse(string id, string endpoint, CancellationToken token, object values = null)
    {
        var address = new Uri(ByseOrigin, $"api/videos/{id}/{endpoint}");
        using var request = new HttpRequestMessage(values == null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Referrer = new Uri(ByseOrigin, "download/" + id);
        request.Headers.Accept.ParseAdd("application/json");
        if (values != null)
        {
            request.Headers.TryAddWithoutValidation("Origin", ByseOrigin.GetLeftPart(UriPartial.Authority));
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(values), Encoding.UTF8, "application/json");
        }
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        return Parse(await ReadText(response.Content, token));
    }

    private static Dictionary<string, object> ByseDownloadChoice(Dictionary<string, object> data, long? expectedSize = null,
        string quality = null)
    {
        var available = ArdObjects(data, "options").Where(option => !string.IsNullOrWhiteSpace(Get(option, "quality")));
        if (quality != null)
        {
            var selected = available.Where(option => Get(option, "quality") == quality &&
                (!expectedSize.HasValue || Number(option, "size_bytes") == expectedSize))
                .GroupBy(option => Number(option, "size_bytes")).Take(2).ToArray();
            return selected.Length == 1 ? selected[0].First() : null;
        }
        if (!expectedSize.HasValue)
            return available.OrderByDescending(option => Number(option, "size_bytes") ?? 0).FirstOrDefault();
        var matches = available.Where(option => Number(option, "size_bytes") == expectedSize)
            .GroupBy(option => Get(option, "quality"), StringComparer.Ordinal).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].First() : null;
    }

    private async Task<Package> DiscoverByse(Uri source, string destination, CancellationToken token)
    {
        string id = ByseId(source);
        if (id.Length == 0) return null;
        var metadata = await ReadByse(id, "details", token);
        string title = WebUtility.HtmlDecode(Get(metadata, "title"));
        if (string.IsNullOrWhiteSpace(title)) return null;
        var options = await ReadByse(id, "downloads", token);
        var preferred = ByseDownloadChoice(options);
        var page = new Uri(ByseOrigin, "download/" + id);
        if (ArdFlag(options, "recaptcha_required"))
        {
            var selected = await SelectByseBrowserFile(page, destination, token);
            if (selected?.Files.SingleOrDefault() is { } file)
            {
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(file.Url.AbsoluteUri);
                file.Url = page;
                file.HttpPolicy = new SavedHttpPolicy(true, false, 0, ProbeRanges: false);
            }
            return selected;
        }
        if (preferred == null) return null;
        string name = FileNames.Safe(title.Trim());
        if (!name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) name += ".mp4";
        var package = new Package { Source = page, Destination = destination, Name = name };
        package.Files.Add(new DownloadFile
        {
            Url = page, Name = name, Category = FileCategory.Video, Size = Number(preferred, "size_bytes"), ByseQuality = Get(preferred, "quality"),
            HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
        });
        return package;
    }

    private async Task<Package> SelectByseBrowserFile(Uri page, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null) return null;
        var (selected, _) = await RequestBrowserLink(page, token);
        token.ThrowIfCancellationRequested();
        return selected != null && IsTakefileOrigin(ByseOrigin, selected) ?
            await DiscoverHttpAttachment(page, selected, destination, token,
                target => IsTakefileOrigin(ByseOrigin, target), getOnUnsupportedHead: true, allowInline: true) : null;
    }

    private async Task<HttpResponseMessage> OpenByse(DownloadFile file, string id, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var options = await ReadByse(id, "downloads", token);
        if (ArdFlag(options, "recaptcha_required"))
        {
            if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var saved) &&
                IsTakefileOrigin(ByseOrigin, saved))
            {
                var cached = await OpenByseDelivery(file, saved, range, token);
                if (cached.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound))
                    return cached;
                cached.Dispose();
            }
            var browser = await SelectByseBrowserFile(file.Url, "", token);
            if (file.Size is not long expected || browser?.Files.SingleOrDefault() is not { } selected || selected.Size != expected ||
                !string.Equals(file.Name, selected.Name, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Select the original video in your browser to continue the download.");
            var opened = await OpenByseDelivery(file, selected.Url, range, token);
            if (opened.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(selected.Url.AbsoluteUri);
            return opened;
        }
        var choice = ByseDownloadChoice(options, file.Size, file.ByseQuality);
        if (choice == null ||
            file.Size is long size && Number(choice, "size_bytes") != size ||
            Number(options, "countdown_seconds") is not long waitSeconds || waitSeconds > 600)
            throw new IOException("Byse did not provide a matching download option.");
        var countdown = await ReadByse(id, "downloads/countdown", token, new Dictionary<string, object>());
        string countdownToken = Get(countdown, "countdown_token");
        if (string.IsNullOrWhiteSpace(countdownToken)) throw new IOException("Byse did not start the download countdown.");
        if (waitSeconds > 0) await Task.Delay(TimeSpan.FromSeconds(waitSeconds), token);
        var authorization = await ReadByse(id, "downloads/authorize", token, new
        {
            countdown_token = countdownToken,
            quality = Get(choice, "quality")
        });
        string ticket = Get(authorization, "token");
        if (ticket == null || !ByseToken.IsMatch(ticket)) throw new IOException("Byse did not authorize the video download.");
        var media = new Uri(ByseOrigin, "api/videos/stream/" + Uri.EscapeDataString(ticket));
        return await OpenByseDelivery(file, media, range, token);
    }

    private async Task<HttpResponseMessage> OpenByseDelivery(DownloadFile file, Uri media, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var response = await GetFollowing(media, token, (request, address) =>
        {
            if (!IsTakefileOrigin(ByseOrigin, address))
                throw new InvalidDataException("The video redirected outside the Byse download service.");
            request.Headers.Referrer = file.Url;
            range(request, address);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            response.Content.Headers.ContentType?.MediaType == "application/json"))
        {
            using (response) throw new IOException("Byse returned a status page instead of the video.");
        }
        return RequireSavedDeliverySize(response, file, "Byse");
    }

    private async Task<DownloadFile> ResolveQueuedByse(DownloadFile saved, Uri source, CancellationToken token)
    {
        if (saved.RequiresAccount ||
            !FileNames.Extension(saved.Name).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return null;
        bool IsBysePage(Uri address) => ByseId(address).Length != 0;
        var ids = ReadQueuedStreamPages(saved, source, IsBysePage).Concat(ReadQueuedDescriptorPages(saved, IsBysePage))
            .Select(ByseId).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (ids.Length != 1) return null;
        string id = ids[0];
        long? size = saved.Size is > 0 && !saved.HasEstimatedSize ? saved.Size : null;
        if (size == null && string.IsNullOrWhiteSpace(saved.ByseQuality)) return null;
        var options = await ReadByse(id, "downloads", token);
        var choice = ByseDownloadChoice(options, size, saved.ByseQuality);
        string cachedDelivery = null;
        if (ArdFlag(options, "recaptcha_required"))
        {
            var delivery = DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery));
            if (size == null || delivery == null || !IsTakefileOrigin(ByseOrigin, delivery)) return null;
            var known = (await DiscoverHttpAttachment(new Uri(ByseOrigin, "download/" + id), delivery, "", token,
                target => IsTakefileOrigin(ByseOrigin, target), getOnUnsupportedHead: true, allowInline: true))?.Files.SingleOrDefault();
            if (known?.Size != size || !string.Equals(known.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
            cachedDelivery = saved.GeneratedLinkProtectedDelivery;
        }
        else if (Number(choice, "size_bytes") is not > 0) return null;
        return new DownloadFile
        {
            Url = new Uri(ByseOrigin, "download/" + id), Name = saved.Name, Size = size ?? Number(choice, "size_bytes"), Category = FileCategory.Video,
            ByseQuality = Get(choice, "quality") ?? saved.ByseQuality, RelativeFolder = saved.RelativeFolder,
            GeneratedLinkProtectedDelivery = cachedDelivery,
            Checksum = ReadQueuedChecksum(saved), HttpPolicy = new SavedHttpPolicy(true, false, 0, ProbeRanges: false)
        };
    }
}
