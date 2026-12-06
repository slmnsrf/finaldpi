namespace FinalDPI.Core.Ipc;

/// <summary>
/// A pipe call failed with an error code from <see cref="IpcErrors"/>. Thrown by the client for <c>"ok":false</c>
/// responses and connection problems; thrown by service handlers to answer with a specific code
/// (any other exception becomes <see cref="IpcErrors.Internal"/>, without details).
/// </summary>
public sealed class IpcException : Exception
{
    public IpcException(string code)
        : base($"IPC error: {code}")
    {
        Code = code;
    }

    public IpcException(string code, Exception? inner)
        : base($"IPC error: {code}", inner)
    {
        Code = code;
    }

    /// <summary>One of <see cref="IpcErrors"/>.</summary>
    public string Code { get; }
}
