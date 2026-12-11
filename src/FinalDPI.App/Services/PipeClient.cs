using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;

namespace FinalDPI.App.Services;

/// <summary>Pipe client settings. Defaults are the production values.</summary>
public sealed record PipeClientOptions
{
    public string PipeName { get; init; } = PipeProtocol.PipeName;

    /// <summary>Wait between connection attempts while the service is unreachable.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long one attempt waits for the pipe to accept.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Per-request response timeout (diagnostics export and list applies can take a few seconds).</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Send <c>Subscribe</c> on every connect (events + no idle timeout). Off for one-shot use such as <c>--claim</c>.</summary>
    public bool Subscribe { get; init; } = true;

    /// <summary>
    /// Refuse a pipe whose owner is not SYSTEM or Administrators (a pipe squatted by another user would otherwise
    /// receive the claim token). Tests turn this off because their server runs as the test user.
    /// </summary>
    public bool VerifyServerOwner { get; init; } = true;
}

/// <summary>
/// Client for the FinalDPI service pipe. <see cref="Start"/> runs a background loop that connects, subscribes, and
/// reconnects every <see cref="PipeClientOptions.ReconnectDelay"/> while the service is down. Requests are typed and
/// throw <see cref="IpcException"/> (code from <see cref="IpcErrors"/>) on failure, including
/// <see cref="IpcErrors.Disconnected"/> when there is no connection. Events are raised on a background thread:
/// UI code must marshal to its dispatcher. No WPF dependency.
/// </summary>
public sealed class PipeClient : IFinalDpiClient
{
    private readonly PipeClientOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private Session? _session;
    private long _nextId;
    private volatile bool _connected;
    private volatile ServiceStatus? _lastStatus;
    private CallerRole _role = CallerRole.Viewer;

    public PipeClient(PipeClientOptions? options = null)
    {
        _options = options ?? new PipeClientOptions();
    }

    /// <summary>Raised with true after a connection (and subscription) is established, false when it drops.</summary>
    public event EventHandler<bool>? ConnectionChanged;

    /// <summary>A connection attempt failed with this code (e.g. <see cref="IpcErrors.UntrustedServer"/>); the loop keeps retrying.</summary>
    public event EventHandler<string>? ConnectionError;

    /// <summary>New status from the <c>Subscribe</c> snapshot or a <c>Status</c> event.</summary>
    public event EventHandler<ServiceStatus>? StatusChanged;

    public event EventHandler<TestProgressEvent>? TestProgress;

    public event EventHandler<ListsAppliedEvent>? ListsApplied;

    public event EventHandler<AutoAddedEvent>? AutoAdded;

    public event EventHandler<OtherToolsFoundEvent>? OtherToolsFound;

    public bool IsConnected => _connected;

    /// <summary>The caller's role as reported by the last <c>Subscribe</c> (Viewer until then).</summary>
    public CallerRole Role => _role;

    /// <summary>Latest known status, or null before the first one.</summary>
    public ServiceStatus? LastStatus => _lastStatus;

    /// <summary>Starts the connect/reconnect loop. Idempotent.</summary>
    public void Start()
    {
        if (_loop is not null) return;
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>Waits until connected. Returns false on timeout.</summary>
    public async Task<bool> WaitForConnectionAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!_connected)
        {
            if (Environment.TickCount64 >= deadline) return false;
            await Task.Delay(20, ct).ConfigureAwait(false);
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _session?.Close();
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
    }

    // ------------------------------------------------------------------ typed requests

    public Task<ServiceStatus> GetStatusAsync(CancellationToken ct = default) => SendAsync<ServiceStatus>(IpcMethods.GetStatus, null, ct);

    /// <summary>One-time owner claim with the installer's token (A17). On success <see cref="Role"/> becomes Owner (or stays Admin).</summary>
    public async Task ClaimOwnerAsync(string token, CancellationToken ct = default)
    {
        await SendAsync<Ack>(IpcMethods.ClaimOwner, new ClaimOwnerParams(token), ct).ConfigureAwait(false);
        if (_role == CallerRole.Viewer) _role = CallerRole.Owner;
    }

    public Task<ListsSnapshot> GetListsAsync(CancellationToken ct = default) => SendAsync<ListsSnapshot>(IpcMethods.GetLists, null, ct);

    public Task<RevisionResult> SetGroupAsync(GroupId group, bool enabled, CancellationToken ct = default) =>
        SendAsync<RevisionResult>(IpcMethods.SetGroup, new SetGroupParams(group, enabled), ct);

    public Task<AddEntriesResult> AddEntriesAsync(GroupId group, string text, CancellationToken ct = default) =>
        SendAsync<AddEntriesResult>(IpcMethods.AddEntries, new AddEntriesParams(group, text), ct);

    public Task<RevisionResult> RemoveEntryAsync(GroupId group, string value, CancellationToken ct = default) =>
        SendAsync<RevisionResult>(IpcMethods.RemoveEntry, new RemoveEntryParams(group, value), ct);

    public Task<AddEntriesResult> AddWhitelistAsync(string text, CancellationToken ct = default) =>
        SendAsync<AddEntriesResult>(IpcMethods.AddWhitelist, new AddWhitelistParams(text), ct);

    public Task<RevisionResult> RemoveWhitelistAsync(string value, CancellationToken ct = default) =>
        SendAsync<RevisionResult>(IpcMethods.RemoveWhitelist, new RemoveWhitelistParams(value), ct);

    public Task<RevisionResult> MoveToWhitelistAsync(GroupId group, string value, CancellationToken ct = default) =>
        SendAsync<RevisionResult>(IpcMethods.MoveToWhitelist, new MoveToWhitelistParams(group, value), ct);

    public Task SetAutoAddAsync(bool enabled, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.SetAutoAdd, new SetAutoAddParams(enabled), ct);

    public Task SetDnsAsync(DnsChoice choice, string? custom = null, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.SetDns, new SetDnsParams(choice, custom), ct);

    public Task StartTestAsync(TestMode mode, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.StartTest, new StartTestParams(mode), ct);

    public Task CancelTestAsync(CancellationToken ct = default) => SendAsync<Ack>(IpcMethods.CancelTest, null, ct);

    public Task TryAnotherAsync(CancellationToken ct = default) => SendAsync<Ack>(IpcMethods.TryAnother, null, ct);

    public Task VoiceAnswerAsync(VoiceAnswerKind answer, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.VoiceAnswer, new VoiceAnswerParams(answer), ct);

    public Task PauseAsync(int minutes, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.Pause, new PauseParams(minutes), ct);

    public Task ResumeAsync(CancellationToken ct = default) => SendAsync<Ack>(IpcMethods.Resume, null, ct);

    public Task ResetMarksAsync(MarkScope scope, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.ResetMarks, new ResetMarksParams(scope), ct);

    /// <summary>Null returns to automatic ISP detection.</summary>
    public Task SetIspAsync(IspId? isp, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.SetIsp, new SetIspParams(isp), ct);

    public Task<OtherToolsResult> StopOtherToolsAsync(IReadOnlyList<string> names, CancellationToken ct = default) =>
        SendAsync<OtherToolsResult>(IpcMethods.StopOtherTools, new OtherToolsParams(names), ct);

    public Task<OtherToolsResult> RestoreOtherToolsAsync(CancellationToken ct = default) =>
        SendAsync<OtherToolsResult>(IpcMethods.RestoreOtherTools, null, ct);

    /// <summary>Admin only: fails with <see cref="IpcErrors.Forbidden"/> from an unelevated app.</summary>
    public Task<OtherToolsResult> RemoveOtherToolsAsync(IReadOnlyList<string> names, CancellationToken ct = default) =>
        SendAsync<OtherToolsResult>(IpcMethods.RemoveOtherTools, new OtherToolsParams(names), ct);

    public Task<DiagnosticsResult> ExportDiagnosticsAsync(CancellationToken ct = default) =>
        SendAsync<DiagnosticsResult>(IpcMethods.ExportDiagnostics, null, ct);

    public Task SetLanguageAsync(UiLanguage language, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.SetLanguage, new SetLanguageParams(language), ct);

    public Task SetTrayIconAsync(bool visible, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.SetTrayIcon, new SetTrayIconParams(visible), ct);

    /// <summary>Null returns to the automatic choice.</summary>
    public Task SetMethodAsync(string? candidateId, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.SetMethod, new SetMethodParams(candidateId), ct);

    public Task SetEnabledAsync(bool enabled, CancellationToken ct = default) =>
        SendAsync<Ack>(IpcMethods.SetEnabled, new SetEnabledParams(enabled), ct);

    /// <summary>Generic request; prefer the typed methods.</summary>
    /// <exception cref="IpcException">Error response, no connection, timeout or malformed response.</exception>
    public Task<TResult> SendAsync<TResult>(string method, IIpcParams? parameters, CancellationToken ct = default)
        where TResult : class
    {
        var session = _session ?? throw new IpcException(IpcErrors.Disconnected);
        return SendAsync<TResult>(session, method, parameters, ct);
    }

    // ------------------------------------------------------------------ connection

    private async Task<TResult> SendAsync<TResult>(Session session, string method, IIpcParams? parameters, CancellationToken ct)
        where TResult : class
    {
        var id = Interlocked.Increment(ref _nextId);
        var paramsNode = parameters is null ? null : PipeProtocol.ToNode(parameters, parameters.GetType())?.AsObject();
        var line = PipeProtocol.Serialize(new RequestEnvelope(id, method, paramsNode));
        var tcs = new TaskCompletionSource<ResponseEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!session.Pending.TryAdd(id, tcs)) throw new InvalidOperationException("Duplicate request id.");
        try
        {
            // Close() cancels before failing pending requests, so a request added after that sweep is caught here.
            if (session.Closed.IsCancellationRequested) throw new IpcException(IpcErrors.Disconnected);
            try
            {
                await session.WriteAsync(line, ct).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                throw new IpcException(IpcErrors.TooLarge, ex);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw new IpcException(IpcErrors.Disconnected, ex);
            }

            ResponseEnvelope response;
            try
            {
                response = await tcs.Task.WaitAsync(_options.RequestTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                throw new IpcException(IpcErrors.Timeout, ex);
            }

            if (!response.Ok) throw new IpcException(response.Error ?? IpcErrors.Internal);
            try
            {
                return PipeProtocol.FromNode<TResult>(response.Result) ?? throw new IpcException(IpcErrors.Internal);
            }
            catch (JsonException ex)
            {
                throw new IpcException(IpcErrors.Internal, ex);
            }
        }
        finally
        {
            session.Pending.TryRemove(id, out _);
        }
    }

    private async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            Session? session = null;
            try
            {
                var pipe = new NamedPipeClientStream(".", _options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                session = new Session(pipe);
                await pipe.ConnectAsync(_options.ConnectTimeout, stop).ConfigureAwait(false);
                if (_options.VerifyServerOwner && !IsTrustedServer(pipe))
                {
                    throw new IpcException(IpcErrors.UntrustedServer);
                }

                _session = session;
                var reader = Task.Run(() => ReadLoopAsync(session), CancellationToken.None);
                if (_options.Subscribe)
                {
                    var sub = await SendAsync<SubscribeResult>(session, IpcMethods.Subscribe, null, stop).ConfigureAwait(false);
                    _role = sub.Role;
                    _lastStatus = sub.Status;
                }

                SetConnected(true);
                if (_lastStatus is { } status && _options.Subscribe) Raise(StatusChanged, status);
                await reader.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (IpcException ex)
            {
                Raise(ConnectionError, ex.Code);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // service not running / pipe busy: retry
            }
            finally
            {
                if (session is not null)
                {
                    if (ReferenceEquals(_session, session)) _session = null;
                    session.Close();
                }

                SetConnected(false);
            }

            try
            {
                await Task.Delay(_options.ReconnectDelay, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReadLoopAsync(Session session)
    {
        var reader = new PipeLineReader(session.Pipe, PipeProtocol.MaxResponseBytes);
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(session.Closed).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;
                Dispatch(session, line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidDataException)
        {
        }
        finally
        {
            session.Close();
        }
    }

    private void Dispatch(Session session, string line)
    {
        System.Text.Json.Nodes.JsonObject? obj;
        try
        {
            obj = System.Text.Json.Nodes.JsonNode.Parse(line) as System.Text.Json.Nodes.JsonObject;
        }
        catch (JsonException)
        {
            return;
        }

        if (obj is null) return;
        try
        {
            if (obj.ContainsKey("ev"))
            {
                var ev = obj.Deserialize<EventEnvelope>(PipeProtocol.Wire);
                if (ev is not null) DispatchEvent(ev);
                return;
            }

            var response = obj.Deserialize<ResponseEnvelope>(PipeProtocol.Wire);
            if (response is null) return;
            if (session.Pending.TryGetValue(response.Id, out var tcs))
            {
                tcs.TrySetResult(response);
            }
            else if (!response.Ok && response.Id == 0 && response.Error is IpcErrors.Busy or IpcErrors.TooLarge)
            {
                // connection-level refusal (server full / line too long): the server closes the pipe; we reconnect later
            }
        }
        catch (JsonException)
        {
            // malformed line from the service: ignore
        }
    }

    private void DispatchEvent(EventEnvelope ev)
    {
        switch (ev.Event)
        {
            case IpcEvents.Status:
                if (PipeProtocol.FromNode<ServiceStatus>(ev.Data) is { } status)
                {
                    _lastStatus = status;
                    Raise(StatusChanged, status);
                }

                break;
            case IpcEvents.TestProgress:
                RaiseIf(TestProgress, PipeProtocol.FromNode<TestProgressEvent>(ev.Data));
                break;
            case IpcEvents.ListsApplied:
                RaiseIf(ListsApplied, PipeProtocol.FromNode<ListsAppliedEvent>(ev.Data));
                break;
            case IpcEvents.AutoAdded:
                RaiseIf(AutoAdded, PipeProtocol.FromNode<AutoAddedEvent>(ev.Data));
                break;
            case IpcEvents.OtherToolsFound:
                RaiseIf(OtherToolsFound, PipeProtocol.FromNode<OtherToolsFoundEvent>(ev.Data));
                break;
            default:
                break; // newer service, unknown event: ignore
        }
    }

    private void SetConnected(bool connected)
    {
        if (_connected == connected) return;
        _connected = connected;
        Raise(ConnectionChanged, connected);
    }

    private void RaiseIf<T>(EventHandler<T>? handler, T? value)
        where T : class
    {
        if (value is not null) Raise(handler, value);
    }

    private void Raise<T>(EventHandler<T>? handler, T value)
    {
        if (handler is null) return;
        try
        {
            handler(this, value);
        }
        catch (Exception)
        {
            // a subscriber's failure must not kill the connection loop
        }
    }

    /// <summary>The pipe object must be owned by SYSTEM or Administrators: only the service (or an admin) can create it.</summary>
    private static bool IsTrustedServer(NamedPipeClientStream pipe)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return owner is not null &&
               (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
    }

    private sealed class Session(NamedPipeClientStream pipe)
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly CancellationTokenSource _closed = new();

        public NamedPipeClientStream Pipe { get; } = pipe;

        public ConcurrentDictionary<long, TaskCompletionSource<ResponseEnvelope>> Pending { get; } = new();

        public CancellationToken Closed => _closed.Token;

        public async Task WriteAsync(string line, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await PipeProtocol.WriteLineAsync(Pipe, line, PipeProtocol.MaxLineBytes, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Close()
        {
            lock (_closed)
            {
                if (_closed.IsCancellationRequested) return;
                _closed.Cancel();
            }

            try
            {
                Pipe.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }

            foreach (var tcs in Pending.Values)
            {
                tcs.TrySetException(new IpcException(IpcErrors.Disconnected));
            }
        }
    }
}
