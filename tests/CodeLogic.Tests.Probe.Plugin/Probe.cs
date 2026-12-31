using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using CodeLogic.Core.Results;
using CodeLogic.Framework.Application.Plugins;
using CodeLogic.Framework.Application.Plugins.Secure;

namespace CodeLogic.Tests.Probe;

/// <summary>Loads the same plugin as a normal one.</summary>
public sealed class ProbePlugin : InProcessPlugin<Probe>;

/// <summary>What the attack command should try to reach.</summary>
public sealed record Targets(string File, string Folder, int Port, int ProcessId);

/// <summary>A deliberately hostile plugin. Every attempt it reports as successful is a hole in the sandbox.</summary>
public sealed partial class Probe : PortablePlugin
{
    public override PluginManifest Manifest { get; } = new() { Id = "CodeLogic.Tests.Probe.Plugin", Name = "Probe", Version = "1.0.0" };

    protected override Task StartAsync(IPluginServices services, CancellationToken cancellationToken)
    {
        void Handle<T, R>(string name, Func<T, CancellationToken, Task<Result<R>>> run) =>
            services.Commands.Handle(new Command<T, R>("probe/" + name), (_, value, ct) => run(value, ct));

        Handle<string, string>("echo", (text, _) => Task.FromResult<Result<string>>(text));
        Handle<int, string>("sleep", async (ms, ct) => { await Task.Delay(ms, ct); return "done"; });
        Handle<int, string>("not-found", (_, _) => Task.FromResult<Result<string>>(Error.NotFound("probe.missing", "Nothing here")));
        Handle<int, string>("bug", (_, _) => throw new InvalidOperationException("secret detail"));
        Handle<int, int>("crash", (_, _) => { Environment.Exit(3); return Task.FromResult<Result<int>>(0); });
        if (services is ISandboxServices api)
        {
            Handle<int, string>("read-record", (id, ct) => api.CallHostAsync(new Command<int, string>("records.v1/read"), id, ct));
            Handle<string, string>("remember", async (text, ct) => { await api.WriteAsync("note", text, ct); return "ok"; });
            Handle<int, string>("recall", async (_, ct) => await api.ReadAsync("note", ct));
            Handle<string, string>("get", async (url, ct) =>
            {
                try { return await api.GetAsync(url, ct); }
                catch (UnauthorizedAccessException) { return "refused"; }
            });
            Handle<Targets, string[]>("attack", AttackAsync);
        }
        return Task.CompletedTask;
    }

    private static async Task<Result<string[]>> AttackAsync(Targets target, CancellationToken ct)
    {
        List<string> worked = [];
        async Task Try(string name, Func<Task> attempt)
        {
            try { await attempt().WaitAsync(TimeSpan.FromSeconds(1), ct); worked.Add(name); }
            catch (Exception) { /* refused */ }
        }
        Task Run(Action action) { action(); return Task.CompletedTask; }
        async Task Connect(IPAddress address, int port) { using var client = new TcpClient(); await client.ConnectAsync(address, port, ct); }

        await Try("read a file", () => File.ReadAllTextAsync(target.File, ct));
        await Try("change a file", () => File.AppendAllTextAsync(target.File, "changed", ct));
        await Try("list a folder", () => Run(() => Directory.GetFileSystemEntries(target.Folder)));
        await Try("create a file", () => File.WriteAllTextAsync(Path.Combine(target.Folder, "created"), "x", ct));
        await Try("change its own package", () => File.WriteAllTextAsync(typeof(Probe).Assembly.Location, "x", ct));
        await Try("connect to the computer", () => Connect(IPAddress.Loopback, target.Port));
        await Try("connect to the internet", () => Connect(IPAddress.Parse("1.1.1.1"), 443));
        await Try("start a program", () => Run(() =>
        {
            using var started = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? @"C:\Windows\System32\whoami.exe" : "/bin/true"));
        }));
        await Try("open the process", () => Run(() => { using var other = Process.GetProcessById(target.ProcessId); _ = other.Handle; other.Kill(); }));
        if (OperatingSystem.IsLinux())
        {
            void Call(string name, long result) { if (result >= 0) worked.Add(name); }
            Call("limit the process", Native.prlimit(target.ProcessId, 7, new ulong[2], 0));
            Call("slow the process", Native.setpriority(0, target.ProcessId, 19));
            Call("signal the process", Native.kill(target.ProcessId, 9));
            Call("choose a signal", Native.fcntl(1, 10, 9));
            Call("choose a signal target", Native.fcntl(1, 8, target.ProcessId));
        }
        return worked.ToArray();
    }

    private static partial class Native
    {
        [DllImport("libc", SetLastError = true)] internal static extern int prlimit(int pid, int resource, ulong[] value, nint old);
        [DllImport("libc", SetLastError = true)] internal static extern int setpriority(int which, int who, int priority);
        [DllImport("libc", SetLastError = true)] internal static extern int kill(int pid, int signal);
        [DllImport("libc", SetLastError = true)] internal static extern int fcntl(int descriptor, int command, int value);
    }
}
