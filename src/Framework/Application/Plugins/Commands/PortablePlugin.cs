using CodeLogic.Framework.Libraries;

namespace CodeLogic.Framework.Application.Plugins;

/// <summary>Services scoped to a single portable plugin instance.</summary>
public interface IPluginServices
{
    /// <summary>Registers and calls commands for this instance. The adapter owns the session.</summary>
    PluginSession Commands { get; }
}

/// <summary>Plugin logic that receives scoped services without depending on the host's runtime context.</summary>
public abstract class PortablePlugin : IDisposable
{
    /// <summary>Identity and version used by the existing plugin manager.</summary>
    public abstract PluginManifest Manifest { get; }

    /// <summary>Configure this instance before initialization.</summary>
    protected internal virtual Task ConfigureAsync(IPluginServices services, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Prepare resources before starting.</summary>
    protected internal virtual Task InitializeAsync(IPluginServices services, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Register commands and start background work.</summary>
    protected internal virtual Task StartAsync(IPluginServices services, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Report current health.</summary>
    protected internal virtual Task<HealthStatus> HealthCheckAsync(CancellationToken cancellationToken) =>
        Task.FromResult(HealthStatus.Healthy());

    /// <summary>Stop background work and complete asynchronous cleanup, including after a partial start.</summary>
    protected internal virtual Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Release resources, including after configuration or initialization failure.</summary>
    public virtual void Dispose() => GC.SuppressFinalize(this);
}

/// <summary>Runs a portable implementation as trusted code under the standard plugin manager.</summary>
/// <typeparam name="T">The portable plugin implementation.</typeparam>
public class InProcessPlugin<T> : IPlugin where T : PortablePlugin, new()
{
    private sealed record Services(PluginSession Commands) : IPluginServices;

    private readonly T _plugin = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Services? _services;
    private bool _disposed;

    /// <inheritdoc />
    public PluginManifest Manifest => _plugin.Manifest;

    /// <inheritdoc />
    public PluginState State { get; private set; } = PluginState.Loaded;

    /// <inheritdoc />
    public async Task OnConfigureAsync(PluginContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State != PluginState.Loaded || _services is not null)
            throw new InvalidOperationException("The adapter has already been configured.");
        _services = new Services(context.Commands
            ?? throw new InvalidOperationException("Portable plugins must be loaded by PluginManager."));
        await _plugin.ConfigureAsync(_services, _lifetime.Token).ConfigureAwait(false);
        State = PluginState.Configured;
    }

    /// <inheritdoc />
    public async Task OnInitializeAsync(PluginContext context)
    {
        await _plugin.InitializeAsync(RequireServices(PluginState.Configured), _lifetime.Token).ConfigureAwait(false);
        State = PluginState.Initialized;
    }

    /// <inheritdoc />
    public async Task OnStartAsync(PluginContext context)
    {
        await _plugin.StartAsync(RequireServices(PluginState.Initialized), _lifetime.Token).ConfigureAwait(false);
        State = PluginState.Started;
    }

    private IPluginServices RequireServices(PluginState expected) =>
        State == expected && _services is not null
            ? _services
            : throw new InvalidOperationException($"Expected plugin state {expected}.");

    /// <inheritdoc />
    public Task<HealthStatus> HealthCheckAsync() => _plugin.HealthCheckAsync(_lifetime.Token);

    /// <inheritdoc />
    public async Task OnUnloadAsync()
    {
        try { await _lifetime.CancelAsync().ConfigureAwait(false); }
        finally { await _plugin.StopAsync(CancellationToken.None).ConfigureAwait(false); }
        State = PluginState.Stopped;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        GC.SuppressFinalize(this);
        try { _lifetime.Cancel(); }
        finally
        {
            _lifetime.Dispose();
            _plugin.Dispose();
        }
    }
}
