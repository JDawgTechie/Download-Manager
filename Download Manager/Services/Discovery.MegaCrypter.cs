using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string MegaCrypter = "megacrypter.noestasinvitado.com";
    private static readonly Regex MegaCrypterRoute = new(@"\A/(?:!|%21)[A-Za-z0-9_!%-]{1,8192}\z", RegexOptions.IgnoreCase);
    private static readonly Regex MegaCrypterPayload = new(@"\A![A-Za-z0-9_!-]{1,8192}\z");
    private sealed record MegaCrypterInfo(string Name, long Size, byte[] Key, byte[] Unlock, string Expiration)
    {
        internal void Clear()
        {
            Array.Clear(Key, 0, Key.Length);
            if (Unlock != null) Array.Clear(Unlock, 0, Unlock.Length);
        }
    }

    internal static bool IsMegaCrypter(Uri source) => IsPostVideoAddress(source, MegaCrypter) && MegaCrypterRoute.IsMatch(source.AbsolutePath);

    private async Task<DownloadFile> ResolveQueuedMegaCrypter(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || (saved.Size is null || saved.HasEstimatedSize) && ReadQueuedChecksum(saved) == null) return null;
        var address = FindSavedMegaCrypterAddress(saved, source);
        if (address == null) return null;
        var package = await DiscoverMegaCrypter(address, destination, token, saved);
        return RestoreQueuedMegaMetadata(saved, package?.Files.SingleOrDefault());
    }

    private static Uri FindSavedMegaCrypterAddress(DownloadFile saved, Uri source)
    {
        var matches = ReadQueuedStreamPages(saved, source, IsMegaCrypter).Concat(ReadSavedMegaCrypterAddresses(saved))
            .Select(JPublicAddress)
            .GroupBy(address => (address.Host, MegaCrypterLinkId(address)))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0].First() : null;
    }

    private static IEnumerable<Uri> ReadSavedMegaCrypterAddresses(DownloadFile saved)
    {
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        return ReadSavedCrawlerValues(descriptor, Map(descriptor, "properties"), "URL", "url", "mainlink")
            .Select(DirectHttpAddress).Where(IsMegaCrypter);
    }

    private static bool SameMegaCrypterLink(Uri first, Uri second) =>
        IsMegaCrypter(first) && IsMegaCrypter(second) &&
        string.Equals(first.Host, second.Host, StringComparison.OrdinalIgnoreCase) &&
        MegaCrypterLinkId(first) == MegaCrypterLinkId(second);

    private static string MegaCrypterLinkId(Uri source)
    {
        string id = Uri.UnescapeDataString(source.AbsolutePath.Substring(1));
        if (!MegaCrypterPayload.IsMatch(id)) throw new InvalidDataException("The MegaCrypter link is invalid.");
        return id;
    }

    private async Task<MegaCrypterInfo> ReadMegaCrypter(Uri source, CancellationToken token, DownloadFile saved = null)
    {
        var origin = new Uri("https://" + source.Host + "/");
        var result = await PostKFileJson(origin, "api", new Dictionary<string, object> { ["m"] = "info", ["link"] = MegaCrypterLinkId(source) }, token);
        if (Number(result, "error") == 24)
            return ReadExpiredMegaCrypter(source, saved) ?? throw new IOException("This MegaCrypter link has expired.");
        if (Number(result, "size") is not long size || size < 0)
            throw new IOException("MegaCrypter did not return a valid file size.");
        string protection = Get(result, "pass");
        byte[] unlock = null;
        byte[] key = null;
        try
        {
            string name = Get(result, "name");
            string encodedKey = Get(result, "key");
            if (!string.IsNullOrEmpty(protection) && protection != "0" && !protection.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = protection.Split('#');
                if (parts.Length != 4 || !int.TryParse(parts[0], out int exponent) || exponent is < 0 or > 22 ||
                    MegaPublicLink.Decode(parts[2]) is not { Length: >= 8 and <= 64 } salt ||
                    MegaPublicLink.Decode(parts[3]) is not { Length: 16 } iv)
                    throw new InvalidDataException("MegaCrypter returned an unsupported password envelope.");
                unlock = ReadSavedMegaCrypterUnlock(source, saved);
                if (unlock == null || !MegaCrypterPasswordMatches(parts[1], unlock, iv))
                {
                    if (unlock != null) Array.Clear(unlock, 0, unlock.Length);
                    string password = await ReadDropCollectionPassword("MegaCrypter", token);
                    unlock = await Task.Run(() =>
                    {
                        using var derivation = new Rfc2898DeriveBytes(password, salt, 1 << exponent, HashAlgorithmName.SHA256);
                        return derivation.GetBytes(32);
                    }, token);
                    if (!MegaCrypterPasswordMatches(parts[1], unlock, iv))
                        throw new InvalidDataException("The MegaCrypter password did not unlock this link.");
                }
                name = ReadMegaCrypterText(name, unlock, iv);
                key = OpenMegaCrypterField(encodedKey, unlock, iv);
            }
            else key = MegaPublicLink.Decode(encodedKey);
            if (key?.Length != 32 || !IsMegaNodeName(name))
                throw new IOException("MegaCrypter did not return a valid file name and key.");
            return new MegaCrypterInfo(name, size, key, unlock, Get(result, "expire"));
        }
        catch
        {
            if (key != null) Array.Clear(key, 0, key.Length);
            if (unlock != null) Array.Clear(unlock, 0, unlock.Length);
            throw;
        }
    }

    private static Dictionary<string, object> ReadSavedMegaCrypterInfo(Uri source, DownloadFile saved)
    {
        string value = SavedAccount.ReadProtectedValue(saved?.ProtectedMegaCrypterInfo);
        if (string.IsNullOrEmpty(value)) return null;
        var info = Parse(value);
        return Uri.TryCreate(Get(info, "address"), UriKind.Absolute, out var address) &&
            SameMegaCrypterLink(address, source) ? info : null;
    }

    private static byte[] ReadSavedMegaCrypterUnlock(Uri source, DownloadFile saved) =>
        MegaPublicLink.Decode(Get(ReadSavedMegaCrypterInfo(source, saved), "unlock")) is { Length: 32 } key ? key : null;

    private static MegaCrypterInfo ReadExpiredMegaCrypter(Uri source, DownloadFile saved)
    {
        if (saved?.Size is not long size || saved.HasEstimatedSize) return null;
        var snapshot = ReadSavedMegaCrypterInfo(source, saved);
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        bool hasOriginal = SameMegaCrypterLink(saved.Url, source) ||
            ReadSavedMegaCrypterAddresses(saved).Any(original => SameMegaCrypterLink(original, source));
        string ReadField(string name)
        {
            if (snapshot != null) return Get(snapshot, name);
            if (!hasOriginal) return null;
            var values = ReadSavedCrawlerValues(descriptor, properties, name).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            return values.Length == 1 ? values[0] : null;
        }
        string expiration = ReadField("expire");
        string encodedKey = ReadField("key");
        if (expiration?.Split('#') is not { Length: 2 } parts || parts[1].Length == 0 ||
            MegaPublicLink.Decode(encodedKey) is not { Length: 32 } key) return null;
        return new MegaCrypterInfo(saved.Name, size, key,
            snapshot == null ? null : ReadSavedMegaCrypterUnlock(source, saved), expiration);
    }

    private static byte[] OpenMegaCrypterField(string text, byte[] key, byte[] iv, PaddingMode padding = PaddingMode.PKCS7)
    {
        byte[] bytes = MegaPublicLink.Decode(text);
        if (bytes == null || bytes.Length == 0 || bytes.Length % 16 != 0)
            throw new InvalidDataException("MegaCrypter returned an invalid encrypted field.");
        using var aes = Aes.Create();
        aes.Padding = padding;
        using var decrypt = aes.CreateDecryptor(key, iv);
        return decrypt.TransformFinalBlock(bytes, 0, bytes.Length);
    }

    private static string ReadMegaCrypterText(string text, byte[] key, byte[] iv)
    {
        var bytes = OpenMegaCrypterField(text, key, iv);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    private static bool MegaCrypterPasswordMatches(string verifier, byte[] key, byte[] iv)
    {
        try
        {
            PaddingMode padding = MegaPublicLink.Decode(verifier)?.Length == 32 ? PaddingMode.None : PaddingMode.PKCS7;
            var actual = OpenMegaCrypterField(verifier, key, iv, padding);
            try { return actual.Length == key.Length && MegaFixedTimeEquals(key, actual); }
            finally { Array.Clear(actual, 0, actual.Length); }
        }
        catch (CryptographicException) { return false; }
    }

    private async Task<Package> DiscoverMegaCrypter(Uri source, string destination, CancellationToken token, DownloadFile saved = null)
    {
        if (!IsMegaCrypter(source)) return null;
        var address = JPublicAddress(source);
        var info = await ReadMegaCrypter(address, token, saved);
        try
        {
            var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(info.Name) };
            AddEGalleryFile(package, address, package.Name, info.Size);
            package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 10);
            package.Files[0].ProtectedMegaCrypterInfo = SavedAccount.ProtectValue(new JavaScriptSerializer().Serialize(new
            {
                address = address.AbsoluteUri, key = MegaPublicLink.Encode(info.Key), expire = info.Expiration,
                unlock = info.Unlock == null ? null : MegaPublicLink.Encode(info.Unlock)
            }));
            return package;
        }
        finally { info.Clear(); }
    }

    internal async Task<(DownloadFile File, MegaPublicLink Key)> ResolveMegaCrypterDownload(DownloadFile file, CancellationToken token)
    {
        if (!IsMegaCrypter(file.Url)) throw new InvalidDataException("The saved MegaCrypter link is invalid.");
        var info = await ReadMegaCrypter(file.Url, token, file);
        try
        {
            if (file.Size.HasValue && file.Size.Value != info.Size) throw new InvalidDataException("The MegaCrypter file size changed.");
            var origin = new Uri("https://" + file.Url.Host + "/");
            var fields = new Dictionary<string, object> { ["m"] = "dl", ["link"] = MegaCrypterLinkId(file.Url), ["ssl"] = true };
            if (info.Expiration?.Split('#') is { Length: 2 } expiration && expiration[1].Length > 0)
                fields["noexpire"] = expiration[1];
            var result = await PostKFileJson(origin, "api", fields, token);
            string url = Get(result, "url");
            if (info.Unlock != null)
            {
                if (MegaPublicLink.Decode(Get(result, "pass")) is not { Length: 16 } iv)
                    throw new IOException("MegaCrypter did not return the encrypted download address.");
                url = ReadMegaCrypterText(url, info.Unlock, iv);
            }
            var delivery = ReadMegaContentAddress(url);
            var prepared = new DownloadFile { Name = file.Name, Url = delivery, Size = info.Size, Category = file.Category, HttpPolicy = file.HttpPolicy };
            return (prepared, MegaPublicLink.FromExternalKey(file.Url.AbsoluteUri, info.Key));
        }
        finally { info.Clear(); }
    }
}
