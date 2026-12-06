using System.IO.Compression;
using System.Text;
using FinalDPI.Core.Lists;

namespace FinalDPI.Core.Tests.Lists;

public class ListFileTests
{
    [Fact]
    public void Read_SkipsCommentsBlanksAndInvalid()
    {
        var entries = ListFile.Read(new StringReader("# header\n\nfoo.com\r\n*.bar.com\nlocalhost\ncom\nfoo.com\n"));

        Assert.Equal(["foo.com", "bar.com"], entries.Select(e => e.Value));
    }

    [Fact]
    public void ReadFile_Gzip()
    {
        var path = Path.Combine(Path.GetTempPath(), "fdpi-listfile-" + Guid.NewGuid().ToString("N") + ".txt.gz");
        try
        {
            using (var fs = File.Create(path))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            {
                gz.Write(Encoding.UTF8.GetBytes("# c\nfoo.com\n"));
            }

            Assert.Equal(["foo.com"], ListFile.ReadFile(path).Select(e => e.Value));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("discord.txt", "discord.com")]
    [InlineData("roblox.txt", "roblox.com")]
    public void BundledLists_ParseCleanly(string file, string mustContain)
    {
        var path = Path.Combine(RepoRoot(), "data", "lists", file);
        var lines = File.ReadAllLines(path).Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#')).ToList();

        var entries = ListFile.ReadFile(path);

        Assert.Equal(lines.Count, entries.Count); // every non-comment line is a valid, unique entry
        Assert.Contains(entries, e => e.Value == mustContain);
        Assert.DoesNotContain(entries, e => e.Value == "amazonaws.com"); // spec §9: far too broad
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FinalDPI.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("FinalDPI.sln not found above test output");
    }
}
