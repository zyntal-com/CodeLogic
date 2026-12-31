using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using CodeLogic.Core.Results;
using CodeLogic.Framework.Application.Plugins.Secure;
using Xunit;

namespace CodeLogic.Tests.Plugins;

public sealed class ChannelTests
{
    private static (Channel A, Channel B) Pair()
    {
        Pipe ab = new(), ba = new();
        return (new(ba.Reader.AsStream(), ab.Writer.AsStream()), new(ab.Reader.AsStream(), ba.Writer.AsStream()));
    }

    private static Task<object?> Echo(string method, JsonElement data, CancellationToken ct) => Task.FromResult<object?>(data);

    [Fact]
    public async Task Full_use_of_the_limit_never_closes_the_channel()
    {
        for (int round = 0; round < 20; round++)
        {
            var (a, b) = Pair();
            using (a) using (b)
            {
                _ = a.RunAsync(Echo);
                _ = b.RunAsync(Echo);
                await Task.WhenAll(Enumerable.Range(0, 2 * Channel.Calls).Select(async _ =>
                {
                    for (int i = 0; i < 200; i++) Assert.Equal(i, (await a.CallAsync("x", i, default)).ValueOrThrow().GetInt32());
                }));
            }
        }
    }

    [Fact]
    public async Task Cancelling_reaches_the_handler_and_keeps_the_channel_open()
    {
        var (a, b) = Pair();
        using (a) using (b)
        {
            var stopped = new TaskCompletionSource();
            _ = a.RunAsync(Echo);
            _ = b.RunAsync(async (method, data, ct) =>
            {
                if (method != "wait") return data;
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { stopped.TrySetResult(); throw; }
                return null;
            });
            using var cancel = new CancellationTokenSource(50);
            Assert.Equal(SandboxErrors.Cancelled, (await a.CallAsync("wait", 1, cancel.Token)).Error!.Code);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True((await a.CallAsync("x", 1, default)).IsSuccess);
        }
    }

    [Fact]
    public async Task Control_calls_get_through_when_every_ordinary_slot_is_taken()
    {
        var (a, b) = Pair();
        using (a) using (b)
        {
            var release = new TaskCompletionSource();
            _ = a.RunAsync(Echo);
            _ = b.RunAsync(async (method, data, _) => { if (method == "wait") await release.Task; return data; });
            var busy = Enumerable.Range(0, 2 * Channel.Calls).Select(_ => a.CallAsync("wait", 1, default)).ToArray();
            Assert.True((await a.CallAsync("health", 1, default, control: true).WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            release.SetResult();
            Assert.All(await Task.WhenAll(busy), result => Assert.True(result.IsSuccess));
        }
    }

    [Fact]
    public async Task An_answer_that_is_too_large_only_fails_that_call()
    {
        var (a, b) = Pair();
        using (a) using (b)
        {
            _ = a.RunAsync(Echo);
            _ = b.RunAsync((method, _, _) => Task.FromResult<object?>(method == "big" ? new string('x', Channel.Limit) : "ok"));
            Assert.IsType<ValidationError>((await a.CallAsync("big", 1, default)).Error);
            Assert.True((await a.CallAsync("small", 1, default)).IsSuccess);
        }
    }

    [Theory]
    [InlineData("""{"Id":0,"Method":"x"}""")]
    [InlineData("""{"Id":5,"Method":null,"Data":1}""")]
    [InlineData("""{"Id":5,"Method":"$cancel"}""")]
    [InlineData("""{"Id":1,"Id":2,"Method":"x"}""")]
    [InlineData("""[[[""")]
    public async Task A_broken_message_closes_the_channel(string message)
    {
        byte[] body = Encoding.UTF8.GetBytes(message);
        using var channel = new Channel(new MemoryStream([0, 0, 0, (byte)body.Length, .. body]), new MemoryStream());
        bool dispatched = false;
        await channel.RunAsync((_, _, _) => { dispatched = true; return Task.FromResult<object?>(null); }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(channel.Closed.IsCancellationRequested);
        Assert.False(dispatched);
    }

    [Fact]
    public async Task Random_input_never_escapes_as_an_exception()
    {
        var random = new Random(1);
        for (int i = 0; i < 2000; i++)
        {
            byte[] body = new byte[random.Next(1, 200)];
            random.NextBytes(body);
            using var channel = new Channel(new MemoryStream([0, 0, 0, (byte)body.Length, .. body]), new MemoryStream());
            await channel.RunAsync(Echo).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
