using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using MacroPilot.Input;
using MacroPilot.Models;
using MacroPilot.Services;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 3 || args[0] != "--execute") return 2;
        int seconds = Math.Clamp(int.Parse(args[1]), 10, 8 * 3600);
        string output = Path.GetFullPath(args[2]);
        bool visible = args.Contains("--visible");
        if (visible && Process.GetCurrentProcess().SessionId == 0) throw new InvalidOperationException("Interactive session required for visible rendering.");
        if (File.Exists(Path.Combine(output, "metadata.json")) || File.Exists(Path.Combine(output, "samples.jsonl")))
            throw new InvalidOperationException("Choose a fresh output directory; existing evidence must not be overwritten.");
        Directory.CreateDirectory(output);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var probe = new Probe(output, seconds, visible);
        int exitCode = 1;
        app.Startup += async (_, _) =>
        {
            try { await probe.Run(); exitCode = 0; }
            catch (Exception ex) { File.WriteAllText(Path.Combine(output, "failure.txt"), ex.ToString()); }
            finally { probe.Dispose(); app.Shutdown(); }
        };
        app.Run();
        return exitCode;
    }
}

internal sealed class Probe : IDisposable
{
    private readonly string _output;
    private readonly int _seconds;
    private readonly bool _visible;
    private readonly Grid _grid;
    private readonly ListBox _list;
    private readonly TextBlock _status;
    private readonly Window _window;
    private readonly ObservableCollection<LogEntry> _rows = new();
    private readonly Dictionary<long, LogEntry> _byId = new();
    private readonly Queue<RunLogRecord> _pending = new();
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cancel = new();
    private RunTelemetry? _telemetry;
    private bool _consumeUi;
    private readonly List<double> _uiTicks = new(), _uiAges = new();
    private long _renderFrames, _statePublished, _stateObserved;
    private long _revision = -1;
    private readonly List<object> _reports = new();
    private MacroRunner? _runner;
    private int _peakUiQueue, _peakDiskQueue, _peakRows;
    private long _peakHeap, _peakPrivate;
    private BackgroundRunLogWriter? _writer;
    private readonly Process _process = Process.GetCurrentProcess();

    internal Probe(string output, int seconds, bool visible)
    {
        _output = output; _seconds = seconds; _visible = visible;
        _grid = LoadGrid(); _list = (ListBox)_grid.FindName("LogList"); _list.ItemsSource = _rows;
        _status = (TextBlock)_grid.FindName("ProbeStatus");
        _window = new Window { Title = "MacroPilot log validation (isolated test data)", Width = 1000, Height = 650,
            ShowActivated = false, Content = _grid, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _window.Closing += (_, _) => _cancel.Cancel();
        if (visible) _window.Show();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
        _timer.Tick += (_, _) => Tick(); _timer.Start();
        CompositionTarget.Rendering += Render;
    }
    private void Render(object? sender, EventArgs e) => _renderFrames++;
    private void Tick()
    {
        var watch = Stopwatch.StartNew();
        var telemetry = _telemetry;
        if (telemetry != null)
        {
            var state = telemetry.ReadState();
            if (state.Revision != _revision)
            {
                _revision = state.Revision; _status.Text = state.ProgressText;
                if (state.FinishReason != null && _stateObserved == 0) _stateObserved = Stopwatch.GetTimestamp();
            }
            _peakUiQueue = Math.Max(_peakUiQueue, telemetry.PendingCount);
            _peakDiskQueue = Math.Max(_peakDiskQueue, _writer?.PendingCount ?? 0);
            if (_consumeUi)
            {
                if (_pending.TryPeek(out var oldest) && telemetry.PendingCount > 0 && Stopwatch.GetElapsedTime(oldest.QueuedAt).TotalMilliseconds > 500)
                    telemetry.RefreshPendingLogs(_pending);
                if (_pending.Count == 0) foreach (var row in telemetry.DrainLogs(64)) _pending.Enqueue(row);
                int count = 0;
                while (_pending.Count > 0 && count++ < 64 && watch.Elapsed.TotalMilliseconds < 4)
                {
                    var record = _pending.Dequeue(); Upsert(record);
                    if (record.StatusKind != "Summary") _uiAges.Add(Stopwatch.GetElapsedTime(record.QueuedAt).TotalMilliseconds);
                }
                if (count > 0 && _rows.Count > 0) _list.ScrollIntoView(_rows[^1]);
            }
        }
        if (!_visible) { _grid.Measure(new Size(980, 600)); _grid.Arrange(new Rect(0, 0, 980, 600)); }
        _grid.UpdateLayout(); // Includes binding/layout cost, unlike the production 4ms collection budget.
        _peakRows = Math.Max(_peakRows, _rows.Count);
        _uiTicks.Add(watch.Elapsed.TotalMilliseconds);
        _process.Refresh();
        _peakHeap = Math.Max(_peakHeap, GC.GetTotalMemory(false));
        _peakPrivate = Math.Max(_peakPrivate, _process.PrivateMemorySize64);
    }
    // Baseline adapter mirrors the 0.6.27 main window's bounded UI collection update.
    private void Upsert(RunLogRecord record)
    {
        if (_byId.TryGetValue(record.Id, out var row)) { row.Status = record.Status; row.StatusKind = record.StatusKind; return; }
        while (_rows.Count >= 2000) { _byId.Remove(_rows[0].Id); _rows.RemoveAt(0); }
        row = new LogEntry { Id = record.Id, Time = record.Time, Level = record.Level, Body = record.Body, Status = record.Status, StatusKind = record.StatusKind };
        _byId[row.Id] = row; _rows.Add(row);
    }
    private static MacroPlan Plan(bool nested)
    {
        var plan = new MacroPlan { PauseOnFail = false };
        var group = new MacroStep { Type = "Group", Alias = "start" };
        var inner = group;
        if (nested)
            for (int d = 0; d < 3; d++) { var child = new MacroStep { Type = "Group" }; inner.Children.Add(child); inner = child; }
        for (int i = 0; i < (nested ? 500 : 50); i++)
            inner.Children.Add(new MacroStep { Type = "KeyTap", Key = "A", HoldMs = 0,
                PreRunAction = nested ? new MacroStep { Type = "Wait", DurationMs = 0 } : null,
                CompleteAction = nested ? new MacroStep { Type = "Wait", DurationMs = 0 } : null });
        plan.Steps.Add(group);
        plan.Steps.Add(new MacroStep { Type = "Wait", DurationMs = 3000 });
        plan.Steps.Add(new MacroStep { Type = "Jump", JumpTargetAlias = "start", JumpTimes = 1 });
        return plan;
    }
    private void Attach(MacroRunner runner, RunTelemetry telemetry, string mode)
    {
        runner.LogDetail = mode == "important" ? RunLogDetail.Important : RunLogDetail.Detailed;
        if (mode != "off")
        {
            runner.Log += telemetry.Log; runner.ActBegin += telemetry.BeginAction; runner.ActEnd += telemetry.EndAction;
            runner.StepStateChanged += telemetry.StepChanged; runner.Progress += telemetry.Progress;
            runner.PlanLoopChanged += telemetry.LoopChanged;
        }
        runner.PausedChanged += telemetry.PausedChanged;
        runner.Finished += reason => { _statePublished = Stopwatch.GetTimestamp(); telemetry.Finish(reason); };
    }
    internal async Task Run()
    {
        File.WriteAllText(Path.Combine(_output, "metadata.json"), JsonSerializer.Serialize(new
        {
            version = typeof(MacroRunner).Assembly.GetName().Version!.ToString(), seconds = _seconds,
            visible = _visible, processId = Environment.ProcessId, sessionId = _process.SessionId,
            logicalProcessors = Environment.ProcessorCount, startUtc = DateTime.UtcNow,
            note = "Real runner, production log transport and WPF log template; no real input or user storage."
        }));
        var whole = Stopwatch.StartNew(); int round = 0;
        while (whole.Elapsed.TotalSeconds < _seconds)
        {
            _cancel.Token.ThrowIfCancellationRequested();
            string[] modes = { "off", "disk", "ui", "full", "important" };
            string mode = modes[round % modes.Length];
            string scenario = new[] { "normal", "nested", "burst", "slow", "blocked", "failing" }[(round / modes.Length) % 6];
            _consumeUi = mode is "ui" or "full" or "important";
            _rows.Clear(); _byId.Clear(); _pending.Clear(); _uiTicks.Clear(); _uiAges.Clear();
            _peakHeap = _peakPrivate = 0; _peakUiQueue = _peakDiskQueue = _peakRows = 0;
            using var unblock = new ManualResetEventSlim();
            bool disk = mode is "disk" or "full" or "important";
            Action<string, IReadOnlyList<RunLogRecord>>? sink = scenario switch
            {
                "slow" => (_, _) => Thread.Sleep(15),
                "blocked" => (_, _) => { if (!unblock.Wait(TimeSpan.FromSeconds(90))) throw new TimeoutException("probe disk gate timeout"); },
                "failing" => (_, _) => throw new IOException("Simulated unavailable test disk"),
                _ => null
            };
            _writer = disk ? new BackgroundRunLogWriter(sink: sink, maxFileBytes: 256 * 1024, retainedFiles: 4) : null;
            var backend = new CounterBackend();
            var segment = Stopwatch.StartNew();
            var cpu = _process.TotalProcessorTime; long allocations = GC.GetTotalAllocatedBytes(false);
            int[] gc = { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
            var waits = new List<double>(); var finishLags = new List<double>();
            long droppedUi = 0, droppedDisk = 0, droppedUiErrors = 0;
            try
            {
                do
                {
                    _statePublished = _stateObserved = 0;
                    _telemetry = new RunTelemetry(_writer, Path.Combine(_output, "logs", mode)); _revision = -1;
                    var telemetry = _telemetry;
                    var runner = _runner = new MacroRunner(backend); Attach(runner, telemetry, mode);
                    var plan = Plan(scenario != "normal");
                    long beganWait = 0;
                    runner.StepStateChanged += (step, executing) =>
                    {
                        if (step.Type != "Wait" || step.DurationMs != 3000) return;
                        if (executing) beganWait = Stopwatch.GetTimestamp();
                        else if (beganWait != 0) { lock (waits) waits.Add(Stopwatch.GetElapsedTime(beganWait).TotalMilliseconds); beganWait = 0; }
                    };
                    using var floodCancel = new CancellationTokenSource();
                    Task? flood = null;
                    if (scenario is "burst" or "slow" or "blocked" or "failing")
                        flood = Task.Factory.StartNew(() =>
                        {
                            int n = 0;
                            while (!floodCancel.IsCancellationRequested)
                            {
                                if (mode != "off") for (int i = 0; i < 256; i++)
                                {
                                    bool error = ++n % 1000 == 0;
                                    if (mode != "important" || error) telemetry.Log(error ? "Error" : "Info", "Repeated simulated log traffic");
                                }
                                if (floodCancel.Token.WaitHandle.WaitOne(10)) break;
                            }
                        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    try
                    {
                        runner.Start(plan, 0);
                        await runner.Completion.WaitAsync(TimeSpan.FromSeconds(15), _cancel.Token);
                        if (!waits.Any() || waits[^1] > 10000) throw new Exception("Wait deadline exceeded");
                        var stateDeadline = Stopwatch.StartNew();
                        while (_stateObserved == 0 && stateDeadline.ElapsedMilliseconds < 1500) await Task.Delay(10, _cancel.Token);
                        finishLags.Add(_stateObserved == 0 ? 1500 : Stopwatch.GetElapsedTime(_statePublished, _stateObserved).TotalMilliseconds);
                    }
                    finally
                    {
                        runner.Stop(); floodCancel.Cancel();
                        if (flood != null) await flood.WaitAsync(TimeSpan.FromSeconds(5));
                        await runner.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    droppedUi += telemetry.UiDroppedTotal; droppedUiErrors += telemetry.UiDroppedErrorsTotal;
                } while (segment.Elapsed.TotalSeconds < 55 && whole.Elapsed.TotalSeconds < _seconds);
                double stopMs = await CheckPauseStop(backend, mode);
                unblock.Set();
                if (_writer != null && !await Task.Run(() => _writer.Complete(TimeSpan.FromSeconds(15)))) throw new Exception("Log writer did not stop");
                droppedDisk = _writer?.DroppedTotal ?? 0;
                _process.Refresh();
                var row = new
                {
                    round, mode, scenario, elapsedSeconds = whole.Elapsed.TotalSeconds, segmentSeconds = segment.Elapsed.TotalSeconds,
                    waitCount = waits.Count, waitP50 = P(waits, .5), waitP95 = P(waits, .95), waitP99 = P(waits, .99), waitMax = P(waits, 1),
                    cpuCorePercent = (_process.TotalProcessorTime - cpu).TotalSeconds / segment.Elapsed.TotalSeconds * 100,
                    allocatedBytes = GC.GetTotalAllocatedBytes(false) - allocations,
                    gc0 = GC.CollectionCount(0) - gc[0], gc1 = GC.CollectionCount(1) - gc[1], gc2 = GC.CollectionCount(2) - gc[2],
                    managedBytes = GC.GetTotalMemory(false), privateBytes = _process.PrivateMemorySize64, workingSetBytes = _process.WorkingSet64,
                    peakManagedBytes = _peakHeap, peakPrivateBytes = _peakPrivate,
                    uiTickP95 = P(_uiTicks, .95), uiTickMax = P(_uiTicks, 1), uiAgeP95 = P(_uiAges, .95), uiAgeMax = P(_uiAges, 1),
                    finishLagP95 = P(finishLags, .95), stopMs, renderFrames = _renderFrames,
                    uiQueuePeak = _peakUiQueue, diskQueuePeak = _peakDiskQueue, displayedPeak = _peakRows,
                    droppedUi, droppedDisk, droppedUiErrors, droppedDiskErrors = _writer?.DroppedErrorsTotal ?? 0,
                    writtenDiskErrors = _writer?.WrittenErrorsTotal ?? 0, failedDiskErrors = _writer?.FailedErrorsTotal ?? 0,
                    failedDisk = _writer?.FailedRecordsTotal ?? 0, fakeKeys = backend.Calls,
                    logBytes = Directory.Exists(Path.Combine(_output, "logs")) ? Directory.EnumerateFiles(Path.Combine(_output, "logs"), "*.log", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0
                };
                _reports.Add(row);
                string json = JsonSerializer.Serialize(row);
                File.AppendAllText(Path.Combine(_output, "samples.jsonl"), json + "\n");
                File.WriteAllText(Path.Combine(_output, "status.json"), json);
                Console.WriteLine($"round={round} mode={mode} scenario={scenario} elapsed={whole.Elapsed.TotalSeconds:F0}s wait_p99={row.waitP99:F2}ms private={row.privateBytes / 1048576.0:F1}MiB stop={stopMs:F2}ms");
            }
            finally { unblock.Set(); _writer?.Complete(TimeSpan.FromSeconds(15)); _writer?.Dispose(); _writer = null; }
            round++;
        }
        File.WriteAllText(Path.Combine(_output, "completed.json"), JsonSerializer.Serialize(new { completed = true, elapsedSeconds = whole.Elapsed.TotalSeconds, rounds = round, endUtc = DateTime.UtcNow }));
    }
    private async Task<double> CheckPauseStop(CounterBackend backend, string mode)
    {
        var telemetry = _telemetry = new RunTelemetry(_writer, Path.Combine(_output, "logs", mode)); _revision = -1;
        var runner = _runner = new MacroRunner(backend); Attach(runner, telemetry, mode);
        var plan = new MacroPlan { LoopCount = 0, PauseOnFail = false };
        plan.Steps.Add(new MacroStep { Type = "KeyTap", Key = "A", HoldMs = 0 });
        try
        {
            runner.Start(plan, 0); await Task.Delay(200, _cancel.Token); runner.Pause();
            await Task.Delay(100, _cancel.Token); long held = backend.Calls;
            await Task.Delay(100, _cancel.Token);
            if (backend.Calls != held) throw new Exception("Pause did not hold execution");
            runner.Resume(); await Task.Delay(100, _cancel.Token);
            var watch = Stopwatch.StartNew(); runner.Stop();
            await runner.Completion.WaitAsync(TimeSpan.FromSeconds(3)); return watch.Elapsed.TotalMilliseconds;
        }
        finally { runner.Stop(); await runner.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    private static double P(List<double> values, double quantile)
    { if (values.Count == 0) return 0; var a = values.Order().ToArray(); return a[Math.Clamp((int)Math.Ceiling(a.Length * quantile) - 1, 0, a.Length - 1)]; }
    private static Grid LoadGrid()
    {
        _ = typeof(Wpf.Ui.Controls.FluentWindow).Assembly;
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation", x = "http://schemas.microsoft.com/winfx/2006/xaml";
        string dir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var app = XDocument.Load(Path.Combine(dir, "App.xaml"));
        var main = XDocument.Load(Path.Combine(dir, "MainWindow.xaml"));
        var list = new XElement(main.Descendants(p + "ListBox").Single(e => (string?)e.Attribute("Name") == "LogList"));
        list.Attribute("KeyDown")?.Remove(); list.Elements(p + "ListBox.ContextMenu").Remove(); list.SetAttributeValue("Grid.Row", "0");
        var root = new XElement(p + "Grid", new XAttribute("xmlns", p.NamespaceName), new XAttribute(XNamespace.Xmlns + "x", x.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml"), new XAttribute("Background", "{DynamicResource Bg}"),
            new XElement(p + "Grid.Resources", new XElement(app.Descendants(p + "ResourceDictionary").First())),
            new XElement(p + "Grid.RowDefinitions", new XElement(p + "RowDefinition"), new XElement(p + "RowDefinition", new XAttribute("Height", "40"))),
            list, new XElement(p + "TextBlock", new XAttribute("Name", "ProbeStatus"), new XAttribute("Grid.Row", "1")));
        using var reader = root.CreateReader(); return (Grid)XamlReader.Load(reader);
    }
    public void Dispose()
    {
        _cancel.Cancel(); _runner?.Stop(); _timer.Stop(); CompositionTarget.Rendering -= Render;
        _writer?.Complete(TimeSpan.FromSeconds(2)); _window.Close(); _cancel.Dispose(); _process.Dispose();
    }
}
internal sealed class CounterBackend : IInputBackend
{
    private long _calls;
    public long Calls => Interlocked.Read(ref _calls);
    public bool IsOpen => true; public string Describe => "Isolated counter backend";
    public bool Open() => true; public void Close() { } public void Dispose() { }
    public void KeyTap(string key, byte modifier, double holdMs, CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); Interlocked.Increment(ref _calls); }
    public void MouseClick(string button, double holdMs, CancellationToken ct = default) => throw new NotSupportedException();
    public void MouseMove(int x, int y, CancellationToken ct = default) => throw new NotSupportedException();
    public void MouseDown(string button) => throw new NotSupportedException(); public void MouseUp(string button) { }
    public void MouseWheel(int amount) => throw new NotSupportedException(); public void ReleaseAll() { }
}
