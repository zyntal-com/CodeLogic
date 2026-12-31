# CodeLogic: guidance for agents and contributors

CodeLogic is a modular .NET framework: lifecycle-managed libraries, applications and plugins, with
configuration, localization, logging, events and health checks. It has **zero NuGet dependencies**,
so keep it that way. The `CodeLogic.*` library family lives in
[zyntal-com/CodeLogic.Libs](https://github.com/zyntal-com/CodeLogic.Libs) and depends on this package.

## Release lines and branches

There is one release line per major version. Know which line you are working on before changing anything.

| Line | Target | Integration branch | Preview channel | Stable channel | `version.txt` |
|------|--------|--------------------|-----------------|----------------|---------------|
| 5.x | .NET 11, C# 15 | `main` | `prerelease/5.x` | `release/5.x` | `5.0` |
| 4.x | .NET 10, C# 13 | `support/4.x` | `prerelease/4.x` | `release/4.x` | `4.9` |

- **Integration branches** (`main`, `support/**`) take changes through pull requests only, and the
  required checks must pass.
- **Channel branches** (`release/**`, `prerelease/**`) are protected by a repository ruleset. Only
  the **Promote** workflow can write to them: it pushes with the `PROMOTE_DEPLOY_KEY` deploy key,
  which is the ruleset's only bypass. Never try to push there, and never ask anyone to switch the
  ruleset off.
- **Shipping a change:**
  1. Open a PR into the line's integration branch.
  2. Once it's merged, run **Promote** from the Actions tab (`source` = `main` or `support/4.x`,
     `channel` = `prerelease` or `release`).
  3. `release.yml` re-runs the suite, then publishes `<major.minor>.<run>[-preview]`.
- **Fixes for both lines:** make the fix on one integration branch, then cherry-pick it in a
  second PR into the other.
- **Branch creation never publishes.** `release.yml` skips `push` events that create a branch.
  Promote dispatches the release itself when it creates a channel branch.
- **Full description:** [`docs/Reference/versioning.md`](docs/Reference/versioning.md).

**Publishing to nuget.org is irreversible.** Never merge a PR or run Promote unless the repository
owner explicitly asked for that specific merge or release.

## Building and testing

```sh
dotnet build src/CodeLogic.csproj -c Release          # must be 0 warnings
dotnet test tests/CodeLogic.Tests -c Release
dotnet build samples/CodeLogic.Demo.Console -c Release
dotnet build samples/CodeLogic.Demo.Web -c Release
dotnet run -c Release --project benchmarks/CodeLogic.Benchmarks -- --filter '*'   # see benchmarks/README.md
```

- `global.json` pins the SDK: the released .NET 11 SDK on `main` (`11.0.100`, `rollForward: latestFeature`,
  prerelease SDKs not accepted; .NET 11.0.0 was released on 2026-11-10). CI installs the SDK from `global.json`.
- `src` builds with `AnalysisLevel=latest-recommended`. Deliberate exceptions are in
  `.editorconfig`, each with its reason. Fix new warnings instead of suppressing them.
- **Before changing a public API, check the downstream build.** Pack locally and build
  CodeLogic.Libs against the package:
  1. `dotnet pack src/CodeLogic.csproj -c Release -o <feed> -p:Version=5.0.0-local.1`
  2. In CodeLogic.Libs, build with
     `-p:CodeLogicFromNuGet=true -p:CodeLogicPackageVersion=5.0.0-local.1 "-p:RestoreAdditionalProjectSources=<feed>"`.

## Secure plugins

- All plugin code lives in this repository, in `src/Framework/Application/Plugins`. It never goes into CodeLogic.Libs or a
  separate package.
- `worker/` is the small program a secure plugin runs in. It's embedded in `CodeLogic.dll`, together with the Linux
  launcher source and, when `build/build-launchers.sh` was run first, the compiled launchers.
- The tests start real workers on Windows x64. On Linux, set `CODELOGIC_SECURE_TESTS=1` and use an ordinary account with a
  systemd user session. Run both before changing `Secure/`.
- `tests/CodeLogic.Tests.Probe.Plugin` is a hostile plugin. When you find a new way out of the sandbox, add it there first.

## Strong-name signing

Every assembly in CodeLogic and CodeLogic.Libs is strong-named with one key pair, public key token
`53a89305eedc5d98` (2048-bit RSA). This is assembly identity, not security.
- **Shared build files:** `build/StrongName.props` and `build/StrongName.targets` are imported by the repo build files. Keep both repos' copies identical.
- **Ordinary builds:** every local and CI build public-signs with the committed `build/codelogic.public.snk`, so it gets the final identity without the private key.
- **Releases:** they're fully signed. `release.yml` writes the private key from the repository secret `CL_STRONG_NAME_KEY` (base64 of the `.snk`) to the runner's temp directory and passes `-p:CLStrongNameKeyFile=...`. Without the secret, the release fails.
- **Verification:** `build/verify-strong-name.ps1` checks the token and a real signature in every packed assembly before anything is pushed.
- **The private key:** it is never committed (`.gitignore` blocks every `*.snk` except the public key). The owner keeps the only copy offline. Losing it would mean a new identity, which is a breaking change for anyone binding to these assemblies.
- **Friend assemblies:** test assemblies are signed too. Declare friends as `<InternalsVisibleTo Include="..." />` items in the project file, not as attributes; `StrongName.targets` adds the public key to them.
- **Opting out:** a project that can't be signed sets `<CLStrongName>false</CLStrongName>`.

## Conventions (5.x)

- **Results.** `Result<T>` is a C# 15 union of `T | Error`, and `Result` a union of `Ok | Error`.
  - `Error` is a `closed record` with one subtype per kind (`NotFoundError`, `ValidationError`,
    `InternalError`, `UnauthorizedError`, `ConflictError`, `TimeoutError`, `UnavailableError`).
  - Return a `Result` for expected failures; throw only for bugs.
  - Use the `Error.*` factories with `area.snake_case` codes.
  - Prefer an exhaustive `switch` over `IsSuccess` chains. Tests treat CS8509/CS8655 (non-exhaustive
    switch) as errors.
- **Closed hierarchies.** `Error`, `FrameworkEvent` and, in the libs, `StorageConnectionConfigBase`
  are closed. Adding a case is a breaking change, and every exhaustive `switch` must handle it.
- **Events.** Framework events derive from `closed record FrameworkEvent`; application and library
  events implement `IEvent`.
  - `EventBus.Publish` is lock-free and allocation-free over a copy-on-write snapshot. Keep it that
    way: no locks or allocations on the publish path.
- **Logging.**
  - Log calls only queue the line. `LogFileWriter` writes in the background and flushes on
    `StopAsync`, process exit and unhandled exceptions.
  - Never do file I/O on the caller's thread.
  - Use interpolated strings (`logger.Debug($"…{x}…")`): disabled levels don't evaluate the holes.
  - Gate expensive message building with `logger.IsEnabled(level)`.
  - Use the invariant culture for anything that ends up in a file name or path.
- **Modern C#.**
  - Collection expressions, including `[with(StringComparer.Ordinal), …]` for comparers and capacity.
  - `System.Threading.Lock` instead of `object` locks.
  - Cached `JsonSerializerOptions`.
  - `ArgumentException.ThrowIf…` helpers.
- **Compatibility.** Within a major line, changes must be source-compatible. New interface members
  get default implementations. Breaking changes wait for the next major and go into the migration
  guide (`docs/articles/migrating-to-5.md` for 4 → 5).
- **Changelog.** Every user-visible change gets a line in `CHANGELOG.md` under the line's section.
  NuGet release notes are generated from it.

## 4.x line (`support/4.x`)

The 4.x line takes **fixes only**: no new features and no API changes. It targets `net10.0` with C# 13
and builds with the .NET 10 SDK. Don't bring 5.x-only constructs (unions, `closed`, C# 15 syntax) into it.
