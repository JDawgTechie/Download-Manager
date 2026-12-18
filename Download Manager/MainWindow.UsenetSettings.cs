using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace DownloadManager;

public partial class MainWindow
{
    private sealed class UsenetAccountEditor
    {
        public StackPanel Panel { get; } = new();
        private readonly TextBox description = new();
        private readonly TextBox host = new();
        private readonly TextBox port = new();
        private readonly CheckBox tls = new() { Content = "Use TLS (SSL)", Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBox connections = new();
        private readonly TextBox priority = new();
        private readonly TextBox retention = new();
        private readonly TextBox timeout = new();
        private readonly ComboBox certificate = new() { ItemsSource = new[] { "Strict", "Certificate only", "Disabled" } };
        private readonly TextBlock ciphers = new() { Text = "Windows default", Margin = new Thickness(0, 5, 0, 0) };
        private readonly CheckBox required = new() { Content = "Required Server", Margin = new Thickness(0, 8, 0, 0) };
        private readonly CheckBox optional = new() { Content = "Optional Server", Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBox pipeline = new();
        private readonly TextBox expiration = new();
        private readonly TextBox quota = new();
        private readonly TextBlock quotaUsage = new() { Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
        private readonly Button resetQuota = new() { Content = "Reset Quota Counter", HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBox notes = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 76, MaxLength = 4000 };
        private UsenetQuota savedQuota;
        private bool resetRequested;

        public UsenetAccountEditor()
        {
            AddField(Panel, "Server Description", description);
            AddField(Panel, "News Server (blank uses the provider default)", host);
            AddField(Panel, "Port (blank uses the default)", port);
            Panel.Children.Add(tls);
            AddField(Panel, "Connections (1–100)", connections);
            AddField(Panel, "Priority (0 is highest)", priority);
            AddField(Panel, "Retention In Days (0 for unlimited)", retention);
            AddField(Panel, "Timeout In Seconds", timeout);
            AddField(Panel, "Certificate Verification", certificate);
            certificate.ToolTip = "Strict checks the certificate and server name. Certificate only skips the name check. Disabled skips both checks.";
            Panel.Children.Add(new TextBlock { Text = "TLS Ciphers", Margin = new Thickness(0, 8, 0, 0) });
            Panel.Children.Add(ciphers);
            tls.Checked += (_, _) => certificate.IsEnabled = ciphers.IsEnabled = true;
            tls.Unchecked += (_, _) => certificate.IsEnabled = ciphers.IsEnabled = false;
            required.ToolTip = "Wait five minutes and retry this server after a connection failure.";
            optional.ToolTip = "Skip this server for ten minutes after a connection failure.";
            required.Checked += (_, _) => optional.IsChecked = false;
            optional.Checked += (_, _) => required.IsChecked = false;
            Panel.Children.Add(required);
            Panel.Children.Add(optional);
            AddField(Panel, "Articles Per Request (1 disables pipelining)", pipeline);
            AddField(Panel, "Account Expiration Date (YYYY-MM-DD, optional)", expiration);
            AddField(Panel, "Quota (bytes or K, M, G)", quota);
            quota.ToolTip = "Leave blank to turn off quota tracking. Downloading continues when the quota is reached.";
            Panel.Children.Add(quotaUsage);
            Panel.Children.Add(resetQuota);
            resetQuota.Click += (_, _) =>
            {
                resetRequested = true;
                quotaUsage.Text = "The counter will reset when you save.";
                resetQuota.IsEnabled = false;
            };
            AddField(Panel, "Personal Notes", notes);
        }

        public void ShowFor(string provider, SavedAccount existing)
        {
            bool usenet = Discovery.IsUsenetProvider(provider);
            Panel.Visibility = usenet ? Visibility.Visible : Visibility.Collapsed;
            if (!usenet) return;
            if (existing?.Provider != provider) existing = null;
            var settings = existing?.NewsSettings ?? new UsenetServerSettings();
            description.Text = settings.Description ?? Discovery.NewsProviderName(provider);
            host.Text = settings.Host ?? (provider == Discovery.GenericUsenet ? existing?.NewsHost : null) ?? "";
            host.ToolTip = provider == Discovery.GenericUsenet ? null : Discovery.DefaultNewsHost(provider);
            int savedPort = settings.Port > 0 ? settings.Port : existing?.NewsPort ?? 0;
            port.Text = savedPort > 0 ? savedPort.ToString() : "";
            tls.IsChecked = existing == null || !Discovery.UsesPlaintextNews(existing);
            certificate.IsEnabled = ciphers.IsEnabled = tls.IsChecked == true;
            connections.Text = settings.Connections.ToString();
            priority.Text = settings.Priority.ToString();
            retention.Text = settings.RetentionDays.ToString();
            timeout.Text = settings.TimeoutSeconds.ToString();
            certificate.SelectedItem = settings.CertificateVerification ?? "Strict";
            required.IsChecked = settings.Required;
            optional.IsChecked = settings.Optional;
            pipeline.Text = settings.ArticlesPerRequest.ToString();
            expiration.Text = settings.ExpirationDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
            savedQuota = settings.Quota;
            resetRequested = false;
            quota.Text = FormatQuota(savedQuota?.LimitBytes ?? 0);
            quotaUsage.Text = savedQuota == null ? "" : $"{Display.Bytes(savedQuota.ReceivedBytes)} used";
            quotaUsage.Visibility = resetQuota.Visibility = savedQuota == null ? Visibility.Collapsed : Visibility.Visible;
            resetQuota.IsEnabled = true;
            notes.Text = settings.Notes ?? "";
        }

        public UsenetServerSettings Read(string provider)
        {
            string server = host.Text.Trim();
            if ((server.Length > 0 || provider == Discovery.GenericUsenet) && !Discovery.IsNewsHost(server))
                throw new FormatException("Enter a valid news server hostname.");
            DateTime? expires = null;
            if (!string.IsNullOrWhiteSpace(expiration.Text))
            {
                if (!DateTime.TryParseExact(expiration.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
                    throw new FormatException("Enter an expiration date in YYYY-MM-DD format.");
                expires = date;
            }
            long limit = ReadQuota(quota.Text);
            return new UsenetServerSettings
            {
                Description = description.Text.Trim(), Host = server.Length == 0 ? null : server,
                Port = string.IsNullOrWhiteSpace(port.Text) ? 0 : Number(port, 1, 65535, "port"),
                UseTls = tls.IsChecked == true, Connections = Number(connections, 1, 100, "connection limit"),
                Priority = Number(priority, 0, 99, "priority"), RetentionDays = Number(retention, 0, 100000, "retention"),
                TimeoutSeconds = Number(timeout, 1, 240, "timeout"),
                CertificateVerification = certificate.SelectedItem as string ?? "Strict",
                Required = required.IsChecked == true, Optional = optional.IsChecked == true,
                ArticlesPerRequest = Number(pipeline, 1, 100, "articles per request"), ExpirationDate = expires,
                Quota = limit == 0 ? null : !resetRequested && savedQuota?.LimitBytes == limit ? savedQuota : new UsenetQuota { LimitBytes = limit },
                Notes = notes.Text.Trim()
            };
        }

        private static string FormatQuota(long bytes)
        {
            if (bytes <= 0) return "";
            if (bytes % (1L << 30) == 0) return (bytes >> 30) + "G";
            if (bytes % (1L << 20) == 0) return (bytes >> 20) + "M";
            if (bytes % (1L << 10) == 0) return (bytes >> 10) + "K";
            return bytes.ToString(CultureInfo.InvariantCulture);
        }

        private static long ReadQuota(string value)
        {
            string text = value.Trim().ToUpperInvariant();
            if (text.Length == 0) return 0;
            long multiplier = text[text.Length - 1] switch { 'K' => 1L << 10, 'M' => 1L << 20, 'G' => 1L << 30, _ => 1 };
            if (multiplier != 1) text = text.Substring(0, text.Length - 1).TrimEnd();
            if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long amount) &&
                amount <= long.MaxValue / multiplier)
                return amount * multiplier;
            throw new FormatException("Enter the quota in bytes or as a whole number followed by K, M, or G.");
        }

        private static int Number(TextBox field, int minimum, int maximum, string name)
        {
            if (int.TryParse(field.Text, out int value) && value >= minimum && value <= maximum) return value;
            field.Focus();
            throw new FormatException($"Enter a {name} between {minimum} and {maximum}.");
        }
    }
}
