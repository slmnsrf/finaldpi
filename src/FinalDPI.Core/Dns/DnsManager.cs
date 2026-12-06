using System.Net;
using FinalDPI.Core.State;

namespace FinalDPI.Core.Dns;

public enum DnsApplyResult
{
    /// <summary>Adapters now use the local encrypted resolver.</summary>
    Applied,
    /// <summary>The user's own DNS is in effect (restored or never changed).</summary>
    Kept,
    InvalidCustom,
    /// <summary>The bundled resolver rejected the generated configuration.</summary>
    ConfigRejected,
    /// <summary>Another resolver already listens on port 53 (e.g. SplitWire's DnsCrypt-Proxy).</summary>
    PortBusy,
    /// <summary>Our resolver did not answer on 127.0.0.1 and ::1; adapters were not touched.</summary>
    ResolverFailed,
    /// <summary>Changing an adapter failed; every adapter was restored.</summary>
    ApplyFailedRestored,
}

/// <summary>What FinalDPI changed, persisted before the first change so it can always be undone.</summary>
public sealed record DnsOwnership(IReadOnlyList<AdapterDnsSnapshot> Originals, DnsChoice Applied);

/// <summary>
/// Applies and reverts system DNS (spec §11, amendment A14). Never leaves the user without DNS:
/// the resolver is verified before adapters switch, the original settings are journalled first,
/// and any failure restores them.
/// </summary>
public sealed class DnsManager
{
    public static readonly IReadOnlyList<string> LoopbackV4 = ["127.0.0.1"];
    public static readonly IReadOnlyList<string> LoopbackV6 = ["::1"];
    private const string ProbeName = "www.google.com";

    private readonly IDnsAdapterApi _api;
    private readonly IResolverHost _resolver;
    private readonly string _ownershipPath;
    private readonly string _configPath;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _readyTimeout;

    public DnsManager(IDnsAdapterApi api, IResolverHost resolver, string dataDir, TimeSpan? probeTimeout = null, TimeSpan? readyTimeout = null)
    {
        _api = api;
        _resolver = resolver;
        _ownershipPath = Path.Combine(dataDir, "dns-ownership.json");
        _configPath = Path.Combine(dataDir, "dnscrypt", "dnscrypt-proxy.toml");
        _probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(3);
        _readyTimeout = readyTimeout ?? TimeSpan.FromSeconds(10);
    }

    public string ConfigPath => _configPath;

    public DnsOwnership? Ownership => JsonFile.Read<DnsOwnership>(_ownershipPath);

    /// <param name="choice">A concrete choice. <see cref="DnsChoice.Automatic"/> must be resolved by the caller (DnsAutoPolicy).</param>
    public async Task<DnsApplyResult> ApplyAsync(DnsChoice choice, string? custom, CancellationToken ct)
    {
        if (choice == DnsChoice.Automatic)
            throw new ArgumentException("Resolve Automatic to a concrete choice first.", nameof(choice));
        if (choice == DnsChoice.Keep)
        {
            await RestoreAsync(ct);
            return DnsApplyResult.Kept;
        }
        if (choice == DnsChoice.Custom && DnscryptConfig.ValidateCustom(custom) is not null)
            return DnsApplyResult.InvalidCustom;

        // Someone else answering on loopback before we start means port 53 is taken.
        if (!_resolver.IsRunning && await _resolver.AnswersAsync(IPAddress.Loopback, ProbeName, _probeTimeout, ct))
            return DnsApplyResult.PortBusy;

        Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
        var tmp = _configPath + ".new";
        await File.WriteAllTextAsync(tmp, DnscryptConfig.Render(choice, custom), ct);
        if (!await _resolver.CheckConfigAsync(tmp, ct))
        {
            File.Delete(tmp);
            return DnsApplyResult.ConfigRejected;
        }
        File.Move(tmp, _configPath, overwrite: true);

        if (_resolver.IsRunning) await _resolver.StopAsync(ct);
        await _resolver.StartAsync(_configPath, ct);
        if (!await ResolverHealthyAsync(ct))
        {
            await _resolver.StopAsync(ct);
            // If adapters were already pointing at us from an earlier choice, put the user back.
            if (Ownership is not null) await RestoreAdaptersAsync(ct);
            return DnsApplyResult.ResolverFailed;
        }

        var active = _api.ReadActive();
        var owned = Ownership;
        var originals = owned?.Originals.ToList() ?? [];
        foreach (var a in active)
        {
            if (originals.Any(o => o.InterfaceId == a.InterfaceId)) continue;
            // Re-applying: an un-journalled adapter already on loopback was set by us. On the first
            // apply a loopback setting belongs to someone else (e.g. SplitWire) and is journalled.
            if (owned is not null && IsOurs(a)) continue;
            originals.Add(a);
        }
        JsonFile.Write(_ownershipPath, new DnsOwnership(originals, choice)); // journal before change

        try
        {
            foreach (var a in active)
                _api.SetStatic(a, LoopbackV4, LoopbackV6);
            _api.FlushCache();
        }
        catch
        {
            await RestoreAdaptersAsync(ct);
            await _resolver.StopAsync(ct);
            return DnsApplyResult.ApplyFailedRestored;
        }
        return DnsApplyResult.Applied;
    }

    /// <summary>Puts back the user's original DNS (only on adapters FinalDPI still owns) and stops the resolver.</summary>
    public async Task RestoreAsync(CancellationToken ct)
    {
        if (_resolver.IsRunning) await _resolver.StopAsync(ct);
        if (Ownership is not null) await RestoreAdaptersAsync(ct);
    }

    /// <summary>
    /// Cheap boot check: true when an active adapter points only at loopback resolvers (IPv4 decisive) and none of them answers,
    /// while FinalDPI's resolver is not running. Such a system DNS cannot work, e.g. adapters left on 127.0.0.1 by an
    /// uninstalled SplitWire DnsCrypt-Proxy. Never changes anything.
    /// </summary>
    public async Task<bool> HasDeadLoopbackAsync(CancellationToken ct)
    {
        if (_resolver.IsRunning) return false;
        foreach (var adapter in _api.ReadActive().Where(a => a.IsLoopbackOnly && a.V4.Count > 0))
        {
            var answers = false;
            foreach (var server in adapter.V4)
            {
                if (IPAddress.TryParse(server, out var ip) && await _resolver.AnswersAsync(ip, ProbeName, _probeTimeout, ct))
                {
                    answers = true;
                    break;
                }
            }
            if (!answers) return true;
        }
        return false;
    }

    /// <summary>Called when the resolver process dies unexpectedly: the user must not be left without DNS.</summary>
    public Task OnResolverExitedAsync(CancellationToken ct) => RestoreAdaptersAsync(ct);

    private async Task RestoreAdaptersAsync(CancellationToken ct)
    {
        var owned = Ownership;
        if (owned is null) return;
        var current = _api.ReadActive().ToDictionary(a => a.InterfaceId);
        var foreignLoopbackAlive = !_resolver.IsRunning &&
            await _resolver.AnswersAsync(IPAddress.Loopback, ProbeName, _probeTimeout, ct);

        foreach (var original in owned.Originals)
        {
            if (!current.TryGetValue(original.InterfaceId, out var now)) continue; // adapter gone
            if (!IsOurs(now)) continue; // user or another tool changed it since: not ours to touch
            var target = original with { InterfaceIndex = now.InterfaceIndex };
            if (original.IsLoopbackOnly && !foreignLoopbackAlive)
            {
                // Originally pointed at a local resolver that no longer answers (e.g. removed
                // SplitWire DnsCrypt-Proxy): restoring it would leave the user without DNS.
                target = target with { V4 = [], V4Dhcp = true, V6 = [], V6Dhcp = true };
            }
            _api.Restore(target);
        }
        _api.FlushCache();
        File.Delete(_ownershipPath);
    }

    /// <summary>
    /// Polls until the resolver answers on both loopbacks or the ready timeout (default 10 s) passes. A single early query
    /// is not enough: before the listener binds, Windows rejects UDP at once (port unreachable).
    /// </summary>
    private async Task<bool> ResolverHealthyAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + _readyTimeout;
        bool v4 = false, v6 = false;
        while (true)
        {
            if (!_resolver.IsRunning) return false;
            v4 = v4 || await _resolver.AnswersAsync(IPAddress.Loopback, ProbeName, _probeTimeout, ct);
            v6 = v6 || await _resolver.AnswersAsync(IPAddress.IPv6Loopback, ProbeName, _probeTimeout, ct);
            if (v4 && v6) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    // IPv4 is decisive: adapters without IPv6 cannot carry the ::1 setting.
    private static bool IsOurs(AdapterDnsSnapshot a) => !a.V4Dhcp && a.V4.SequenceEqual(LoopbackV4);
}
