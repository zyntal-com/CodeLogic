# Secure plugins (preview)

A secure plugin runs in its own process, locked down by the operating system. It can only do what your application
allows. Normal plugins keep working as before, and both kinds can run in the same application.

> **Preview.** This hasn't had an independent security review. Don't rely on it for hostile code yet.

| | Normal plugin | Secure plugin |
|---|---|---|
| Use it for | Your own code | Code you don't fully trust |
| Load it with | `LoadAllAsync`, `LoadPluginAsync` | `LoadSecureAsync` |
| Runs in | The application | Its own locked-down process |
| Can use | Everything the application can | Only what you allow |
| You talk to it with | Commands, events or its own class | Commands and allowed events |

## Load one

```csharp
var weather = await plugins.LoadSecureAsync(
    "incoming/FragHunt.Weather.Plugin",
    review => review.Digest == approvedDigest,
    access => access
        .Internet("api.weather.example")
        .Storage(megabytes: 8)
        .Offer(WeatherV1.Today));

var today = await weather.CallAsync(WeatherV1.Today, request);
```

- The **digest** identifies the exact files. If your check returns false, the exception message shows the digest.
- The plugin is then managed as usual: `GetLoadedPlugins`, `GetHealthAsync`, `ReloadPluginAsync`, `UnloadPluginAsync` and
  shutdown. `LoadedPlugin.IsSecure` tells the kinds apart.
- `ReloadPluginAsync` asks for approval again. If the new version doesn't start, the old one is started again.
- Keep the plugin's folder outside the normal plugins directory, or it could be loaded as a normal plugin.

## Allow access

| Method | Allows |
|---|---|
| `Internet(host, methods)` | HTTPS requests to one public host. The application makes the request |
| `LocalDevice(address, port, methods)` | HTTPS requests to one device on the local network |
| `Storage(megabytes)` | Private storage, which is kept across updates |
| `Call(command, resources)` | A command of the application or a normal plugin, for these resources only |
| `Offer(command)` | Lets the application and normal plugins call this plugin's command by name |
| `Publish(topics)`, `Listen(topics)` | Events on these topics |
| `Use(adapter)` | One action on a device or with a secret, done by the application |
| `Settings(value)` | Settings the plugin can read |
| `Require(protections)` | Refuses to start unless these protections are complete |

A plugin can send anything it can read to a host you allow. Look at both together.

## Commands

Commands connect the application and both kinds of plugins. Put the definitions and their data types in an assembly that
belongs to the application, and add it to `PluginOptions.SharedAssemblies`.

```csharp
public static readonly Command<int, string> Read = new("app.records.v1/read");

// Trusted callers only
plugins.Commands.Host.Handle(Read, ReadAsync);

// Or: secure plugins too, when they have access to the resource
plugins.Commands.Define("records.read");
plugins.Commands.Host.Expose(Read, "records.read", resource: FindCollectionAsync, handler: ReadAsync);
```

In a normal plugin, use `context.Commands` the same way. Its commands disappear when it unloads.

## Write one

```csharp
public sealed class Weather : PortablePlugin
{
    public override PluginManifest Manifest { get; } =
        new() { Id = "FragHunt.Weather.Plugin", Name = "Weather", Version = "1.0.0" };

    protected override Task StartAsync(IPluginServices services, CancellationToken ct)
    {
        var sandbox = (ISandboxServices)services;
        services.Commands.Handle(WeatherV1.Today, async (caller, city, token) =>
            await sandbox.GetAsync($"https://api.weather.example/today?city={city}", token));
        return Task.CompletedTask;
    }
}
```

The folder contains the DLLs, without subfolders, and a `plugin.json`:

```json
{
  "id": "FragHunt.Weather.Plugin",
  "version": "1.0.0",
  "entryType": "FragHunt.Weather",
  "requests": ["storage", "https:api.weather.example"]
}
```

- The ID ends in `.Plugin`, and the DLL has the same name.
- `requests` lists everything the plugin needs: `storage`, command names, `events.publish`, `events.subscribe`, and
  `https:host` for GET or `https:POST:host:443` for anything else.
- To load the same class as a normal plugin, add `public sealed class WeatherPlugin : InProcessPlugin<Weather>;`.
  `ISandboxServices` is only available in a secure plugin.

## Limits

- **Memory** 256 MB. **CPU** half a core on Linux, 20% of the computer on Windows.
- **Calls** 8 at a time in each direction, 10 seconds each, 256 KB per message. More calls wait for their turn.
- **Web requests** no custom headers or redirects, 64 KB out and 32 KB back, public IPv4 hosts only.
- **Crashes** three within 10 minutes switch the plugin off until it's loaded again. Its health message says so. The
  application stays healthy unless you used `Critical()`.

## Requirements

- **Windows** 10 or later, x64, with .NET installed for all users.
- **Linux** 6.2 or later on x64 or ARM64, an ordinary account (not root) and a systemd user session that may manage memory,
  CPU and process limits. A C compiler is needed once, unless CodeLogic was built with the ready-made launchers.
- Secure plugins don't work in single-file applications or on macOS.

`SecurePlugin.Report` lists each protection and its known gaps on this computer.
