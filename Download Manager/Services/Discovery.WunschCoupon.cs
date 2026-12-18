using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string WunschCoupon = "wunschgutschein.de";
    private static readonly Regex WunschCouponPage = Route(@"/merchantcode/(?<value>[a-f0-9]{32})");
    private static readonly Regex WunschCouponPdf = Route(@"/v2/redeem/merchant-code/pdf/(?<value>[a-f0-9]{32})/[0-9]{1,9}");
    private static readonly SavedHttpPolicy WunschPolicy = new(false, false, 0, MaximumActiveFiles: 1, ProbeRanges: false, MaximumChunks: 1);

    private static bool IsWunschPdf(Uri address) => IsPublishedFileDelivery(address) &&
        address.Host is ("api.wunschgutschein.de" or "api.wunschgutschein.at") && WunschCouponPdf.IsMatch(address.AbsolutePath);

    private static bool IsWunschCouponLink(Uri source) => IsPublishedFileDelivery(source) &&
        source.Host is ("app.wunschgutschein.de" or "app.wunschgutschein.at") && WunschCouponPage.IsMatch(source.AbsolutePath);

    private static string WunschIdentity(Uri source)
    {
        using var sha = SHA256.Create();
        return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(source.GetLeftPart(UriPartial.Path)))).Substring(0, 24);
    }

    private async Task<Package> DiscoverWunschCoupon(Uri source, string destination, CancellationToken token)
    {
        var start = source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } && IsWeb(source) ? JPublicAddress(source) : null;
        bool pdf = IsWunschPdf(start);
        if (!pdf && !IsWunschCouponLink(start)) return null;
        string identity = WunschIdentity(start);
        var group = new Uri("https://" + start.Host + "/#voucher-" + identity);
        var package = new Package { Name = "Wunschgutschein", Destination = destination, Source = group };
        if (pdf)
        {
            AddWunschCouponFile(package, 1, "Wunschgutschein.pdf", start.GetLeftPart(UriPartial.Path), null);
            return package;
        }

        string id = FilePageValue(WunschCouponPage, start.AbsolutePath);
        var endpoint = new Uri("https://" + start.Host + "/api/v2/redeem/link/" + id);
        var details = await ReadSProviderJson(endpoint, token) as Dictionary<string, object>;
        if (details?.TryGetValue("merchantCodes", out var rows) != true) return null;
        var vouchers = SProviderRows(rows).Take(100).ToArray();
        if (vouchers.Length == 0)
            throw new IOException("Open the voucher in your browser first, then paste its download link here.");
        int index = 0;
        string merchant = FileNames.Safe(Get(details, "shopId") ?? "Voucher");
        foreach (var voucher in vouchers)
        {
            index++;
            string name = merchant + " " + index.ToString("D2", CultureInfo.InvariantCulture);
            string rawLink = Get(voucher, "link");
            var link = ReadMediaLink(start, rawLink);
            if (IsWunschPdf(link))
            {
                AddWunschCouponFile(package, index, name + ".pdf", link.GetLeftPart(UriPartial.Path), null);
                continue;
            }
            var text = new StringBuilder();
            if (Number(voucher, "valueInCent") is long cents)
                text.AppendLine("Value: " + (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture));
            foreach (var item in new[] { ("code", "Code"), ("pin", "PIN"), ("serialNumber", "Serial number") })
                if (Get(voucher, item.Item1) is { Length: > 0 } value)
                    text.AppendLine(item.Item2 + ": " + value);
            if (IsPublishedFileDelivery(link)) text.AppendLine("Voucher link: " + link.AbsoluteUri);
            if (text.Length == 0) continue;
            string content = text.ToString();
            AddWunschCouponFile(package, index, name + ".txt", content, Encoding.UTF8.GetByteCount(content));
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddWunschCouponFile(Package package, int index, string name, string content, long? size)
    {
        var address = new UriBuilder(package.Source) { Fragment = package.Source.Fragment.TrimStart('#') + "-" + index }.Uri;
        AddEGalleryFile(package, address, name, size);
        var file = package.Files.Last();
        file.FFilePage = new PublishedFilePage(WunschCoupon, address, null, SavedAccount.ProtectValue(content));
        file.HttpPolicy = WunschPolicy;
    }

    private async Task<DownloadFile> ResolveQueuedWunschCoupon(DownloadFile file, Uri source, string destination, CancellationToken token)
    {
        if (file.RequiresAccount || file.HasSegmentedMedia) return null;
        var page = IsWunschPdf(file.Url) || IsWunschCouponLink(file.Url) ? file.Url : source;
        if (!IsWunschPdf(page) && !IsWunschCouponLink(page)) return null;
        var package = await DiscoverWunschCoupon(page, destination, token);
        if (package == null) return null;
        var current = IsWunschPdf(file.Url) ? package.Files.SingleOrDefault() : package.Files.SingleOrDefault(item =>
            item.Url == file.Url && string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase));
        if (current == null || !string.Equals(FileNames.Extension(current.Name), FileNames.Extension(file.Name), StringComparison.OrdinalIgnoreCase))
            return null;
        current.Name = file.Name;
        current.RelativeFolder = file.RelativeFolder;
        if (file.Size is not > 0 || current.Size.HasValue)
            return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
        return await ProbeQueuedFile(file, current, (item, _, cancel) => OpenWunschCoupon(item, cancel), token,
            IsWunschPdf(file.Url) ? file.Url : null);
    }

    private async Task<HttpResponseMessage> OpenWunschCoupon(DownloadFile file, CancellationToken token)
    {
        string content = SavedAccount.ReadProtectedValue(file.FFilePage.ProtectedPassword);
        if (content.Length == 0) throw new IOException("The saved voucher is missing its protected download information.");
        if (FileNames.Extension(file.Name).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(content, UriKind.Absolute, out var address) || !IsWunschPdf(address))
                throw new IOException("The saved voucher PDF link is invalid.");
            var response = await GetFollowing(address, token, (_, target) =>
            {
                if (!IsWunschPdf(target) || target.Host != address.Host)
                    throw new InvalidDataException("The voucher redirected outside its publisher.");
            });
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is not ("application/pdf" or "application/octet-stream"))
                using (response) throw new IOException("The voucher service returned a page instead of a PDF.");
            return response;
        }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, file.Url),
            Content = new StringContent(content, Encoding.UTF8, "text/plain")
        };
    }
}
