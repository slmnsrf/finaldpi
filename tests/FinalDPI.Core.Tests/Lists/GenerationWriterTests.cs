using System.Diagnostics;
using FinalDPI.Core.Lists;
using static FinalDPI.Core.Tests.Lists.ListCompilerTests;

namespace FinalDPI.Core.Tests.Lists;

public sealed class GenerationWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fdpi-gen-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static CompiledLists Lists(
        string[]? hosts = null,
        string[]? hostsExclude = null,
        string[]? ips = null,
        string[]? ipsExclude = null,
        string[]? soft = null) =>
        new CompiledLists(hosts ?? [], hostsExclude ?? [], ips ?? [], ipsExclude ?? []) { IpsSoftExclude = soft ?? [] };

    private string[] Lines(string relative) => File.ReadAllText(Path.Combine(_dir, relative)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void Write_CreatesGenerationAndManifest()
    {
        var w = new GenerationWriter(_dir);

        var n = w.Write(Lists(["discord.com", "^exact.example"], ["status.discord.com"], ["162.159.128.0/19"], ["1.2.3.4"], ["104.16.0.1"]));

        Assert.Equal(1, n);
        Assert.Equal("gen-1", File.ReadAllText(Path.Combine(_dir, "current")));
        Assert.Equal(["discord.com", "^exact.example"], Lines("gen-1/hosts.txt"));
        Assert.Equal(["status.discord.com"], Lines("gen-1/hosts-exclude.txt"));
        Assert.Equal(["162.159.128.0/19"], Lines("gen-1/ips.txt"));
        Assert.Equal(["1.2.3.4"], Lines("gen-1/ips-exclude.txt"));
        Assert.Equal(["104.16.0.1"], Lines("gen-1/ips-soft-exclude.txt"));
        Assert.DoesNotContain('\r', File.ReadAllText(Path.Combine(_dir, "gen-1", "hosts.txt")));
        Assert.Empty(Directory.GetFileSystemEntries(_dir, "*.tmp"));

        Assert.Equal(2, w.Write(Lists(["b.example"])));
        Assert.Equal("gen-2", File.ReadAllText(Path.Combine(_dir, "current")));
    }

    [Fact]
    public void Write_EmptyListsProduceEmptyFiles()
    {
        new GenerationWriter(_dir).Write(CompiledLists.Empty);

        foreach (var f in GenerationWriter.FileNames)
        {
            Assert.Equal(0, new FileInfo(Path.Combine(_dir, "gen-1", f)).Length);
        }

        Assert.Equal(5, GenerationWriter.FileNames.Count);
    }

    [Fact]
    public void Write_KeepsLastThreeGenerations()
    {
        var w = new GenerationWriter(_dir);
        for (var i = 0; i < 5; i++)
        {
            w.Write(Lists([$"site{i}.example"]));
        }

        var gens = Directory.GetDirectories(_dir, "gen-*").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(["gen-3", "gen-4", "gen-5"], gens);
    }

    [Fact]
    public void Write_ContinuesNumberingAfterRestart()
    {
        new GenerationWriter(_dir).Write(CompiledLists.Empty);
        new GenerationWriter(_dir).Write(CompiledLists.Empty);

        Assert.Equal(3, new GenerationWriter(_dir).Write(CompiledLists.Empty));
    }

    [Fact]
    public void Write_RejectsLineBreakInEntry()
    {
        Assert.Throws<ArgumentException>(() => new GenerationWriter(_dir).Write(Lists(["a.example\nb.example"])));
        Assert.Throws<ArgumentException>(() => new GenerationWriter(_dir).Write(Lists(ips: [""])));
    }

    [Fact]
    public void EditCompileWrite_LargeAdultGroup_Under2s()
    {
        var adult = Enumerable.Range(0, 450_000).Select(i => new Entry(EntryKind.Domain, $"site{i}.example")).ToList();
        var store = new ListStore(_dir);
        var state = store.SetEnabled(ListState.Default, GroupId.Adult, true);
        IEnumerable<Entry> BuiltIn(GroupId id) => id == GroupId.Adult ? adult : [E($"{id}.example".ToLowerInvariant())];
        var w = new GenerationWriter(Path.Combine(_dir, "lists"));
        w.Write(ListCompiler.Compile(state, BuiltIn)); // warm-up: the service has written before

        var sw = Stopwatch.StartNew();
        state = store.AddEntry(state, GroupId.Mine, E("edit.example"));
        var n = w.Write(ListCompiler.Compile(state, BuiltIn).WithSoftExcludes(["104.16.0.1"]));
        sw.Stop();

        Assert.Equal(2, n);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"edit+compile+write took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void SyncZapret_NarrowingBeforeWidening()
    {
        var w = new GenerationWriter(_dir);
        var order = new List<string>();
        var a = Lists(["keep.example"], ["old-x.example"]);
        w.SyncZapretFiles(CompiledLists.Empty, a);
        w.FileWritten = p => order.Add(Path.GetFileName(p));

        // add X to exclude, Y to hosts
        var b = Lists(["keep.example", "y.example"], ["old-x.example", "x.example"]);
        w.SyncZapretFiles(a, b);
        Assert.Equal(["hosts-exclude.txt", "hosts.txt"], order);

        // remove X from exclude and Y from hosts
        order.Clear();
        w.SyncZapretFiles(b, a);
        Assert.Equal(["hosts.txt", "hosts-exclude.txt"], order);
        Assert.Equal(["keep.example"], Lines("zapret/hosts.txt"));
        Assert.Equal(["old-x.example"], Lines("zapret/hosts-exclude.txt"));
    }

    [Fact]
    public void SyncZapret_SwapInOneFile_NarrowsFirst()
    {
        var w = new GenerationWriter(_dir);
        var a = Lists(["a.example"], ips: ["1.1.1.1"]);
        w.SyncZapretFiles(CompiledLists.Empty, a);
        var seen = new List<(string File, string[] Content)>();
        w.FileWritten = p => seen.Add((Path.GetFileName(p), File.ReadAllText(p).Split('\n', StringSplitOptions.RemoveEmptyEntries)));

        w.SyncZapretFiles(a, Lists(["b.example"], ips: ["1.1.1.1"]));

        Assert.Equal(2, seen.Count);
        Assert.Equal("hosts.txt", seen[0].File);
        Assert.Empty(seen[0].Content); // a.example removed before b.example is added
        Assert.Equal(["b.example"], seen[1].Content);
    }

    [Fact]
    public void SyncZapret_ExcludeSwap_WidensLast()
    {
        var w = new GenerationWriter(_dir);
        var a = Lists(hostsExclude: ["a.example"]);
        w.SyncZapretFiles(CompiledLists.Empty, a);
        var seen = new List<string[]>();
        w.FileWritten = p => seen.Add(File.ReadAllText(p).Split('\n', StringSplitOptions.RemoveEmptyEntries));

        w.SyncZapretFiles(a, Lists(hostsExclude: ["b.example"]));

        Assert.Equal(2, seen.Count);
        Assert.Equal(["a.example", "b.example"], seen[0]); // both excluded for a moment
        Assert.Equal(["b.example"], seen[1]);
    }

    [Fact]
    public void SyncZapret_UnchangedFilesNotRewritten_MissingFilesCreated()
    {
        var w = new GenerationWriter(_dir);
        var order = new List<string>();
        w.FileWritten = p => order.Add(Path.GetFileName(p));

        w.SyncZapretFiles(CompiledLists.Empty, CompiledLists.Empty);
        Assert.Equal(5, order.Count); // first sync creates all files, even empty ones
        Assert.All(GenerationWriter.FileNames, f => Assert.True(File.Exists(Path.Combine(_dir, "zapret", f))));

        order.Clear();
        w.SyncZapretFiles(CompiledLists.Empty, Lists(soft: ["104.16.0.1"]));
        Assert.Equal(["ips-soft-exclude.txt"], order);
    }

    [Fact]
    public void CanaryHost_IsInvalidTld()
    {
        Assert.Equal("fdpi-canary-17.invalid", GenerationWriter.CanaryHost(17));
    }
}
