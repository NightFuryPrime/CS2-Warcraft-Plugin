using System.Text.Json;
using WarcraftPlugin.Diagnostics;
using Xunit;

namespace WarcraftPlugin.Tests;

public sealed class DebugCaptureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"warcraft-debug-test-{Guid.NewGuid():N}");
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, false)]
    public void CommandRequiresRootForAConnectedClient(bool console, bool valid, bool root, bool expected) =>
        Assert.Equal(expected, global::WarcraftPlugin.WarcraftPlugin.CanManageDebugCapture(console, valid, root));

    [Theory]
    [InlineData("models,abilities 90 hero=tinker", true)]
    [InlineData("functions,gameplay 60 slot=3", true)]
    [InlineData("all 9", false)]
    [InlineData("all 301", false)]
    [InlineData("all,models", false)]
    [InlineData("models,models", false)]
    [InlineData("unknown 60", false)]
    [InlineData("slot=-1", false)]
    [InlineData("slot=3 slot=4", false)]
    [InlineData("hero=", false)]
    public void OptionsRejectMalformedInput(string input, bool expected) =>
        Assert.Equal(expected, DebugOptions.TryParse(input.Split(' '), out _));

    [Fact]
    public void DefaultsAndFiltersAreParsedWithoutUsingPlayerIdentity()
    {
        Assert.True(DebugOptions.TryParse([], out var defaults));
        Assert.Equal(DebugOptions.Startup, defaults);
        Assert.True(DebugOptions.TryParse(["Models,abilities", "90", "slot=3", "hero=Tinker"], out var options));
        Assert.Equal(new DebugOptions(DebugCategory.Models | DebugCategory.Abilities, 90, 3, "tinker"), options);
    }

    [Fact]
    public async Task SlotReuseCannotMatchAndDisconnectEndsCapture()
    {
        var capture = new DebugCapture(_root);
        Assert.Null(capture.Active);
        var requested = new DebugOptions(DebugCategory.All, 60, 3, "tinker");
        Assert.False(capture.Start(requested, null, out _));
        Assert.True(capture.Start(requested, new DebugActor(3, 123, "tinker"), out _));
        var session = Assert.IsType<DebugCaptureSession>(capture.Active);
        Assert.True(session.Accepts(new DebugActor(3, 123, "tinker")));
        Assert.False(session.Accepts(new DebugActor(3, 124, "tinker")));
        Assert.False(session.Accepts(new DebugActor(3, 123, "ranger")));
        Assert.False(session.Accepts(null));
        Assert.False(capture.Start(DebugOptions.Startup, null, out _));
        capture.StopForSlot(4);
        Assert.Same(session, capture.Active);
        capture.StopForSlot(3);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.Null(capture.Active);
        Assert.Contains("player_disconnected", capture.Status());
    }

    [Theory]
    [InlineData("map_end")]
    [InlineData("unload")]
    [InlineData("manual")]
    public async Task StoppingFlushesAcceptedRecordsAndRejectsNewRecords(string reason)
    {
        var capture = new DebugCapture(_root);
        Assert.True(capture.Start(new(DebugCategory.Abilities, 60, null, null), null, out _));
        var session = Assert.IsType<DebugCaptureSession>(capture.Active);
        var operation = session.NextId();
        session.Record(Record(DebugCategory.Abilities, operation, "ability.request"));
        session.Record(Record(DebugCategory.Abilities, operation, "ability.cooldown"));
        session.Record(Record(DebugCategory.Models, operation, "excluded"));
        Assert.True(capture.Stop(reason));
        session.Record(Record(DebugCategory.Abilities, operation, "late"));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        var lines = await File.ReadAllLinesAsync(session.Pathname, Cancellation);
        Assert.Equal(4, lines.Length);
        using var header = JsonDocument.Parse(lines[0]);
        using var request = JsonDocument.Parse(lines[1]);
        using var cooldown = JsonDocument.Parse(lines[2]);
        using var summary = JsonDocument.Parse(lines[3]);
        Assert.Equal("header", header.RootElement.GetProperty("kind").GetString());
        Assert.Equal(operation, request.RootElement.GetProperty("operationId").GetInt64());
        Assert.Equal(operation, cooldown.RootElement.GetProperty("operationId").GetInt64());
        Assert.Equal(reason, summary.RootElement.GetProperty("reason").GetString());
        Assert.Equal(2, summary.RootElement.GetProperty("written").GetInt64());
        Assert.DoesNotContain("serial", string.Join('\n', lines), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BoundedQueueCountsDropsInsteadOfBlocking()
    {
        var session = new DebugCaptureSession(_root, DebugOptions.Startup, null, TimeProvider.System, capacity: 1);
        var op = session.NextId();
        session.Record(Record(DebugCategory.Abilities, op, "ability.request"));
        session.Record(Record(DebugCategory.Abilities, op, "ability.cooldown"));
        session.Stop("manual", DateTimeOffset.UtcNow);
        session.Start(_ => { });
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        using var footer = JsonDocument.Parse((await File.ReadAllLinesAsync(session.Pathname, Cancellation))[^1]);
        Assert.Equal(1, footer.RootElement.GetProperty("written").GetInt64());
        Assert.Equal(1, footer.RootElement.GetProperty("dropped").GetInt64());
    }

    [Fact]
    public async Task ExpiryClosesCaptureWithoutALiveGameThread()
    {
        var clock = new ManualClock();
        var capture = new DebugCapture(_root, clock);
        Assert.True(capture.Start(DebugOptions.Startup with { Seconds = 10 }, null, out _));
        var session = Assert.IsType<DebugCaptureSession>(capture.Active);
        clock.Advance(TimeSpan.FromSeconds(10));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.Null(capture.Active);
        Assert.Contains("expired", capture.Status());
    }

    [Fact]
    public async Task WriteFailureStopsTheCaptureWithoutThrowingIntoTheCaller()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "not-a-directory");
        await File.WriteAllTextAsync(file, "", Cancellation);
        var failed = new DebugCapture(file);
        Assert.True(failed.Start(DebugOptions.Startup, null, out _));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (failed.Active != null || !failed.Status().Contains("stopped (write_error)", StringComparison.Ordinal))
            await Task.Delay(10, timeout.Token);
        Assert.Null(failed.Active);
        Assert.Contains("write_error", failed.Status());
    }

    private static DebugRecord Record(DebugCategory category, long operation, string name) =>
        new(DateTimeOffset.UtcNow, "de_dust2", 16, category, operation, name, "returned", "test", 3, "tinker", 0.5, default);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        private ManualTimer? _timer;
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timer = new ManualTimer(callback, state);

        internal void Advance(TimeSpan duration)
        {
            _now += duration;
            _timer?.Fire();
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        internal void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
