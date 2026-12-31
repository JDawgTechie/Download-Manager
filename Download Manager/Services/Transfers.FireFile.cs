using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private const long FireFileBlockBytes = 75L * 1024 * 1024;

    private async Task<long> DownloadFireFile(DownloadFile file, string partial, int chunks,
        IProgress<(long, long?, double, bool)> progress,
        IProgress<AccountTransferStatus> accountStatus, Action<string> activity, CancellationToken token, Work work)
    {
        if (file.Size is not long clearSize || clearSize < 0 || clearSize > long.MaxValue / 2)
            throw new InvalidDataException("The saved Firefile size is invalid.");
        long full = clearSize / FireFileBlockBytes, tail = clearSize % FireFileBlockBytes;
        long ciphertextSize = checked(full * (FireFileBlockBytes + 32) + (tail != 0 || full == 0 ? tail / 16 * 16 + 32 : 0));
        string ciphertext = partial + ".firefile";
        var transfer = new DownloadFile
        {
            Name = file.Name, Url = file.Url, Size = ciphertextSize, FireFile = file.FireFile, HttpPolicy = file.HttpPolicy
        };
        var report = new Progress<(long Bytes, long? Size, double Speed, bool Waiting)>(value =>
            progress.Report((Math.Min(clearSize, value.Bytes), clearSize, value.Speed, value.Waiting)));
        await DownloadHttpContent(transfer, ciphertext, null, chunks, report, accountStatus, activity, token, work);
        activity("Decrypting the Firefile download.");
        byte[] key = Encoding.ASCII.GetBytes(SavedAccount.ReadProtectedValue(file.FireFile.ProtectedKey));
        using (var input = File.OpenRead(ciphertext))
        using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await DecryptFireFile(input, output, clearSize, key, token);
            output.Flush(true);
        }
        ResetPartial(ciphertext);
        return clearSize;
    }

    private static async Task DecryptFireFile(Stream input, Stream output, long clearSize, byte[] key, CancellationToken token)
    {
        if (key.Length is not (16 or 24 or 32)) throw new InvalidDataException("The saved Firefile share key is invalid.");
        byte[] iv = new byte[16];
        byte[] buffer = new byte[128 * 1024];
        byte[] plain = new byte[buffer.Length];
        long remaining = clearSize;
        do
        {
            int bytes = 0;
            while (bytes < iv.Length)
            {
                int read = await input.ReadAsync(iv, bytes, iv.Length - bytes, token);
                if (read == 0) throw new EndOfStreamException("The Firefile chunk is missing its initialization vector.");
                bytes += read;
            }
            long clearBlock = Math.Min(FireFileBlockBytes, remaining);
            long encoded = clearBlock / 16 * 16 + 16;
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = key;
            aes.IV = iv;
            using var decryptor = aes.CreateDecryptor();
            long written = 0;
            while (encoded > 0)
            {
                int length = (int)Math.Min(buffer.Length, encoded);
                bytes = 0;
                while (bytes < length)
                {
                    int read = await input.ReadAsync(buffer, bytes, length - bytes, token);
                    if (read == 0) throw new EndOfStreamException("The Firefile chunk is incomplete.");
                    bytes += read;
                }
                encoded -= length;
                if (encoded == 0)
                {
                    byte[] last = decryptor.TransformFinalBlock(buffer, 0, length);
                    await output.WriteAsync(last, 0, last.Length, token);
                    written += last.Length;
                }
                else
                {
                    int count = decryptor.TransformBlock(buffer, 0, length, plain, 0);
                    await output.WriteAsync(plain, 0, count, token);
                    written += count;
                }
            }
            if (written != clearBlock) throw new InvalidDataException("The decrypted Firefile chunk has an unexpected size.");
            remaining -= clearBlock;
        } while (remaining > 0);
        if (input.ReadByte() != -1) throw new InvalidDataException("The Firefile download is larger than its metadata.");
    }
}
