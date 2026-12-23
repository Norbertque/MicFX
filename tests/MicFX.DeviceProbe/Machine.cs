using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MicFX.DeviceProbe;

/// <summary>What the tests do to the machine they run on.</summary>
internal static class Machine
{
    // ---------- services ----------

    public static void StopAudio(bool endpointsToo = false)
    {
        Run("net", "stop audiosrv /y");
        if (endpointsToo) Run("net", "stop AudioEndpointBuilder /y");
    }

    public static void StartAudio()
    {
        Run("net", "start audiosrv", quiet: true); // starts AudioEndpointBuilder too; complains if it is running
        for (int i = 0; i < 100; i++)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                if (enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Count > 0
                    && enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active) is { Count: > 0 } speakers)
                {
                    _ = speakers[0].AudioClient.MixFormat; // throws until the service is really there
                    return;
                }
            }
            catch (COMException) { }
            Thread.Sleep(100);
        }
        Console.WriteLine("      the audio devices did not come back within 10 s");
    }

    /// <summary>What can happen to the sound of a PC while MicFX runs.</summary>
    public static readonly string[] Causes =
        { "service-stopped", "service-killed", "both-services-stopped", "sound-process-killed", "unplugged", "driver-restarted" };

    /// <summary>The service stops, and stopping the stream returns an error. Not for the app: this needs a hand inside the process.</summary>
    public const string StopFails = "service-stopped-and-stop-fails";

    public static void Break(string cause)
    {
        switch (cause)
        {
            case "service-stopped" or StopFails: Run("net", "stop audiosrv /y"); break;
            case "service-killed": Run("taskkill", "/f /fi \"SERVICES eq audiosrv\""); break;
            case "both-services-stopped": StopAudio(endpointsToo: true); break;
            case "sound-process-killed": Run("taskkill", "/f /im audiodg.exe"); break;
            case "driver-restarted": Run("pnputil", @"/restart-device ROOT\MEDIA\0000"); break;
            case "unplugged": Run("pnputil", @"/disable-device ROOT\MEDIA\0000"); break;
            default: throw new ArgumentException(cause);
        }
    }

    public static void Repair(string cause)
    {
        if (cause == "unplugged") Run("pnputil", @"/enable-device ROOT\MEDIA\0000");
        StartAudio();
    }

    public static void Run(string program, string arguments, bool quiet = false)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var errors = process.StandardError.ReadToEndAsync();
        string text = process.StandardOutput.ReadToEnd() + errors.Result;
        process.WaitForExit();
        if (quiet) return;
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss.f}] {program} {arguments}: {process.ExitCode}  " +
            string.Join(" ", text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)));
    }

    // ---------- sound ----------

    public static IDisposable Play(MMDevice device, ISampleProvider sound)
    {
        var player = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
        player.Init(sound);
        player.Play();
        return player;
    }

    // ---------- driver ----------

    /// <summary>Creates a device that is not on any bus and installs its driver, as Microsoft's devcon does.</summary>
    public static void InstallDevice(string inf, string hardwareId)
    {
        var media = new Guid("4d36e96c-e325-11ce-bfc1-08002be10318");
        IntPtr set = SetupDiCreateDeviceInfoList(ref media, IntPtr.Zero);
        if (set == -1) throw new Win32Exception();
        try
        {
            var device = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            Must(SetupDiCreateDeviceInfoW(set, "MEDIA", ref media, null, IntPtr.Zero, 1 /* generate an id */, ref device));
            byte[] ids = Encoding.Unicode.GetBytes(hardwareId + "\0\0");
            Must(SetupDiSetDeviceRegistryPropertyW(set, ref device, 1 /* hardware id */, ids, ids.Length));
            Must(SetupDiCallClassInstaller(0x19 /* register device */, set, ref device));
            Must(UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, Path.GetFullPath(inf), 1 | 4 /* force, no questions */, out bool reboot));
            Console.WriteLine($"installed {Path.GetFileName(inf)}{(reboot ? ", wants a restart" : "")}");
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        static void Must(bool ok)
        {
            if (ok) return;
            int error = Marshal.GetLastPInvokeError();
            throw new Win32Exception(error, $"0x{error:X8} {Marshal.GetPInvokeErrorMessage(error)}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        public int Size;
        public Guid Class;
        public int Instance;
        public IntPtr Reserved;
    }

    [DllImport("setupapi", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid deviceClass, IntPtr window);
    [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid deviceClass, string? description, IntPtr window, int flags, ref DeviceInfo device);
    [DllImport("setupapi", SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo device, int property, byte[] value, int size);
    [DllImport("setupapi", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(int function, IntPtr set, ref DeviceInfo device);
    [DllImport("setupapi", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("newdev", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr window, string hardwareId, string inf, int flags, out bool reboot);
}
