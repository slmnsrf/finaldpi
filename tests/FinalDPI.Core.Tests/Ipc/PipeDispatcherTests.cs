using System.Text.Json.Nodes;
using FinalDPI.Core.Ipc;
using FinalDPI.Service.Ipc;

namespace FinalDPI.Core.Tests.Ipc;

public class PipeDispatcherTests
{
    private static readonly PipeCaller OwnerCaller = new(FakePipeHandler.Owner, false);
    private static readonly PipeCaller Viewer = new(FakePipeHandler.Other, false);
    private static readonly PipeCaller Admin = new(FakePipeHandler.Other, true);

    private static string Request(long id, string method, object? p = null, Type? type = null) =>
        PipeProtocol.Serialize(new RequestEnvelope(id, method, p is null ? null : PipeProtocol.ToNode(p, type ?? p.GetType())!.AsObject()));

    private static string RequestFor(long id, IpcMethod m) =>
        Request(id, m.Name, m.Params is null ? null : MessagesTests.Samples()[m.Params], m.Params);

    private static async Task<ResponseEnvelope> Call(FakePipeHandler h, PipeCaller caller, string line, Action? onSubscribe = null)
    {
        var json = await new PipeDispatcher(h).HandleAsync(line, caller, onSubscribe ?? (() => { }), default);
        return PipeProtocol.Deserialize<ResponseEnvelope>(json)!;
    }

    [Fact]
    public async Task UnknownMethod_ErrorCode()
    {
        var r = await Call(new FakePipeHandler(), OwnerCaller, Request(5, "FormatDisk"));
        Assert.Equal(5, r.Id);
        Assert.False(r.Ok);
        Assert.Equal(IpcErrors.UnknownMethod, r.Error);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"id":9}""")]
    [InlineData("""{"id":9,"m":"SetGroup","p":5}""")]
    public async Task Malformed_BadRequest(string line)
    {
        var r = await Call(new FakePipeHandler(), OwnerCaller, line);
        Assert.False(r.Ok);
        Assert.Equal(IpcErrors.BadRequest, r.Error);
        if (line.StartsWith('{')) Assert.Equal(9, r.Id);
    }

    [Fact]
    public async Task Authorization_NonOwnerMutating_Forbidden()
    {
        var h = new FakePipeHandler();
        foreach (var m in IpcMethods.All.Where(m => m.Access is MethodAccess.Owner or MethodAccess.Admin))
        {
            var r = await Call(h, Viewer, RequestFor(1, m));
            Assert.False(r.Ok, m.Name);
            Assert.Equal(IpcErrors.Forbidden, r.Error);
        }

        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Authorization_NoOwnerYet_EvenOwnerSidCallerForbidden()
    {
        var h = new FakePipeHandler { OwnerSid = null };
        var r = await Call(h, OwnerCaller, Request(1, IpcMethods.SetAutoAdd, new SetAutoAddParams(false)));
        Assert.Equal(IpcErrors.Forbidden, r.Error);
        Assert.Equal(IpcErrors.Forbidden, (await Call(h, PipeCaller.Unknown, Request(2, IpcMethods.Resume))).Error);
    }

    [Fact]
    public async Task Authorization_OwnerAllowed()
    {
        var h = new FakePipeHandler();
        foreach (var m in IpcMethods.All.Where(m => m.Access == MethodAccess.Owner))
        {
            var r = await Call(h, OwnerCaller, RequestFor(3, m));
            Assert.True(r.Ok, $"{m.Name}: {r.Error}");
            Assert.Equal(3, r.Id);
            Assert.IsType(m.Result, PipeProtocol.FromNode(r.Result, m.Result));
        }

        Assert.Equal(IpcMethods.All.Count(m => m.Access == MethodAccess.Owner), h.Calls.Count);
    }

    [Fact]
    public async Task Authorization_AdminOnly_RemoveOtherTools()
    {
        var h = new FakePipeHandler();
        var line = Request(1, IpcMethods.RemoveOtherTools, new OtherToolsParams(["GoodbyeDPI"]));
        Assert.Equal(IpcErrors.Forbidden, (await Call(h, OwnerCaller, line)).Error);
        var ok = await Call(h, Admin, line);
        Assert.True(ok.Ok);
        Assert.Equal(["GoodbyeDPI"], PipeProtocol.FromNode<OtherToolsResult>(ok.Result)!.Succeeded);
    }

    [Fact]
    public async Task Authorization_AdminMayMutateWithoutBeingOwner()
    {
        var r = await Call(new FakePipeHandler(), Admin, Request(1, IpcMethods.GetLists));
        Assert.True(r.Ok);
    }

    [Fact]
    public async Task OpenMethods_AllowedForViewer()
    {
        var h = new FakePipeHandler();
        var status = await Call(h, Viewer, Request(1, IpcMethods.GetStatus));
        Assert.True(status.Ok);

        var subscribed = false;
        var sub = await Call(h, Viewer, Request(2, IpcMethods.Subscribe), () => subscribed = true);
        Assert.True(sub.Ok);
        Assert.True(subscribed);
        Assert.Equal(CallerRole.Viewer, PipeProtocol.FromNode<SubscribeResult>(sub.Result)!.Role);

        Assert.Equal(CallerRole.Owner, PipeProtocol.FromNode<SubscribeResult>((await Call(h, OwnerCaller, Request(3, IpcMethods.Subscribe))).Result)!.Role);
        Assert.Equal(CallerRole.Admin, PipeProtocol.FromNode<SubscribeResult>((await Call(h, Admin, Request(4, IpcMethods.Subscribe))).Result)!.Role);
    }

    [Fact]
    public async Task Claim_OnceWithTokenOnly()
    {
        var h = new FakePipeHandler { OwnerSid = null, ClaimTokenHash = PipeAuthorization.HashToken("tok-123") };

        Assert.Equal(IpcErrors.Forbidden, (await Call(h, Viewer, Request(1, IpcMethods.ClaimOwner, new ClaimOwnerParams("wrong")))).Error);
        Assert.Equal(IpcErrors.Forbidden, (await Call(h, PipeCaller.Unknown, Request(2, IpcMethods.ClaimOwner, new ClaimOwnerParams("tok-123")))).Error);
        Assert.Null(h.OwnerSid);

        Assert.True((await Call(h, Viewer, Request(3, IpcMethods.ClaimOwner, new ClaimOwnerParams("tok-123")))).Ok);
        Assert.Equal(FakePipeHandler.Other, h.OwnerSid);

        // Second claim, even with the right token, is refused.
        h.ClaimTokenHash = PipeAuthorization.HashToken("tok-123");
        Assert.Equal(IpcErrors.Forbidden, (await Call(h, OwnerCaller, Request(4, IpcMethods.ClaimOwner, new ClaimOwnerParams("tok-123")))).Error);
        Assert.Equal(FakePipeHandler.Other, h.OwnerSid);
    }

    [Fact]
    public async Task Claim_MalformedStoredHash_Forbidden()
    {
        var h = new FakePipeHandler { OwnerSid = null, ClaimTokenHash = "zz-not-hex" };
        Assert.Equal(IpcErrors.Forbidden, (await Call(h, Viewer, Request(1, IpcMethods.ClaimOwner, new ClaimOwnerParams("x")))).Error);
    }

    [Fact]
    public async Task InvalidParams_BadRequest()
    {
        var h = new FakePipeHandler();
        Assert.Equal(IpcErrors.BadRequest, (await Call(h, OwnerCaller, Request(1, IpcMethods.Pause, new PauseParams(0)))).Error);
        Assert.Equal(IpcErrors.BadRequest, (await Call(h, OwnerCaller, Request(2, IpcMethods.Pause))).Error);
        var intEnum = PipeProtocol.Serialize(new RequestEnvelope(3, IpcMethods.SetGroup, new JsonObject { ["group"] = 2, ["enabled"] = true }));
        Assert.Equal(IpcErrors.BadRequest, (await Call(h, OwnerCaller, intEnum)).Error);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task HandlerErrors_MappedToCodes()
    {
        var h = new FakePipeHandler { Throw = new IpcException(IpcErrors.InvalidState) };
        Assert.Equal(IpcErrors.InvalidState, (await Call(h, OwnerCaller, Request(1, IpcMethods.CancelTest))).Error);

        h.Throw = new InvalidOperationException("secret detail");
        var r = await Call(h, OwnerCaller, Request(2, IpcMethods.Resume));
        Assert.Equal(IpcErrors.Internal, r.Error);
    }

    [Fact]
    public void EveryMethodRouted()
    {
        var routed = PipeDispatcher.Routed.Append(IpcMethods.Subscribe).OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(IpcMethods.All.Select(m => m.Name).OrderBy(x => x, StringComparer.Ordinal), routed);
    }
}
