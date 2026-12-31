namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>Individually reportable controls.</summary>
public enum Protection
{
    /// <summary>Direct file access.</summary>
    Files,
    /// <summary>Direct network access.</summary>
    Network,
    /// <summary>Direct device access.</summary>
    Devices,
    /// <summary>Process isolation.</summary>
    Processes,
    /// <summary>Job or cgroup memory ceiling.</summary>
    Memory,
    /// <summary>Job or cgroup CPU ceiling.</summary>
    Cpu,
    /// <summary>Private broker storage.</summary>
    Storage,
    /// <summary>Message size and concurrency limits.</summary>
    Channel
}

/// <summary>Observed configuration, independent of plugin health.</summary>
public enum ControlState
{
    /// <summary>No current acknowledgement.</summary>
    Unknown,
    /// <summary>Only a subset is covered by this profile.</summary>
    Partial,
    /// <summary>The launcher or broker confirmed configuration. Runtime effectiveness requires separate validation.</summary>
    Configured,
    /// <summary>Control missing on this platform.</summary>
    Unavailable
}

/// <summary>One control, its limits and gaps.</summary>
public sealed record ControlReport(Protection Control, ControlState State, string Detail);

/// <summary>Snapshot of host evidence for a single plugin.</summary>
public sealed record EnforcementReport(string Id, string Version, string Digest, string Provider,
    SecurePluginStatus Status, int Generation, DateTimeOffset ObservedAt, IReadOnlyList<ControlReport> Controls);

internal sealed partial class SandboxInstance
{
    /// <summary>Launcher evidence for this generation. Partial controls never satisfy mandatory requirements.</summary>
    internal EnforcementReport Report
    {
        get
        {
            bool windows = OperatingSystem.IsWindows();
            bool active = verified && !stop.IsCancellationRequested;
            var configured = active ? ControlState.Configured : ControlState.Unknown;
            var partial = active ? ControlState.Partial : ControlState.Unknown;
            return new(approval.Review.Manifest.Id, approval.Review.Manifest.Version, approval.Review.Digest,
                windows ? "AppContainer / Job" : "Landlock / seccomp / cgroup v2", Status, generation, DateTimeOffset.UtcNow,
                [
                    new(Protection.Files,partial,windows ? "Profile storage and shared OS resources remain accessible." :
                        "Read-only runtime and package. Metadata visibility remains."),
                    new(Protection.Network,partial,windows ? "No network capabilities. Loopback and OS exceptions unqualified." :
                        "Direct socket creation filtered. Native isolation review pending."),
                    new(Protection.Devices,partial,"Host adapters require grants. Direct device isolation remains unqualified."),
                    new(Protection.Processes,partial,windows ? "One process per job. Same-user isolation unqualified." :
                        "64 tasks including monitor. Process creation filtered. Same-user isolation unqualified."),
                    new(Protection.Memory,configured,windows ? "256 MiB job commit" : "256 MiB memory.max"),
                    new(Protection.Cpu,configured,windows ? "20% hard job cap" : "50 ms per 100 ms"),
                    new(Protection.Storage,configured,$"{approval.StorageBytes} broker bytes, 128 keys. Temporary copies excluded."),
                    new(Protection.Channel,configured,"256 KiB frames, eight ordinary calls at a time in each direction.")
                ]);
        }
    }

    private void CheckRequirements()
    {
        var report = Report;
        foreach (var control in approval.Required)
            if (!report.Controls.Any(item => item.Control == control && item.State == ControlState.Configured))
                throw new InvalidOperationException($"Mandatory control unavailable or partial: {control}");
    }
}
