namespace DownloadManager;

internal sealed partial class Discovery
{
    internal static string RetiredDownloadMessage(Uri address)
    {
        if (address is not { IsAbsoluteUri: true }) return null;
        if (IsHost(address, "ceskatelevize.cz") &&
            (address.AbsolutePath.StartsWith("/ivysilani/", StringComparison.OrdinalIgnoreCase) ||
             address.AbsolutePath.StartsWith("/porady/", StringComparison.OrdinalIgnoreCase)))
            return "This Czech Television catalog is available for playback on its website.";
        if (IsHost(address, "adultdeepfakes.com") || IsHost(address, "cum.st"))
            return "This site’s download integration has been removed.";
        return null;
    }

    private static bool IsRetiredGoogleVideoPage(Uri address) => address is { IsAbsoluteUri: true } &&
        (address.Host is "video.google.com" or "www.video.google.com" or "video.google.de" or "www.video.google.de") &&
        address.AbsolutePath is "/videoplay" or "/googleplayer.swf";
}
