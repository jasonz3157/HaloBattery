using System.Text.Json.Nodes;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.History;
using HaloBattery.Core.Localization;
using HaloBattery.Tray.Interprocess;

namespace HaloBattery.Tests;

public sealed class DailyBatteryTests
{
    private const double Hour = 3600, Day = 24 * Hour;
    private static readonly double Now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    private static readonly DeviceStatus Mouse = new("m", "Mouse", 50, Kind: "mouse");
    private sealed class Clock : IClock { public double UnixSeconds => Now; }

    private static void Use(DayHistory history, int daysAgo, double hours, DeviceStatus? status = null, int step = 600)
    {
        double start = Now - daysAgo * Day;
        for (int i = 0; i * step <= hours * Hour; i++) history.Observe(status ?? Mouse, start + i * step);
    }

    private static BatteryDayData Card(DayHistory history, double seconds = 240 * Hour, string language = "zh-CN",
        TimeZoneInfo? zone = null)
    {
        var snapshot = history.TimelineSnapshot(Mouse.Key, Now, zone);
        return DayModelBuilder.Build(Mouse, Mouse.Name, snapshot, seconds, language, false, timezone: zone ?? TimeZoneInfo.Utc);
    }

    [Theory]
    [InlineData(4, 60)]
    [InlineData(6, 40)]
    [InlineData(8, 30)]
    public void LongLivedMouseUsesMeasuredDaysInCardTooltipStatusAndProjection(int hours, int days)
    {
        var history = new DayHistory(zone: TimeZoneInfo.Utc);
        Use(history, 31, 1);
        Use(history, 8, hours - 2);
        Use(history, 5, hours, step: 60);
        Use(history, 3, hours + 2);
        history.Observe(Mouse, Now);
        var cycle = new BatteryHistory(clock: new Clock(), recent: history);
        // Three percentage points in 14.4 active hours => 240 active hours at 50%.
        for (int i = 0; i <= 144; i++)
            cycle.Record("m", 53 - i / 48, false, true, Now - 144 * 360 + i * 360);

        var estimate = cycle.Estimate("m", 50)!.Value;
        Assert.True(estimate.InDays);
        Assert.Equal(240 * Hour, estimate.ActiveSeconds, 6);
        Assert.Equal(days * Day, estimate.Seconds, 6);
        Assert.Equal($"about {days} days of use left", new Localizer().FormatLeft(estimate.Seconds, "en", estimate.InDays));
        var snapshot = history.TimelineSnapshot("m", Now) with { ActiveFraction = .25 };
        var card = DayModelBuilder.Build(Mouse, Mouse.Name, snapshot, estimate.ActiveSeconds, "zh-CN", false);
        Assert.Equal($"预计还可使用 {days} 天", card.Remaining);
        Assert.Contains($"日均使用 {hours} 小时", card.InfoBody);
        Assert.Equal(50 * (1 - 16d / (24 * days)), card.ForecastEndLevel!.Value, 8);
    }

    [Fact]
    public void ShortIncompleteOrMissingDaysDoNotInventACalendarEstimate()
    {
        var history = new DayHistory(zone: TimeZoneInfo.Utc);
        Use(history, 30, 9);
        Use(history, 11, 6, Mouse with { Online = false });
        Use(history, 10, 4);
        Use(history, 9, 8, Mouse with { Key = "other" });
        Use(history, 8, 2, Mouse with { Charging = true });
        Use(history, 7, 2, Mouse with { PollingPaused = true });
        Use(history, 6, 2, Mouse with { Approx = "about 50%" });
        Use(history, 5, 2, Mouse with { ChargingKnown = false });
        Use(history, 4, 2, Mouse with { PollingStale = true });
        Use(history, 3, 2, Mouse with { Level = null });
        Use(history, 2, .25, step: 60);
        Use(history, 1, 4);
        history.Observe(Mouse, Now - 4 * Hour);
        history.Observe(Mouse, Now - Hour);
        history.Observe(Mouse, Now);
        Assert.Null(history.AverageDailySeconds("m", Now));
        Assert.Equal("预计还可使用 240 小时", Card(history).Remaining);
        Assert.Equal("预计还可使用 2 小时", Card(history, 2 * Hour).Remaining);
        Assert.Empty(Card(history).LastFull);
    }

    [Fact]
    public void CountVerifiedSleepButNeverFillGapsOrToday()
    {
        var history = new DayHistory(zone: TimeZoneInfo.Utc);
        Use(history, 7, 6);
        Use(history, 4, 6);
        Use(history, 3, 4, Mouse with { Asleep = true, Online = false });
        history.Observe(Mouse, Now - 2 * Day);
        history.Observe(Mouse, Now - 2 * Day + Hour);
        for (int i = 60; i >= 0; i--) history.Observe(Mouse, Now - 600 * i);
        Assert.Equal(4 * Hour, history.AverageDailySeconds("m", Now));
        Assert.Equal("预计还可使用 60 天", Card(history).Remaining);
        Assert.Equal("预计还可使用 2 小时", Card(history, 2 * Hour).Remaining);
    }

    [Fact]
    public void TotalsSurviveSegmentChurnRekeyAndRestartForSixMonths()
    {
        var history = new DayHistory(zone: TimeZoneInfo.Utc);
        history.Observe(Mouse with { Charging = true, Level = 100 }, Now - 175 * Day);
        for (int d = 170; d >= 1; d--)
        {
            Use(history, d, 4);
            Use(history, d, 4, Mouse with { Key = "unrelated" });
            for (int i = 0; i < 16; i++)
                history.Observe(Mouse with { Level = 50 - i % 2 }, Now - d * Day + 5 * Hour + i * 30);
        }
        // The short extra interval is measured, but the hour before it is not.
        double daily = 4 * Hour + 15 * 30;
        var json = history.SnapshotJson();
        var root = JsonNode.Parse(json)!;
        Assert.Equal(4 * DayHistory.MaxSegments, root["devices"]!["m"]!.AsArray().Count);
        Assert.Equal(4 * 170, root["usage"]!["m"]!["days"]!.AsArray().Count);
        var copy = new DayHistory(zone: TimeZoneInfo.Utc);
        copy.LoadJson(json, Now);
        Assert.True(copy.MigrateDeviceKeys(new Dictionary<string, string> { ["m"] = "mouse" }));
        Assert.Equal(daily, copy.AverageDailySeconds("mouse", Now));
        Assert.Equal(Now - 175 * Day, copy.TimelineSnapshot("mouse", Now).LastFull);
        Assert.Null(copy.AverageDailySeconds("m", Now));
        Assert.Null(copy.TimelineSnapshot("unrelated", Now).LastFull);
        Assert.Null(copy.AverageDailySeconds("mouse", Now + 29 * Day));
    }

    [Fact]
    public void LocalMidnightSplitsAnIntervalWithoutCountingItTwice()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Fixture+8", TimeSpan.FromHours(8), "Fixture", "Fixture");
        var history = new DayHistory(zone: zone);
        Use(history, 6, 1);
        Use(history, 5, 1);
        double midnight = Now - 2 * Day + 4 * Hour;
        for (int i = -6; i <= 6; i++) history.Observe(Mouse, midnight + i * 600 + 120);
        Assert.Equal(Hour, history.AverageDailySeconds("m", Now));
    }

    [Fact]
    public void LastFullIsFirstConfirmedReadingAcrossReconnectAndRestart()
    {
        var history = new DayHistory(zone: TimeZoneInfo.Utc);
        var full = Mouse with { Charging = true, Level = 100 };
        history.Observe(full, Now - 3 * Hour);
        history.Observe(full with { Online = false, Asleep = true }, Now - 2 * Hour);
        history.Observe(full, Now - Hour);
        var copy = new DayHistory(zone: TimeZoneInfo.Utc);
        copy.LoadJson(history.SnapshotJson(), Now);
        copy.Observe(full, Now - 600);
        Assert.Equal(Now - 3 * Hour, copy.TimelineSnapshot("m", Now).LastFull);
        var zone = TimeZoneInfo.CreateCustomTimeZone("Fixture+8", TimeSpan.FromHours(8), "Fixture", "Fixture");
        Assert.Equal("上次充满 2026-12-28 17:00", Card(copy, zone: zone).LastFull);
        copy.Observe(Mouse, Now - 300);
        copy.Observe(Mouse with { Full = true, Level = 95 }, Now);
        Assert.Equal(Now, copy.TimelineSnapshot("m", Now).LastFull);
        Assert.Equal("上次充满 2026-12-28 12:00", Card(copy).LastFull);
    }

    [Fact]
    public void IgnoreUntrustedFullAndUnpluggedHundredUnlessChargingWasObservedContinuously()
    {
        var history = new DayHistory();
        var full = Mouse with { Charging = true, Level = 100, Full = true };
        var unplugged = Mouse with { Level = 100 };
        foreach (var status in new[] { full with { Online = false }, full with { Asleep = true },
            full with { ChargingKnown = false }, full with { PollingPaused = true }, full with { PollingStale = true },
            full with { Level = null }, full with { Level = 0 }, full with { Level = 101 }, full with { Approx = "about 100%" }, unplugged })
            history.Observe(status, Now - 3 * Hour);
        var charging = Mouse with { Charging = true, Level = 99 };
        history.Observe(charging, Now - 2 * Hour);
        history.Observe(unplugged, Now - Hour);
        Assert.Null(history.TimelineSnapshot("m", Now).LastFull);
        history.Observe(charging, Now - 300);
        history.Observe(unplugged, Now);
        Assert.Equal(Now, history.TimelineSnapshot("m", Now).LastFull);
    }

    [Fact]
    public void ExistingProfilesRebuildTotalsAndRejectPoisonedSupplementalData()
    {
        var history = new DayHistory(zone: TimeZoneInfo.Utc);
        history.Observe(Mouse with { Charging = true, Level = 100 }, Now - 5 * Day);
        for (int d = 4; d > 1; d--) Use(history, d, 4);
        var v1 = JsonNode.Parse(history.SnapshotJson())!.AsObject();
        v1.Remove("usage");
        var copy = new DayHistory(zone: TimeZoneInfo.Utc);
        copy.LoadJson(v1.ToJsonString(), Now);
        Assert.Equal(4 * Hour, copy.AverageDailySeconds("m", Now));
        Assert.Equal(Now - 5 * Day, copy.TimelineSnapshot("m", Now).LastFull);
        v1["usage"] = new JsonObject { ["m"] = new JsonObject
            { ["lastFull"] = Now + 60, ["days"] = new JsonArray(1, 123456, 10, 90) } };
        copy.LoadJson(v1.ToJsonString(), Now);
        Assert.Equal(4 * Hour, copy.AverageDailySeconds("m", Now));
        Assert.Null(copy.TimelineSnapshot("m", Now).LastFull);
    }

    [Fact]
    public void EveryLocaleAndTheSettingsWireCarryTheFullTimestampAndDailyEstimate()
    {
        var history = new DayHistory(zone: TimeZoneInfo.Utc);
        history.Observe(Mouse with { Charging = true, Level = 100 }, Now - 5 * Day);
        for (int d = 4; d > 1; d--) Use(history, d, 4);
        foreach (var language in new Localizer().Languages.Keys)
        {
            var card = Card(history, language: language);
            Assert.Contains("60", card.Remaining);
            Assert.Contains("4", card.InfoBody);
            Assert.Contains("2026-12-23 12:00", card.LastFull);
            Assert.DoesNotContain("{", card.InfoBody + card.LastFull);
            var dto = new TrayRuntimeSnapshot();
            dto.DeviceDetails["m"] = new() { Day = card };
            var roundTrip = RuntimeWire.ReadSnapshot(RuntimeWire.ToNode(dto)).DeviceDetails["m"].Day!;
            Assert.Equal(card.LastFull, roundTrip.LastFull);
            Assert.Equal(card.Remaining, roundTrip.Remaining);
        }
    }
}
