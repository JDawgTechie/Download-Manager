using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private sealed record MegaSession(string Email, string ProtectedSecret, string Id, string User, string ProtectedMasterKey);
    private sealed class MegaAccountProtocolException(string message) : IOException(message);

    private readonly ConditionalWeakTable<SavedAccount, MegaSession> megaSessions = new();
    private readonly SemaphoreSlim megaSessionLock = new(1, 1);
    internal Func<string, bool, CancellationToken, Task<string>> RequestMegaCode { get; set; }

    private async Task CheckMegaAccount(SavedAccount account, CancellationToken token)
    {
        var quota = await SendSignedMegaCommand(account, new { a = "uq", xfer = 1, pro = 1 }, null, token);
        account.EngineStatus = Number(quota, "utype") switch
        {
            0 => "Free account",
            1 => "Pro I",
            2 => "Pro II",
            3 => "Pro III",
            4 => "Pro Lite",
            11 => "Starter",
            12 => "Basic",
            13 => "Essential",
            100 => "Business",
            101 => "Pro Flexi",
            _ => "MEGA account"
        };
        account.EngineUnlimitedTraffic = false;
        account.EngineTraffic = null;
        if (Number(quota, "mxfer") is long limit)
        {
            foreach (string field in new[] { "caxfer", "csxfer", "tuo", "tua" })
                limit -= Math.Min(limit, Number(quota, field) ?? 0);
            account.EngineTraffic = limit;
        }
    }

    private async Task<Dictionary<string, object>> SendSignedMegaCommand(SavedAccount account, object command,
        string folderHandle, CancellationToken token, string expectedUser = null)
    {
        var session = await GetMegaSession(account, null, token);
        if (expectedUser != null && session.User != expectedUser) throw new IOException("The saved MEGA file belongs to a different account.");
        try
        {
            return await SendMegaCommand(command, folderHandle, token, session.Id);
        }
        catch (MegaApiException ex) when (ex.Code == -15 && !token.IsCancellationRequested)
        {
            var renewed = await GetMegaSession(account, session, token);
            if (expectedUser != null && renewed.User != expectedUser) throw new IOException("The saved MEGA file belongs to a different account.");
            return await SendMegaCommand(command, folderHandle, token, renewed.Id);
        }
    }

    private async Task<MegaSession> GetMegaSession(SavedAccount account, MegaSession expired, CancellationToken token)
    {
        await megaSessionLock.WaitAsync(token);
        try
        {
            string email = account.Name?.Trim().ToLowerInvariant();
            string protectedSecret = account.ProtectedSecret;
            if (megaSessions.TryGetValue(account, out var cached) && !ReferenceEquals(cached, expired) &&
                cached.Email == email && cached.ProtectedSecret == protectedSecret)
                return cached;

            string password = account.Secret();
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
                throw new InvalidDataException("Enter the MEGA account email address and password.");

            var prelogin = await SendMegaCommand(new { a = "us0", user = email }, null, token);
            long? version = Number(prelogin, "v");
            byte[] salt = MegaPublicLink.Decode(Get(prelogin, "s"));
            var keys = await Task.Run(() => DeriveMegaLoginKeys(email, password, version, salt, token), token);
            try
            {
                var login = await SignInMega(email, MegaPublicLink.Encode(keys.Auth), token);
                var session = await Task.Run(() => ReadMegaSession(login, keys.Password), token);
                var current = new MegaSession(email, protectedSecret, session.Id, session.User, session.ProtectedMasterKey);
                megaSessions.Remove(account);
                megaSessions.Add(account, current);
                return current;
            }
            finally
            {
                Array.Clear(keys.Password, 0, keys.Password.Length);
                Array.Clear(keys.Auth, 0, keys.Auth.Length);
            }
        }
        finally { megaSessionLock.Release(); }
    }

    private async Task<Dictionary<string, object>> SignInMega(string email, string authentication, CancellationToken token)
    {
        try
        {
            return await SendMegaCommand(new { a = "us", user = email, uh = authentication }, null, token);
        }
        catch (MegaApiException ex) when (ex.Code == -26)
        {
            var prompt = RequestMegaCode;
            if (prompt == null) throw new MegaAccountProtocolException("MEGA requires a two-factor authentication code.");
            for (int attempt = 0; attempt < 3; attempt++)
            {
                string code = await prompt(email, attempt > 0, token);
                token.ThrowIfCancellationRequested();
                if (code == null) throw new InvalidDataException("MEGA sign-in was canceled.");
                if (code.Length != 6 || code.Any(character => character is < '0' or > '9'))
                    throw new InvalidDataException("Enter the six-digit code from your MEGA authenticator.");

                try
                {
                    return await SendMegaCommand(new { a = "us", user = email, uh = authentication, mfa = code }, null, token);
                }
                catch (MegaApiException rejected) when (rejected.Code is -26 or -11) { }
            }
            throw new InvalidDataException("MEGA rejected the authenticator code. Check the account to try again.");
        }
        catch (MegaApiException ex) when (ex.Code is -9 or -11)
        {
            throw new InvalidDataException("MEGA rejected the saved email address or password.");
        }
    }

    private static (byte[] Password, byte[] Auth) DeriveMegaLoginKeys(string email, string password, long? version,
        byte[] salt, CancellationToken token)
    {
        if (version == 2 && salt?.Length == 32)
        {
            using var kdf = new Rfc2898DeriveBytes(password, salt, 100000, HashAlgorithmName.SHA512);
            var key = kdf.GetBytes(32);
            var pair = (key.Take(16).ToArray(), key.Skip(16).ToArray());
            Array.Clear(key, 0, key.Length);
            return pair;
        }
        if (version != 1)
            throw new MegaAccountProtocolException("MEGA returned an unsupported sign-in method.");

        var encoding = Encoding.GetEncoding("ISO-8859-1");
        byte[] passwordBytes = encoding.GetBytes(password);
        byte[] seed = { 0x93, 0xc4, 0x67, 0xe3, 0x7d, 0xb0, 0xc7, 0xa4, 0xd1, 0xbe, 0x3f, 0x81, 0x01, 0x52, 0xcb, 0x56 };
        using var aes = CreateMegaAccountCipher();
        var transforms = new List<ICryptoTransform>();
        try
        {
            for (int offset = 0; offset < passwordBytes.Length; offset += 16)
            {
                var block = new byte[16];
                Buffer.BlockCopy(passwordBytes, offset, block, 0, Math.Min(block.Length, passwordBytes.Length - offset));
                transforms.Add(aes.CreateEncryptor(block, null));
                Array.Clear(block, 0, block.Length);
            }

            for (int round = 0; round < 65536; round++)
            {
                if ((round & 1023) == 0) token.ThrowIfCancellationRequested();
                foreach (var transform in transforms) transform.TransformBlock(seed, 0, 16, seed, 0);
            }

            byte[] folded = new byte[16];
            byte[] emailBytes = encoding.GetBytes(email);
            for (int index = 0; index < emailBytes.Length; index++) folded[index % 16] ^= emailBytes[index];
            using var emailCipher = aes.CreateEncryptor(seed, null);
            for (int round = 0; round < 16384; round++)
            {
                if ((round & 1023) == 0) token.ThrowIfCancellationRequested();
                emailCipher.TransformBlock(folded, 0, 16, folded, 0);
            }
            return (seed, folded.Take(4).Concat(folded.Skip(8).Take(4)).ToArray());
        }
        finally
        {
            foreach (var transform in transforms) transform.Dispose();
            Array.Clear(passwordBytes, 0, passwordBytes.Length);
        }
    }

    private static (string Id, string User, string ProtectedMasterKey) ReadMegaSession(Dictionary<string, object> login, byte[] passwordKey)
    {
        byte[] wrappedKey = MegaPublicLink.Decode(Get(login, "k"));
        byte[] wrappedRsa = MegaPublicLink.Decode(Get(login, "privk"));
        byte[] wrappedSession = MegaPublicLink.Decode(Get(login, "csid"));
        byte[] expectedUser = MegaPublicLink.Decode(Get(login, "u"));
        if (wrappedKey?.Length != 16 || wrappedRsa == null || wrappedRsa.Length is < 640 or > 2048 ||
            wrappedRsa.Length % 16 != 0 || wrappedSession == null || expectedUser?.Length != 8)
            throw new MegaAccountProtocolException("MEGA did not return a supported account session.");

        using var aes = CreateMegaAccountCipher();
        using var keyCipher = aes.CreateDecryptor(passwordKey, null);
        byte[] master = keyCipher.TransformFinalBlock(wrappedKey, 0, wrappedKey.Length);
        byte[] privateKey = null;
        try
        {
            using var rsaCipher = aes.CreateDecryptor(master, null);
            privateKey = rsaCipher.TransformFinalBlock(wrappedRsa, 0, wrappedRsa.Length);
            int position = 0;
            var p = ReadMegaInteger(privateKey, ref position);
            var q = ReadMegaInteger(privateKey, ref position);
            var exponent = ReadMegaInteger(privateKey, ref position);
            var inverse = ReadMegaInteger(privateKey, ref position);
            var modulus = p.Value * q.Value;
            if (p.Bytes is < 128 or > 256 || q.Bytes is < 128 or > 256 || p.Value == q.Value ||
                p.Value.IsEven || q.Value.IsEven || exponent.Value < 2 || exponent.Value >= modulus ||
                inverse.Value <= 0 || inverse.Value >= q.Value || p.Value * inverse.Value % q.Value != 1 ||
                privateKey.Length - position >= 16)
                throw new InvalidDataException("MEGA returned invalid session key data.");

            position = 0;
            var encrypted = ReadMegaInteger(wrappedSession, ref position);
            if (position != wrappedSession.Length || encrypted.Value <= 0 || encrypted.Value >= modulus)
                throw new InvalidDataException("MEGA returned an invalid session token.");

            byte[] decrypted = BigInteger.ModPow(encrypted.Value, exponent.Value, modulus).ToByteArray();
            int length = decrypted.Length;
            while (length > 0 && decrypted[length - 1] == 0) length--;
            int width = Math.Max(length, p.Bytes + q.Bytes - 2);
            byte[] session = new byte[43];
            for (int index = 0; index < session.Length; index++)
            {
                int source = width - index - 1;
                if (source < length) session[index] = decrypted[source];
            }
            Array.Clear(decrypted, 0, decrypted.Length);
            byte[] actualUser = MegaPublicLink.Decode(Encoding.ASCII.GetString(session, 16, 11));
            if (actualUser == null || !actualUser.SequenceEqual(expectedUser))
                throw new InvalidDataException("The MEGA session did not match the authenticated account.");
            return (MegaPublicLink.Encode(session), MegaPublicLink.Encode(expectedUser), SavedAccount.ProtectValue(MegaPublicLink.Encode(master)));
        }
        finally
        {
            Array.Clear(master, 0, master.Length);
            if (privateKey != null) Array.Clear(privateKey, 0, privateKey.Length);
        }
    }

    private static Aes CreateMegaAccountCipher()
    {
        var cipher = Aes.Create();
        cipher.Mode = CipherMode.ECB;
        cipher.Padding = PaddingMode.None;
        return cipher;
    }

    private static (BigInteger Value, int Bytes) ReadMegaInteger(byte[] data, ref int offset)
    {
        if (offset + 2 > data.Length) throw new InvalidDataException("MEGA returned truncated key data.");
        int bits = data[offset] * 256 + data[offset + 1];
        offset += 2;
        int length = (bits + 7) / 8;
        if (length is < 1 or > 512 || length > data.Length - offset)
            throw new InvalidDataException("MEGA returned invalid key data.");
        var littleEndian = new byte[length + 1];
        for (int index = 0; index < length; index++)
            littleEndian[index] = data[offset + length - 1 - index];
        offset += length;
        var number = new BigInteger(littleEndian);
        Array.Clear(littleEndian, 0, littleEndian.Length);
        return (number, length);
    }
}
