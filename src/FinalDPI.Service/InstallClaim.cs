using FinalDPI.Core.Ipc;
using FinalDPI.Core.State;

namespace FinalDPI.Service;

/// <summary>
/// <c>FinalDPI.Service.exe --install-claim &lt;token&gt;</c>, run by the elevated installer (A17): stores the token's SHA-256
/// (<see cref="PipeAuthorization.HashToken"/>) in <c>ProgramData\FinalDPI\owner-claim.sha256</c>, readable by SYSTEM and
/// Administrators only. The app later presents the token once with <c>ClaimOwner</c>. An owner already recorded (reinstall,
/// upgrade) is never reset: the claim only works while no owner exists.
/// </summary>
public static class InstallClaim
{
    public const int MaxTokenLength = 256;

    /// <returns>Process exit code: 0 stored, 2 invalid token.</returns>
    public static int Run(string? token, ServicePaths paths, IAclService acl, TextWriter? output = null)
    {
        output ??= TextWriter.Null;
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength || token.Any(char.IsWhiteSpace))
        {
            output.WriteLine("--install-claim needs a token (1-256 characters, no spaces).");
            return 2;
        }

        Directory.CreateDirectory(paths.DataDir);
        var tmp = paths.ClaimFile + ".tmp";
        File.WriteAllText(tmp, PipeAuthorization.HashToken(token));
        try
        {
            acl.RestrictToAdmins(tmp);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            output.WriteLine($"Could not restrict the claim file: {ex.Message}");
        }

        File.Move(tmp, paths.ClaimFile, overwrite: true);

        var owner = new SettingsStore(paths.DataDir).LoadSettings().OwnerSid;
        output.WriteLine(string.IsNullOrEmpty(owner)
            ? "Owner claim stored."
            : "Owner claim stored; an owner is already recorded and is kept.");
        return 0;
    }
}
