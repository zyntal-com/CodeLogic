using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>The folder a worker starts from: only CodeLogic, the small worker program and, on Linux, the launcher.</summary>
internal sealed record WorkerRuntime(string Dotnet, string Folder)
{
    private const string WorkerName = "CodeLogic.PluginWorker";
    private static readonly Lock Gate = new();

    internal string Dll => Path.Combine(Folder, WorkerName + ".dll");
    internal string Launcher => Path.Combine(Folder, "launcher");

    /// <summary>Create the folder, or reuse the one made by the same build of CodeLogic.</summary>
    internal static WorkerRuntime Prepare(string root, string? dotnet)
    {
        string assembly = typeof(WorkerRuntime).Assembly.Location;
        if (assembly.Length == 0)
            throw new NotSupportedException("Secure plugins need CodeLogic.dll on disk, so they don't work in single-file applications.");
        var files = new Dictionary<string, byte[]>
        {
            ["CodeLogic.dll"] = File.ReadAllBytes(assembly),
            [WorkerName + ".dll"] = Resource(WorkerName + ".dll"),
            [WorkerName + ".runtimeconfig.json"] = System.Text.Encoding.UTF8.GetBytes(
                """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"VERSION"},"configProperties":{"System.GC.Concurrent":false}}}"""
                    .Replace("VERSION", Environment.Version.ToString(3), StringComparison.Ordinal))
        };
        if (OperatingSystem.IsLinux()) files["launcher.c"] = Resource("launcher.c");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files.Values) hash.AppendData(SHA256.HashData(file));
        string folder = Path.Combine(Path.GetFullPath(root), "worker", Convert.ToHexString(hash.GetHashAndReset())[..16]);
        lock (Gate)
        {
            if (!Directory.Exists(folder))
            {
                string temporary = folder + "." + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(temporary);
                try
                {
                    foreach (var (name, bytes) in files) File.WriteAllBytes(Path.Combine(temporary, name), bytes);
                    if (OperatingSystem.IsLinux()) PrepareLauncher(temporary);
                    Directory.Move(temporary, folder);
                }
                finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
            }
            foreach (var (name, bytes) in files)
                if (!File.ReadAllBytes(Path.Combine(folder, name)).AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException($"The worker folder '{folder}' was changed. Delete it to create it again.");
        }
        return new(FindDotnet(dotnet), folder);
    }

    private static byte[] Resource(string name) => TryResource(name) ?? throw new InvalidOperationException($"CodeLogic.dll has no '{name}'.");

    private static byte[]? TryResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SecurePlugins." + name);
        if (stream == null) return null;
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // Use the ready-built launcher for this processor, or compile the embedded source when a build doesn't include one.
    private static void PrepareLauncher(string folder)
    {
        string launcher = Path.Combine(folder, "launcher");
        var ready = TryResource("launcher-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
        if (ready != null)
        {
            File.WriteAllBytes(launcher, ready);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return;
        }
        var info = new ProcessStartInfo("/usr/bin/cc") { UseShellExecute = false, RedirectStandardError = true };
        foreach (var argument in new[] { "-std=gnu11", "-O2", "-o", launcher, Path.Combine(folder, "launcher.c") }) info.ArgumentList.Add(argument);
        using var compiler = Process.Start(info) ?? throw new InvalidOperationException("The C compiler didn't start.");
        string errors = compiler.StandardError.ReadToEnd();
        compiler.WaitForExit();
        if (compiler.ExitCode != 0) throw new InvalidOperationException("The Linux launcher didn't compile: " + errors);
    }

    private static string FindDotnet(string? configured)
    {
        string name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        // <dotnet>/shared/Microsoft.NETCore.App/<version>/System.Private.CoreLib.dll
        string? shared = Path.GetDirectoryName(typeof(object).Assembly.Location);
        string path = configured ?? Path.GetFullPath(Path.Combine(shared ?? "", "..", "..", "..", name));
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new FileNotFoundException("Secure plugins need the .NET runtime. Set PluginOptions.DotnetPath to the dotnet program.", path);
        return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
    }
}

/// <summary>A running, already restricted worker and its private pipes. Disposing it ends the whole process tree.</summary>
internal interface IWorkerProcess : IDisposable
{
    Stream Input { get; }
    Stream Output { get; }
}
