using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string BatoEnded = "The original Bato.to service closed. This saved manga or chapter link is no longer available there.";
    private static readonly HashSet<string> BatoHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bato.to", "battwo.com", "batotoo.com", "dto.to", "hto.to", "mangatoto.to", "mto.to", "wto.to",
        "comiko.net", "batocomic.com", "batocomic.net", "batocomic.org", "comiko.org", "mangatoto.com",
        "mangatoto.net", "mangatoto.org", "readtoto.com", "readtoto.net", "readtoto.org", "xbato.com", "xbato.net",
        "xbato.org", "zbato.com", "zbato.net", "zbato.org", "ato.to", "bato.ac", "bato.bz", "bato.cc", "bato.cx",
        "bato.day", "bato.id", "bato.pw", "bato.red", "bato.run", "bato.sh", "bato.vc", "batoto.in", "batoto.tv",
        "batotwo.com", "batpub.com", "batread.com", "jto.to", "kuku.to", "lto.to", "nto.to", "okok.to", "ruru.to",
        "vba.to", "vto.to", "wba.to", "xba.to", "xdxd.to", "xto.to", "yba.to", "yto.to", "zba.to"
    };
    private static readonly Regex BatoPath = new(
        @"\A/(?:series|chapter|title)/[0-9]+(?:[-/][^?#]*)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsRetiredBato(Uri address) =>
        address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } && IsWeb(address) &&
        BatoHosts.Contains(address.Host.StartsWith("www.", StringComparison.Ordinal) ? address.Host.Substring(4) : address.Host) &&
        BatoPath.IsMatch(address.AbsolutePath);
}
