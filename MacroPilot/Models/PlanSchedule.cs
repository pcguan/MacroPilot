using System;
using System.Collections.Generic;

namespace MacroPilot.Models;

/// <summary>A local-time reservation. Weekly windows may cross midnight; null End means no upper bound.</summary>
public sealed record PlanSchedule(DateTime Start, DateTime? End, bool Weekly, int Days, bool Interrupt = false)
{
    public DateTime? LastStart { get; set; }
    public bool IsValid => Start.Year is >= 1900 and <= 9997
        && (!Weekly || Days is > 0 and <= 127)
        && (End == null || (End > Start && (!Weekly || End - Start <= TimeSpan.FromDays(1))));
    public bool OnDay(DateTime date) => date.Date >= Start.Date && (Days & (1 << (int)date.DayOfWeek)) != 0;
    public DateTime? EndFor(DateTime occurrence) => End.HasValue ? occurrence + (End.Value - Start) : null;

    public DateTime? Due(DateTime lastCheck, DateTime now)
    {
        if (!IsValid) return null;
        var occurrence = Weekly ? now.Date + Start.TimeOfDay : Start;
        if (Weekly && (!OnDay(now) || occurrence > now))
        {
            occurrence = occurrence.AddDays(-1);
            if (!OnDay(occurrence)) return null;
        }
        if (occurrence > now || occurrence <= LastStart || EndFor(occurrence) <= now) return null;
        if (occurrence <= lastCheck || now - occurrence > TimeSpan.FromMinutes(1)) return null;
        return occurrence;
    }

    private DateTime FirstStart()
    {
        var date = Start;
        if (Weekly) while (!OnDay(date)) date = date.AddDays(1);
        return date;
    }
    private IEnumerable<(DateTime From, DateTime To)> Around(DateTime anchor)
    {
        if (!Weekly || End == null) { yield return (FirstStart(), End ?? DateTime.MaxValue); yield break; }
        // Both weekly patterns repeat within seven days. Include yesterday's overnight tail.
        for (int i = -1; i <= 7; i++)
        {
            var start = anchor.Date.AddDays(i) + Start.TimeOfDay;
            if (OnDay(start)) yield return (start, EndFor(start)!.Value);
        }
    }
    public bool Overlaps(PlanSchedule other, DateTime now)
    {
        if (!IsValid || !other.IsValid) return false;
        var anchor = FirstStart();
        if (other.FirstStart() > anchor) anchor = other.FirstStart();
        if (now > anchor) anchor = now;
        foreach (var a in Around(anchor))
            foreach (var b in other.Around(anchor))
                if (a.To > now && b.To > now && a.From < b.To && b.From < a.To) return true;
        return false;
    }
}
