using System.Net;
using System.Text.Json;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>
/// What the application allows a secure plugin to do. Everything is denied until it's added here, and the plugin
/// must also ask for it in plugin.json.
/// </summary>
public sealed class PluginAccess
{
    private readonly PluginCommandRegistry registry;
    private readonly List<CommandGrant> commands = [];
    private readonly List<HttpRule> web = [];
    private readonly List<HostAdapter> adapters = [];
    private readonly List<Protection> required = [];
    private int storage;
    private string settings = "{}";
    private PublisherProof? publisher;
    private Action<SandboxAudit>? audit;

    internal PluginAccess(PluginCommandRegistry registry) => this.registry = registry;

    internal List<Func<SecurePlugin, IDisposable>> Offers { get; } = [];
    internal bool IsCritical { get; private set; }

    /// <summary>Allow HTTPS requests to one public host. The application makes the request and checks the address. GET when no method is given.</summary>
    public PluginAccess Internet(string host, params string[] methods) => Web(host, 443, false, methods);

    /// <summary>Allow HTTPS requests to one device on the local network, by its private IPv4 address.</summary>
    public PluginAccess LocalDevice(string address, int port = 443, params string[] methods)
    {
        if (!IPAddress.TryParse(address, out _)) throw new ArgumentException("Use the IPv4 address of the device.", nameof(address));
        return Web(address, port, true, methods);
    }

    private PluginAccess Web(string host, int port, bool local, string[] methods)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        foreach (var method in methods.Length == 0 ? ["GET"] : methods) web.Add(new(host.ToLowerInvariant(), method.ToUpperInvariant(), port, local));
        return this;
    }

    /// <summary>Allow private storage, up to 16 MB.</summary>
    public PluginAccess Storage(int megabytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(megabytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(megabytes, 16);
        storage = megabytes * 1024 * 1024;
        return this;
    }

    /// <summary>Allow calls to a command for these exact resources. The command must already be exposed.</summary>
    public PluginAccess Call<TRequest, TResult>(Command<TRequest, TResult> command, params string[] resources)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (resources.Length == 0) throw new ArgumentException("Name at least one resource.", nameof(resources));
        var permission = registry.PermissionFor(command.Name)
            ?? throw new InvalidOperationException($"No command '{command.Name}' is open to secure plugins. Register it with Expose first.");
        commands.AddRange(resources.Select(resource => new CommandGrant(command.Name, permission, resource)));
        return this;
    }

    /// <summary>Make a command of this plugin available to the application and to normal plugins through <see cref="PluginManager.Commands"/>.</summary>
    public PluginAccess Offer<TRequest, TResult>(Command<TRequest, TResult> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        Offers.Add(plugin => registry.Host.Handle(command, (_, request, ct) => plugin.CallAsync(command, request, ct)));
        return this;
    }

    /// <summary>Allow publishing on these topics.</summary>
    public PluginAccess Publish(params string[] topics) => Event("events.publish", topics);

    /// <summary>Allow listening to these topics.</summary>
    public PluginAccess Listen(params string[] topics) => Event("events.subscribe", topics);

    private PluginAccess Event(string operation, string[] topics)
    {
        commands.AddRange(topics.Select(topic => new CommandGrant(operation, operation, topic)));
        return this;
    }

    /// <summary>Allow one action on a device or with a secret, performed by the application. Define its permission first.</summary>
    public PluginAccess Use(HostAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        adapters.Add(adapter);
        commands.Add(new(adapter.Operation, adapter.Permission, adapter.Resource));
        return this;
    }

    /// <summary>Settings the plugin can read in full. Don't put secrets here.</summary>
    public PluginAccess Settings<T>(T value)
    {
        settings = JsonSerializer.Serialize(value);
        return this;
    }

    /// <summary>Refuse to start unless these protections are fully in place.</summary>
    public PluginAccess Require(params Protection[] protections)
    {
        required.AddRange(protections);
        return this;
    }

    /// <summary>The publisher's signature, checked when <see cref="PluginOptions.TrustedPublisher"/> is set.</summary>
    public PluginAccess SignedBy(PublisherProof proof)
    {
        publisher = proof;
        return this;
    }

    /// <summary>Hear about every call the plugin makes. Must return quickly.</summary>
    public PluginAccess Audit(Action<SandboxAudit> observer)
    {
        audit += observer;
        return this;
    }

    /// <summary>Report the application as unhealthy when this plugin is. Off by default.</summary>
    public PluginAccess Critical()
    {
        IsCritical = true;
        return this;
    }

    internal Approval Build(PackageReview review, Action<string> log) => new(review, [.. commands.Distinct()], storage, settings, log, audit)
    {
        HttpRules = [.. web.Distinct()],
        Adapters = [.. adapters],
        Required = [.. required],
        Publisher = publisher
    };
}
