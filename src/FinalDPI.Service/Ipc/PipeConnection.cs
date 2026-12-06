using System.IO.Pipes;
using System.Threading.Channels;
using FinalDPI.Core.Ipc;
using Microsoft.Extensions.Logging;

namespace FinalDPI.Service.Ipc;

/// <summary>
/// One connected client: a read loop (requests, dispatched concurrently), a single writer draining an outgoing queue
/// (responses and events, so writes never interleave), and an idle watchdog that closes connections which neither
/// subscribed nor sent anything for the idle timeout while no request is in flight.
/// </summary>
internal sealed class PipeConnection : IDisposable
{
    private const int OutgoingQueue = 256;

    private readonly NamedPipeServerStream _pipe;
    private readonly PipeDispatcher _dispatcher;
    private readonly IPipeCallerResolver _resolver;
    private readonly PipeServerOptions _options;
    private readonly ILogger _log;
    private readonly CancellationToken _serverStopping;
    private readonly CancellationTokenSource _closed = new();
    private readonly Channel<string> _out = Channel.CreateBounded<string>(new BoundedChannelOptions(OutgoingQueue)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
    });

    private long _lastActivity = Environment.TickCount64;
    private int _inFlight;
    private volatile bool _subscribed;
    private volatile PipeCaller? _caller;

    public PipeConnection(NamedPipeServerStream pipe, PipeDispatcher dispatcher, IPipeCallerResolver resolver, PipeServerOptions options, ILogger log, CancellationToken serverStopping)
    {
        _pipe = pipe;
        _dispatcher = dispatcher;
        _resolver = resolver;
        _options = options;
        _log = log;
        _serverStopping = serverStopping;
    }

    public bool IsSubscribed => _subscribed;

    /// <summary>Null until the first line has been read (impersonation needs data from the client first).</summary>
    public PipeCaller? Caller => _caller;

    public async Task RunAsync()
    {
        var writer = Task.Run(WriteLoopAsync);
        var watchdog = Task.Run(IdleWatchdogAsync);
        var reader = new PipeLineReader(_pipe, PipeProtocol.MaxLineBytes);
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(_closed.Token);
                }
                catch (InvalidDataException)
                {
                    _out.Writer.TryWrite(PipeDispatcher.Error(0, IpcErrors.TooLarge));
                    break;
                }

                if (line is null) break;
                Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);
                if (line.Length == 0) continue;

                _caller ??= _resolver.Resolve(_pipe);

                if (Interlocked.Increment(ref _inFlight) > _options.MaxInFlightPerConnection)
                {
                    Interlocked.Decrement(ref _inFlight);
                    Enqueue(PipeDispatcher.Error(0, IpcErrors.Busy));
                    continue;
                }

                _ = HandleAsync(line, _caller);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // client went away or the connection was closed
        }
        finally
        {
            _out.Writer.TryComplete();
            await Task.WhenAny(writer, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
            Close();
            await Task.WhenAll(writer, watchdog).ConfigureAwait(false);
        }
    }

    /// <summary>Queues an event line; closes the connection if the client is not keeping up.</summary>
    public void Send(string line)
    {
        if (!_out.Writer.TryWrite(line) && !_closed.IsCancellationRequested)
        {
            _log.LogWarning("Pipe: client queue full, closing connection");
            Close();
        }
    }

    public void Close()
    {
        if (_closed.IsCancellationRequested) return;
        try
        {
            _closed.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _out.Writer.TryComplete();
        try
        {
            _pipe.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        Close();
        _closed.Dispose();
    }

    private async Task HandleAsync(string line, PipeCaller caller)
    {
        try
        {
            var response = await _dispatcher.HandleAsync(line, caller, () => _subscribed = true, _serverStopping).ConfigureAwait(false);
            Enqueue(response);
        }
        catch (OperationCanceledException)
        {
            // server stopping
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Pipe: request handling failed");
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);
        }
    }

    private void Enqueue(string line)
    {
        if (!_out.Writer.TryWrite(line) && !_closed.IsCancellationRequested)
        {
            Close(); // responses never drop silently: a client that stopped reading is cut off
        }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var line in _out.Reader.ReadAllAsync(_closed.Token).ConfigureAwait(false))
            {
                await PipeProtocol.WriteLineAsync(_pipe, line, PipeProtocol.MaxResponseBytes, _closed.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidDataException)
        {
        }
        finally
        {
            Close();
        }
    }

    private async Task IdleWatchdogAsync()
    {
        var idleMs = (long)_options.IdleTimeout.TotalMilliseconds;
        var period = TimeSpan.FromMilliseconds(Math.Clamp(idleMs / 4, 10, 1000));
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                await Task.Delay(period, _closed.Token).ConfigureAwait(false);
                if (_subscribed || Volatile.Read(ref _inFlight) > 0) continue;
                if (Environment.TickCount64 - Interlocked.Read(ref _lastActivity) >= idleMs)
                {
                    _log.LogDebug("Pipe: idle connection closed");
                    Close();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
