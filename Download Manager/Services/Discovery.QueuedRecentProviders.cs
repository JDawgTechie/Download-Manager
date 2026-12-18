using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<DownloadFile> ResolveQueuedRecentProvider(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        var url = file.Url;
        if (url == null || url.UserInfo.Length != 0) return null;
        try
        {
            if (file.EngineHost == ArdMediathek) return await ResolveQueuedArdMediathek(file, source, account, token);
            var package = file.EngineHost switch
            {
                GoPro when account == null || account.Provider == GoPro =>
                    await DiscoverQueuedGoPro(url, destination, account, token),
                Pan116 when IsPan116(url) => await DiscoverPan116(url, destination, account, token),
                EighteenVr when IsEighteenVrScene(url) => await DiscoverEighteenVr(url, destination, account, token),
                Zapisz when IsZapiszFile(url) => await DiscoverZapisz(url, destination, account, false, token),
                Zevera when ZeveraFileId(url) != null => await DiscoverZevera(url, destination, account, false, token),
                Zbigz when IsZbigzFile(url) => await DiscoverZbigzFile(url, destination, account, token),
                Youtv when IsYoutvRecording(url) => await DiscoverYoutv(url, destination, account, false, token),
                FourShareVn or FourShared when FourShareProvider(url) == file.EngineHost =>
                    await DiscoverFourShareFile(url, destination, account, token),
                SeventySevenFile when IsSeventySevenFile(url) => await DiscoverSeventySevenFile(url, destination, account, token),
                EightMuses when IsPostVideoAddress(url, EightMuses) && EightMusesAttachment.IsMatch(url.AbsolutePath) =>
                    await DiscoverEightMuses(url, destination, token, account),
                _ => null
            };
            var checksum = QueuedChecksum(file, ReadQueuedProperties(file));
            var matches = package?.Files.Where(candidate =>
                string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                (!file.RequiresAccount || candidate.RequiresAccount))
                .Select(candidate => RestoreIdentifiedQueuedFile(file, candidate, checksum))
                .Where(candidate => candidate != null).Take(2).ToArray();
            return matches?.Length == 1 ? matches[0] : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
