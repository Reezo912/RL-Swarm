#!/usr/bin/env python3
"""Validate ML-Agents YAML configs using ML-Agents' own RunOptions parser."""

from pathlib import Path
import sys

from mlagents.plugins.trainer_type import register_trainer_plugins
from mlagents.trainers.cli_utils import load_config
from mlagents.trainers.settings import RunOptions


def validate_file(path: Path) -> None:
    raw = load_config(str(path))
    opts = RunOptions.from_dict(raw)

    required = {"InterceptorDrone", "IntruderDrone"}
    found = set(opts.behaviors.keys())
    missing = required - found
    if missing:
        raise ValueError(f"{path.name}: missing required behaviors {sorted(missing)}")

    inter = opts.behaviors["InterceptorDrone"]
    intr = opts.behaviors["IntruderDrone"]

    if inter.trainer_type != "poca":
        raise ValueError(f"{path.name}: InterceptorDrone must use trainer_type 'poca', got {inter.trainer_type!r}")
    if inter.self_play is None or intr.self_play is None:
        raise ValueError(f"{path.name}: both behaviors must define self_play for asymmetric co-evolution")
    if inter.threaded or intr.threaded:
        raise ValueError(f"{path.name}: set threaded: false when using self_play")

    ratio = inter.max_steps / max(1, intr.max_steps)
    if abs(ratio - 4.0) > 1e-6:
        raise ValueError(f"{path.name}: expected 4:1 max_steps ratio for 4v1 teams, got {ratio:.2f}")

    tc_ratio = inter.self_play.team_change / max(1, intr.self_play.team_change)
    if abs(tc_ratio - 4.0) > 1e-6:
        raise ValueError(f"{path.name}: expected 4:1 self_play.team_change ratio for 4v1 teams, got {tc_ratio:.2f}")

    print(
        f"[OK] {path.name} | behaviors={sorted(found)} | "
        f"env_params={sorted(opts.environment_parameters.keys())} | "
        f"max_steps=({inter.max_steps:,} / {intr.max_steps:,})"
    )


def main() -> int:
    register_trainer_plugins()
    config_dir = Path(__file__).resolve().parent.parent / "config"
    paths = [Path(p) for p in sys.argv[1:]] if len(sys.argv) > 1 else sorted(config_dir.glob("*.yaml"))
    if not paths:
        print("No YAML configs found.", file=sys.stderr)
        return 1

    for path in paths:
        validate_file(path)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
