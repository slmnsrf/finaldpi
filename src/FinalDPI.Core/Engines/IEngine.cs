using FinalDPI.Core.Presets;

namespace FinalDPI.Core.Engines;

/// <summary>One bypass engine process (goodbyedpi.exe fork or winws2.exe), supervised by the service.</summary>
public interface IEngine : IAsyncDisposable
{
    EngineKind Kind { get; }

    bool IsRunning { get; }

    /// <summary>Starts the engine with <paramref name="c"/>; throws if already running or if <c>c.Engine != Kind</c>.</summary>
    Task StartAsync(Candidate c, CancellationToken ct);

    /// <summary>Stops the engine and returns once its process has exited. No-op when not running.</summary>
    Task StopAsync(CancellationToken ct);

    /// <summary>Raised from a thread-pool thread; handlers must not block.</summary>
    event Action<EngineEvent>? Event;
}

public abstract record EngineEvent;

/// <summary>Fork acknowledgement: <c>lists loaded: generation G, N hosts, M ips</c> (spec §8.4, A5).</summary>
public sealed record ListsLoaded(int Generation, int Hosts, int Ips) : EngineEvent;

/// <summary>Fork auto-add detection: <c>autohost &lt;host&gt;</c> (spec §9a). Host is lower-cased, not yet validated as an entry.</summary>
public sealed record AutoHost(string Host) : EngineEvent;

/// <summary>
/// Zapret2 (re)loaded one list file: <c>Loaded N hosts from &lt;file&gt;</c> / <c>Loaded N ip/subnets from &lt;file&gt;</c>.
/// Printed on the console even without <c>--debug</c> (DLOG_CONDUP), at start-up and on every reload. Reloads are lazy:
/// Zapret2 checks a file's modification signature only when a packet is matched against that profile.
/// </summary>
public sealed record ListFileLoaded(string Path, int Count, bool IsIpset) : EngineEvent;

/// <summary>Any other output line, for logs and diagnostics.</summary>
public sealed record EngineOutput(string Line, bool IsError) : EngineEvent;

/// <summary>The engine process ended. <paramref name="Requested"/> is true when <see cref="IEngine.StopAsync"/> caused it.</summary>
public sealed record Exited(int Code, bool Requested = false) : EngineEvent;
