using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Zerofs = "zerofs.link";
    private static readonly Regex ZerofsPage = Route(@"/f/[a-zA-Z0-9]{16,}");
    private static readonly Regex ZerofsName = new("""\bName:\s*(?:</(?:b|span|strong)>\s*)*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ZerofsSize = new("""\bSize:\s*(?:</(?:b|span|strong)>\s*)*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsZerofs(Uri address) => IsPostVideoAddress(address, Zerofs) && ZerofsPage.IsMatch(address.AbsolutePath);

    private async Task<Package> DiscoverZerofs(Uri source, string destination, CancellationToken token)
    {
        if (!IsZerofs(source)) return null;
        var (page, html) = await ReadPublicVideoPost(JPublicAddress(source), Zerofs, token);
        if (html == null || !IsZerofs(page)) return null;
        string name = FilePageValue(ZerofsName, html);
        if (name.Length == 0) return null;
        var package = new Package { Source = source, Name = FileNames.Safe(name), Destination = destination };
        long? size = ParseDataHuSize(FilePageValue(ZerofsSize, html));
        AddEGalleryFile(package, page, name, size);
        package.Files.Last().HasEstimatedSize = size.HasValue;
        package.Files.Last().FFilePage = new PublishedFilePage(Zerofs, page, null, null);
        return package;
    }

    private async Task<HttpResponseMessage> OpenZerofs(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token,
        bool allowBrowser = true)
    {
        Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var address);
        if (IsPublishedFileDelivery(address) && address.Scheme == "https")
        {
            try
            {
                var cached = await OpenKFileDelivery(file, address, range, token, file.Url);
                if (cached.IsSuccessStatusCode || cached.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return cached;
                cached.Dispose();
            }
            catch (IOException) when (!token.IsCancellationRequested) { }
            file.GeneratedLinkProtectedDelivery = null;
        }
        if (!allowBrowser || RequestBrowserLink == null) throw new IOException("Open the Zerofs page to verify the download.");
        var selected = await RequestBrowserLink(file.Url, token);
        token.ThrowIfCancellationRequested();
        if (!IsPublishedFileDelivery(selected.Address) || selected.Address.Scheme != "https" || IsZerofs(selected.Address))
            throw new IOException("Zerofs did not return a download link.");
        var response = await OpenKFileDelivery(file, selected.Address, range, token, file.Url);
        if (response.IsSuccessStatusCode)
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(selected.Address.AbsoluteUri);
        return response;
    }
}
