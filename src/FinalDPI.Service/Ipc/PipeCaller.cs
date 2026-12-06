using System.IO.Pipes;
using System.Security.Principal;

namespace FinalDPI.Service.Ipc;

/// <summary>Who is on the other end of a pipe connection. <see cref="IsAdmin"/> means an elevated administrator token.</summary>
public sealed record PipeCaller(string Sid, bool IsAdmin)
{
    /// <summary>Identity could not be determined: no rights beyond open methods (fail closed).</summary>
    public static PipeCaller Unknown { get; } = new(string.Empty, false);
}

/// <summary>Resolves the caller of a connected pipe. Called once per connection, after its first line was read.</summary>
public interface IPipeCallerResolver
{
    PipeCaller Resolve(NamedPipeServerStream pipe);
}

/// <summary>
/// Real resolver: impersonates the client (<see cref="NamedPipeServerStream.RunAsClient"/>; identification level is
/// enough) and reads its SID and Administrators membership. A UAC-filtered (non-elevated) admin token is not admin.
/// Any failure yields <see cref="PipeCaller.Unknown"/>; the service's own identity is never used as a fallback.
/// </summary>
public sealed class WindowsPipeCallerResolver : IPipeCallerResolver
{
    public PipeCaller Resolve(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        var caller = PipeCaller.Unknown;
        try
        {
            pipe.RunAsClient(() =>
            {
                // ifImpersonating: true → null instead of the process (LocalSystem) token if impersonation is not in effect.
                using var id = WindowsIdentity.GetCurrent(ifImpersonating: true);
                if (id?.User is null || id.IsAnonymous) return;
                caller = new PipeCaller(id.User.Value, new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator));
            });
        }
        catch (Exception)
        {
            return PipeCaller.Unknown;
        }

        return caller;
    }
}
