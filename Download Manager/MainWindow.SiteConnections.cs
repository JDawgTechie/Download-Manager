using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DownloadManager;

public partial class MainWindow
{
    private const string NoSiteProfiles = "No profiles";
    private ComboBoxItem siteProfileDivider;
    private bool loadingSiteProfile;

    private void InitializeSiteConnectionSettings()
    {
        SiteSimultaneousDownloadsSlider.Maximum = AppSettings.MaximumSimultaneousDownloads;
        SiteChunksPerDownloadSlider.Maximum = AppSettings.MaximumChunksPerDownload;
        DragCompletedEventHandler saveSiteLimits = (_, _) => ApplySiteConnectionLimits();
        SiteSimultaneousDownloadsSlider.AddHandler(Thumb.DragCompletedEvent, saveSiteLimits);
        SiteChunksPerDownloadSlider.AddHandler(Thumb.DragCompletedEvent, saveSiteLimits);

        siteProfileDivider = new ComboBoxItem
        {
            IsEnabled = false,
            Focusable = false,
            Template = (ControlTemplate)SiteProfiles.FindResource("SiteProfileDivider")
        };
        RefreshSiteProfileOrder();
    }

    private SiteConnectionProfile SelectedSiteProfile() =>
        SiteProfiles?.SelectedItem is string site && settings.SiteConnectionProfiles.TryGetValue(site, out var profile) ? profile : null;

    private void SiteProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedSiteProfile() is not { } profile) return;
        loadingSiteProfile = true;
        try
        {
            var limits = profile.Limits.Validated();
            SiteSimultaneousDownloadsSlider.Value = limits.SimultaneousDownloads;
            SiteChunksPerDownloadSlider.Value = limits.ChunksPerDownload;
            ShowSuccessfulSiteConnections(profile);
        }
        finally { loadingSiteProfile = false; }
    }

    private void SiteConnectionLimitChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (transfers != null && Mouse.Captured is not Thumb { IsDragging: true }) ApplySiteConnectionLimits();
    }

    private void ApplySiteConnectionLimits()
    {
        if (loadingSiteProfile || SelectedSiteProfile() is not { } profile) return;
        var limits = new ConnectionLimits((int)SiteSimultaneousDownloadsSlider.Value, (int)SiteChunksPerDownloadSlider.Value);
        if (profile.Limits == limits) return;
        profile.Limits = limits;
        SaveSettings();
        transfers.ConnectionLimitsChanged();
    }

    private void UpdateQueuedSiteProfiles(Package package, bool selectSiteProfile = false)
    {
        bool registered = settings.RegisterSiteConnectionProfiles(package);
        string preferredSite = selectSiteProfile
            ? package.Files.Select(file => Transfers.ProfileSiteFor(package, file)).FirstOrDefault(site => site != null)
            : null;
        if (registered || preferredSite != null || SiteProfiles.IsDropDownOpen)
            RefreshSiteProfileOrder(preferredSite);
        if (registered) SaveSettings();
    }

    private void RecordSiteDownload(string site, IReadOnlyList<ConnectionLimits> observed)
    {
        if (!settings.SiteConnectionProfiles.TryGetValue(site, out var profile)) return;
        bool changed = false;
        var successful = profile.SuccessfulCombinations ??= new();
        foreach (var combination in observed)
            changed |= ConnectionLimits.Remember(successful, combination);
        if (!changed) return;

        if (ReferenceEquals(profile, SelectedSiteProfile())) ShowSuccessfulSiteConnections(profile);
        SaveSettings();
    }

    private void SiteProfilesOpened(object sender, EventArgs e) => RefreshSiteProfileOrder();

    private void RefreshOpenSiteProfiles()
    {
        if (SiteProfiles.IsDropDownOpen) RefreshSiteProfileOrder();
    }

    private void RefreshSiteProfileOrder(string preferredSite = null)
    {
        var queuedSites = packages.SelectMany(package => package.Files
            .Where(file => file.State != TransferState.Complete)
            .Select(file => Transfers.ProfileSiteFor(package, file))).ToHashSet(StringComparer.Ordinal);
        var profiles = settings.SiteConnectionProfiles.Keys.OrderBy(site => site, StringComparer.OrdinalIgnoreCase).ToArray();
        var inQueue = profiles.Where(queuedSites.Contains).ToArray();
        var outsideQueue = profiles.Where(site => !queuedSites.Contains(site)).ToArray();

        var items = new List<object>();
        items.AddRange(inQueue);
        if (inQueue.Length > 0 && outsideQueue.Length > 0) items.Add(siteProfileDivider);
        items.AddRange(outsideQueue);
        if (items.Count == 0) items.Add(NoSiteProfiles);
        string selected = preferredSite ?? SiteProfiles.SelectedItem as string;
        if (!items.SequenceEqual(SiteProfiles.Items.Cast<object>()))
        {
            SiteProfiles.Items.Clear();
            foreach (var item in items)
                SiteProfiles.Items.Add(item);
            SiteProfileControls.IsEnabled = profiles.Length > 0;
        }
        if (selected != null && SiteProfiles.Items.Contains(selected))
            SiteProfiles.SelectedItem = selected;
        else SiteProfiles.SelectedIndex = 0;
    }

    private void ShowSuccessfulSiteConnections(SiteConnectionProfile profile)
    {
        var successful = profile.SuccessfulCombinations;
        SiteConnectionHistory.Text = successful?.Count > 0
            ? "Peak overlap on completed downloads · " + string.Join("  •  ", successful
                .OrderByDescending(pair => pair.SimultaneousDownloads)
                .Select(pair => $"{pair.SimultaneousDownloads} {(pair.SimultaneousDownloads == 1 ? "file" : "files")} × " +
                    $"{pair.ChunksPerDownload} {(pair.ChunksPerDownload == 1 ? "chunk" : "chunks")}"))
            : "No connection measurements recorded";
        SiteConnectionHistory.Visibility = Visibility.Visible;
    }
}
