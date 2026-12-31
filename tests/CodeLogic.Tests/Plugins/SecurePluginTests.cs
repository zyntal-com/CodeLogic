using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using CodeLogic.Core.Events;
using CodeLogic.Core.Results;
using CodeLogic.Framework.Application.Plugins;
using CodeLogic.Framework.Application.Plugins.Secure;
using CodeLogic.Tests.Probe;
using Xunit;

namespace CodeLogic.Tests.Plugins;

/// <summary>Starts real workers. Runs on Windows x64, and on Linux when CODELOGIC_SECURE_TESTS=1 (needs a systemd user session).</summary>
public sealed class SecureFactAttribute : FactAttribute
{
    public SecureFactAttribute()
    {
        if (!(OperatingSystem.IsWindows() && Environment.Is64BitProcess) &&
            !(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("CODELOGIC_SECURE_TESTS") == "1"))
            Skip = "Needs Windows x64, or Linux with CODELOGIC_SECURE_TESTS=1.";
    }
}

public sealed class SecurePluginTests : IAsyncLifetime
{
    private const string ProbeId = "CodeLogic.Tests.Probe.Plugin";
    private const string RecordsId = "CodeLogic.Tests.Records.Plugin";
    private readonly string _root = Directory.CreateTempSubdirectory("codelogic-secure-").FullName;
    private readonly EventBus _bus = new();
    private readonly PluginManager _manager;
    private readonly string _package;

    public SecurePluginTests()
    {
        _manager = new(_bus, new PluginOptions { PluginsDirectory = Path.Combine(_root, "Plugins") });
        _package = Directory.CreateDirectory(Path.Combine(_root, "incoming", ProbeId)).FullName;
        File.Copy(Fixture(ProbeId), Path.Combine(_package, ProbeId + ".dll"));
        WriteManifest("1.0.0");
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        try { Directory.Delete(_root, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a normally loaded DLL stays locked on Windows */ }
    }

    private static string Fixture(string id) => Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", id, id + ".dll");

    private void WriteManifest(string version, params string[] requests) =>
        File.WriteAllText(Path.Combine(_package, "plugin.json"), JsonSerializer.Serialize(
            new PackageManifest(ProbeId, version, "CodeLogic.Tests.Probe.Probe", ["storage", "records.v1/read", "https:example.com", .. requests], "Probe")));

    private Task<SecurePlugin> LoadAsync(Action<PluginAccess>? access = null) => _manager.LoadSecureAsync(_package, _ => true, access ?? (_ => { }));
    private static Command<T, R> Command<T, R>(string name) => new("probe/" + name);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    [SecureFact]
    public async Task Is_managed_like_any_other_plugin()
    {
        List<string> events = [];
        using var loaded = _bus.Subscribe<PluginLoadedEvent>(e => events.Add("loaded " + e.PluginId));
        using var unloaded = _bus.Subscribe<PluginUnloadedEvent>(e => events.Add("unloaded " + e.PluginId));
        var plugin = await LoadAsync();

        var record = Assert.Single(_manager.GetLoadedPlugins());
        Assert.True(record.IsSecure);
        Assert.False(record.IsInProcess);
        Assert.Same(plugin, _manager.GetPlugin<SecurePlugin>(ProbeId));
        Assert.StartsWith("Healthy", (await _manager.GetHealthAsync())[ProbeId].Message, StringComparison.Ordinal);
        Assert.Equal("hi", (await plugin.CallAsync(Command<string, string>("echo"), "hi")).ValueOrThrow());
        // None of the plugin's code is in this process.
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name == ProbeId && a.Location.StartsWith(_root, StringComparison.OrdinalIgnoreCase));

        await _manager.UnloadPluginAsync(ProbeId);
        Assert.Equal(SecurePluginStatus.Stopped, plugin.Status);
        Assert.Empty(_manager.GetLoadedPlugins());
        Assert.Equal(["loaded " + ProbeId, "unloaded " + ProbeId], events);
    }

    [SecureFact]
    public async Task Hostile_plugin_reaches_nothing()
    {
        var plugin = await LoadAsync();
        string folder = Directory.CreateDirectory(Path.Combine(_root, "private")).FullName;
        string file = Path.Combine(folder, "secret.txt");
        File.WriteAllText(file, "secret");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var victim = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") { RedirectStandardOutput = true }
            : new ProcessStartInfo("/bin/sleep", "60"))!;
        try
        {
            var worked = await plugin.CallAsync(Command<Targets, string[]>("attack"),
                new Targets(file, folder, ((IPEndPoint)listener.LocalEndpoint).Port, victim.Id));
            Assert.Empty(worked.ValueOrThrow());
            Assert.False(victim.HasExited);
            Assert.False(listener.Pending());
            Assert.Equal("secret", File.ReadAllText(file));
            Assert.Single(Directory.GetFiles(folder));
        }
        finally { victim.Kill(); }
    }

    [SecureFact]
    public async Task Normal_and_secure_plugins_call_each_other_within_the_granted_access()
    {
        _manager.Commands.Define("records.read");
        await _manager.LoadPluginAsync(Fixture(RecordsId));
        var read = Command<int, string>("read-record");
        var plugin = await LoadAsync(access => access.Call(new Command<int, string>("records.v1/read"), "public").Offer(read));

        // Application -> normal plugin -> secure plugin -> normal plugin.
        var report = await _manager.Commands.Host.CallAsync(new Command<int, string>("records.v1/report"), 7);
        Assert.Equal($"record 7 for secure:{ProbeId}", report.ValueOrThrow());
        Assert.Equal(PluginErrors.Denied, (await plugin.CallAsync(read, 100)).Error!.Code);
        Assert.Equal("records.missing", Assert.IsType<NotFoundError>((await plugin.CallAsync(read, 0)).Error).Code);

        await plugin.RevokeAsync();
        Assert.Equal(PluginErrors.Unavailable, (await _manager.Commands.Host.CallAsync(read, 7)).Error!.Code);
    }

    [SecureFact]
    public async Task Cancelled_and_simultaneous_calls_do_not_stop_the_worker()
    {
        var plugin = await LoadAsync();
        var sleep = Command<int, string>("sleep");
        for (int i = 0; i < 5; i++)
        {
            using var cancel = new CancellationTokenSource(100);
            Assert.Equal(SandboxErrors.Cancelled, (await plugin.CallAsync(sleep, 5000, cancel.Token)).Error!.Code);
        }
        // Longer than the health check interval and more than fit at once.
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => plugin.CallAsync(sleep, 6500))
            .Append(plugin.CallAsync(sleep, 10)));
        Assert.All(results, result => Assert.True(result.IsSuccess));
        Assert.Equal(1, plugin.Report.Generation);
        Assert.Equal(SecurePluginStatus.Running, plugin.Status);
    }

    [SecureFact]
    public async Task Errors_keep_their_meaning_but_not_their_details()
    {
        var plugin = await LoadAsync();
        var missing = Assert.IsType<NotFoundError>((await plugin.CallAsync(Command<int, string>("not-found"), 1)).Error);
        Assert.Equal(("probe.missing", "Nothing here"), (missing.Code, missing.Message));
        var bug = Assert.IsType<InternalError>((await plugin.CallAsync(Command<int, string>("bug"), 1)).Error);
        Assert.DoesNotContain("secret", bug.Message, StringComparison.Ordinal);
        Assert.Equal("refused", (await plugin.CallAsync(Command<string, string>("get"), "https://example.com/")).ValueOrThrow());
    }

    [SecureFact]
    public async Task Repeated_crashes_quarantine_the_plugin_without_hurting_the_application()
    {
        List<string> failures = [];
        using var failed = _bus.Subscribe<PluginFailedEvent>(e => failures.Add(e.PluginId));
        var plugin = await LoadAsync();
        for (int generation = 1; generation <= 3; generation++)
        {
            await WaitForAsync(() => plugin.Status == SecurePluginStatus.Running && plugin.Report.Generation == generation);
            Assert.True((await plugin.CallAsync(Command<int, int>("crash"), 1)).IsFailure);
        }
        await WaitForAsync(() => plugin.Status == SecurePluginStatus.Quarantined);
        Assert.Equal([ProbeId], failures);
        var health = (await _manager.GetHealthAsync())[ProbeId];
        Assert.True(health.IsHealthy);
        Assert.StartsWith("Quarantined", health.Message, StringComparison.Ordinal);
    }

    [SecureFact]
    public async Task Reload_needs_approval_keeps_storage_and_restores_the_old_version_on_failure()
    {
        var approved = new HashSet<string> { Packages.Inspect(_package).Digest };
        await _manager.LoadSecureAsync(_package, review => approved.Contains(review.Digest), access => access.Storage(1));
        SecurePlugin Current() => _manager.GetPlugin<SecurePlugin>(ProbeId)!;
        await Current().CallAsync(Command<string, string>("remember"), "kept");

        WriteManifest("1.0.0", "something-new");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _manager.ReloadPluginAsync(ProbeId));
        Assert.Equal(SecurePluginStatus.Running, Current().Status);

        approved.Add(Packages.Inspect(_package).Digest);
        await _manager.ReloadPluginAsync(ProbeId);
        Assert.Contains("something-new", Current().Review.Manifest.Requests);
        Assert.Equal("kept", (await Current().CallAsync(Command<int, string>("recall"), 0)).ValueOrThrow());

        WriteManifest("9.9.9"); // the DLL says 1.0.0, so this version can't start
        approved.Add(Packages.Inspect(_package).Digest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.ReloadPluginAsync(ProbeId));
        Assert.Equal("1.0.0", Current().Manifest.Version);
        Assert.Equal("kept", (await Current().CallAsync(Command<int, string>("recall"), 0)).ValueOrThrow());
    }

    [SecureFact]
    public async Task An_ID_belongs_to_one_plugin_of_either_kind()
    {
        await LoadAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => LoadAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.LoadPluginAsync(Fixture(ProbeId)));
        Assert.True(Assert.Single(_manager.GetLoadedPlugins()).IsSecure);
    }

    [Fact]
    public async Task Refuses_without_approval_or_with_access_the_package_did_not_request()
    {
        var refused = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _manager.LoadSecureAsync(_package, _ => false, _ => { }));
        Assert.Contains(Packages.Inspect(_package).Digest, refused.Message, StringComparison.Ordinal);
        var excessive = await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(access => access.Internet("other.example")));
        Assert.Contains("https:other.example", excessive.Message, StringComparison.Ordinal);
        Assert.Empty(_manager.GetLoadedPlugins());
    }

    [Fact]
    public async Task The_same_plugin_also_loads_as_a_normal_plugin()
    {
        await _manager.LoadPluginAsync(Fixture(ProbeId));
        var echo = Command<string, string>("echo");
        Assert.Equal("hi", (await _manager.Commands.Host.CallAsync(echo, "hi")).ValueOrThrow());
        await _manager.ReloadPluginAsync(ProbeId);
        Assert.Equal("again", (await _manager.Commands.Host.CallAsync(echo, "again")).ValueOrThrow());
        await _manager.UnloadPluginAsync(ProbeId);
        Assert.True((await _manager.Commands.Host.CallAsync(echo, "gone")).IsFailure);
    }
}
