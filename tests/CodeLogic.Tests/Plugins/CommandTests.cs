using CodeLogic.Framework.Application.Plugins;
using CodeLogic.Core.Results;
using Xunit;

namespace CodeLogic.Tests.Plugins;

public sealed class CommandTests
{
    private static readonly Command<int, string> Read = new("records.v1/read");
    private static Task<string> Resource(int id, CancellationToken _) => Task.FromResult($"record:{id}");
    private static Task<Result<string>> Echo(PluginCaller caller, int id, CancellationToken _) =>
        Task.FromResult(Result<string>.Success($"{caller.Id}/{id}"));

    [Fact]
    public async Task UngrantedCallsCannotTriggerLookupsOrReuseEventPermissions()
    {
        using var app = new PluginCommandRegistry();
        using var caller = app.OpenRestricted("caller");
        var lookedUp = false;
        app.Host.Expose(Read, "read", (id, ct) =>
        {
            lookedUp = true;
            return Resource(id, ct);
        }, Echo);
        Assert.True((await caller.CallAsync(Read, 1)).IsFailure);
        Assert.False(lookedUp);
        Assert.Throws<ArgumentException>(() =>
            app.Host.Expose(new Command<int, string>("events.publish"), "events.publish", Resource, Echo));
    }
    [Fact]
    public async Task ReverseCallChecksOperationResourceAndCustomRule()
    {
        using var app = new PluginCommandRegistry();
        using var plugin = app.OpenRestricted("formatter");
        bool published = true;
        app.Define("read", (check, _) => Task.FromResult(published && check.Caller.Id == "formatter"));
        app.Host.Expose(Read, "read", Resource, Echo);
        Command<int, string> render = new("format.v1/render");
        plugin.Handle(render, (_, id, ct) => plugin.CallAsync(Read, id, ct));
        Assert.Equal(PluginErrors.Denied, (await plugin.CallAsync(Read, 17)).Error?.Code);
        using var wrong = app.Grant(plugin, "other", "read", "record:17");
        Assert.True((await plugin.CallAsync(Read, 17)).IsFailure);
        using var grant = app.Grant(plugin, Read.Name, "read", "record:17");
        Assert.Equal("formatter/17", (await app.Host.CallProviderAsync("formatter", render, 17)).ValueOrThrow());
        Assert.True((await app.Host.CallAsync(render, 18)).IsFailure);
        Assert.True((await app.Host.CallProviderAsync("other", render, 17)).IsFailure);
        published = false;
        Assert.True((await plugin.CallAsync(Read, 17)).IsFailure);
        Assert.Equal("host/17", (await app.Host.CallAsync(Read, 17)).ValueOrThrow());
    }

    [Fact]
    public async Task HandleNeverExposesAndBadRulesFailClosed()
    {
        using var app = new PluginCommandRegistry();
        using var caller = app.OpenRestricted("caller");
        app.Define("read", (_, _) => throw new InvalidOperationException());
        using var grant = app.Grant(caller, Read.Name, "read", "record:1");
        using var registration = app.Host.Handle(Read, Echo);
        Assert.True((await caller.CallAsync(Read, 1)).IsFailure);
        Assert.Throws<ArgumentException>(() => app.Host.Handle(Read, Echo));
        Assert.Throws<InvalidOperationException>(() => caller.Expose(Read, "read", Resource, Echo));
        registration.Dispose();
        app.Host.Expose(Read, "read", Resource, Echo);
        Assert.Equal(PluginErrors.Denied, (await caller.CallAsync(Read, 1)).Error?.Code);
    }

    [Fact]
    public async Task RevocationDuringRuleInvalidatesEvenReissuedGrant()
    {
        using var app = new PluginCommandRegistry();
        using var caller = app.OpenRestricted("caller");
        TaskCompletionSource<bool> rule = new(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Define("read", (_, _) => rule.Task);
        app.Host.Expose(Read, "read", Resource, Echo);
        var lease = app.Grant(caller, Read.Name, "read", "record:1");
        var call = caller.CallAsync(Read, 1);
        Assert.False(call.IsCompleted);
        lease.Dispose();
        using var replacement = app.Grant(caller, Read.Name, "read", "record:1");
        rule.SetResult(true);
        Assert.True((await call).IsFailure);
        Assert.True((await caller.CallAsync(Read, 1)).IsSuccess);
    }

    [Fact]
    public async Task OldRegistrationCannotRemoveReplacement()
    {
        using var app = new PluginCommandRegistry();
        var old = app.OpenRestricted("plugin");
        var registration = old.Handle(Read, Echo);
        old.Dispose();
        using var current = app.OpenRestricted("plugin");
        current.Handle(Read, Echo);
        registration.Dispose();
        old.Dispose();
        Assert.True((await app.Host.CallAsync(Read, 1)).IsSuccess);
        Assert.Throws<ObjectDisposedException>(() => old.Handle(Read, Echo));
        app.Dispose();
        Assert.True((await app.Host.CallAsync(Read, 1)).IsFailure);
    }

    [Fact]
    public async Task TopicsCheckEachDirectionAndRecheckOnDelivery()
    {
        using var app = new PluginCommandRegistry();
        using var plugin = app.OpenRestricted("plugin");
        using var peer = app.OpenRestricted("peer");
        app.Define("events.publish");
        app.Define("events.subscribe");
        int seen = 0;
        Task Count(PluginCaller _, int value, CancellationToken ct) { seen += value; return Task.CompletedTask; }
        using var host = app.Host.Subscribe<int>("progress", Count);
        plugin.Subscribe<int>("progress", Count);
        peer.Subscribe<int>("progress", Count);
        Assert.True((await plugin.PublishAsync("progress", 1)).IsFailure);
        using var publish = app.Grant(plugin, "events.publish", "events.publish", "progress");
        using var subscribe = app.Grant(peer, "events.subscribe", "events.subscribe", "progress");
        Assert.Equal(1, (await plugin.PublishAsync("progress", 1)).ValueOrThrow());
        Assert.True((await plugin.PublishAsync("other", 1)).IsFailure);
        Assert.Equal(2, (await app.Host.PublishAsync("progress", 2)).ValueOrThrow());
        subscribe.Dispose();
        Assert.Equal(1, (await app.Host.PublishAsync("progress", 4)).ValueOrThrow());
        Assert.Equal(9, seen);
    }

    [Fact]
    public async Task ExceptionsAndCancellationProduceStableErrors()
    {
        using var app = new PluginCommandRegistry();
        using var handler = app.Host.Handle(Read, (_, _, _) => throw new Exception("sensitive"));
        var result = await app.Host.CallAsync(Read, 1);
        Assert.Equal(PluginErrors.Failed, result.Error?.Code);
        Assert.DoesNotContain("sensitive", result.Error!.Message);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(PluginErrors.Unavailable, (await app.Host.CallAsync(Read, 1, cts.Token)).Error?.Code);
    }
}
