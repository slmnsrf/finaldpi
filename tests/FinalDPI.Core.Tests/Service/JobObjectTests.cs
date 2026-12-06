using System.Diagnostics;
using FinalDPI.Service.Windows;

namespace FinalDPI.Core.Tests.Service;

public class JobObjectTests
{
    [Fact]
    public void ClosingJob_KillsAssignedProcess()
    {
        var psi = new ProcessStartInfo("cmd.exe", "/c timeout /t 30 /nobreak >nul") { UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        var job = new JobObject();
        job.Assign(p);

        job.Dispose();

        Assert.True(p.WaitForExit(5000), "child should die when the job closes");
    }
}
