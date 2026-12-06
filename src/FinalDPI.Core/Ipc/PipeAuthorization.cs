namespace FinalDPI.Core.Ipc;

/// <summary>Who may do what over the pipe (spec §7, amendment A17).</summary>
public static class PipeAuthorization
{
    /// <summary>Mutating calls and domain-bearing data: the recorded owner or an administrator only.</summary>
    public static bool CanMutate(string callerSid, bool isAdmin, string? ownerSid) =>
        isAdmin || (!string.IsNullOrEmpty(ownerSid) && string.Equals(callerSid, ownerSid, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The one-time owner claim: allowed only while no owner is recorded and the presented token
    /// matches the hash the elevated installer stored.
    /// </summary>
    public static bool CanClaim(string? ownerSid, string? storedTokenHash, string presentedToken) =>
        string.IsNullOrEmpty(ownerSid) &&
        !string.IsNullOrEmpty(storedTokenHash) &&
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(storedTokenHash),
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(presentedToken)));

    public static string HashToken(string token) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
}
