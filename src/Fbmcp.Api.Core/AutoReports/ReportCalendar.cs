// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Fbmcp.Api.Core.AutoReports;

/// <summary>How often an automatic report is made.</summary>
internal static class Cadences
{
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    public const string Monthly = "monthly";

    public static readonly IReadOnlyList<string> All = [Daily, Weekly, Monthly];

    public static bool IsKnown(string? c) => c is not null && All.Contains(c, StringComparer.Ordinal);
}

/// <summary>A report's days, both included: one UTC day, a week from Monday to Sunday, or a calendar month.</summary>
internal sealed record ReportSpanDays(DateOnly From, DateOnly To)
{
    public DateTimeOffset Start => new(From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>The first moment after the last day.</summary>
    public DateTimeOffset End => new(To.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public int Days => To.DayNumber - From.DayNumber + 1;

    /// <summary>The days in words: "12–18 May 2025".</summary>
    public string Words => From == To ? D(From, "d MMM yyyy")
        : From.Year != To.Year ? $"{D(From, "d MMM yyyy")} – {D(To, "d MMM yyyy")}"
        : From.Month != To.Month ? $"{D(From, "d MMM")} – {D(To, "d MMM yyyy")}"
        : $"{From.Day.ToString(CultureInfo.InvariantCulture)}–{D(To, "d MMM yyyy")}";

    private static string D(DateOnly d, string format) => d.ToString(format, CultureInfo.InvariantCulture);
}

/// <summary>What was made last for a schedule: the first day it covered, when, and whether it only said that no data came.</summary>
internal sealed record LastMade(DateOnly From, DateTimeOffset At, bool NoData);

/// <summary>A report that is due.</summary>
internal sealed record DueReport(ReportSpanDays Days, bool NoData);

/// <summary>Which report is due when (docs/features/automatic-reports.md). Pure.</summary>
internal static class ReportCalendar
{
    public static ReportSpanDays PeriodOf(DateOnly day, string cadence)
    {
        switch (cadence)
        {
            case Cadences.Daily:
                return new ReportSpanDays(day, day);
            case Cadences.Monthly:
                var first = new DateOnly(day.Year, day.Month, 1);
                return new ReportSpanDays(first, first.AddMonths(1).AddDays(-1));
            default:
                DateOnly monday = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
                return new ReportSpanDays(monday, monday.AddDays(6));
        }
    }

    /// <summary>What a period is compared with: the week or month before; for a day, the same weekday a week earlier.</summary>
    public static ReportSpanDays ComparedWith(ReportSpanDays p, string cadence) => cadence == Cadences.Daily
        ? new ReportSpanDays(p.From.AddDays(-7), p.To.AddDays(-7))
        : PeriodOf(p.From.AddDays(-1), cadence);

    public static string ComparedWords(string cadence) => cadence switch
    {
        Cadences.Daily => "the same day a week earlier",
        Cadences.Monthly => "the month before",
        _ => "the week before",
    };

    /// <summary>
    /// The report to make now, or null. A period is due once it is over and newer data arrived, or
    /// <paramref name="grace"/> after its end. Old data (an archive) gives one report, for the period of its newest event.
    /// When data that was arriving stops, one report says so; after it, nothing is due until data comes again.
    /// </summary>
    public static DueReport? Due(string cadence, DateTimeOffset? newest, DateTimeOffset now, TimeSpan grace, LastMade? last)
    {
        if (newest is not { } data) return null;
        if (data > now) data = now;
        ReportSpanDays latest = Before(PeriodOf(Day(now), cadence), cadence);
        if (data < latest.End && now < latest.End + grace) latest = Before(latest, cadence);

        ReportSpanDays target = data < latest.Start ? PeriodOf(Day(data), cadence) : latest;
        if (last is null || target.From > last.From || (target.From == last.From && last.NoData)) return new DueReport(target, false);

        // Nothing newer than the last report. If its data was still arriving when it was made, the feed has stopped.
        if (last.NoData) return null;
        ReportSpanDays done = PeriodOf(last.From, cadence);
        ReportSpanDays empty = PeriodOf(done.To.AddDays(1), cadence);
        bool wasLive = last.At <= done.End + grace + TimeSpan.FromDays(1);
        return wasLive && empty.From <= latest.From && data < empty.Start ? new DueReport(empty, true) : null;
    }

    public static ReportSpanDays Before(ReportSpanDays p, string cadence) => PeriodOf(p.From.AddDays(-1), cadence);

    private static DateOnly Day(DateTimeOffset t) => DateOnly.FromDateTime(t.UtcDateTime);
}
