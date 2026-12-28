"""Unit & integration tests for ONNX policy inference, LSTM state propagation, and Classical 3D PN baseline."""
from __future__ import annotations

import math
import sys
from pathlib import Path

import numpy as np
import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
MODELS_DIR = REPO_ROOT / "unity-project" / "Assets" / "Models"
SCRIPTS_DIR = REPO_ROOT / "ml" / "scripts"
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))

from benchmark_onnx import benchmark_model  # noqa: E402
from evaluate import (  # noqa: E402
    ClassicalEvasiveIntruderPolicy,
    ClassicalPNInterceptorPolicy,
    HybridRLPNInterceptorPolicy,
    LIDAR_DIRS,
    LIDAR_MAX_RANGES,
    LIDAR_SCALES,
    OnnxRecurrentPolicy,
    _invert_lidar_distances,
    _invert_soft_rel,
)


def test_lidar_geometry_is_normalized() -> None:
    assert LIDAR_DIRS.shape == (37, 3)
    norms = np.linalg.norm(LIDAR_DIRS, axis=1)
    assert np.allclose(norms, 1.0, atol=1e-5)


def test_soft_rel_inversion_roundtrip() -> None:
    for v in (np.array([10.0, -4.0, 25.0], dtype=np.float32), np.array([-80.0, 12.0, 40.0], dtype=np.float32)):
        half_scale = 25.0
        mag = float(np.linalg.norm(v))
        u = v / (mag + half_scale)
        rec = _invert_soft_rel(u, half_scale)
        assert np.allclose(rec, v, rtol=1e-3, atol=1e-2)


def test_lidar_hyperbolic_compression_roundtrip() -> None:
    true_dists = np.linspace(1.5, 38.0, 37).astype(np.float32)
    comp = (true_dists / (true_dists + 8.0)) * LIDAR_SCALES
    obs = np.zeros((37, 3), dtype=np.float32)
    obs[:, 0] = comp
    obs[:, 1] = 1.0
    rec_dists, hit_mask = _invert_lidar_distances(obs.reshape(-1))
    assert bool(np.all(hit_mask))
    assert np.allclose(rec_dists, true_dists, rtol=1e-3, atol=0.05)


def test_classical_pn_pursuit_and_apf_avoidance() -> None:
    policy = ClassicalPNInterceptorPolicy()
    lidar_clear = np.zeros((1, 111), dtype=np.float32)
    lidar_clear[0, 0::3] = 1.0
    buf_empty = np.zeros((1, 16, 10), dtype=np.float32)

    # Target straight ahead at +30m with valid track -> strong forward pursuit
    vec = np.zeros((1, 34), dtype=np.float32)
    vec[0, 3] = 20.0 / (20.0 + 20.0)  # 20m AGL
    vec[0, 5] = 1.0                    # plenty of ceiling margin
    vec[0, 9:12] = np.array([0.0, 0.0, 30.0 / 55.0], dtype=np.float32)
    vec[0, 17] = 1.0                   # trackValid
    vec[0, 29] = 1.0                   # isClosestRole
    act_clear = policy.act(np.array([0]), [lidar_clear, buf_empty, vec])[0]
    assert act_clear.shape == (4,)
    assert np.all(np.isfinite(act_clear))
    assert act_clear[2] > 0.7, f"Expected strong forward thrust toward intruder, got {act_clear}"

    # Head-on wall at 2.0m on forward ray (index 0) -> APF brakes/reverses & climbs over
    lidar_wall = lidar_clear.copy()
    lidar_wall[0, 0] = (2.0 / (2.0 + 8.0)) * LIDAR_SCALES[0]
    lidar_wall[0, 1] = 1.0
    act_wall = policy.act(np.array([0]), [lidar_wall, buf_empty, vec])[0]
    assert act_wall[2] < act_clear[2], "APF must reduce forward thrust when facing a 2m wall"
    assert act_wall[1] > 0.2, "APF should climb over a close forward facade"


@pytest.mark.parametrize(
    "model_name,vec_dim,mem_dim",
    [
        ("InterceptorDrone.onnx", 34, 256),
        ("IntruderDrone.onnx", 21, 128),
    ],
)
def test_onnx_policy_schema_statefulness_and_latency(model_name: str, vec_dim: int, mem_dim: int) -> None:
    model_path = MODELS_DIR / model_name
    assert model_path.exists(), f"Missing exported model: {model_path}"

    policy = OnnxRecurrentPolicy(model_path, deterministic=True)
    assert policy.has_recurrent
    assert policy.mem_size == mem_dim

    rng = np.random.default_rng(7)
    agent_ids = np.array([10, 11], dtype=np.int32)
    lidar = np.zeros((2, 111), dtype=np.float32)
    lidar[:, 0::3] = 0.9
    buf = np.zeros((2, 16, 10), dtype=np.float32)
    vec = rng.uniform(-0.4, 0.4, size=(2, vec_dim)).astype(np.float32)

    a1 = policy.act(agent_ids, [lidar, buf, vec])
    assert a1.shape == (2, 4)
    assert np.all(np.isfinite(a1))
    assert np.all((a1 >= -1.0) & (a1 <= 1.0))

    # Recurrent hidden state should evolve on step 2 for identical inputs
    a2 = policy.act(agent_ids, [lidar, buf, vec])
    assert not np.allclose(a1, a2, atol=1e-6), "LSTM hidden state did not affect consecutive step"

    # Resetting an agent must restore exact initial-state deterministic response
    policy.reset_agents(np.array([10]))
    a_reset = policy.act(np.array([10]), [lidar[:1], buf[:1], vec[:1]])
    assert np.allclose(a_reset[0], a1[0], atol=1e-5)

    # Single-thread CPU latency must stay well inside 25 Hz (40ms) flight-loop budget (<5ms)
    stats = benchmark_model(model_path, batch_size=1, iters=200, warmup=20, threads=1)
    assert stats["p99_ms"] < 5.0, f"Unexpectedly high ONNX p99 latency: {stats}"

def test_classical_evasive_intruder_ingress_evasion_and_apf() -> None:
    policy = ClassicalEvasiveIntruderPolicy()
    lidar_clear = np.zeros((1, 111), dtype=np.float32)
    lidar_clear[0, 0::3] = 1.0
    buf_empty = np.zeros((1, 16, 10), dtype=np.float32)

    # Helipad 60m straight ahead, clear sky -> strong forward ingress
    vec = np.zeros((1, 21), dtype=np.float32)
    vec[0, 3] = 24.0 / (24.0 + 20.0)
    vec[0, 5] = 1.0
    vec[0, 9:12] = np.array([0.0, 0.0, 60.0 / 85.0], dtype=np.float32)
    act_clear = policy.act(np.array([0]), [lidar_clear, buf_empty, vec])[0]
    assert act_clear.shape == (4,)
    assert np.all(np.isfinite(act_clear))
    assert act_clear[2] > 0.65

    # Detected interceptor straight ahead at 15m -> evasive lateral jink & pullback
    buf_pursuer = buf_empty.copy()
    buf_pursuer[0, 0, 0:3] = np.array([0.0, 0.0, 15.0 / 40.0], dtype=np.float32)
    buf_pursuer[0, 0, 7] = 1.0
    act_evade = policy.act(np.array([0]), [lidar_clear, buf_pursuer, vec])[0]
    assert abs(float(act_evade[0])) > 0.25, f"Expected lateral jink away from pursuer, got {act_evade}"

    # Close 2m wall straight ahead -> APF brakes & climbs
    lidar_wall = lidar_clear.copy()
    lidar_wall[0, 0] = (2.0 / (2.0 + 8.0)) * LIDAR_SCALES[0]
    lidar_wall[0, 1] = 1.0
    act_wall = policy.act(np.array([0]), [lidar_wall, buf_empty, vec])[0]
    assert act_wall[2] < act_clear[2]
    assert act_wall[1] > 0.25


def test_hybrid_rl_pn_handoff_gates_and_lstm_sync() -> None:
    model_path = MODELS_DIR / "InterceptorDrone.onnx"
    hybrid = HybridRLPNInterceptorPolicy(model_path, deterministic=True)
    pure_rl = OnnxRecurrentPolicy(model_path, deterministic=True)

    lidar_clear = np.zeros((1, 111), dtype=np.float32)
    lidar_clear[0, 0::3] = 1.0
    buf_empty = np.zeros((1, 16, 10), dtype=np.float32)
    aid = np.array([42], dtype=np.int32)

    # 1. NO CONTACT patrol (trackValid=0) -> alpha == 0.0, exact RL action
    vec_patrol = np.zeros((1, 34), dtype=np.float32)
    vec_patrol[0, 3] = 20.0 / 40.0
    vec_patrol[0, 5] = 1.0
    assert hybrid.compute_handoff_alpha(lidar_clear[0], vec_patrol[0]) == 0.0
    a_hyb_1 = hybrid.act(aid, [lidar_clear, buf_empty, vec_patrol])
    a_rl_1 = pure_rl.act(aid, [lidar_clear, buf_empty, vec_patrol])
    assert np.allclose(a_hyb_1, a_rl_1, atol=1e-5)

    # 2. Occluded or cluttered wall (<8m) -> yields 100% back to RL (alpha == 0.0)
    vec_los = vec_patrol.copy()
    vec_los[0, 9:12] = np.array([0.0, 0.0, 30.0 / 55.0], dtype=np.float32)
    vec_los[0, 15] = 1.0  # hasLos
    vec_los[0, 16] = 0.0  # fresh track
    vec_los[0, 17] = 1.0  # trackValid
    vec_los[0, 29] = 1.0  # isClosest
    lidar_tight = lidar_clear.copy()
    lidar_tight[0, 0] = (5.0 / (5.0 + 8.0)) * LIDAR_SCALES[0]
    lidar_tight[0, 1] = 1.0
    assert hybrid.compute_handoff_alpha(lidar_tight[0], vec_los[0]) == 0.0

    vec_occluded = vec_los.copy()
    vec_occluded[0, 15] = 0.0
    assert hybrid.compute_handoff_alpha(lidar_clear[0], vec_occluded[0]) == 0.0

    # 3. Clear airspace + direct LOS -> alpha == 1.0 (full 3D True PN terminal handoff)
    assert math.isclose(hybrid.compute_handoff_alpha(lidar_clear[0], vec_los[0]), 1.0, abs_tol=1e-5)
    a_hyb_2 = hybrid.act(aid, [lidar_clear, buf_empty, vec_los])
    pure_rl.act(aid, [lidar_clear, buf_empty, vec_los])  # keep pure_rl LSTM stepped in lockstep
    assert np.all(np.isfinite(a_hyb_2))
    assert a_hyb_2[0, 2] > 0.7, f"Expected strong 3D PN terminal pursuit, got {a_hyb_2}"

    # 4. Return to NO CONTACT -> LSTM hidden state stayed synchronized during PN handoff!
    a_hyb_3 = hybrid.act(aid, [lidar_clear, buf_empty, vec_patrol])
    a_rl_3 = pure_rl.act(aid, [lidar_clear, buf_empty, vec_patrol])
    assert np.allclose(a_hyb_3, a_rl_3, atol=1e-5), "Hybrid LSTM state desynchronized during PN handoff"
