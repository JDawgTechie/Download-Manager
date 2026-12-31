using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

public sealed class SavedAccount
{
    public bool Enabled { get; set; } = true;
    public string Provider { get; set; }
    public string Name { get; set; }
    public string ProtectedSecret { get; set; }
    public string ProtectedRealDebridAuthorization { get; set; }
    public string ProtectedPutIoToken { get; set; }
    public string ProtectedGoProToken { get; set; }
    public string ProtectedDdownloadKey { get; set; }
    public string ProtectedAbbyWintersSession { get; set; }
    public string ProtectedAbstreamKey { get; set; }
    public string ProtectedAdultEmpireSession { get; set; }
    public string ProtectedPortalSession { get; set; }
    public string ProtectedCboxeraToken { get; set; }
    public string DriveIndexHost { get; set; }
    public string ProtectedWorldDebridPartnerKey { get; set; }
    public string Status { get; set; }
    public string CheckError { get; set; }
    public string NewsServiceUsername { get; set; }
    public string ProtectedNewsServicePassword { get; set; }
    public string NewsHost { get; set; }
    public int NewsPort { get; set; }
    public bool NewsPlaintext { get; set; }
    public UsenetServerSettings NewsSettings { get; set; } = new();
    public ArchiveOrgSettings ArchiveOptions { get; set; }
    internal bool IsChecking { get; set; }
    internal string EngineStatus { get; set; }
    internal long? EngineTraffic { get; set; }
    internal bool EngineUnlimitedTraffic { get; set; }
    internal (string Value, DateTimeOffset Expires) PortalLoginSession { get; set; }

    private bool IsConnectedArchiveAccount => Provider == "archive.org" && Status == "Connected";

    [ScriptIgnore]
    public string DisplayStatus => IsConnectedArchiveAccount ? "Connected · Free account"
        : Status == "Connected" && !string.IsNullOrWhiteSpace(EngineStatus) ? $"Connected · {EngineStatus}" : Status;

    [ScriptIgnore]
    public string DownloadTraffic => IsConnectedArchiveAccount || Status == "Connected" && EngineUnlimitedTraffic ? "Unlimited"
        : Status == "Connected" && EngineTraffic is long bytes ? Display.Bytes(bytes) : "—";

    internal string Secret() => ReadProtectedValue(ProtectedSecret);

    internal void SaveSecret(string secret) => ProtectedSecret = ProtectValue(secret);

    internal static string ReadProtectedValue(string value) => string.IsNullOrEmpty(value) ? "" :
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));

    internal static string ProtectValue(string value) => Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
}

public sealed class AppSettings
{
    internal const int MaximumSimultaneousDownloads = 20;
    internal const int MaximumChunksPerDownload = 20;
    private const int MaximumFolderHistory = 30;
    private static readonly string SettingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Download Manager", "settings.json");
    public string Destination { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public List<string> History { get; set; } = new();
    public List<SavedAccount> Accounts { get; set; } = new();
    public ArchiveOrgSettings ArchiveOrg { get; set; }
    public Dictionary<string, bool> FileTypePreferences { get; set; } = new();
    public Dictionary<string, SiteConnectionProfile> SiteConnectionProfiles { get; set; } = new();
    public double AccountsGridHeight { get; set; }
    public double AccountDialogWidth { get; set; }
    public double AccountDialogHeight { get; set; }
    public double AccountPickerWidth { get; set; }
    public double AccountPickerHeight { get; set; }
    public int ChartUpdatesPerSecond { get; set; } = 15;
    public int ChartHistorySeconds { get; set; } = 45;
    public ChartWindowPlacement ChartHistoryPlacement { get; set; }
    public bool Light { get; set; }
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
    public double LinksWidth { get; set; }
    public double PropertiesHeight { get; set; }
    public double TypesWidth { get; set; }
    public double DownloadNameColumnWidth { get; set; }
    public Dictionary<string, double> DownloadGridColumnWidths { get; set; } = new();
    public string DownloadGridSortColumn { get; set; } = nameof(DownloadRow.Name);
    public Dictionary<string, bool> DownloadGridSortDescending { get; set; } = new();
    public sealed class ChartWindowPlacement
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Maximized { get; set; }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = new JavaScriptSerializer().Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
                foreach (var account in settings.Accounts.Where(account => account.Provider == "archive.org"))
                    account.ArchiveOptions ??= settings.ArchiveOrg?.Copy() ?? new ArchiveOrgSettings();
                foreach (var account in settings.Accounts.Where(account => Discovery.IsPaidCaptchaService(account.Provider)))
                {
                    account.Enabled = false;
                    account.Status = "Service removed";
                }
                settings.ArchiveOrg = null;
                settings.History ??= new List<string>();
                settings.SiteConnectionProfiles ??= new Dictionary<string, SiteConnectionProfile>();
                foreach (string site in settings.SiteConnectionProfiles.Where(entry => entry.Value == null).Select(entry => entry.Key).ToArray())
                    settings.SiteConnectionProfiles.Remove(site);
                settings.TrimFolderHistory();
                return settings;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { }
        return new();
    }

    internal ConnectionLimits ConnectionLimitsFor(string site) =>
        site != null && SiteConnectionProfiles.TryGetValue(site, out var profile) ? profile.Limits.Validated() :
            ConnectionLimits.Initial;

    internal bool RegisterSiteConnectionProfiles(Package package)
    {
        bool added = false;
        foreach (var file in package.Files)
        {
            if (file.State == TransferState.Complete || Transfers.ProfileSiteFor(package, file) is not { } site ||
                SiteConnectionProfiles.ContainsKey(site)) continue;
            SiteConnectionProfiles.Add(site, new SiteConnectionProfile());
            added = true;
        }
        return added;
    }

    internal bool IncludesFileType(FileCategory category) =>
        FileTypePreferences?.TryGetValue(category.ToString(), out bool included) == true ? included : category != FileCategory.SiteMetadata;

    internal void SetFileTypePreference(FileCategory category, bool included) =>
        (FileTypePreferences ??= new Dictionary<string, bool>())[category.ToString()] = included;

    public void Remember(string path)
    {
        History.RemoveAll(x => string.Equals(path, x, StringComparison.OrdinalIgnoreCase));
        History.Insert(0, path);
        TrimFolderHistory();
    }

    private void TrimFolderHistory()
    {
        if (History.Count > MaximumFolderHistory)
            History.RemoveRange(MaximumFolderHistory, History.Count - MaximumFolderHistory);
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
        string temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(this));
        if (File.Exists(SettingsPath)) File.Replace(temporary, SettingsPath, null);
        else File.Move(temporary, SettingsPath);
    }
}
