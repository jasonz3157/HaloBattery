using HaloBattery.Core.Abstractions;
using HaloBattery.Core.History;

namespace HaloBattery.Tests;

public sealed class RecentForecastTests
{
    private const double Hour = 3600, Now = 100 * Hour;
    private static readonly DeviceStatus Mouse = new("m", "Mouse", 65);
    private sealed class Clock : IClock { public double UnixSeconds => Now; }

    private static BatteryHistory Cycle(DayHistory recent)
    {
        var cycle = new BatteryHistory(clock: new Clock(), recent: recent);
        // 10 percentage points in six active hours, i.e. 39 h left at 65%.
        for (int i = 0; i <= 60; i++)
            cycle.Record("m", 75 - i / 6, false, true, Now - 30 * Hour + i * 360);
        return cycle;
    }

    private static void Observe(DayHistory day, DeviceStatus status, double from, double to, int step = 600)
    {
        for (double t = Now - from * Hour; t <= Now - to * Hour; t += step) day.Observe(status, t);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(600)]
    public void FlatMorningSlowsDischargeRegardlessOfPollFrequencyAndSurvivesRestart(int step)
    {
        var day = new DayHistory();
        var cycle = Cycle(day);
        Assert.Equal(39, cycle.SecondsLeft("m", 65)!.Value / Hour, 8);
        Observe(day, Mouse, 4, 0, step);
        var loaded = new DayHistory();
        loaded.LoadJson(day.SnapshotJson(), Now);
        var seconds = cycle.SecondsLeft("m", 65)!.Value;
        Assert.Equal(seconds, Cycle(loaded).SecondsLeft("m", 65));
        Assert.Equal(39 * (48 + 3.75) / 48, seconds / Hour, 8);
        var model = DayModelBuilder.Build(Mouse, "Mouse", loaded.TimelineSnapshot("m", Now), seconds, "zh-CN", false);
        Assert.Equal(65 - 16 * 65 / 42.046875, model.ForecastEndLevel!.Value, 8);
        Assert.Contains("活跃时间", model.InfoBody);
        var forecast = model.Bins.Where(b => b.Forecast).ToArray();
        Assert.Equal(31, forecast.Length);
        for (int i = 0; i < forecast.Length; i++)
            Assert.Equal(65 * (1 - (.75 + i * .5) / 42.046875), forecast[i].Level!.Value, 8);
    }

    [Fact]
    public void APlateauOrAQuantizedDropCannotMoveTheCycleRateByMoreThanTenPercent()
    {
        var day = new DayHistory();
        var cycle = Cycle(day);
        double baseline = cycle.Rate("m")!.Value;
        Observe(day, Mouse with { Level = 95 }, 8, 0);
        Assert.Equal(.90 * baseline, cycle.Rate("m")!.Value, 10);
        day.Observe(Mouse, Now);
        Assert.Equal(1.10 * baseline, cycle.Rate("m")!.Value, 10);
    }

    [Fact]
    public void SleepScalesOnlyTheWallClockProjectionAndStopsAtEmpty()
    {
        var day = new DayHistory();
        Observe(day, Mouse with { Online = false, Asleep = true }, 7, 3);
        Observe(day, Mouse, 3, 0);
        var snapshot = day.TimelineSnapshot("m", Now);
        Assert.Equal(.5, snapshot.ActiveFraction);
        var model = DayModelBuilder.Build(Mouse, "Mouse", snapshot, 10 * Hour, "en", false);
        Assert.Equal("About 10 h of use left", model.Remaining);
        Assert.Equal(13, model.ForecastEndLevel!.Value, 8);
        Assert.Equal(65 * (1 - .75 / 20), model.Bins[17].Level!.Value, 8);
        var shortLife = DayModelBuilder.Build(Mouse, "Mouse", snapshot, 4 * Hour, "en", false);
        Assert.Equal(2d / 3, shortLife.ForecastEnd!.Value, 9);
        Assert.Equal(0, shortLife.ForecastEndLevel);
        Assert.DoesNotContain(shortLife.Bins.Skip(32), b => b.Forecast);
    }

    [Fact]
    public void GapsStaleReadingsAndOtherDevicesCannotImplyUseOrSleep()
    {
        var day = new DayHistory();
        Observe(day, Mouse, 30, 24);
        Observe(day, Mouse with { Key = "other" }, 8, 0);
        Observe(day, Mouse with { ChargingKnown = false }, 7, 6);
        Observe(day, Mouse with { PollingStale = true }, 5, 4);
        Observe(day, Mouse with { PollingPaused = true }, 3, 2);
        Observe(day, Mouse with { Approx = "about 65%" }, 1, 0);
        Assert.Equal(1, day.TimelineSnapshot("m", Now).ActiveFraction);
        Assert.Equal(39, Cycle(day).SecondsLeft("m", 65)!.Value / Hour, 8);
        Assert.Null(new BatteryHistory(clock: new Clock(), recent: day).Rate("other"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChargingOrLargeRiseDiscardsOldDischarge(bool charging)
    {
        var day = new DayHistory();
        Observe(day, Mouse with { Level = 60 }, 6, 5);
        Observe(day, Mouse with { Level = 40 }, 5, 4);
        if (charging) Observe(day, Mouse with { Level = 40, Charging = true }, 4, 3);
        var current = Mouse with { Level = charging ? 40 : 65 };
        Observe(day, current, 2, 0);
        var clean = new DayHistory();
        Observe(clean, current, 2, 0);
        Assert.Equal(Cycle(clean).Rate("m"), Cycle(day).Rate("m"));
    }

    [Fact]
    public void RecentDropsWeighMoreAndChangesAcrossMissingIntervalsDoNotCount()
    {
        double Rate(int dropHour)
        {
            var day = new DayHistory();
            Observe(day, Mouse with { Level = 70 }, 8, dropHour);
            Observe(day, Mouse, dropHour, 0);
            return Cycle(day).Rate("m")!.Value;
        }
        Assert.True(Rate(1) > Rate(7));
        var gap = new DayHistory();
        Observe(gap, Mouse with { Level = 80 }, 8, 6);
        Observe(gap, Mouse, 4, 2);
        var flat = new DayHistory();
        Observe(flat, Mouse, 8, 6);
        Observe(flat, Mouse, 4, 2);
        Assert.Equal(Cycle(flat).Rate("m"), Cycle(gap).Rate("m"));
        Assert.Equal(1, gap.TimelineSnapshot("m", Now).ActiveFraction);
    }

    [Fact]
    public void NoForecastForInvalidOrUntrustedCurrentState()
    {
        var day = new DayHistory();
        Observe(day, Mouse, 4, 0);
        var snapshot = day.TimelineSnapshot("m", Now);
        foreach (var status in new[] { Mouse with { Level = null }, Mouse with { Level = 0 },
            Mouse with { Level = 101 }, Mouse with { Level = -1 }, Mouse with { Full = true, Level = 100 },
            Mouse with { Asleep = true }, Mouse with { Charging = true }, Mouse with { ChargingKnown = false },
            Mouse with { PollingStale = true }, Mouse with { PollingPaused = true }, Mouse with { Approx = "about 65%" } })
        {
            var model = DayModelBuilder.Build(status, "Mouse", snapshot, 39 * Hour, "en", false);
            Assert.Null(model.ForecastEndLevel);
            Assert.DoesNotContain(model.Bins, bin => bin.Forecast);
        }
    }
}
