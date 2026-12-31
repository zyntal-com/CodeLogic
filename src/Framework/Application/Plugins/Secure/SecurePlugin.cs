using CodeLogic.Core.Results;
using CodeLogic.Framework.Libraries;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>
/// A plugin running in its own locked-down process, as the application sees it. None of the plugin's code runs here:
/// talk to it with commands. Load one with <see cref="PluginManager.LoadSecureAsync"/>.
/// </summary>
public sealed class SecurePlugin : IPlugin
{
    private readonly SandboxInstance instance;
    private readonly bool critical;
    private readonly List<IDisposable> offers = [];

    internal SecurePlugin(SandboxInstance instance, SecureSource source, bool critical)
    {
        this.instance = instance;
        this.critical = critical;
        Source = source;
        var package = instance.Review.Manifest;
        Manifest = new() { Id = package.Id, Name = package.Name ?? package.Id, Version = package.Version };
    }

    internal SecureSource Source { get; }
    internal string? Snapshot => instance.Snapshot;

    /// <inheritdoc/>
    public PluginManifest Manifest { get; }

    /// <inheritdoc/>
    public PluginState State => Status switch
    {
        SecurePluginStatus.Starting => PluginState.Loaded,
        SecurePluginStatus.Running or SecurePluginStatus.Restarting => PluginState.Started,
        SecurePluginStatus.Quarantined => PluginState.Failed,
        _ => PluginState.Stopped
    };

    /// <summary>What the plugin is doing now.</summary>
    public SecurePluginStatus Status => instance.Status;

    /// <summary>The exact version that was approved.</summary>
    public PackageReview Review => instance.Review;

    /// <summary>Which protections are in place on this computer, and where they have gaps.</summary>
    public EnforcementReport Report => instance.Report;

    /// <summary>Call a command of the plugin. Cancelling gives up on this call only.</summary>
    public Task<Result<TResult>> CallAsync<TRequest, TResult>(Command<TRequest, TResult> command, TRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return instance.CallAsync(command, request, ct);
    }

    /// <summary>Copy a stream the plugin offers. Discard what was written when it fails.</summary>
    public Task<Result<long>> DownloadAsync(string name, object metadata, Stream destination, long limit, CancellationToken ct = default) =>
        instance.DownloadAsync(name, metadata, destination, limit, ct);

    /// <summary>Send a stream to the plugin.</summary>
    public Task<Result<long>> UploadAsync(string name, object metadata, Stream source, long limit, CancellationToken ct = default) =>
        instance.UploadAsync(name, metadata, source, limit, ct);

    /// <summary>Withdraw all access and stop the worker now. The plugin stays listed until it's unloaded.</summary>
    public async Task RevokeAsync()
    {
        foreach (var offer in offers) offer.Dispose();
        await instance.StopAsync().ConfigureAwait(false);
    }

    internal void Connect(IEnumerable<Func<SecurePlugin, IDisposable>> commands)
    {
        foreach (var command in commands) offers.Add(command(this));
    }

    /// <summary>Answers from the last check, so a stuck plugin can't delay the application's health report.</summary>
    public Task<HealthStatus> HealthCheckAsync()
    {
        string message = instance.Status == SecurePluginStatus.Running && instance.Health is { } health
            ? $"{health.Level}: {health.Message}"
            : instance.LastFailure is { } failure ? $"{instance.Status}: {failure.Message}" : instance.Status.ToString();
        bool good = instance.Status == SecurePluginStatus.Running && instance.Health?.Level == "Healthy";
        return Task.FromResult(good || !critical ? HealthStatus.Healthy(message) : HealthStatus.Unhealthy(message));
    }

    /// <inheritdoc/>
    public Task OnUnloadAsync() => RevokeAsync();

    // The plugin's own lifecycle runs inside the worker.
    Task IPlugin.OnConfigureAsync(PluginContext context) => Task.CompletedTask;
    Task IPlugin.OnInitializeAsync(PluginContext context) => Task.CompletedTask;
    Task IPlugin.OnStartAsync(PluginContext context) => Task.CompletedTask;

    /// <inheritdoc/>
    public void Dispose() { }
}

/// <summary>Where a secure plugin came from and how the application decides about it, for reloading.</summary>
internal sealed record SecureSource(string Folder, Func<PackageReview, bool> Approve, Action<PluginAccess> Access);
