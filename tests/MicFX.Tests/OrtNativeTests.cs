using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using MicFX.AiVoice;
using Xunit;

namespace MicFX.Tests;

/// <summary>
/// Loading ONNX Runtime from a folder. A process picks its runtime once, and the other
/// tests use the copy from NuGet, so these run on a second copy of the assemblies.
/// </summary>
public class OrtNativeTests
{
    private sealed class SecondCopy : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name is not ("Microsoft.ML.OnnxRuntime" or "MicFX.Tests")) return null;
            return LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, name.Name + ".dll"));
        }

        public Type Type(string name) => LoadFromAssemblyName(new AssemblyName("MicFX.Tests")).GetType(name, throwOnError: true)!;
    }

    [Fact]
    public void RuntimeThatFailedToLoad_CanBeLoadedOnTheNextTry()
    {
        string root = Path.Combine(Path.GetTempPath(), "micfx-ort-" + Guid.NewGuid().ToString("N"));
        string good = Path.Combine(root, "good"), empty = Path.Combine(root, "empty");
        Directory.CreateDirectory(good);
        Directory.CreateDirectory(empty);
        try
        {
            File.Copy(NativeRuntime(), Path.Combine(good, "onnxruntime.dll"));
            var copy = new SecondCopy();
            var useRuntime = copy.Type(typeof(OrtNative).FullName!).GetMethod(nameof(OrtNative.UseRuntime))!;
            void Use(string folder) => useRuntime.Invoke(null, BindingFlags.DoNotWrapExceptions, null, new object[] { folder }, null);

            // Every failed try names the missing file, not a side effect of the try before it.
            Assert.Throws<DllNotFoundException>(() => Use(empty));
            Assert.Throws<DllNotFoundException>(() => Use(empty));
            Use(good);
            Use(good);
            Assert.Throws<InvalidOperationException>(() => Use(empty)); // one folder per process

            // And ONNX Runtime really works from there.
            var create = copy.Type(typeof(OnnxSessions).FullName!).GetMethod(nameof(OnnxSessions.Create))!;
            var cpu = Enum.Parse(copy.Type(typeof(AiBackend).FullName!), nameof(AiBackend.Cpu));
            using var options = (IDisposable)create.Invoke(null, new[] { cpu, 1 })!;
            Assert.NotNull(options);
        }
        finally
        {
            // Windows keeps a loaded library's file locked.
            try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string NativeRuntime()
    {
        string file = OperatingSystem.IsWindows() ? "onnxruntime.dll" : OperatingSystem.IsMacOS() ? "libonnxruntime.dylib" : "libonnxruntime.so";
        string path = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", file);
        return File.Exists(path) ? path : Path.Combine(AppContext.BaseDirectory, file);
    }
}
