using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;
using FinalDPI.Core.State;
using FinalDPI.Service;
using FinalDPI.Service.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// FinalDPI service host (plan Task 17).
//   (no args)              run as the Windows service "FinalDPI" (LocalSystem)
//   --console              run in the foreground for development (console + file log)
//   --install-claim <tok>  installer: store the owner-claim token hash (A17), exit
//   --cleanup              uninstall: stop, restore DNS and other tools, remove WinDivert if unused (A16), exit 0
var paths = ServicePaths.Default();

var claimIndex = Array.IndexOf(args, "--install-claim");
if (claimIndex >= 0)
{
    return InstallClaim.Run(claimIndex + 1 < args.Length ? args[claimIndex + 1] : null, paths, new WindowsAclService(), Console.Out);
}

if (args.Contains("--cleanup"))
{
    await ServiceHost.RunCleanupAsync(paths);
    return 0; // uninstall must never fail on cleanup
}

var console = args.Contains("--console");
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = [],
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Services.AddWindowsService(o => o.ServiceName = "FinalDPI");
builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(console ? LogLevel.Debug : LogLevel.Information);
builder.Logging.AddProvider(new FileLoggerProvider(paths.LogsDir, console ? LogLevel.Debug : LogLevel.Information));
if (console)
{
    builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
}

ServiceHost.Compose(builder.Services, paths);
using var host = builder.Build();
await host.RunAsync();
return 0;

/// <summary>Composition root: the real Windows implementations behind the supervisor.</summary>
internal static class ServiceHost
{
    public static void Compose(IServiceCollection services, ServicePaths paths)
    {
        services.AddSingleton(paths);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<JobObject>();
        services.AddSingleton<WindowsNetworkMonitor>();
        services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(60) });
        services.AddSingleton(sp =>
        {
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("dnscrypt-proxy");
            return new DnscryptResolverHost(paths.DnscryptExe, new CommandRunner(), sp.GetRequiredService<JobObject>().Assign, line => log.LogInformation("{Line}", line));
        });
        services.AddSingleton(sp => new DnsManager(new NetshDnsAdapterApi(new CommandRunner()), sp.GetRequiredService<DnscryptResolverHost>(), paths.DataDir));
        services.AddSingleton(sp => CreateSupervisor(sp, paths));
        services.AddSingleton(sp => new PipeServer(sp.GetRequiredService<Supervisor>(), logger: sp.GetRequiredService<ILogger<PipeServer>>()));
        services.AddHostedService(sp =>
        {
            var supervisor = sp.GetRequiredService<Supervisor>();
            supervisor.AttachSink(sp.GetRequiredService<PipeServer>());
            return supervisor;
        });
        services.AddHostedService(sp => sp.GetRequiredService<PipeServer>());
    }

    private static Supervisor CreateSupervisor(IServiceProvider sp, ServicePaths paths)
    {
        var clock = sp.GetRequiredService<TimeProvider>();
        var http = sp.GetRequiredService<HttpClient>();
        var job = sp.GetRequiredService<JobObject>();
        var launcher = new SystemProcessLauncher(job.Assign);
        Supervisor? supervisor = null;
        EngineArgsOptions Options(Candidate c) => supervisor?.OptionsFor(c) ?? new EngineArgsOptions(AutoAdd: false);

        var goodbye = new ProcessEngine(EngineKind.GoodbyeDpi, paths.GoodbyeDpiExe,
            c => EngineArgs.Build(c, new EnginePaths(paths.GoodbyeDpiDir, paths.ListsDir), Options(c)), launcher);
        var zapret = new ProcessEngine(EngineKind.Zapret2, paths.Zapret2Exe,
            c => EngineArgs.Build(c, new EnginePaths(paths.Zapret2Dir, paths.ListsDir), Options(c)), launcher);

        var resolver = sp.GetRequiredService<DnscryptResolverHost>();
        var isp = new IspDetector(http, AsnMapper.Load(paths.PresetsDir));
        var sc = new ScServiceControl();
        supervisor = new Supervisor(new SupervisorDeps
        {
            Paths = paths,
            Engines = k => k == EngineKind.GoodbyeDpi ? goodbye : zapret,
            Probes = new StandardProbeFactory(SinkholeSet.Load(Path.Combine(paths.PresetsDir, "sinkholes.json"))),
            Services = sc,
            IsOwnDriver = () => sc.IsDriverFrom(WinDivertGuard.DefaultDriverServiceName, AppContext.BaseDirectory),
            WinDivertConsumersRunning = () => WinDivertConsumers.AnyRunning(AppContext.BaseDirectory),
            Candidates = PresetCatalog.Load(paths.PresetsDir).All,
            Dns = sp.GetRequiredService<DnsManager>(),
            DnsAdapters = new NetshDnsAdapterApi(new CommandRunner()),
            BuiltIns = new BuiltInLists(paths.BundledListsDir, new AdultListUpdater(http, paths.DataDir, clock, paths.BundledAdultList)),
            DetectIsp = async ct => (await isp.DetectAsync(ct).ConfigureAwait(false)).Isp,
            Acl = new WindowsAclService(),
            Network = sp.GetRequiredService<WindowsNetworkMonitor>(),
            Clock = clock,
            Logger = sp.GetRequiredService<ILogger<Supervisor>>(),
        });
        resolver.UnexpectedExit += supervisor.NotifyResolverExited;
        return supervisor;
    }

    public static async Task RunCleanupAsync(ServicePaths paths)
    {
        using var logs = new FileLoggerProvider(paths.LogsDir);
        var log = logs.CreateLogger("Cleanup");
        try
        {
            var clock = TimeProvider.System;
            var sc = new ScServiceControl();
            var adapters = new NetshDnsAdapterApi(new CommandRunner());
            using var resolver = new DnscryptResolverHost(paths.DnscryptExe, new CommandRunner());
            var dns = new DnsManager(adapters, resolver, paths.DataDir);
            var guard = new WinDivertGuard(sc, clock);
            var tools = new OtherToolsCoordinator(new OtherToolsDetector(sc, guard, clock), sc, guard, dns, adapters, paths.DataDir, clock, log);
            var cleanup = new Cleanup(sc, tools, dns, new SettingsStore(paths.DataDir), new WindowsStrayProcessKiller(), paths.EngineDirs, clock, log);
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await cleanup.RunAsync(cts.Token);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Cleanup failed");
        }
    }
}
