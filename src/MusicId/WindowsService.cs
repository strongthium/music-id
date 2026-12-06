using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Strongthium.MusicId;

/// <summary>
/// music-id as a Windows service, through Windows' own service functions (advapi32), so that it needs no package.
/// <see cref="Run"/> is for the service manager, which starts <c>music-id serve --service</c>; the rest is what
/// <c>service install</c> and <c>uninstall</c> ask of it.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsService
{
    public const string Name = Installer.ServiceName;
    public const string DisplayName = "Strongthium music-id";

    private const int ServiceWin32OwnProcess = 0x10;
    private const int Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private const int AcceptStop = 0x1, AcceptShutdown = 0x4;
    private const int ControlStop = 1, ControlInterrogate = 4, ControlShutdown = 5;
    private const int ErrorServiceSpecific = 1066, ErrorCallNotImplemented = 120, ErrorNotAService = 1063, ErrorNoSuchService = 1060;

    // Kept here, so that the collector never takes them while Windows still holds on to them.
    private static ServiceMainCallback? mainCallback;
    private static HandlerCallback? handlerCallback;
    private static IntPtr statusHandle;
    private static int checkPoint;

    /// <summary>Runs <paramref name="serve"/> as the service, and returns once it has stopped. <paramref name="serve"/>
    /// gets a token Windows cancels when it stops the service or shuts down, and returns the exit code: anything but 0 is
    /// reported as a failure, which makes Windows start it again (sc failure, set by service install).</summary>
    public static int Run(Func<CancellationToken, Task<int>> serve)
    {
        using var stop = new CancellationTokenSource();
        var exitCode = 1;
        handlerCallback = (control, _, _, _) =>
        {
            switch (control)
            {
                case ControlStop or ControlShutdown:
                    Report(StopPending, 0, waitHint: 30_000);
                    stop.Cancel();
                    return 0;
                case ControlInterrogate:
                    return 0;
                default:
                    return ErrorCallNotImplemented;
            }
        };
        mainCallback = (_, _) =>
        {
            statusHandle = RegisterServiceCtrlHandlerExW(Name, handlerCallback, IntPtr.Zero);
            if (statusHandle == IntPtr.Zero) return;
            Report(StartPending, 0, waitHint: 30_000);
            try
            {
                var running = serve(stop.Token);
                Report(Running, 0);
                exitCode = running.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                exitCode = 1;
            }
            Report(Stopped, exitCode);
        };

        var table = new[]
        {
            new ServiceTableEntry { ServiceName = Name, ServiceProc = Marshal.GetFunctionPointerForDelegate(mainCallback) },
            new ServiceTableEntry(),
        };
        if (!StartServiceCtrlDispatcherW(table))
        {
            var error = Marshal.GetLastPInvokeError();
            Console.Error.WriteLine(error == ErrorNotAService
                ? "--service is for Windows' service manager, which starts music-id that way once service install has set it up. To run it here, leave --service out."
                : $"Windows' service manager didn't take music-id: {new Win32Exception(error).Message}");
            return 1;
        }
        return exitCode;
    }

    private static void Report(int state, int exitCode, int waitHint = 0)
    {
        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == Running ? AcceptStop | AcceptShutdown : 0,
            Win32ExitCode = exitCode == 0 ? 0 : ErrorServiceSpecific,
            ServiceSpecificExitCode = exitCode,
            CheckPoint = state is StartPending or StopPending ? ++checkPoint : 0,
            WaitHint = waitHint,
        };
        SetServiceStatus(statusHandle, ref status);
    }

    // ---- What service install and uninstall ask ----

    /// <summary>The service's state: null when there's no such service.</summary>
    public static string? State()
    {
        using var service = Open(QueryStatus);
        if (service is null) return null;
        if (!QueryServiceStatus(service.Handle, out var status)) throw new Win32Exception();
        return status.CurrentState switch
        {
            Stopped => "stopped",
            StartPending => "starting",
            StopPending => "stopping",
            Running => "running",
            _ => "paused",
        };
    }

    /// <summary>Stops the service, if it's running, and waits for it to have stopped.</summary>
    public static void Stop(TimeSpan wait)
    {
        using var service = Open(QueryStatus | StopAccess);
        if (service is null) return;
        if (!QueryServiceStatus(service.Handle, out var status)) throw new Win32Exception();
        if (status.CurrentState != Stopped && status.CurrentState != StopPending && !ControlService(service.Handle, ControlStop, out _))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != 1062) throw new Win32Exception(error); // 1062: it isn't running.
        }
        var until = DateTime.UtcNow + wait;
        while (QueryServiceStatus(service.Handle, out status) && status.CurrentState != Stopped)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"The {Name} service didn't stop within {wait.TotalSeconds:0} seconds.");
            Thread.Sleep(250);
        }
    }

    public static void Start()
    {
        using var service = Open(StartAccess) ?? throw new Win32Exception(ErrorNoSuchService);
        if (!StartServiceW(service.Handle, 0, IntPtr.Zero))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != 1056) throw new Win32Exception(error); // 1056: it's running already.
        }
    }

    private const int QueryStatus = 0x4, StartAccess = 0x10, StopAccess = 0x20;

    private sealed class ServiceHandle(IntPtr manager, IntPtr service) : IDisposable
    {
        public IntPtr Handle => service;

        public void Dispose()
        {
            CloseServiceHandle(service);
            CloseServiceHandle(manager);
        }
    }

    private static ServiceHandle? Open(int access)
    {
        var manager = OpenSCManagerW(null, null, 0x1); // SC_MANAGER_CONNECT
        if (manager == IntPtr.Zero) throw new Win32Exception();
        var service = OpenServiceW(manager, Name, access);
        if (service != IntPtr.Zero) return new ServiceHandle(manager, service);
        var error = Marshal.GetLastPInvokeError();
        CloseServiceHandle(manager);
        return error == ErrorNoSuchService ? null : throw new Win32Exception(error);
    }

    // ---- advapi32 ----

    private delegate void ServiceMainCallback(int argc, IntPtr argv);

    private delegate int HandlerCallback(int control, int eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        public string? ServiceName;
        public IntPtr ServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int ServiceType;
        public int CurrentState;
        public int ControlsAccepted;
        public int Win32ExitCode;
        public int ServiceSpecificExitCode;
        public int CheckPoint;
        public int WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcherW(ServiceTableEntry[] table);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string name, HandlerCallback handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, int access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, int access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, int control, out ServiceStatus status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, int argc, IntPtr argv);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
