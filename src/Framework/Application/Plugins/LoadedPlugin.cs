namespace CodeLogic.Framework.Application.Plugins;

/// <summary>
/// Represents a plugin that has been loaded into the framework.
/// </summary>
public sealed class LoadedPlugin
{
    /// <summary>The plugin instance.</summary>
    public required IPlugin Instance { get; init; }
    /// <summary>The plugin's manifest metadata.</summary>
    public required PluginManifest Manifest { get; init; }
    /// <summary>The file path of the plugin assembly.</summary>
    public required string AssemblyPath { get; init; }
    /// <summary>The isolated assembly load context for this plugin.</summary>
    public required PluginLoadContext LoadContext { get; init; }
    /// <summary>
    /// Weak reference to the load context, for callers that want to check after unload whether it has been
    /// collected (drop every other reference to the plugin first). Not read by the framework.
    /// </summary>
    public WeakReference? WeakReference { get; init; }
    /// <summary>UTC timestamp when the plugin was loaded.</summary>
    public DateTime LoadedAt { get; init; } = DateTime.UtcNow;

    /// <summary>The plugin's runtime context, set after configuration.</summary>
    public PluginContext? Context { get; set; }
    /// <summary>The current lifecycle state of the plugin.</summary>
    public PluginState State { get; set; } = PluginState.Loaded;
    /// <summary>The exception that caused the plugin to fail, if any.</summary>
    public Exception? FailureException { get; set; }

    /// <summary>True for a plugin registered with <see cref="PluginManager.RegisterInProcessPluginAsync"/> (no own load context, never hot-reloaded).</summary>
    public bool IsInProcess { get; init; }

    /// <summary>
    /// True for a plugin loaded with <see cref="PluginManager.LoadSecureAsync"/>. It runs in its own process:
    /// <see cref="Instance"/> is a <see cref="Secure.SecurePlugin"/>, not the plugin's own class.
    /// </summary>
    public bool IsSecure { get; init; }
}
