using System.Security.Cryptography;

namespace DownloadManager;

internal sealed class DropboxContentHash : HashAlgorithm
{
    internal const string Prefix = "dropbox:";
    private const int BlockSize = 4 * 1024 * 1024;
    private readonly SHA256 block = SHA256.Create();
    private readonly SHA256 combined = SHA256.Create();
    private int written;

    internal DropboxContentHash() => HashSizeValue = 256;

    internal static bool IsDigest(string value) => value?.Length == Prefix.Length + 64 &&
        value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && value.Skip(Prefix.Length).All(Uri.IsHexDigit);

    public override void Initialize()
    {
        block.Initialize();
        combined.Initialize();
        written = 0;
    }

    protected override void HashCore(byte[] array, int offset, int count)
    {
        while (count > 0)
        {
            int amount = Math.Min(count, BlockSize - written);
            block.TransformBlock(array, offset, amount, null, 0);
            written += amount;
            offset += amount;
            count -= amount;
            if (written == BlockSize) FinishBlock();
        }
    }

    protected override byte[] HashFinal()
    {
        if (written != 0) FinishBlock();
        combined.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return combined.Hash;
    }

    private void FinishBlock()
    {
        block.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        byte[] digest = block.Hash;
        combined.TransformBlock(digest, 0, digest.Length, null, 0);
        block.Initialize();
        written = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            block.Dispose();
            combined.Dispose();
        }
        base.Dispose(disposing);
    }
}
