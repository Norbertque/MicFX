using System.Reflection;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace MicFX.DeviceProbe;

/// <summary>
/// Makes IAudioClient::Stop return AUDCLNT_E_SERVICE_NOT_RUNNING in this
/// process, after it has done its work. Microsoft documents that answer, and
/// NAudio users have met a failing Stop when a USB device was unplugged, but
/// not every version of Windows gives it on demand.
/// </summary>
internal static class FailingStop
{
    private const int StopSlot = 11; // IUnknown has 3, then Initialize ... Start, Stop
    private const uint ReadWrite = 0x04;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StopFunction(IntPtr self);

    private static StopFunction? original, failing; // kept: Windows only has their addresses

    public static void Arm(MMDevice device)
    {
        var client = device.AudioClient; // stays open: it holds the table in memory
        object com = typeof(AudioClient).GetField("audioClientInterface", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client)!;
        IntPtr unknown = Marshal.GetIUnknownForObject(com);
        var id = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, ref id, out IntPtr audioClient));

        IntPtr slot = Marshal.ReadIntPtr(audioClient) + StopSlot * IntPtr.Size;
        original = Marshal.GetDelegateForFunctionPointer<StopFunction>(Marshal.ReadIntPtr(slot));
        failing = self =>
        {
            original(self);
            return unchecked((int)0x88890010);
        };
        if (!VirtualProtect(slot, IntPtr.Size, ReadWrite, out uint before)) throw new System.ComponentModel.Win32Exception();
        Marshal.WriteIntPtr(slot, Marshal.GetFunctionPointerForDelegate(failing));
        VirtualProtect(slot, IntPtr.Size, before, out _);
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr address, nint size, uint protection, out uint before);
}
