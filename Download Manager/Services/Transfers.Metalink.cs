using System.IO;
using System.Net;
using System.Net.Http;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private async Task<long> DownloadMetalink(DownloadFile file, string partial, int chunks,
        IProgress<(long, long?, double, bool)> progress, IProgress<AccountTransferStatus> accountStatus,
        Action<string> activity, CancellationToken token, Work work)
    {
        if (file.MetalinkPieces != null)
            return await DownloadMetalinkPieces(file, partial, progress, accountStatus, activity, token, work);
        Exception failure = null;
        RecoverHttpReplacement(partial);
        string savedOrigin = ReadResumeMap(partial, commitPending: true)?.Origin;
        var mirrors = file.MetalinkMirrors.OrderByDescending(uri => MetalinkOrigin(uri) == savedOrigin);
        foreach (Uri mirror in mirrors)
        {
            token.ThrowIfCancellationRequested();
            activity($"Requesting the Metalink file from {mirror.Host}.");
            try
            {
                work.ObservedConnections.Clear();
                var saved = ReadResumeMap(partial);
                var current = new DownloadFile
                {
                    Name = file.Name, Url = mirror, Size = file.Size, Checksum = file.Checksum, MetalinkMirrors = file.MetalinkMirrors
                };
                if (saved != null && saved.Origin != MetalinkOrigin(mirror))
                {
                    bool hasDigest = saved.FtpModifiedTicks == null && mirror.Scheme != Uri.UriSchemeFtp &&
                        file.Checksum?.Length is 64 or 96 or 128 &&
                        string.Equals(saved.Checksum, file.Checksum, StringComparison.OrdinalIgnoreCase);
                    if (hasDigest)
                    {
                        saved.Tag = null;
                        saved.Origin = mirror.AbsoluteUri;
                        SaveResumeMap(partial, saved);
                    }
                    else if (mirror.Scheme is "http" or "https" && saved.Written.Any(bytes => bytes > 0))
                    {
                        current.Size ??= saved.Total;
                        return await ReplaceRejectedHttpPartial(current, partial, null, progress, accountStatus, activity, token, work,
                            "The next Metalink mirror needs a separate copy.");
                    }
                    else
                        ResetPartial(partial);
                }

                if (mirror.Scheme == Uri.UriSchemeFtp)
                    return await DownloadFtp(current, partial, progress, activity, token, work);
                return await DownloadHttpContent(current, partial, null, chunks, progress, accountStatus, activity, token, work, mirror: mirror);
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is InvalidDataException or HttpRequestException or WebException or DownloadReadException or TimeoutException or
                    HttpReplacementIntegrityException)
            {
                failure = ex;
                activity($"{mirror.Host} did not complete the file.");
            }
        }
        throw new IOException("None of the Metalink mirrors completed the file.", failure);
    }

    private static string MetalinkOrigin(Uri mirror) =>
        mirror.Scheme == Uri.UriSchemeFtp ? FtpOrigin(mirror) : mirror.AbsoluteUri;
}
