using System.Reflection;
using System.Text.Json;
using CodeLogic.Core.Results;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>Worker-local commands and explicit host capabilities. Calls may be denied at any time.</summary>
public partial interface ISandboxServices : IPluginServices
{
    /// <summary>Invoke an exposed host command under this worker's grants.</summary>
    Task<Result<TResult>> CallHostAsync<TRequest, TResult>(Command<TRequest, TResult> command, TRequest request, CancellationToken ct);
    /// <summary>Read a quota-controlled private text item.</summary>
    Task<string> ReadAsync(string name, CancellationToken ct);
    /// <summary>Replace a private text item.</summary>
    Task WriteAsync(string name, string value, CancellationToken ct);
    /// <summary>Worker-owned HTTP client for explicitly approved HTTPS methods. Only selected content headers are forwarded.</summary>
    HttpClient Http { get; }
    /// <summary>Fetch bounded text from an approved HTTPS origin.</summary>
    Task<string> GetAsync(string url, CancellationToken ct);
    /// <summary>Get host-supplied settings.</summary>
    Task<string> SettingsAsync(CancellationToken ct);
    /// <summary>Inspect this instance's configured grants.</summary>
    Task<JsonElement> PermissionsAsync(CancellationToken ct);
    /// <summary>Submit a bounded single-line log entry.</summary>
    Task LogAsync(string message, CancellationToken ct);
}

internal sealed class RemoteHttp(Channel channel) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Headers.Any()) throw new NotSupportedException("Request headers are not forwarded.");
        byte[]? body = null;
        if (request.Content != null)
        {
            await request.Content.LoadIntoBufferAsync(65536, ct);
            body = await request.Content.ReadAsByteArrayAsync(ct);
        }
        var query = new HttpQuery(request.RequestUri!.AbsoluteUri, request.Method.Method, body,
            request.Content?.Headers.ContentType?.MediaType);
        var response = (await channel.CallAsync("http", query, ct)).OrThrow().Deserialize<HttpReply>()!;
        var content = new ByteArrayContent(response.Body);
        if (response.ContentType != null) content.Headers.ContentType = new(response.ContentType);
        return new HttpResponseMessage((System.Net.HttpStatusCode)response.Status)
        {
            RequestMessage = request,
            Content = content
        };
    }
}

internal sealed partial class Services(Channel channel, PluginSession commands) : ISandboxServices
{
    public PluginSession Commands => commands;
    public HttpClient Http { get; } = new(new RemoteHttp(channel));
    public Task<Result<TResult>> CallHostAsync<TRequest, TResult>(Command<TRequest, TResult> command, TRequest request, CancellationToken ct) => channel.InvokeAsync(command, request, ct);
    public async Task<string> ReadAsync(string name, CancellationToken ct) => (await channel.CallAsync("read", name, ct)).OrThrow().GetString()!;
    public async Task WriteAsync(string name, string value, CancellationToken ct) => (await channel.CallAsync("write", new WriteRequest(name, value), ct)).OrThrow();
    public async Task<string> GetAsync(string url, CancellationToken ct) => await Http.GetStringAsync(url, ct);
    public async Task<string> SettingsAsync(CancellationToken ct) => (await channel.CallAsync("settings", null, ct)).OrThrow().GetString()!;
    public async Task<JsonElement> PermissionsAsync(CancellationToken ct) => (await channel.CallAsync("permissions", null, ct)).OrThrow();
    public async Task LogAsync(string message, CancellationToken ct) => (await channel.CallAsync("log", message, ct)).OrThrow();
}

/// <summary>Runs inside the restricted process and loads exactly one plugin.</summary>
internal static class Worker
{
    /// <summary>Application and worker must speak the same version.</summary>
    internal const int Protocol = 3;

    /// <summary>Called by CodeLogic.PluginWorker. Only the launcher supplies the package folder and the pipes.</summary>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 1 || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        await ServeAsync(args[0]).ConfigureAwait(false);
        return 0;
    }

    private static async Task ServeAsync(string directory)
    {
        using var channel = new Channel(Console.OpenStandardInput(), Console.OpenStandardOutput());
        Console.SetOut(TextWriter.Null);
        using var registry = new PluginCommandRegistry();
        var manifest = Packages.Inspect(directory).Manifest;
        var loader = new PluginLoadContext(Path.Combine(directory, manifest.Assembly));
        var assembly = loader.LoadFromAssemblyPath(Path.Combine(directory, manifest.Assembly));
        using var plugin = (PortablePlugin)Activator.CreateInstance(assembly.GetType(manifest.EntryType, true)!)!;
        if (plugin.Manifest.Id != manifest.Id || plugin.Manifest.Version != manifest.Version) throw new InvalidDataException();
        var services = new Services(channel, registry.Host);
        using var http = services.Http;
        await using var transfers = services.Transfers;
        bool started = false;
        using var lifetime = new CancellationTokenSource();
        try
        {
            await channel.RunAsync(async (method, data, ct) =>
            {
                if (method == "start")
                {
                    if (data.GetInt32() != Protocol) throw new InvalidDataException();
                    await plugin.ConfigureAsync(services, lifetime.Token);
                    await plugin.InitializeAsync(services, lifetime.Token);
                    started = true;
                    await plugin.StartAsync(services, lifetime.Token);
                    return manifest.Id;
                }
                if (method == "health")
                {
                    var health = await plugin.HealthCheckAsync(ct);
                    return new Health(health.Status.ToString(), health.Message);
                }
                if (method == "stop")
                {
                    await lifetime.CancelAsync();
                    started = false;
                    await plugin.StopAsync(ct);
                    return true;
                }
                if (method == "event")
                {
                    var item = data.Deserialize<TopicMessage>()!;
                    return (await registry.Host.PublishAsync(item.Topic, item.Value, ct)).ValueOrThrow();
                }
                if (method.StartsWith("transfer:", StringComparison.Ordinal))
                    return await transfers.Dispatch(method, data, ct);
                if (!method.StartsWith("call:", StringComparison.Ordinal)) throw new InvalidDataException();
                return (await registry.Host.DispatchAsync(method[5..], data, ct)).ValueOrThrow();
            });
        }
        finally
        {
            await lifetime.CancelAsync();
            if (started) await plugin.StopAsync(CancellationToken.None);
        }
    }
}
