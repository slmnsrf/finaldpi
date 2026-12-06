using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace FinalDPI.Service.Ipc;

/// <summary>
/// Pipe ACL (spec §7, A17): SYSTEM and Administrators full control, Authenticated Users read/write (connect only:
/// no <see cref="PipeAccessRights.CreateNewInstance"/>, so they cannot add instances of our pipe), remote (NETWORK)
/// logons denied. The process's own account also gets full control so it can create further instances (it is
/// SYSTEM in production; the test user in tests). Authorization happens per request, not per connect.
/// </summary>
public static class PipeSecurityFactory
{
    public static PipeSecurity Create()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        using var self = WindowsIdentity.GetCurrent();
        if (self.User is not null)
        {
            security.AddAccessRule(new PipeAccessRule(self.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        return security;
    }
}
