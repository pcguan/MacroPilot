using System;
using System.Threading;
using System.Threading.Tasks;
using MacroPilot.Models;
using MacroPilot.Services;
using Xunit;

namespace MacroPilot.Tests;

public class ScheduleWindowTests
{
    private static readonly DateTime Monday = new(2026, 12, 7);
    private static PlanSchedule Once(double from, double? end) =>
        new(Monday.AddHours(from), end.HasValue ? Monday.AddHours(end.Value) : null, false, 0);

    [Theory]
    [InlineData(9, 10, false)]
    [InlineData(9, 11, true)]
    [InlineData(11, 12, true)]
    [InlineData(12, 13, false)]
    public void EndpointsAreHalfOpen(int from, int to, bool conflict)
    {
        Assert.Equal(conflict, Once(10, 12).Overlaps(Once(from, to), Monday));
    }

    [Fact]
    public void WeeklyOvernightAndFutureOpenIntervals()
    {
        var recurring = new PlanSchedule(Monday.AddHours(23), Monday.AddHours(26), true, 1 << (int)DayOfWeek.Monday);
        Assert.True(recurring.Overlaps(Once(25, 27), Monday));
        Assert.False(recurring.Overlaps(Once(26, 27), Monday));
        Assert.True(recurring.Overlaps(new(Monday.AddDays(500).Date.AddHours(1), Monday.AddDays(500).Date.AddHours(3), true, 4), Monday));
        Assert.False(recurring.Overlaps(recurring with { Days = 8 }, Monday));
        Assert.True(recurring.Overlaps(Once(10000, null), Monday));
        Assert.False(Once(10, null).Overlaps(Once(5, 10), Monday));
        Assert.True(Once(10, null).Overlaps(Once(20, 21), Monday));
    }

    [Fact]
    public void OneLaunchPerOccurrenceAcrossReloadAndPollingDelay()
    {
        var rule = new PlanSchedule(Monday.AddHours(9), Monday.AddHours(10), true, 2);
        var check = Monday.AddHours(9).AddSeconds(3);
        Assert.Equal(rule.Start, rule.Due(check.AddSeconds(-5), check));
        rule.LastStart = rule.Start;
        var restored = System.Text.Json.JsonSerializer.Deserialize<PlanSchedule>(System.Text.Json.JsonSerializer.Serialize(rule))!;
        Assert.Null(restored.Due(check.AddSeconds(-5), check));
        Assert.Null(restored.Due(check.AddDays(1).AddSeconds(-5), check.AddDays(1)));
        Assert.Equal(rule.Start.AddDays(7), restored.Due(check.AddDays(7).AddSeconds(-5), check.AddDays(7)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndCancelsWaitIncludingPausedRun(bool pause)
    {
        var backend = new FakeBackend();
        var runner = new MacroRunner(backend);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Finished += reason => done.TrySetResult(reason);
        var plan = new MacroPlan { LoopCount = 0, Steps = new() { new MacroStep { Type = "Wait", DurationMs = 60000 }, new MacroStep { Type = "KeyTap", Key = "X" } } };
        runner.Start(plan, 0, windowEnd: DateTime.Now.AddMilliseconds(300));
        if (pause) runner.Pause();
        Assert.Equal("Stopped", await done.Task.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Empty(backend.Calls);
    }
    [Fact]
    public async Task NoDeadlineLetsFinitePlanFinish()
    {
        var backend = new FakeBackend();
        var runner = new MacroRunner(backend);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Finished += reason => done.TrySetResult(reason);
        runner.Start(new MacroPlan { Steps = new() { new MacroStep { Type = "KeyTap", Key = "X" } } }, 0);
        Assert.Equal("Done", await done.Task.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Single(backend.Calls);
    }
}
