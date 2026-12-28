#!/usr/bin/env python3
"""
Idempotent guard patch for an upstream ML-Agents 1.1.0 multi-worker restart bug in
mlagents/trainers/agent_processor.py::AgentProcessor.end_episode().

Upstream only cleans agent IDs present in `_experience_buffers`, leaving stale entries in
`_last_step_result`, `_last_take_action_outputs`, `_group_status`, and `_current_group_obs`
when a Unity worker restarts mid-episode (which later causes KeyError / stale group-obs bugs).

Usage:
  python ml/scripts/patch_mlagents_worker_restart.py --check
  python ml/scripts/patch_mlagents_worker_restart.py
"""
from __future__ import annotations

import argparse
from pathlib import Path
import mlagents.trainers.agent_processor as ap

OLD_BLOCK = """        for _gid in list(self._experience_buffers.keys()):
            self._clean_agent_data(_gid)"""

NEW_BLOCK = """        all_gids = set(self._experience_buffers.keys())
        all_gids.update(self._last_step_result.keys())
        all_gids.update(self._last_take_action_outputs.keys())
        for _gid in list(all_gids):
            self._clean_agent_data(_gid)
        self._group_status.clear()
        self._current_group_obs.clear()"""


def main() -> int:
    parser = argparse.ArgumentParser(description="Check or apply ML-Agents 1.1.0 worker-restart end_episode() fix.")
    parser.add_argument("--check", action="store_true", help="Check status without modifying site-packages.")
    args = parser.parse_args()

    target = Path(ap.__file__).resolve()
    text = target.read_text(encoding="utf-8")
    if NEW_BLOCK in text:
        print(f"[OK] Patch already applied: {target}")
        return 0
    if OLD_BLOCK not in text:
        print(f"[INFO] Expected upstream end_episode() block not found in {target}; nothing to patch.")
        return 0
    if args.check:
        print(f"[NEEDED] Upstream incomplete end_episode() cleanup found in {target}")
        return 1

    target.write_text(text.replace(OLD_BLOCK, NEW_BLOCK, 1), encoding="utf-8")
    print(f"[PATCHED] Fixed AgentProcessor.end_episode() cleanup in {target}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
