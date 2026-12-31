using System.Diagnostics;
using System.Globalization;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>Starts the worker in its own control group, through the launcher that applies Landlock and seccomp.</summary>
internal sealed class LinuxLauncher : IWorkerProcess
{
    private readonly Process process;
    private LinuxLauncher(Process process) => this.process = process;

    public Stream Input => process.StandardOutput.BaseStream;
    public Stream Output => process.StandardInput.BaseStream;

    internal static async Task<LinuxLauncher> StartAsync(WorkerRuntime runtime, string package, CancellationToken ct)
    {
        string dotnet = Path.GetDirectoryName(runtime.Dotnet)!;
        var info = new ProcessStartInfo("/usr/bin/systemd-run")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = runtime.Folder
        };
        foreach (var argument in new[]
        {
            "--user", "--scope", "--quiet", "-p", "MemoryMax=256M", "-p", "MemorySwapMax=0", "-p", "CPUQuota=50%", "-p", "TasksMax=64",
            "/usr/bin/env", "-i", "DOTNET_EnableDiagnostics=0", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1",
            runtime.Launcher, runtime.Dotnet, Path.Combine(dotnet, "host", "fxr"), Path.Combine(dotnet, "shared", "Microsoft.NETCore.App"),
            runtime.Dll, package, Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
        }) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (var key in new[] { "HOME", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS" })
            if (Environment.GetEnvironmentVariable(key) is { } value) info.Environment[key] = value;

        var launcher = new LinuxLauncher(Process.Start(info) ?? throw new InvalidOperationException("systemd-run didn't start."));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var errors = launcher.process.StandardError;
            var line = await errors.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line != "CL-READY") throw new InvalidOperationException("The Linux launcher refused: " + (line ?? "no message"));
            _ = errors.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
            return launcher;
        }
        catch
        {
            launcher.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        // The launcher kills the worker when its input closes.
        try { process.StandardInput.Close(); } catch (IOException) { }
        if (!process.WaitForExit(2000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(2000);
        }
        process.Dispose();
    }
}
