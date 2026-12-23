using System.Runtime.InteropServices;

namespace MicFX.Audio;

/// <summary>
/// The "Windows Audio" service. Without it Windows lists no devices at all, as
/// if they had been unplugged: this tells the two apart for the user.
/// </summary>
public static class AudioService
{
    private const int Connect = 1, QueryStatus = 4, Running = 4;

    /// <summary>False also when Windows does not tell.</summary>
    public static bool IsStopped
    {
        get
        {
            IntPtr manager = IntPtr.Zero, service = IntPtr.Zero;
            try
            {
                manager = OpenSCManagerW(null, null, Connect);
                if (manager == IntPtr.Zero) return false;
                service = OpenServiceW(manager, "Audiosrv", QueryStatus);
                return service != IntPtr.Zero && QueryServiceStatus(service, out var status) && status.State != Running;
            }
            catch (DllNotFoundException)
            {
                return false; // the tests also run on other systems
            }
            finally
            {
                if (service != IntPtr.Zero) CloseServiceHandle(service);
                if (manager != IntPtr.Zero) CloseServiceHandle(manager);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int Type, State, Accepted, ExitCode, ServiceExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, int access);
    [DllImport("advapi32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, int access);
    [DllImport("advapi32")]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32")]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
