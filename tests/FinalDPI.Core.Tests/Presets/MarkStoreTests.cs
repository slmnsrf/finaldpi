using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;

namespace FinalDPI.Core.Tests.Presets;

public class MarkStoreTests
{
    [Fact]
    public void Marks_PerIsp_Persist()
    {
        using var dir = new PresetTempDir();
        var store = new MarkStore(dir.Path);
        store.Mark(IspId.TurkTelekom, "gd-standard");
        store.Mark(IspId.TurkTelekom, "gd-01");
        store.Mark(IspId.Superonline, "z2-multidisorder");

        var reloaded = new MarkStore(dir.Path);

        Assert.Equal(new HashSet<string> { "gd-standard", "gd-01" }, reloaded.Get(IspId.TurkTelekom));
        Assert.Equal(new HashSet<string> { "z2-multidisorder" }, reloaded.Get(IspId.Superonline));
        Assert.Empty(reloaded.Get(IspId.Vodafone));
    }

    [Fact]
    public void Get_ReturnsCopy()
    {
        using var dir = new PresetTempDir();
        var store = new MarkStore(dir.Path);
        store.Mark(IspId.Unknown, "gd-01");

        store.Get(IspId.Unknown).Add("gd-02");

        Assert.Equal(new HashSet<string> { "gd-01" }, store.Get(IspId.Unknown));
    }

    [Fact]
    public void Reset_Isp_ClearsOnlyThatNetwork()
    {
        using var dir = new PresetTempDir();
        var store = new MarkStore(dir.Path);
        store.Mark(IspId.TurkTelekom, "gd-01");
        store.Mark(IspId.Superonline, "gd-02");

        store.Reset(IspId.TurkTelekom);

        var reloaded = new MarkStore(dir.Path);
        Assert.Empty(reloaded.Get(IspId.TurkTelekom));
        Assert.Equal(new HashSet<string> { "gd-02" }, reloaded.Get(IspId.Superonline));
    }

    [Fact]
    public void Reset_All_ClearsEverything()
    {
        using var dir = new PresetTempDir();
        var store = new MarkStore(dir.Path);
        store.Mark(IspId.TurkTelekom, "gd-01");
        store.Mark(IspId.Superonline, "gd-02");

        store.Reset();

        var reloaded = new MarkStore(dir.Path);
        Assert.Empty(reloaded.Get(IspId.TurkTelekom));
        Assert.Empty(reloaded.Get(IspId.Superonline));
    }

    [Fact]
    public void CorruptFile_StartsEmpty()
    {
        using var dir = new PresetTempDir();
        dir.Write(MarkStore.FileName, "{ not json");

        var store = new MarkStore(dir.Path);

        Assert.Empty(store.Get(IspId.TurkTelekom));
        store.Mark(IspId.TurkTelekom, "gd-01");
        Assert.Equal(new HashSet<string> { "gd-01" }, new MarkStore(dir.Path).Get(IspId.TurkTelekom));
    }
}
