using System.Text.Json;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;

namespace FinalDPI.Core.Tests.Ipc;

public class MessagesTests
{
    private static readonly DateTimeOffset When = new(2026, 12, 6, 14, 35, 0, TimeSpan.FromHours(3));

    internal static ServiceStatus SampleStatus() => new(
        MainState.Paused,
        When,
        VoiceState.NotWorking,
        IspId.TurkTelekom,
        IspId.Superonline,
        new ActiveMethod("gd-1", EngineKind.GoodbyeDpi, "GoodbyeDPI 1"),
        new DnsSummary(DnsChoice.Custom, DnsChoice.Custom, "https://dns.example/dns-query"),
        AttentionReason.ResolverFailed,
        [new GroupSummary(GroupId.Discord, true, 40), new GroupSummary(GroupId.Adult, false, 442_000)],
        AutoAddEnabled: false,
        OwnerClaimed: true,
        new LastTestSummary(When, LastTestOutcome.PartialOnly),
        HasMarkedMethods: true,
        RetryOnReconnect: true,
        Language: UiLanguage.En,
        TrayIconVisible: false,
        MethodManual: true);

    /// <summary>One non-default instance of every params, result and event type.</summary>
    internal static IReadOnlyDictionary<Type, object> Samples() => new Dictionary<Type, object>
    {
        [typeof(Ack)] = Ack.Instance,
        [typeof(RevisionResult)] = new RevisionResult(42),
        [typeof(ServiceStatus)] = SampleStatus(),
        [typeof(SubscribeResult)] = new SubscribeResult(CallerRole.Owner, SampleStatus()),
        [typeof(ListsSnapshot)] = new ListsSnapshot(
            [
                new ListGroupView(GroupId.Mine, true, 2,
                    [new ListEntryView("example.com", EntryKind.Domain, When), new ListEntryView("10.0.0.0/8", EntryKind.Cidr)]),
                new ListGroupView(GroupId.Adult, false, 442_000, []),
            ],
            [new ListEntryView("^bank.com.tr", EntryKind.ExactDomain, When)],
            7),
        [typeof(SetGroupParams)] = new SetGroupParams(GroupId.AutoAdded, true),
        [typeof(AddEntriesParams)] = new AddEntriesParams(GroupId.Mine, "https://Discord.com/app\n*.foo.com\n0.0.0.0/0"),
        [typeof(AddEntriesResult)] = new AddEntriesResult(
            ["discord.com", "foo.com"],
            ["example.com"],
            [new RejectedLine("0.0.0.0/0", ParseError.TooBroad)],
            [new WhitelistedLine("www.bank.com.tr", "bank.com.tr")],
            8),
        [typeof(RemoveEntryParams)] = new RemoveEntryParams(GroupId.Mine, "example.com"),
        [typeof(AddWhitelistParams)] = new AddWhitelistParams("bank.com.tr"),
        [typeof(RemoveWhitelistParams)] = new RemoveWhitelistParams("bank.com.tr"),
        [typeof(MoveToWhitelistParams)] = new MoveToWhitelistParams(GroupId.AutoAdded, "cdn.example.net"),
        [typeof(SetAutoAddParams)] = new SetAutoAddParams(false),
        [typeof(SetDnsParams)] = new SetDnsParams(DnsChoice.Custom, "1.1.1.1"),
        [typeof(StartTestParams)] = new StartTestParams(TestMode.Full),
        [typeof(VoiceAnswerParams)] = new VoiceAnswerParams(VoiceAnswerKind.Later),
        [typeof(PauseParams)] = new PauseParams(15),
        [typeof(ResetMarksParams)] = new ResetMarksParams(MarkScope.All),
        [typeof(SetIspParams)] = new SetIspParams(IspId.Vodafone),
        [typeof(OtherToolsParams)] = new OtherToolsParams(["GoodbyeDPI", "dnscrypt-proxy"]),
        [typeof(OtherToolsResult)] = new OtherToolsResult(["GoodbyeDPI"], [new OtherToolFailure("dnscrypt-proxy", OtherToolFailureKind.StopTimedOut)]),
        [typeof(DiagnosticsResult)] = new DiagnosticsResult(@"C:\ProgramData\FinalDPI\diagnostics\diag-20261206.zip"),
        [typeof(ClaimOwnerParams)] = new ClaimOwnerParams("0123456789abcdef"),
        [typeof(SetLanguageParams)] = new SetLanguageParams(UiLanguage.En),
        [typeof(SetTrayIconParams)] = new SetTrayIconParams(false),
        [typeof(SetMethodParams)] = new SetMethodParams("gd-standard"),
        [typeof(SetEnabledParams)] = new SetEnabledParams(false),
        [typeof(TestProgressEvent)] = new TestProgressEvent(TestStep.CheckingDiscord, new TestChecklist(true, null, false), 3, 12),
        [typeof(ListsAppliedEvent)] = new ListsAppliedEvent(9, ListsApplyState.Failed),
        [typeof(AutoAddedEvent)] = new AutoAddedEvent(["a.example", "b.example", "c.example"], 3),
        [typeof(OtherToolsFoundEvent)] = new OtherToolsFoundEvent(["GoodbyeDPI", "WinDivert"]),
    };

    [Fact]
    public void RoundTrip_AllMessages()
    {
        foreach (var (type, sample) in Samples())
        {
            var json = JsonSerializer.Serialize(sample, type, PipeProtocol.Wire);
            var back = JsonSerializer.Deserialize(json, type, PipeProtocol.Wire);
            Assert.NotNull(back);
            Assert.IsType(type, back);
            Assert.Equal(json, JsonSerializer.Serialize(back, type, PipeProtocol.Wire));

            // Also through the envelope node path the server and client use.
            var viaNode = PipeProtocol.FromNode(PipeProtocol.ToNode(sample, type), type);
            Assert.Equal(json, JsonSerializer.Serialize(viaNode, type, PipeProtocol.Wire));
        }
    }

    [Fact]
    public void Samples_CoverEveryContractType()
    {
        var samples = Samples();
        var contractTypes = typeof(IIpcParams).Assembly.GetTypes()
            .Where(t => !t.IsInterface && !t.IsAbstract &&
                        (typeof(IIpcParams).IsAssignableFrom(t) || typeof(IIpcResult).IsAssignableFrom(t) || typeof(IIpcEvent).IsAssignableFrom(t)));
        foreach (var t in contractTypes)
        {
            Assert.True(samples.ContainsKey(t), $"No round-trip sample for {t.Name}");
        }

        foreach (var m in IpcMethods.All)
        {
            Assert.True(samples.ContainsKey(m.Result), $"{m.Name}: no sample for result {m.Result.Name}");
            if (m.Params is not null) Assert.True(samples.ContainsKey(m.Params), $"{m.Name}: no sample for params {m.Params.Name}");
        }

        foreach (var (_, payload) in IpcEvents.All)
        {
            Assert.True(samples.ContainsKey(payload));
        }
    }

    [Fact]
    public void Enums_AreCamelCaseStrings()
    {
        Assert.Equal("""{"group":"autoAdded","enabled":true}""", PipeProtocol.Serialize(new SetGroupParams(GroupId.AutoAdded, true)));
        Assert.Equal("""{"answer":"no"}""", PipeProtocol.Serialize(new VoiceAnswerParams(VoiceAnswerKind.No)));
        Assert.Equal("""{"discord":true,"roblox":null,"others_fast":false}""", PipeProtocol.Serialize(new TestChecklist(true, null, false)));
        Assert.Equal("{}", PipeProtocol.Serialize(Ack.Instance));
    }

    [Fact]
    public void IntegerEnum_Rejected() =>
        Assert.Throws<JsonException>(() => PipeProtocol.Deserialize<SetGroupParams>("""{"group":1,"enabled":true}"""));

    [Fact]
    public void MissingRequiredParameter_Rejected()
    {
        Assert.Throws<JsonException>(() => PipeProtocol.Deserialize<AddEntriesParams>("""{"group":"mine"}"""));
        Assert.Throws<JsonException>(() => PipeProtocol.Deserialize<AddEntriesParams>("""{"group":"mine","text":null}"""));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1440, true)]
    [InlineData(1441, false)]
    public void Pause_Validated(int minutes, bool ok) => Assert.Equal(ok, ((IIpcParams)new PauseParams(minutes)).IsValid());

    [Fact]
    public void Params_Validated()
    {
        Assert.False(((IIpcParams)new SetDnsParams(DnsChoice.Custom)).IsValid());
        Assert.True(((IIpcParams)new SetDnsParams(DnsChoice.Cloudflare)).IsValid());
        Assert.False(((IIpcParams)new OtherToolsParams([])).IsValid());
        Assert.False(((IIpcParams)new OtherToolsParams(Enumerable.Repeat("x", 17).ToList())).IsValid());
        Assert.False(((IIpcParams)new ClaimOwnerParams("")).IsValid());
        Assert.False(((IIpcParams)new RemoveEntryParams(GroupId.Mine, " ")).IsValid());
        Assert.True(((IIpcParams)new SetMethodParams(null)).IsValid());
        Assert.True(((IIpcParams)new SetMethodParams("z2-multidisorder")).IsValid());
        Assert.False(((IIpcParams)new SetMethodParams("")).IsValid());
        Assert.False(((IIpcParams)new SetMethodParams(new string('x', 65))).IsValid());
    }

    [Fact]
    public void AccessTable()
    {
        Assert.Equal(MethodAccess.Open, IpcMethods.Find(IpcMethods.GetStatus)!.Access);
        Assert.Equal(MethodAccess.Open, IpcMethods.Find(IpcMethods.Subscribe)!.Access);
        Assert.Equal(MethodAccess.Claim, IpcMethods.Find(IpcMethods.ClaimOwner)!.Access);
        Assert.Equal(MethodAccess.Owner, IpcMethods.Find(IpcMethods.GetLists)!.Access);
        Assert.Equal(MethodAccess.Admin, IpcMethods.Find(IpcMethods.RemoveOtherTools)!.Access);
        Assert.All(IpcMethods.All.Where(m => m.Access == MethodAccess.Open), m => Assert.Null(m.Params));
        Assert.Null(IpcMethods.Find("getStatus"));
        Assert.Null(IpcMethods.Find(null));
    }

    [Theory]
    [InlineData(MethodAccess.Owner, "S-1-5-21-2", false, "S-1-5-21-1", false)]
    [InlineData(MethodAccess.Owner, "S-1-5-21-1", false, "S-1-5-21-1", true)]
    [InlineData(MethodAccess.Owner, "S-1-5-21-2", true, "S-1-5-21-1", true)]
    [InlineData(MethodAccess.Admin, "S-1-5-21-1", false, "S-1-5-21-1", false)]
    [InlineData(MethodAccess.Admin, "S-1-5-21-2", true, "S-1-5-21-1", true)]
    [InlineData(MethodAccess.Open, "S-1-5-21-2", false, null, true)]
    public void IsAllowed(MethodAccess access, string sid, bool admin, string? owner, bool expected) =>
        Assert.Equal(expected, IpcMethods.IsAllowed(access, sid, admin, owner));

    [Fact]
    public void DomainEvents_Restricted()
    {
        Assert.True(IpcEvents.IsRestricted(IpcEvents.AutoAdded));
        Assert.True(IpcEvents.IsRestricted(IpcEvents.ListsApplied));
        Assert.True(IpcEvents.IsRestricted("SomethingNew"));
        Assert.False(IpcEvents.IsRestricted(IpcEvents.Status));
        Assert.False(IpcEvents.MayReceive(IpcEvents.AutoAdded, "S-1-5-21-2", false, "S-1-5-21-1"));
        Assert.True(IpcEvents.MayReceive(IpcEvents.AutoAdded, "S-1-5-21-1", false, "S-1-5-21-1"));
        Assert.True(IpcEvents.MayReceive(IpcEvents.AutoAdded, "S-1-5-21-2", true, "S-1-5-21-1"));
        Assert.True(IpcEvents.MayReceive(IpcEvents.Status, "S-1-5-21-2", false, null));
    }

    [Fact]
    public async Task LineReader_SplitsAndCaps()
    {
        var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("a\r\nbb\n" + new string('x', 20_000) + "\nlast"));
        var reader = new PipeLineReader(ms, 30_000);
        Assert.Equal("a", await reader.ReadLineAsync(default));
        Assert.Equal("bb", await reader.ReadLineAsync(default));
        Assert.Equal(20_000, (await reader.ReadLineAsync(default))!.Length);
        Assert.Equal("last", await reader.ReadLineAsync(default));
        Assert.Null(await reader.ReadLineAsync(default));

        var big = new PipeLineReader(new MemoryStream(new byte[100_000]), 64 * 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => big.ReadLineAsync(default));
    }
}
