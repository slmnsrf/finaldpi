namespace FinalDPI.Core.Probing;

/// <summary>A single network check. Implementations classify failures and never throw except on caller cancellation.</summary>
public interface IProbe
{
    /// <summary>Stable target id; unique within a <see cref="ProbeSuite"/>.</summary>
    string Target { get; }

    Task<ProbeResult> RunAsync(CancellationToken ct);
}

/// <summary>Which list group a probe belongs to (amendment A12: probe and score enabled groups only).</summary>
public enum TargetGroup
{
    /// <summary>Discord HTTPS + gateway; only when the Discord group is enabled.</summary>
    Discord,

    /// <summary>Roblox website; only when the Roblox group is enabled.</summary>
    Roblox,

    /// <summary>Popular no-harm/latency sites; always probed (connectivity gate + latency rule).</summary>
    Popular,

    /// <summary>The user's own entries (Full mode only).</summary>
    User,
}

public enum ProbeKind
{
    /// <summary>HTTPS / WebSocket reachability.</summary>
    Reachability,

    /// <summary>DNS answer check against sinkholes.</summary>
    Dns,
}

/// <summary>A probe with its group and kind.</summary>
public sealed record ProbeEntry(TargetGroup Group, ProbeKind Kind, IProbe Probe);

/// <summary>Runs a probe with a timeout and turns every outcome into a <see cref="ProbeResult"/>.</summary>
internal static class ProbeRunner
{
    public static async Task<ProbeResult> RunAsync(
        string target, TimeSpan timeout, CancellationToken ct, Func<CancellationToken, Task<ProbeResult>> body, string timeoutCode = ProbeFailures.Timeout)
    {
        ct.ThrowIfCancellationRequested();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            // WaitAsync guards against bodies that ignore the token.
            return await body(cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProbeResult(target, false, null, timeoutCode);
        }
        catch (ProbeFailureException ex)
        {
            return new ProbeResult(target, false, null, ex.Code, ex.Detail);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProbeResult(target, false, null, ProbeFailures.Error, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
