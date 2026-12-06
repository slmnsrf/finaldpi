using FinalDPI.Core.Engines;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;

namespace FinalDPI.Core.Tests.Engines;

public class EngineArgsTests
{
    private static readonly string EngineDir = Path.Combine(Path.GetTempPath(), "FinalDPI Engine", "zapret2");
    private static readonly string ListsDir = Path.Combine(Path.GetTempPath(), "FinalDPI Data", "lists");
    private static readonly EnginePaths Paths = new(EngineDir, ListsDir);

    private static string Z(string file) => Path.Combine(ListsDir, "zapret", file);
    private static string Lua(string file) => "--lua-init=@" + Path.Combine(EngineDir, "lua", file);

    private static readonly Candidate Gd = new("gd-standard", EngineKind.GoodbyeDpi, ["-5", "--set-ttl", "5"], [IspId.TurkTelekom],
        BlocksQuicGlobally: false, HasVoiceProfile: false, Complexity: 2, Verified: true);

    private static readonly Candidate Z2 = new("z2-multidisorder", EngineKind.Zapret2,
        ["--payload=tls_client_hello", "--lua-desync=multidisorder:pos=2:seqovl=1"], [IspId.TurkTelekom],
        BlocksQuicGlobally: false, HasVoiceProfile: false, Complexity: 1, Verified: false);

    private static readonly Candidate Z2Voice = Z2 with
    {
        Id = "z2-multidisorder-voice",
        HasVoiceProfile = true,
        VoiceArgs = ["--payload=discord_ip_discovery", "--lua-desync=fake:blob=0x00000000:repeats=6"],
    };

    [Fact]
    public void Args_GoodbyeDpi_AppendsManifest()
    {
        var args = EngineArgs.Build(Gd, Paths);

        Assert.Equal(["-5", "--set-ttl", "5", "--fdpi-manifest", Path.Combine(ListsDir, "current"), "--fdpi-autoadd"], args);
    }

    [Fact]
    public void AutoAddDefault_On() => Assert.True(new EngineArgsOptions().AutoAdd);

    [Fact]
    public void AutoAddOff_ArgsOmitAutoFlags()
    {
        var options = new EngineArgsOptions(AutoAdd: false);

        var gd = EngineArgs.Build(Gd, Paths, options);
        var z2 = EngineArgs.Build(Z2, Paths, options);

        Assert.Equal(["-5", "--set-ttl", "5", "--fdpi-manifest", Path.Combine(ListsDir, "current")], gd);
        Assert.DoesNotContain(z2, a => a.StartsWith("--hostlist-auto", StringComparison.Ordinal));
    }

    [Fact]
    public void ObserveOnly_GoodbyeDpi_AddsObserveFlag()
    {
        var args = EngineArgs.Build(Gd, Paths, new EngineArgsOptions(AutoAdd: true, ObserveOnly: true));

        Assert.Equal(["-5", "--set-ttl", "5", "--fdpi-manifest", Path.Combine(ListsDir, "current"), "--fdpi-autoadd", "--fdpi-observe"], args);
    }

    [Fact]
    public void AutoAddOff_NoObserveEngine() =>
        Assert.Throws<ArgumentException>(() => EngineArgs.Build(Gd, Paths, new EngineArgsOptions(AutoAdd: false, ObserveOnly: true)));

    [Fact]
    public void ObserveOnly_Zapret2_NotSupported() =>
        Assert.Throws<ArgumentException>(() => EngineArgs.Build(Z2, Paths, new EngineArgsOptions(ObserveOnly: true)));

    [Fact]
    public void Args_Zapret2_ListsAndAutoHost()
    {
        var args = EngineArgs.Build(Z2, Paths);

        string[] expected =
        [
            "--wf-tcp-out=80,443",
            Lua("zapret-lib.lua"), Lua("zapret-antidpi.lua"), Lua("zapret-auto.lua"),
            // profile 1: listed IPs
            "--name=fdpi-ips",
            "--filter-tcp=80,443",
            "--ipset=" + Z("ips.txt"),
            "--ipset-ip=" + EngineArgs.IpsetSentinel,
            "--ipset-exclude=" + Z("ips-exclude.txt"),
            "--hostlist-exclude=" + Z("hosts-exclude.txt"),
            "--payload=tls_client_hello", "--lua-desync=multidisorder:pos=2:seqovl=1",
            // profile 2: listed hosts + auto-add
            "--new=fdpi-hosts",
            "--filter-tcp=80,443",
            "--hostlist=" + Z("hosts.txt"),
            "--hostlist-domains=" + EngineArgs.HostlistSentinel,
            "--hostlist-exclude=" + Z("hosts-exclude.txt"),
            "--ipset-exclude=" + Z("ips-exclude.txt"),
            "--hostlist-auto=" + Z("auto.txt"),
            "--hostlist-auto-fail-threshold=3",
            "--hostlist-auto-fail-time=60",
            "--payload=tls_client_hello", "--lua-desync=multidisorder:pos=2:seqovl=1",
        ];
        Assert.Equal(expected, args);
    }

    [Fact]
    public void Args_Zapret2_Voice_AddsUdpInterceptionAndScopedProfile()
    {
        var args = EngineArgs.Build(Z2Voice, Paths);

        Assert.Equal("--wf-tcp-out=80,443", args[0]);
        Assert.Equal("--wf-udp-out=" + EngineArgs.VoiceUdpPorts, args[1]);
        int voice = args.ToList().IndexOf("--new=fdpi-voice");
        Assert.True(voice > args.ToList().IndexOf("--new=fdpi-hosts"));
        Assert.Equal(
            [
                "--new=fdpi-voice",
                "--filter-udp=" + EngineArgs.VoiceUdpPorts,
                "--filter-l7=discord",
                "--ipset-exclude=" + Z("ips-exclude.txt"),
                "--payload=discord_ip_discovery", "--lua-desync=fake:blob=0x00000000:repeats=6",
            ],
            args.Skip(voice));
    }

    [Fact]
    public void Args_Zapret2_VoiceWithoutExplicitArgs_UsesDefaultVoiceStrategy()
    {
        var args = EngineArgs.Build(Z2 with { HasVoiceProfile = true }, Paths);

        Assert.Equal(EngineArgs.DefaultVoiceArgs, args.TakeLast(EngineArgs.DefaultVoiceArgs.Count));
        Assert.Contains("--filter-l7=discord", args);
    }

    [Fact]
    public void Args_Zapret2_NoVoice_NoUdp()
    {
        var args = EngineArgs.Build(Z2, Paths);

        Assert.DoesNotContain(args, a => a.Contains("udp", StringComparison.Ordinal) || a.Contains("discord", StringComparison.Ordinal));
    }

    [Fact]
    public void Args_Zapret2_FirstProfileIsNotEmpty()
    {
        // A leading "--new" would leave an empty first profile that matches all traffic and shadows ours.
        var args = EngineArgs.Build(Z2, Paths);

        Assert.DoesNotContain(args.TakeWhile(a => a.StartsWith("--wf-", StringComparison.Ordinal) || a.StartsWith("--lua-init", StringComparison.Ordinal)),
            a => a.StartsWith("--new", StringComparison.Ordinal));
        Assert.Equal(2, args.Count(a => a.StartsWith("--new", StringComparison.Ordinal) || a.StartsWith("--name", StringComparison.Ordinal)));
    }

    [Fact]
    public void Args_NeverContainUserInput()
    {
        foreach (var candidate in new[] { Gd, Z2, Z2Voice })
        {
            var args = EngineArgs.Build(candidate, Paths);

            // Candidate args pass through unchanged and contiguous.
            var joined = string.Join('\n', args);
            Assert.Contains(string.Join('\n', candidate.Args), joined, StringComparison.Ordinal);

            // Every other token is a fixed flag, possibly carrying a fixed value or a path under the two service-owned dirs.
            var strategy = candidate.Args.Concat(candidate.VoiceArgs ?? EngineArgs.DefaultVoiceArgs).ToHashSet();
            foreach (var token in args.Where(a => !strategy.Contains(a)))
            {
                if (token.StartsWith(ListsDir, StringComparison.Ordinal)) continue; // value of --fdpi-manifest
                Assert.StartsWith("--", token);
                var eq = token.IndexOf('=');
                if (eq < 0) continue;
                var value = token[(eq + 1)..].TrimStart('@');
                if (value.Contains(Path.DirectorySeparatorChar))
                    Assert.True(value.StartsWith(ListsDir, StringComparison.Ordinal) || value.StartsWith(EngineDir, StringComparison.Ordinal), token);
            }
        }
    }

    [Fact]
    public void Args_RelativePathsRejected()
    {
        Assert.Throws<ArgumentException>(() => EngineArgs.Build(Gd, new EnginePaths(EngineDir, "lists")));
        Assert.Throws<ArgumentException>(() => EngineArgs.Build(Z2, new EnginePaths("zapret2", ListsDir)));
    }
}
