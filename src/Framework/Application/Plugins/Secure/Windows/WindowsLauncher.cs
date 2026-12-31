using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using static CodeLogic.Framework.Application.Plugins.Secure.WindowsNative;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>Preview Windows x64 worker. A fresh, capability-free AppContainer for each launch.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsLauncher : IWorkerProcess
{
    private readonly string _profile = "CodeLogic.Plugin." + Guid.NewGuid().ToString("N");
    private readonly Lock _gate = new();
    private AnonymousPipeServerStream? _input;
    private AnonymousPipeServerStream? _output;
    private string? _root;
    private bool _profileCreated;
    private bool _disposed;
    private nint _job;
    private nint _process;

    private WindowsLauncher() { }

    public Stream Input => _input ?? throw new ObjectDisposedException(nameof(WindowsLauncher));
    public Stream Output => _output ?? throw new ObjectDisposedException(nameof(WindowsLauncher));

    internal static WindowsLauncher Start(WorkerRuntime runtime, string staged)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !OperatingSystem.IsWindowsVersionAtLeast(10))
            throw new PlatformNotSupportedException("The worker requires Windows 10+ x64.");
        foreach (var path in new[] { runtime.Dotnet, runtime.Dll, staged })
            if (!Path.IsPathFullyQualified(path) || path.Contains('"') || path.Contains('\0'))
                throw new ArgumentException("Expected absolute worker paths.");

        var instance = new WindowsLauncher();
        try
        {
            instance.Prepare(runtime, staged);
            return instance;
        }
        catch
        {
            instance.Dispose();
            throw;
        }
    }

    private void Prepare(WorkerRuntime runtime, string staged)
    {
        Marshal.ThrowExceptionForHR(CreateAppContainerProfile(_profile, _profile, _profile, 0, 0, out var sid));
        _profileCreated = true;
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
                inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid),
                FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            var directory = new DirectoryInfo(Path.Combine(Path.GetTempPath(), _profile));
            if (directory.Exists) throw new IOException("Worker directory already exists.");
            directory.Create(security);
            _root = directory.FullName;
            string worker = directory.CreateSubdirectory("worker").FullName;
            string package = directory.CreateSubdirectory("package").FullName;

            // Copy only the trusted worker runtime closure. Never resolve host libraries from the plugin.
            foreach (var file in Directory.EnumerateFiles(runtime.Folder)) File.Copy(file, Path.Combine(worker, Path.GetFileName(file)));

            var original = Packages.Inspect(staged, package);
            if (Packages.Inspect(package).Digest != original.Digest)
                throw new InvalidDataException("The AppContainer package copy changed.");

            _output = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            _input = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            try { Launch(runtime.Dotnet, Path.Combine(worker, Path.GetFileName(runtime.Dll)), package, sid); }
            finally
            {
                _output.DisposeLocalCopyOfClientHandle();
                _input.DisposeLocalCopyOfClientHandle();
            }
        }
        finally { FreeSid(sid); }
    }

    private unsafe void Launch(string dotnet, string worker, string package, nint sid)
    {
        _job = CreateJobObjectW(0, null);
        Check(_job != 0);
        // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | ACTIVE_PROCESS | JOB_MEMORY.
        var limits = new Limits { Flags = 0x2000 | 8 | 0x200, Count = 1, Memory = 256 << 20 };
        Check(SetInformationJobObject(_job, 9, &limits, sizeof(Limits)));
        var cpu = new Cpu { Flags = 5, Rate = 2000 };
        Check(SetInformationJobObject(_job, 15, &cpu, sizeof(Cpu)));

        nuint size = 0;
        InitializeProcThreadAttributeList(0, 3, 0, ref size);
        Check(size != 0);
        nint list = Marshal.AllocHGlobal(checked((int)size));
        bool initialized = false;
        nint stderr = -1;
        Proc child = default;
        try
        {
            stderr = CreateFileW(@"\\.\NUL", 0x40000000, 3, 0, 3, 0, 0);
            Check(stderr != -1);
            Check(SetHandleInformation(stderr, 1, 1));
            nint* handles = stackalloc nint[] { _output!.ClientSafePipeHandle.DangerousGetHandle(),
                _input!.ClientSafePipeHandle.DangerousGetHandle(), stderr };
            Check(InitializeProcThreadAttributeList(list, 3, 0, ref size));
            initialized = true;
            var caps = new Caps { Sid = sid };
            nint job = _job;
            // SECURITY_CAPABILITIES, HANDLE_LIST and JOB_LIST are all mandatory at creation.
            Check(UpdateProcThreadAttribute(list, 0, 0x20009, &caps, sizeof(Caps), 0, 0));
            Check(UpdateProcThreadAttribute(list, 0, 0x20002, handles, 3 * sizeof(nint), 0, 0));
            Check(UpdateProcThreadAttribute(list, 0, 0x2000D, &job, sizeof(nint), 0, 0));
            var info = new Startup
            {
                Size = sizeof(Startup),
                Attributes = list,
                Flags = 0x100,
                Input = handles[0],
                Output = handles[1],
                Error = handles[2]
            };
            var command = $"\"{dotnet}\" \"{worker}\" \"{package}\"\0".ToCharArray();
            string env = $"DOTNET_EnableDiagnostics=0\0LOCALAPPDATA={Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)}\0SystemRoot={Environment.GetFolderPath(Environment.SpecialFolder.Windows)}\0USERPROFILE={Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}\0\0";
            fixed (char* block = env, line = command)
                Check(CreateProcessW(dotnet, line, 0, 0, true, 0x08080404, block,
                    Path.GetDirectoryName(worker)!, ref info, out child));
            _process = child.Process;
            Check(IsProcessInJob(_process, job, out bool assigned));
            if (!assigned) throw new InvalidOperationException("Worker is outside its job.");
            Check(OpenProcessToken(_process, 8, out nint token));
            try
            {
                Check(GetTokenInformation(token, 29, out int isolated, sizeof(int), out _));
                if (isolated != 1) throw new InvalidOperationException("Expected an AppContainer token.");
            }
            finally { CloseHandle(token); }
            // CREATE_SUSPENDED prevents managed code from running until the checks above succeed.
            Check(ResumeThread(child.Thread) == 1);
        }
        finally
        {
            if (child.Thread != 0) CloseHandle(child.Thread);
            if (stderr != -1) CloseHandle(stderr);
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
        }
    }

    internal void Kill()
    {
        lock (_gate)
        {
            if (_job == 0) return;
            Check(CloseHandle(_job));
            _job = 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                Kill();
                if (_process != 0 && WaitForSingleObject(_process, 5000) != 0)
                    throw new TimeoutException("Worker termination could not be verified.");
            }
            finally
            {
                if (_process != 0) CloseHandle(_process);
                _input?.Dispose();
                _output?.Dispose();
                try { if (_root != null) Directory.Delete(_root, recursive: true); }
                finally
                {
                    if (_profileCreated) Marshal.ThrowExceptionForHR(DeleteAppContainerProfile(_profile));
                }
            }
        }
    }
}
