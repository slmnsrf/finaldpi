using System.Collections.Concurrent;
using System.IO.Pipes;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.State;
using FinalDPI.Service.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinalDPI.Service;

/// <summary>Pipe server settings. Defaults are the production values from <see cref="PipeProtocol"/>.</summary>
public sealed record PipeServerOptions
{
    /// <summary>Pipe name; tests use a unique one.</summary>
    public string PipeName { get; init; } = PipeProtocol.PipeName;

    /// <summary>Concurrent clients served; further connections get <c>busy</c> and are closed.</summary>
    public int MaxClients { get; init; } = PipeProtocol.MaxClients;

    /// <summary>Connections that never subscribe are closed after this long without a request (none in flight).</summary>
    public TimeSpan IdleTimeout { get; init; } = PipeProtocol.IdleTimeout;

    /// <summary>Requests one connection may have in flight; more are answered <c>busy</c>.</summary>
    public int MaxInFlightPerConnection { get; init; } = 8;
}

/// <summary>
/// Named-pipe server (spec §7, plan Task 16, A17): line-delimited JSON over <see cref="PipeOptions"/> byte mode,
/// ACL from <see cref="PipeSecurityFactory"/>, per-request authorization via <see cref="PipeDispatcher"/>, events to
/// subscribed connections with domain-bearing events filtered to owner/admin connections. One instance is always
/// listening, so the pipe name never lapses while the server runs; the first instance is created with
/// <see cref="PipeOptions.FirstPipeInstance"/> so an existing (squatted) pipe is detected instead of joined.
/// </summary>
public sealed class PipeServer : IPipeEventSink, IHostedService, IAsyncDisposable
{
    private static readonly byte[] BusyLine = System.Text.Encoding.UTF8.GetBytes(PipeDispatcher.Error(0, IpcErrors.Busy) + "\n");

    private readonly IPipeHandler _handler;
    private readonly PipeServerOptions _options;
    private readonly IPipeCallerResolver _resolver;
    private readonly ILogger _log;
    private readonly PipeDispatcher _dispatcher;
    private readonly ConcurrentDictionary<PipeConnection, Task> _connections = new();
    private CancellationTokenSource? _stopping;
    private Task? _listener;
    private int _stopRequested;
    private int _disposed;

    public PipeServer(IPipeHandler handler, PipeServerOptions? options = null, IPipeCallerResolver? resolver = null, ILogger<PipeServer>? logger = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _options = options ?? new PipeServerOptions();
        _resolver = resolver ?? new WindowsPipeCallerResolver();
        _log = (ILogger?)logger ?? NullLogger.Instance;
        _dispatcher = new PipeDispatcher(handler, _log);
    }

    /// <summary>Connected clients right now.</summary>
    public int ConnectionCount => _connections.Count;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_listener is not null) throw new InvalidOperationException("Pipe server already started.");
        _stopping = new CancellationTokenSource();
        _listener = Task.Run(() => ListenAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopping is null || _listener is null) return;
        if (Interlocked.Exchange(ref _stopRequested, 1) == 0) await _stopping.CancelAsync().ConfigureAwait(false);
        foreach (var c in _connections.Keys) c.Close();
        try
        {
            await Task.WhenAll(_connections.Values.Append(_listener)).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Stops the server. Idempotent; a disposed server cannot be restarted (create a new one).</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _stopping?.Dispose();
    }

    public void PublishStatus(ServiceStatus status) => Publish(IpcEvents.Status, status);

    public void PublishTestProgress(TestProgressEvent e) => Publish(IpcEvents.TestProgress, e);

    public void PublishListsApplied(ListsAppliedEvent e) => Publish(IpcEvents.ListsApplied, e);

    public void PublishAutoAdded(AutoAddedEvent e) => Publish(IpcEvents.AutoAdded, e);

    public void PublishOtherToolsFound(OtherToolsFoundEvent e) => Publish(IpcEvents.OtherToolsFound, e);

    private void Publish<T>(string eventName, T payload)
    {
        if (_connections.IsEmpty) return;
        var line = PipeProtocol.Serialize(new EventEnvelope(eventName, PipeProtocol.ToNode(payload)));
        if (System.Text.Encoding.UTF8.GetByteCount(line) + 1 > PipeProtocol.MaxResponseBytes)
        {
            _log.LogWarning("Pipe: {Event} event too large, dropped", eventName);
            return;
        }

        var ownerSid = _handler.OwnerSid;
        foreach (var c in _connections.Keys)
        {
            if (!c.IsSubscribed || c.Caller is not { } caller) continue;
            if (!IpcEvents.MayReceive(eventName, caller.Sid, caller.IsAdmin, ownerSid)) continue;
            c.Send(line);
        }
    }

    private NamedPipeServerStream CreateInstance(bool first) =>
        NamedPipeServerStreamAcl.Create(
            _options.PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            inBufferSize: 0,
            outBufferSize: 0,
            PipeSecurityFactory.Create());

    private async Task ListenAsync(CancellationToken stop)
    {
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = CreateInstance(first);
                first = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogError(ex, "Pipe: cannot create {Pipe} (already in use by another process?)", _options.PipeName);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            try
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            if (_connections.Count >= _options.MaxClients)
            {
                _ = RejectBusyAsync(pipe);
                continue;
            }

            var connection = new PipeConnection(pipe, _dispatcher, _resolver, _options, _log, stop);
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _connections[connection] = tcs.Task;
            _ = Task.Run(async () =>
            {
                try
                {
                    await connection.RunAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Pipe: connection failed");
                }
                finally
                {
                    _connections.TryRemove(connection, out _);
                    connection.Dispose();
                    tcs.TrySetResult();
                }
            }, CancellationToken.None);
        }
    }

    private static async Task RejectBusyAsync(NamedPipeServerStream pipe)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await pipe.WriteAsync(BusyLine, cts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }
}
