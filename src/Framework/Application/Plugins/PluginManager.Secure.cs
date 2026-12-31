using CodeLogic.Core.Events;
using CodeLogic.Core.Logging;
using CodeLogic.Framework.Application.Plugins.Secure;

namespace CodeLogic.Framework.Application.Plugins;

public sealed partial class PluginManager
{
    // IDs of secure plugins that are starting. They aren't in _plugins yet, but the ID is taken.
    private readonly HashSet<string> _starting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Typed commands between the application, normal plugins and secure plugins. Plugins reach it through
    /// <see cref="PluginContext.Commands"/>.
    /// </summary>
    public PluginCommandRegistry Commands { get; } = new();

    /// <summary>
    /// Folder for the approved copies, storage and logs of secure plugins: <see cref="PluginOptions.SecureDirectory"/>, or
    /// <c>Plugins.Secure</c> next to <see cref="PluginsDirectory"/>.
    /// </summary>
    public string SecureDirectory => string.IsNullOrWhiteSpace(_options.SecureDirectory)
        ? Path.TrimEndingDirectorySeparator(PluginsDirectory) + ".Secure"
        : Path.GetFullPath(_options.SecureDirectory, AppContext.BaseDirectory);

    /// <summary>
    /// Loads a plugin you don't fully trust. It runs in its own process, limited by the operating system, and can only do
    /// what <paramref name="access"/> allows. After that it's managed like any other plugin.
    /// </summary>
    /// <param name="folder">Folder with plugin.json and the plugin's DLLs. It must be outside <see cref="PluginsDirectory"/>.</param>
    /// <param name="approve">Decides about this exact version, normally by comparing <see cref="PackageReview.Digest"/>.</param>
    /// <param name="access">Adds what the plugin may do. Nothing is allowed by default.</param>
    /// <param name="ct">Cancels the start.</param>
    /// <exception cref="UnauthorizedAccessException"><paramref name="approve"/> refused. The message has the digest.</exception>
    /// <remarks>Never falls back to normal loading: when the plugin can't be locked down, it isn't started.</remarks>
    public async Task<SecurePlugin> LoadSecureAsync(string folder, Func<PackageReview, bool> approve, Action<PluginAccess> access,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(approve);
        ArgumentNullException.ThrowIfNull(access);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfReentrant();

        var source = new SecureSource(Path.GetFullPath(folder), approve, access);
        string? id = null;
        SecurePlugin? plugin = null;
        try
        {
            var review = Review(source, source.Folder);
            lock (_starting)
            {
                if (IsIdTaken(review.Manifest.Id, secure: true) || !_starting.Add(review.Manifest.Id))
                    throw new InvalidOperationException($"Plugin '{review.Manifest.Id}' is already loaded.");
                id = review.Manifest.Id;
            }
            // Outside the lifecycle lock: a plugin that starts slowly doesn't hold up the others.
            plugin = await StartSecureAsync(source, source.Folder, review, ct).ConfigureAwait(false);
            var previousFlow = MarkFlow(await AcquireLifecycleAsync().ConfigureAwait(false));
            try { AddSecure(plugin); }
            finally { ExitLifecycle(previousFlow); }
        }
        catch (Exception ex)
        {
            if (plugin != null) await plugin.RevokeAsync().ConfigureAwait(false);
            ReportSecureFailure(id ?? Path.GetFileName(source.Folder), ex);
            throw;
        }
        finally
        {
            if (id != null) lock (_starting) _starting.Remove(id);
        }

        Console.WriteLine($"  + Secure plugin loaded: {plugin.Manifest.Name} v{plugin.Manifest.Version}");
        NotifyLoaded(plugin.Manifest.Id);
        return plugin;
    }

    private static PackageReview Review(SecureSource source, string folder)
    {
        var review = Packages.Inspect(folder);
        return source.Approve(review) ? review : throw new UnauthorizedAccessException(
            $"'{review.Manifest.Id}' {review.Manifest.Version} isn't approved. Digest: {review.Digest}");
    }

    private async Task<SecurePlugin> StartSecureAsync(SecureSource source, string folder, PackageReview review, CancellationToken ct)
    {
        var access = new PluginAccess(Commands);
        source.Access(access);
        string id = review.Manifest.Id;
        string logs = Path.Combine(SecureDirectory, "logs", Packages.Folder(id));
        Directory.CreateDirectory(logs);
        var logger = new Logger(id.ToUpperInvariant(), logs, _loggingOptions.GlobalLevel, _loggingOptions);
        var instance = new SandboxInstance(Commands,
            new(SecureDirectory, PluginsDirectory, _options.DotnetPath) { TrustedPublisher = _options.TrustedPublisher },
            access.Build(review, message => logger.Info(message)), failure => ReportSecureFailure(id, failure));
        await instance.StartAsync(folder, ct).ConfigureAwait(false);
        var plugin = new SecurePlugin(instance, source, access.IsCritical);
        try { plugin.Connect(access.Offers); }
        catch
        {
            await plugin.RevokeAsync().ConfigureAwait(false);
            throw;
        }
        return plugin;
    }

    private void AddSecure(SecurePlugin plugin)
    {
        if (IsIdTaken(plugin.Manifest.Id, secure: true))
            throw new InvalidOperationException($"Plugin '{plugin.Manifest.Id}' is already loaded.");
        var context = PluginLoadContext.CreateInProcess(plugin.Manifest.Id);
        _plugins[plugin.Manifest.Id] = new LoadedPlugin
        {
            Instance      = plugin,
            Manifest      = plugin.Manifest,
            AssemblyPath  = Path.Combine(plugin.Source.Folder, plugin.Review.Manifest.Assembly),
            LoadContext   = context,
            WeakReference = new WeakReference(context),
            State         = PluginState.Started,
            IsSecure      = true
        };
    }

    // Secure plugins keep files under their ID, so theirs must be unique without looking at upper and lower case.
    private bool IsIdTaken(string id, bool secure) => _plugins.ContainsKey(id) ||
        _plugins.Values.Any(p => (secure || p.IsSecure) && string.Equals(p.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));

    private bool IsSecureStarting(string id)
    {
        lock (_starting) return _starting.Contains(id);
    }

    /// <summary>
    /// Replaces a secure plugin with what is in its folder now. The new version needs approval while the old one still runs.
    /// When it doesn't start, the old version is started again. The caller holds the lifecycle lock.
    /// </summary>
    private async Task<(LoadedPlugin Unloaded, string LoadedId, Exception? Failure)> ReloadSecureCoreAsync(SecurePlugin old)
    {
        var review = Review(old.Source, old.Source.Folder);
        if (!string.Equals(review.Manifest.Id, old.Manifest.Id, StringComparison.Ordinal))
            throw new InvalidOperationException($"The folder now contains '{review.Manifest.Id}' instead of '{old.Manifest.Id}'.");

        var unloaded = await UnloadCoreAsync(old.Manifest.Id).ConfigureAwait(false);
        SecurePlugin plugin;
        Exception? failure = null;
        try { plugin = await StartSecureAsync(old.Source, old.Source.Folder, review, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex)
        {
            ReportSecureFailure(old.Manifest.Id, ex);
            plugin = await StartSecureAsync(old.Source, old.Snapshot!, Review(old.Source, old.Snapshot!), CancellationToken.None).ConfigureAwait(false);
            failure = new InvalidOperationException($"The new version of '{old.Manifest.Id}' didn't start. Version {old.Manifest.Version} is running again.", ex);
        }
        AddSecure(plugin);
        return (unloaded!, plugin.Manifest.Id, failure);
    }

    private void ReportSecureFailure(string id, Exception failure)
    {
        _eventBus.Publish(new PluginFailedEvent(id, id, failure));
        RaiseError(id, failure);
        try { Console.Error.WriteLine($"  x Secure plugin '{id}': {failure.Message}"); }
        catch (IOException) { /* no console */ }
    }
}
