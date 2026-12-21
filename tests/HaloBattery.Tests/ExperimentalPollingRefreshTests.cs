using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Scheduling;

namespace HaloBattery.Tests;

// tests/test_experimental_polling.py (#604): the targeted receiver refresh of halo/polling.py,
// as PollingCoordinator schedules it. A provider's own refresh_interval asks for one extra
// poll of only that provider; quiet mode, a disabled provider, a removed receiver, an
// in-flight poll and invalid metadata never schedule one.
public sealed class ExperimentalPollingRefreshTests
{
    private sealed class Time : TimeProvider
    {
        public long Milliseconds = 100_000;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
        public void Advance(double seconds) => Milliseconds += (long)Math.Round(seconds * 1000);
    }
    private sealed class FakeProvider(string name) : IDeviceProvider, IRefreshIntervalProvider
    {
        public int Calls;
        public DeviceStatus Status = new(name + ":1", name, 50);
        public double? RefreshInterval { get; set; }
        public TaskCompletionSource<IReadOnlyList<DeviceStatus>>? Gate;
        public string Name => name;
        public IReadOnlyList<string> Diagnostics => [];
        public Task<IReadOnlyList<DeviceStatus>> PollAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Gate?.Task ?? Task.FromResult<IReadOnlyList<DeviceStatus>>([Status]);
        }
    }
    // The ordinary interval is long, as in the app, so only the refresh can poll again.
    private static PollingCoordinator Runtime(Time time, params FakeProvider[] providers) =>
        new(providers.Select(p => new PollRegistration(p, TimeSpan.FromSeconds(600))), time);

    [Fact]
    public async Task InputWakesOnlyVisibleOptedInSleepersAndCoalescesMovement()
    {
        var time = new Time();
        var mouse = new FakeProvider("mouse");
        mouse.Status = mouse.Status with { Online = false, WakeOnInput = true };
        var other = new FakeProvider("other");
        other.Status = other.Status with { Online = false, WakeOnInput = true };
        using var runtime = Runtime(time, mouse, other);
        string[] shown = [mouse.Status.Key];
        await runtime.PollOnceAsync();
        runtime.ObserveInput(uint.MaxValue, shown);
        runtime.ObserveInput(uint.MaxValue, shown);
        await runtime.PollOnceAsync();
        Assert.Equal(1, mouse.Calls);
        runtime.ObserveInput(0, shown); // Windows tick wrapped
        await runtime.PollOnceAsync();
        Assert.Equal(2, mouse.Calls);
        time.Advance(4.9);
        runtime.ObserveInput(1, shown);
        await runtime.PollOnceAsync();
        Assert.Equal(2, mouse.Calls);
        mouse.Status = mouse.Status with { Online = true };
        time.Advance(.1);
        runtime.ObserveInput(1, shown);
        var snapshot = await runtime.PollOnceAsync();
        Assert.True(snapshot.Statuses.Single(s => s.Key == mouse.Status.Key).Online);
        time.Advance(10);
        runtime.ObserveInput(2, shown);
        await runtime.PollOnceAsync();
        Assert.Equal(3, mouse.Calls);
        Assert.Equal(1, other.Calls);
    }

    [Fact]
    public async Task InputWakeWaitsForAFreeReaderAndStartsCooldownOnAdmission()
    {
        var time = new Time();
        var busy = new FakeProvider("busy") { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var mouse = new FakeProvider("mouse");
        mouse.Status = mouse.Status with { Online = false, WakeOnInput = true };
        using var runtime = new PollingCoordinator([new(busy), new(mouse, TimeSpan.FromSeconds(60))],
            time, maxConcurrentReaders: 1);
        runtime.SetProviderEnabled("busy", false);
        await runtime.PollOnceAsync();
        string[] shown = [mouse.Status.Key];
        runtime.ObserveInput(1, shown);
        runtime.SetProviderEnabled("busy", true);
        var occupied = runtime.PollOnceAsync();
        runtime.ObserveInput(2, shown);
        await runtime.PollOnceAsync();
        Assert.Equal(1, mouse.Calls);

        var woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Updated += snapshot =>
        {
            if (snapshot.FreshKeys.Contains(mouse.Status.Key)) woken.TrySetResult();
        };
        time.Advance(6);
        busy.Gate.SetResult([]);
        await occupied;
        await woken.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, mouse.Calls);
        runtime.ObserveInput(3, shown);
        await runtime.PollOnceAsync();
        Assert.Equal(2, mouse.Calls);
        Assert.Equal(1, busy.Calls);
    }

    [Fact]
    public async Task InputRespectsQuietPauseDisableMissingTicksAndFailureBackoff()
    {
        var time = new Time();
        var mouse = new FakeProvider("mouse");
        mouse.Status = mouse.Status with { Online = false, WakeOnInput = true };
        using var runtime = Runtime(time, mouse);
        string[] shown = [mouse.Status.Key];
        async Task Sample(uint? tick)
        {
            runtime.ObserveInput(tick, shown);
            await runtime.PollOnceAsync();
        }
        await Sample(1);
        runtime.SetRefreshEnabled(false);
        await Sample(2);
        runtime.SetRefreshEnabled(true);
        await Sample(2);
        await Sample(null);
        await Sample(4);
        Assert.Equal(1, mouse.Calls);
        mouse.Status = mouse.Status with { PollingPaused = true };
        await Sample(5);
        time.Advance(6);
        await Sample(6);
        Assert.Equal(2, mouse.Calls);
        mouse.Status = mouse.Status with { PollingPaused = false, WakeOnInput = false };
        runtime.RequestRefresh();
        await Sample(7);
        await Sample(8);
        Assert.Equal(3, mouse.Calls);
        mouse.Gate = new();
        mouse.Gate.SetException(new IOException("read failed"));
        runtime.RequestRefresh();
        await Sample(9);
        await Sample(10);
        runtime.SetProviderEnabled("mouse", false);
        time.Advance(60);
        await Sample(11);
        Assert.Equal(4, mouse.Calls);
    }

    [Fact]
    public void WindowsProvidesAnInputTimestamp() =>
        Assert.NotNull(HaloBattery.Tray.Shell.TrayApplication.LastInputTick());

    [Fact]
    public async Task TargetedRefreshPollsOnlyOptedInProvider()
    {
        var time = new Time(); var fast = new FakeProvider("atk_n9") { RefreshInterval = 5 }; var normal = new FakeProvider("other");
        using var runtime = Runtime(time, fast, normal);
        await runtime.PollOnceAsync();
        time.Advance(4.9); await runtime.PollOnceAsync();
        Assert.Equal(1, fast.Calls);
        time.Advance(0.1); await runtime.PollOnceAsync();
        Assert.Equal(2, fast.Calls);
        Assert.Equal(1, normal.Calls);
    }

    [Fact]
    public async Task RefreshRespectsQuietDisabledAndReceiverRemoval()
    {
        var time = new Time(); var provider = new FakeProvider("atk_n9") { RefreshInterval = 5 };
        using var runtime = Runtime(time, provider);
        await runtime.PollOnceAsync();
        runtime.SetRefreshEnabled(false);
        Assert.Equal(1, runtime.SetProviderEnabled("atk_n9", true));   // a settings refresh keeps the quiet policy
        Assert.False(runtime.RefreshEnabled);
        time.Advance(10); await runtime.PollOnceAsync();
        Assert.Equal(1, provider.Calls);
        runtime.SetRefreshEnabled(true); await runtime.PollOnceAsync();
        Assert.Equal(2, provider.Calls);
        runtime.SetProviderEnabled("atk_n9", false);
        time.Advance(10); await runtime.PollOnceAsync();
        Assert.Equal(2, provider.Calls);
        provider.RefreshInterval = null;          // the receiver was unplugged
        runtime.SetProviderEnabled("atk_n9", true); await runtime.PollOnceAsync();
        Assert.Equal(3, provider.Calls);
        time.Advance(10); await runtime.PollOnceAsync();
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task RefreshNeverDuplicatesAnInflightPoll()
    {
        var time = new Time(); var provider = new FakeProvider("atk_n9") { RefreshInterval = 5 };
        using var runtime = Runtime(time, provider);
        await runtime.PollOnceAsync();
        provider.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        time.Advance(5);
        var pending = runtime.PollOnceAsync();
        for (int i = 0; i < 200 && Volatile.Read(ref provider.Calls) < 2; i++) await Task.Delay(10);
        Assert.Equal(2, provider.Calls);
        for (int i = 0; i < 20; i++) await runtime.PollOnceAsync();
        Assert.Equal(2, provider.Calls);
        provider.Gate.SetResult([]);
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(0.0)] [InlineData(1.0)] [InlineData(2.4)] [InlineData(60.5)] [InlineData(-5.0)] [InlineData(double.NaN)] [InlineData(double.PositiveInfinity)] [InlineData(double.NegativeInfinity)]
    public async Task InvalidRefreshMetadataCannotScheduleATightLoop(double interval)
    {
        Assert.Null(PollingCoordinator.ValidRefreshInterval(interval));
        var time = new Time(); var provider = new FakeProvider("atk_n9") { RefreshInterval = interval };
        using var runtime = Runtime(time, provider);
        await runtime.PollOnceAsync();
        time.Advance(100); await runtime.PollOnceAsync();
        Assert.Equal(1, provider.Calls);
    }

    [Theory]
    [InlineData(2.5)] [InlineData(5.0)] [InlineData(15.0)] [InlineData(60.0)]
    public void ValidBoundsAreKept(double interval) => Assert.Equal(interval, PollingCoordinator.ValidRefreshInterval(interval));

    [Fact]
    public async Task AFailedPollKeepsItsBackoffInsteadOfRefreshing()
    {
        var time = new Time(); var provider = new FakeProvider("atk_n9") { RefreshInterval = 5 };
        using var runtime = Runtime(time, provider);
        await runtime.PollOnceAsync();
        provider.Gate = new(); provider.Gate.SetException(new IOException("unplugged"));
        time.Advance(5); await runtime.PollOnceAsync();
        Assert.Equal(2, provider.Calls);
        provider.Gate = null;
        time.Advance(4.9); await runtime.PollOnceAsync();    // the first failure backs off five seconds
        Assert.Equal(2, provider.Calls);
        time.Advance(0.1); await runtime.PollOnceAsync();
        Assert.Equal(3, provider.Calls);
    }
}
