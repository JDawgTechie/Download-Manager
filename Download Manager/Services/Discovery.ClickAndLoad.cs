using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex CnlKeyFunction = new(
        @"\A\s*function\s+f\s*\(\s*\)\s*\{\s*return[ \t]+(?<expression>.*?)\s*;?\s*\}\s*;?\s*\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex CnlKeyFragment = new(
        """\G[ \t]*(?<quote>["'])(?<value>(?:[a-fA-F0-9]|\\x[a-fA-F0-9]{2}|\\u00[a-fA-F0-9]{2})+)\k<quote>[ \t]*""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex CnlBase64Key = new(
        """\A(?:window\.)?atob\([ \t]*(?<quote>["'])(?<value>[A-Za-z0-9+/=]{40,44})\k<quote>[ \t]*\)\z""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex CnlKeyEscape = new(
        @"\\(?:x|u00)(?<hex>[a-fA-F0-9]{2})",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BundleUrls = new("""https?://[^\s<>"'\u0000]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private const int MaximumCnlPayload = 512 * 1024;

    internal static bool IsCnlLocation(Uri address) => address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        address.Host is ("jdownloader.org" or "www.jdownloader.org") &&
        (address.Scheme == "cnl" || IsWeb(address) && address.AbsolutePath.StartsWith("/cnl/", StringComparison.Ordinal));

    private static Uri[] ReadCnlLinks(Uri source)
    {
        string path = source.AbsolutePath.TrimStart('/');
        if (source.Scheme != "cnl") path = path.Substring("cnl/".Length);
        string wrapper = Uri.UnescapeDataString(path);
        if (wrapper.Length == 0 || wrapper.Length > MaximumCnlPayload)
            throw new InvalidDataException("The Click'n'Load packet is empty or exceeds the supported size.");
        var links = DecodeCnlWrapper(wrapper);
        return links.Length == 0 && path.EndsWith("/", StringComparison.Ordinal)
            ? DecodeCnlWrapper(Uri.UnescapeDataString(path.Substring(0, path.Length - 1))) : links;
    }

    private static Uri[] DecodeCnlWrapper(string wrapper)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string body = Encoding.UTF8.GetString(DecodeBundleBase64(wrapper));
            foreach (string row in body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = row.IndexOf('=');
                if (equals <= 0) continue;
                string name = row.Substring(0, equals).ToLowerInvariant();
                if (name is "k" or "jk" or "crypted")
                    fields[name] = Encoding.UTF8.GetString(DecodeBundleBase64(row.Substring(equals + 1)));
            }
        }
        catch (FormatException)
        {
            return Array.Empty<Uri>();
        }
        fields.TryGetValue("k", out var key);
        fields.TryGetValue("jk", out var function);
        fields.TryGetValue("crypted", out var encrypted);
        return DecodeCnlLinks(encrypted, key, function);
    }

    private static byte[] DecodeBundleBase64(string value)
    {
        string standard = value.Trim().Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(standard.PadRight((standard.Length + 3) / 4 * 4, '='));
    }

    private static Uri[] DecodeCnlLinks(string encrypted, string key, string function)
    {
        if (key == null && function != null) key = ReadCnlKey(function);
        if (key is not { Length: 32 } || !key.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(encrypted) || encrypted.Length > MaximumCnlPayload)
            return Array.Empty<Uri>();
        try
        {
            var bytes = DecodeBundleBase64(encrypted);
            if (bytes.Length == 0 || bytes.Length % 16 != 0) return Array.Empty<Uri>();
            byte[] hex = Enumerable.Range(0, 16).Select(index => Convert.ToByte(key.Substring(index * 2, 2), 16)).ToArray();
            using var algorithm = Aes.Create();
            algorithm.Mode = CipherMode.CBC;
            algorithm.Padding = PaddingMode.None;
            using var decryptor = algorithm.CreateDecryptor(hex, hex);
            string links = new UTF8Encoding(false, true).GetString(decryptor.TransformFinalBlock(bytes, 0, bytes.Length)).TrimEnd('\0');
            return BundleUrls.Matches(WebUtility.HtmlDecode(links)).Cast<Match>()
                .Select(match => Uri.TryCreate(match.Value, UriKind.Absolute, out var address) ? address : null)
                .Where(IsDebridPublicLink).Distinct().ToArray();
        }
        catch (Exception error) when (error is FormatException or CryptographicException or DecoderFallbackException)
        {
            return Array.Empty<Uri>();
        }
    }

    private static string ReadCnlKey(string function)
    {
        if (function.Length > 1024) return null;
        string expression = CnlKeyFunction.Match(function).Groups["expression"].Value;
        if (expression.Length == 0) return null;
        var encoded = CnlBase64Key.Match(expression);
        if (encoded.Success)
        {
            try { return Encoding.ASCII.GetString(DecodeBundleBase64(encoded.Groups["value"].Value)); }
            catch (FormatException) { return null; }
        }
        var result = new StringBuilder(32);
        int offset = 0;
        void SkipSpaces()
        {
            while (offset < expression.Length && expression[offset] is ' ' or '\t') offset++;
        }
        bool ReadExpression(int depth)
        {
            if (depth > 16) return false;
            while (true)
            {
                SkipSpaces();
                if (offset >= expression.Length) return false;
                if (expression[offset] == '(')
                {
                    offset++;
                    if (!ReadExpression(depth + 1) || offset >= expression.Length || expression[offset++] != ')') return false;
                }
                else
                {
                    var fragment = CnlKeyFragment.Match(expression, offset);
                    if (!fragment.Success) return false;
                    result.Append(CnlKeyEscape.Replace(fragment.Groups["value"].Value,
                        match => ((char)Convert.ToByte(match.Groups["hex"].Value, 16)).ToString()));
                    if (result.Length > 32) return false;
                    offset = fragment.Index + fragment.Length;
                }
                SkipSpaces();
                if (offset == expression.Length || expression[offset] != '+') return true;
                offset++;
            }
        }
        return ReadExpression(0) && offset == expression.Length ? result.ToString() : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverBundleTargets(IEnumerable<Uri> addresses, string destination, CancellationToken token)
    {
        var packages = new List<Package>();
        foreach (var address in addresses.Where(IsDebridPublicLink).Distinct())
        {
            token.ThrowIfCancellationRequested();
            try { packages.AddRange(await DiscoverPackagesCore(address, destination, null, null, token, expandModSources: false)); }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or TimeoutException or InvalidDataException) { }
        }
        return packages;
    }

    private async Task<IReadOnlyList<Package>> DiscoverCnl(Uri source, string destination, CancellationToken token)
    {
        var links = ReadCnlLinks(source);
        if (links.Length == 0) throw new InvalidDataException("The Click'n'Load packet did not contain valid links and a supported key expression.");
        var packages = await DiscoverBundleTargets(links, destination, token);
        if (packages.Count == 0) throw new InvalidDataException("No downloadable files were found in the Click'n'Load packet.");
        return packages;
    }
}
