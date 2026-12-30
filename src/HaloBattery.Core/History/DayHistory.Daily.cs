using System.Text.Json.Nodes;

namespace HaloBattery.Core.History;

public sealed partial class DayHistory
{
    public double? AverageDailySeconds(string key, double now)
    {
        lock (gate)
            return Timestamp(now) ? devices.GetValueOrDefault(key)?.AverageDailySeconds(now, Zone) : null;
    }

    // Keep totals independently of the short chart segments. A mouse can
    // alternate between sleep and use hundreds of times per charge.
    private sealed class DeviceLog
    {
        private const int AverageDays = 28;
        private const int Active = Online | Known;
        private const int OnPower = Active | Charging;
        public readonly List<Segment> Rows = [];
        public bool Live;
        public double? LastFull { get; private set; }
        private bool fullHeld;

        private sealed class DayTotal(int day)
        {
            public readonly int Day = day;
            public double ActiveSeconds, ObservedSeconds;
            public int LastLevel;
        }
        private readonly List<DayTotal> days = [];

        private static int LocalDay(double seconds, TimeZoneInfo zone) =>
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Instant(seconds), zone).Date).DayNumber;

        public void Accumulate(Segment row, double start, double end, TimeZoneInfo zone)
        {
            // Only a continuous, measured interval contributes. Confirmed
            // sleep can account for a quiet day. A missing reading cannot.
            if (row.Level < 0 || (row.Flags & (Known | Coarse | Charging)) != Known) return;
            bool active = row.Flags == Active;
            if (!active && (row.Flags & Asleep) == 0) return;
            while (start < end)
            {
                var local = TimeZoneInfo.ConvertTime(Instant(start), zone);
                int day = DateOnly.FromDateTime(local.Date).DayNumber;
                double stop = end;
                if (day != LocalDay(end, zone))
                {
                    var midnight = local.Date.AddDays(1);
                    stop = Math.Min(end, new DateTimeOffset(midnight, zone.GetUtcOffset(midnight)).ToUnixTimeSeconds());
                    if (stop <= start) break;
                }
                if (days.Count == 0 || days[^1].Day < day)
                {
                    days.RemoveAll(d => d.Day <= day - RetentionDays);
                    days.Add(new DayTotal(day));
                }
                var total = days[^1];
                if (total.Day != day) break;
                total.ObservedSeconds += stop - start;
                if (active) total.ActiveSeconds += stop - start;
                total.LastLevel = row.Level;
                start = stop;
            }
        }

        public double? AverageDailySeconds(double now, TimeZoneInfo zone)
        {
            int today = LocalDay(now, zone), count = 0;
            double active = 0;
            for (int i = days.Count - 1; i >= 0 && days[i].Day >= today - AverageDays; i--)
            {
                var day = days[i];
                if (day.Day >= today || day.ObservedSeconds < BatteryHistory.MinSpan) continue;
                active += day.ActiveSeconds;
                count++;
            }
            return count >= 3 && active >= BatteryHistory.MinSpan ? Math.Min(86400, active / count) : null;
        }

        public void ObservePower(int level, int flags, bool full, double now, Segment? previous)
        {
            if (level < 0 || flags is not (Active or OnPower)) return;
            // Some receivers stop reporting charging at 100%. Require an
            // adjacent charging observation in that case, never a bare 100%.
            bool reachedFull = (full && level > 0) || level == 100 && (flags == OnPower ||
                previous is { Flags: OnPower, Level: >= 0 and < 100 });
            if (reachedFull)
            {
                if (!fullHeld) LastFull = now;
                fullHeld = true;
            }
            else if (level < 100 && (flags == Active || level <= 100 - BatteryHistory.ResetRise))
                fullHeld = false;
        }

        public JsonObject Snapshot()
        {
            var totals = new JsonArray();
            foreach (var day in days)
            {
                totals.Add((JsonNode)day.Day);
                totals.Add((JsonNode)Math.Round(day.ActiveSeconds, 3));
                totals.Add((JsonNode)Math.Round(day.ObservedSeconds, 3));
                totals.Add((JsonNode)day.LastLevel);
            }
            return new() { ["days"] = totals, ["lastFull"] = LastFull, ["fullHeld"] = fullHeld };
        }

        public void Restore(JsonObject? data, double now, TimeZoneInfo zone)
        {
            if (data?["lastFull"] is JsonValue stamp && stamp.TryGetValue<double>(out var full) &&
                Timestamp(full) && full <= Rows[^1].End)
            {
                LastFull = full;
                fullHeld = data["fullHeld"] is JsonValue held && held.TryGetValue<bool>(out bool value) && value;
            }
            if (data?["days"] is JsonArray totals && ReadDays(totals, LocalDay(now, zone))) return;

            // Migrate the bounded v1 observations once, without adding a
            // connection between the last persisted reading and this run.
            days.Clear();
            Segment? previous = null;
            foreach (var row in Rows)
            {
                if (data is null)
                    ObservePower(row.Level, row.Flags, false, row.Start, previous?.End == row.Start ? previous : null);
                Accumulate(row, Math.Max(now - Retention, row.Start), row.End, zone);
                previous = row;
            }
        }

        private bool ReadDays(JsonArray totals, int today)
        {
            if (totals.Count % 4 != 0 || totals.Count > RetentionDays * 4) return false;
            int previous = -1;
            for (int i = 0; i < totals.Count; i += 4)
            {
                if (totals[i] is not JsonValue date || !date.TryGetValue<int>(out int day) || day <= previous || day > today ||
                    totals[i + 1] is not JsonValue use || !use.TryGetValue<double>(out double active) || !double.IsFinite(active) ||
                    totals[i + 2] is not JsonValue span || !span.TryGetValue<double>(out double observed) || !double.IsFinite(observed) ||
                    active < 0 || active > observed || observed is < 0 or > 25 * 3600 ||
                    totals[i + 3] is not JsonValue percent || !percent.TryGetValue<int>(out int level) || level is < 0 or > 100)
                    return false;
                if (day > today - RetentionDays)
                    days.Add(new(day) { ActiveSeconds = active, ObservedSeconds = observed, LastLevel = level });
                previous = day;
            }
            return true;
        }
    }
}
