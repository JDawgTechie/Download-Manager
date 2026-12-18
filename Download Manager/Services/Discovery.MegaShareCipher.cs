using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static byte[] DecryptMegaAesGcm(byte[] key, byte[] nonce, byte[] ciphertext, byte[] tag)
    {
        CheckMegaCipherStatus(BCryptOpenAlgorithmProvider(out var algorithm, "AES", null, 0));
        IntPtr keyHandle = IntPtr.Zero;
        GCHandle noncePin = default;
        GCHandle tagPin = default;
        byte[] plaintext = new byte[ciphertext.Length];
        try
        {
            byte[] mode = Encoding.Unicode.GetBytes("ChainingModeGCM\0");
            CheckMegaCipherStatus(BCryptSetProperty(algorithm, "ChainingMode", mode, mode.Length, 0));
            CheckMegaCipherStatus(BCryptGenerateSymmetricKey(algorithm, out keyHandle, IntPtr.Zero, 0, key, key.Length, 0));
            noncePin = GCHandle.Alloc(nonce, GCHandleType.Pinned);
            tagPin = GCHandle.Alloc(tag, GCHandleType.Pinned);
            var info = new MegaAuthenticatedCipherInfo
            {
                Size = Marshal.SizeOf<MegaAuthenticatedCipherInfo>(), Version = 1,
                Nonce = noncePin.AddrOfPinnedObject(), NonceLength = nonce.Length,
                Tag = tagPin.AddrOfPinnedObject(), TagLength = tag.Length
            };
            CheckMegaCipherStatus(BCryptDecrypt(keyHandle, ciphertext, ciphertext.Length, ref info,
                IntPtr.Zero, 0, plaintext, plaintext.Length, out int length, 0));
            if (length != plaintext.Length) throw new CryptographicException("The MEGA share-key container has an invalid length.");
            return plaintext;
        }
        catch
        {
            Array.Clear(plaintext, 0, plaintext.Length);
            throw;
        }
        finally
        {
            if (tagPin.IsAllocated) tagPin.Free();
            if (noncePin.IsAllocated) noncePin.Free();
            if (keyHandle != IntPtr.Zero) BCryptDestroyKey(keyHandle);
            BCryptCloseAlgorithmProvider(algorithm, 0);
        }
    }

    private static void CheckMegaCipherStatus(int status)
    {
        if (status < 0) throw new CryptographicException("Windows could not authenticate the MEGA share-key container.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MegaAuthenticatedCipherInfo
    {
        internal int Size;
        internal int Version;
        internal IntPtr Nonce;
        internal int NonceLength;
        internal IntPtr AuthenticatedData;
        internal int AuthenticatedDataLength;
        internal IntPtr Tag;
        internal int TagLength;
        internal IntPtr MacContext;
        internal int MacContextLength;
        internal int ProcessedAuthenticatedData;
        internal ulong ProcessedData;
        internal int Flags;
    }

    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int BCryptOpenAlgorithmProvider(out IntPtr algorithm, string name, string implementation, int flags);

    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int BCryptSetProperty(IntPtr algorithm, string property, byte[] value, int valueLength, int flags);

    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptGenerateSymmetricKey(IntPtr algorithm, out IntPtr key, IntPtr keyObject, int keyObjectLength,
        byte[] secret, int secretLength, int flags);

    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptDecrypt(IntPtr key, byte[] input, int inputLength, ref MegaAuthenticatedCipherInfo info,
        IntPtr iv, int ivLength, [Out] byte[] output, int outputLength, out int written, int flags);

    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptDestroyKey(IntPtr key);

    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptCloseAlgorithmProvider(IntPtr algorithm, int flags);
}
