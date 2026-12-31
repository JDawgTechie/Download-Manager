using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.VisualBasic.FileIO;

namespace DownloadManager;

public partial class MainWindow
{
    private void ToggleSettings(object sender, RoutedEventArgs e)
    {
        bool show = SettingsView.Visibility != Visibility.Visible;
        if (show)
        {
            if (!SaveProperties(true)) return;
            GlobalDestination.ItemsSource = settings.History.ToArray();
            GlobalDestination.Text = settings.Destination;
            RefreshSiteProfileOrder();
        }
        else if (!ApplyGlobal(true)) return;

        SettingsView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Workspace.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        SettingsGlyph.Text = show ? "\uE72B" : "\uE713";
        SettingsButton.ToolTip = show ? "Return" : "Settings";
        AutomationProperties.SetName(SettingsButton, (string)SettingsButton.ToolTip);
    }

    private void ThemeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        settings.Light = ThemeToggle.IsChecked != true;
        ThemeLabel.Text = settings.Light ? "Light" : "Dark";
        ThemeService.Apply(!settings.Light);
        ThemeService.ApplyTitleBar(this, !settings.Light);
        SaveSettings();
    }

    private void SaveGlobal(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!GlobalDestination.IsDropDownOpen) ApplyGlobal();
    }
    private void GlobalDropDownClosed(object sender, EventArgs e)
    {
        RestoreFolderEditor((ComboBox)sender);
        ApplyGlobal();
    }
    private void GlobalKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplyGlobal(true);
    }

    private bool ApplyGlobal(bool notify = false)
    {
        try
        {
            string folder = ValidateFolder(GlobalDestination.Text);
            if (string.Equals(folder, settings.Destination, StringComparison.OrdinalIgnoreCase)) return true;
            settings.Destination = folder;
            Remember(folder);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            if (notify) Inform(ex.Message);
            return false;
        }
    }

    private void AccountsResizeDelta(object sender, DragDeltaEventArgs e) => ResizeAccountsGrid(e.VerticalChange);

    private void AccountsResizeCompleted(object sender, DragCompletedEventArgs e) => SaveSettings();

    private void AccountsResizeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down)) return;
        e.Handled = true;
        ResizeAccountsGrid(e.Key == Key.Down ? AccountGrid.RowHeight : -AccountGrid.RowHeight);
        SaveSettings();
    }

    private void ResizeAccountsGrid(double change)
    {
        double height = double.IsNaN(AccountGrid.Height) ? AccountGrid.ActualHeight : AccountGrid.Height;
        AccountGrid.MaxHeight = double.PositiveInfinity;
        settings.AccountsGridHeight = AccountGrid.Height = Math.Max(AccountGrid.MinHeight, height + change);
    }

    private void ChartSettingsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (graphTimer == null) return;
        int updatesPerSecond = (int)ChartUpdatesSlider.Value;
        if (updatesPerSecond != settings.ChartUpdatesPerSecond)
            graphTimer.Interval = TimeSpan.FromSeconds(1.0 / updatesPerSecond);
        settings.ChartUpdatesPerSecond = updatesPerSecond;
        settings.ChartHistorySeconds = (int)ChartHistorySlider.Value;
        if (Mouse.Captured is not Thumb { IsDragging: true }) SaveSettings();
    }

    private void BrowseGlobal(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = FolderPickerService.Show(this, "Select Download Folder", GlobalDestination.Text);
            if (path == null) return;
            GlobalDestination.Text = path;
            ApplyGlobal(true);
        }
        catch (Exception ex) { Inform(ex.Message); }
    }

    private TextBox PopulateArchiveOrgSettings(StackPanel panel, ArchiveOrgSettings options)
    {
        var fileTypes = new WrapPanel();
        foreach (ArchiveFileType type in Enum.GetValues(typeof(ArchiveFileType)))
        {
            var check = new CheckBox { Content = ArchiveOrgSettings.Label(type), IsChecked = options.FileTypes.Contains(type),
                Margin = new Thickness(0, 3, 14, 3) };
            check.Checked += (_, _) => options.FileTypes.Add(type);
            check.Unchecked += (_, _) => options.FileTypes.Remove(type);
            fileTypes.Children.Add(check);
        }
        AddField(panel, "File Crawler: Select Types To Crawl", new ContentControl { Content = fileTypes });
        AddChoice("File Crawler: How To Treat Links Of Deselected Types?", "Add links disabled", "Do not add links",
            options.SkipDeselectedTypes, value => options.SkipDeselectedTypes = value);
        AddChoice("File Crawler: What To Do When A File Or Folder Path Is Not Found?", "Add all selected items", "Display added URL as offline",
            options.MissingPathIsOffline, value => options.MissingPathIsOffline = value);
        AddChoice("File Crawler: Single-File Folder Structure", "Preserve folder structure", "Save directly to destination",
            options.FlattenSingleFile, value => options.FlattenSingleFile = value);
        AddChoice("Playlist Filename Scheme", "Track number, title and artist", "Original filenames",
            options.OriginalPlaylistFilenames, value => options.OriginalPlaylistFilenames = value);
        var playlistMode = new ComboBox
        {
            ItemsSource = new[] { "Auto", "Playlist only", "Playlist and selected file types", "Selected file types only" },
            SelectedIndex = (int)options.PlaylistMode
        };
        AddField(panel, "Playlist Crawl Mode", playlistMode);
        playlistMode.SelectionChanged += (_, _) => options.PlaylistMode = (ArchivePlaylistMode)playlistMode.SelectedIndex;

        var bookQuality = new Slider
        {
            Style = (Style)FindResource("SettingsSlider"), Minimum = 0, Maximum = 10, TickFrequency = 1,
            IsSnapToTickEnabled = true, Width = 200, HorizontalAlignment = HorizontalAlignment.Left,
            Value = options.BookImageQuality, AutoToolTipPlacement = AutoToolTipPlacement.TopLeft, AutoToolTipPrecision = 0
        };
        var bookQualityLabel = new TextBlock { Text = $"Book Image Quality (0 = highest, 10 = lowest) · {bookQuality.Value:0}" };
        AddField(panel, "", bookQuality, bookQualityLabel);
        bookQuality.ValueChanged += (_, _) =>
        {
            options.BookImageQuality = (int)bookQuality.Value;
            bookQualityLabel.Text = $"Book Image Quality (0 = highest, 10 = lowest) · {bookQuality.Value:0}";
        };
        var bookMode = new ComboBox
        {
            ItemsSource = new[] { "Selected files if available, otherwise loose book pages", "Selected files and loose book pages", "Loose book pages only" },
            SelectedIndex = (int)options.BookMode
        };
        AddField(panel, "Book Crawl Mode", bookMode);
        bookMode.SelectionChanged += (_, _) => { options.BookMode = (ArchiveBookMode)bookMode.SelectedIndex; SaveSettings(); };
        AddChoice("How To Display Unavailable Book Pages", "Display as offline", "Display as online",
            options.ShowUnavailableBookPagesOnline, value => options.ShowUnavailableBookPagesOnline = value);

        var searchLimit = new TextBox { Text = options.SearchResultLimit.ToString(), Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
        AddField(panel, "Search And Profile Crawler: Maximum Results (0 disables it)", searchLimit);
        return searchLimit;

        void AddChoice(string label, string defaultText, string alternate, bool current, Action<bool> apply)
        {
            var choice = new ComboBox { ItemsSource = new[] { defaultText, alternate }, SelectedIndex = current ? 1 : 0 };
            AddField(panel, label, choice);
            choice.SelectionChanged += (_, _) => apply(choice.SelectedIndex == 1);
        }
    }

    private void AddAccountClick(object sender, RoutedEventArgs e) => EditAccount(null);
    private void EditAccountClick(object sender, RoutedEventArgs e)
    {
        if (AccountGrid.SelectedItem is SavedAccount account) EditAccount(account);
    }

    private void AccountRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(AccountGrid, source) is not DataGridRow { Item: SavedAccount account })
            return;

        e.Handled = true;
        EditAccount(account);
    }

    private bool loadingAccountPlugins;

    private async void EditAccount(SavedAccount existing)
    {
        if (loadingAccountPlugins || Discovery.IsPaidCaptchaService(existing?.Provider)) return;
        loadingAccountPlugins = true;
        EngineProvider[] catalog;
        try
        {
            catalog = await discovery.AccountProviders(lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (AccountCheckDetails != null)
            {
                AccountCheckDetails.Text = "Could not open the account dialog. " + ex.Message;
                AccountCheckDetails.Visibility = Visibility.Visible;
            }
            return;
        }
        finally { loadingAccountPlugins = false; }
        if (lifetime.IsCancellationRequested) return;
        UpdateAccountCheckDetails();
        var accountPlugins = catalog.Where(item => item.Account)
            .GroupBy(item => item.Domain, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(items => items.Key, items => items.First(), StringComparer.OrdinalIgnoreCase);
        var providers = new[] { "archive.org", "gofile.io" }.Concat(accountPlugins.Keys)
            .Concat(existing == null ? Array.Empty<string>() : new[] { existing.Provider })
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(domain => domain, StringComparer.OrdinalIgnoreCase).ToArray();
        var provider = new ComboBox { ItemsSource = providers, SelectedItem = existing?.Provider ?? "archive.org" };
        var name = new TextBox { Text = existing?.Name ?? "" };
        var secret = new PasswordBox();
        var enabled = new CheckBox { Content = "Use This Account", IsChecked = existing?.Enabled ?? true, Margin = new Thickness(0, 12, 0, 0) };
        var nameLabel = new TextBlock();
        var secretLabel = new TextBlock();
        var browserSession = new PasswordBox();
        var browserSessionLabel = new TextBlock();
        var driveIndexHost = new TextBox { Text = existing?.DriveIndexHost ?? "" };
        var driveIndexHostLabel = new TextBlock();
        var worldDebridPartnerKey = new PasswordBox();
        var worldDebridPartnerKeyLabel = new TextBlock();
        var guidance = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var browse = new Button { Content = "Open Site In Browser", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        error.SetResourceReference(TextBlock.ForegroundProperty, "DangerTextBrush");
        var fields = new StackPanel();
        TextBox providerSearch = existing == null ? AddAccountProviderSearch(fields, provider, providers, name) : null;
        AddField(fields, "Domain", provider);
        AddField(fields, "", name, nameLabel);
        AddField(fields, "", secret, secretLabel);
        AddField(fields, "Browser Session Cookie", browserSession, browserSessionLabel);
        AddField(fields, "Index Hostname", driveIndexHost, driveIndexHostLabel);
        AddField(fields, "Approved Partnership Key", worldDebridPartnerKey, worldDebridPartnerKeyLabel);
        var newsEditor = new UsenetAccountEditor();
        fields.Children.Add(newsEditor.Panel);
        var usenextHighSpeed = new CheckBox
        {
            Content = "Use High-Speed Data Allowance",
            IsChecked = existing?.NewsHost == Discovery.UsenextHighSpeed
        };
        fields.Children.Add(usenextHighSpeed);
        var xsUsenetMigrated = new CheckBox
        {
            Content = "Use The EasyUsenet Server For This Account",
            IsChecked = existing?.NewsHost == Discovery.EasyUsenetReader
        };
        fields.Children.Add(xsUsenetMigrated);
        fields.Children.Add(guidance);
        fields.Children.Add(browse);
        fields.Children.Add(enabled);
        ArchiveOrgSettings archiveOptions = existing?.ArchiveOptions?.Copy() ?? new ArchiveOrgSettings();
        StackPanel archiveFields = null;
        TextBox archiveSearchLimit = null;
        if (existing != null)
        {
            archiveFields = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
            var heading = new TextBlock { Text = "Archive.org Settings", FontWeight = FontWeights.SemiBold };
            archiveFields.Children.Add(heading);
            archiveSearchLimit = PopulateArchiveOrgSettings(archiveFields, archiveOptions);
            fields.Children.Add(archiveFields);
        }

        bool HasFeature(string domain, string feature) =>
            domain != null && accountPlugins.TryGetValue(domain, out var plugin) && plugin.Features.Contains(feature);
        bool ApiKeyOnly(string domain) => domain is not ("archive.org" or "gofile.io" or Discovery.AllDebrid) && HasFeature(domain, "API_KEY_LOGIN");

        string AccountIdentifierLabel(string domain)
        {
            if (domain == null || domain == "gofile.io" || HasFeature(domain, "COOKIE_LOGIN_ONLY")) return "Account Name";
            if (domain == Discovery.Cboxera || Discovery.UsesEmailLogin(domain) || HasFeature(domain, "USERNAME_IS_EMAIL"))
                return "Email Address";
            return Discovery.UsesUsernameLogin(domain) || HasFeature(domain, "HTTP_BASIC") ? "Username" : "Account Name";
        }

        void SetLabels()
        {
            string domain = (string)provider.SelectedItem;
            bool archive = domain == "archive.org";
            bool goFile = domain == "gofile.io";
            bool realDebrid = domain == Discovery.RealDebrid;
            bool allDebrid = domain == Discovery.AllDebrid;
            bool putIo = domain == Discovery.PutIo;
            bool abbyWinters = domain == Discovery.AbbyWinters;
            bool adultEmpire = domain == Discovery.AdultEmpire;
            bool portalSignIn = domain is Discovery.BangBros or Discovery.BiEmpire or Discovery.BentBox;
            bool memberCookie = abbyWinters || adultEmpire || portalSignIn;
            bool abstream = domain == Discovery.Abstream;
            bool cboxera = domain == Discovery.Cboxera;
            bool apiKey = allDebrid || ApiKeyOnly(domain);
            nameLabel.Text = AccountIdentifierLabel(domain);
            secretLabel.Text = domain == Discovery.Ddownload ? "API Key (optional)"
                : domain is Discovery.Hanime or Discovery.Instagram or Discovery.Issuu or Discovery.YouTube ? "Browser Session Cookies"
                : domain is Discovery.BoxAccount or Discovery.OneDrive ? "Access Token"
                : domain == Discovery.DebridLink ? "Personal API Key"
                : domain == Discovery.Reddit ? "OAuth Token Or Browser Cookies"
                : domain == Discovery.XPosts ? "API Access Token Or Browser Cookies"
                : domain == Discovery.GoPro ? "Cloud API Access Token (optional)" : archive ? "Password Or Browser Cookie" : goFile ? "API Token" : putIo ? "OAuth Token"
                : domain is "1fichier.com" or "4share.vn" ? "Password, API Key, Or Browser Cookie" : apiKey ? "API Key:"
                : cboxera ? "Password Or Saved Token (optional)" : portalSignIn ? "Password"
                : HasFeature(domain, "COOKIE_LOGIN_ONLY") ? "Cookies:"
                : HasFeature(domain, "COOKIE_LOGIN_OPTIONAL") ? "Password Or Cookies" : "Password";
            name.Visibility = nameLabel.Visibility = ApiKeyOnly(domain) ? Visibility.Collapsed : Visibility.Visible;
            secret.Visibility = secretLabel.Visibility = realDebrid ? Visibility.Collapsed : Visibility.Visible;
            browserSessionLabel.Text = abstream ? "API Key" : cboxera ? "Browser Session Token" : "Browser Session Cookie";
            browserSession.Visibility = browserSessionLabel.Visibility = memberCookie || abstream || cboxera ? Visibility.Visible : Visibility.Collapsed;
            driveIndexHost.Visibility = driveIndexHostLabel.Visibility = domain == Discovery.DriveIndexProvider ? Visibility.Visible : Visibility.Collapsed;
            worldDebridPartnerKey.Visibility = worldDebridPartnerKeyLabel.Visibility = domain == Discovery.WorldDebrid ? Visibility.Visible : Visibility.Collapsed;
            bool editingSameProvider = existing?.Provider == (string)provider.SelectedItem;
            guidance.Text = adultEmpire ? "Enter your Adult Empire password or paste the Cookie header from your browser session."
                : domain == Discovery.YouTube ? "Account Name is a label in Download Manager. Enter cookies for your existing YouTube session."
                : portalSignIn ? "If the member site asks you to verify your sign-in, finish in the browser and paste the Cookie header here."
                : memberCookie ? "Sign in on the member site and paste the Cookie header from your own browser session."
                : abstream ? "Enter your Abstream password, paste a browser Cookie header, or use an API key."
                : cboxera ? "Sign in on Cboxera in your browser. Paste a session token to generate links in the app, or complete the link in your browser."
                : domain == Discovery.CtFile ? "Enter a WebDAV password for WebDAV locations, or paste a CTFile website session for share links. Complete any download prompts in your browser."
                : domain == Discovery.DailyMotion ? "Enter your Studio credentials as client ID:client secret, a bearer token, or a saved Dailymotion website session."
                : domain == "adultmobile.com" ? "Sign in on the member site, then paste the Cookie header into the account."
                : domain == "alsscan.com" ? "Sign in on ALS Scan, then paste the Cookie header from the ALS Scan page."
                : domain == Discovery.Hanime ? "Sign in to Hanime in your browser and complete any verification. Paste the Cookie header or a cookie export from your Hanime session. You can update this saved account to keep its existing download assignments."
                : domain == Discovery.Imgur ? "Enter your Imgur username and an access token, or enter OAuth client ID | client secret | refresh token for automatic renewal."
                : domain == Discovery.SoundCloud ? "Enter a SoundCloud access token or OAuth client ID | client secret | refresh token for automatic renewal."
                : domain == Discovery.Sketchfab ? "Enter a Sketchfab access token or OAuth client ID | client secret | refresh token for automatic renewal."
                : domain == Discovery.Sendspace ? "Enter a session key, your password prefixed with Password, or a browser Cookie header prefixed with Cookies."
                : domain == Discovery.SaveTvProvider ? "Use an access token, a browser Cookie header prefixed with Cookies, or your website password prefixed with Password:."
                : domain == Discovery.DriveIndexProvider ? "Enter the hostname of the index that uses these credentials. Existing username@hostname entries still work."
                : domain == Discovery.WorldDebrid ? "Enter an access token or a link token. A link token needs the partnership key issued to your integration."
                : domain == Discovery.XPosts ? "Enter an authorized X API access token or paste the cookies from your signed-in x.com browser session."
                : domain == Discovery.XHamster ? "Enter your password or paste cookies from your signed-in browser session. Complete any requested verification in your browser."
                : domain == Discovery.XsUsenet ? "If your XS Usenet account moved to EasyUsenet, select the EasyUsenet server and use your newsreader credentials."
                : domain is Discovery.Instagram or Discovery.Issuu ? "Sign in on the site and paste the Cookie header or a cookie export from that browser session. Keep the same account name to retain existing download assignments."
                : putIo ? "Create a personal OAuth token in your put.io account and paste it here."
                : realDebrid ? "Save the account, then approve access in your browser."
                : domain == Discovery.PCloud ? "Use your pCloud password, a saved browser session export, or an OAuth access token prefixed with Bearer."
                : domain == Discovery.Ddownload ? "Enter your DDownload API key, or use browser sign-in."
                : domain == "1fichier.com" ? "Use your 1fichier email address and password, an API key, or a signed-in Cookie header."
                : domain == "4share.vn" ? "Use your password, an access token prefixed with token:, or a signed-in Cookie header. Finish any website verification in your browser."
                : domain == Discovery.DebridLink ? "Paste the personal API key from your Debrid-Link account."
                : domain is Discovery.GoogleDrive or Discovery.Dropbox
                    ? "Use browser cookies, a Bearer access token, or OAuth client ID | client secret | refresh token."
                : domain == Discovery.GoPro ? "Sign in to your GoPro library in the browser, or enter an authorized Cloud API access token here."
                : domain == Discovery.BoxAccount ? "Enter an authorized Box access token. Update it here when it expires."
                : domain == Discovery.OneDrive ? "Enter an authorized Microsoft Graph access token for your OneDrive account. Update it here when it expires."
                : domain == Discovery.Vimeo ? "Enter a Vimeo API token prefixed with Bearer, or paste a browser session cookie."
                : domain == Discovery.UsenetFarm ? "Use your news server credentials or enter the HTTPS sign-in link in the password field."
                : allDebrid && (!editingSameProvider || string.IsNullOrEmpty(existing.ProtectedSecret))
                ? "Leave the API key blank to sign in in your browser."
                : editingSameProvider
                ? archive ? "Leave the credential blank to keep the saved password or browser cookie for this email address."
                    : "Leave the credential field blank to keep the saved credential."
                : "";
            guidance.Visibility = editingSameProvider || realDebrid || allDebrid || putIo || memberCookie || abstream ||
                domain is "adultmobile.com" or "alsscan.com" or Discovery.Hanime ? Visibility.Visible : Visibility.Collapsed;
            if (domain is Discovery.UsenetFarm or Discovery.Vimeo or Discovery.PCloud or Discovery.GoPro or Discovery.Ddownload or
                Discovery.DebridLink or Discovery.BoxAccount or Discovery.OneDrive or Discovery.GoogleDrive or Discovery.Dropbox or Discovery.Imgur or
                Discovery.Instagram or Discovery.Issuu or Discovery.SaveTvProvider or Discovery.YouTube or "1fichier.com" or "4share.vn")
                guidance.Visibility = Visibility.Visible;
            newsEditor.ShowFor(domain, existing);
            xsUsenetMigrated.Visibility = domain == Discovery.XsUsenet ? Visibility.Visible : Visibility.Collapsed;
            usenextHighSpeed.Visibility = domain == Discovery.Usenext ? Visibility.Visible : Visibility.Collapsed;
            browse.Visibility = domain == Discovery.GenericUsenet ? Visibility.Collapsed : Visibility.Visible;
            if (archiveFields != null) archiveFields.Visibility = archive ? Visibility.Visible : Visibility.Collapsed;
        }
        SetLabels();
        provider.SelectionChanged += (_, _) => SetLabels();
        browse.Click += (_, _) =>
        {
            string domain = (string)provider.SelectedItem;
            string url = domain == "archive.org" ? "https://archive.org/login" : domain == "gofile.io"
                ? "https://gofile.io/myfiles" : domain == Discovery.PutIo ? "https://app.put.io/oauth"
                : domain == Discovery.GoPro ? "https://gopro.com/media-library/"
                : domain == Discovery.AbbyWinters ? "https://www.abbywinters.com/members"
                : domain == Discovery.AdultEmpire ? "https://www.adultempire.com/unlimited/account/signin" : "https://" + domain + "/";
            if (domain == "adultmobile.com") url = "https://site-ma.adultmobile.com/login";
            if (domain == "alsscan.com") url = "https://www.alsscan.com/login";
            if (domain == Discovery.Hanime) url = "https://hanime.tv/login";
            if (domain == Discovery.Instagram) url = "https://www.instagram.com/accounts/login/";
            if (domain == "1fichier.com") url = "https://1fichier.com/console/index.pl";
            if (domain == "4share.vn") url = "https://up.4share.vn/default/login";
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { error.Text = ex.Message; }
        };

        var dialog = CreateDialog(existing == null ? "Add Account" : "Edit Account", fields, "Save", out var accept,
            feedback: error, scrollBody: true);
        ConfigureResizableDialog(dialog, settings.AccountDialogWidth, settings.AccountDialogHeight,
            new Size(existing == null ? 470 : 610, 460),
            size => (settings.AccountDialogWidth, settings.AccountDialogHeight) = (size.Width, size.Height));
        if (existing == null) dialog.Loaded += (_, _) => providerSearch.Focus();
        SavedAccount result = null;
        bool checkAfterSave = false;
        accept.Click += (_, _) =>
        {
            string domain = (string)provider.SelectedItem;
            if (string.IsNullOrEmpty(domain)) return;
            string username = ApiKeyOnly(domain) ? domain : name.Text.Trim();
            bool allDebrid = domain == Discovery.AllDebrid;
            if (allDebrid && username.Length == 0) username = domain;
            if (username.Length == 0 || domain == "archive.org" && !username.Contains("@"))
            {
                error.Text = domain == "archive.org" ? "Enter your Archive.org email address." : AccountIdentifierLabel(domain) switch
                {
                    "Username" => "Enter your username.",
                    "Email Address" => "Enter your email address.",
                    _ => "Enter an account name."
                };
                return;
            }
            bool realDebrid = domain == Discovery.RealDebrid;
            string indexHost = domain == Discovery.DriveIndexProvider ? Discovery.NormalizeDriveIndexHost(driveIndexHost.Text) : null;
            if (domain == Discovery.DriveIndexProvider && indexHost == null)
            {
                int separator = username.LastIndexOf('@');
                if (!string.IsNullOrWhiteSpace(driveIndexHost.Text) || separator < 1 || Discovery.NormalizeDriveIndexHost(username.Substring(separator + 1)) == null)
                {
                    error.Text = "Enter the hostname for this Google Drive index.";
                    return;
                }
            }
            string partnerKey = domain == Discovery.WorldDebrid ? worldDebridPartnerKey.Password.Trim() : "";
            if (partnerKey.Length != 0 && !Discovery.IsWorldDebridPartnerKey(partnerKey))
            {
                error.Text = "Enter the partnership key issued to your World-Debrid integration.";
                return;
            }
            bool publication = domain is Discovery.Instagram or Discovery.Issuu;
            if (domain == Discovery.Hanime && secret.Password.Length > 0 && !Discovery.HasHanimeBrowserSession(secret.Password))
            {
                error.Text = "Paste the Cookie header or a cookie export from your signed-in Hanime session.";
                return;
            }
            string publicationCookie = publication ? Discovery.ReadPublicationSession(secret.Password, domain) : null;
            if (publication && secret.Password.Length > 0 && publicationCookie == null)
            {
                error.Text = "Paste a signed-in browser session for the selected site.";
                return;
            }
            if (publication && publicationCookie == null && existing?.Provider == domain &&
                !string.Equals(existing.Name, username, StringComparison.OrdinalIgnoreCase))
            {
                error.Text = "Paste the browser session for the renamed account.";
                return;
            }
            bool goPro = domain == Discovery.GoPro;
            string goProToken = goPro ? Discovery.NormalizeGoProAccessToken(secret.Password) : null;
            if (goPro && !string.IsNullOrWhiteSpace(secret.Password) && goProToken == null)
            {
                error.Text = "Enter a GoPro Cloud API access token or leave this field blank.";
                return;
            }
            string ddownloadKey = null;
            if (domain == Discovery.Ddownload && !string.IsNullOrWhiteSpace(secret.Password))
            {
                ddownloadKey = Discovery.ReadDdownloadApiKeyEntry(secret.Password);
                if (ddownloadKey == null)
                {
                    error.Text = "Enter a valid DDownload API key.";
                    return;
                }
            }
            bool memberSession = domain is Discovery.AbbyWinters or Discovery.AdultEmpire or Discovery.BangBros or
                Discovery.BiEmpire or Discovery.BentBox;
            string sessionCookie = memberSession ? browserSession.Password.Trim() : "";
            if (memberSession)
                sessionCookie = Discovery.ReadAbbyWintersCookieHeader(sessionCookie);
            string abstreamKey = domain == Discovery.Abstream ? browserSession.Password.Trim() : "";
            string cboxeraToken = domain == Discovery.Cboxera ? browserSession.Password.Trim() : "";
            if (sessionCookie.Length > 0 && !Discovery.IsAbbyWintersCookie(sessionCookie))
            {
                error.Text = "Paste the value of your browser’s Cookie header.";
                return;
            }
            if (abstreamKey.Length > 0 && !Discovery.IsAbstreamKey(abstreamKey))
            {
                error.Text = "Enter the API key from your Abstream account.";
                return;
            }
            if (cboxeraToken.Length > 0 && Discovery.ReadCboxeraToken(cboxeraToken) == null)
            {
                error.Text = "Enter a valid Cboxera browser session token.";
                return;
            }
            if (!realDebrid && !allDebrid && !goPro && domain is not (Discovery.Ddownload or Discovery.Cboxera) && secret.Password.Length == 0 && sessionCookie.Length == 0 && abstreamKey.Length == 0 && (existing == null || existing.Provider != domain ||
                domain == "archive.org" && !username.Equals(existing.Name, StringComparison.OrdinalIgnoreCase)))
            {
                error.Text = domain == "archive.org" ? "Enter your Archive.org password or browser cookie." : domain == "gofile.io"
                    ? "Enter your GoFile API token." : domain == Discovery.PutIo ? "Enter your put.io OAuth token."
                    : domain == Discovery.YouTube ? "Enter your YouTube browser session cookies." : "Enter the account credential.";
                return;
            }
            if (settings.Accounts.Any(a => a != existing && a.Provider == domain && a.Name.Equals(username, StringComparison.OrdinalIgnoreCase)))
            {
                error.Text = "This account is already saved.";
                return;
            }
            if (domain == "archive.org" && archiveSearchLimit != null)
            {
                if (!int.TryParse(archiveSearchLimit.Text, out int limit) || limit < 0)
                {
                    error.Text = "Enter a whole number of zero or more for the search result limit.";
                    archiveSearchLimit.Focus();
                    return;
                }
                archiveOptions.SearchResultLimit = limit;
            }

            UsenetServerSettings newsSettings = null;
            if (Discovery.IsUsenetProvider(domain))
            {
                try { newsSettings = newsEditor.Read(domain); }
                catch (FormatException invalid) { error.Text = invalid.Message; return; }
            }
            bool customNews = domain == Discovery.GenericUsenet;
            bool usenext = domain == Discovery.Usenext;
            bool xsUsenet = domain == Discovery.XsUsenet;
            bool retainGiganews = domain == Discovery.Giganews && existing?.Provider == domain;
            bool retainHitNews = domain == Discovery.HitNews && existing?.Provider == domain;
            bool retainILoad = domain == Discovery.ILoadUsenet && existing?.Provider == domain;
            bool retainEweka = domain == Discovery.Eweka && existing?.Provider == domain;
            bool retainFreeDiscussions = domain == Discovery.FreeDiscussions && existing?.Provider == domain;
            string host = customNews ? newsSettings.Host :
                xsUsenet && xsUsenetMigrated.IsChecked == true ? Discovery.EasyUsenetReader :
                usenext && usenextHighSpeed.IsChecked == true ? Discovery.UsenextHighSpeed :
                retainHitNews || retainILoad || retainEweka || retainFreeDiscussions ? existing.NewsHost : null;
            bool easyUsenet = xsUsenet && host == Discovery.EasyUsenetReader;
            if (easyUsenet && secret.Password.Length == 0 && existing?.NewsHost != Discovery.EasyUsenetReader &&
                string.IsNullOrEmpty(existing?.ProtectedNewsServicePassword))
            {
                error.Text = "Enter the EasyUsenet newsreader password to switch servers.";
                secret.Focus();
                return;
            }
            if (xsUsenet && !easyUsenet && existing?.NewsHost == Discovery.EasyUsenetReader &&
                string.IsNullOrEmpty(existing.ProtectedSecret) && secret.Password.Length == 0)
            {
                error.Text = "Enter the XS Usenet newsreader password to switch servers.";
                secret.Focus();
                return;
            }
            int port = customNews ? newsSettings.Port :
                retainGiganews || retainHitNews || retainILoad || retainEweka || retainFreeDiscussions ? existing.NewsPort : 0;
            bool plaintext = customNews && newsSettings.UseTls == false ||
                (retainGiganews || retainHitNews || retainILoad || retainEweka || retainFreeDiscussions) && existing.NewsPlaintext;
            bool newsEndpointChanged = newsSettings != null &&
                (existing != null && (existing.NewsSettings?.Host != newsSettings.Host ||
                    (existing.NewsSettings?.Port ?? existing.NewsPort) != newsSettings.Port ||
                    (existing.NewsSettings?.CertificateVerification ?? "Strict") != newsSettings.CertificateVerification ||
                    Discovery.UsesPlaintextNews(existing) == newsSettings.UseTls));
            bool useAccount = enabled.IsChecked == true;
            bool credentialsChanged = existing == null || existing.Provider != domain ||
                existing.Name != username || (usenext || xsUsenet) && existing.NewsHost != host || !realDebrid && secret.Password.Length > 0 || sessionCookie.Length > 0 || abstreamKey.Length > 0 || cboxeraToken.Length > 0 ||
                domain == Discovery.DriveIndexProvider && existing.DriveIndexHost != indexHost || partnerKey.Length > 0;
            result = credentialsChanged
                ? new SavedAccount { Provider = domain, Name = username,
                    ProtectedSecret = existing?.Provider == domain ? existing.ProtectedSecret : null, Status = "Not checked" }
                : existing;
            if (domain == Discovery.PutIo)
                result.ProtectedPutIoToken = secret.Password.Length > 0 ? SavedAccount.ProtectValue(secret.Password.Trim())
                    : existing?.Provider == domain ? existing.ProtectedPutIoToken : null;
            else if (goPro)
                result.ProtectedGoProToken = goProToken != null ? SavedAccount.ProtectValue(goProToken)
                    : existing?.Provider == domain ? existing.ProtectedGoProToken : null;
            else if (domain == Discovery.Ddownload && ddownloadKey != null)
                result.ProtectedDdownloadKey = SavedAccount.ProtectValue(ddownloadKey);
            else if (domain == Discovery.Ddownload && existing?.Provider == domain)
                result.ProtectedDdownloadKey = existing.ProtectedDdownloadKey;
            else if (realDebrid && existing?.Provider == domain)
                result.ProtectedRealDebridAuthorization = existing.ProtectedRealDebridAuthorization;
            else if (realDebrid)
                result.ProtectedSecret = null;
            else if (easyUsenet && secret.Password.Length > 0)
            {
                result.NewsServiceUsername = username;
                result.ProtectedNewsServicePassword = SavedAccount.ProtectValue(secret.Password);
            }
            else if (secret.Password.Length > 0 && !publication)
                result.SaveSecret(domain == "gofile.io" ? secret.Password.Trim() : secret.Password);
            if (domain == Discovery.DriveIndexProvider) result.DriveIndexHost = indexHost;
            if (domain == Discovery.WorldDebrid)
                result.ProtectedWorldDebridPartnerKey = partnerKey.Length > 0 ? SavedAccount.ProtectValue(partnerKey) :
                    existing?.Provider == domain ? existing.ProtectedWorldDebridPartnerKey : null;
            if ((retainHitNews || retainILoad || (retainEweka || retainFreeDiscussions) && secret.Password.Length == 0 || xsUsenet && secret.Password.Length == 0 &&
                (easyUsenet || existing?.NewsHost != Discovery.EasyUsenetReader)) && existing?.Provider == domain &&
                string.Equals(existing.Name, username, StringComparison.OrdinalIgnoreCase))
            {
                result.NewsServiceUsername = existing.NewsServiceUsername;
                result.ProtectedNewsServicePassword = existing.ProtectedNewsServicePassword;
            }
            if (domain == Discovery.AbbyWinters)
                result.ProtectedAbbyWintersSession = sessionCookie.Length > 0 ? SavedAccount.ProtectValue(sessionCookie)
                    : existing?.Provider == domain ? existing.ProtectedAbbyWintersSession : null;
            if (domain == Discovery.AdultEmpire)
                result.ProtectedAdultEmpireSession = sessionCookie.Length > 0 ? SavedAccount.ProtectValue(sessionCookie)
                    : existing?.Provider == domain ? existing.ProtectedAdultEmpireSession : null;
            if (domain is Discovery.BangBros or Discovery.BiEmpire or Discovery.BentBox)
                result.ProtectedPortalSession = sessionCookie.Length > 0 ? SavedAccount.ProtectValue(sessionCookie)
                    : existing?.Provider == domain && existing.Name.Equals(username, StringComparison.OrdinalIgnoreCase) && secret.Password.Length == 0
                        ? existing.ProtectedPortalSession : null;
            if (publication)
            {
                result.ProtectedPortalSession = publicationCookie != null ? SavedAccount.ProtectValue(publicationCookie)
                    : existing?.Provider == domain && string.Equals(existing.Name, username, StringComparison.OrdinalIgnoreCase)
                        ? existing.ProtectedPortalSession : null;
                if (publicationCookie != null) result.ProtectedSecret = null;
            }
            if (domain == Discovery.Abstream)
                result.ProtectedAbstreamKey = abstreamKey.Length > 0 ? SavedAccount.ProtectValue(abstreamKey)
                    : existing?.Provider == domain ? existing.ProtectedAbstreamKey : null;
            if (domain == Discovery.Cboxera)
                result.ProtectedCboxeraToken = cboxeraToken.Length > 0 ? SavedAccount.ProtectValue(cboxeraToken)
                    : existing?.Provider == domain && existing.Name.Equals(username, StringComparison.OrdinalIgnoreCase) && secret.Password.Length == 0
                        ? existing.ProtectedCboxeraToken : null;
            bool signInInBrowser = Discovery.IsDdownloadBrowserAccount(result) || Discovery.IsGoProBrowserAccount(result) || Discovery.IsCboxeraBrowserAccount(result);
            if (signInInBrowser) result.Status = "Browser sign-in";
            checkAfterSave = useAccount && !signInInBrowser && (credentialsChanged || newsEndpointChanged || existing?.Enabled == false);
            result.Enabled = useAccount;
            result.NewsHost = host;
            result.NewsPort = port;
            result.NewsPlaintext = plaintext;
            result.NewsSettings = newsSettings;
            result.ArchiveOptions = domain == "archive.org" ? archiveOptions : null;
            dialog.DialogResult = true;
        };
        if (dialog.ShowDialog() != true) return;
        if (existing == null) settings.Accounts.Add(result);
        else settings.Accounts[settings.Accounts.IndexOf(existing)] = result;
        RefreshAccounts(result);
        if (checkAfterSave) await CheckAccount(result);
    }

    private static TextBox AddAccountProviderSearch(Panel panel, ComboBox provider, string[] providers, TextBox credentials)
    {
        var search = new TextBox();
        AddField(panel, "Search Plugins", search);

        var results = new ListBox
        {
            Visibility = Visibility.Collapsed, MaxHeight = 180, Margin = new Thickness(0, 4, 0, 0)
        };
        results.SetResourceReference(Control.BackgroundProperty, "TextControlBrush");
        results.SetResourceReference(Control.ForegroundProperty, "InkBrush");
        results.SetResourceReference(Control.BorderBrushProperty, "LineBrush");
        ScrollViewer.SetHorizontalScrollBarVisibility(results, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(results, "Matching Account Plugins");
        panel.Children.Add(results);

        var empty = new TextBlock
        {
            Text = "No matching plugins", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0)
        };
        empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        AutomationProperties.SetLiveSetting(empty, AutomationLiveSetting.Polite);
        panel.Children.Add(empty);

        search.TextChanged += (_, _) =>
        {
            string query = search.Text.Trim();
            string[] terms = query.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            string[] matches = query.Length == 0 ? Array.Empty<string>() : query == "*" ? providers :
                providers.Where(domain => terms.All(term => domain.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) >= 0)).ToArray();
            results.ItemsSource = matches;
            results.Visibility = matches.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            empty.Visibility = query.Length > 0 && matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        };

        void SelectProvider(string domain)
        {
            provider.SelectedItem = domain;
            search.Clear();
            credentials.Focus();
        }

        search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && results.Items.Count == 1)
            {
                e.Handled = true;
                SelectProvider((string)results.Items[0]);
            }
            else if ((e.Key == Key.Down || e.Key == Key.Enter) && results.Items.Count > 0)
            {
                e.Handled = true;
                results.SelectedIndex = 0;
                results.ScrollIntoView(results.SelectedItem);
                results.UpdateLayout();
                (results.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
            }
            else if (e.Key == Key.Enter && search.Text.Trim().Length > 0)
            {
                e.Handled = true;
            }
        };
        results.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || results.SelectedItem is not string domain) return;
            e.Handled = true;
            SelectProvider(domain);
        };
        results.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source ||
                ItemsControl.ContainerFromElement(results, source) is not ListBoxItem { Content: string domain }) return;
            e.Handled = true;
            SelectProvider(domain);
        };
        provider.DropDownClosed += (_, _) => search.Clear();
        return search;
    }

    private static void AddField(Panel panel, string title, Control field, TextBlock label = null)
    {
        label ??= new TextBlock { Text = title };
        label.Margin = new Thickness(0, 8, 0, 3);
        AutomationProperties.SetLabeledBy(field, label);
        panel.Children.Add(label);
        panel.Children.Add(field);
    }

    private async void CheckAccountClick(object sender, RoutedEventArgs e)
    {
        if (AccountGrid.SelectedItem is SavedAccount account) await CheckAccount(account);
    }

    private async Task CheckAccount(SavedAccount account)
    {
        if (account.IsChecking) return;
        account.IsChecking = true;
        account.Status = "Checking…";
        account.CheckError = null;
        FitAccountColumns();
        AccountGrid.Items.Refresh();
        UpdateAccountCheckDetails();
        try
        {
            await Task.Run(() => discovery.CheckAccount(account, lifetime.Token));
            account.Status = "Connected";
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            account.Status = "Needs attention";
            account.CheckError = ex switch
            {
                InvalidDataException or TimeoutException => ex.Message,
                CryptographicException or FormatException => "The saved credential could not be read. Edit the account and re-enter it.",
                HttpRequestException => $"The request to {account.Provider} failed. {ex.Message}",
                OperationCanceledException => $"The connection to {account.Provider} ended before the account check finished.",
                IOException => $"The connection to {account.Provider} was interrupted while reading the response.",
                _ => $"The account check failed ({ex.GetType().Name})."
            };
        }

        finally
        {
            account.IsChecking = false;
        }

        if (settings.Accounts.Contains(account)) RefreshAccounts(AccountGrid.SelectedItem as SavedAccount);
    }

    private Task ShowDebridAuthorization(string provider, string codeLabel, Uri address, string code, CancellationToken token) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested) return;
            var fields = new StackPanel();
            fields.Children.Add(new TextBlock
            {
                Text = $"Enter this code on {provider} and approve access to Download Manager.",
                TextWrapping = TextWrapping.Wrap
            });
            AddField(fields, codeLabel, new TextBox { Text = code, IsReadOnly = true });
            var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
            feedback.SetResourceReference(TextBlock.ForegroundProperty, "DangerTextBrush");
            var dialog = CreateDialog($"Connect {provider}", fields, $"Open {provider}", out var open, feedback: feedback);
            open.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
                catch (Exception error) { feedback.Text = error.Message; }
            };
            using var cancel = token.Register(() => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            })));
            dialog.ShowDialog();
        }, System.Windows.Threading.DispatcherPriority.Normal, token).Task;

    private Task<string> RequestMegaCode(string email, bool retry, CancellationToken token) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested) return null;
            var fields = new StackPanel();
            fields.Children.Add(new TextBlock { Text = email, TextWrapping = TextWrapping.Wrap });
            var code = new PasswordBox { MaxLength = 6 };
            AddField(fields, "Authenticator code", code);
            var feedback = new TextBlock { Text = retry ? "MEGA rejected that code. Enter the current one from your authenticator." : "",
                TextWrapping = TextWrapping.Wrap };
            feedback.SetResourceReference(TextBlock.ForegroundProperty, "DangerTextBrush");
            var dialog = CreateDialog("MEGA two-factor authentication", fields, "Sign in", out var accept, feedback: feedback);
            accept.IsEnabled = false;
            code.PasswordChanged += (_, _) => accept.IsEnabled =
                code.Password.Length == 6 && code.Password.All(character => character is >= '0' and <= '9');
            dialog.Loaded += (_, _) => code.Focus();
            string result = null;
            accept.Click += (_, _) =>
            {
                result = code.Password;
                dialog.DialogResult = true;
            };
            using var cancel = token.Register(() => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            })));
            try { return dialog.ShowDialog() == true ? result : null; }
            finally { code.Clear(); }
        }, System.Windows.Threading.DispatcherPriority.Normal, token).Task;

    private Task<(Uri Address, SavedAccount Account)> RequestBrowserLink(Uri source, CancellationToken token) =>
        Dispatcher.InvokeAsync(() =>
        {
            var fields = new StackPanel();
            fields.Children.Add(new TextBlock
            {
                Text = "Complete the steps on the site, then paste the destination link.",
                TextWrapping = TextWrapping.Wrap
            });
            var open = new Button { Content = "Open in browser", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
            fields.Children.Add(open);
            var destination = new TextBox();
            AddField(fields, "Destination link", destination);
            var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
            feedback.SetResourceReference(TextBlock.ForegroundProperty, "DangerTextBrush");
            var dialog = CreateDialog(source.Host, fields, "Find Files", out var accept, feedback: feedback);
            Uri result = null;
            accept.IsEnabled = false;
            destination.TextChanged += (_, _) => accept.IsEnabled =
                Uri.TryCreate(destination.Text.Trim(), UriKind.Absolute, out var address) &&
                Discovery.IsWebDestination(address) && address != source;
            open.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(source.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
                catch (Exception error) { feedback.Text = error.Message; }
            };
            accept.Click += (_, _) =>
            {
                if (!Uri.TryCreate(destination.Text.Trim(), UriKind.Absolute, out var address) ||
                    !Discovery.IsWebDestination(address) || address == source) return;
                result = address;
                dialog.DialogResult = true;
            };
            using var cancel = token.Register(() => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            })));
            return dialog.ShowDialog() == true ? (result, AccountFor(result)) : (null, null);
        }, System.Windows.Threading.DispatcherPriority.Normal, token).Task;

    private Task<string> RequestSharePassword(string provider, string shareName, CancellationToken token, string credentialLabel = "Share password") =>
        Dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested) return null;
            var fields = new StackPanel();
            if (!string.IsNullOrWhiteSpace(shareName))
                fields.Children.Add(new TextBlock { Text = shareName, TextWrapping = TextWrapping.Wrap });
            var password = new PasswordBox();
            AddField(fields, credentialLabel, password);
            var dialog = CreateDialog($"{provider} {credentialLabel.ToLowerInvariant()}", fields, "Unlock", out var accept);
            accept.IsEnabled = false;
            password.PasswordChanged += (_, _) => accept.IsEnabled = password.Password.Length != 0;
            dialog.Loaded += (_, _) => password.Focus();
            accept.Click += (_, _) => dialog.DialogResult = true;
            using var cancel = token.Register(() => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            })));
            try { return dialog.ShowDialog() == true ? password.Password : null; }
            finally { password.Clear(); }
        }, System.Windows.Threading.DispatcherPriority.Normal, token).Task;

    private void AccountSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAccountCheckDetails();

    private double lastQuotaSave = MonotonicSeconds();

    private void UpdateUsenetQuotas()
    {
        var reached = new List<string>();
        bool unsaved = false;
        foreach (var account in settings.Accounts)
        {
            var quota = account.NewsSettings?.Quota;
            if (quota == null) continue;
            unsaved |= quota.HasUnsavedUsage;
            if (!quota.Reached || quota.Notified) continue;
            quota.Notified = true;
            reached.Add(Discovery.NewsServerDescription(account));
        }
        if (reached.Count > 0)
        {
            LinksStatus.Text = $"Usenet quota reached for {string.Join(", ", reached)}. Downloads will continue.";
            UpdateAccountCheckDetails();
        }
        if (reached.Count > 0 || unsaved && MonotonicSeconds() - lastQuotaSave >= 60) SaveSettings();
    }

    private void UpdateAccountCheckDetails()
    {
        if (AccountCheckDetails == null) return;
        var account = AccountGrid.SelectedItem as SavedAccount;
        string error = account?.Status == "Needs attention"
            ? account.CheckError ?? "Check the account again to get the latest error details."
            : "";
        string expiration = Discovery.NewsExpirationNotice(account);
        if (expiration != null) error = error.Length > 0 ? error + Environment.NewLine + expiration : expiration;
        if (account?.NewsSettings?.Quota is { } quota)
        {
            string quotaSummary = $"Usenet quota: {Display.Bytes(quota.ReceivedBytes)} of {Display.Bytes(quota.LimitBytes)} used.";
            if (quota.Reached) quotaSummary += " Quota reached.";
            error = error.Length > 0 ? error + Environment.NewLine + quotaSummary : quotaSummary;
        }
        AccountCheckDetails.Text = error;
        AccountCheckDetails.Visibility = error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RemoveAccountClick(object sender, RoutedEventArgs e)
    {
        if (AccountGrid.SelectedItem is not SavedAccount account ||
            !Confirm("Remove account?", $"Remove {account.Name} from Download Manager?", "Remove")) return;
        settings.Accounts.Remove(account);
        RefreshAccounts(null);
    }

    private void RefreshAccounts(SavedAccount selected)
    {
        FitAccountColumns();
        AccountGrid.Items.Refresh();
        AccountGrid.SelectedItem = selected;
        UpdateAccountCheckDetails();
        foreach (var package in packages)
        {
            var account = AccountFor(package);
            if (account != package.Account) package.SetAccountStatus(AccountState.None);
            package.Account = account;
            if (account?.Status == "Needs attention" && package.AccountState != AccountState.Attention)
                package.SetAccountStatus(AccountState.Rejected);
            else if (account?.Status == "Connected" && package.AccountState == AccountState.Rejected)
                package.SetAccountStatus(AccountState.None);
        }
        foreach (var row in rows.Where(r => r.IsPackage || r.File.RequiresAccount && r.File.State == TransferState.Ready)) row.Refresh();
        downloadColumnMinimumsDirty = true;
        UpdateDownloadColumnMinimums();
        SaveSettings();
    }

    private async void DeleteClick(object sender, RoutedEventArgs e) => await DeleteSelection();

    private async Task DeleteSelection()
    {
        await RemoveSelectedDownloads();
        if (DownloadGrid.SelectedItem != null) DownloadGrid.Focus();
    }

    private async Task RemoveSelectedDownloads()
    {
        if (removingDownloads.Count > 0) return;
        var selected = SelectedFiles(true, true).ToArray();
        if (selected.Length == 0) return;
        var anchor = editingRow;
        var column = DownloadGrid.CurrentColumn ?? NameColumn;
        var originalRows = rows.ToArray();
        var groups = DownloadGrid.SelectedItems.OfType<DownloadRow>()
            .Where(row => row.IsPackage).Select(row => row.Package).ToHashSet();
        var onDisk = selected.Where(item => item.File.CompletedPath != null && !DownloadedFileIsMissing(item.File.CompletedPath))
            .Select(item => (item.File, Path: item.File.CompletedPath)).ToArray();
        int links = selected.Count(item => item.File.State != TransferState.Complete);
        if (ConfirmDownloadRemoval(links, onDisk, selected.Any(item => item.File.Busy)) is not { } diskAction) return;

        selected = selected.Where(item => !groups.Contains(item.Package) &&
                packages.Contains(item.Package) && item.Package.Files.Contains(item.File))
            .Concat(groups.Where(packages.Contains).SelectMany(group => group.Files.Select(file => (Package: group, File: file))))
            .ToArray();
        var files = selected.Select(item => item.File).ToArray();
        removingDownloads.UnionWith(files);
        try
        {
            var stopping = Task.WhenAll(transfers.StopAndWait(files), Task.WhenAll(files.Select(StopCrawlerRetry)));
            UpdateTransfers();
            await stopping;
            RemoveStoppedDownloads(selected, onDisk, diskAction);
        }
        finally
        {
            removingDownloads.Clear();
            UpdateTransfers();
            if (closeAfterRemoval)
            {
                closeAfterRemoval = false;
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
        }

        if (DownloadGrid.SelectedItem == null && anchor != null)
        {
            int index = Array.IndexOf(originalRows, anchor);
            var neighbors = originalRows.Skip(index + 1).Concat(originalRows.Take(index).Reverse());
            var candidates = neighbors.Where(row => !anchor.IsPackage && !row.IsPackage && row.Package == anchor.Package)
                .Concat(rows.Where(row => row.IsPackage && row.Package == anchor.Package))
                .Concat(neighbors.Where(row => row.IsPackage));
            var remainingRows = rows.ToDictionary(row => (row.Package, row.File));
            foreach (var candidate in candidates)
            {
                if (!remainingRows.TryGetValue((candidate.Package, candidate.File), out var next)) continue;
                DownloadGrid.SelectedItem = next;
                DownloadGrid.ScrollIntoView(next);
                DownloadGrid.CurrentCell = new DataGridCellInfo(next, column);
                break;
            }
        }
    }

    private enum DownloadedFileAction { Keep, Recycle, Delete }

    private DownloadedFileAction? ConfirmDownloadRemoval(int links, (DownloadFile File, string Path)[] onDisk, bool hasActiveJobs)
    {
        string summary = $"{links:N0} {(links == 1 ? "link" : "links")} to remove";
        if (onDisk.Length > 0)
            summary += $" · {onDisk.Length:N0} downloaded {(onDisk.Length == 1 ? "file" : "files")} on disk";

        var fields = new StackPanel();
        if (hasActiveJobs)
            fields.Children.Add(new TextBlock
            {
                Text = "The selection has active download jobs. Delete will stop those jobs and remove the selection.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
            });
        fields.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap });
        ComboBox choice = null;
        if (onDisk.Length > 0)
        {
            var folders = onDisk.Select(item => Path.GetDirectoryName(item.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            fields.Children.Add(new TextBlock
            {
                Text = folders.Length == 1 ? folders[0] : $"Downloaded files in {folders.Length:N0} folders",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
            choice = new ComboBox
            {
                ItemsSource = new[] { "Keep downloaded files and remove links", "Move downloaded files to the Recycle Bin", "Permanently delete downloaded files" },
                SelectedIndex = 0,
                Margin = new Thickness(0, 12, 0, 0)
            };
            fields.Children.Add(choice);
        }
        var dialog = CreateDialog("Delete selection?", fields, hasActiveJobs ? "Delete" : "Remove", out Button accept);
        accept.Style = (Style)FindResource("DestructiveButton");
        accept.Click += (_, _) => dialog.DialogResult = true;
        if (choice != null)
        {
            dialog.ContentRendered += (_, _) => choice.Focus();
            choice.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter || choice.IsDropDownOpen) return;
                e.Handled = true;
                if (!e.IsRepeat) dialog.DialogResult = true;
            };
        }
        if (dialog.ShowDialog() != true) return null;

        var diskAction = (DownloadedFileAction)(choice?.SelectedIndex ?? 0);
        return diskAction == DownloadedFileAction.Delete && !Confirm("Permanently delete files?",
            $"Permanently delete {onDisk.Length:N0} downloaded files from disk?", "Delete files") ? null : diskAction;
    }

    private void RemoveStoppedDownloads((Package Package, DownloadFile File)[] selected,
        (DownloadFile File, string Path)[] onDisk, DownloadedFileAction diskAction)
    {
        var failed = new Dictionary<DownloadFile, string>();
        var deletedFileFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (diskAction != DownloadedFileAction.Keep)
        {
            foreach (var item in onDisk)
            {
                try
                {
                    if (DownloadedFileIsMissing(item.Path)) continue;
                    if (diskAction == DownloadedFileAction.Recycle)
                        FileSystem.DeleteFile(item.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    else File.Delete(item.Path);
                    if (!DownloadedFileIsMissing(item.Path))
                        throw new IOException("The file is still present after the delete request.");
                    deletedFileFolders.Add(Path.GetDirectoryName(item.Path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException
                    or System.Security.SecurityException or System.Runtime.InteropServices.ExternalException)
                {
                    failed[item.File] = $"{item.Path}{Environment.NewLine}{ex.Message}";
                }
            }
        }

        foreach (var item in selected.Where(x => !failed.ContainsKey(x.File)))
        {
            try { ResumeQueue.Discard(item.File); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed[item.File] = $"{item.File.Name}{Environment.NewLine}{ex.Message}";
                continue;
            }
            item.Package.Files.Remove(item.File);
            session.Remove(item.File);
        }
        var folderFailures = new List<string>();
        foreach (string folder in deletedFileFolders)
        {
            try { RemoveEmptyDownloadFolder(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                folderFailures.Add($"{folder}{Environment.NewLine}{ex.Message}");
            }
        }
        foreach (var package in selected.Select(x => x.Package).Distinct())
        {
            if (!package.Files.Any(f => f.State != TransferState.Complete || failed.ContainsKey(f)))
                RemoveDownloadPackage(package);
            else RefreshPackageRows(package, false);
        }
        UpdateSelection();
        int failedCount = failed.Count + folderFailures.Count;
        if (failedCount > 0)
        {
            string examples = string.Join(Environment.NewLine + Environment.NewLine, failed.Values.Concat(folderFailures).Take(3));
            Inform($"Could not remove {failedCount:N0} {(failedCount == 1 ? "item" : "items")}.{Environment.NewLine}{Environment.NewLine}{examples}");
        }
    }

    private static void RemoveEmptyDownloadFolder(string folder)
    {
        if (string.IsNullOrEmpty(folder) || string.Equals(folder, Path.GetPathRoot(folder), StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            var attributes = File.GetAttributes(folder);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory &&
                !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder, recursive: false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (IOException) when (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) { }
    }

    private static bool DownloadedFileIsMissing(string path)
    {
        try { File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
        return false;
    }

    private bool Confirm(string title, string text, string action)
    {
        var content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        var dialog = CreateDialog(title, content, action, out var accept);
        accept.Style = (Style)FindResource("DestructiveButton");
        accept.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true;
    }

    private void Inform(string message, string title = "Download Manager")
    {
        var content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        var dialog = CreateDialog(title, content, "OK", out var accept, false);
        accept.Click += (_, _) => dialog.DialogResult = true;
        dialog.ShowDialog();
    }

    private void ConfigureResizableDialog(Window dialog, double savedWidth, double savedHeight, Size defaults, Action<Size> remember)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var workArea = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        double availableWidth = Math.Max(1, workArea.Width / dpi.DpiScaleX - 16);
        double availableHeight = Math.Max(1, workArea.Height / dpi.DpiScaleY - 16);
        dialog.MinWidth = Math.Min(340, availableWidth);
        dialog.MinHeight = Math.Min(245, availableHeight);
        double width = savedWidth > 0 ? savedWidth : defaults.Width;
        double height = savedHeight > 0 ? savedHeight : defaults.Height;
        dialog.Width = Math.Max(dialog.MinWidth, Math.Min(width, availableWidth));
        dialog.Height = Math.Max(dialog.MinHeight, Math.Min(height, availableHeight));
        var startupSize = new Size(dialog.Width, dialog.Height);
        dialog.Closing += (_, _) =>
        {
            Size restored = dialog.WindowState == WindowState.Normal
                ? new Size(dialog.ActualWidth, dialog.ActualHeight) : dialog.RestoreBounds.Size;
            if (restored.IsEmpty || restored.Width < dialog.MinWidth || restored.Height < dialog.MinHeight) return;
            bool widthChanged = Math.Abs(startupSize.Width - restored.Width) > 2;
            bool heightChanged = Math.Abs(startupSize.Height - restored.Height) > 2;
            if (!widthChanged && !heightChanged) return;
            remember(new Size(widthChanged ? restored.Width : Math.Max(0, savedWidth), heightChanged ? restored.Height : Math.Max(0, savedHeight)));
            SaveSettings();
        };
    }

    private Window CreateDialog(string title, UIElement content, string action, out Button accept, bool showCancel = true,
        UIElement feedback = null, bool scrollBody = false, bool resizable = false)
    {
        var dialog = new Window
        {
            Title = title, Owner = this, Width = 470, SizeToContent = scrollBody || resizable ? SizeToContent.Manual : SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = scrollBody || resizable ? ResizeMode.CanResize : ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = FontFamily, FontSize = FontSize
        };
        dialog.SetResourceReference(ForegroundProperty, "InkBrush");
        dialog.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        dialog.SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(dialog, !settings.Light);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        if (showCancel) buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 6, 0) });
        accept = new Button { Content = action, IsDefault = true, MinWidth = 92, Style = (Style)FindResource("Primary") };
        buttons.Children.Add(accept);
        var footer = new StackPanel();
        if (feedback != null) footer.Children.Add(feedback);
        footer.Children.Add(buttons);
        var root = new DockPanel { Margin = new Thickness(18) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(scrollBody ? new ScrollViewer
        {
            Content = new DownloadManager.Controls.RenderScrollSurface { Child = content },
            CanContentScroll = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        } : content);
        dialog.Content = root;
        return dialog;
    }
}
