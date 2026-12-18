using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex WeTransferEnginePath = new(
        @"\A/(?<transfer>[a-f0-9]{46})/(?<key>[a-f0-9]{4,12})/(?<file>[a-f0-9]{46})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static Match ReadWeTransferEngineLink(Uri uri) =>
        IsWeTransferAddress(uri) && uri.Host == "wetransferdecrypted" && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? WeTransferEnginePath.Match(uri.AbsolutePath) : null;

    private async Task<DownloadFile> ResolveQueuedWeTransfer(DownloadFile file, Uri source, string destination,
        CancellationToken token)
    {
        try
        {
            var descriptor = Parse(file.EngineLink);
            var properties = Map(descriptor, "properties");
            var savedAddress = DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url"));
            var identity = ReadWeTransferEngineLink(savedAddress) ?? ReadWeTransferEngineLink(file.Url);
            if (identity?.Success != true) return null;
            bool verifyInBrowser = NeedsWeTransferBrowser(properties);

            string transfer = identity.Groups["transfer"].Value;
            string key = identity.Groups["key"].Value;
            string fileId = identity.Groups["file"].Value;
            bool entireTransfer = fileId.Equals(new string('f', 46), StringComparison.OrdinalIgnoreCase);
            if (entireTransfer != SavedHttpFlag(properties, "single_zip")) return null;
            var receiver = ReadQueuedStreamPages(file, source, address => IsWeTransferPage(address) || IsWeTransferShortLink(address));
            var pages = receiver.Where(IsWeTransferPage).Where(address =>
                MatchesWeTransferIdentity(WeTransferPath.Match(address.AbsolutePath), transfer, key)).ToArray();
            var recipients = pages.Where(address => WeTransferPath.Match(address.AbsolutePath).Groups["recipient"].Success)
                .GroupBy(address => WeTransferPath.Match(address.AbsolutePath).Groups["recipient"].Value, StringComparer.OrdinalIgnoreCase)
                .Take(2).ToArray();
            if (recipients.Length > 1) return null;
            var shortLinks = receiver.Where(IsWeTransferShortLink).Take(2).ToArray();
            var page = recipients.Length == 1 ? recipients[0].First() : pages.FirstOrDefault();
            if (page == null && shortLinks.Length == 1) page = shortLinks[0];
            if (page == null) return null;
            if (verifyInBrowser && IsWeTransferPage(page))
                return RestoreWeTransferBrowser(file, JPublicAddress(page), entireTransfer ? null : fileId);
            var session = await ReadWeTransferSession(page, token);
            if (session == null || !session.TransferId.Equals(transfer, StringComparison.OrdinalIgnoreCase) ||
                !session.SecurityHash.Equals(key, StringComparison.OrdinalIgnoreCase))
                return null;

            string password = Get(properties, "pass") ?? Get(descriptor, "pass");
            if (SavedHttpFlag(properties, "PASSWORD_PROTECTED") && string.IsNullOrEmpty(password)) return null;
            var result = await RequestWeTransfer(session, "prepare-download", password, token);
            if (verifyInBrowser || NeedsWeTransferBrowser(result.Data))
                return RestoreWeTransferBrowser(file, session.Page, entireTransfer ? null : fileId);
            if (!result.Success) return null;
            var package = BuildWeTransferPackage(session, result.Data, destination, password, entireTransfer);
            var candidate = entireTransfer ? package?.Files.SingleOrDefault() : package?.Files.SingleOrDefault(item =>
                string.Equals(item.WeTransferFile?.FileId, fileId, StringComparison.OrdinalIgnoreCase));
            if (!MatchesQueuedMetadata(file, candidate, null)) return null;
            candidate.Name = file.Name;
            candidate.RelativeFolder = file.RelativeFolder ?? candidate.RelativeFolder;

            string checksum = QueuedChecksum(file, properties);
            if (entireTransfer)
                candidate.Checksum = checksum;
            else
                candidate.WeTransferFile = candidate.WeTransferFile with { OriginalChecksum = checksum };
            return candidate;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or InvalidDataException or
            HttpRequestException or TimeoutException or ArgumentException or InvalidOperationException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static DownloadFile RestoreWeTransferBrowser(DownloadFile saved, Uri page, string id)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize || string.IsNullOrWhiteSpace(saved.Name)) return null;
        var url = new UriBuilder(page) { Fragment = id == null ? "" : "file-" + id }.Uri;
        return new DownloadFile
        {
            Url = url, Name = saved.Name, Size = saved.Size, Category = saved.Category, RelativeFolder = saved.RelativeFolder,
            WeTransferFile = new WeTransferDownload(id, saved.Name, saved.Size, null, ReadQueuedChecksum(saved), BrowserVerification: true),
            HttpPolicy = new SavedHttpPolicy(true, false, 0, ProbeRanges: false)
        };
    }

    private static bool MatchesWeTransferIdentity(Match page, string transfer, string key) =>
        page.Groups["transfer"].Value.Equals(transfer, StringComparison.OrdinalIgnoreCase) &&
        page.Groups["key"].Value.Equals(key, StringComparison.OrdinalIgnoreCase);
}
