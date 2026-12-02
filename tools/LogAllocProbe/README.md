# Fixed-count log allocation probe

This independent .NET desktop console loads one explicitly supplied MacroPilot assembly through
reflection, so the same executable can measure both captured application versions without a
compile-time version reference. It only calls RunTelemetry.Log with fixed text and no disk writer,
window, hardware or user storage.

```powershell
LogAllocProbe.exe --execute C:\Temp\baseline-bin\MacroPilot.dll C:\Temp\baseline-alloc.json
LogAllocProbe.exe --execute C:\Temp\optimized-bin\MacroPilot.dll C:\Temp\optimized-alloc.json
```

It warms 100,000 calls and records five trials of 500,000 calls, measuring the calling thread's
allocated bytes and elapsed time. Forced GC occurs only between trials in this independent probe
process. The queue stays full, exercising eviction and node reuse. Use medians, preserve all raw
trials, and do not infer whole-engine/UI performance from this microbenchmark: priority retention
can have a fixed CPU cost even while reducing allocations and downstream UI/disk work.
