using System.Text;
using System.Text.Json.Nodes;
using FinalDPI.Core.Ipc;

namespace FinalDPI.Core.Tests.Ipc;

public class PipeProtocolTests
{
    [Fact]
    public async Task RoundTrip_RequestOverStream()
    {
        var ms = new MemoryStream();
        var req = new RequestEnvelope(7, "SetGroup", new JsonObject { ["group"] = "adult", ["enabled"] = true });
        await PipeProtocol.WriteLineAsync(ms, PipeProtocol.Serialize(req), default);
        ms.Position = 0;

        var line = await PipeProtocol.ReadLineAsync(ms, default);
        var back = PipeProtocol.Deserialize<RequestEnvelope>(line!)!;

        Assert.Equal(7, back.Id);
        Assert.Equal("SetGroup", back.Method);
        Assert.Equal("adult", (string?)back.Params!["group"]);
        Assert.Null(await PipeProtocol.ReadLineAsync(ms, default));
    }

    [Fact]
    public void Response_ErrorShape()
    {
        var json = PipeProtocol.Serialize(new ResponseEnvelope(3, false, Error: IpcErrors.Forbidden));
        Assert.Equal("""{"id":3,"ok":false,"r":null,"e":"forbidden"}""", json);
    }

    [Fact]
    public async Task Oversize_Rejected()
    {
        var ms = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', PipeProtocol.MaxLineBytes + 10) + "\n"));
        await Assert.ThrowsAsync<InvalidDataException>(() => PipeProtocol.ReadLineAsync(ms, default));
    }

    [Fact]
    public async Task OversizeWrite_Rejected() =>
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PipeProtocol.WriteLineAsync(new MemoryStream(), new string('a', PipeProtocol.MaxLineBytes), default));

    [Theory]
    [InlineData("S-1-5-21-1", false, "S-1-5-21-1", true)]
    [InlineData("S-1-5-21-2", false, "S-1-5-21-1", false)]
    [InlineData("S-1-5-21-2", true, "S-1-5-21-1", true)]
    [InlineData("S-1-5-21-2", false, null, false)]
    public void Authorization_CanMutate(string caller, bool admin, string? owner, bool expected) =>
        Assert.Equal(expected, PipeAuthorization.CanMutate(caller, admin, owner));

    [Fact]
    public void Claim_OnlyOnceAndWithToken()
    {
        var hash = PipeAuthorization.HashToken("secret-token");
        Assert.True(PipeAuthorization.CanClaim(null, hash, "secret-token"));
        Assert.False(PipeAuthorization.CanClaim("S-1-5-21-1", hash, "secret-token"));
        Assert.False(PipeAuthorization.CanClaim(null, hash, "guess"));
        Assert.False(PipeAuthorization.CanClaim(null, null, "secret-token"));
    }
}
