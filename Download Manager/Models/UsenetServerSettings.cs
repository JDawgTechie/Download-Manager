namespace DownloadManager;

public sealed class UsenetServerSettings
{
    public string Description { get; set; }
    public string Host { get; set; }
    public int Port { get; set; }
    public bool? UseTls { get; set; }
    public int Connections { get; set; } = 1;
    public int Priority { get; set; }
    public int RetentionDays { get; set; }
    public int TimeoutSeconds { get; set; } = 60;
    public string CertificateVerification { get; set; } = "Strict";
    public bool Required { get; set; }
    public bool Optional { get; set; }
    public int ArticlesPerRequest { get; set; } = 1;
    public DateTime? ExpirationDate { get; set; }
    public UsenetQuota Quota { get; set; }
    public string Notes { get; set; }
}

public sealed class UsenetQuota
{
    private long received;
    private long saved;

    public long LimitBytes { get; set; }
    public long ReceivedBytes
    {
        get => Interlocked.Read(ref received);
        set
        {
            Interlocked.Exchange(ref received, value);
            saved = value;
        }
    }
    public bool Notified { get; set; }

    internal bool Reached => LimitBytes > 0 && ReceivedBytes >= LimitBytes;
    internal bool HasUnsavedUsage => ReceivedBytes != saved;

    internal void Record(int bytes) => Interlocked.Add(ref received, bytes);
    internal void MarkSaved(long bytes) => saved = bytes;
}
