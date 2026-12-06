using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;

namespace FinalDPI.Core.Tests.Presets;

/// <summary>Temp directory deleted on dispose.</summary>
internal sealed class PresetTempDir : IDisposable
{
    public PresetTempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "finaldpi-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Write(string name, string content) => File.WriteAllText(System.IO.Path.Combine(Path, name), content);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal static class PresetTestSupport
{
    /// <summary>Finds the repository's data/presets folder by walking up from the test binaries.</summary>
    public static string RepoPresetsDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FinalDPI.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "data", "presets");
    }

    public static Candidate Gd(string id, int complexity = 1, bool verified = true, params IspId[] isps) =>
        new(id, EngineKind.GoodbyeDpi, ["-5"], isps, BlocksQuicGlobally: false, HasVoiceProfile: false, complexity, verified);

    public static Candidate Z2(string id, int complexity = 1, bool verified = false, bool voice = false, params IspId[] isps) =>
        new(id, EngineKind.Zapret2, ["--payload=tls_client_hello", "--lua-desync=fake:blob=0x00000000:ip_ttl=5"], isps,
            BlocksQuicGlobally: false, HasVoiceProfile: voice, complexity, verified);
}
