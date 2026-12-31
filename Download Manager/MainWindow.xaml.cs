using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DownloadManager;

public partial class MainWindow : Window
{
    private readonly AppSettings settings = AppSettings.Load();
    private readonly Discovery discovery = new();
    private readonly Transfers transfers;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<DownloadFile, (CancellationTokenSource Cancellation, TaskCompletionSource<bool> Completion)> crawlerRetries = new();
    private readonly HashSet<DownloadFile> removingDownloads = new();
    private readonly ObservableCollection<DownloadRow> rows = new();
    private readonly List<Package> packages = new();
    private readonly HashSet<string> queuedPackageIdentities = new(StringComparer.Ordinal);
    private readonly HashSet<string> removedDuringDiscovery = new(StringComparer.Ordinal);
    private readonly Dictionary<Package, HashSet<FileCategory>> excluded = new();
    private readonly Dictionary<DownloadFile, Package> session = new();
    private readonly Queue<(double Time, double Speed)> speedSamples = new();
    private readonly Queue<(double Time, long Bytes)> throughputSamples = new();
    private (double Time, long Bytes) throughputBaseline;
    private long sessionStartBytes;
    private double currentDownloadSpeed;
    private readonly List<(double Time, double Speed)> sessionSpeedHistory = new();
    private SessionHistoryWindow sessionHistoryWindow;
    private readonly Stopwatch sessionClock = new();
    private double chartSessionStartedAt;
    private double sessionPeakSpeed;
    private readonly DispatcherTimer timer;
    private readonly DispatcherTimer statisticsTimer;
    private readonly DispatcherTimer graphTimer;
    private DownloadRow editingRow;
    private bool updatingProperties;
    private bool rebuilding;
    private bool closingAfterStop;
    private bool closeAfterRemoval;
    private int discovering;
    private Size fileTypesContentSize;
    private double minimumWindowWidth;
    private double minimumWindowHeight;
    private double minimumPropertiesHeight;
    private TransferActivity shownActivity;
    private long activityVersion = -1;
    private bool activityPaneRequested;
    private sealed record LinkAccountOption(string Label, SavedAccount Account, bool Cloud = false);
    private enum ManifestAccountKind { LocalNzb, RemoteNzb, Torrent }
    private DateTimeOffset nextCloudCheck;
    private bool checkingCloudTransfers;

    public MainWindow()
    {
        InitializeComponent();
        if (DesignerProperties.GetIsInDesignMode(this)) return;
        discovery.RequestMegaCode = RequestMegaCode;
        discovery.ShowRealDebridAuthorization = (address, code, token) => ShowDebridAuthorization("Real-Debrid", "Device code", address, code, token);
        discovery.ShowAllDebridAuthorization = (address, code, token) => ShowDebridAuthorization("AllDebrid", "PIN", address, code, token);
        discovery.RequestFichierPassword = (name, token) => RequestSharePassword("1fichier", name, token);
        discovery.RequestAllDebridPassword = (name, token) => RequestSharePassword("AllDebrid", name, token);
        discovery.RequestStackPassword = (name, token) => RequestSharePassword("Stackstorage", name, token);
        discovery.RequestSproutPassword = (name, token) => RequestSharePassword("SproutVideo", name, token);
        discovery.RequestSendGbPassword = (name, token) => RequestSharePassword("SendGB", name, token);
        discovery.RequestSwissTransferPassword = (name, token) => RequestSharePassword("SwissTransfer", name, token);
        discovery.RequestBoxPassword = (name, token) => RequestSharePassword("box.com", name, token);
        discovery.RequestDropboxPassword = (name, token) => RequestSharePassword("Dropbox", name, token);
        discovery.RequestWeTransferPassword = (name, token) => RequestSharePassword("WeTransfer", name, token);
        discovery.RequestWorkuploadPassword = (name, token) => RequestSharePassword("Workupload", name, token);
        discovery.RequestPCloudPassword = (name, token) => RequestSharePassword("pCloud", name, token);
        discovery.RequestGoFilePassword = (name, token) => RequestSharePassword("GoFile", name, token);
        discovery.RequestSmashPassword = (name, token) => RequestSharePassword("Smash", name, token);
        discovery.RequestDropMeFilesPassword = (name, token) => RequestSharePassword("DropMeFiles", name, token);
        discovery.RequestAllsyncPassword = (name, token) => RequestSharePassword("Allsync", name, token);
        discovery.RequestOdrivePassword = (name, token) => RequestSharePassword("odrive", name, token);
        discovery.RequestPan123Password = (name, token) => RequestSharePassword("123pan", name, token);
        discovery.RequestBaiduPassword = (name, token) => RequestSharePassword("Baidu Netdisk", name, token);
        discovery.RequestPastePassword = (name, token) => RequestSharePassword("Paste", name, token);
        discovery.RequestDlcContentKey = (name, token) => RequestSharePassword("DLC", name, token, "Content key");
        discovery.RequestMegaDpPassword = (name, token) => RequestSharePassword("Mega DP", name, token);
        discovery.RequestOrangePassword = (name, token) => RequestSharePassword("Orangedox", name, token);
        discovery.RequestMegaLinkSecret = (password, token) => RequestSharePassword("MEGA", null, token,
            password ? "Share password" : "Decryption key");
        discovery.RequestDaddyPassword = (name, token) => RequestSharePassword("Link Protector", name, token);
        discovery.RequestCopyCasePassword = (name, token) => RequestSharePassword("CopyCase", name, token);
        discovery.RequestOneAndOnePin = (name, token) => RequestSharePassword("1&1 Cloud", name, token);
        discovery.RequestBrowserLink = RequestBrowserLink;
        discovery.AccountCredentialChanged = account => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (settings.Accounts.Contains(account)) SaveSettings();
        }));
        minimumWindowWidth = MinWidth;
        minimumWindowHeight = MinHeight;
        minimumPropertiesHeight = PropertiesRow.MinHeight;
        transfers = new Transfers(discovery, AccountFor, FilesInDownloadOrder, settings.ConnectionLimitsFor,
            () => settings.Accounts.Where(Discovery.IsNativeUsenetAccount).ToArray());
        transfers.FileChanged += FileChanged;
        transfers.SiteDownloadCompleted += RecordSiteDownload;
        InitializeSiteConnectionSettings();
        DownloadGrid.ItemsSource = rows;
        InitializeDownloadColumns();
        AccountGrid.ItemsSource = settings.Accounts;
        FitAccountColumns();
        DpiChanged += (_, _) => FitAccountColumns();
        if (settings.AccountsGridHeight >= AccountGrid.MinHeight)
        {
            AccountGrid.MaxHeight = double.PositiveInfinity;
            AccountGrid.Height = settings.AccountsGridHeight;
        }
        WindowChromeService.Attach(this, WindowFrame);
        SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(this, !settings.Light);
        RestorePlacement();
        UpdateWorkspaceMinimumWidth();
        ThemeToggle.IsChecked = !settings.Light;
        ThemeLabel.Text = settings.Light ? "Light" : "Dark";
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) => UpdateTransfers();
        timer.Start();
        statisticsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        statisticsTimer.Tick += (_, _) =>
        {
            UpdateDownloadStatistics();
            CheckCloudTransfers();
            UpdateUsenetQuotas();
        };
        statisticsTimer.Start();
        ChartUpdatesSlider.Value = settings.ChartUpdatesPerSecond;
        ChartHistorySlider.Value = Math.Round(settings.ChartHistorySeconds / ChartHistorySlider.TickFrequency) * ChartHistorySlider.TickFrequency;
        settings.ChartUpdatesPerSecond = (int)ChartUpdatesSlider.Value;
        settings.ChartHistorySeconds = (int)ChartHistorySlider.Value;
        DragCompletedEventHandler saveChartSettings = (_, _) => SaveSettings();
        ChartUpdatesSlider.AddHandler(Thumb.DragCompletedEvent, saveChartSettings);
        ChartHistorySlider.AddHandler(Thumb.DragCompletedEvent, saveChartSettings);
        graphTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.0 / settings.ChartUpdatesPerSecond) };
        graphTimer.Tick += (_, _) => UpdateSpeedGraph();
        graphTimer.Start();
        RestoreInterruptedDownloads();
        ThemeService.PrepareForShow(this, !settings.Light);
        UpdateSelection();
        UpdateTransfers();
        UpdateDownloadStatistics();
    }

    private async void AddLinksClick(object sender, RoutedEventArgs e) => await AddLinks();

    private async void AddLinksUsingAccountClick(object sender, RoutedEventArgs e)
    {
        if (discovering > 0 || string.IsNullOrWhiteSpace(LinksBox.Text)) return;
        var options = LinkAccounts();
        if (options.Count == 0)
        {
            Inform("Add a supported link or cloud account in Settings.");
            return;
        }
        var selected = ChooseLinkAccount("Choose Account for Links", options);
        if (selected != null) await AddLinks(option: selected);
    }
    private async void LinksKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        e.Handled = true;
        await AddLinks();
    }

    private async void OpenManifestClick(object sender, RoutedEventArgs e)
    {
        if (discovering > 0) return;
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open Download Manifest",
            Filter = "Download manifests (*.meta4;*.metalink;*.nzb;*.rsdf;*.ccf;*.sfdl;*.dlc;*.torrent)|*.meta4;*.metalink;*.nzb;*.rsdf;*.ccf;*.sfdl;*.dlc;*.torrent",
            Multiselect = true,
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) == true) await AddLinks(picker.FileNames);
    }

    private static bool IsTorrentImport(Uri address) => address.IsFile &&
        Path.GetExtension(address.LocalPath).Equals(".torrent", StringComparison.OrdinalIgnoreCase);

    private static bool IsManifestImport(Uri address) => address.IsFile &&
        (Discovery.IsMetalinkLocation(address) || Discovery.IsNzbLocation(address) || Discovery.IsNativeContainer(address) ||
            IsTorrentImport(address));

    private string[] GetManifestDropFiles(DragEventArgs e)
    {
        if (discovering > 0 || lifetime.IsCancellationRequested || (e.AllowedEffects & DragDropEffects.Copy) == 0 ||
            !e.Data.GetDataPresent(DataFormats.FileDrop, false) || e.Data.GetData(DataFormats.FileDrop, false) is not string[] files ||
            !files.Any(file => Uri.TryCreate(file, UriKind.Absolute, out var address) && IsManifestImport(address)))
            return null;
        return files;
    }

    private void ManifestDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, false)) return;
        bool canImport = GetManifestDropFiles(e) != null;
        e.Effects = canImport ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        ManifestDropOutline.Visibility = canImport ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ManifestDragLeave(object sender, DragEventArgs e)
    {
        if (!new Rect(WindowFrame.RenderSize).Contains(e.GetPosition(WindowFrame)))
            ManifestDropOutline.Visibility = Visibility.Collapsed;
    }

    private async void ManifestDrop(object sender, DragEventArgs e)
    {
        ManifestDropOutline.Visibility = Visibility.Collapsed;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, false)) return;
        var files = GetManifestDropFiles(e);
        e.Effects = files != null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (files == null) return;
        await Task.Yield();
        if (SettingsView.Visibility == Visibility.Visible) ToggleSettings(this, new RoutedEventArgs());
        await AddLinks(files);
    }

    private async Task AddLinks(string[] selectedFiles = null, LinkAccountOption option = null)
    {
        if (discovering > 0) return;
        string input = LinksBox.Text;
        var lines = selectedFiles ?? input.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToArray();
        bool importManifest = selectedFiles != null;
        bool submitCloudLinks = option?.Cloud == true;
        if (lines.Length == 0) return;
        var pendingLinks = importManifest ? null : new List<string>(lines);
        string displayedInput = input;
        void RemoveCompletedLink(string line)
        {
            if (pendingLinks == null || !string.Equals(LinksBox.Text, displayedInput, StringComparison.Ordinal)) return;
            pendingLinks.Remove(line);
            displayedInput = string.Join(Environment.NewLine, pendingLinks);
            LinksBox.Text = displayedInput;
        }

        var importAccounts = new Dictionary<ManifestAccountKind, LinkAccountOption>();
        bool accountSelectionCanceled = false;
        var failures = new List<string>();
        int added = 0;
        int found = 0;
        int duplicates = 0;
        int removed = 0;
        int renewedNexusTickets = 0;
        discovering++;
        EmptyDiscoveryMessage.Text = string.Empty;
        AddButton.IsEnabled = false;
        try
        {
            foreach (string line in lines)
            {
                if (lifetime.IsCancellationRequested) break;
                if ((!Discovery.TryParseJdLinkList(line, out Uri uri) && !Discovery.TryParseLegacyContainerInput(line, out uri) &&
                        !Discovery.TryParseDirectoryIndexInput(line, out uri) && !Discovery.TryParseHlsInput(line, out uri) &&
                        !Discovery.TryParseHdsInput(line, out uri) &&
                        !Discovery.TryDecodeMegaLink(line, out uri) && !Discovery.TryParseEncodedLinkInput(line, out uri) && !Discovery.TryParseFlashGet(line, out uri) && !Uri.TryCreate(line, UriKind.Absolute, out uri)) ||
                    (importManifest ? !IsManifestImport(uri) :
                        uri.Scheme is not ("https" or "http" or "ftp") && !(submitCloudLinks ? uri.Scheme == "magnet" :
                            option == null && (uri.Scheme == "nxm" || Discovery.IsJdLogAddress(uri) || Discovery.IsCnlLocation(uri) ||
                                Discovery.IsJdLinkList(uri) || Discovery.IsNativeContainer(uri) || Discovery.IsEncodedLinkInput(uri) ||
                                Discovery.IsDirectoryIndexInput(uri) || Discovery.IsHlsInput(uri) || Discovery.IsHdsInput(uri) || Discovery.IsIpfsInput(uri)))))
                {
                    failures.Add(importManifest ? "Choose a supported download manifest or link container." :
                        submitCloudLinks ? "Enter a public download URL or a magnet link." : "Enter a valid HTTP, HTTPS, or FTP URL.");
                    continue;
                }
                try
                {
                    bool nzb = !submitCloudLinks && Discovery.IsNzbLocation(uri);
                    bool torrent = importManifest && IsTorrentImport(uri);
                    var selected = option;
                    if (nzb || torrent)
                    {
                        var kind = torrent ? ManifestAccountKind.Torrent :
                            uri.IsFile ? ManifestAccountKind.LocalNzb : ManifestAccountKind.RemoteNzb;
                        if (!importAccounts.TryGetValue(kind, out selected))
                        {
                            selected = ChooseManifestAccount(kind, out bool canceled);
                            accountSelectionCanceled |= canceled;
                            importAccounts.Add(kind, selected);
                        }
                        if (selected == null) continue;
                    }

                    var preferredAccount = selected?.Account;
                    bool cloudTransfer = selected?.Cloud == true;
                    bool usenetNzb = nzb && !cloudTransfer;
                    bool allDebridCloud = cloudTransfer && preferredAccount.Provider == Discovery.AllDebrid;
                    bool realDebridCloud = cloudTransfer && preferredAccount.Provider == Discovery.RealDebrid;
                    bool premiumizeCloud = cloudTransfer && preferredAccount.Provider == "premiumize.me";
                    LinksStatus.Text = cloudTransfer ? importManifest ? "Uploading the transfer file…" : "Submitting the cloud transfer…" :
                        importManifest || usenetNzb ? "Reading the download manifest…" : "Finding files from " + uri.Host + "…";
                    if (preferredAccount != null && !Discovery.IsAllDebridLinks(uri) && !Discovery.IsAllDebridMagnetPage(uri) &&
                        !Discovery.IsRealDebridHistory(uri) && !Discovery.IsRealDebridTorrents(uri) &&
                        packages.Any(package => package.Source == uri &&
                        package.Files.Any(file => file.SelectedCloudProvider == preferredAccount.Provider &&
                            string.Equals(file.SelectedCloudAccount, preferredAccount.Name, StringComparison.OrdinalIgnoreCase))))
                    {
                        duplicates++;
                        RemoveCompletedLink(line);
                        continue;
                    }
                    SavedAccount account = preferredAccount ?? AccountFor(uri);
                    var discovered = await Task.Run(() => !cloudTransfer && Discovery.IsNativeContainer(uri)
                        ? discovery.DiscoverNativeContainer(uri, settings.Destination, lifetime.Token)
                        : usenetNzb
                        ? discovery.DiscoverNzb(uri, settings.Destination, account, lifetime.Token)
                        : allDebridCloud
                        ? discovery.QueueAllDebridMagnet(uri, settings.Destination, account, lifetime.Token)
                        : realDebridCloud
                        ? discovery.QueueRealDebridTransfer(uri, settings.Destination, account, lifetime.Token)
                        : premiumizeCloud
                        ? discovery.QueuePremiumizeTransfer(uri, settings.Destination, account, lifetime.Token)
                        : cloudTransfer ? discovery.QueueTorBoxTransfer(uri, settings.Destination, account, lifetime.Token)
                        : preferredAccount == null
                        ? discovery.DiscoverPackages(uri, settings.Destination, account, account?.ArchiveOptions, lifetime.Token)
                        : preferredAccount.Provider == Discovery.Pixeldrain
                        ? Discovery.IsPixeldrainLink(uri)
                            ? discovery.DiscoverPackages(uri, settings.Destination, account, null, lifetime.Token)
                            : throw new InvalidDataException("Choose a Pixeldrain link to use this account.")
                        : preferredAccount.Provider == Discovery.AllDebrid
                        ? discovery.DiscoverViaAllDebrid(uri, settings.Destination, account, lifetime.Token)
                        : preferredAccount.Provider == Discovery.RealDebrid
                        ? discovery.DiscoverViaRealDebrid(uri, settings.Destination, account, lifetime.Token)
                        : preferredAccount.Provider is Discovery.BaixarPremium or Discovery.ComprarPremium
                        ? discovery.DiscoverViaBaixar(uri, settings.Destination, account, lifetime.Token)
                        : preferredAccount.Provider == Discovery.Boxbit
                        ? discovery.DiscoverViaBoxbit(uri, settings.Destination, account, lifetime.Token)
                        : preferredAccount.Provider == Discovery.DailyLeech
                        ? discovery.DiscoverViaDailyLeech(uri, settings.Destination, account, lifetime.Token)
                        : Discovery.IsGeneratedLinkProvider(preferredAccount.Provider)
                        ? discovery.DiscoverViaGeneratedLink(uri, settings.Destination, account, lifetime.Token)
                        : preferredAccount.Provider == Discovery.Cboxera
                        ? discovery.DiscoverViaCboxera(uri, settings.Destination, account, lifetime.Token)
                        : preferredAccount.Provider == Discovery.BestDebrid
                        ? discovery.DiscoverViaBestDebrid(uri, settings.Destination, account, lifetime.Token)
                        : discovery.DiscoverViaPremiumize(uri, settings.Destination, account, lifetime.Token));
                    foreach (var package in discovered)
                    {
                        package.QueueIdentity = GetPackageIdentity(package);
                        if (removedDuringDiscovery.Contains(package.QueueIdentity))
                        {
                            removed++;
                            continue;
                        }
                        if (uri.Scheme == "nxm" && package.Files.Count == 1 && RenewQueuedNexusTicket(package.Files[0]))
                        {
                            renewedNexusTickets++;
                            continue;
                        }
                        if (!queuedPackageIdentities.Add(package.QueueIdentity))
                        {
                            duplicates++;
                            continue;
                        }
                        if (package.Files.SingleOrDefault(file => file.HasPendingCloudTransfer) is { } transfer)
                        {
                            transfer.ResumeId = Guid.NewGuid().ToString("N");
                            transfer.ResumeFolder = package.DestinationFor(transfer);
                            try { ResumeQueue.Save(package, transfer, transfer.ResumeFolder); }
                            catch
                            {
                                queuedPackageIdentities.Remove(package.QueueIdentity);
                                throw;
                            }
                            nextCloudCheck = DateTimeOffset.MinValue;
                        }

                        packages.Add(package);
                        excluded.Add(package, new HashSet<FileCategory>(package.Files.Select(file => file.Category)
                            .Where(category => !settings.IncludesFileType(category))));
                        AddRows(package, selectSiteProfile: true);
                        UpdateDownloadColumnMinimums();
                        found += package.Files.Count;
                        added++;
                    }
                    if (!lifetime.IsCancellationRequested) RemoveCompletedLink(line);
                }
                catch (Exception) when (lifetime.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    string label = uri.IsFile ? Path.GetFileName(uri.LocalPath) : uri.Host;
                    failures.Add(label + " — " + Redact(ex.Message, uri));
                }
            }
            const string noDownloads = "Nothing Found To Download";
            bool nothingFound = !submitCloudLinks && added == 0 && renewedNexusTickets == 0 && duplicates == 0 &&
                removed == 0 && !accountSelectionCanceled && !lifetime.IsCancellationRequested;
            if (nothingFound) EmptyDiscoveryMessage.Text = noDownloads;
            string summary = submitCloudLinks
                ? $"{added:N0} {(added == 1 ? "cloud entry" : "cloud entries")} added."
                : nothingFound ? noDownloads : $"{found:N0} files in {added:N0} {(added == 1 ? "package" : "packages")}.";
            if (renewedNexusTickets > 0) summary += $" Renewed {renewedNexusTickets:N0} Nexus Mods download {(renewedNexusTickets == 1 ? "ticket" : "tickets")}.";
            if (duplicates > 0) summary += $" {duplicates:N0} {(duplicates == 1 ? "package is" : "packages are")} already in the queue.";
            if (removed > 0) summary += $" Skipped {removed:N0} {(removed == 1 ? "package" : "packages")} removed during this search.";
            if (accountSelectionCanceled) summary += " Account selection canceled.";
            LinksStatus.Text = failures.Count == 0 ? summary : summary + (nothingFound ? Environment.NewLine : " ") + failures[0];
            if (failures.Count > 0) LinksStatus.ToolTip = string.Join(Environment.NewLine, failures);
            else LinksStatus.ToolTip = null;
        }
        finally
        {
            discovering--;
            removedDuringDiscovery.Clear();
            AddButton.IsEnabled = true;
            UpdateSelection();
        }
    }

    private bool RenewQueuedNexusTicket(DownloadFile incoming)
    {
        if (incoming.NexusMod is not { ProtectedTicket: not null } ticket) return false;
        foreach (var package in packages)
        {
            var existing = package.Files.FirstOrDefault(file => file.State != TransferState.Complete &&
                Discovery.MatchesNexusTicket(file, incoming));
            if (existing == null) continue;
            if (existing.Busy) throw new InvalidOperationException("Stop the Nexus Mods download before renewing its ticket.");

            var previous = existing.NexusMod;
            using var locked = existing.ResumeId == null ? null : ResumeQueue.Lock(existing);
            existing.NexusMod = ticket;
            try
            {
                if (existing.ResumeId != null)
                    ResumeQueue.Save(package, existing, package.DestinationFor(existing));
            }
            catch
            {
                existing.NexusMod = previous;
                throw;
            }
            existing.Error = null;
            if (existing.State == TransferState.Failed) existing.State = TransferState.Stopped;
            foreach (var row in rows.Where(row => row.Package == package && (row.IsPackage || row.File == existing)))
                row.Refresh();
            return true;
        }
        return false;
    }

    private static string GetPackageIdentity(Package package)
    {
        var files = package.Files.Select(file => file.Url.AbsoluteUri + '\0' + file.Name +
            (file.SelectedCloudAccount == null ? "" : "\0" + file.SelectedCloudProvider + '\0' + file.SelectedCloudAccount + '\0' +
                (file.PremiumizeExternalPath ?? file.RealDebrid?.Id)) +
            (file.Usenet == null ? "" : "\0nzb\0" + file.Usenet.AccountName + "\0" + string.Join("\n", file.Usenet.Articles)))
            .OrderBy(identity => identity, StringComparer.Ordinal);
        using var hash = SHA256.Create();
        return Discovery.Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", files))));
    }

    private void RestoreInterruptedDownloads()
    {
        foreach (var group in ResumeQueue.Load().GroupBy(job => (job.Source, job.PackageName, job.PackageIdentity)))
        {
            var first = group.First();
            var package = new Package
            {
                Name = first.PackageName, Source = first.Source, Destination = first.PackageDestination ?? first.Folder,
                UseSubfolder = first.PackageUsesSubfolder, Started = true
            };
            foreach (var job in group)
            {
                if (!string.Equals(package.DestinationFor(job.File), job.Folder, StringComparison.OrdinalIgnoreCase))
                    job.File.DestinationOverride = job.Folder;
                package.Files.Add(job.File);
            }
            package.QueueIdentity = first.PackageIdentity ?? GetPackageIdentity(package);
            queuedPackageIdentities.Add(package.QueueIdentity);
            packages.Add(package);
            excluded.Add(package, new HashSet<FileCategory>());
            AddRows(package);
        }
    }

    private void RemoveDownloadPackage(Package package)
    {
        foreach (var row in rows.Where(row => row.Package == package).ToArray()) rows.Remove(row);
        packages.Remove(package);
        excluded.Remove(package);
        RefreshOpenSiteProfiles();
        if (package.QueueIdentity == null) return;

        queuedPackageIdentities.Remove(package.QueueIdentity);
        if (discovering > 0) removedDuringDiscovery.Add(package.QueueIdentity);
    }

    private static string Redact(string message, Uri uri)
    {
        if (string.IsNullOrEmpty(uri.UserInfo)) return message;
        return message.Replace(uri.UserInfo + "@", "").Replace(uri.AbsoluteUri, Display.Source(uri));
    }

    private List<LinkAccountOption> LinkAccounts()
    {
        var options = new List<LinkAccountOption>();
        options.AddRange(settings.Accounts.Where(account => account.Enabled && (account.Provider is
                Discovery.BaixarPremium or Discovery.ComprarPremium or Discovery.DailyLeech || Discovery.IsGeneratedLinkProvider(account.Provider)))
            .Select(account => new LinkAccountOption(account.Provider + " · " + account.Name, account)));
        options.AddRange(settings.Accounts.Where(account => account.Enabled && account.Provider == Discovery.Boxbit)
            .Select(account => new LinkAccountOption("Boxbit · " + account.Name, account)));
        options.AddRange(settings.Accounts.Where(account => account.Enabled && account.Provider == Discovery.Cboxera)
            .Select(account => new LinkAccountOption("Cboxera · " + account.Name, account)));
        options.AddRange(settings.Accounts.Where(account => account.Enabled && account.Provider == Discovery.BestDebrid)
            .Select(account => new LinkAccountOption("BestDebrid · " + account.Name, account)));
        options.AddRange(settings.Accounts.Where(account => account.Enabled && account.Provider == Discovery.Pixeldrain)
            .Select(account => new LinkAccountOption("Pixeldrain · " + account.Name, account)));
        foreach (var account in settings.Accounts.Where(account => account.Enabled && account.Provider == "premiumize.me"))
        {
            options.Add(new LinkAccountOption("Premiumize · " + account.Name, account));
            options.Add(new LinkAccountOption("Premiumize cloud · " + account.Name, account, true));
        }
        options.AddRange(settings.Accounts.Where(account => account.Enabled && account.Provider == "torbox.app")
            .Select(account => new LinkAccountOption("TorBox cloud · " + account.Name, account, true)));
        foreach (var account in settings.Accounts.Where(account => account.Enabled && account.Provider == Discovery.AllDebrid))
        {
            options.Add(new LinkAccountOption("AllDebrid · " + account.Name, account));
            options.Add(new LinkAccountOption("AllDebrid Cloud · " + account.Name, account, true));
        }
        options.AddRange(settings.Accounts.Where(account => account.Enabled && account.Provider == Discovery.RealDebrid)
            .SelectMany(account => new[]
            {
                new LinkAccountOption("Real-Debrid · " + account.Name, account),
                new LinkAccountOption("Real-Debrid Cloud · " + account.Name, account, true)
            }));
        return options;
    }

    private SavedAccount CloudAccountFor(string provider, string name) => settings.Accounts.FirstOrDefault(account => account.Enabled &&
        account.Provider == provider && string.Equals(account.Name, name, StringComparison.OrdinalIgnoreCase));

    private LinkAccountOption ChooseManifestAccount(ManifestAccountKind kind, out bool canceled)
    {
        canceled = false;
        var options = new List<LinkAccountOption>();
        if (kind != ManifestAccountKind.Torrent)
            options.AddRange(settings.Accounts.Where(Discovery.IsNativeUsenetAccount)
                .OrderBy(account => account.NewsSettings?.Priority ?? 0)
                .Select(account => new LinkAccountOption(Discovery.NewsServerDescription(account) + " · " + account.Name, account)));
        if (kind != ManifestAccountKind.RemoteNzb)
            options.AddRange(LinkAccounts().Where(option => option.Cloud && (kind == ManifestAccountKind.Torrent ||
                option.Account.Provider is "premiumize.me" or "torbox.app")));
        if (options.Count == 0)
        {
            if (kind != ManifestAccountKind.Torrent)
                throw new IOException("Add an enabled Usenet account to open this NZB.");

            Inform("Opening a torrent requires an account with one of these services:\n\n" +
                "TorBox\nPremiumize\nReal-Debrid\nAllDebrid\n\n" +
                "Add and enable an account under Settings → Accounts, then open the torrent again.",
                "Torrent Account Required");
            return null;
        }

        var selected = ChooseLinkAccount(kind == ManifestAccountKind.Torrent ? "Choose Cloud Account" : "Choose Account for NZB", options);
        canceled = selected == null;
        return selected;
    }

    private LinkAccountOption ChooseLinkAccount(string title, IReadOnlyList<LinkAccountOption> options)
    {
        var list = new ListBox
        {
            ItemsSource = options, DisplayMemberPath = nameof(LinkAccountOption.Label),
            SelectionMode = SelectionMode.Single
        };
        System.Windows.Automation.AutomationProperties.SetName(list, "Accounts");
        list.SetResourceReference(BackgroundProperty, "TextControlBrush");
        list.SetResourceReference(ForegroundProperty, "InkBrush");
        list.SetResourceReference(BorderBrushProperty, "LineBrush");
        var dialog = CreateDialog(title, list, "OK", out var accept, resizable: true);
        ConfigureResizableDialog(dialog, settings.AccountPickerWidth, settings.AccountPickerHeight, new Size(470, 360),
            size => (settings.AccountPickerWidth, settings.AccountPickerHeight) = (size.Width, size.Height));
        accept.IsEnabled = false;
        list.SelectionChanged += (_, _) => accept.IsEnabled = list.SelectedItem != null;
        accept.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true ? list.SelectedItem as LinkAccountOption : null;
    }

    private SavedAccount AccountFor(Package package)
    {
        var owned = package.Files.FirstOrDefault(file => file.SelectedCloudAccount != null);
        if (owned != null) return CloudAccountFor(owned.SelectedCloudProvider, owned.SelectedCloudAccount);
        if (package.Files.FirstOrDefault(file => file.Usenet != null)?.Usenet is { } news)
            return CloudAccountFor(news.Provider ?? Discovery.Astraweb, news.AccountName);
        return AccountFor(package.Source) ?? settings.Accounts.FirstOrDefault(account => account.Enabled &&
            package.Files.Any(file => string.Equals(file.EngineHost, account.Provider, StringComparison.OrdinalIgnoreCase)));
    }

    private SavedAccount AccountFor(Package package, DownloadFile file)
    {
        if (file.Usenet is { } news) return CloudAccountFor(news.Provider ?? Discovery.Astraweb, news.AccountName);
        if (Discovery.IsLegacyUsenetJob(file))
        {
            var matches = settings.Accounts.Where(account => Discovery.MatchesLegacyUsenetAccount(file, account))
                .Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        if (file.SelectedCloudAccount != null) return CloudAccountFor(file.SelectedCloudProvider, file.SelectedCloudAccount);
        if (file.FileAccount is { } binding) return settings.Accounts.FirstOrDefault(binding.Matches);
        if (file.EngineHost == "premiumizemezeverafolder")
            return AccountFor(file.Url) ?? AccountFor(package.SourceFor(file));
        var direct = file.EngineHost == null ? AccountFor(package.SourceFor(file)) :
            settings.Accounts.FirstOrDefault(account => account.Enabled &&
                (string.Equals(file.EngineHost, account.Provider, StringComparison.OrdinalIgnoreCase) ||
                 account.Provider == Discovery.Ddownload && file.EngineHost is ("ddl.to" or "ddl.ch") ||
                 account.Provider == Discovery.DepositFiles && Discovery.IsDepositHost(file.EngineHost) ||
                 account.Provider == Discovery.DeviantArt && file.EngineHost == "fav.me" ||
                 account.Provider == Discovery.Dj1234 && file.EngineHost is ("mvpdj.com" or "mvpdj.cn") ||
                 account.Provider == Discovery.YandexDisk && file.EngineHost is ("disk.yandex.ru" or "disk.yandex.com" or "yadi.sk") ||
                 account.Provider == Discovery.DoodStream && Discovery.IsDoodAccountHost(file.EngineHost) ||
                 account.Provider == Discovery.Edisk && Discovery.IsEdiskAccountHost(file.EngineHost) ||
                 account.Provider == Discovery.Imgur && file.EngineHost == "imgurcom" ||
                 account.Provider == Discovery.Instagram && file.EngineHost == "instagramcom" ||
                 account.Provider == Discovery.EHentai && file.EngineHost == Discovery.ExHentai ||
                 account.Provider == Discovery.Emload && Discovery.IsEmloadAccountHost(file.EngineHost) ||
                 Discovery.IsLegacyShareAccountHost(account.Provider, file.EngineHost)));
        if (direct != null || !Discovery.HasSavedAllDebridLink(file)) return direct;
        var legacyAccounts = settings.Accounts.Where(account => account.Enabled && account.Provider == Discovery.AllDebrid).Take(2).ToArray();
        return legacyAccounts.Length == 1 ? legacyAccounts[0] : null;
    }
    private SavedAccount AccountFor(Uri url) => settings.Accounts.FirstOrDefault(a => a.Enabled &&
        (Discovery.IsHost(url, a.Provider) || a.Provider == Discovery.AllDebrid &&
            (Discovery.IsAllDebridMagnetPage(url) || Discovery.IsAllDebridMagnetFile(url)) ||
            a.Provider == Discovery.JdLog && Discovery.IsJdLogAddress(url) ||
            a.Provider == Discovery.Pixeldrain && Discovery.IsPixeldrainLink(url) ||
            a.Provider == Discovery.Mega && MegaPublicLink.IsShareSite(url) ||
            a.Provider == "bigwarp.pro" && Discovery.IsBigwarpShare(url) ||
            a.Provider == Discovery.NovaFile && Discovery.IsNovaFileShare(url) ||
            a.Provider == Discovery.OkRu && Discovery.IsOkRuAddress(url) ||
            a.Provider == Discovery.OnlineTvRecorder && Discovery.IsOtrRecording(url) ||
            a.Provider == Discovery.OtrFiles && Discovery.IsOtrFilesRecording(url) ||
            a.Provider == Discovery.OtrDatenkeller && Discovery.IsDatenkellerRecording(url) ||
            a.Provider == Discovery.PanBaidu && Discovery.IsBaiduShare(url) ||
            a.Provider == Discovery.Parteeey && Discovery.IsParteeeyPhotoOrGallery(url) ||
            a.Provider == Discovery.PeekVids && Discovery.IsPeekVideo(url) ||
            a.Provider == Discovery.Pinterest && Discovery.IsPinterestSource(url) ||
            a.Provider == Discovery.Pixabay && Discovery.IsPixabayItem(url) ||
            a.Provider == Discovery.Pixiv && Discovery.IsPixivSource(url) ||
            a.Provider == Discovery.Pluralsight && Discovery.IsPluralsightSource(url) ||
            a.Provider == Discovery.PobierajProvider(url) ||
            a.Provider == Discovery.PornCom && Discovery.IsPornComVideo(url) ||
            a.Provider == Discovery.Pornbimbo && Discovery.IsPornbimboVideo(url) ||
            Discovery.IsPublicKvsMemberPath(url, a.Provider) ||
            a.Provider == Discovery.Tube8 && Discovery.IsTube8Source(url) ||
            a.Provider == Discovery.TurboBit && Discovery.IsTurboBitSource(url) ||
            a.Provider == Discovery.Twitch && Discovery.IsTwitchSource(url) ||
            a.Provider == Discovery.XPosts && Discovery.IsXPostSource(url) ||
            Discovery.IsVimeoForAccount(url, a.Provider) ||
            Discovery.DriveIndexMatchesAccount(url, a) ||
            (a.Provider == Discovery.XHamster && Discovery.IsXHamsterShort(url)) ||
            Discovery.IsXVideoForAccount(url, a.Provider) ||
            (a.Provider == Discovery.Wallhaven && Discovery.IsWallhavenSource(url)) ||
            (a.Provider == Discovery.WebShare && Discovery.IsWebShareSource(url)) ||
            (a.Provider == Discovery.Vipissy && Discovery.IsVipissySource(url)) ||
            (a.Provider == Discovery.Viz && Discovery.IsVizReader(url)) ||
            (a.Provider == Discovery.Vk && Discovery.IsVkSource(url)) ||
            (a.Provider == Discovery.Voe && Discovery.IsVoeFolder(url)) ||
            (a.Provider == Discovery.Vsco && Discovery.VscoCanonical(url) != null) ||
            (a.Provider == Discovery.Vikingfile && Discovery.IsVikingSource(url)) ||
            Discovery.IsVVideoForAccount(url, a.Provider) ||
            Discovery.IsUMemberSource(url, a.Provider) ||
            Discovery.IsUStorageSource(url, a.Provider) ||
            a.Provider == Discovery.Pornbox && Discovery.IsPornboxScene(url) ||
            a.Provider == Discovery.HubMedia && Discovery.IsHubSource(url) ||
            Discovery.IsRecordingForAccount(url, a.Provider) ||
            a.Provider == Discovery.SoundCloud && (Discovery.IsSoundCloudSource(url) || Discovery.IsSoundCloudShort(url)) ||
            a.Provider == Discovery.SpankBang && Discovery.IsSpankBangSource(url) ||
            a.Provider == Discovery.SqzFile && Discovery.IsIShareForAccount(url, a.Provider) ||
            a.Provider == Discovery.Sketchfab && Discovery.IsSketchfabSource(url) ||
            a.Provider == Discovery.SlideShare && Discovery.IsSlideShareSource(url) ||
            a.Provider == Discovery.ShahidProvider && Discovery.IsShahidSource(url) ||
            a.Provider == Discovery.ShutterstockProvider && Discovery.IsShutterstockSource(url) ||
            Discovery.IsShShareForAccount(url, a.Provider) ||
            a.Provider == Discovery.StreamRecorder && Discovery.IsStreamRecorder(url) ||
            a.Provider == Discovery.SuicideGirls && Discovery.IsSuicideGirls(url) ||
            a.Provider == Discovery.SxyPrn && Discovery.IsSxyPrn(url) ||
            a.Provider == Discovery.TeraBox && Discovery.IsTeraBoxLink(url) ||
            a.Provider == Discovery.TikTok && Discovery.IsTikTokSource(url) ||
            a.Provider == Discovery.TriniMix && Discovery.IsTriniThread(url) ||
            a.Provider == Discovery.TropicShare && Discovery.IsTropicFile(url) ||
            a.Provider == Discovery.TezFiles && Discovery.IsHost(url, "publish2.me") ||
            Discovery.IsHypnotubeAccountFor(url, a.Provider) ||
            a.Provider == Discovery.ScribdProvider && Discovery.IsScribdSource(url) ||
            a.Provider == Discovery.SdilejProvider && Discovery.IsSdilejSource(url) ||
            a.Provider == Discovery.SeedrProvider && Discovery.IsSeedrSource(url) ||
            a.Provider == Discovery.Sendspace && Discovery.IsSendspaceForAccount(url) ||
            Discovery.IsSShareForAccount(url, a.Provider) ||
            a.Provider == Discovery.SaveTvProvider && Discovery.IsSaveTvSource(url) ||
            a.Provider == Discovery.SankakuProvider && Discovery.IsSankakuSource(url) ||
            a.Provider == Discovery.Reddit && Discovery.IsRedditSource(url) ||
            (a.Provider is Discovery.Playvids or "pornflip.com") && Discovery.IsPlayvidsVideo(url) ||
            a.Provider == Discovery.OpenDrive && Discovery.IsOpenDriveShare(url) ||
            a.Provider == Discovery.BippUpload && Discovery.IsBippUploadShare(url) ||
            a.Provider == Discovery.DailyMotion && Discovery.IsHost(url, "dai.ly") ||
            a.Provider == Discovery.DailyUploads && Discovery.IsDailyUploadsShare(url) ||
            a.Provider == Discovery.DaoFile && Discovery.IsDaoFileShare(url) ||
            a.Provider == Discovery.Ddownload && Discovery.IsDdownloadShare(url) ||
            (a.Provider is Discovery.Datoid or Discovery.Pornoid) && Discovery.IsDatoidShare(url) ||
            a.Provider == Discovery.Pornone && Discovery.IsPornoneVideo(url) ||
            a.Provider == Discovery.DepositFiles && Discovery.IsDepositShare(url) ||
            a.Provider == Discovery.DeviantArt && Discovery.IsDeviantShort(url) ||
            a.Provider == Discovery.Dj1234 && Discovery.IsDjTrack(url) ||
            a.Provider == Discovery.YandexDisk && Discovery.IsYandexDiskHost(url) ||
            a.Provider == Discovery.GoogleDrive && Discovery.IsGoogleCloudShare(url) ||
            a.Provider == Discovery.OneDrive && Discovery.IsOneDriveAccountSource(url) ||
            a.Provider == Discovery.BoxAccount && Discovery.IsBoxAccountSource(url) ||
            a.Provider == Discovery.FileBoom && Discovery.IsFileBoom(url) ||
            a.Provider == Discovery.Goodstream && Discovery.IsGoodstream(url) ||
            a.Provider == Discovery.HdVid && Discovery.IsHdVid(url) ||
            Discovery.IsIShareForAccount(url, a.Provider) ||
            a.Provider == Discovery.MakinaMania && Discovery.IsMakinaMania(url) ||
            a.Provider == Discovery.Iwara && Discovery.IsIwara(url) ||
            a.Provider == Discovery.IcerBiz && Discovery.IsIcerBiz(url) ||
            a.Provider == Discovery.AvImageAccount && Discovery.IsHost(url, "aventertainments.com") ||
            a.Provider == Discovery.HulkShare && Discovery.IsHulkShare(url) ||
            a.Provider == Discovery.HighWay && Discovery.IsHighWayOwnedLink(url) ||
            a.Provider == Discovery.Hexload && Discovery.IsHexload(url) ||
            a.Provider == Discovery.Hotlink && Discovery.IsHotlink(url) ||
            a.Provider == Discovery.Prefiles && Discovery.IsPrefilesShare(url) ||
            a.Provider == Discovery.PubgFile && Discovery.IsPubgShare(url) ||
            Discovery.IsRShareForAccount(url, a.Provider) ||
            Discovery.IsRomAccountSource(url, a.Provider) ||
            a.Provider == Discovery.GoPro && Discovery.IsGoPro(url) ||
            a.Provider == Discovery.GigaPeta && Discovery.IsGigaPeta(url) ||
            a.Provider == Discovery.FShare && Discovery.IsFShare(url) ||
            a.Provider == Discovery.File4Go && Discovery.IsFile4Go(url) ||
            a.Provider == Discovery.FastShare && Discovery.IsFastShare(url) ||
            a.Provider == Discovery.Feemoo && Discovery.IsFeemoo(url) ||
            a.Provider == Discovery.Fast2Share && Discovery.IsFast2Share(url) ||
            a.Provider == Discovery.EvilAngelLegacy && Discovery.IsHost(url, Discovery.EvilAngel) ||
            a.Provider == Discovery.Emload && Discovery.IsEmloadShare(url) ||
            a.Provider == Discovery.Edisk && Discovery.IsEdiskShare(url) ||
            a.Provider == Discovery.EliteFile && Discovery.IsEliteFileShare(url) ||
            a.Provider == Discovery.EHentai && Discovery.IsHost(url, Discovery.ExHentai) ||
            a.Provider == Discovery.Dupload && Discovery.IsDuploadShare(url) ||
            a.Provider == Discovery.Dz4up && Discovery.IsDz4upShare(url) ||
            a.Provider == Discovery.Dropload && Discovery.IsDroploadShare(url) ||
            a.Provider == Discovery.DoodStream && Discovery.IsDoodShare(url) ||
            a.Provider == Discovery.DoUploads && Discovery.IsDoUploadsShare(url) ||
            a.Provider == Discovery.Downup && Discovery.IsDownupShare(url) ||
            a.Provider == Discovery.Cyberfile && Discovery.IsCyberfileShare(url) ||
            a.Provider == Discovery.CamWhores && Discovery.IsCamWhoresHost(url) ||
            a.Provider == Discovery.Civitai && Discovery.IsCivitaiHost(url) ||
            a.Provider == Discovery.ClickNUpload && Discovery.IsClickNUploadShare(url) ||
            a.Provider == Discovery.CloudGhost && Discovery.IsCloudGhostShare(url) ||
            a.Provider == "1fichier.com" && Discovery.IsFichierShareHost(url) || a.Provider == Discovery.NexusMods && url.Scheme == "nxm" || a.Provider == Discovery.RapidGator && Discovery.IsRapidGatorHost(url)));

    private IEnumerable<DownloadFile> VisibleFiles(Package package) =>
        package.Files.Where(f => f.State != TransferState.Complete &&
            (f.HasPendingCloudTransfer || f.Busy || !excluded[package].Contains(f.Category)));

    private IEnumerable<DownloadFile> VisibleDownloadFiles(Package package) =>
        package.Files.Any(file => file.HasPendingCloudTransfer) ? Enumerable.Empty<DownloadFile>() :
            VisibleFiles(package).Where(file => !file.Offline && (!file.DisabledByCrawler || file.Busy));

    private void AddRows(Package package, bool selectSiteProfile = false)
    {
        rows.Add(new DownloadRow(package, () => VisibleDownloadFiles(package)
            .Concat(package.Files.Where(file => file.State == TransferState.Complete))));
        if (package.Expanded)
            foreach (var row in OrderedFileRows(package))
                rows.Add(row);
        UpdateQueuedSiteProfiles(package, selectSiteProfile);
    }

    private IEnumerable<DownloadRow> OrderedFileRows(Package package) =>
        SortFileRows(VisibleFiles(package).Select(file => new DownloadRow(package, file, AccountFor)));

    private IEnumerable<DownloadFile> FilesInDownloadOrder()
    {
        foreach (var row in rows)
        {
            if (!row.IsPackage) yield return row.File;
            else if (!row.Package.Expanded)
                foreach (var fileRow in OrderedFileRows(row.Package))
                    yield return fileRow.File;
        }
    }

    private void RefreshPackageRows(Package package, bool selectPackage)
    {
        int header = rows.ToList().FindIndex(r => r.Package == package && r.IsPackage);
        if (header < 0) return;
        var selectedFiles = DownloadGrid.SelectedItems.OfType<DownloadRow>().Where(r => r.Package == package && !r.IsPackage).Select(r => r.File).ToHashSet();
        var packageRow = rows[header];
        rebuilding = true;
        try
        {
            while (header + 1 < rows.Count && rows[header + 1].Package == package) rows.RemoveAt(header + 1);
            if (package.Expanded)
            {
                int index = header + 1;
                foreach (var row in OrderedFileRows(package))
                {
                    rows.Insert(index++, row);
                    if (!selectPackage && selectedFiles.Contains(row.File)) DownloadGrid.SelectedItems.Add(row);
                }
            }
            if (selectPackage) DownloadGrid.SelectedItem = packageRow;
        }
        finally { rebuilding = false; }
        packageRow.Refresh();
        UpdateDownloadColumnMinimums();
        UpdateSelection();
        UpdateQueuedSiteProfiles(package);
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!rebuilding && transfers != null) UpdateSelection();
    }

    private void UpdateSelection()
    {
        editingRow = DownloadGrid.SelectedItem as DownloadRow;
        int count = DownloadGrid.SelectedItems.Count;
        updatingProperties = true;
        try
        {
            PropertiesPanel.Visibility = editingRow == null ? Visibility.Collapsed : Visibility.Visible;
            SelectionHint.Visibility = editingRow == null ? Visibility.Visible : Visibility.Collapsed;
            CopyArchivePasswordButton.Visibility = SelectedArchivePassword() is { Length: > 0 }
                ? Visibility.Visible : Visibility.Collapsed;
            if (editingRow != null)
            {
                var row = editingRow;
                bool single = count == 1;
                PropertyHeading.Text = single ? row.IsPackage ? "Package Properties" : "File Properties" : $"{count:N0} rows selected";
                PackageName.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
                FileName.Visibility = FileNameLabel.Visibility = single && !row.IsPackage ? Visibility.Visible : Visibility.Collapsed;
                DestinationBox.Visibility = BrowseButton.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
                Subfolder.Visibility = single && row.IsPackage ? Visibility.Visible : Visibility.Collapsed;
                SourceLabel.Text = single ? Display.Source(row.Package.SourceFor(row.File)) : "";
                SourceLabel.ToolTip = SourceLabel.Text;
                PackageName.Text = row.Package.Name;
                FileName.Text = row.File?.Name ?? "";
                DestinationBox.ItemsSource = settings.History.ToArray();
                DestinationBox.Text = row.Destination;
                Subfolder.IsChecked = row.Package.UseSubfolder;
                PackageName.IsReadOnly = !row.IsPackage || row.Package.Files.Any(f => f.Busy);
            }
        }
        finally { updatingProperties = false; }

        UpdateActivityPane();
        FileTypes.Children.Clear();
        if (editingRow != null)
        {
            var package = editingRow.Package;
            var fileTypes = package.Files.Where(f => f.State != TransferState.Complete)
                .GroupBy(f => f.Category).OrderBy(g => g.Key).ToArray();
            foreach (var group in fileTypes)
            {
                var category = group.Key;
                var item = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var toggle = new CheckBox
                {
                    IsChecked = !excluded[package].Contains(category), Margin = new Thickness(0, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "Include " + FileNames.CategoryLabel(category)
                };
                AutomationProperties.SetName(toggle, "Include " + FileNames.CategoryLabel(category));
                DockPanel.SetDock(toggle, Dock.Left);
                toggle.Click += (_, _) =>
                {
                    SetFileTypePreference(package, category, toggle.IsChecked == true);
                    SaveSettings();
                    RefreshPackageRows(package, true);
                };
                var only = new Button
                {
                    Content = $"{FileNames.CategoryLabel(category)} ({group.Count():N0})",
                    MinHeight = 23, Padding = new Thickness(3, 1, 3, 1), BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    ToolTip = "Select only " + FileNames.CategoryLabel(category)
                };
                only.Click += (_, _) =>
                {
                    foreach (var fileType in fileTypes)
                        SetFileTypePreference(package, fileType.Key, fileType.Key == category);
                    SaveSettings();
                    RefreshPackageRows(package, true);
                };
                item.Children.Add(toggle);
                item.Children.Add(only);
                FileTypes.Children.Add(item);
            }
        }
        MeasureFileTypes();
        UpdateActionButtons();
        UpdateOverview();
    }

    private void SetFileTypePreference(Package package, FileCategory category, bool included)
    {
        if (included) excluded[package].Remove(category);
        else excluded[package].Add(category);
        settings.SetFileTypePreference(category, included);
    }

    private void MeasureFileTypes()
    {
        var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);
        FileTypes.Measure(unconstrained);
        FileTypesHeading.Measure(unconstrained);
        fileTypesContentSize = FileTypes.DesiredSize;
        Thickness padding = FileTypesPanel.Padding;
        Thickness border = FileTypesPanel.BorderThickness;
        TypesColumn.MinWidth = Math.Ceiling(Math.Max(fileTypesContentSize.Width, FileTypesHeading.DesiredSize.Width) +
            padding.Left + padding.Right + border.Left + border.Right);
        UpdateWorkspaceMinimumWidth();
        UpdatePropertiesMinimumHeight();
    }

    private void WorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (transfers == null) return;
        if (e.WidthChanged) ClampPaneWidth(LinksColumn, e.NewSize.Width, DownloadAreaColumn.MinWidth, Workspace.ColumnDefinitions[1].Width.Value);
        if (e.HeightChanged) UpdatePropertiesMinimumHeight();
    }

    private void DetailsAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (transfers != null && e.WidthChanged)
            ClampPaneWidth(TypesColumn, e.NewSize.Width, PropertyColumn.MinWidth, DetailsArea.ColumnDefinitions[1].Width.Value);
    }

    private void UpdateWorkspaceMinimumWidth()
    {
        double detailsWidth = PropertyColumn.MinWidth + DetailsArea.ColumnDefinitions[1].Width.Value + TypesColumn.MinWidth;
        DownloadAreaColumn.MinWidth = Math.Ceiling(detailsWidth);

        double divider = Workspace.ColumnDefinitions[1].Width.Value;
        MinWidth = Math.Max(minimumWindowWidth, DownloadAreaColumn.MinWidth + divider + LinksColumn.MinWidth +
            Workspace.Margin.Left + Workspace.Margin.Right + WindowFrame.BorderThickness.Left + WindowFrame.BorderThickness.Right);
        ClampPaneWidth(LinksColumn, Workspace.ActualWidth, DownloadAreaColumn.MinWidth, divider);
    }

    private static void ClampPaneWidth(ColumnDefinition pane, double available, double neighborMinimum, double divider)
    {
        if (available <= 0 || !pane.Width.IsAbsolute) return;
        double maximum = Math.Max(pane.MinWidth, available - neighborMinimum - divider);
        if (pane.Width.Value > maximum) pane.Width = new GridLength(maximum);
    }

    private void PropertiesContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (transfers != null && e.HeightChanged) UpdatePropertiesMinimumHeight();
    }

    private void ActivitySpaceSizeChanged(object sender, SizeChangedEventArgs e) => UpdateActivityPane();

    private void UpdateActivityPane()
    {
        if (ActivityPane == null) return;
        var activity = DownloadGrid.SelectedItems.Count == 1 ? editingRow?.File?.Activity : null;
        bool show = activity != null && ActivitySpace.ActualHeight >= (activityPaneRequested ? 76 : 88);
        if (show != activityPaneRequested) AnimateActivityPane(show);

        bool changedSelection = shownActivity != activity;
        if (changedSelection)
        {
            shownActivity = activity;
            activityVersion = -1;
        }

        if (!show || !activity.Read(ref activityVersion, out string text)) return;
        double offset = ActivityText.VerticalOffset;
        bool follow = changedSelection || offset + ActivityText.ViewportHeight >= ActivityText.ExtentHeight - 1;
        ActivityText.Text = text;
        if (follow) ActivityText.ScrollToEnd();
        else ActivityText.ScrollToVerticalOffset(offset);
    }

    private void AnimateActivityPane(bool show)
    {
        activityPaneRequested = show;
        ActivityPane.IsHitTestVisible = show;
        if (!SystemParameters.ClientAreaAnimation)
        {
            ActivityPane.BeginAnimation(OpacityProperty, null);
            ActivityScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ActivityScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            ActivityPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        bool opening = ActivityPane.Visibility == Visibility.Collapsed;
        double opacityFrom = opening ? 0 : ActivityPane.Opacity;
        double scaleFrom = opening ? .95 : ActivityScale.ScaleX;
        var fade = new DoubleAnimation(opacityFrom, show ? 1 : 0, TimeSpan.FromMilliseconds(show ? 150 : 120));
        var scale = new DoubleAnimationUsingKeyFrames();
        scale.KeyFrames.Add(new LinearDoubleKeyFrame(scaleFrom, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        if (show)
        {
            ActivityPane.Visibility = Visibility.Visible;
            scale.KeyFrames.Add(new SplineDoubleKeyFrame(1.018, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)),
                new KeySpline(.18, .7, .3, 1)));
            scale.KeyFrames.Add(new SplineDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(255)),
                new KeySpline(.25, .1, .25, 1)));
        }
        else
        {
            scale.KeyFrames.Add(new LinearDoubleKeyFrame(.96, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
            fade.Completed += (_, _) =>
            {
                if (!activityPaneRequested) ActivityPane.Visibility = Visibility.Collapsed;
            };
        }
        ActivityPane.BeginAnimation(OpacityProperty, fade);
        ActivityScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        ActivityScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void UpdatePropertiesMinimumHeight()
    {
        double propertyContent = editingRow == null ? 0 : PropertiesHeader.ActualHeight + PropertiesHeader.Margin.Bottom +
            PropertyFields.ActualHeight + PropertiesFooter.ActualHeight + PropertiesFooter.Margin.Top;
        double propertyHeight = propertyContent + CardVerticalInsets(PropertiesCard);
        double fileTypesHeight = fileTypesContentSize.Height + FileTypesHeading.DesiredSize.Height + CardVerticalInsets(FileTypesPanel);
        PropertiesRow.MinHeight = Math.Ceiling(Math.Max(minimumPropertiesHeight, Math.Max(propertyHeight, fileTypesHeight)));

        double otherRows = Workspace.RowDefinitions[0].ActualHeight + Workspace.RowDefinitions[1].MinHeight +
            Workspace.RowDefinitions[2].Height.Value + Workspace.RowDefinitions[4].ActualHeight;
        MinHeight = Math.Max(minimumWindowHeight, PropertiesRow.MinHeight + otherRows + TitleRow.Height.Value +
            Workspace.Margin.Top + Workspace.Margin.Bottom + WindowFrame.BorderThickness.Top + WindowFrame.BorderThickness.Bottom);
    }

    private static double CardVerticalInsets(Border card) =>
        card.Padding.Top + card.Padding.Bottom + card.BorderThickness.Top + card.BorderThickness.Bottom;

    private IEnumerable<(Package Package, DownloadFile File)> SelectedFiles(bool includeHidden = false, bool includeComplete = false, bool forDownload = false) =>
        DownloadGrid.SelectedItems.OfType<DownloadRow>().SelectMany(row =>
        {
            if (forDownload)
            {
                var downloadable = row.IsPackage ? VisibleDownloadFiles(row.Package) :
                    row.File.Offline || row.File.State == TransferState.Complete ||
                    row.Package.Files.Any(file => file.HasPendingCloudTransfer) ? Array.Empty<DownloadFile>() : new[] { row.File };
                return downloadable.Select(file => (row.Package, File: file));
            }

            IEnumerable<DownloadFile> files = row.IsPackage
                ? includeHidden ? row.Package.Files : VisibleFiles(row.Package)
                : new[] { row.File };
            return files.Where(file => includeComplete || file.State != TransferState.Complete)
                .Select(file => (row.Package, File: file));
        }).Distinct();

    private void UpdateActionButtons()
    {
        DownloadButton.IsEnabled = DownloadTargets().Any(x => !x.File.Busy);
        StopButton.IsEnabled = SelectedFiles(true).Any(x => x.File.Busy);
        bool canEdit = editingRow != null && DownloadGrid.SelectedItems.Count == 1 &&
            (editingRow.IsPackage ? !editingRow.Package.Files.Any(f => f.Busy) : !editingRow.File.Busy);
        DestinationBox.IsEnabled = BrowseButton.IsEnabled = Subfolder.IsEnabled = canEdit;
        FileName.IsReadOnly = !canEdit;
        PackageName.IsReadOnly = !canEdit || !editingRow.IsPackage;
    }

    private void UpdateOverview()
    {
        var files = DownloadTargets().Select(x => x.File).ToArray();
        int unknown = files.Count(f => !f.Size.HasValue);
        string size = Display.Bytes(files.Sum(f => f.Size.GetValueOrDefault()));
        string scope = DownloadGrid.SelectedItems.Count == 0 ? "in queue" : "selected";
        OverviewLabel.Text = $"{files.Length:N0} {scope} · {size}" + (unknown > 0 ? $" + {unknown:N0} unknown" : "");
    }

    private IEnumerable<(Package Package, DownloadFile File)> DownloadTargets() =>
        (DownloadGrid.SelectedItems.Count == 0
            ? packages.SelectMany(package => VisibleDownloadFiles(package).Select(file => (Package: package, File: file)))
            : SelectedFiles(forDownload: true)).Where(item => !removingDownloads.Contains(item.File));

    private void ExpandClick(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not DownloadRow row) return;
        row.Package.Expanded = !row.Package.Expanded;
        RefreshPackageRows(row.Package, true);
    }

    private void CommitProperties(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender == DestinationBox && DestinationBox.IsDropDownOpen) return;
        SaveProperties();
    }
    private void DestinationDropDownClosed(object sender, EventArgs e)
    {
        RestoreFolderEditor((ComboBox)sender);
        SaveProperties();
    }

    private void FolderDropDownOpened(object sender, EventArgs e)
    {
        var combo = (ComboBox)sender;
        if (combo.Template.FindName("PART_EditableTextBox", combo) is TextBox editor &&
            combo.Template.FindName("OpenEditableText", combo) is TextBlock display)
        {
            editor.Opacity = 0;
            display.Visibility = Visibility.Visible;
        }
    }

    private void RestoreFolderEditor(ComboBox combo)
    {
        combo.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (combo.IsDropDownOpen) return;
            if (combo.Template.FindName("PART_EditableTextBox", combo) is TextBox editor)
            {
                if (editor.SelectionLength > 0) editor.Select(editor.Text.Length, 0);
                editor.ClearValue(OpacityProperty);
            }
            if (combo.Template.FindName("OpenEditableText", combo) is TextBlock display)
                display.ClearValue(VisibilityProperty);
        }));
    }

    private void PropertyKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        SaveProperties(true);
        e.Handled = true;
    }

    private bool SaveProperties(bool notify = false, string browsedFolder = null)
    {
        if (updatingProperties || editingRow == null || DownloadGrid.SelectedItems.Count != 1) return true;
        var row = editingRow;
        if (!DestinationBox.IsEnabled) return true;
        try
        {
            string previousName = row.Name;
            string folder = ValidateFolder(browsedFolder ?? DestinationBox.Text);
            if (row.IsPackage)
            {
                if (string.IsNullOrWhiteSpace(PackageName.Text)) throw new ArgumentException("Enter a package name.");
                bool changedFolder = browsedFolder != null || !string.Equals(folder, row.Destination, StringComparison.OrdinalIgnoreCase);
                row.Package.Name = PackageName.Text.Trim();
                if (changedFolder && !string.Equals(folder, row.Package.Destination, StringComparison.OrdinalIgnoreCase))
                {
                    row.Package.Destination = folder;
                    foreach (var file in row.Package.Files) file.DestinationOverride = null;
                    Remember(folder);
                }
                DestinationBox.Text = row.Destination;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(FileName.Text)) throw new ArgumentException("Enter a file name.");
                row.File.Name = FileNames.Safe(FileName.Text);
                if (!string.Equals(folder, row.Destination, StringComparison.OrdinalIgnoreCase))
                {
                    row.File.DestinationOverride = folder;
                    Remember(folder);
                }
                if (browsedFolder != null) DestinationBox.Text = row.Destination;
            }
            foreach (var current in rows.Where(r => r.Package == row.Package)) current.Refresh();
            if (!row.IsPackage && sortedDownloadColumn == NameColumn && previousName != row.Name)
                ApplyDownloadSort();
            downloadColumnMinimumsDirty = true;
            UpdateDownloadColumnMinimums();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            if (notify) Inform(ex.Message);
            return false;
        }
    }

    private static string ValidateFolder(string input)
    {
        string value = Display.Folder(input);
        if (value.Length == 0 || !Path.IsPathRooted(value) || value.StartsWith("\\", StringComparison.Ordinal) && !value.StartsWith(@"\\", StringComparison.Ordinal) ||
            value.Length >= 2 && value[1] == ':' && (value.Length < 3 || (value[2] != '\\' && value[2] != '/')))
            throw new ArgumentException("Enter a full folder path, such as C:\\Downloads.");
        return Path.GetFullPath(value);
    }

    private void Remember(string folder)
    {
        settings.Remember(folder);
        SaveSettings();
    }

    private void BrowseDestination(object sender, RoutedEventArgs e)
    {
        try
        {
            bool useSubfolder = editingRow?.IsPackage == true && editingRow.Package.UseSubfolder;
            string title = useSubfolder ? "Select parent download folder" : "Select download folder";
            string initialFolder = useSubfolder ? editingRow.Package.Destination : DestinationBox.Text;
            string path = FolderPickerService.Show(this, title, initialFolder);
            if (path != null) SaveProperties(true, path);
        }
        catch (Exception ex) { Inform(ex.Message); }
    }

    private void SubfolderChanged(object sender, RoutedEventArgs e)
    {
        if (updatingProperties || editingRow?.IsPackage != true) return;
        var package = editingRow.Package;
        if (!SaveProperties(true))
        {
            updatingProperties = true;
            Subfolder.IsChecked = package.UseSubfolder;
            updatingProperties = false;
            return;
        }

        package.UseSubfolder = Subfolder.IsChecked == true;
        DestinationBox.Text = package.EffectiveDestination;
        foreach (var file in package.Files) file.DestinationOverride = null;
        foreach (var row in rows.Where(r => r.Package == package)) row.Refresh();
        downloadColumnMinimumsDirty = true;
        UpdateDownloadColumnMinimums();
    }

    private string SelectedArchivePassword()
    {
        if (editingRow == null || DownloadGrid.SelectedItems.Count != 1) return null;
        if (editingRow.File is { } file) return Discovery.ReadNimaArchivePassword(file, editingRow.Package.SourceFor(file));
        var passwords = editingRow.Package.Files.Select(item => Discovery.ReadNimaArchivePassword(item, editingRow.Package.SourceFor(item)))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return passwords.Length == 1 ? passwords[0] : null;
    }

    private void CopyArchivePassword(object sender, RoutedEventArgs e)
    {
        if (SelectedArchivePassword() is not { Length: > 0 } password)
        {
            CopyArchivePasswordButton.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(password);
            LinksStatus.Text = "Archive password copied.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            LinksStatus.Text = "The clipboard is busy. Try copying the archive password again.";
        }
    }

    private void DownloadClick(object sender, RoutedEventArgs e)
    {
        DownloadGrid.Focus();
        if (!SaveProperties(true)) return;
        var selection = DownloadTargets().Where(x => !x.File.Busy).ToArray();
        foreach (var (package, file) in selection.Where(item => item.File.EngineHost == "linkcrawlerretry"))
            _ = RetryImportedDiscovery(package, file);
        selection = selection.Where(item => item.File.EngineHost != "linkcrawlerretry").ToArray();
        if (selection.Length == 0) return;
        if (!session.Keys.Any(file => file.Busy))
        {
            session.Clear();
            speedSamples.Clear();
            throughputSamples.Clear();
            throughputBaseline = (MonotonicSeconds(), transfers.PayloadBytesReceived);
            sessionStartBytes = throughputBaseline.Bytes;
            currentDownloadSpeed = 0;
            sessionPeakSpeed = 0;
            sessionSpeedHistory.Clear();
            sessionSpeedHistory.Add((0, 0));
            chartSessionStartedAt = MonotonicSeconds();
            sessionClock.Restart();
        }
        foreach (var (package, file) in selection) session[file] = package;
        var startingPackages = selection.Select(item => item.Package).ToHashSet();
        foreach (var row in rows.Where(row => row.IsPackage && startingPackages.Contains(row.Package)))
            row.CapturePackageSize();
        foreach (var package in startingPackages)
        {
            var account = AccountFor(package);
            if (account != package.Account) package.SetAccountStatus(AccountState.None);
            package.Account = account;
        }
        transfers.Start(selection);
        downloadColumnMinimumsDirty = true;
        UpdateTransfers();
    }

    private async Task RetryImportedDiscovery(Package package, DownloadFile file)
    {
        var source = Discovery.ReadCrawlerRetryAddress(file, file.SourceOverride ?? (package.Files.Count == 1 ? package.Source : null));
        if (source == null || file.ResumeId == null)
        {
            SetCloudTransferError(package, file, "The saved discovery entry has no usable original link.");
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        crawlerRetries.Add(file, (cancellation, completion));
        file.State = TransferState.Queued;
        file.Error = null;
        UpdateTransfers();
        try
        {
            var account = file.SelectedCloudAccount != null
                ? CloudAccountFor(file.SelectedCloudProvider, file.SelectedCloudAccount)
                : file.FileAccount is { } binding ? settings.Accounts.FirstOrDefault(binding.Matches) : AccountFor(source);
            if (account == null && (file.RequiresAccount || file.SelectedCloudAccount != null || file.FileAccount != null) ||
                file.FileAccount?.Matches(account) == false)
            {
                SetCloudTransferError(package, file, "Select the saved account for this discovery entry.");
                return;
            }
            string destination = package.DestinationFor(file);
            var discovered = await Task.Run(() =>
                discovery.DiscoverPackages(source, destination, account, account?.ArchiveOptions, cancellation.Token));
            cancellation.Token.ThrowIfCancellationRequested();
            if (!packages.Contains(package) || !package.Files.Contains(file)) return;
            var candidates = discovered.SelectMany(result => result.Files).Where(item => item.Url != null &&
                item.EngineHost != "linkcrawlerretry" && !item.HasPendingCloudTransfer)
                .GroupBy(item => (item.Url.AbsoluteUri, item.RelativeFolder, item.Name)).Select(group => group.First()).ToArray();
            if (candidates.Length == 0)
            {
                SetCloudTransferError(package, file, "No downloadable files were found at the original link.");
                return;
            }
            if (string.IsNullOrEmpty(file.DestinationOverride) && !string.IsNullOrEmpty(file.RelativeFolder))
                foreach (var candidate in candidates)
                    candidate.RelativeFolder = Path.Combine(file.RelativeFolder, candidate.RelativeFolder ?? "");
            FinishCloudTransfer(package, file, candidates, item => $"{item.Url.AbsoluteUri}\n{item.RelativeFolder}\n{item.Name}");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            file.State = TransferState.Stopped;
        }
        catch (Exception ex)
        {
            SetCloudTransferError(package, file, Redact(ex.Message, source));
        }
        finally
        {
            crawlerRetries.Remove(file);
            completion.TrySetResult(true);
            if (!lifetime.IsCancellationRequested) UpdateTransfers();
        }
    }

    private Task StopCrawlerRetry(DownloadFile file)
    {
        if (!crawlerRetries.TryGetValue(file, out var retry)) return Task.CompletedTask;
        file.State = TransferState.Stopping;
        retry.Cancellation.Cancel();
        return retry.Completion.Task;
    }

    private void StopClick(object sender, RoutedEventArgs e)
    {
        var selected = SelectedFiles(true).Select(item => item.File).ToArray();
        foreach (var file in selected) _ = StopCrawlerRetry(file);
        transfers.Stop(selected);
        downloadColumnMinimumsDirty = true;
        UpdateTransfers();
        DownloadGrid.Focus();
    }

    private async void QueueKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || editingRow == null) return;
        e.Handled = true;
        if (!e.IsRepeat) await DeleteSelection();
    }

    private void DownloadRowBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed && sender is DataGridRow { IsMouseOver: true } &&
            FindDownloadCell(e.TargetObject) is { IsMouseOver: true })
            e.Handled = true;
    }

    private static DataGridCell FindDownloadCell(DependencyObject element)
    {
        while (element is Visual && element is not DataGridCell)
            element = VisualTreeHelper.GetParent(element);
        return element as DataGridCell;
    }

    private void DownloadGridPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None ||
            !IsSelectedPackageRowClick(e.OriginalSource as DependencyObject)) return;
        DownloadGrid.Focus();
        DownloadGrid.UnselectAll();
        e.Handled = true;
    }

    private bool IsSelectedPackageRowClick(DependencyObject source)
    {
        if (source == null || DownloadGrid.SelectedItems.Count != 1 ||
            ItemsControl.ContainerFromElement(DownloadGrid, source) is not DataGridRow
                { IsSelected: true, Item: DownloadRow { IsPackage: true } } row) return false;
        for (var element = source; element is Visual && element != row; element = VisualTreeHelper.GetParent(element))
            if (element is ButtonBase) return false;
        return true;
    }

    private void DownloadGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left ||
            FindDownloadFolderRow(e.OriginalSource as DependencyObject) is not { } row) return;
        e.Handled = true;
        try
        {
            string folder = ValidateFolder(row.Destination);
            if (!Directory.Exists(folder))
            {
                Inform($"This folder does not exist yet.{Environment.NewLine}{folder}");
                return;
            }
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Inform($"Could not open the download folder.{Environment.NewLine}{ex.Message}");
        }
    }

    private DownloadRow FindDownloadFolderRow(DependencyObject source)
    {
        if (source == null ||
            ItemsControl.ContainerFromElement(DownloadGrid, source) is not DataGridRow { Item: DownloadRow row } ||
            row.IsPackage && FindDownloadCell(source)?.Column != SaveToColumn) return null;
        return row;
    }

    private void FileChanged(Package package, DownloadFile file)
    {
        if (file.State == TransferState.Complete)
        {
            var row = rows.FirstOrDefault(r => r.File == file);
            if (row != null) rows.Remove(row);
            RefreshOpenSiteProfiles();
        }
        if (file.State == TransferState.Complete
            && !package.Files.Any(removingDownloads.Contains)
            && !package.Files.Any(f => f.Busy || f.State is TransferState.Failed or TransferState.Stopped)
            && !VisibleDownloadFiles(package).Any())
            RemoveDownloadPackage(package);
        if (closingAfterStop && transfers.ActiveCount == 0) Dispatcher.BeginInvoke(new Action(Close));
        if (transfers.ActiveCount == 0) ApplyDownloadSort();
        downloadColumnMinimumsDirty = true;
        UpdateSelection();
        UpdateTransfers();
    }

    private void UpdateTransfers()
    {
        transfers.RecordWaiting();
        UpdateActivityPane();
        if (sessionClock.IsRunning && !session.Keys.Any(f => f.Busy))
        {
            UpdateSpeedGraph();
            sessionClock.Stop();
            UpdateDownloadStatistics();
        }
        foreach (var row in rows)
            if (row.IsPackage && row.Package.Started || row.File != null && session.ContainsKey(row.File)) row.Refresh();
        if (transfers.ActiveCount > 0)
        {
            ApplyDownloadSort();
            downloadColumnMinimumsDirty = true;
        }
        UpdateDownloadColumnMinimums();
        UpdateActionButtons();
        UpdateOverview();
    }

    private void UpdateDownloadStatistics()
    {
        var tracked = session.Keys.ToArray();
        long received = tracked.Sum(f => f.Received);
        double speed = sessionClock.IsRunning ? currentDownloadSpeed : 0;
        int complete = tracked.Count(f => f.State == TransferState.Complete);
        int active = transfers.ActiveCount;
        bool batchFinished = complete == tracked.Length;
        MasterProgress.Value = batchFinished ? 0 : DownloadRow.KnownSizeProgress(tracked);
        ProgressSummary.Text = batchFinished ? "" : $"{complete:N0} of {tracked.Length:N0} verified";
        double elapsed = sessionClock.Elapsed.TotalSeconds;
        long sessionBytes = transfers.PayloadBytesReceived - sessionStartBytes;
        double averageSpeed = elapsed > 0 ? sessionBytes / elapsed : 0;
        string average = sessionBytes > 0 && elapsed > 0 ? $"{Display.Bytes(averageSpeed)}/s" : "—";
        string peak = sessionPeakSpeed > 0 ? $"{Display.Bytes(sessionPeakSpeed)}/s" : "—";
        RateSummary.Text = $"{Display.Bytes(speed)}/s  ·  Avg {average}  ·  Peak {peak}";

        var pendingByPackage = session.GroupBy(entry => entry.Value, entry => entry.Key)
            .Select(group =>
            {
                var pending = group.Where(file => file.Busy && file.State != TransferState.Stopping).ToArray();
                return new
                {
                    Package = group.Key,
                    PendingCount = pending.Length,
                    HasActiveTransfer = pending.Any(file => file.State is TransferState.Downloading or TransferState.Verifying),
                    Speed = pending.Sum(file => file.Speed),
                    Remaining = pending.Sum(file => Math.Max(0, file.Size.GetValueOrDefault() - file.Received)),
                    UnknownSize = pending.Any(file => !file.Size.HasValue)
                };
            })
            .Where(work => work.PendingCount > 0)
            .ToDictionary(work => work.Package);

        string Estimate(long bytes, double rate, bool unknownSize)
        {
            double roundedRate = Display.RoundDownToWholeByteUnit(rate);
            return sessionClock.IsRunning && roundedRate > 0 && !unknownSize
                ? Display.Time(bytes / roundedRate)
                : "—";
        }

        long remainingBytes = pendingByPackage.Values.Sum(work => work.Remaining);
        bool unknown = pendingByPackage.Values.Any(work => work.UnknownSize);
        string remaining = unknown ? "—" : Display.Bytes(remainingBytes);
        double progressAverage = elapsed > 0 ? received / elapsed : 0;
        string eta = pendingByPackage.Count == 0 ? "—" : Estimate(remainingBytes, progressAverage, unknown);

        foreach (var row in rows.Where(row => row.IsPackage))
        {
            pendingByPackage.TryGetValue(row.Package, out var work);
            row.SamplePackageSpeed(work?.HasActiveTransfer == true ? work.Speed : (double?)null);
            string packageEta = work == null ? "—"
                : pendingByPackage.Count == 1 ? eta
                : Estimate(work.Remaining, row.AveragePackageSpeed, work.UnknownSize);
            if (row.SetPackageEta(packageEta)) downloadColumnMinimumsDirty = true;
        }
        UpdateDownloadColumnMinimums();
        StatisticsLabel.Text = $"{Display.Bytes(speed)}/s   ·   {Display.Bytes(received)} downloaded   ·   {remaining} remaining   ·   ETA {eta}   ·   {active} active / {transfers.ConnectionCount} connections";
    }

    private void OpenSessionHistory(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount != 1) return;

        if (sessionHistoryWindow != null)
        {
            if (sessionHistoryWindow.WindowState == WindowState.Minimized)
                sessionHistoryWindow.WindowState = WindowState.Normal;
            sessionHistoryWindow.Activate();
            return;
        }

        var historyWindow = new SessionHistoryWindow { Owner = this, FontFamily = FontFamily };
        RestoreChartHistoryPlacement(historyWindow);
        historyWindow.SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(historyWindow, !settings.Light);
        historyWindow.StateChanged += (_, _) => RefreshSessionHistory();
        historyWindow.Closing += (_, _) =>
        {
            RememberChartHistoryPlacement(historyWindow);
            SaveSettings();
        };
        historyWindow.Closed += (_, _) => sessionHistoryWindow = null;
        sessionHistoryWindow = historyWindow;
        RefreshSessionHistory();
        historyWindow.Show();
    }

    private void RestoreChartHistoryPlacement(SessionHistoryWindow window)
    {
        var saved = settings.ChartHistoryPlacement;
        if (saved == null || saved.Width < window.MinWidth || saved.Height < window.MinHeight) return;

        var desktop = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var bounds = new Rect(saved.Left, saved.Top, saved.Width, saved.Height);
        Rect visible = Rect.Intersect(bounds, desktop);
        if (visible.IsEmpty || visible.Width < 80 || visible.Height < 65) return;

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = saved.Left;
        window.Top = saved.Top;
        window.Width = Math.Min(saved.Width, desktop.Width);
        window.Height = Math.Min(saved.Height, desktop.Height);
        if (saved.Maximized) window.WindowState = WindowState.Maximized;
    }

    private void RememberChartHistoryPlacement(SessionHistoryWindow window)
    {
        Rect bounds = window.WindowState == WindowState.Normal
            ? new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight)
            : window.RestoreBounds;
        if (bounds.IsEmpty || bounds.Width < window.MinWidth || bounds.Height < window.MinHeight) return;

        settings.ChartHistoryPlacement = new AppSettings.ChartWindowPlacement
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            Maximized = window.WindowState == WindowState.Maximized
        };
    }

    private static double MonotonicSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private void RefreshSessionHistory()
    {
        if (sessionHistoryWindow is not { WindowState: not WindowState.Minimized } historyWindow) return;
        double elapsed = sessionSpeedHistory.Count == 0 ? 0 : sessionSpeedHistory[sessionSpeedHistory.Count - 1].Time;
        historyWindow.ShowHistory(sessionSpeedHistory, elapsed, sessionPeakSpeed);
    }

    private double SampleDownloadSpeed(double now)
    {
        if (!sessionClock.IsRunning) return 0;

        long bytes = transfers.PayloadBytesReceived;
        throughputSamples.Enqueue((now, bytes));
        while (throughputSamples.Peek().Time <= now - 1)
            throughputBaseline = throughputSamples.Dequeue();

        return (bytes - throughputBaseline.Bytes) / Math.Max(.001, now - throughputBaseline.Time);
    }

    private void UpdateSpeedGraph()
    {
        double now = MonotonicSeconds();
        double speed = currentDownloadSpeed = SampleDownloadSpeed(now);
        sessionPeakSpeed = Math.Max(sessionPeakSpeed, speed);
        speedSamples.Enqueue((now, speed));
        if (sessionSpeedHistory.Count > 0 && (sessionClock.IsRunning || sessionSpeedHistory[sessionSpeedHistory.Count - 1].Speed != 0))
        {
            sessionSpeedHistory.Add((now - chartSessionStartedAt, speed));
            RefreshSessionHistory();
        }
        while (speedSamples.Peek().Time < now - ChartHistorySlider.Maximum) speedSamples.Dequeue();
        if (!RateCanvas.IsVisible) return;

        double history = settings.ChartHistorySeconds;
        double start = now - history;
        double maximum = Math.Max(1, sessionPeakSpeed);
        double width = RateCanvas.ActualWidth;
        double height = Math.Max(0, RateCanvas.ActualHeight - 2);
        var points = new PointCollection();
        foreach (var sample in speedSamples.SkipWhile(sample => sample.Time < start))
            points.Add(new Point(width * (sample.Time - start) / history, height * (1 - sample.Speed / maximum)));
        points.Freeze();
        RateLine.Points = points;
    }

    private void RestorePlacement()
    {
        if (settings.Width >= MinWidth && settings.Height >= MinHeight)
        {
            Rect bounds = new(settings.Left, settings.Top, settings.Width, settings.Height);
            Rect desktop = new(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            var intersection = Rect.Intersect(bounds, desktop);
            if (!intersection.IsEmpty && intersection.Width >= 80 && intersection.Height >= 65)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = settings.Left;
                Top = settings.Top;
                Width = Math.Min(settings.Width, desktop.Width);
                Height = Math.Min(settings.Height, desktop.Height);
            }
        }
        if (settings.LinksWidth >= LinksColumn.MinWidth) LinksColumn.Width = new GridLength(Math.Min(settings.LinksWidth, Width - 560));
        if (settings.TypesWidth >= TypesColumn.MinWidth) TypesColumn.Width = new GridLength(Math.Min(settings.TypesWidth, Width - LinksColumn.Width.Value - 360));
        if (settings.PropertiesHeight >= PropertiesRow.MinHeight) PropertiesRow.Height = new GridLength(Math.Min(settings.PropertiesHeight, Height - 260));
        if (settings.Maximized) WindowState = WindowState.Maximized;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (removingDownloads.Count > 0)
        {
            e.Cancel = true;
            closeAfterRemoval = true;
            return;
        }
        if (transfers != null && transfers.ActiveCount > 0)
        {
            e.Cancel = true;
            if (!closingAfterStop && Confirm("Stop active downloads?", "Active transfers will stop. Files that support resume can continue when you reopen Download Manager.", "Stop and close"))
            {
                closingAfterStop = true;
                transfers.Stop(packages.SelectMany(p => p.Files).ToArray());
            }
            return;
        }
        lifetime.Cancel();
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        settings.Left = bounds.Left;
        settings.Top = bounds.Top;
        settings.Width = bounds.Width;
        settings.Height = bounds.Height;
        settings.Maximized = WindowState == WindowState.Maximized;
        settings.LinksWidth = LinksColumn.ActualWidth;
        settings.TypesWidth = TypesColumn.ActualWidth;
        settings.PropertiesHeight = PropertiesRow.ActualHeight;
        if (sessionHistoryWindow != null) RememberChartHistoryPlacement(sessionHistoryWindow);
        SaveSettings();
        timer?.Stop();
        statisticsTimer?.Stop();
        graphTimer?.Stop();
        discovery.Dispose();
        base.OnClosing(e);
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void MaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private void SaveSettings()
    {
        RememberDownloadColumnWidths();
        var quotas = settings.Accounts.Select(account => account.NewsSettings?.Quota)
            .Where(quota => quota != null).Select(quota => (Quota: quota, Bytes: quota.ReceivedBytes)).ToArray();
        try
        {
            settings.Save();
            foreach (var entry in quotas) entry.Quota.MarkSaved(entry.Bytes);
            lastQuotaSave = MonotonicSeconds();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LinksStatus.Text = "Settings could not be saved. " + ex.Message;
        }
    }
}
