#!/usr/bin/env python3
"""Summarize latest TensorBoard scalars (ELO, capture/breach rates, rewards, tactical stats) for a training run."""

from pathlib import Path
import sys
from tensorboard.backend.event_processing.event_accumulator import EventAccumulator


TAGS_OF_INTEREST = [
    "Self-play/ELO",
    "Environment/Group Cumulative Reward",
    "Environment/Cumulative Reward",
    "Pursuit/CaptureRate",
    "Pursuit/BreachRate",
    "Pursuit/IntruderCrashRate",
    "Pursuit/IntruderHazardCrashRate",
    "Pursuit/TimeoutRate",
    "Pursuit/EpisodeSteps",
    "Pursuit/InterceptorCrashes",
    "Pursuit/ActiveBuildings",
    "Pursuit/ActiveBridgesAndTunnels",
    "Pursuit/ActiveHazards",
    "Pursuit/ActiveTargetZones",
    "Pursuit/WindStrength",
    "Pursuit/TeamLosRatio",
    "Tactics/FlankAngleDeg",
    "Tactics/InterceptorSpreadMeters",
    "Tactics/MeanThrustUsage",
    "Tactics/SensorNoiseScale",
    "Tactics/SimToRealScale",
    "Tactics/EpisodeDurationSec",
]


def summarize_run(run_dir: Path) -> None:
    if not run_dir.exists():
        raise FileNotFoundError(f"Run directory not found: {run_dir}")

    print(f"=== Run: {run_dir.name} ===")
    behavior_dirs = sorted(p for p in run_dir.iterdir() if p.is_dir())
    for bdir in behavior_dirs:
        event_files = list(bdir.glob("events.out.tfevents.*"))
        if not event_files:
            continue

        acc = EventAccumulator(str(bdir))
        acc.Reload()
        available = set(acc.Tags().get("scalars", []))

        print(f"\n[{bdir.name}]")
        for tag in TAGS_OF_INTEREST:
            if tag in available:
                events = acc.Scalars(tag)
                if events:
                    last = events[-1]
                    print(f"  {tag:36s} step={last.step:10,d}  value={last.value:8.4f}")


def main() -> int:
    results_root = Path(__file__).resolve().parent.parent / "results"
    if len(sys.argv) < 2:
        runs = sorted(p.name for p in results_root.iterdir() if p.is_dir()) if results_root.exists() else []
        print("Usage: inspect_run.py <run-id>")
        if runs:
            print("Available runs:", ", ".join(runs))
        return 1

    summarize_run(results_root / sys.argv[1])
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
