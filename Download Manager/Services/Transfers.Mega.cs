using System.IO;
using System.Security.Cryptography;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private async Task<long> DownloadMegaContent(DownloadFile file, MegaPublicLink link, string partial, int chunks,
        IProgress<(long, long?, double, bool)> progress, IProgress<AccountTransferStatus> accountStatus,
        Action<string> activity, CancellationToken token)
    {
        long length = file.Size ?? throw new InvalidDataException("The MEGA file has no recorded size.");
        if (length == 0)
        {
            ResetPartial(partial);
            using var empty = File.Create(partial);
        }
        else
            await DownloadHttpContent(file, partial, null, file.MegaRaidServers == null ? chunks : 1,
                progress, accountStatus, activity, token, link.TransferTag);

        progress.Report((length, length, 0, true));
        activity("Decrypting the MEGA file and checking its integrity.");
        string verified = partial + ".verified";
        File.Delete(verified);
        try
        {
            await VerifyMegaContent(link, partial, verified, length, token);
            return length;
        }
        catch
        {
            TryDelete(verified);
            throw;
        }
    }

    private static async Task VerifyMegaContent(MegaPublicLink link, string encrypted, string verified, long length,
        CancellationToken token)
    {
        const int step = 128 * 1024;
        const int maximum = 8 * step;
        using var input = new FileStream(encrypted, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (input.Length != length) throw new InvalidDataException("The encrypted MEGA file has an unexpected size.");
        using var output = new FileStream(verified, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        using var aes = Aes.Create();
        aes.Padding = PaddingMode.None;
        aes.Mode = CipherMode.ECB;
        using var counterCipher = aes.CreateEncryptor(link.Key, null);
        aes.Mode = CipherMode.CBC;
        var chunkIv = link.Nonce.Concat(link.Nonce).ToArray();
        var aggregate = new byte[16];
        var chunk = new byte[maximum];
        var counters = new byte[maximum];
        var cipherOutput = new byte[maximum];

        for (long offset = 0, chunkLimit = step; offset < length; chunkLimit = Math.Min(chunkLimit + step, maximum))
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(chunkLimit, length - offset);
            int padded = (count + 15) / 16 * 16;
            int filled = 0;
            while (filled < count)
            {
                int read = await input.ReadAsync(chunk, filled, count - filled, token);
                if (read == 0) throw new InvalidDataException("The encrypted MEGA file ended early.");
                filled += read;
            }

            for (int index = 0; index < padded; index += 16)
            {
                Buffer.BlockCopy(link.Nonce, 0, counters, index, 8);
                ulong counter = (ulong)(offset + index) / 16;
                for (int position = index + 15; position >= index + 8; position--, counter >>= 8)
                    counters[position] = (byte)counter;
            }
            counterCipher.TransformBlock(counters, 0, padded, cipherOutput, 0);
            for (int index = 0; index < count; index++)
                chunk[index] ^= cipherOutput[index];
            Array.Clear(chunk, count, padded - count);

            using var chunkCipher = aes.CreateEncryptor(link.Key, chunkIv);
            chunkCipher.TransformBlock(chunk, 0, padded, cipherOutput, 0);
            for (int index = 0; index < 16; index++)
                counters[index] = (byte)(aggregate[index] ^ cipherOutput[padded - 16 + index]);
            counterCipher.TransformBlock(counters, 0, 16, aggregate, 0);
            await output.WriteAsync(chunk, 0, count, token);
            offset += count;
        }

        int mismatch = 0;
        for (int index = 0; index < 8; index++)
        {
            int word = index < 4 ? index : index + 4;
            mismatch |= aggregate[word] ^ aggregate[word + 4] ^ link.ExpectedMac[index];
        }
        if (mismatch != 0) throw new InvalidDataException("MEGA file integrity verification failed.");
        await FlushOutput(output, token);
    }
}
