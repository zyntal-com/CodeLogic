namespace CodeLogic.Framework.Application.Plugins;

/// <summary>A versioned operation shared by its handler and callers.</summary>
public sealed record Command<TRequest, TResult>(string Name);

/// <summary>Origin assigned by the library. IDs are descriptive, not bearer credentials.</summary>
public sealed record PluginCaller(string Id, bool IsRestricted, bool IsHost = false);

/// <summary>Input to an application-defined permission check.</summary>
public sealed record PermissionCheck(PluginCaller Caller, string Operation, string Permission, string Resource);

/// <summary>Stable failure codes for routing and dispatch.</summary>
public static class PluginErrors
{
    /// <summary>No applicable exposure, rule or grant.</summary>
    public const string Denied = "plugin.permission_denied";
    /// <summary>Missing endpoint, closed session or cancelled invocation.</summary>
    public const string Unavailable = "plugin.unavailable";
    /// <summary>The handler failed unexpectedly.</summary>
    public const string Failed = "plugin.handler_failed";
}

/// <summary>
/// Typed commands between the application and its plugins. Every <see cref="PluginManager"/> has one
/// (<see cref="PluginManager.Commands"/>); a plugin gets its own session as <see cref="PluginContext.Commands"/>.
/// </summary>
public sealed class PluginCommandRegistry : IDisposable
{
    internal readonly Lock Gate = new();
    internal readonly Dictionary<string, Registration> Commands = new(StringComparer.Ordinal);
    internal readonly List<Registration> Subscriptions = [];
    private readonly Dictionary<string, Func<PermissionCheck, CancellationToken, Task<bool>>> rules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginSession> sessions = new(StringComparer.Ordinal);
    private bool stopped;

    /// <summary>Create an independent registry with its own host endpoint.</summary>
    public PluginCommandRegistry() => Host = Open(new("host", false, true));

    /// <summary>Application endpoint.</summary>
    public PluginSession Host { get; }

    /// <summary>Open a trusted session for a plugin. Dispose it when the plugin unloads.</summary>
    public PluginSession OpenTrusted(string pluginId) => Open(new(pluginId, false));

    /// <summary>Open a restricted session for a host-selected identity. No access is granted initially.</summary>
    internal PluginSession OpenRestricted(string id) => Open(new(id, true));

    private PluginSession Open(PluginCaller caller)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caller.Id);
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            if (sessions.ContainsKey(caller.Id)) throw new InvalidOperationException("The caller ID is already registered.");
            return sessions[caller.Id] = new(this, caller);
        }
    }

    /// <summary>Define a named permission and an optional additional rule. Exceptions deny access.</summary>
    public void Define(string permission, Func<PermissionCheck, CancellationToken, Task<bool>>? rule = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            rules.Add(permission, rule ?? ((_, _) => Task.FromResult(true)));
        }
    }

    /// <summary>Grant a session one exact operation, permission and resource until the returned lease is disposed.</summary>
    internal IDisposable Grant(PluginSession session, string operation, string permission, string resource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        lock (Gate)
        {
            if (!sessions.ContainsValue(session) || !session.Caller.IsRestricted || !(rules.ContainsKey(permission) || IsEvent(permission)))
                throw new InvalidOperationException("Expected a live restricted session and a defined permission.");
            var key = (operation, permission, resource);
            var lease = new Lease(() => { lock (Gate) session.Grants.Remove(key); });
            session.Grants.Add(key, lease);
            return lease;
        }
    }

    internal async Task<bool> Allowed(PluginSession session, string operation, string permission, string resource, CancellationToken ct)
    {
        var key = (operation, permission, resource);
        Func<PermissionCheck, CancellationToken, Task<bool>>? rule;
        Lease? lease;
        lock (Gate)
        {
            if (session.Closed || !session.Grants.TryGetValue(key, out lease)) return false;
            if (!rules.TryGetValue(permission, out rule))
            {
                if (!IsEvent(permission)) return false;
                rule = (_, _) => Task.FromResult(true);
            }
        }
        try
        {
            if (!await rule(new(session.Caller, operation, permission, resource), ct).WaitAsync(ct).ConfigureAwait(false)) return false;
        }
        catch (Exception) { return false; }
        lock (Gate) return !ct.IsCancellationRequested && session.Grants.GetValueOrDefault(key) == lease;
    }

    // Event permissions exist without being defined. Defining one adds a rule to it.
    private static bool IsEvent(string permission) => permission is "events.publish" or "events.subscribe";

    /// <summary>The permission an exposed command requires, or null when secure plugins can't call it.</summary>
    internal string? PermissionFor(string command)
    {
        lock (Gate) return Commands.GetValueOrDefault(command)?.Exposure;
    }

    internal void Close(PluginSession session)
    {
        lock (Gate)
        {
            if (session.Closed) return;
            session.Closed = true;
            sessions.Remove(session.Caller.Id);
            session.Grants.Clear();
            foreach (var entry in Commands.Values.Where(r => r.Owner == session).ToArray()) Commands.Remove(entry.Name);
            Subscriptions.RemoveAll(r => r.Owner == session);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (Gate)
        {
            stopped = true;
            foreach (var session in sessions.Values.ToArray()) Close(session);
            rules.Clear();
        }
    }
}

internal sealed class Lease(Action release) : IDisposable
{
    private Action? remove = release;
    public void Dispose() => Interlocked.Exchange(ref remove, null)?.Invoke();
}

internal abstract class Registration(PluginSession owner, string name)
{
    internal PluginSession Owner => owner;
    internal string Name => name;
    internal virtual string? Exposure => null;
}

