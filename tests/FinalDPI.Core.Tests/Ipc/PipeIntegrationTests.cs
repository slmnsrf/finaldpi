using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using FinalDPI.App.Services;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Lists;
using FinalDPI.Core.State;
using FinalDPI.Service;
using FinalDPI.Service.Ipc;

namespace FinalDPI.Core.Tests.Ipc;

/// <summary>
/// PipeServer + PipeClient in-process over a uniquely named local pipe, with a fake handler (nothing privileged runs).
/// </summary>
public sealed class PipeIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _pipeName = $"FinalDPI.test.{Guid.NewGuid():N}";
    private readonly FakePipeHandler _handler = new();
    private readonly List<IAsyncDisposable> _disposables = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        for (var i = _disposables.Count - 1; i >= 0; i--) await _disposables[i].DisposeAsync();
    }

    /// <summary>Hands out identities in connection order (each connection resolves once, on its first line).</summary>
    private sealed class QueueResolver(params PipeCaller[] callers) : IPipeCallerResolver
    {
        private readonly ConcurrentQueue<PipeCaller> _callers = new(callers);

        public PipeCaller Resolve(NamedPipeServerStream pipe) => _callers.TryDequeue(out var c) ? c : PipeCaller.Unknown;
    }

    private sealed class FixedResolver(PipeCaller caller) : IPipeCallerResolver
    {
        public PipeCaller Resolve(NamedPipeServerStream pipe) => caller;
    }

    private async Task<PipeServer> StartServer(IPipeCallerResolver? resolver = null, PipeServerOptions? options = null)
    {
        var server = new PipeServer(
            _handler,
            (options ?? new PipeServerOptions()) with { PipeName = _pipeName },
            resolver ?? new FixedResolver(new PipeCaller(FakePipeHandler.Owner, false)));
        await server.StartAsync(default);
        _disposables.Add(server);
        return server;
    }

    private PipeClient NewClient(bool subscribe = true, bool verifyOwner = false)
    {
        var client = new PipeClient(new PipeClientOptions
        {
            PipeName = _pipeName,
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            RequestTimeout = TimeSpan.FromSeconds(10),
            Subscribe = subscribe,
            VerifyServerOwner = verifyOwner,
        });
        _disposables.Add(client);
        return client;
    }

    private async Task<PipeClient> ConnectedClient(bool subscribe = true)
    {
        var client = NewClient(subscribe);
        client.Start();
        Assert.True(await client.WaitForConnectionAsync(Wait), "client did not connect");
        return client;
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    private async Task<NamedPipeClientStream> RawConnect()
    {
        var raw = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await raw.ConnectAsync(5000);
        _disposables.Add(raw);
        return raw;
    }

    [Fact]
    public async Task RequestResponse_TypedResultsAndErrors()
    {
        await StartServer();
        var client = await ConnectedClient();

        Assert.Equal(CallerRole.Owner, client.Role);
        Assert.NotNull(client.LastStatus);
        Assert.Equal(PipeProtocol.Serialize(_handler.Status), PipeProtocol.Serialize(await client.GetStatusAsync()));
        Assert.Equal(4, (await client.SetGroupAsync(GroupId.Adult, true)).Revision);

        var added = await client.AddEntriesAsync(GroupId.Mine, "discord.com\n0.0.0.0/0");
        Assert.Equal(["discord.com"], added.Added);
        Assert.Equal(ParseError.TooBroad, Assert.Single(added.Rejected).Error);

        Assert.Equal("example.com", (await client.GetListsAsync()).Groups[0].Entries[0].Value);
        await client.PauseAsync(15);

        _handler.Throw = new IpcException(IpcErrors.InvalidState);
        var ex = await Assert.ThrowsAsync<IpcException>(() => client.CancelTestAsync());
        Assert.Equal(IpcErrors.InvalidState, ex.Code);

        var forbidden = await Assert.ThrowsAsync<IpcException>(() => client.RemoveOtherToolsAsync(["GoodbyeDPI"]));
        Assert.Equal(IpcErrors.Forbidden, forbidden.Code);

        var bad = await Assert.ThrowsAsync<IpcException>(() => client.PauseAsync(0));
        Assert.Equal(IpcErrors.BadRequest, bad.Code);
    }

    [Fact]
    public async Task ConcurrentRequests_AllAnswered()
    {
        await StartServer();
        var client = await ConnectedClient();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.GetStatusAsync()));
        Assert.Equal(20, results.Length);
    }

    [Fact]
    public async Task NotConnected_ThrowsDisconnected()
    {
        var client = NewClient();
        var ex = await Assert.ThrowsAsync<IpcException>(() => client.GetStatusAsync());
        Assert.Equal(IpcErrors.Disconnected, ex.Code);
    }

    [Fact]
    public async Task EventDelivery()
    {
        var server = await StartServer();
        var client = await ConnectedClient();
        var statuses = new ConcurrentQueue<ServiceStatus>();
        var progress = new ConcurrentQueue<TestProgressEvent>();
        var applied = new ConcurrentQueue<ListsAppliedEvent>();
        var tools = new ConcurrentQueue<OtherToolsFoundEvent>();
        client.StatusChanged += (_, s) => statuses.Enqueue(s);
        client.TestProgress += (_, e) => progress.Enqueue(e);
        client.ListsApplied += (_, e) => applied.Enqueue(e);
        client.OtherToolsFound += (_, e) => tools.Enqueue(e);

        server.PublishTestProgress(new TestProgressEvent(TestStep.CheckingRoblox, new TestChecklist(true, null, null), 2, 9));
        server.PublishListsApplied(new ListsAppliedEvent(11, ListsApplyState.Applied));
        server.PublishOtherToolsFound(new OtherToolsFoundEvent(["GoodbyeDPI"]));
        server.PublishStatus(_handler.Status with { State = MainState.Working });

        await WaitUntil(() => !statuses.IsEmpty && !progress.IsEmpty && !applied.IsEmpty && !tools.IsEmpty, "all events");
        Assert.Equal(MainState.Working, statuses.Last().State);
        Assert.Equal(MainState.Working, client.LastStatus!.State);
        Assert.Equal(TestStep.CheckingRoblox, progress.Single().Step);
        Assert.Equal(11, applied.Single().Revision);
        Assert.Equal(["GoodbyeDPI"], tools.Single().Names);
    }

    [Fact]
    public async Task DomainEvents_OnlyToOwner()
    {
        var server = await StartServer(new QueueResolver(
            new PipeCaller(FakePipeHandler.Other, false),
            new PipeCaller(FakePipeHandler.Owner, false),
            new PipeCaller(FakePipeHandler.Other, true)));

        var viewer = await ConnectedClient();
        var owner = await ConnectedClient();
        var admin = await ConnectedClient();
        Assert.Equal(CallerRole.Viewer, viewer.Role);
        Assert.Equal(CallerRole.Owner, owner.Role);
        Assert.Equal(CallerRole.Admin, admin.Role);

        var got = new ConcurrentDictionary<string, ConcurrentQueue<string>>();
        foreach (var (name, c) in new[] { ("viewer", viewer), ("owner", owner), ("admin", admin) })
        {
            var q = got.GetOrAdd(name, _ => new ConcurrentQueue<string>());
            c.AutoAdded += (_, e) => q.Enqueue("AutoAdded:" + string.Join(',', e.Hosts));
            c.ListsApplied += (_, e) => q.Enqueue("ListsApplied");
            c.StatusChanged += (_, s) => q.Enqueue("Status");
        }

        server.PublishAutoAdded(new AutoAddedEvent(["secret.example"], 1));
        server.PublishListsApplied(new ListsAppliedEvent(2, ListsApplyState.Applied));
        server.PublishStatus(_handler.Status);

        // Per-connection order is FIFO: once Status arrived, anything published before it has arrived too.
        await WaitUntil(() => got.Values.All(q => q.Contains("Status")), "status on every connection");
        Assert.Equal(["Status"], got["viewer"]);
        Assert.Equal(["AutoAdded:secret.example", "ListsApplied", "Status"], got["owner"]);
        Assert.Equal(["AutoAdded:secret.example", "ListsApplied", "Status"], got["admin"]);
    }

    [Fact]
    public async Task Reconnect_AfterServerRestart()
    {
        var server = await StartServer();
        var client = await ConnectedClient();
        var changes = new ConcurrentQueue<bool>();
        client.ConnectionChanged += (_, up) => changes.Enqueue(up);

        await server.DisposeAsync();
        await WaitUntil(() => !client.IsConnected, "client notices the server is gone");
        var down = await Assert.ThrowsAsync<IpcException>(() => client.GetStatusAsync());
        Assert.Equal(IpcErrors.Disconnected, down.Code);

        await Task.Delay(300); // a few failed reconnect attempts
        await StartServer();
        Assert.True(await client.WaitForConnectionAsync(Wait), "client reconnected");
        Assert.NotNull(await client.GetStatusAsync());
        Assert.Equal([false, true], changes);
    }

    [Fact]
    public async Task IdleConnection_Closed_SubscribedStaysOpen()
    {
        await StartServer(options: new PipeServerOptions { IdleTimeout = TimeSpan.FromMilliseconds(300) });
        var subscribed = await ConnectedClient();

        var raw = await RawConnect();
        await PipeProtocol.WriteLineAsync(raw, PipeProtocol.Serialize(new RequestEnvelope(1, IpcMethods.GetStatus, null)), default);
        var reader = new PipeLineReader(raw, PipeProtocol.MaxResponseBytes);
        Assert.True(PipeProtocol.Deserialize<ResponseEnvelope>((await reader.ReadLineAsync(default))!)!.Ok);

        using var cts = new CancellationTokenSource(Wait);
        Assert.Null(await reader.ReadLineAsync(cts.Token)); // server closed the idle, unsubscribed connection

        Assert.True(subscribed.IsConnected);
        Assert.NotNull(await subscribed.GetStatusAsync());
    }

    [Fact]
    public async Task FifthClient_GetsBusy()
    {
        await StartServer(options: new PipeServerOptions { MaxClients = 1 });
        var first = await ConnectedClient();

        var raw = await RawConnect();
        var reader = new PipeLineReader(raw, PipeProtocol.MaxResponseBytes);
        using var cts = new CancellationTokenSource(Wait);
        var busy = PipeProtocol.Deserialize<ResponseEnvelope>((await reader.ReadLineAsync(cts.Token))!)!;
        Assert.Equal(IpcErrors.Busy, busy.Error);
        Assert.Null(await reader.ReadLineAsync(cts.Token));
        Assert.NotNull(await first.GetStatusAsync());
    }

    [Fact]
    public async Task OversizeRequest_TooLargeThenClosed()
    {
        await StartServer();
        var raw = await RawConnect();
        var huge = Encoding.UTF8.GetBytes(new string('a', PipeProtocol.MaxLineBytes + 100) + "\n");
        var write = raw.WriteAsync(huge).AsTask();
        var reader = new PipeLineReader(raw, PipeProtocol.MaxResponseBytes);
        using var cts = new CancellationTokenSource(Wait);
        var r = PipeProtocol.Deserialize<ResponseEnvelope>((await reader.ReadLineAsync(cts.Token))!)!;
        Assert.Equal(IpcErrors.TooLarge, r.Error);
        Assert.Null(await reader.ReadLineAsync(cts.Token));
        try
        {
            await write;
        }
        catch (IOException)
        {
            // pipe closed under the writer: expected
        }
    }

    [Fact]
    public async Task RealIdentity_RunAsClient_OwnerBySid()
    {
        using var me = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
        _handler.OwnerSid = me.User!.Value;
        await StartServer(new WindowsPipeCallerResolver());
        var client = await ConnectedClient();

        Assert.Equal(elevated ? CallerRole.Admin : CallerRole.Owner, client.Role);
        await client.SetAutoAddAsync(false);
        Assert.Contains(IpcMethods.SetAutoAdd, _handler.Calls);

        _handler.OwnerSid = FakePipeHandler.Other;
        if (!elevated)
        {
            var ex = await Assert.ThrowsAsync<IpcException>(() => client.SetAutoAddAsync(true));
            Assert.Equal(IpcErrors.Forbidden, ex.Code);
        }
    }

    [Fact]
    public async Task UntrustedServer_Refused()
    {
        using var me = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator))
        {
            return; // elevated: the test server's pipe is owned by Administrators, which is trusted by design
        }

        await StartServer();
        var errors = new ConcurrentQueue<string>();
        var client = NewClient(verifyOwner: true);
        client.ConnectionError += (_, code) => errors.Enqueue(code);
        client.Start();

        await WaitUntil(() => !errors.IsEmpty, "connection error");
        Assert.Equal(IpcErrors.UntrustedServer, errors.First());
        Assert.False(client.IsConnected);
        Assert.Empty(_handler.Calls);
    }

    [Fact]
    public async Task Claim_OverPipe_RoleBecomesOwner()
    {
        _handler.OwnerSid = null;
        _handler.ClaimTokenHash = PipeAuthorization.HashToken("install-token");
        await StartServer(new FixedResolver(new PipeCaller(FakePipeHandler.Other, false)));
        var client = await ConnectedClient(subscribe: false);

        await client.ClaimOwnerAsync("install-token");
        Assert.Equal(CallerRole.Owner, client.Role);
        Assert.Equal(FakePipeHandler.Other, _handler.OwnerSid);
        Assert.Equal(3, (await client.GetListsAsync()).Revision);
    }
}
