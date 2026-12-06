namespace FinalDPI.Core.Dns;

/// <summary>Platform access to adapter DNS settings. The Windows implementation lives in the Service.</summary>
public interface IDnsAdapterApi
{
    /// <summary>Adapters that are up and have a gateway (the ones whose DNS matters).</summary>
    IReadOnlyList<AdapterDnsSnapshot> ReadActive();

    void SetStatic(AdapterDnsSnapshot adapter, IReadOnlyList<string> v4, IReadOnlyList<string> v6);

    /// <summary>Re-applies a recorded configuration (static list or DHCP) to the adapter with the same id.</summary>
    void Restore(AdapterDnsSnapshot original);

    void FlushCache();
}

/// <summary>Runs and checks the local encrypted resolver (bundled DnsCrypt-Proxy).</summary>
public interface IResolverHost
{
    /// <summary>Validates a configuration without starting it (<c>dnscrypt-proxy -check</c>).</summary>
    Task<bool> CheckConfigAsync(string configPath, CancellationToken ct);

    Task StartAsync(string configPath, CancellationToken ct);

    Task StopAsync(CancellationToken ct);

    bool IsRunning { get; }

    /// <summary>Resolves <paramref name="name"/> through the resolver listening on <paramref name="server"/>.</summary>
    Task<bool> AnswersAsync(System.Net.IPAddress server, string name, TimeSpan timeout, CancellationToken ct);
}
