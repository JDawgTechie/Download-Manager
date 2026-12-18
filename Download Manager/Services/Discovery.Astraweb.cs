using System.Collections.Concurrent;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Astraweb = "astraweb.com";
    internal const string Eweka = "eweka.nl";
    internal const string Giganews = "giganews.com";
    internal const string HitNews = "hitnews.com";
    internal const string GenericUsenet = "genericusenet";
    internal const string FreeDiscussions = "freediscussions.com";
    private const string FreeDiscussionsLegacy = "usenet.nl";
    private const string XsNews = "xsnews.nl";
    private const string FiveEuroUsenet = "5eurousenet.com";
    internal const string XsUsenet = "xsusenet.com";
    internal const string EasyUsenetReader = "reader.easyusenet.nl";
    internal const string MaximumUsenet = "maximumusenet.com";

    private static string NewsServer(string provider) => provider switch { FiveEuroUsenet => "reader.5eurousenet.com", XsNews => "reader.xsnews.nl", XsUsenet => "reader.xsusenet.com", UsenetFarm => "news.usenet.farm", UsenetBucket => "reader.usenetbucket.com", UsenetNow => "usnews.usenetnow.net", Usenext => "flat.usenext.de", Eweka => "news.eweka.nl", Giganews => "news.giganews.com", HitNews => "news.hitnews.com", HighWay => "news.dwld.link", SimplyPremium => "reader.simply-premium.com", SnelUsenet => "reader.snelnl.com", SunnyUsenet => "news.sunnyusenet.com", ThunderNews => "news.thundernews.com", TweakNews => "news.tweaknews.eu", ILoadUsenet => "secure.news.iload-usenet.com", PureUsenet => "news.pureusenet.nl", FreeDiscussions => "power.freediscussions.com", MaximumUsenet => "us-secure.maximumusenet.com", NewsDemon => "news.newsdemon.com", NewsGroupDirect => "news.newsgroupdirect.com", NewsHosting => "news.newshosting.com", _ => "news.astraweb.com" };
    internal static string NewsProviderName(string provider) => provider switch { FiveEuroUsenet => "5 Euro Usenet", XsNews => "XS News", XsUsenet => "XS Usenet", UsenetFarm => "Usenet.farm", UsenetBucket => "UsenetBucket", UsenetNow => "UsenetNow", Usenext => "USENEXT", Eweka => "Eweka", Giganews => "Giganews", HitNews => "HitNews", HighWay => "High-Way", SimplyPremium => "Simply Premium", SnelUsenet => "SnelNL", SunnyUsenet => "Sunny Usenet", ThunderNews => "ThunderNews", TweakNews => "Tweaknews", ILoadUsenet => "iLoad Usenet", PureUsenet => "Pure Usenet", FreeDiscussions => "Free Discussions", MaximumUsenet => "MaximumUsenet", GenericUsenet => "Usenet", NewsDemon => "NewsDemon", NewsGroupDirect => "NewsgroupDirect", NewsHosting => "Newshosting", _ => "Astraweb" };

    internal static bool IsNativeUsenetAccount(SavedAccount account) =>
        account is { Enabled: true } && !string.IsNullOrWhiteSpace(account.Name) &&
        IsUsenetProvider(account.Provider);

    internal static bool IsUsenetProvider(string provider) =>
        IsAdditionalUsenetProvider(provider) || provider is Astraweb or Eweka or FreeDiscussions or GenericUsenet or
            Giganews or HitNews or HighWay or SimplyPremium or SnelUsenet or SunnyUsenet or ThunderNews or TweakNews or ILoadUsenet or
            MaximumUsenet or NewsDemon or NewsGroupDirect or NewsHosting or PureUsenet or XsNews or XsUsenet or FiveEuroUsenet;

    internal static string DefaultNewsHost(string provider) => NewsServer(provider);

    internal static string NewsServerDescription(SavedAccount account) =>
        string.IsNullOrWhiteSpace(account.NewsSettings?.Description)
            ? NewsProviderName(account.Provider) : account.NewsSettings.Description;

    internal static string NewsExpirationNotice(SavedAccount account)
    {
        if (account?.NewsSettings?.ExpirationDate is not DateTime date || date.Date > DateTime.Today.AddDays(5)) return null;
        return date.Date < DateTime.Today
            ? $"Usenet subscription expired {date:d}."
            : $"Usenet subscription expires {date:d}.";
    }

    internal static bool UsesPlaintextNews(SavedAccount account) => account.NewsSettings?.UseTls is bool useTls
        ? !useTls : account.NewsPlaintext && (account.Provider switch
    {
        GenericUsenet or Giganews => true,
        Eweka => IsEwekaNewsHost(account.NewsHost, encrypted: false),
        FreeDiscussions => IsFreeDiscussionsNewsHost(account.NewsHost),
        HitNews => string.IsNullOrWhiteSpace(account.NewsHost) ||
            string.Equals(account.NewsHost.Trim(), "news.hitnews.com", StringComparison.OrdinalIgnoreCase),
        ILoadUsenet => string.IsNullOrWhiteSpace(account.NewsHost) ||
            string.Equals(account.NewsHost.Trim(), "news.iload-usenet.com", StringComparison.OrdinalIgnoreCase),
        _ => false
    });

    internal static bool IsEwekaNewsHost(string host, bool encrypted) => host?.Trim().ToLowerInvariant() switch
    {
        "news.eweka.nl" => true,
        "sslreader.eweka.nl" => encrypted,
        "newsreader.eweka.nl" => !encrypted,
        _ => false
    };

    private static bool IsFreeDiscussionsNewsHost(string host) => host?.Trim().ToLowerInvariant() is
        "power.freediscussions.com" or "eco.freediscussions.com" or "power.usenet.nl" or "eco.usenet.nl";

    private async Task CheckAstrawebAccount(SavedAccount account, CancellationToken token)
    {
        await CheckNativeUsenetAccount(account, token);
    }

    private async Task CheckNativeUsenetAccount(SavedAccount account, CancellationToken token)
    {
        try
        {
            await WithNativeUsenetSession(account, (_, _) => Task.FromResult(true), token).ConfigureAwait(false);
        }
        catch (NewsCredentialsRejected) when (account.Provider is NewsGroupDirect or NewsHosting or PureUsenet && !token.IsCancellationRequested)
        {
            string username = await ReadNewsMemberUsername(account, token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(username)) throw;
            var candidate = new SavedAccount
            {
                Provider = account.Provider, Name = account.Name, ProtectedSecret = account.ProtectedSecret,
                NewsSettings = account.NewsSettings, NewsHost = account.NewsHost, NewsPort = account.NewsPort, NewsPlaintext = account.NewsPlaintext,
                NewsServiceUsername = username
            };
            try
            {
                await WithNativeUsenetSession(candidate, (_, _) => Task.FromResult(true), token).ConfigureAwait(false);
            }
            catch (NewsCredentialsRejected) when (account.Provider == NewsGroupDirect &&
                RequestAllsyncPassword != null && !token.IsCancellationRequested)
            {
                string password = await RequestAllsyncPassword("NewsgroupDirect NNTP", token).ConfigureAwait(false);
                if (string.IsNullOrEmpty(password)) throw;
                candidate.ProtectedNewsServicePassword = SavedAccount.ProtectValue(password);
                await WithNativeUsenetSession(candidate, (_, _) => Task.FromResult(true), token).ConfigureAwait(false);
            }
            account.NewsServiceUsername = candidate.NewsServiceUsername;
            account.ProtectedNewsServicePassword = candidate.ProtectedNewsServicePassword;
        }
        catch (NewsCredentialsRejected) when (!token.IsCancellationRequested && (account.Provider is UsenetBucket or UsenetNow ||
            account.Provider == UsenetFarm && UsenetFarmLogin(account.Secret()) != null &&
            !string.IsNullOrEmpty(account.ProtectedNewsServicePassword)))
        {
            var (user, password) = account.Provider == UsenetFarm
                ? await ReadFarmNewsCredentials(UsenetFarmLogin(account.Secret()), token).ConfigureAwait(false)
                : await ReadAdditionalNewsPortalCredentials(account, token).ConfigureAwait(false);
            ValidateNewsCredentials(user, password);
            var candidate = new SavedAccount
            {
                Provider = account.Provider, Name = account.Name, ProtectedSecret = account.ProtectedSecret,
                NewsSettings = account.NewsSettings, NewsHost = account.NewsHost, NewsPort = account.NewsPort, NewsPlaintext = account.NewsPlaintext,
                NewsServiceUsername = user, ProtectedNewsServicePassword = SavedAccount.ProtectValue(password)
            };
            await WithNativeUsenetSession(candidate, (_, _) => Task.FromResult(true), token).ConfigureAwait(false);
            account.NewsServiceUsername = user;
            account.ProtectedNewsServicePassword = candidate.ProtectedNewsServicePassword;
        }
        account.EngineStatus = "Usenet account verified";
    }

    internal async Task<T> WithNativeUsenetSession<T>(SavedAccount account,
        Func<Stream, CancellationTokenSource, Task<T>> action, CancellationToken token)
    {
        var session = await PrepareNewsSession(account, token).ConfigureAwait(false);
        return await WithNativeUsenetSession(account, session, action, token).ConfigureAwait(false);
    }

    internal sealed record NewsSession(string Server, int Port, bool Encrypted, string Username, string Password, bool RememberCredentials);

    internal async Task<NewsSession> PrepareNewsSession(SavedAccount account, CancellationToken token)
    {
        if (!IsNativeUsenetAccount(account)) throw new IOException("Select an enabled Usenet account.");
        bool custom = account.Provider == GenericUsenet;
        string savedServer = account.NewsHost?.Trim().ToLowerInvariant();
        bool encrypted = !UsesPlaintextNews(account);
        bool iloadPlain = account.Provider == ILoadUsenet && !encrypted;
        string server = custom ? account.NewsHost?.Trim().Trim('[', ']') : account.Provider switch
        {
            Usenext when savedServer == UsenextHighSpeed => UsenextHighSpeed,
            FreeDiscussions when IsFreeDiscussionsNewsHost(savedServer) => savedServer,
            HitNews when savedServer is "news.hitnews.com" or "ssl.hitnews.com" => savedServer,
            Eweka when IsEwekaNewsHost(savedServer, encrypted) => savedServer,
            ILoadUsenet when iloadPlain => "news.iload-usenet.com",
            XsUsenet when savedServer == EasyUsenetReader => savedServer,
            _ => NewsServer(account.Provider)
        };
        int port = custom && account.NewsPort != 0 ? account.NewsPort :
            account.Provider is (Giganews or HitNews or Eweka) && encrypted && account.NewsPort == 443 ? 443 :
            account.Provider == Giganews && !encrypted && account.NewsPort is (23 or 80) ? account.NewsPort :
            account.Provider == Eweka && !encrypted && account.NewsPort is (80 or 81) ? account.NewsPort :
            account.Provider == FreeDiscussions && !encrypted && account.NewsPort == 443 ? 443 :
            account.Provider == ILoadUsenet && encrypted && account.NewsPort == 81 ? 81 :
            iloadPlain && account.NewsPort is (23 or 443 or 8080 or 9000) ? account.NewsPort : encrypted ? 563 : 119;
        if (!string.IsNullOrWhiteSpace(account.NewsSettings?.Host))
            server = account.NewsSettings.Host.Trim().Trim('[', ']');
        if (account.NewsSettings?.Port > 0)
            port = account.NewsSettings.Port;
        if (!IsNewsHost(server) || port is < 1 or > 65535)
            throw new IOException("Enter a valid news server hostname and port.");
        bool alternateLogin = account.Provider is Eweka or NewsGroupDirect or NewsHosting or PureUsenet or UsenetFarm or UsenetBucket or
            UsenetNow or FreeDiscussions or HitNews or ILoadUsenet;
        bool xsAccount = account.Provider is XsNews or XsUsenet;
        string username = (alternateLogin || xsAccount ? account.NewsServiceUsername ?? account.Name : account.Name)?.Trim();
        string password = alternateLogin && !string.IsNullOrEmpty(account.ProtectedNewsServicePassword)
            ? SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword) : account.Secret();
        if (xsAccount && !string.IsNullOrEmpty(account.ProtectedNewsServicePassword))
            password = SavedAccount.ReadProtectedValue(account.ProtectedNewsServicePassword);
        if (account.Provider == ILoadUsenet && !string.IsNullOrWhiteSpace(username) &&
            (!string.IsNullOrWhiteSpace(account.NewsServiceUsername)
                ? username.IndexOf('@') < 0
                : !username.EndsWith("@iload-usenet.com", StringComparison.OrdinalIgnoreCase)))
            username += "@iload-usenet.com";
        var farmLogin = account.Provider == UsenetFarm && string.IsNullOrEmpty(account.ProtectedNewsServicePassword)
            ? UsenetFarmLogin(password) : null;
        if (farmLogin != null)
            (username, password) = await ReadFarmNewsCredentials(farmLogin, token).ConfigureAwait(false);
        else if (account.Provider == UsenetFarm &&
            (username?.IndexOf("://", StringComparison.Ordinal) >= 0 || password?.IndexOf("://", StringComparison.Ordinal) >= 0))
            throw new IOException("Enter the complete HTTPS sign-in link from Usenet.farm or use your news server credentials.");
        var newsPortal = account.Provider == UsenetBucket ? BucketPortal : account.Provider == UsenetNow ? NowPortal : null;
        bool usePortalSession = newsPortal != null && string.IsNullOrEmpty(account.ProtectedNewsServicePassword) &&
            SCookies(account, newsPortal, account.Provider).Count > 0;
        if (usePortalSession)
            (username, password) = await ReadAdditionalNewsPortalCredentials(account, token).ConfigureAwait(false);
        if (account.Provider is HighWay or SimplyPremium)
            (username, password) = await HighWayNewsCredentials(account, token).ConfigureAwait(false);
        else if (account.Provider == SnelUsenet)
            (username, password) = await GetSnelNewsCredentials(account, token).ConfigureAwait(false);
        else if (account.Provider == SunnyUsenet)
            (username, password) = await GetSunnyNewsCredentials(account, token).ConfigureAwait(false);
        else if (account.Provider == ThunderNews)
            (username, password) = await GetThunderNewsCredentials(account, token).ConfigureAwait(false);
        else if (account.Provider == TweakNews)
            (username, password) = await GetTweakNewsCredentials(account, token).ConfigureAwait(false);
        ValidateNewsCredentials(username, password);
        return new NewsSession(server, port, encrypted, username, password, farmLogin != null || usePortalSession);
    }

    internal async Task<T> WithNativeUsenetSession<T>(SavedAccount account, NewsSession session,
        Func<Stream, CancellationTokenSource, Task<T>> action, CancellationToken token)
    {
        var slots = newsConnections.GetOrAdd(NewsAccountKey(account), _ => new NewsConnectionSlots());
        await slots.Enter(account, token).ConfigureAwait(false);
        try
        {
            return await OpenNewsSession(account, session, action, token).ConfigureAwait(false);
        }
        finally { slots.Exit(); }
    }

    private async Task<T> OpenNewsSession<T>(SavedAccount account, NewsSession session, Func<Stream, CancellationTokenSource, Task<T>> action,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(NewsTimeout(account));
        using var connection = new TcpClient();
        using var cancel = timeout.Token.Register(connection.Close);
        bool authenticated = false;
        try
        {
            await connection.ConnectAsync(session.Server, session.Port).ConfigureAwait(false);
            using var network = connection.GetStream();
            using var tls = session.Encrypted ? new SslStream(network, true, (_, _, _, policy) =>
                account.NewsSettings?.CertificateVerification switch
                {
                    "Certificate only" => (policy & ~SslPolicyErrors.RemoteCertificateNameMismatch) == SslPolicyErrors.None,
                    "Disabled" => true,
                    _ => policy == SslPolicyErrors.None
                }) : null;
            if (tls != null) await tls.AuthenticateAsClientAsync(session.Server).ConfigureAwait(false);
            Stream stream = (Stream)tls ?? network;
            await AuthenticateNewsSession(stream, session.Username, session.Password, timeout.Token).ConfigureAwait(false);
            authenticated = true;
            if (string.IsNullOrEmpty(account.ProtectedNewsServicePassword) &&
                (session.RememberCredentials || account.Provider == SnelUsenet && SCookies(account, SnelWeb, SnelUsenet).Count > 0 ||
                account.Provider == SunnyUsenet && SCookies(account, SunnyWeb, SunnyUsenet).Count > 0 ||
                account.Provider == ThunderNews && SCookies(account, ThunderWeb, ThunderNews).Count > 0 ||
                account.Provider == TweakNews && SCookies(account, TweakNewsOrigin, TweakNews).Count > 0))
            {
                account.NewsServiceUsername = session.Username;
                account.ProtectedNewsServicePassword ??= SavedAccount.ProtectValue(session.Password);
            }
            return await action(stream, timeout).ConfigureAwait(false);
        }
        catch (Exception error) when (timeout.IsCancellationRequested &&
            error is IOException or ObjectDisposedException or SocketException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            throw new NewsServerUnavailable($"{NewsProviderName(account.Provider)} timed out.", error);
        }
        catch (Exception error) when (!authenticated && error is SocketException or AuthenticationException or IOException &&
            error is not NewsCredentialsRejected)
        {
            token.ThrowIfCancellationRequested();
            throw new NewsServerUnavailable($"{NewsProviderName(account.Provider)} could not connect. {error.Message}", error);
        }
    }

    internal static int NewsConnectionLimit(SavedAccount account) => Math.Max(1, Math.Min(100, account.NewsSettings?.Connections ?? 1));
    internal static TimeSpan NewsTimeout(SavedAccount account) =>
        TimeSpan.FromSeconds(Math.Max(1, Math.Min(240, account.NewsSettings?.TimeoutSeconds ?? 60)));
    internal static (string Provider, string Name) NewsAccountKey(SavedAccount account) =>
        (account.Provider, account.Name.ToUpperInvariant());

    internal sealed class NewsServerUnavailable : IOException
    {
        internal NewsServerUnavailable(string message, Exception inner) : base(message, inner) { }
    }

    private readonly ConcurrentDictionary<(string Provider, string Name), NewsConnectionSlots> newsConnections = new();

    private sealed class NewsConnectionSlots
    {
        private readonly object gate = new();
        private int active;
        private TaskCompletionSource<bool> released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task Enter(SavedAccount account, CancellationToken token)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => cancelled.TrySetCanceled());
            while (true)
            {
                Task signal;
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (active < NewsConnectionLimit(account))
                    {
                        active++;
                        return;
                    }
                    signal = released.Task;
                }
                await Task.WhenAny(signal, cancelled.Task).ConfigureAwait(false);
            }
        }

        public void Exit()
        {
            lock (gate)
            {
                active--;
                released.TrySetResult(true);
                released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    internal static bool IsNewsHost(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 253 &&
        Uri.CheckHostName(value.Trim('[', ']')) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    private static void ValidateNewsCredentials(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) ||
            !NewsCommandValue(username) || !NewsCommandValue(password))
            throw new IOException("Enter a valid Usenet username and password.");
    }

    private static bool NewsCommandValue(string text) => text.Length <= 480 && text.All(character => character is >= ' ' and <= '~');

    private static async Task AuthenticateNewsSession(Stream stream, string username, string password, CancellationToken token)
    {
        ValidateNewsCredentials(username, password);
        int greeting = await ReadNewsStatus(stream, token).ConfigureAwait(false);
        if (greeting is not (200 or 201)) throw new IOException($"The news server could not open an NNTP session (status {greeting}).");
        int status = await SendNewsCommand(stream, "AUTHINFO USER " + username, token).ConfigureAwait(false);
        if (status == 381)
            status = await SendNewsCommand(stream, "AUTHINFO PASS " + password, token).ConfigureAwait(false);
        if (status != 281) throw new NewsCredentialsRejected(status);
    }

    private static async Task<int> SendNewsCommand(Stream stream, string command, CancellationToken token)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(command + "\r\n");
        try
        {
            await stream.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
            return await ReadNewsStatus(stream, token).ConfigureAwait(false);
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
        }
    }

    private static async Task<int> ReadNewsStatus(Stream stream, CancellationToken token)
    {
        byte[] value = new byte[1];
        byte[] code = new byte[3];
        for (int index = 0; index < 512; index++)
        {
            if (await stream.ReadAsync(value, 0, 1, token).ConfigureAwait(false) != 1) break;
            if (index < code.Length) code[index] = value[0];
            if (value[0] == '\n' && index >= 4 && code.All(digit => digit is >= (byte)'0' and <= (byte)'9'))
                return (code[0] - '0') * 100 + (code[1] - '0') * 10 + code[2] - '0';
        }
        throw new IOException("The news server returned an invalid NNTP response.");
    }
}
