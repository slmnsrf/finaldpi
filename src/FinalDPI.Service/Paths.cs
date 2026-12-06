namespace FinalDPI.Service;

/// <summary>
/// Where the service finds its binaries and keeps its data (plan Global Constraints).
/// Binaries: <see cref="BinDir"/> (= <see cref="AppContext.BaseDirectory"/>, i.e. <c>%ProgramFiles%\FinalDPI</c>):
/// <c>engine\goodbyedpi</c>, <c>engine\zapret2</c>, <c>engine\dnscrypt-proxy</c>, <c>data\lists</c>, <c>data\presets</c>.
/// Data: <see cref="DataDir"/> (<c>%ProgramData%\FinalDPI</c>): <c>settings.json</c>, <c>state.json</c>, <c>lists\</c>,
/// <c>logs\</c>, <c>diagnostics\</c>, <c>dnscrypt\</c>.
/// </summary>
public sealed record ServicePaths(string BinDir, string DataDir)
{
    public const string ClaimFileName = "owner-claim.sha256";
    public const string LastTestFileName = "last-test.json";

    /// <summary>Production paths.</summary>
    public static ServicePaths Default() => new(
        AppContext.BaseDirectory,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FinalDPI"));

    public string GoodbyeDpiDir => Path.Combine(BinDir, "engine", "goodbyedpi");

    public string GoodbyeDpiExe => Path.Combine(GoodbyeDpiDir, "goodbyedpi.exe");

    public string Zapret2Dir => Path.Combine(BinDir, "engine", "zapret2");

    public string Zapret2Exe => Path.Combine(Zapret2Dir, "winws2.exe");

    public string DnscryptExe => Path.Combine(BinDir, "engine", "dnscrypt-proxy", "dnscrypt-proxy.exe");

    public string BundledListsDir => Path.Combine(BinDir, "data", "lists");

    public string PresetsDir => Path.Combine(BinDir, "data", "presets");

    public string BundledAdultList => Path.Combine(BundledListsDir, "adult-oisd-nsfw.txt.gz");

    public string ListsDir => Path.Combine(DataDir, "lists");

    public string LogsDir => Path.Combine(DataDir, "logs");

    public string DiagnosticsDir => Path.Combine(DataDir, "diagnostics");

    /// <summary>Hex SHA-256 of the installer's claim token (A17); SYSTEM + Administrators only.</summary>
    public string ClaimFile => Path.Combine(DataDir, ClaimFileName);

    /// <summary>The last concluded auto-test, for diagnostics.</summary>
    public string LastTestFile => Path.Combine(DataDir, LastTestFileName);

    /// <summary>Directories of executables the service may launch (used to find stray engine processes on cleanup).</summary>
    public IReadOnlyList<string> EngineDirs => [GoodbyeDpiDir, Zapret2Dir, Path.GetDirectoryName(DnscryptExe)!];
}
