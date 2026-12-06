namespace FinalDPI.Core.Tests.Probing;

/// <summary>
/// A fact that touches the real network. Skipped unless the environment variable
/// <c>FINALDPI_NETWORK_TESTS=1</c> is set, so a plain <c>dotnet test</c> never goes online.
/// Pair with <c>[Trait("Category","Network")]</c> so it can also be filtered out explicitly.
/// </summary>
public sealed class NetworkFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "FINALDPI_NETWORK_TESTS";

    public NetworkFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) != "1")
        {
            Skip = $"Network test: set {EnvironmentVariable}=1 to run.";
        }
    }
}
