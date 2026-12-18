using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string AmazonDriveEnded = "Amazon discontinued Amazon Drive. This old share is no longer available through Amazon Drive.";
    private static readonly Regex AmazonDriveHost = new(
        @"\A(?:www\.)?amazon\.(?:com(?:\.au)?|co\.uk|ca|de|es|fr|it)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AmazonDriveSharePath = new(
        @"\A/(?:clouddrive|gp/drive)/share(?:/|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AmazonDriveQueuePath = new(@"\A/[0-9]+\z", RegexOptions.CultureInvariant);

    internal static bool IsRetiredAmazonDrive(Uri address) =>
        address is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } && IsWeb(address) &&
        (AmazonDriveHost.IsMatch(address.Host) && AmazonDriveSharePath.IsMatch(address.AbsolutePath) ||
            address.Host == "amazondecrypted.com" && AmazonDriveQueuePath.IsMatch(address.AbsolutePath));
}
