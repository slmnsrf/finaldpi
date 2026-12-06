namespace FinalDPI.Core.Dns;

/// <summary>The user's DNS setting (spec §11). System-wide when not <see cref="Keep"/>.</summary>
public enum DnsChoice
{
    /// <summary>Keep the user's DNS unless the test finds redirection for enabled targets; then Cloudflare.</summary>
    Automatic,
    Cloudflare,
    Google,
    AdGuard,
    Custom,
    /// <summary>Never change system DNS.</summary>
    Keep,
}
