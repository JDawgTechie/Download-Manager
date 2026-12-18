using System.Security.Cryptography;

namespace DownloadManager;

internal sealed class WhirlpoolHash : HashAlgorithm
{
    private const int BlockSize = 64;
    private static readonly byte[] Substitute = SubstitutionTable();
    private static readonly ulong[,] Mix = DiffusionTable();
    private readonly byte[] buffer = new byte[BlockSize];
    private readonly ulong[] state = new ulong[8];
    private readonly ulong[] message = new ulong[8];
    private readonly ulong[] stateRound = new ulong[8];
    private readonly ulong[] keyRound = new ulong[8];
    private readonly ulong[] scratch = new ulong[8];
    private ulong total;
    private int buffered;

    internal WhirlpoolHash() => HashSizeValue = 512;

    public override void Initialize()
    {
        Array.Clear(state, 0, state.Length);
        total = 0;
        buffered = 0;
    }

    protected override void HashCore(byte[] input, int offset, int count)
    {
        total = checked(total + (uint)count);
        if (buffered > 0)
        {
            int copy = Math.Min(BlockSize - buffered, count);
            Buffer.BlockCopy(input, offset, buffer, buffered, copy);
            buffered += copy;
            offset += copy;
            count -= copy;
            if (buffered < BlockSize) return;
            Compress(buffer, 0);
            buffered = 0;
        }
        while (count >= BlockSize)
        {
            Compress(input, offset);
            offset += BlockSize;
            count -= BlockSize;
        }
        if (count > 0)
        {
            Buffer.BlockCopy(input, offset, buffer, 0, count);
            buffered = count;
        }
    }

    protected override byte[] HashFinal()
    {
        Array.Clear(buffer, buffered, BlockSize - buffered);
        buffer[buffered] = 0x80;
        if (buffered >= 32)
        {
            Compress(buffer, 0);
            Array.Clear(buffer, 0, BlockSize);
        }
        WriteWord(buffer, 48, total >> 61);
        WriteWord(buffer, 56, total << 3);
        Compress(buffer, 0);
        var result = new byte[BlockSize];
        for (int word = 0; word < state.Length; word++) WriteWord(result, word * 8, state[word]);
        return result;
    }

    private void Compress(byte[] input, int offset)
    {
        for (int row = 0; row < 8; row++)
        {
            ulong word = 0;
            for (int col = 0; col < 8; col++) word = (word << 8) | input[offset++];
            message[row] = word;
            keyRound[row] = state[row];
            stateRound[row] = word ^ state[row];
        }
        for (int round = 0; round < 10; round++)
        {
            Transform(keyRound, scratch);
            ulong constant = 0;
            for (int col = 0; col < 8; col++) constant = (constant << 8) | Substitute[round * 8 + col];
            keyRound[0] = scratch[0] ^ constant;
            Array.Copy(scratch, 1, keyRound, 1, 7);
            Transform(stateRound, scratch);
            for (int row = 0; row < 8; row++) stateRound[row] = scratch[row] ^ keyRound[row];
        }
        for (int row = 0; row < 8; row++) state[row] ^= stateRound[row] ^ message[row];
    }

    private static void Transform(ulong[] input, ulong[] output)
    {
        for (int row = 0; row < 8; row++)
        {
            ulong value = 0;
            for (int col = 0; col < 8; col++)
                value ^= Mix[col, (byte)(input[(row - col + 8) & 7] >> (56 - col * 8))];
            output[row] = value;
        }
    }

    private static byte[] SubstitutionTable()
    {
        int[] forward = { 1, 11, 9, 12, 13, 6, 15, 3, 14, 8, 7, 4, 10, 2, 5, 0 };
        int[] mixing = { 7, 12, 11, 13, 14, 4, 9, 15, 6, 3, 8, 10, 2, 5, 1, 0 };
        var inverse = new int[16];
        for (int index = 0; index < 16; index++) inverse[forward[index]] = index;
        var table = new byte[256];
        for (int index = 0; index < table.Length; index++)
        {
            int high = forward[index >> 4];
            int low = inverse[index & 15];
            int middle = mixing[high ^ low];
            table[index] = (byte)((forward[high ^ middle] << 4) | inverse[low ^ middle]);
        }
        return table;
    }

    private static ulong[,] DiffusionTable()
    {
        var table = new ulong[8, 256];
        for (int index = 0; index < 256; index++)
        {
            ulong s = Substitute[index];
            ulong twice = Double(s);
            ulong four = Double(twice);
            ulong eight = Double(four);
            ulong word = s << 56 | s << 48 | four << 40 | s << 32 | eight << 24 |
                (four ^ s) << 16 | twice << 8 | (eight ^ s);
            for (int col = 0; col < 8; col++)
            {
                table[col, index] = word;
                word = word >> 8 | word << 56;
            }
        }
        return table;
    }

    private static ulong Double(ulong value) => (value << 1) ^ ((value & 128) != 0 ? 0x11dUL : 0);

    private static void WriteWord(byte[] bytes, int offset, ulong value)
    {
        for (int index = 7; index >= 0; index--)
        {
            bytes[offset + index] = (byte)value;
            value >>= 8;
        }
    }
}
