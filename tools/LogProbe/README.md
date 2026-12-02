# Logging validation probe

Explicitly opt-in; never included in the installed application. It uses the real MacroRunner,
RunTelemetry, background log writer and production WPF log template, with a counter-only input
backend. It does not instantiate MainWindow, read user plans/settings, or send any real keyboard
or mouse events.

```powershell
dotnet build -c Release
.\bin\Release\net8.0-windows\LogProbe.exe --execute 3600 C:\Temp\MacroPilot-log-baseline --visible
```

Use a new output directory for every run. `--visible` requires an interactive Windows session;
SSH session 0 is insufficient. The shown test window does not activate itself. Without this flag,
only WPF measure/arrange is exercised, not a visible desktop window. Closing the test window
cancels the run. Duration is 10 seconds to 8 hours; a four-hour acceptance run uses `14400`.

Each approximately one-minute segment selects a mode and scenario:

- Modes: no log subscriptions; disk without UI consumption; UI without disk; full logging;
  full transport with the runner's Important verbosity.
- Scenarios: ordinary actions, nested groups/listeners/limited jumps, repeated-message flood,
  15ms simulated disk batches, a temporarily blocked sink, and failed writes.
- Every scenario contains real three-second waits, plus an intentionally unpaced key-counter
  loop at the end to check pause/resume/stop. CPU and allocations include this stress loop;
  they are not estimates of typical desktop application CPU usage.
- Synthetic flood generation targets 256 records per 10ms. Important mode excludes ordinary
  synthetic records at the source. No hardware timing or game compatibility is tested.
- Disk-only mode still creates the bounded telemetry UI queue for state observation, but does
  not consume/render its history. Its UI drops are not evidence of a slow visible UI.

The UI adapter follows the main window's 64-row/4ms collection budget, stale-batch handling,
2,000-row retention and automatic scrolling. The reported UI tick includes forced WPF layout;
render-frame counts are recorded separately. Neither metric is a hardware pixel-presentation
latency guarantee. The production UI is not instantiated, so tray, HUD and user interaction are
outside this probe.

Disk files are deliberately limited to 256KiB each / 4 files per mode to exercise rotation
frequently in an isolated directory. Production defaults remain 8MiB / 16 files. Slow/blocked/
failing scenarios use controlled sinks and do not intentionally damage or fill a physical disk.

Outputs:

- `metadata.json`: assembly version, requested duration, start time, PID and desktop session.
- `samples.jsonl`: one bounded summary per segment; CPU core-percent (100% means one core),
  allocated bytes, GC counts, managed/private/working-set memory, wait percentiles, UI timing,
  queue peaks, overflow, writer failures and stop-request-to-runner-completion latency.
- `status.json`: latest segment for monitoring.
- `completed.json`: only after the entire requested duration completes successfully.
- `failure.txt`: runner/probe failure; never treat a partial run as a passed soak test.

A 0.6.27 baseline executable was captured before the production changes. Its four modes omit
Important verbosity and its UI adapter uses the old stale-batch policy. Preserve its binary and
metadata with the results; do not rebuild the baseline against the updated application.
