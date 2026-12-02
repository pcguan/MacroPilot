"""Compare completed isolated logging runs. No third-party packages unless --plot is selected."""
import argparse
import csv
import json
import statistics
from collections import defaultdict
from pathlib import Path

MIB = 1024 * 1024


def load(path, minimum_seconds):
    metadata = json.loads((path / 'metadata.json').read_text(encoding='utf-8-sig'))
    completed = json.loads((path / 'completed.json').read_text(encoding='utf-8-sig'))
    if (path / 'failure.txt').exists() or not completed.get('completed'):
        raise ValueError(f'Unsuccessful run: {path}')
    if completed['elapsedSeconds'] < minimum_seconds:
        raise ValueError(f'Insufficient wall-clock duration: {path}')
    rows = [json.loads(line) for line in (path / 'samples.jsonl').read_text(encoding='utf-8-sig').splitlines() if line]
    if len(rows) != completed['rounds'] or not rows:
        raise ValueError(f'Incomplete segment journal: {path}')
    for row in rows:
        if row['uiQueuePeak'] > 512 or row['diskQueuePeak'] > 8192 or row['displayedPeak'] > 2000:
            raise ValueError(f'Queue/display limit exceeded: {path}, round {row["round"]}')
    return metadata, completed, rows


def slope(rows, field):
    x = [r['elapsedSeconds'] / 3600 for r in rows]
    y = [r[field] / MIB for r in rows]
    mx, my = statistics.mean(x), statistics.mean(y)
    variance = sum((value - mx) ** 2 for value in x)
    return sum((a - mx) * (b - my) for a, b in zip(x, y)) / variance if variance else None


def summary(rows):
    grouped = defaultdict(list)
    for row in rows:
        grouped[(row['mode'], row['scenario'])].append(row)
    result = []
    for (mode, scenario), group in sorted(grouped.items()):
        duration = sum(r['segmentSeconds'] for r in group)
        result.append(dict(mode=mode, scenario=scenario, segments=len(group),
                           waits=sum(r['waitCount'] for r in group),
                           worstWaitMs=max(r['waitMax'] for r in group),
                           medianSegmentWaitP95Ms=statistics.median(r['waitP95'] for r in group),
                           cpuCorePercent=sum(r['cpuCorePercent'] * r['segmentSeconds'] for r in group) / duration,
                           allocatedMiBPerSecond=sum(r['allocatedBytes'] for r in group) / MIB / duration,
                           medianUiTickP95Ms=statistics.median(r['uiTickP95'] for r in group),
                           worstUiTickMs=max(r['uiTickMax'] for r in group),
                           worstRetainedUiAgeMs=max(r['uiAgeMax'] for r in group),
                           worstStopMs=max(r['stopMs'] for r in group),
                           uiErrorsDropped=sum(r.get('droppedUiErrors', 0) for r in group) if 'droppedUiErrors' in group[0] else None,
                           diskErrorsDropped=sum(r.get('droppedDiskErrors', 0) for r in group) if 'droppedDiskErrors' in group[0] else None,
                           failedDiskErrors=sum(r.get('failedDiskErrors', 0) for r in group) if 'failedDiskErrors' in group[0] else None))
    return result


def memory(rows):
    warm = [r for r in rows if r['elapsedSeconds'] >= 20 * 60]
    if len(warm) < 2:
        warm = rows
    return dict(peakPrivateMiB=max(r['peakPrivateBytes'] for r in rows) / MIB,
                peakManagedMiB=max(r['peakManagedBytes'] for r in rows) / MIB,
                lastPrivateMiB=rows[-1]['privateBytes'] / MIB,
                lastManagedMiB=rows[-1]['managedBytes'] / MIB,
                postWarmupPrivateSlopeMiBPerHour=slope(warm, 'privateBytes'),
                postWarmupManagedSlopeMiBPerHour=slope(warm, 'managedBytes'),
                postWarmupPrivateRangeMiB=[min(r['privateBytes'] for r in warm) / MIB, max(r['privateBytes'] for r in warm) / MIB])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('baseline', type=Path)
    parser.add_argument('optimized', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--plot', action='store_true')
    args = parser.parse_args()
    before = load(args.baseline, 3600)
    after = load(args.optimized, 14400)
    args.output.mkdir(parents=True, exist_ok=True)
    output = dict(baseline=dict(metadata=before[0], completed=before[1], memory=memory(before[2]), cases=summary(before[2])),
                  optimized=dict(metadata=after[0], completed=after[1], memory=memory(after[2]), cases=summary(after[2])),
                  limitations=[
                      'Real runner and production WPF log template with simulated input; not the full application or CH9329 hardware.',
                      'Each segment includes an intentionally unpaced pause/stop stress loop. CPU is not typical application CPU.',
                      'CPU 100% represents one logical core. Allocations are cumulative churn, not retained memory.',
                      'Percentiles are measured per segment; the worstWaitMs column is the exact observed maximum, not an inferred global P99.',
                      'Disk-only UI overflow is expected because UI history is intentionally not consumed.',
                      'Simulated failing sinks intentionally lose log records; error-loss counters make this observable.',
                      'Linear memory slopes mix workload phases and are evidence for inspection, not proof of a leak or a strict memory bound.',
                      'Baseline has four modes; optimized adds Important verbosity. Compare matching mode/scenario pairs.',
                  ])
    (args.output / 'comparison.json').write_text(json.dumps(output, ensure_ascii=False, indent=2), encoding='utf-8')
    fields = ['build'] + list(output['baseline']['cases'][0])
    with (args.output / 'comparison.csv').open('w', encoding='utf-8-sig', newline='') as f:
        writer = csv.DictWriter(f, fieldnames=fields); writer.writeheader()
        for build in ['baseline', 'optimized']:
            for case in output[build]['cases']:
                writer.writerow(dict(build=build, **case))
    if args.plot:
        import matplotlib
        matplotlib.use('Agg')
        import matplotlib.pyplot as plt
        fig, axes = plt.subplots(3, 1, figsize=(12, 9), sharex=True, constrained_layout=True)
        for name, data, color in [('Baseline 0.6.27 (1 h)', before[2], '#4477aa'), ('Optimized 0.6.28 (4 h)', after[2], '#cc6677')]:
            minutes = [r['elapsedSeconds'] / 60 for r in data]
            for axis, field in zip(axes, ['privateBytes', 'managedBytes', 'waitMax']):
                values = [r[field] / (MIB if field != 'waitMax' else 1) for r in data]
                axis.plot(minutes, values, label=name, linewidth=1.2, color=color)
                axis.grid(alpha=.2)
        axes[0].set_ylabel('Private memory (MiB)'); axes[1].set_ylabel('Managed heap (MiB)')
        axes[2].set_ylabel('Worst 3-second wait (ms)'); axes[2].set_xlabel('Elapsed minutes within each independent run')
        axes[2].axhline(3000, color='gray', linestyle='--', linewidth=.8)
        axes[0].legend(); axes[0].set_title('Logging validation: independent runs, repeated workload phases')
        fig.savefig(args.output / 'memory-and-wait.png', dpi=160); plt.close(fig)
    print(json.dumps({key: {'durationSeconds': output[key]['completed']['elapsedSeconds'], 'memory': output[key]['memory']} for key in ['baseline', 'optimized']}, indent=2))


if __name__ == '__main__':
    main()
