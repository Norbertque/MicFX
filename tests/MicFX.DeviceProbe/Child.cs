using System.Collections.Concurrent;
using System.Diagnostics;

namespace MicFX.DeviceProbe;

/// <summary>A capture stream in a process of its own, so that only that ends if it crashes.</summary>
internal sealed class Child : IDisposable
{
    private readonly Process process;

    public string Name { get; }
    public ConcurrentQueue<string> Lines { get; } = new();
    public bool HasExited => process.HasExited;
    public int ExitCode => process.ExitCode;

    public Child(string name, string cause)
    {
        Name = name;
        process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"victim {name} {cause}")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        })!;
        process.OutputDataReceived += (_, e) => { if (e.Data != null) Lines.Enqueue(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) Lines.Enqueue(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public bool WaitForLine(string line)
    {
        SpinWait.SpinUntil(() => Lines.Contains(line) || process.HasExited, 15_000);
        return Lines.Contains(line);
    }

    /// <summary>Asks it to close its stream and end.</summary>
    public bool Close()
    {
        process.StandardInput.WriteLine();
        if (!process.WaitForExit(10_000)) return false;
        process.WaitForExit(); // for the rest of its output
        return process.ExitCode == 0;
    }

    public void Dispose()
    {
        if (!process.HasExited) process.Kill();
        process.Dispose();
    }
}
