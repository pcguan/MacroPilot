using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacroPilot.Models;
using MacroPilot.Services;
using Xunit;

namespace MacroPilot.Tests;

public sealed class LogPerformanceSafetyTests
{
    [Fact]
    public void RefreshingAStaleUiBatchKeepsItsErrorWithinTheSameCapacity()
    {
        var pending = new Queue<RunLogRecord>();
        pending.Enqueue(RunLogRecord.Row("Error", "old error"));
        pending.Enqueue(RunLogRecord.Row("Info", "old info"));
        var telemetry = new RunTelemetry();
        for (int i = 0; i < 100; i++) telemetry.Log("Info", "new " + i);
        telemetry.RefreshPendingLogs(pending, 8);
        Assert.InRange(pending.Count, 1, 8);
        Assert.Contains(pending, r => r.Body == "old error");
        Assert.Contains(pending, r => r.Body == "new 99");
        Assert.DoesNotContain(pending, r => r.Body == "old info");
    }
    [Fact]
    public void RepeatedOrdinaryMessagesCompactButFailuresRemainSeparate()
    {
        var rows = new[] { RunLogRecord.Row("Info", "same"), RunLogRecord.Row("Info", "same"),
            RunLogRecord.Row("Error", "failure"), RunLogRecord.Row("Error", "failure") };
        var compact = RunLogRecord.Compact(rows);
        Assert.Equal(3, compact.Count); Assert.Contains("重复 2 次", compact[0].Body);
        Assert.Same(rows[2], compact[1]); Assert.Same(rows[3], compact[2]);
    }
    [Fact]
    public void OrdinaryFloodCannotEvictPendingFailureOrStopReason()
    {
        var telemetry = new RunTelemetry(uiCapacity: 8, uiCharacterCapacity: 4096);
        telemetry.BeginAction("important action"); telemetry.EndAction("failed", "Fail");
        telemetry.Log("Warning", "stopped by user");
        for (int i = 0; i < 10000; i++) telemetry.Log("Info", "ordinary " + i);
        var rows = telemetry.DrainLogs(4);
        Assert.Contains(rows, r => r.Body == "important action" && r.StatusKind == "Fail");
        Assert.Contains(rows, r => r.Body == "stopped by user");
        Assert.Contains(rows, r => r.Body == "ordinary 9999");
        Assert.Contains(rows, r => r.StatusKind == "Summary");
        Assert.Equal(0, telemetry.UiDroppedErrorsTotal);
        Assert.Equal(0, telemetry.PendingCharacters);
    }
    [Fact]
    public void ErrorOnlyFloodStillHasHardBoundsAndReportsLostErrors()
    {
        var telemetry = new RunTelemetry(uiCapacity: 4, uiCharacterCapacity: 4096);
        for (int i = 0; i < 100; i++) telemetry.Log("Error", "error " + i);
        Assert.Equal(4, telemetry.PendingCount);
        var rows = telemetry.DrainLogs(3);
        Assert.Contains("错误 98", rows[0].Body);
        Assert.Equal(98, telemetry.UiDroppedErrorsTotal);
        Assert.Equal(new[] { "error 98", "error 99" }, rows.Skip(1).Select(r => r.Body));
    }
    [Fact]
    public void CoalescedActionCanChangePriorityAndKeepsItsIdentity()
    {
        var telemetry = new RunTelemetry(uiCapacity: 3, uiCharacterCapacity: 2048);
        telemetry.BeginAction("action");
        long id = Assert.Single(telemetry.DrainLogs()).Id;
        telemetry.EndAction("failed", "Fail");
        for (int i = 0; i < 100; i++) telemetry.Log("Info", "noise");
        var failed = Assert.Single(telemetry.DrainLogs(2), r => r.StatusKind == "Fail");
        Assert.Equal(id, failed.Id); Assert.Equal("action", failed.Body);
    }
    [Fact]
    public void BlockedDiskRetainsImportantRecordsAmidOrdinaryFlood()
    {
        using var entered = new ManualResetEventSlim(); using var unblock = new ManualResetEventSlim();
        var saved = new List<RunLogRecord>();
        using var writer = new BackgroundRunLogWriter(capacity: 4, characterCapacity: 4096, sink: (_, batch) =>
        { entered.Set(); if (!unblock.Wait(5000)) throw new TimeoutException(); saved.AddRange(batch); });
        try
        {
            writer.Enqueue("test", RunLogRecord.Row("Info", "block")); Assert.True(entered.Wait(2000));
            writer.Enqueue("test", RunLogRecord.Row("Error", "retain failure"));
            for (int i = 0; i < 1000; i++) writer.Enqueue("test", RunLogRecord.Row("Info", "noise " + i));
            Assert.Equal(4, writer.PendingCount);
        }
        finally { unblock.Set(); Assert.True(writer.Complete(TimeSpan.FromSeconds(5))); }
        Assert.Contains(saved, r => r.Body == "retain failure");
        Assert.Contains(saved, r => r.Body == "noise 999");
        Assert.Contains(saved, r => r.StatusKind == "Summary" && r.Body.Contains("错误 0"));
        Assert.Equal(0, writer.DroppedErrorsTotal); Assert.Equal(1, writer.WrittenErrorsTotal);
    }
    [Fact]
    public async Task ImportantModeKeepsExecutionOrderErrorsAndFinalState()
    {
        var source = new MacroPlan { PauseOnFail = false };
        var group = new MacroStep { Type = "Group", LoopCount = 3, LoopDelayMs = 0 };
        group.Children.Add(Harness.Key("A")); group.Children.Add(Harness.Key("B"));
        source.Steps.Add(group); source.Steps.Add(Harness.JumpTo(group, 2));
        var outputs = new List<string[]>();
        foreach (var detail in new[] { RunLogDetail.Detailed, RunLogDetail.Important })
        {
            var backend = new FakeBackend { FailOnKey = "B" };
            var runner = new MacroRunner(backend) { LogDetail = detail };
            var logs = new List<(string Level, string Body)>(); int began = 0; string? finish = null;
            runner.Log += (level, body) => logs.Add((level, body));
            runner.ActBegin += _ => began++;
            runner.Finished += reason => finish = reason;
            runner.Start(source.Clone(), 0);
            try { await runner.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } finally { runner.Stop(); }
            Assert.Equal("Done", finish);
            Assert.Contains(logs, log => log.Level == "Error" && log.Body.Contains("fake failure: B"));
            Assert.Contains(logs, log => log.Body.Contains("方案运行完成"));
            Assert.Equal(detail == RunLogDetail.Detailed, began > 0);
            outputs.Add(backend.Calls.ToArray());
        }
        Assert.Equal(outputs[0], outputs[1]); Assert.Equal(18, outputs[1].Length);
    }
    [Fact]
    public async Task SuppressedInterpolationDoesNotEvaluateItsArguments()
    {
        var runner = new MacroRunner(new FakeBackend()) { LogDetail = RunLogDetail.Important };
        runner.Log += (_, _) => { };
        runner.Start(new MacroPlan(), 0); await runner.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        VerifyInterpolation(runner);
    }
    private static void VerifyInterpolation(MacroRunner runner)
    {
        int evaluated = 0;
        int Expensive() { evaluated++; return 42; }
        Submit(runner, "Info", $"filtered {Expensive()}"); Assert.Equal(0, evaluated);
        Submit(runner, "Error", $"retained {Expensive()}"); Assert.Equal(1, evaluated);
    }
    private static void Submit(MacroRunner runner, string level,
        [InterpolatedStringHandlerArgument("runner", "level")] ref RunLogMessage message)
    { if (message.Enabled) Assert.NotEmpty(message.GetText()); }
}
