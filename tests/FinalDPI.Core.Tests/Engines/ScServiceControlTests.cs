using FinalDPI.Core.Engines;
using FinalDPI.Service.Windows;

namespace FinalDPI.Core.Tests.Engines;

/// <summary>Pure parsing tests on captured <c>sc.exe</c> output. Nothing here calls sc.exe or touches a real service.</summary>
public class ScServiceControlTests
{
    // Captured 2026-12-06 on Windows 11 Pro 26200 (read-only `sc query`).
    private const string KernelDriverRunning = """

        SERVICE_NAME: Tcpip
                TYPE               : 1  KERNEL_DRIVER
                STATE              : 4  RUNNING
                                        (STOPPABLE, NOT_PAUSABLE, IGNORES_SHUTDOWN)
                WIN32_EXIT_CODE    : 0  (0x0)
                SERVICE_EXIT_CODE  : 0  (0x0)
                CHECKPOINT         : 0x0
                WAIT_HINT          : 0x0
        """;

    private const string Win32Running = """

        SERVICE_NAME: dnscrypt-proxy
                TYPE               : 10  WIN32_OWN_PROCESS
                STATE              : 4  RUNNING
                                        (STOPPABLE, NOT_PAUSABLE, ACCEPTS_SHUTDOWN)
                WIN32_EXIT_CODE    : 0  (0x0)
                SERVICE_EXIT_CODE  : 0  (0x0)
                CHECKPOINT         : 0x0
                WAIT_HINT          : 0x0
        """;

    private const string DoesNotExist = """
        [SC] EnumQueryServicesStatus:OpenService FAILED 1060:

        The specified service does not exist as an installed service.

        """;

    // Turkish Windows localises the message text but keeps the codes and labels.
    private const string DoesNotExistTurkish = """
        [SC] EnumQueryServicesStatus:OpenService BAŞARISIZ 1060:

        Belirtilen hizmet yüklü bir hizmet olarak yok.

        """;

    private static string WithState(string code, string name) => KernelDriverRunning
        .Replace("STATE              : 4  RUNNING", $"STATE              : {code}  {name}")
        .Replace("Tcpip", "WinDivert");

    [Fact]
    public void ParseQuery_KernelDriverRunning() => Assert.Equal(ServiceState.Running, ScOutputParser.ParseQuery(0, KernelDriverRunning));

    [Fact]
    public void ParseQuery_Win32Running() => Assert.Equal(ServiceState.Running, ScOutputParser.ParseQuery(0, Win32Running));

    [Theory]
    [InlineData("1", "STOPPED", ServiceState.Stopped)]
    [InlineData("2", "START_PENDING", ServiceState.StartPending)]
    [InlineData("3", "STOP_PENDING", ServiceState.StopPending)]
    [InlineData("4", "RUNNING", ServiceState.Running)]
    [InlineData("5", "CONTINUE_PENDING", ServiceState.Running)]
    [InlineData("6", "PAUSE_PENDING", ServiceState.Running)]
    [InlineData("7", "PAUSED", ServiceState.Running)]
    public void ParseQuery_States(string code, string name, ServiceState expected)
        => Assert.Equal(expected, ScOutputParser.ParseQuery(0, WithState(code, name)));

    [Fact]
    public void ParseQuery_DoesNotExist_ByExitCode() => Assert.Equal(ServiceState.Absent, ScOutputParser.ParseQuery(1060, DoesNotExist));

    [Fact]
    public void ParseQuery_DoesNotExist_ByOutputCode_EvenIfExitCodeTruncated()
    {
        Assert.Equal(ServiceState.Absent, ScOutputParser.ParseQuery(36, DoesNotExist)); // 1060 & 0xFF as seen through a POSIX shell
        Assert.Equal(ServiceState.Absent, ScOutputParser.ParseQuery(1060, DoesNotExistTurkish));
    }

    [Theory]
    [InlineData(5, "[SC] OpenService FAILED 5:\r\n\r\nAccess is denied.\r\n")]
    [InlineData(0, "garbage")]
    [InlineData(0, "")]
    public void ParseQuery_Unparseable_Throws(int exit, string output)
        => Assert.Throws<InvalidOperationException>(() => ScOutputParser.ParseQuery(exit, output));

    [Theory]
    [InlineData(0, "[SC] DeleteService SUCCESS\r\n")]
    [InlineData(1072, "[SC] DeleteService FAILED 1072:\r\n\r\nThe specified service has been marked for deletion.\r\n")]
    [InlineData(1060, "[SC] OpenService FAILED 1060:\r\n\r\nThe specified service does not exist as an installed service.\r\n")]
    public void CheckDelete_SuccessCases(int exit, string output) => ScOutputParser.CheckDelete(exit, output);

    [Theory]
    [InlineData(5, "[SC] OpenService FAILED 5:\r\n\r\nAccess is denied.\r\n")]
    [InlineData(1051, "[SC] DeleteService FAILED 1051:\r\n\r\nA stop control has been sent to a service that other running services are dependent on.\r\n")]
    public void CheckDelete_Failures_Throw(int exit, string output)
        => Assert.Throws<InvalidOperationException>(() => ScOutputParser.CheckDelete(exit, output));

    [Fact]
    public void Query_DriverName_UsesScExeRunner_WithQueryArgs()
    {
        var calls = new List<string>();
        var sc = new ScServiceControl(args => { calls.Add(string.Join(' ', args)); return new ScOutput(0, WithState("3", "STOP_PENDING")); });

        Assert.Equal(ServiceState.StopPending, sc.Query("WinDivert"));
        Assert.Equal(["query WinDivert"], calls);
    }

    [Fact]
    public void Delete_UsesScExeRunner_AndChecksResult()
    {
        var calls = new List<string>();
        var sc = new ScServiceControl(args => { calls.Add(string.Join(' ', args)); return new ScOutput(5, "[SC] OpenService FAILED 5:\r\n\r\nAccess is denied.\r\n"); });

        Assert.Throws<InvalidOperationException>(() => sc.Delete("GoodbyeDPI"));
        Assert.Equal(["delete GoodbyeDPI"], calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("x\" & calc")]
    [InlineData("../x")]
    public void InvalidServiceNames_Rejected_BeforeAnyCall(string name)
    {
        var called = false;
        var sc = new ScServiceControl(_ => { called = true; return new ScOutput(0, Win32Running); });

        Assert.Throws<ArgumentException>(() => sc.Query(name));
        Assert.Throws<ArgumentException>(() => sc.Delete(name));
        Assert.Throws<ArgumentException>(() => sc.Stop(name));
        Assert.False(called);
    }

    [Fact]
    public void DefaultDriverNames_IncludeWinDivert()
        => Assert.Contains("WinDivert", ScServiceControl.DefaultDriverNames);
}
