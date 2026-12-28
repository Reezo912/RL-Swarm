"""Validation tests for all ML-Agents YAML training configurations."""
from __future__ import annotations

from pathlib import Path
import importlib.util
import sys

import pytest
import yaml

REPO_ROOT = Path(__file__).resolve().parents[2]
CONFIG_DIR = REPO_ROOT / "ml" / "config"
SCRIPTS_DIR = REPO_ROOT / "ml" / "scripts"
YAML_FILES = sorted(CONFIG_DIR.glob("*.yaml"))


def test_config_files_exist() -> None:
    assert len(YAML_FILES) >= 3, f"Expected training configs in {CONFIG_DIR}"


@pytest.mark.parametrize("cfg_path", YAML_FILES, ids=lambda p: p.name)
def test_config_structural_invariants(cfg_path: Path) -> None:
    raw = yaml.safe_load(cfg_path.read_text(encoding="utf-8"))
    behaviors = raw.get("behaviors", {})
    assert {"InterceptorDrone", "IntruderDrone"}.issubset(behaviors.keys())

    inter = behaviors["InterceptorDrone"]
    intr = behaviors["IntruderDrone"]

    assert inter["trainer_type"] == "poca"
    assert intr["trainer_type"] == "ppo"
    assert inter.get("threaded", True) is False
    assert intr.get("threaded", True) is False

    # 4v1 asymmetric ratio invariants
    assert inter["max_steps"] == 4 * intr["max_steps"]
    assert inter["self_play"]["team_change"] == 4 * intr["self_play"]["team_change"]

    # Production & curriculum configs require recurrent LSTM memory and constant schedules for self-play
    if cfg_path.name != "pursuit_open_fast.yaml":
        assert inter["network_settings"]["memory"]["memory_size"] == 256
        assert intr["network_settings"]["memory"]["memory_size"] == 128
        for name, b in (("InterceptorDrone", inter), ("IntruderDrone", intr)):
            hp = b["hyperparameters"]
            assert hp["learning_rate_schedule"] == "constant", f"{name} LR schedule must stay constant"
            assert hp["beta_schedule"] == "constant", f"{name} beta schedule must stay constant"


@pytest.mark.skipif(importlib.util.find_spec("mlagents") is None, reason="mlagents not installed in lightweight CI")
@pytest.mark.parametrize("cfg_path", YAML_FILES, ids=lambda p: p.name)
def test_mlagents_official_parser(cfg_path: Path) -> None:
    if str(SCRIPTS_DIR) not in sys.path:
        sys.path.insert(0, str(SCRIPTS_DIR))
    from mlagents.plugins.trainer_type import register_trainer_plugins
    import validate_config

    register_trainer_plugins()
    validate_config.validate_file(cfg_path)
