using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>A trusted host action. Return only data authorized for the plugin. Never return credentials or device handles.</summary>
public sealed record HostAdapter(string Operation, string Permission, string Resource,
    Func<PluginCaller, JsonElement, CancellationToken, Task<JsonElement>> Invoke)
{
    /// <summary>Bind a secret reference to a single host operation. The host resolves a fresh credential lease for
    /// every call and returns only a typed, sanitized result. The lease is disposed before the response is sent.</summary>
    public static HostAdapter Credential<TLease, TRequest, TResult>(string action, string permission, string alias,
        Func<CancellationToken, Task<TLease>> acquire,
        Func<TLease, PluginCaller, TRequest, CancellationToken, Task<TResult>> execute) where TLease : IAsyncDisposable
        => new("credential:" + action, permission, alias, async (caller, input, ct) =>
        {
            var request = input.Deserialize<TRequest>() ?? throw new InvalidDataException();
            await using var lease = await acquire(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return JsonSerializer.SerializeToElement(await execute(lease, caller, request, ct).ConfigureAwait(false));
        });

    /// <summary>Bind a fixed device and operation to an application-owned driver. Serialize access to this binding.</summary>
    public static HostAdapter Device<TRequest, TResult>(string action, string permission, string device,
        Func<PluginCaller, TRequest, CancellationToken, Task<TResult>> execute)
    {
        var access = new SemaphoreSlim(1, 1);
        return new("device:" + action, permission, device, async (caller, input, ct) =>
        {
            var request = input.Deserialize<TRequest>() ?? throw new InvalidDataException();
            await access.WaitAsync(ct).ConfigureAwait(false);
            try { return JsonSerializer.SerializeToElement(await execute(caller, request, ct).ConfigureAwait(false)); }
            finally { access.Release(); }
        });
    }
}

/// <summary>One exact HTTPS destination and verb. A literal private address requires explicit local access.</summary>
internal sealed record HttpRule(string Host, string Method, int Port = 443, bool Local = false)
{
    /// <summary>How plugin.json asks for this.</summary>
    [JsonIgnore]
    public string Request => Method == "GET" && Port == 443 ? "https:" + Host : $"https:{Method}:{Host}:{Port}";
}

/// <summary>Detached DER ECDSA signature of the reviewed SHA-256 digest, encoded in base64.</summary>
public sealed record PublisherProof(string KeyId, string Signature);

internal sealed partial record Approval
{
    /// <summary>Detached publisher proof validated when the host configures a pinned trust store.</summary>
    public PublisherProof? Publisher { get; init; }

    /// <summary>Refuse startup unless every listed control can be fully configured.</summary>
    public Protection[] Required { get; init; } = [];

    /// <summary>Approved web requests.</summary>
    public HttpRule[] HttpRules { get; init; } = [];

    /// <summary>Host-only device and credential bindings. Reattach after deserializing policy.</summary>
    [JsonIgnore]
    public HostAdapter[] Adapters { get; init; } = [];

    internal Approval Freeze() => this with
    {
        Review = Review with { Manifest = Review.Manifest with { Requests = [.. Review.Manifest.Requests] } },
        Required = [.. Required],
        Adapters = [.. Adapters],
        Commands = [.. Commands],
        HttpRules = [.. HttpRules]
    };
}

internal sealed record AdapterRequest(string Action, string Resource, JsonElement Value);
internal sealed record TopicMessage(string Topic, JsonElement Value);

public partial interface ISandboxServices
{
    /// <summary>Publish to authorized host listeners registered for JsonElement.</summary>
    Task<int> PublishAsync<T>(string topic, T value, CancellationToken ct = default);
    /// <summary>Receive authorized host publications. Dispose the returned subscription to stop listening.</summary>
    IDisposable Subscribe<T>(string topic, Func<T, CancellationToken, Task> receive);
    /// <summary>Invoke an approved device operation through the host.</summary>
    Task<JsonElement> DeviceAsync(string device, string action, JsonElement input, CancellationToken ct = default);
    /// <summary>Ask the host to perform a credential-bound operation without exporting secret material.</summary>
    Task<JsonElement> UseCredentialAsync(string alias, string action, JsonElement input, CancellationToken ct = default);
}

internal sealed partial class Services
{
    public async Task<int> PublishAsync<T>(string topic, T value, CancellationToken ct = default) =>
        (await channel.CallAsync("event", new TopicMessage(topic, JsonSerializer.SerializeToElement(value)), ct)).OrThrow().GetInt32();

    public IDisposable Subscribe<T>(string topic, Func<T, CancellationToken, Task> receive) =>
        Commands.Subscribe<JsonElement>(topic, (_, value, ct) => receive(value.Deserialize<T>()!, ct));

    public async Task<JsonElement> DeviceAsync(string device, string action, JsonElement input, CancellationToken ct = default) =>
        (await channel.CallAsync("device", new AdapterRequest(action, device, input), ct)).OrThrow();

    public async Task<JsonElement> UseCredentialAsync(string alias, string action, JsonElement input, CancellationToken ct = default) =>
        (await channel.CallAsync("credential", new AdapterRequest(action, alias, input), ct)).OrThrow();
}
