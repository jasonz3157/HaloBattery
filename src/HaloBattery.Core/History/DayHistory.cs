using System.Text;
using System.Text.Json.Nodes;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Config;

namespace HaloBattery.Core.History;

public sealed record DayBin(double? Level = null, double Coverage = 0, double? ChargingFraction = null,
    bool Charging = false, bool Approximate = false, bool ChargingKnown = true, bool Observed = false, bool Forecast = false);
public sealed record DaySnapshot(double Start, double End, double Now, DayBin[] Bins)
{
    public bool RollingTimeline { get; init; }
    public double ActiveFraction { get; init; } = 1;
}

/// <summary>Wall-clock coverage for the chart and recent discharge observations.</summary>
public sealed class DayHistory(string? path = null, Func<bool>? canWrite = null)
{
    public const double MaxGap = 600, Retention = 172800, SaveEvery = 300;
    public const int MaxDevices = 128, MaxSegments = 512, MaxFileBytes = 4194304;
    private const int Online = 1, Charging = 2, Known = 4, Coarse = 8, Asleep = 16;
    private sealed record Segment(double Start, double End, int Level, int Flags);
    private readonly object gate = new();
    private readonly Dictionary<string, List<Segment>> devices = new(StringComparer.Ordinal);
    private readonly HashSet<string> live = new(StringComparer.Ordinal);
    private readonly Func<bool> writeAllowed = canWrite ?? (() => true);
    private double saved;
    public bool Dirty { get; private set; }
    public int DeviceCount { get { lock (gate) return devices.Count; } }
    private static bool Timestamp(double value) => double.IsFinite(value) && value is >= 0 and <= 253402214400;
    private void Prune(double now)
    {
        foreach (string key in devices.Keys.ToArray())
        {
            var rows = devices[key]; rows.RemoveAll(s => s.End < now - Retention);
            if (rows.Count == 0) { devices.Remove(key); live.Remove(key); }
        }
        while (devices.Count > MaxDevices)
        {
            string key = devices.MinBy(p => p.Value[^1].End).Key; devices.Remove(key); live.Remove(key);
        }
    }
    public void Observe(DeviceStatus status, double now, bool asleep = false)
    {
        if (status.PollingStale || status.PollingPaused)
        {
            Record(status.Key, null, false, false, now, chargingKnown: false);
            return;
        }
        Record(status.Key, status.Level, status.Charging || status.Full, status.Online, now,
            status.ChargingKnown, asleep || status.Asleep, status.IsCoarseReading);
    }
    public void Record(string key, int? level, bool charging, bool online, double now, bool chargingKnown = true, bool asleep = false, bool coarse = false)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 512 || !Timestamp(now)) return;
        int flags = (online ? Online : 0) | (charging ? Charging : 0) | (chargingKnown ? Known : 0) | (coarse ? Coarse : 0) | (asleep ? Asleep : 0);
        int value = level is >= 0 and <= 100 ? level.Value : -1;
        lock (gate)
        {
            Prune(now);
            if (!devices.TryGetValue(key, out var rows)) devices[key] = rows = [];
            if (rows.Count > 0 && now < rows[^1].End) return;
            bool continuous = rows.Count > 0 && live.Contains(key) && now - rows[^1].End <= MaxGap;
            bool same = rows.Count > 0 && rows[^1].Level == value && rows[^1].Flags == flags;
            if (continuous) rows[^1] = rows[^1] with { End = now };
            if (!continuous || !same) rows.Add(new(now, now, value, flags));
            if (rows.Count > MaxSegments) rows.RemoveRange(0, rows.Count - MaxSegments);
            live.Add(key); Dirty = true; Prune(now);
        }
    }
    public bool MigrateDeviceKeys(IReadOnlyDictionary<string, string> aliases)
    {
        bool changed = false;
        lock (gate)
        {
            foreach (var (oldKey, newKey) in aliases)
            {
                if (oldKey == newKey || string.IsNullOrEmpty(newKey) || newKey.Length > 512 || !devices.Remove(oldKey, out var rows)) continue;
                devices.TryAdd(newKey, rows); live.Remove(oldKey); live.Remove(newKey); changed = true;
            }
            Dirty |= changed; return changed;
        }
    }
    // Measure elapsed coverage, not poll counts. A plateau contributes all its
    // observed time even though the on-disk history stores only one segment.
    private readonly record struct Usage(double WeightedSeconds, double WeightedDrop, double ActiveFraction);
    private static Usage RecentUsage(IReadOnlyList<Segment> rows, double now)
    {
        const double day = 86400, hour = 3600;
        double start = now - day, active = 0, idle = 0, seconds = 0, drop = 0;
        double Weight(double time) => 1 - .75 * ((now - time) / day);
        double lastEnd = -1;
        int? low = null;
        foreach (var row in rows)
        {
            if (row.End <= start || row.Start > now) continue;
            double a = Math.Max(start, row.Start), b = Math.Min(now, row.End);
            if ((row.Flags & (Known | Charging)) == (Known | Charging))
            {
                seconds = drop = 0;
                low = null;
                lastEnd = -1;
                continue;
            }
            if ((row.Flags & (Online | Asleep)) != Online || row.Level < 0 ||
                (row.Flags & (Known | Coarse | Charging)) != Known)
            {
                if ((row.Flags & Asleep) != 0 || ((row.Flags & Online) == 0 && row.Level >= 0))
                    idle += b - a;
                lastEnd = -1;
                continue;
            }
            if (low is int previous && row.Level >= previous + BatteryHistory.ResetRise)
            {
                seconds = drop = 0;
                low = null;
            }
            // A drop across a gap cannot be attributed to time we observed.
            // Ignore small upward jitter until the level falls below the low.
            if (lastEnd != a || low is null) low = row.Level;
            if (row.Level < low.Value)
            {
                drop += (low.Value - row.Level) * Weight(a);
                low = row.Level;
            }
            active += b - a;
            seconds += (b - a) * Weight((a + b) / 2);
            lastEnd = b;
        }
        // Start with one hour of activity so a brief sleep cannot dominate.
        return new(seconds, drop, (active + hour) / (active + idle + hour));
    }

    internal double BlendRate(string key, double now, double cycleRate)
    {
        lock (gate)
        {
            if (!Timestamp(now) || !devices.TryGetValue(key, out var rows)) return cycleRate;
            var usage = RecentUsage(rows, now);
            if (usage.WeightedSeconds < BatteryHistory.MinSpan) return cycleRate;
            // Give the established discharge rate two hours of weight. Bound
            // the correction for quantized levels and sudden reporting steps.
            const double prior = 2 * 3600;
            double blended = (cycleRate * prior + usage.WeightedDrop) / (prior + usage.WeightedSeconds);
            return Math.Clamp(blended, cycleRate * .25, cycleRate * 3);
        }
    }

    internal static DateTimeOffset Instant(double seconds) => DateTimeOffset.UnixEpoch.AddSeconds(seconds);
    public DaySnapshot Snapshot(string key, double now, TimeZoneInfo? timezone = null)
    {
        if (!Timestamp(now)) throw new ArgumentOutOfRangeException(nameof(now));
        var tz = timezone ?? TimeZoneInfo.Local;
        var current = TimeZoneInfo.ConvertTime(Instant(now), tz);
        var midnight = DateTime.SpecifyKind(current.Date, DateTimeKind.Unspecified);
        double start = new DateTimeOffset(midnight, tz.GetUtcOffset(midnight)).ToUnixTimeSeconds();
        double end = new DateTimeOffset(midnight.AddDays(1), tz.GetUtcOffset(midnight.AddDays(1))).ToUnixTimeSeconds();
        DayBin[] bins = Enumerable.Range(0, 48).Select(_ => new DayBin()).ToArray();
        double[] weighted = new double[48], duration = new double[48], charged = new double[48];
        Segment[] rows; lock (gate) rows = devices.TryGetValue(key, out var list) ? list.ToArray() : [];
        foreach (var row in rows)
        {
            if (row.Level < 0 || (row.Flags & Online) == 0 || (row.Flags & Asleep) != 0) continue;
            double a = Math.Max(row.Start, start), b = Math.Min(Math.Min(row.End, now), end);
            if (b < a || a >= end) continue;
            void Mark(int slot)
            {
                var cell = bins[slot];
                bins[slot] = cell with { Observed = true, Level = cell.Level ?? row.Level,
                    Charging = cell.Charging || (row.Flags & (Charging | Known)) == (Charging | Known),
                    Approximate = cell.Approximate || (row.Flags & Coarse) != 0, ChargingKnown = cell.ChargingKnown && (row.Flags & Known) != 0 };
            }
            var local = TimeZoneInfo.ConvertTime(Instant(a), tz); Mark(local.Hour * 2 + local.Minute / 30);
            while (a < b)
            {
                local = TimeZoneInfo.ConvertTime(Instant(a), tz); int slot = local.Hour * 2 + local.Minute / 30;
                double seconds = (30 - local.Minute % 30) * 60 - local.Second - (local.Ticks % TimeSpan.TicksPerSecond) / (double)TimeSpan.TicksPerSecond;
                double stop = Math.Min(b, a + Math.Max(seconds, .000001)), elapsed = stop - a;
                weighted[slot] += elapsed * row.Level; duration[slot] += elapsed;
                if ((row.Flags & (Charging | Known)) == (Charging | Known)) charged[slot] += elapsed;
                Mark(slot); a = stop;
            }
        }
        for (int i = 0; i < 48; i++) if (duration[i] > 0) bins[i] = bins[i] with
            { Level = weighted[i] / duration[i], Coverage = duration[i], ChargingFraction = bins[i].ChargingKnown ? charged[i] / duration[i] : null };
        return new(start, end, now, bins);
    }
    /// <summary>A fixed24elapsed-hour window anchored on now:8hours of
    /// history and16hours ahead. The current-time marker stays at one-third.</summary>
    public DaySnapshot TimelineSnapshot(string key, double now, TimeZoneInfo? timezone = null)
    {
        if (!Timestamp(now)) throw new ArgumentOutOfRangeException(nameof(now));
        double start = now - 8 * 3600, end = start + 86400;
        DayBin[] bins = Enumerable.Range(0, 48).Select(_ => new DayBin()).ToArray();
        double[] weighted = new double[48], duration = new double[48], charged = new double[48];
        Segment[] rows; lock (gate) rows = devices.TryGetValue(key, out var list) ? list.ToArray() : [];
        foreach (var row in rows)
        {
            if (row.Level < 0 || (row.Flags & Online) == 0 || (row.Flags & Asleep) != 0) continue;
            double a = Math.Max(row.Start, start), b = Math.Min(Math.Min(row.End, now), end);
            if (b < a || a >= end) continue;
            void Mark(int slot)
            {
                var cell = bins[slot];
                bins[slot] = cell with { Observed = true, Level = cell.Level ?? row.Level,
                    Charging = cell.Charging || (row.Flags & (Charging | Known)) == (Charging | Known),
                    Approximate = cell.Approximate || (row.Flags & Coarse) != 0,
                    ChargingKnown = cell.ChargingKnown && (row.Flags & Known) != 0 };
            }
            // Bin coordinates are absolute elapsed seconds, never civil-hour
            // indices: DST repeats/skips labels without merging or losing data.
            Mark(Math.Clamp((int)Math.Floor((a - start) / 1800), 0, 47));
            while (a < b)
            {
                int slot = Math.Clamp((int)Math.Floor((a - start) / 1800), 0, 47);
                double stop = Math.Min(b, start + (slot + 1) * 1800), elapsed = stop - a;
                if (elapsed <= 0) break;
                weighted[slot] += elapsed * row.Level; duration[slot] += elapsed;
                if ((row.Flags & (Charging | Known)) == (Charging | Known)) charged[slot] += elapsed;
                Mark(slot); a = stop;
            }
        }
        for (int i = 0; i < 48; i++) if (duration[i] > 0) bins[i] = bins[i] with
            { Level = weighted[i] / duration[i], Coverage = duration[i], ChargingFraction = bins[i].ChargingKnown ? charged[i] / duration[i] : null };
        return new(start, end, now, bins) { RollingTimeline = true, ActiveFraction = RecentUsage(rows, now).ActiveFraction };
    }
    public void Load(double now)
    {
        if (path is null || !Timestamp(now)) return;
        try
        {
            using var stream = File.OpenRead(path); if (stream.Length > MaxFileBytes) return;
            var bytes = new byte[stream.Length]; stream.ReadExactly(bytes);
            LoadJson(new UTF8Encoding(false, true).GetString(bytes), now);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException) { }
    }
    public void LoadJson(string json, double now)
    {
        if (!Timestamp(now) || Encoding.UTF8.GetByteCount(json) > MaxFileBytes) return;
        JsonObject? root;
        try { root = TolerantJson.Parse(json) as JsonObject; }
        catch (System.Text.Json.JsonException) { return; }
        if (root?["version"] is not JsonValue version || !version.TryGetValue<int>(out int v) || v != 1 || root["devices"] is not JsonObject entries) return;
        var accepted = new Dictionary<string, List<Segment>>(StringComparer.Ordinal);
        static bool Number(JsonNode? n, out double value) { value = 0; return n is JsonValue j && j.TryGetValue<double>(out value) && double.IsFinite(value); }
        foreach (var (key, values) in entries.Take(MaxDevices))
        {
            if (key.Length is 0 or > 512 || values is not JsonArray a || a.Count % 4 != 0) continue;
            var rows = new List<Segment>(); double previous = -1; bool valid = true;
            for (int i = Math.Max(0, a.Count - MaxSegments * 4); i < a.Count; i += 4)
            {
                if (!Number(a[i], out double start) || !Timestamp(start) || !Number(a[i+1], out double end) || !Timestamp(end) || start < previous || end < start || end > now ||
                    !Number(a[i+2], out double level) || level is < -1 or > 100 || level != Math.Truncate(level) ||
                    !Number(a[i+3], out double flags) || flags is < 0 or > 31 || flags != Math.Truncate(flags)) { valid = false; break; }
                previous = end; if (end >= now - Retention) rows.Add(new(start, end, (int)level, (int)flags));
            }
            if (valid && rows.Count > 0) accepted[key] = rows;
        }
        lock (gate) { devices.Clear(); foreach (var pair in accepted) devices.Add(pair.Key, pair.Value); live.Clear(); Dirty = false; }
    }
    public string SnapshotJson()
    {
        lock (gate)
        {
            var entries = new JsonObject();
            foreach (var (key, rows) in devices)
            {
                var a = new JsonArray(); foreach (var row in rows) { a.Add((JsonNode?)JsonValue.Create(row.Start)); a.Add((JsonNode?)JsonValue.Create(row.End)); a.Add((JsonNode?)JsonValue.Create(row.Level)); a.Add((JsonNode?)JsonValue.Create(row.Flags)); }
                entries[key] = a;
            }
            return new JsonObject { ["version"] = 1, ["devices"] = entries }.ToJsonString();
        }
    }
    public void Save(bool force, double now)
    {
        if (path is null || !Timestamp(now)) return;
        lock (gate)
        {
            if (!writeAllowed() || !Dirty || !force && now - saved < SaveEvery) return;
            Prune(now); string temporary = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                { var bytes = new UTF8Encoding(false).GetBytes(SnapshotJson()); stream.Write(bytes); stream.Flush(true); }
                if (!writeAllowed()) { File.Delete(temporary); return; }
                File.Move(temporary, path, true); Dirty = false; saved = now;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { try { File.Delete(temporary); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { } }
        }
    }
}
