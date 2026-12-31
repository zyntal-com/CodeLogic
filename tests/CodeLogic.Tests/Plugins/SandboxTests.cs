using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using CodeLogic.Framework.Application.Plugins;
using CodeLogic.Framework.Application.Plugins.Secure;
using CodeLogic.Core.Results;
using Xunit;

namespace CodeLogic.Tests.Plugins;

public sealed class SandboxTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("sandbox-tests-").FullName;
    private readonly PluginCommandRegistry app = new();
    private readonly SandboxPaths paths;
    private readonly string source;
    private readonly Approval approval;

    public SandboxTests()
    {
        paths = new(Path.Combine(root, "sandbox"), Path.Combine(root, "trusted"));
        source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var manifest = new PackageManifest("Sample.Plugin", "1.0.0", "Demo", ["read", "storage"]);
        File.WriteAllText(Path.Combine(source, "plugin.json"), JsonSerializer.Serialize(manifest));
        File.WriteAllText(Path.Combine(source, "Sample.Plugin.dll"), "never loaded");
        approval = new(Packages.Inspect(source), [], 4);
    }

    public void Dispose()
    {
        app.Dispose();
        Directory.Delete(root, true);
    }

    [Fact]
    public void InstallationSeparatesPolicyFromTheApprovedAssembly()
    {
        var path = Packages.Install(paths, source, approval);
        Assert.Equal(approval.Review.Digest, Packages.Inspect(path).Digest);
        var state = Path.Combine(paths.Root, "state", "sample.plugin", approval.Review.Digest + ".json");
        var saved = JsonSerializer.Deserialize<Approval>(File.ReadAllBytes(state))!;
        Assert.Equal(4, saved.StorageBytes);
        Assert.Equal(path, Packages.Install(paths, source, saved));
        File.AppendAllText(Path.Combine(path, "Sample.Plugin.dll"), "tampered");
        Assert.Throws<InvalidDataException>(() => Packages.Stage(paths, path, saved));
    }
    [Fact]
    public void PackageReviewIsBoundToTheBytesCopied()
    {
        string staged = Packages.Stage(paths, source, approval);
        Assert.Equal(approval.Review.Digest, Packages.Inspect(staged).Digest);
        File.AppendAllText(Path.Combine(source, "Sample.Plugin.dll"), "changed");
        Assert.Throws<InvalidDataException>(() => Packages.Stage(paths, source, approval));
        Assert.Single(Directory.GetDirectories(paths.Root));
    }

    [Fact]
    public void CannotStageInTrustedDiscoveryOrExpandRequests()
    {
        Assert.Throws<InvalidDataException>(() => Packages.Stage(paths with { TrustedPluginRoot = root }, source, approval));
        Assert.Throws<InvalidDataException>(() => Packages.Stage(paths, source, approval with { HttpRules = [new("example.org", "GET")] }));
        Assert.Throws<InvalidDataException>(() => Packages.Stage(paths, source, approval with { Commands = [new("delete", "write", "all")] }));
    }

    [Fact]
    public async Task StorageEnforcesUtf8ByteLimitAndRejectsTraversal()
    {
        using var session = app.OpenRestricted("test");
        var broker = new Broker(approval, Path.Combine(root, "data"), session);
        Task<object?> Write(string name, string value) => broker.Dispatch("write", JsonSerializer.SerializeToElement(new WriteRequest(name, value)), default);
        await Write("first", "éé");
        Assert.Equal(SandboxErrors.StorageFull, (await Assert.ThrowsAsync<SandboxException>(() => Write("second", "a"))).Error.Code);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Write("../bad", ""));
        await Write("first", "a");
        await Write("second", "abc");
        Assert.Equal("abc", await broker.Dispatch("read", JsonSerializer.SerializeToElement("second"), default));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.1.1")]
    [InlineData("172.16.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("192.168.1.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void NonPublicDestinationsAreDenied(string address) =>
        Assert.False(Broker.Public(IPAddress.Parse(address)));

    [Theory]
    [InlineData("https://other.invalid")]
    [InlineData("http://allowed.invalid")]
    [InlineData("https://allowed.invalid:444")]
    [InlineData("https://user@allowed.invalid")]
    public async Task AuthorityMustExactlyMatch(string url)
    {
        using var session = app.OpenRestricted("test");
        var broker = new Broker(approval with { HttpRules = [new("allowed.invalid", "GET")] }, root, session);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.Dispatch("http", JsonSerializer.SerializeToElement(new HttpQuery(url, "GET")), default));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(Channel.Limit + 1)]
    public async Task RejectInvalidLengthBeforeReadingPayload(int length)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, length);
        await Assert.ThrowsAsync<InvalidDataException>(() => Channel.ReadAsync(new MemoryStream(bytes), default));
    }

    [Fact]
    public async Task HostDispatchRequiresExactGrantsAndRegisteredTypes()
    {
        using var caller = app.OpenRestricted("sandbox:test");
        app.Define("read");
        app.Host.Expose(new Command<int, string>("read"), "read", (id, _) => Task.FromResult(id.ToString()),
            (who, _, _) => Task.FromResult<Result<string>>(who.Id));
        using var lease = app.Grant(caller, "read", "read", "7");
        var broker = new Broker(approval, root, caller);
        Task<object?> Call(int id) => broker.Dispatch("call:read", JsonSerializer.SerializeToElement(id), default);
        Assert.Equal("sandbox:test", ((JsonElement)(await Call(7))!).GetString());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call(8));
        lease.Dispose();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call(7));
    }
}

