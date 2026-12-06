using FinalDPI.Core.Presets;

namespace FinalDPI.Core.Engines;

/// <summary>Absolute, service-owned directories: the engine's install folder and <c>ProgramData\FinalDPI\lists</c>.</summary>
public sealed record EnginePaths(string EngineDir, string ListsDir);

/// <summary>
/// Run-time options for <see cref="EngineArgs.Build"/>.
/// </summary>
/// <param name="AutoAdd">
/// <c>settings.AutoAddEnabled</c> (A20, default on). Off: the fork gets no <c>--fdpi-autoadd</c> and Zapret2 no
/// <c>--hostlist-auto*</c>.
/// </param>
/// <param name="ObserveOnly">
/// A11: fork only, no packet modification, auto-add detection only (NothingToFix / no winner). Requires
/// <paramref name="AutoAdd"/> (A20: auto-add off means no observe-only engine at all).
/// </param>
public sealed record EngineArgsOptions(bool AutoAdd = true, bool ObserveOnly = false);

/// <summary>
/// Builds the full engine command line from a <see cref="Candidate"/> plus fixed, service-owned paths. Nothing from the
/// UI reaches it: candidate args come from the validated preset catalog, everything else is a constant or a path under
/// <see cref="EnginePaths"/> (spec §7).
/// </summary>
/// <remarks>
/// <para><b>GoodbyeDPI fork</b>: <c>c.Args --fdpi-manifest &lt;ListsDir&gt;\current [--fdpi-autoadd] [--fdpi-observe]</c>.
/// Because arguments are always present, GoodbyeDPI never falls back to its no-argument default (-9, which blocks QUIC).</para>
///
/// <para><b>Zapret2 (winws2)</b> — what was verified, in <c>bol-van/zapret2</c> <c>docs/manual.en.md</c> (master a6ea85f,
/// 2026-12-06) and its source, before choosing the layout below:</para>
/// <list type="number">
/// <item>Profiles: <c>--new[=name]</c> starts a new profile, <c>--name</c> names the current one (manual L668-674). Profiles
/// are checked left to right and only the first match wins; no match = empty profile 0, no action (L803-806). The first
/// profile starts implicitly at the first profile option, so a leading <c>--new</c> would create an empty profile 1 that
/// matches everything and shadows ours (source <c>nfq2/nfqws.c</c> IDX_NEW) — profile 1 is therefore named with
/// <c>--name</c>, later ones start with <c>--new=name</c>.</item>
/// <item>Hostname and L7 protocol are unknown at flow start; once known, the profile search runs again ("jump"); for TLS
/// this happens within the ClientHello (L808-814). Filter groups tcp/udp/icmp/ipp are OR-ed; once any is set, the
/// others are blocked (L816-817), so a <c>--filter-tcp</c> profile never sees UDP and vice versa.</item>
/// <item>Hostlist + ipset in one profile combine with <b>AND</b>, not OR: <c>dp_match</c> requires <c>IpsetCheck</c>
/// and then the hostlist check (source <c>nfq2/desync.c</c> dp_match; the manual does not state it). Hence one profile
/// for listed IPs and a separate one for listed hosts.</item>
/// <item>Hostlist rules (L863-887): with hostlists present (include <i>or exclude</i>, <c>PROFILE_HOSTLISTS_EMPTY</c> in
/// <c>nfq2/params.h</c>) a profile is never selected without a hostname. <b>All list files empty = no filter at all</b>
/// (L866; empty ipsets likewise pass, <c>nfq2/ipset.c</c> IpsetCheck_), i.e. the profile would act on every flow. Each
/// profile therefore carries a fixed, never-matching sentinel (<see cref="HostlistSentinel"/> via
/// <c>--hostlist-domains</c>, <see cref="IpsetSentinel"/> via <c>--ipset-ip</c>, L682/L686) so an empty list file can
/// never widen it. Subdomains match automatically, <c>^</c> = exact (L881-882), exclude wins over include.</item>
/// <item>With <c>--hostlist-auto</c> the profile is selected for every flow with a known hostname, the strategy is applied
/// only to included hosts, unlisted hosts are watched for failures (L870-875). That would also swallow flows to listed
/// IPs, so the IP profile comes <b>first</b>. Defaults: fail threshold 3, fail time 60 s, retransmission threshold 3
/// (L690-692); FinalDPI passes threshold and time explicitly (spec §9a). Failure/success detection (L889-911) sees
/// inbound RST/SYN-ACK/FIN without extra interception (L614); inbound data is not intercepted (<c>--wf-tcp-in</c>
/// would route all downloads through winws2), so success is mostly seen from outgoing sequence progress.
/// Additions are written to the auto file but logged only with <c>--debug</c> (<c>nfq2/desync.c</c>); the service
/// watches the file (spec §9a).</item>
/// <item>Hostlist and ipset files are reloaded automatically when modified, no restart (L877). Each (re)load prints
/// <c>Loaded N hosts from &lt;file&gt;</c> / <c>Loaded N ip/subnets from &lt;file&gt;</c> on the console even without
/// <c>--debug</c> (DLOG_CONDUP, L1002; <c>nfq2/hostlist.c</c>, <c>nfq2/ipset.c</c>), parsed as
/// <see cref="ListFileLoaded"/>. The reload is lazy: it happens when the next packet is matched against that profile,
/// so an acknowledgement needs traffic (A5 canary or probe). Files must exist at start-up.</item>
/// <item>Discord voice: L7 protocol <c>discord</c>, payload <c>discord_ip_discovery</c>, UDP (L781); usable with
/// <c>--filter-l7=discord</c> (L680). Voice server IPs are assigned per call, so the voice profile is scoped by the
/// Discord protocol itself (plus the whitelist IPs), not by an ipset. Default strategy and ports follow Zapret2's own
/// example (<c>init.d/custom.d.examples.linux/50-discord-media</c>: ports 50000-50099,19294-19344; widened here to
/// 50000-65535 per plan Task 9).</item>
/// <item>WinDivert constructor (L733-751): <c>--wf-tcp-out</c>/<c>--wf-udp-out</c> port lists; non-global addresses are
/// filtered out by default (L616), which is why the RFC 5737 <see cref="IpsetSentinel"/> can never match;
/// <c>--lua-init=@file</c> runs once at start (L665). All values use <c>=</c> (L631).</item>
/// </list>
/// <para>Resulting layout: global <c>--wf-*</c> and three <c>--lua-init</c>; profile <c>fdpi-ips</c> (tcp 80,443; ipset +
/// sentinel; ipset-exclude; hostlist-exclude; strategy); profile <c>fdpi-hosts</c> (tcp 80,443; hostlist + sentinel;
/// hostlist-exclude; ipset-exclude; optional auto list; strategy); optional profile <c>fdpi-voice</c> (udp voice ports;
/// <c>--filter-l7=discord</c>; ipset-exclude; voice strategy). Every list argument sits inside the profile it scopes (A10).
/// IP-listed flows whose hostname is on the whitelist are left alone; while <c>hosts-exclude.txt</c> is non-empty an
/// IP-listed flow with no readable hostname is left alone too (stricter than A4, "when in doubt, don't touch").</para>
/// </remarks>
public static class EngineArgs
{
    public const string ManifestFile = "current";
    public const string ZapretDir = "zapret";
    public const string ZapretHosts = "hosts.txt";
    public const string ZapretHostsExclude = "hosts-exclude.txt";
    public const string ZapretIps = "ips.txt";
    public const string ZapretIpsExclude = "ips-exclude.txt";
    public const string ZapretAutoHosts = "auto.txt";

    public const string TcpPorts = "80,443";
    public const string VoiceUdpPorts = "19294-19344,50000-65535";

    /// <summary>Never-matching host (RFC 6761 <c>.invalid</c>) that keeps the hosts profile's include list non-empty.</summary>
    public const string HostlistSentinel = "fdpi-sentinel.invalid";

    /// <summary>Never-matching address (RFC 5737 TEST-NET-1) that keeps the IP profile's ipset non-empty.</summary>
    public const string IpsetSentinel = "192.0.2.1";

    public const int AutoFailThreshold = 3;
    public const int AutoFailTimeSeconds = 60;

    public static readonly IReadOnlyList<string> LuaInitScripts = ["zapret-lib.lua", "zapret-antidpi.lua", "zapret-auto.lua"];

    /// <summary>Voice strategy when a voice candidate has no <see cref="Candidate.VoiceArgs"/>.</summary>
    public static readonly IReadOnlyList<string> DefaultVoiceArgs =
        ["--payload=discord_ip_discovery", "--lua-desync=fake:blob=0x00000000000000000000000000000000:repeats=2"];

    public static string ManifestPath(EnginePaths p) => Path.Combine(p.ListsDir, ManifestFile);

    public static string ZapretListPath(EnginePaths p, string file) => Path.Combine(p.ListsDir, ZapretDir, file);

    /// <exception cref="ArgumentException">Relative paths, observe-only without auto-add, or observe-only on Zapret2.</exception>
    public static IReadOnlyList<string> Build(Candidate c, EnginePaths p, EngineArgsOptions? options = null)
    {
        options ??= new EngineArgsOptions();
        if (!Path.IsPathFullyQualified(p.EngineDir) || !Path.IsPathFullyQualified(p.ListsDir))
            throw new ArgumentException("Engine and list directories must be absolute.", nameof(p));
        if (options.ObserveOnly && !options.AutoAdd)
            throw new ArgumentException("Observe-only exists only for auto-add; with auto-add off no observe engine runs.", nameof(options));

        return c.Engine switch
        {
            EngineKind.GoodbyeDpi => BuildGoodbyeDpi(c, p, options),
            EngineKind.Zapret2 when options.ObserveOnly =>
                throw new ArgumentException("Observe-only mode is implemented by the GoodbyeDPI fork only.", nameof(options)),
            EngineKind.Zapret2 => BuildZapret2(c, p, options),
            _ => throw new ArgumentOutOfRangeException(nameof(c)),
        };
    }

    private static List<string> BuildGoodbyeDpi(Candidate c, EnginePaths p, EngineArgsOptions o)
    {
        var args = new List<string>(c.Args) { "--fdpi-manifest", ManifestPath(p) };
        if (o.AutoAdd) args.Add("--fdpi-autoadd");
        if (o.ObserveOnly) args.Add("--fdpi-observe");
        return args;
    }

    private static List<string> BuildZapret2(Candidate c, EnginePaths p, EngineArgsOptions o)
    {
        string hosts = ZapretListPath(p, ZapretHosts);
        string hostsExclude = ZapretListPath(p, ZapretHostsExclude);
        string ips = ZapretListPath(p, ZapretIps);
        string ipsExclude = ZapretListPath(p, ZapretIpsExclude);

        var args = new List<string> { "--wf-tcp-out=" + TcpPorts };
        if (c.HasVoiceProfile) args.Add("--wf-udp-out=" + VoiceUdpPorts);
        foreach (var script in LuaInitScripts)
            args.Add("--lua-init=@" + Path.Combine(p.EngineDir, "lua", script));

        // Profile 1: listed IPs. First, because an auto-host profile would otherwise win every flow with a hostname.
        args.Add("--name=fdpi-ips");
        args.Add("--filter-tcp=" + TcpPorts);
        args.Add("--ipset=" + ips);
        args.Add("--ipset-ip=" + IpsetSentinel);
        args.Add("--ipset-exclude=" + ipsExclude);
        args.Add("--hostlist-exclude=" + hostsExclude);
        args.AddRange(c.Args);

        // Profile 2: listed hosts (+ auto-add detection for unlisted hosts).
        args.Add("--new=fdpi-hosts");
        args.Add("--filter-tcp=" + TcpPorts);
        args.Add("--hostlist=" + hosts);
        args.Add("--hostlist-domains=" + HostlistSentinel);
        args.Add("--hostlist-exclude=" + hostsExclude);
        args.Add("--ipset-exclude=" + ipsExclude);
        if (o.AutoAdd)
        {
            args.Add("--hostlist-auto=" + ZapretListPath(p, ZapretAutoHosts));
            args.Add("--hostlist-auto-fail-threshold=" + AutoFailThreshold);
            args.Add("--hostlist-auto-fail-time=" + AutoFailTimeSeconds);
        }
        args.AddRange(c.Args);

        // Profile 3: Discord voice (UDP), scoped by the Discord L7 protocol.
        if (c.HasVoiceProfile)
        {
            args.Add("--new=fdpi-voice");
            args.Add("--filter-udp=" + VoiceUdpPorts);
            args.Add("--filter-l7=discord");
            args.Add("--ipset-exclude=" + ipsExclude);
            args.AddRange(c.VoiceArgs ?? DefaultVoiceArgs);
        }
        return args;
    }
}
