using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly UTF8Encoding StrictContainerText = new(false, true);
    internal Func<string, CancellationToken, Task<string>> RequestDlcContentKey { get; set; }
    private static readonly string[] CcfFormatKeys =
    {
        "026900E977C6402442B661329CFE62D6ED21BDEB0CD6321318A8EDC7BC5A6C86:8CE1173EBAD76E08584B94573926231E",
        "171BF8E34C3D0C0C2693FDD2B080423A5B98F4D028A0AF4D82A385D837A8F95F:9FE95FFF7CA4FC0FCEF25E4F7444AE67",
        "5F679C00548737E120E6518A981BD0BA11AF5C719E97502983AD6AA38ED721C3:E3D153AD609EF7358D66684180C7331A",
        "64E9E143CE4634DA5CD99B0CBFA3002A9A3765E10CB19CFF906DB6A68F95B398:E0FEABE3F4B13E6F05F4A5A35B7FBDC8",
        "FFC9122B34FAE1043087DCA5FAAAAB109414049A6AD2F9F161C7576BE464E48A:B506B639984C9285ADFAC5B42BAE6F47"
    };
    private static readonly Regex FtpUnixFolder = new(@"\Ad\S{9}[+@.]?\s+[0-9]+\s+\S+\s+\S+\s+[0-9]+\s+\S+\s+[0-9]+\s+\S+\s(?<name>.+)\z");
    private static readonly Regex FtpDosFolder = new(@"\A\s*[0-9]{1,2}[-/][0-9]{1,2}[-/][0-9]{2,4}\s+[0-9]{1,2}:[0-9]{2}(?:\s*[AP]M)?\s+<DIR>\s+(?<name>.+)\z", RegexOptions.IgnoreCase);

    internal static bool TryParseLegacyContainerInput(string value, out Uri source)
    {
        source = null;
        int separator = value.IndexOf("://", StringComparison.Ordinal);
        if (separator < 0) return false;
        string scheme = value.Substring(0, separator).ToLowerInvariant();
        if (scheme is not ("ccf" or "rsdf" or "dlc")) return false;
        return Uri.TryCreate(scheme + ":" + value.Substring(separator + 3), UriKind.Absolute, out source) &&
            TryLegacyContainerSource(source, out _, out _);
    }

    private static bool TryLegacyContainerSource(Uri source, out Uri address, out string extension)
    {
        address = source;
        extension = null;
        if (source is not { IsAbsoluteUri: true }) return false;
        if (source.Scheme is "ccf" or "rsdf" or "dlc")
        {
            string target = source.OriginalString.Substring(source.Scheme.Length + 1);
            if (target.StartsWith("//", StringComparison.Ordinal)) target = target.Substring(2);
            if (target.IndexOf("://", StringComparison.Ordinal) < 0) target = "https://" + target;
            if (target.Length > 8192 || !Uri.TryCreate(target, UriKind.Absolute, out address) ||
                !IsDebridPublicLink(address)) return false;
            extension = "." + source.Scheme;
            return true;
        }
        extension = FileNames.Extension(source.AbsolutePath).ToLowerInvariant();
        return source.UserInfo.Length == 0 && (source.IsFile || IsDebridPublicLink(source)) &&
            extension is (".rsdf" or ".ccf" or ".sfdl" or ".dlc");
    }

    internal static bool IsNativeContainer(Uri source) => TryLegacyContainerSource(source, out _, out _);

    internal async Task<IReadOnlyList<Package>> DiscoverNativeContainer(Uri source, string destination, CancellationToken token)
    {
        if (!TryLegacyContainerSource(source, out var address, out string extension)) return null;
        byte[] bytes = await ReadNativeContainerBytes(address, token);
        string name = FileNames.Safe(Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(address.AbsolutePath)));
        if (extension == ".sfdl") return new[] { await ReadSfdl(bytes, source, destination, name, token) };
        if (extension == ".dlc") return await DiscoverDlc(bytes, source, name, destination, token);
        return await DiscoverContainerLinks(ReadNativeContainerLinks(bytes, extension), destination, token);
    }

    private async Task<byte[]> ReadNativeContainerBytes(Uri address, CancellationToken token)
    {
        const int limit = 8 * 1024 * 1024;
        if (address.IsFile)
        {
            using var input = new FileStream(address.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, true);
            return await ReadContainerBytes(input, limit, token);
        }
        using var response = await GetFollowing(address, token, (_, redirect) =>
        {
            if (!IsDebridPublicLink(redirect) || address.Scheme == "https" && redirect.Scheme != "https")
                throw new InvalidDataException("The container redirected to an invalid address.");
        });
        response.EnsureSuccessStatusCode();
        using var content = await response.Content.ReadAsStreamAsync();
        return await ReadContainerBytes(content, limit, token);
    }

    private static IReadOnlyList<Uri> ReadNativeContainerLinks(byte[] bytes, string extension)
    {
        try { return extension == ".rsdf" ? ReadRsdf(bytes) : ReadCcf(bytes); }
        catch (Exception error) when (error is FormatException or CryptographicException or DecoderFallbackException)
        {
            throw new InvalidDataException("The link container could not be decoded.", error);
        }
    }

    private async Task<DownloadFile> ResolveQueuedNativeContainer(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (saved.RequiresAccount || saved.FileAccount != null || saved.Size is not > 0 || saved.HasEstimatedSize ||
            !IsPublishedFileDelivery(saved.Url)) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var references = new[] { "URL", "url", "URL_CONTENT", "URL_ORIGIN", "URL_CONTAINER" }
            .SelectMany(key => new[] { Get(descriptor, key), Get(properties, key) })
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var address) ? address : null)
            .Prepend(source).Where(address => IsNativeContainer(address) && (!address.IsFile || address == source))
            .Select(address => TryLegacyContainerSource(address, out var url, out string extension) ? (url, extension) : default)
            .Distinct().Take(2).ToArray();
        if (references is not { Length: 1 } || references[0].extension is not (".ccf" or ".rsdf")) return null;
        var container = references[0].url;
        var links = ReadNativeContainerLinks(await ReadNativeContainerBytes(container, token), references[0].extension);
        if (!links.Contains(saved.Url)) return null;
        var package = await DiscoverHttpAttachment(container, saved.Url, destination, token,
            address => IsPublishedFileDelivery(address) && address.Host == saved.Url.Host,
            getOnUnsupportedHead: true, allowInline: true);
        var file = package?.Files.SingleOrDefault();
        if (file == null || !string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        file.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, file, ReadQueuedChecksum(saved));
    }

    private async Task<IReadOnlyList<Package>> DiscoverContainerLinks(IReadOnlyList<Uri> links, string destination, CancellationToken token)
    {
        if (links.Count == 0) throw new InvalidDataException("The link container has no supported links.");
        var packages = (await DiscoverBundleTargets(links, destination, token)).ToList();
        foreach (var ftp in links.Where(target => target.Scheme == "ftp"))
            packages.Add(await Discover(ftp, destination, null, token));
        return packages;
    }

    private sealed record DlcEntry(Uri Address, string Filename, long? Size, string Password);
    private sealed record DlcPackage(string Name, string Password, DlcEntry[] Entries);

    private async Task<IReadOnlyList<Package>> DiscoverDlc(byte[] bytes, Uri source, string name, string destination, CancellationToken token)
    {
        IReadOnlyList<DlcPackage> entries;
        try { entries = await ReadDlc(bytes, name, token); }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("The DLC container could not be decoded.", error);
        }
        var imported = new List<Package>();
        foreach (var entry in entries)
        {
            string password = entry.Password == null ? null : SavedAccount.ProtectValue(entry.Password);
            var discovered = new List<Package>();
            foreach (var item in entry.Entries)
            {
                var results = await DiscoverContainerLinks(new[] { item.Address }, destination, token);
                bool single = results.Count == 1 && results[0].Files.Count == 1;
                foreach (var package in results)
                {
                    if (single && item.Filename != null)
                    {
                        var file = package.Files[0];
                        if (string.Equals(FileNames.Extension(file.Name), FileNames.Extension(item.Filename), StringComparison.OrdinalIgnoreCase))
                            file.Name = item.Filename;
                    }
                    if (single && package.Files[0] is { Size: null } pending && item.Size is long size)
                    {
                        pending.Size = size;
                        pending.HasEstimatedSize = true;
                    }
                    foreach (var file in package.Files.Where(file => file.Category == FileCategory.Archives))
                        file.ProtectedArchivePassword ??= item.Password == null ? password : SavedAccount.ProtectValue(item.Password);
                }
                foreach (var package in results)
                {
                    if (package.Files.Any(file => file.HasPendingCloudTransfer))
                    {
                        package.Name = entry.Name ?? name;
                        imported.Add(package);
                    }
                    else discovered.Add(package);
                }
            }
            foreach (var group in discovered.Where(package => package.Files.Count != 0)
                .GroupBy(package => (package.Destination, package.Account, package.AccountState, package.AccountError)))
            {
                var package = new Package { Name = entry.Name ?? name, Source = source, Destination = group.Key.Destination,
                    Account = group.Key.Account };
                package.SetAccountStatus(group.Key.AccountState, group.Key.AccountError);
                foreach (var child in group)
                foreach (var file in child.Files)
                {
                    file.SourceOverride = child.SourceFor(file);
                    if (child.UseSubfolder && string.IsNullOrEmpty(file.DestinationOverride))
                        file.RelativeFolder = Path.Combine(FileNames.Safe(child.Name), file.RelativeFolder ?? "");
                    package.Files.Add(file);
                }
                imported.Add(package);
            }
        }
        if (imported.Count == 0) throw new InvalidDataException("No downloadable files were found in the DLC container.");
        return imported;
    }

    private async Task<IReadOnlyList<DlcPackage>> ReadDlc(byte[] bytes, string name, CancellationToken token)
    {
        if (RequestDlcContentKey == null)
            throw new InvalidDataException("Unlock the DLC with its owner-provided content key or paste an exported link list.");
        const int ticketLength = 88;
        string envelope = string.Concat(StrictContainerText.GetString(bytes).TrimStart('\uFEFF').Where(character => !char.IsWhiteSpace(character)));
        if (envelope.Length <= ticketLength) throw new InvalidDataException("The DLC container header is invalid.");
        byte[] encrypted = Convert.FromBase64String(envelope.Substring(0, envelope.Length - ticketLength));
        if (encrypted.Length == 0 || encrypted.Length % 16 != 0)
            throw new InvalidDataException("The DLC container payload is incomplete.");
        string supplied = await RequestDlcContentKey(name, token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(supplied))
            throw new InvalidDataException("A DLC content key is needed to open this file. You can also paste an exported link list.");
        if (!(supplied.Length == 16 && supplied.All(character => character is >= '!' and <= '~')) &&
            !(supplied.Length == 32 && supplied.All(Uri.IsHexDigit)))
            throw new InvalidDataException("Enter the 16-character DLC content key or its 32-digit hexadecimal form.");

        byte[] key = supplied.Length == 16 ? Encoding.ASCII.GetBytes(supplied) : ReadContainerHex(supplied);
        try
        {
            try { return ReadDlcLinks(encrypted, key, CipherMode.CBC); }
            catch (Exception error) when (error is FormatException or XmlException or CryptographicException or DecoderFallbackException or InvalidDataException)
            {
                return ReadDlcLinks(encrypted, key, CipherMode.ECB);
            }
        }
        catch (Exception error) when (error is FormatException or XmlException or CryptographicException or DecoderFallbackException)
        {
            throw new InvalidDataException("The supplied key could not unlock this DLC container.", error);
        }
        finally { Array.Clear(key, 0, key.Length); }
    }

    private static IReadOnlyList<DlcPackage> ReadDlcLinks(byte[] encrypted, byte[] key, CipherMode mode)
    {
        using var aes = Aes.Create();
        aes.Mode = mode;
        aes.Padding = PaddingMode.None;
        using var decryptor = aes.CreateDecryptor(key, mode == CipherMode.CBC ? key : null);
        byte[] plain = decryptor.TransformFinalBlock(encrypted, 0, encrypted.Length);
        byte[] xmlBytes = null;
        try
        {
            int length = plain.Length;
            int padding = plain[length - 1];
            if (padding is >= 1 and <= 16 && plain.Skip(length - padding).All(value => value == padding)) length -= padding;
            while (length > 0 && plain[length - 1] == 0) length--;
            xmlBytes = Convert.FromBase64String(StrictContainerText.GetString(plain, 0, length).TrimStart('\uFEFF'));
            string xml = StrictContainerText.GetString(xmlBytes).TrimStart('\uFEFF').Trim();
            if (mode == CipherMode.ECB && (xml.StartsWith("<header", StringComparison.Ordinal) ||
                xml.StartsWith("<content", StringComparison.Ordinal))) xml = "<dlc>" + xml + "</dlc>";
            using var input = new StringReader(xml);
            using var reader = XmlReader.Create(input, ContainerXmlSettings());
            var root = XDocument.Load(reader).Root;
            if (root?.Name != "dlc" || root.Element("content") is not { } content)
                throw new InvalidDataException("The unlocked DLC does not contain a link list.");
            var generator = root.Element("header")?.Element("generator");
            bool plaintextFields = DecodeDlcField(generator?.Element("app")?.Value) == "jDownloader" &&
                double.TryParse(DecodeDlcField(generator?.Element("version")?.Value), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double version) && version < 654;
            string Field(string value) => plaintextFields ? value : DecodeDlcField(value);
            int remaining = 10000;
            var packages = new List<DlcPackage>();
            foreach (var package in content.Elements("package"))
            {
                var links = package.Elements("file").SelectMany(file => file.Elements("url").Select(url => new DlcEntry(
                    ReadDlcAddress(Field(url.Value), allowExtraEncoding: !plaintextFields),
                    ReadDlcName(Field(file.Element("filename")?.Value)),
                    long.TryParse(Field(file.Element("size")?.Value), NumberStyles.None, CultureInfo.InvariantCulture, out long size) &&
                        size > 0 ? size : null,
                    ReadDlcArchivePassword(Field(file.Element("password")?.Value)))))
                    .Where(entry => IsPublicBundleTarget(entry.Address)).GroupBy(entry => entry.Address)
                    .Select(group => group.First()).Take(remaining).ToArray();
                if (links.Length == 0) continue;
                packages.Add(new DlcPackage(ReadDlcName(Field(package.Attribute("name")?.Value)),
                    ReadDlcArchivePassword(Field(package.Attribute("passwords")?.Value)), links));
                remaining -= links.Length;
                if (remaining == 0) break;
            }
            return packages;
        }
        finally
        {
            Array.Clear(plain, 0, plain.Length);
            if (xmlBytes != null) Array.Clear(xmlBytes, 0, xmlBytes.Length);
        }
    }

    private static Uri ReadDlcAddress(string value, bool allowExtraEncoding)
    {
        if (Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var address) && IsPublicBundleTarget(address)) return address;
        return allowExtraEncoding && Uri.TryCreate(DecodeDlcField(value)?.Trim(), UriKind.Absolute, out address) &&
            IsPublicBundleTarget(address) ? address : null;
    }

    private static string DecodeDlcField(string field)
    {
        if (field is not { Length: > 0 and <= 32768 }) return null;
        try { return StrictContainerText.GetString(Convert.FromBase64String(field)); }
        catch (Exception error) when (error is FormatException or DecoderFallbackException) { return null; }
    }

    private static string ReadDlcName(string field)
    {
        string name = field?.Trim();
        return name is { Length: > 0 and <= 220 } && !name.Equals("n.A.", StringComparison.OrdinalIgnoreCase) ? FileNames.Safe(name) : null;
    }

    private static string ReadDlcArchivePassword(string field)
    {
        string password = field;
        if (string.IsNullOrWhiteSpace(password)) return null;
        var list = Regex.Match(password, """\A\s*\{\s*"(?<values>.*)"\s*\}\s*\z""");
        if (list.Success)
        {
            var values = Regex.Split(list.Groups["values"].Value, "\"\\s*,\\s*\"").Distinct().Take(2).ToArray();
            password = values.Length == 1 ? values[0] : null;
        }
        return password is { Length: > 0 and <= 256 } && !password.Any(char.IsControl) ? password : null;
    }

    private static async Task<byte[]> ReadContainerBytes(Stream input, int limit, CancellationToken token)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[32768];
        using var cancel = token.Register(input.Dispose);
        try
        {
            for (int read; (read = await input.ReadAsync(buffer, 0, buffer.Length, token)) != 0;)
            {
                if (bytes.Length + read > limit) throw new InvalidDataException("The link container exceeds the supported size.");
                bytes.Write(buffer, 0, read);
            }
        }
        catch (Exception error) when (token.IsCancellationRequested && error is ObjectDisposedException or IOException)
        {
            token.ThrowIfCancellationRequested();
            throw;
        }
        return bytes.ToArray();
    }

    private static IReadOnlyList<Uri> ReadRsdf(byte[] bytes)
    {
        string hex = string.Concat(Encoding.ASCII.GetString(bytes).Where(value => !char.IsWhiteSpace(value)));
        byte[] raw = ReadContainerHex(hex);
        byte[] key = ReadContainerHex("8C34172A9248BD1124667AE819152BDC3A21FB12ECEBEAE9");
        byte[] state = ReadContainerHex("A3D5A33CB95AC1F5CBDB1AD25CB0A7AA");
        var decoded = new StringBuilder();
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var block = aes.CreateEncryptor(key, new byte[16]);
        byte[] output = new byte[16];
        foreach (string encoded in Encoding.ASCII.GetString(raw).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var content = Convert.FromBase64String(encoded.Trim());
            for (int i = 0; i < content.Length; i++)
            {
                block.TransformBlock(state, 0, state.Length, output, 0);
                byte cipher = content[i];
                content[i] ^= output[0];
                Buffer.BlockCopy(state, 1, state, 0, 15);
                state[15] = cipher;
            }
            decoded.AppendLine(StrictContainerText.GetString(content));
        }
        return ContainerUrls(decoded.ToString().Replace("CCF:", "\n"));
    }

    private static IReadOnlyList<Uri> ReadCcf(byte[] bytes)
    {
        if (bytes.Length >= 11 && Encoding.ASCII.GetString(bytes, 0, 6) == "CCF3.0")
            return ReadCcf30(bytes);
        if (bytes.Length == 0 || bytes.Length % 16 != 0) return Array.Empty<Uri>();
        for (int index = 0; index < CcfFormatKeys.Length - 1; index++)
        {
            byte[] plain = UnwrapCcf(bytes, index);
            if (index == 3) plain = UnwrapCcf(UnwrapCcf(plain, 4), 3);
            string document;
            try { document = StrictContainerText.GetString(plain).Trim('\0', '\uFEFF', '\r', '\n', ' '); }
            catch (DecoderFallbackException) { continue; }
            if (document.StartsWith("<", StringComparison.Ordinal))
            {
                try
                {
                    using var input = new StringReader(document);
                    using var xml = XmlReader.Create(input, ContainerXmlSettings());
                    var links = ContainerUrls(string.Join("\n", XDocument.Load(xml).Descendants().Where(node => !node.HasElements).Select(node => node.Value)));
                    if (links.Count != 0) return links;
                }
                catch (XmlException) { }
            }
        }
        return Array.Empty<Uri>();

        byte[] UnwrapCcf(byte[] value, int index)
        {
            var format = CcfFormatKeys[index].Split(':');
            return ReadContainerCbc(value, ReadContainerHex(format[0]), ReadContainerHex(format[1]), PaddingMode.None);
        }
    }

    private static IReadOnlyList<Uri> ReadCcf30(byte[] bytes)
    {
        const int headerSize = 11;
        const int blockSize = 64;
        int payloadSize = bytes.Length - headerSize;
        int lastBlockSize = bytes[10];
        if (payloadSize < blockSize || payloadSize % blockSize != 0 || lastBlockSize > blockSize)
            throw new InvalidDataException("The CCF 3.0 block header is invalid.");
        uint state = (uint)bytes[6] | (uint)bytes[7] << 8 | (uint)bytes[8] << 16 | (uint)bytes[9] << 24;
        var decoded = new byte[payloadSize];
        Buffer.BlockCopy(bytes, headerSize, decoded, 0, payloadSize);
        for (int start = 0; start < decoded.Length; start += blockSize)
        {
            for (int round = 0; round < blockSize; round++)
            {
                bool odd = (state & 1) != 0;
                int count = (int)(state & 255) % (odd ? 12 : 9);
                state = RotateCcf30(state, count, odd);
                int index = (round & 1) == 0 ? round : (round % 8) * 8 + round / 8;
                decoded[start + index] ^= (byte)state;
            }
            for (int row = start; row < start + blockSize; row += 8)
            {
                for (int round = 0; round < 8; round++)
                {
                    if ((round & 1) == 0) decoded[row + round] ^= (byte)state;
                    else
                    {
                        for (int bit = 0; bit < 8; bit++)
                            decoded[row + bit] ^= (byte)((state >> bit & 1) << round);
                    }
                    bool odd = (state & 1) != 0;
                    state = RotateCcf30(state, (int)(state & (odd ? 12u : 9u)), odd);
                }
            }
        }
        string document = StrictContainerText.GetString(decoded, 0, payloadSize - blockSize + lastBlockSize)
            .Trim('\0', '\uFEFF', '\r', '\n', ' ');
        using var input = new StringReader(document);
        using var reader = XmlReader.Create(input, ContainerXmlSettings());
        XDocument xml;
        try { xml = XDocument.Load(reader); }
        catch (XmlException error) { throw new InvalidDataException("The CCF 3.0 document is invalid.", error); }
        return ContainerUrls(string.Join("\n", xml.Descendants().Where(node => node.Name.LocalName == "url").Select(node => node.Value)));
    }

    private static uint RotateCcf30(uint value, int count, bool right) => right
        ? (value >> count) | (value << (32 - count))
        : (value << count) | (value >> (32 - count));

    private static IReadOnlyList<Uri> ContainerUrls(string text) => BundleUrl.Matches(WebUtility.HtmlDecode(text)).Cast<Match>()
        .Select(match => Uri.TryCreate(match.Value, UriKind.Absolute, out var address) ? address : null)
        .Where(IsPublicBundleTarget).Distinct().Take(10000).ToArray();

    private static byte[] ReadContainerHex(string text)
    {
        if ((text.Length & 1) != 0) throw new FormatException();
        byte[] bytes = new byte[text.Length / 2];
        for (int index = 0; index < bytes.Length; index++)
            if (!byte.TryParse(text.Substring(index * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[index]))
                throw new FormatException();
        return bytes;
    }

    private static byte[] ReadContainerCbc(byte[] data, byte[] key, byte[] iv, PaddingMode padding)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = padding;
        using var cipher = aes.CreateDecryptor(key, iv);
        return cipher.TransformFinalBlock(data, 0, data.Length);
    }

    private static XmlReaderSettings ContainerXmlSettings() => new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024 };

    private async Task<Package> ReadSfdl(byte[] bytes, Uri source, string destination, string name, CancellationToken token)
    {
        using var input = new MemoryStream(bytes, false);
        using var xml = XmlReader.Create(input, ContainerXmlSettings());
        XDocument document;
        try { document = XDocument.Load(xml); }
        catch (XmlException error) { throw new InvalidDataException("The SFDL file is invalid.", error); }
        string Value(string tag) => document.Descendants().FirstOrDefault(node => node.Name.LocalName == tag)?.Value.Trim() ?? "";
        bool IsTrue(string tag) => bool.TryParse(Value(tag), out bool flag) && flag;
        bool encrypted = IsTrue("Encrypted");
        byte[] key = null;
        if (encrypted)
        {
            var match = Regex.Match(name, @"\{\{(?<value>.*?)\}\}$");
            string password = match.Success ? match.Groups["value"].Value : await ReadDropCollectionPassword(name, token);
            using var md5 = MD5.Create();
            key = md5.ComputeHash(Encoding.UTF8.GetBytes(password));
            if (match.Success) name = name.Substring(0, match.Index);
        }
        string Decode(string value)
        {
            if (!encrypted || value.Length == 0) return value;
            byte[] data = Convert.FromBase64String(value);
            if (data.Length < 32 || (data.Length & 15) != 0) throw new InvalidDataException("The encrypted SFDL document is invalid.");
            byte[] payload = ReadContainerCbc(data, key, data.Take(16).ToArray(), PaddingMode.PKCS7);
            return StrictContainerText.GetString(payload, 16, payload.Length - 16);
        }

        try
        {
            string host = Decode(Value("Host"));
            if (!IsNewsHost(host) || !int.TryParse(Value("Port"), out int port) || port is < 1 or > 65535)
                throw new InvalidDataException("The SFDL file did not specify a valid FTP server.");
            var baseUrl = new UriBuilder("ftp", host, port);
            if (IsTrue("AuthRequired"))
            {
                baseUrl.UserName = Uri.EscapeDataString(Decode(Value("Username")));
                baseUrl.Password = Uri.EscapeDataString(Decode(Value("Password")));
            }
            var origin = baseUrl.Uri;
            if (!source.IsFile && !IsDebridPublicLink(new UriBuilder(origin) { Scheme = "https", Port = -1, UserName = "", Password = "" }.Uri))
                throw new InvalidDataException("The remote SFDL container must refer to a public FTP server.");
            var package = new Package { Source = source, Destination = destination, Name = name };
            bool bulk = IsTrue("BulkFolderMode");
            string tag = bulk ? "BulkFolderPath" : "FileFullPath";
            foreach (var node in document.Descendants().Where(node => node.Name.LocalName == tag).Take(10000))
            {
                string path = Decode(node.Value.Trim());
                if (!path.StartsWith("/", StringComparison.Ordinal) || path.Any(char.IsControl) ||
                    path.Split('/').Any(component => component is "." or ".." || component.Contains('\\'))) continue;
                var address = new UriBuilder(origin)
                {
                    Path = string.Join("/", path.Split('/').Select(Uri.EscapeDataString)) +
                        (bulk && !path.EndsWith("/", StringComparison.Ordinal) ? "/" : "")
                }.Uri;
                if (bulk)
                    await ReadSfdlDirectory(package, address, token);
                else
                {
                    var size = node.Parent?.Elements().FirstOrDefault(item => item.Name.LocalName == "FileSize")?.Value;
                    AddEGalleryFile(package, address, size: long.TryParse(size, out long length) && length >= 0 ? length : (long?)null);
                }
            }
            if (package.Files.Count == 0) throw new InvalidDataException("The SFDL container did not contain downloadable files.");
            return package;
        }
        catch (Exception error) when (error is CryptographicException or FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("The SFDL password is incorrect or the container is damaged.", error);
        }
        finally { if (key != null) Array.Clear(key, 0, key.Length); }
    }

    private static async Task ReadSfdlDirectory(Package package, Uri root, CancellationToken token)
    {
        var queue = new Queue<(Uri Folder, string Relative)>();
        queue.Enqueue((root, null));
        var visited = new HashSet<Uri>();
        while (queue.Count > 0 && visited.Count < 500 && package.Files.Count < 20000)
        {
            var (folder, path) = queue.Dequeue();
            if (!visited.Add(folder)) continue;
            var request = Ftp(folder, WebRequestMethods.Ftp.ListDirectoryDetails);
            using var cancel = token.Register(request.Abort);
            using var response = (FtpWebResponse)await request.GetResponseAsync();
            using var listing = new StreamReader(response.GetResponseStream());
            for (int rows = 0; rows < 20000; rows++)
            {
                token.ThrowIfCancellationRequested();
                string line = await listing.ReadLineAsync();
                if (line == null) break;
                if (line.Length > 32768 || package.Files.Count >= 20000) break;
                var match = UnixFtpEntry.Match(line);
                if (!match.Success) match = DosFtpEntry.Match(line);
                bool directory = !match.Success;
                if (directory) match = FtpUnixFolder.Match(line);
                if (directory && !match.Success) match = FtpDosFolder.Match(line);
                if (!match.Success) continue;
                string name = match.Groups["name"].Value;
                if (name.Length == 0 || name is "." or ".." || name.Any(char.IsControl) || name.Contains('/') || name.Contains('\\')) continue;
                var address = new Uri(folder, Uri.EscapeDataString(name) + (directory ? "/" : ""));
                if (directory)
                    queue.Enqueue((address, path == null ? FileNames.Safe(name) : Path.Combine(path, FileNames.Safe(name))));
                else
                {
                    AddEGalleryFile(package, address, name, long.TryParse(match.Groups["size"].Value, out long size) ? size : (long?)null);
                    package.Files.Last().RelativeFolder = path;
                }
            }
        }
    }
}
