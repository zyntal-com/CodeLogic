using System.Text.Json;
using CodeLogic.Core.Results;

namespace CodeLogic.Framework.Application.Plugins;

/// <summary>One instance's command handlers, subscriptions and calls. Dispose to unregister them together.</summary>
public sealed class PluginSession : IDisposable
{
    private readonly PluginCommandRegistry library;
    internal bool Closed { get; set; }
    internal Dictionary<(string, string, string), Lease> Grants { get; } = [];

    internal PluginSession(PluginCommandRegistry library, PluginCaller caller)
    {
        this.library = library;
        Caller = caller;
    }

    /// <summary>Identity attached to calls by this endpoint.</summary>
    public PluginCaller Caller { get; }

    internal Task<bool> CheckAsync(string operation, string permission, string resource, CancellationToken ct) =>
        library.Allowed(this, operation, permission, resource, ct);

    private interface IJsonHandler
    {
        string? Exposure { get; }
        Task<Result<JsonElement>> Dispatch(PluginSession caller, JsonElement value, CancellationToken ct);
    }

    // Only the registered handler chooses the CLR type. Never accept type names from a worker.
    internal Task<Result<JsonElement>> DispatchAsync(string name, JsonElement payload, CancellationToken ct)
    {
        IJsonHandler? handler;
        lock (library.Gate)
        {
            handler = library.Commands.GetValueOrDefault(name) as IJsonHandler;
            if (Closed || handler == null || (Caller.IsRestricted &&
                (handler.Exposure == null || !Grants.Keys.Any(g => g.Item1 == name && g.Item2 == handler.Exposure))))
                return Task.FromResult(Result<JsonElement>.Failure(Denied));
        }
        return handler.Dispatch(this, payload, ct);
    }

    private sealed class Handler<TRequest, TResult>(PluginSession owner, string name,
        Func<PluginCaller, TRequest, CancellationToken, Task<Result<TResult>>> invoke,
        string? permission, Func<TRequest, CancellationToken, Task<string>>? resolve) : Registration(owner, name), IJsonHandler
    {
        internal readonly Func<PluginCaller, TRequest, CancellationToken, Task<Result<TResult>>> Invoke = invoke;
        internal override string? Exposure => Permission;
        string? IJsonHandler.Exposure => Permission;
        public async Task<Result<JsonElement>> Dispatch(PluginSession caller, JsonElement value, CancellationToken ct)
        {
            var request = value.Deserialize<TRequest>();
            if (request is null) return Denied;
            var result = await caller.CallProviderAsync(Owner.Caller.Id, new Command<TRequest, TResult>(Name), request, ct).ConfigureAwait(false);
            if (result.IsFailure) return result.Error ?? Failed;
            return JsonSerializer.SerializeToElement(result.ValueOrThrow());
        }

        internal readonly string? Permission = permission;
        internal readonly Func<TRequest, CancellationToken, Task<string>>? Resolve = resolve;
    }

    /// <summary>Register a typed operation callable by trusted code only.</summary>
    public IDisposable Handle<TRequest, TResult>(Command<TRequest, TResult> command, Func<PluginCaller, TRequest, CancellationToken, Task<Result<TResult>>> handler)
        => Register(command, handler, null, null);

    /// <summary>Allow restricted callers with a matching grant to invoke a trusted handler.</summary>
    public IDisposable Expose<TRequest, TResult>(Command<TRequest, TResult> command, string permission, Func<TRequest, CancellationToken, Task<string>> resource,
        Func<PluginCaller, TRequest, CancellationToken, Task<Result<TResult>>> handler)
    {
        if (Caller.IsRestricted) throw new InvalidOperationException("Restricted callers cannot expose commands.");
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        ArgumentNullException.ThrowIfNull(resource);
        return Register(command, handler, permission, resource);
    }

    private IDisposable Register<TRequest, TResult>(Command<TRequest, TResult> command, Func<PluginCaller, TRequest, CancellationToken, Task<Result<TResult>>> handler,
        string? permission, Func<TRequest, CancellationToken, Task<string>>? resource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.Name);
        if (command.Name is "events.publish" or "events.subscribe")
            throw new ArgumentException("Reserved event operation.", nameof(command));
        ArgumentNullException.ThrowIfNull(handler);
        var entry = new Handler<TRequest, TResult>(this, command.Name, handler, permission, resource);
        lock (library.Gate)
        {
            ObjectDisposedException.ThrowIf(Closed, this);
            library.Commands.Add(command.Name, entry);
        }
        return new Lease(() =>
        {
            lock (library.Gate)
                if (library.Commands.GetValueOrDefault(command.Name) == entry) library.Commands.Remove(command.Name);
        });
    }

    private static Error Denied => Error.Unauthorized(PluginErrors.Denied, "Access denied.");
    private static Error Unavailable => Error.Unavailable(PluginErrors.Unavailable, "Operation unavailable.");
    private static Error Failed => Error.Internal(PluginErrors.Failed, "Handler failed.");

    /// <summary>Call a command, whoever answers it. Pass a token with a deadline for work that can take long.</summary>
    public Task<Result<TResult>> CallAsync<TRequest, TResult>(Command<TRequest, TResult> command, TRequest request,
        CancellationToken cancellationToken = default) => InvokeAsync(null, command, request, cancellationToken);

    /// <summary>Call a command only if this plugin answers it.</summary>
    public Task<Result<TResult>> CallProviderAsync<TRequest, TResult>(string providerId, Command<TRequest, TResult> command, TRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        return InvokeAsync(providerId, command, request, cancellationToken);
    }

    private async Task<Result<TResult>> InvokeAsync<TRequest, TResult>(string? providerId, Command<TRequest, TResult> command, TRequest request,
        CancellationToken cancellationToken)
    {
        Handler<TRequest, TResult> entry;
        lock (library.Gate)
        {
            if (Closed || cancellationToken.IsCancellationRequested) return Unavailable;
            if (library.Commands.GetValueOrDefault(command.Name) is not Handler<TRequest, TResult> current ||
                (providerId != null && current.Owner.Caller.Id != providerId))
                return Caller.IsRestricted ? Denied : Unavailable;
            // Reject ungranted operations before running application resource lookups.
            if (Caller.IsRestricted && !Grants.Keys.Any(key => key.Item1 == command.Name && key.Item2 == current.Permission))
                return Denied;
            entry = current;
        }
        if (Caller.IsRestricted)
        {
            if (entry.Resolve == null || entry.Permission == null) return Denied;
            try
            {
                var resource = await entry.Resolve(request, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!await library.Allowed(this, command.Name, entry.Permission, resource, cancellationToken).ConfigureAwait(false))
                    return cancellationToken.IsCancellationRequested ? Unavailable : Denied;
            }
            catch (Exception) { return cancellationToken.IsCancellationRequested ? Unavailable : Denied; }
        }
        lock (library.Gate)
            if (Closed || library.Commands.GetValueOrDefault(command.Name) != entry || cancellationToken.IsCancellationRequested)
                return Unavailable;
        try
        {
            return await entry.Invoke(Caller, request, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return Unavailable; }
        catch (Exception) { return Failed; }
    }

    private sealed class Listener<T>(PluginSession owner, string topic, Func<PluginCaller, T, CancellationToken, Task> receive)
        : Registration(owner, topic)
    {
        internal readonly Func<PluginCaller, T, CancellationToken, Task> Receive = receive;
    }

    /// <summary>Register a topic listener. Restricted delivery requires events.subscribe on that topic.</summary>
    public IDisposable Subscribe<T>(string topic, Func<PluginCaller, T, CancellationToken, Task> receive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(receive);
        var listener = new Listener<T>(this, topic, receive);
        lock (library.Gate)
        {
            ObjectDisposedException.ThrowIf(Closed, this);
            library.Subscriptions.Add(listener);
        }
        return new Lease(() => { lock (library.Gate) library.Subscriptions.Remove(listener); });
    }

    /// <summary>Deliver a typed message sequentially. Restricted publication requires events.publish on that topic.</summary>
    public async Task<Result<int>> PublishAsync<T>(string topic, T message, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        if (cancellationToken.IsCancellationRequested) return Unavailable;
        if (Caller.IsRestricted && !await library.Allowed(this, "events.publish", "events.publish", topic, cancellationToken).ConfigureAwait(false))
            return Denied;
        Listener<T>[] listeners;
        lock (library.Gate)
        {
            if (Closed) return Unavailable;
            listeners = [.. library.Subscriptions.OfType<Listener<T>>().Where(l => l.Name == topic)];
        }
        int count = 0;
        foreach (var listener in listeners)
        {
            if (listener.Owner.Caller.IsRestricted && (Caller.IsRestricted ||
                !await library.Allowed(listener.Owner, "events.subscribe", "events.subscribe", topic, cancellationToken).ConfigureAwait(false)))
                continue;
            lock (library.Gate)
            {
                if (Closed || cancellationToken.IsCancellationRequested) return Unavailable;
                if (!library.Subscriptions.Contains(listener)) continue;
            }
            try
            {
                await listener.Receive(Caller, message, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
                count++;
            }
            catch (OperationCanceledException) { return Unavailable; }
            catch (Exception) { return Failed; }
        }
        return count;
    }

    /// <inheritdoc/>
    public void Dispose() => library.Close(this);
}
