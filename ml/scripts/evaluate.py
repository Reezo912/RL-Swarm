#!/usr/bin/env python3
"""
Reproducible headless evaluation & ablation benchmark for RL-Swarm (4v1 Counter-UAS).

Evaluates trained ONNX policies and a fair non-privileged classical 3D Proportional Navigation
(3D TPN + 3D LiDAR Artificial Potential Field) baseline across:
  - In-distribution training cities (16 OSM+DEM districts, district_split=0)
  - Unseen zero-shot hold-out cities (4 OSM+DEM districts, district_split=1)
  - Safety filter ablation: Shield ON vs Pure RL (safety_shield_enabled=0)
  - Degraded swarm robustness: 4v1 nominal vs 3v1 (active_interceptors=3)
  - Classical non-RL guidance baseline (3D Proportional Navigation + LiDAR APF) on identical sensors

Usage:
  python ml/scripts/evaluate.py --suite full --episodes 160 --out ml/results/benchmark_report.json
  python ml/scripts/evaluate.py --scenario zeroshot_rl_shield_on --episodes 80
"""
from __future__ import annotations

import argparse
import json
import math
import time
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any

import numpy as np
import onnxruntime as ort

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_BUILD = REPO_ROOT / "builds" / "linux" / "pursuit_env.x86_64"
DEFAULT_MODELS_DIR = REPO_ROOT / "unity-project" / "Assets" / "Models"

# Exact 37-ray 3D LiDAR unit directions matching RealisticLidar3DSensorComponent.cs
_LIDAR_HORIZ_AZ = [0.0, 15.0, -15.0, 30.0, -30.0, 45.0, -45.0, 60.0, -60.0, 75.0, -75.0, 95.0, -95.0, 125.0, -125.0, 155.0, -155.0]
_LIDAR_VERT_AZ = [0.0, 22.0, -22.0, 45.0, -45.0, 75.0, -75.0, 115.0, -115.0, 180.0]


def build_lidar_geometry() -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Returns (dirs [37,3], max_ranges [37], scales [37]) matching RealisticLidar3DSensorComponent."""
    dirs = []
    ranges = []
    for deg in _LIDAR_HORIZ_AZ:
        rad = math.radians(deg)
        dirs.append([math.sin(rad), 0.0, math.cos(rad)])
        ranges.append(45.0)
    elev = math.radians(22.0)
    cos_e, sin_e = math.cos(elev), math.sin(elev)
    for sign in (1.0, -1.0):
        for deg in _LIDAR_VERT_AZ:
            rad = math.radians(deg)
            dirs.append([math.sin(rad) * cos_e, sign * sin_e, math.cos(rad) * cos_e])
            ranges.append(40.0)
    dirs_arr = np.asarray(dirs, dtype=np.float32)
    dirs_arr /= np.linalg.norm(dirs_arr, axis=1, keepdims=True)
    ranges_arr = np.asarray(ranges, dtype=np.float32)
    scales_arr = (ranges_arr + 8.0) / ranges_arr
    return dirs_arr, ranges_arr, scales_arr


LIDAR_DIRS, LIDAR_MAX_RANGES, LIDAR_SCALES = build_lidar_geometry()


class OnnxRecurrentPolicy:
    """Runs an exported ML-Agents ONNX policy with per-agent LSTM recurrent state management."""

    def __init__(self, onnx_path: Path, deterministic: bool = True) -> None:
        if not onnx_path.exists():
            raise FileNotFoundError(f"ONNX model not found: {onnx_path}")
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = 2
        opts.inter_op_num_threads = 1
        opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        self.session = ort.InferenceSession(str(onnx_path), sess_options=opts, providers=["CPUExecutionProvider"])
        self.deterministic = deterministic
        self.input_names = [i.name for i in self.session.get_inputs()]
        self.output_names = [o.name for o in self.session.get_outputs()]
        self.action_out_name = (
            "deterministic_continuous_actions"
            if (deterministic and "deterministic_continuous_actions" in self.output_names)
            else "continuous_actions"
        )
        self.has_recurrent = "recurrent_in" in self.input_names
        self.mem_size = 0
        if self.has_recurrent:
            rec_inp = next(i for i in self.session.get_inputs() if i.name == "recurrent_in")
            self.mem_size = int(rec_inp.shape[-1])
        self._states: dict[int, np.ndarray] = {}

    def reset_agents(self, agent_ids: np.ndarray) -> None:
        for aid in agent_ids:
            self._states.pop(int(aid), None)

    def reset_all(self) -> None:
        self._states.clear()

    def act(self, agent_ids: np.ndarray, obs_list: list[np.ndarray]) -> np.ndarray:
        n = len(agent_ids)
        if n == 0:
            return np.zeros((0, 4), dtype=np.float32)

        feeds: dict[str, np.ndarray] = {}
        for idx, arr in enumerate(obs_list):
            feeds[f"obs_{idx}"] = np.asarray(arr, dtype=np.float32)

        if self.has_recurrent:
            mem = np.zeros((n, 1, self.mem_size), dtype=np.float32)
            for row, aid in enumerate(agent_ids):
                prev = self._states.get(int(aid))
                if prev is not None:
                    mem[row] = prev
            feeds["recurrent_in"] = mem

        outs = self.session.run(
            [self.action_out_name, "recurrent_out"] if self.has_recurrent else [self.action_out_name],
            feeds,
        )
        actions = np.clip(np.asarray(outs[0], dtype=np.float32), -1.0, 1.0)
        if self.has_recurrent:
            next_mem = np.asarray(outs[1], dtype=np.float32)
            for row, aid in enumerate(agent_ids):
                self._states[int(aid)] = next_mem[row]
        return actions


def _invert_soft_rel(u: np.ndarray, half_scale: float) -> np.ndarray:
    """Inverts DroneAgentBase.SoftNormalizeRelPos: u = v / (|v| + half_scale)."""
    mag = float(np.linalg.norm(u))
    if mag < 1e-5:
        return np.zeros(3, dtype=np.float32)
    dist = half_scale * mag / max(0.02, 1.0 - min(mag, 0.98))
    return (u / mag) * dist


def _invert_lidar_distances(obs_lidar: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """Extracts true metric distances (m) and static-hit mask from the 111-float LiDAR tensor."""
    reshaped = obs_lidar.reshape(37, 3)
    comp = np.clip(reshaped[:, 0], 0.0, 0.9999)
    hit_static = reshaped[:, 1] > 0.5
    denom = np.maximum(1e-3, LIDAR_SCALES - comp)
    dists = np.minimum(LIDAR_MAX_RANGES, (8.0 * comp) / denom)
    return dists, hit_static


class ClassicalPNInterceptorPolicy:
    """
    Non-privileged Classical 3D True Proportional Navigation (3D TPN, N=3.5) +
    Role-Assigned Pincer + 3D LiDAR Artificial Potential Field (APF) + Teammate/EW Repulsion.

    Consumes STRICTLY the exact same egocentric observations (obs_0, obs_1, obs_2) as the RL policy.
    """

    def __init__(self, nav_gain: float = 3.5, ref_speed: float = 23.0) -> None:
        self.nav_gain = nav_gain
        self.ref_speed = ref_speed

    def reset_agents(self, agent_ids: np.ndarray) -> None:
        pass

    def reset_all(self) -> None:
        pass

    def _act_single(self, lidar_111: np.ndarray, buf_16x10: np.ndarray, vec_34: np.ndarray) -> np.ndarray:
        own_vel = np.array([vec_34[0] * 23.0, vec_34[1] * 11.0, vec_34[2] * 23.0], dtype=np.float32)
        agl_norm = float(np.clip(vec_34[3], 0.0, 0.98))
        agl_m = 20.0 * agl_norm / max(0.02, 1.0 - agl_norm)
        ceil_margin = float(vec_34[5])

        track_valid = float(vec_34[17]) > 0.5
        r_helipad = _invert_soft_rel(vec_34[18:21], 30.0)
        r_aim = _invert_soft_rel(vec_34[26:29], 25.0)
        is_closest = float(vec_34[29]) > 0.5
        flank_sign = float(vec_34[30])

        if track_valid:
            r_tgt = _invert_soft_rel(vec_34[9:12], 25.0)
            v_rel = vec_34[12:15] * self.ref_speed
            dist_tgt = float(np.linalg.norm(r_tgt))

            if is_closest or dist_tgt < 26.0:
                # 3D True Proportional Navigation: a_PN = N * V_c * (Omega x r_hat)
                r_hat = r_tgt / max(dist_tgt, 0.5)
                v_c = max(6.0, float(-np.dot(v_rel, r_hat)))
                omega = np.cross(r_tgt, v_rel) / max(dist_tgt * dist_tgt, 4.0)
                a_pn = self.nav_gain * v_c * np.cross(omega, r_hat)
                # Combine closing pursuit along LOS with PN lead velocity
                t_look = min(0.85, dist_tgt / self.ref_speed)
                v_des = r_hat * self.ref_speed + a_pn * t_look
            else:
                # Flankers & goalkeeper intercept the tactical pincer aim point with lead
                aim_dist = float(np.linalg.norm(r_aim))
                aim_dir = r_aim / max(aim_dist, 0.5)
                v_des = aim_dir * self.ref_speed + 0.35 * v_rel
            yaw_target = r_tgt
        else:
            # NO CONTACT perimeter patrol orbit around the nearest protected helipad
            pad_xz = np.array([r_helipad[0], 0.0, r_helipad[2]], dtype=np.float32)
            pad_d = float(np.linalg.norm(pad_xz))
            orbit_r = 40.0
            if pad_d > 1.0:
                rad_in = pad_xz / pad_d
                tang = np.array([-rad_in[2], 0.0, rad_in[0]], dtype=np.float32)
                if flank_sign < -0.1:
                    tang = -tang
                radial_err = np.clip((pad_d - orbit_r) / 25.0, -1.0, 1.0)
                v_des = (tang * 0.85 + rad_in * radial_err * 0.65) * 14.0
                yaw_target = -rad_in * 0.6 + tang * 0.8  # Sweep 120deg EO/IR cone outward
            else:
                v_des = np.array([0.0, 0.0, 12.0], dtype=np.float32)
                yaw_target = v_des
            # Hold ~26m AGL during patrol
            v_des[1] = float(np.clip((26.0 - agl_m) * 0.45, -6.0, 7.0))

        # 3D LiDAR Artificial Potential Field (APF) static obstacle avoidance
        dists, hit_static = _invert_lidar_distances(lidar_111)
        repulse = np.zeros(3, dtype=np.float32)
        apf_range = 14.0
        for k in range(37):
            if not hit_static[k]:
                continue
            d = float(dists[k])
            if d < apf_range:
                strength = ((1.0 / max(d, 0.8)) - (1.0 / apf_range)) * 18.0
                repulse -= LIDAR_DIRS[k] * min(strength, 22.0)

        # Climb-over assist if head-on forward facade is close (<11m)
        fwd_blocked = np.any(hit_static[:5] & (dists[:5] < 11.0))
        if fwd_blocked and ceil_margin > 0.25:
            repulse[1] += 8.5

        # Teammate separation & discovered EW Jamming hazard repulsion from BufferSensor (16 x 10)
        for row in buf_16x10:
            is_mate = row[7] > 0.5 and row[6] > 0.5
            is_hazard = row[9] > 0.5
            if is_mate:
                r_m = _invert_soft_rel(row[0:3], 30.0)
                dm = float(np.linalg.norm(r_m))
                if 0.2 < dm < 9.0:
                    repulse -= (r_m / dm) * (9.0 - dm) * 1.4
            elif is_hazard:
                r_h = _invert_soft_rel(row[0:3], 30.0)
                dh = float(np.linalg.norm(r_h))
                if 0.2 < dh < 24.0:
                    repulse -= (r_h / dh) * (24.0 - dh) * 1.2

        # Soft AGL floor guard unless diving for terminal capture (<12m)
        diving_capture = track_valid and float(np.linalg.norm(_invert_soft_rel(vec_34[9:12], 25.0))) < 12.0
        if not diving_capture and agl_m < 7.0:
            repulse[1] += (7.0 - agl_m) * 1.8

        v_total = v_des + repulse
        # Normalize to [-1, 1] action space (DroneController maps right, up, forward, yaw)
        horiz = math.hypot(float(v_total[0]), float(v_total[2]))
        if horiz > self.ref_speed:
            scale_h = self.ref_speed / horiz
            v_total[0] *= scale_h
            v_total[2] *= scale_h

        act_right = float(np.clip(v_total[0] / self.ref_speed, -1.0, 1.0))
        act_up = float(np.clip(v_total[1] / 11.0, -1.0, 1.0))
        act_fwd = float(np.clip(v_total[2] / self.ref_speed, -1.0, 1.0))
        yaw_rad = math.atan2(float(yaw_target[0]), float(yaw_target[2]))
        act_yaw = float(np.clip(yaw_rad / 0.85, -1.0, 1.0))
        return np.array([act_right, act_up, act_fwd, act_yaw], dtype=np.float32)

    def act(self, agent_ids: np.ndarray, obs_list: list[np.ndarray]) -> np.ndarray:
        n = len(agent_ids)
        if n == 0:
            return np.zeros((0, 4), dtype=np.float32)
        obs_lidar, obs_buf, obs_vec = obs_list[0], obs_list[1], obs_list[2]
        out = np.zeros((n, 4), dtype=np.float32)
        for i in range(n):
            out[i] = self._act_single(obs_lidar[i], obs_buf[i], obs_vec[i])
        return out


class HybridRLPNInterceptorPolicy:
    """
    Hierarchical Hybrid Guidance: MA-POCA+LSTM RL -> 3D True Proportional Navigation handoff.

    Uses strictly the exact same non-privileged observations (obs_0, obs_1, obs_2):
      - Always steps the ONNX LSTM on every tick so recurrent memory stays synchronized.
      - Maintains 100% MA-POCA+LSTM authority during NO CONTACT patrol, occluded tracking,
        EW jamming exposure, low-AGL terrain skimming, and cluttered urban canyons.
      - Smoothly blends (alpha in [0, 1]) into 3D True Proportional Navigation (N=3.5) only
        when a fresh direct-LOS target track and wide 3D LiDAR clearance are verified.
    """

    def __init__(
        self,
        onnx_path: Path,
        deterministic: bool = True,
        d_lo: float = 8.0,
        d_hi: float = 14.0,
        fwd_lo: float = 10.0,
        fwd_hi: float = 16.0,
        nav_gain: float = 3.5,
    ) -> None:
        self.rl = OnnxRecurrentPolicy(onnx_path, deterministic=deterministic)
        self.pn = ClassicalPNInterceptorPolicy(nav_gain=nav_gain)
        self.d_lo = d_lo
        self.d_hi = d_hi
        self.fwd_lo = fwd_lo
        self.fwd_hi = fwd_hi
        self.alpha_sum = 0.0
        self.tick_count = 0

    def reset_agents(self, agent_ids: np.ndarray) -> None:
        self.rl.reset_agents(agent_ids)

    def reset_all(self) -> None:
        self.rl.reset_all()
        self.alpha_sum = 0.0
        self.tick_count = 0

    @property
    def pn_duty_cycle(self) -> float:
        return self.alpha_sum / max(1, self.tick_count)

    def compute_handoff_alpha(self, lidar_111: np.ndarray, vec_34: np.ndarray) -> float:
        track_valid = float(vec_34[17]) > 0.5
        has_los = float(vec_34[15]) > 0.5
        staleness = float(vec_34[16])
        jamming = float(vec_34[21])
        if not (track_valid and has_los and staleness < 0.25 and jamming < 0.20):
            return 0.0

        r_tgt = _invert_soft_rel(vec_34[9:12], 25.0)
        dist_tgt = float(np.linalg.norm(r_tgt))
        agl_norm = float(np.clip(vec_34[3], 0.0, 0.98))
        agl_m = 20.0 * agl_norm / max(0.02, 1.0 - agl_norm)

        dists, hit_static = _invert_lidar_distances(lidar_111)
        min_d = float(np.min(dists[hit_static])) if np.any(hit_static) else 45.0
        fwd_hits = hit_static[:5]
        fwd_d = float(np.min(dists[:5][fwd_hits])) if np.any(fwd_hits) else 45.0

        c_all = float(np.clip((min_d - self.d_lo) / max(0.5, self.d_hi - self.d_lo), 0.0, 1.0))
        c_fwd = float(np.clip((fwd_d - self.fwd_lo) / max(0.5, self.fwd_hi - self.fwd_lo), 0.0, 1.0))
        c_agl = 1.0 if dist_tgt < 12.0 else float(np.clip((agl_m - 6.0) / 4.0, 0.0, 1.0))
        return c_all * c_fwd * c_agl

    def act(self, agent_ids: np.ndarray, obs_list: list[np.ndarray]) -> np.ndarray:
        n = len(agent_ids)
        if n == 0:
            return np.zeros((0, 4), dtype=np.float32)

        # Step ONNX LSTM unconditionally so recurrent hidden state stays hot across handoffs
        u_rl = self.rl.act(agent_ids, obs_list)
        obs_lidar, obs_buf, obs_vec = obs_list[0], obs_list[1], obs_list[2]
        out = u_rl.copy()

        for i in range(n):
            alpha = self.compute_handoff_alpha(obs_lidar[i], obs_vec[i])
            if alpha > 1e-3:
                u_pn = self.pn._act_single(obs_lidar[i], obs_buf[i], obs_vec[i])
                out[i] = (1.0 - alpha) * u_rl[i] + alpha * u_pn
            self.alpha_sum += alpha
            self.tick_count += 1
        return np.clip(out, -1.0, 1.0)


class ClassicalEvasiveIntruderPolicy:
    """
    Non-privileged Classical Evasive Intruder (roof-skimming ingress + lateral FPV/RF jink +
    3D LiDAR APF + terminal kamikaze dive) consuming strictly obs_0(111), obs_1(16x10), obs_2(21).
    Used for out-of-distribution (OOD) cross-evaluation against RL, Classical PN, and Hybrid defenders.
    """

    def __init__(self, ref_speed: float = 17.5) -> None:
        self.ref_speed = ref_speed

    def reset_agents(self, agent_ids: np.ndarray) -> None:
        pass

    def reset_all(self) -> None:
        pass

    def _act_single(self, lidar_111: np.ndarray, buf_16x10: np.ndarray, vec_21: np.ndarray) -> np.ndarray:
        agl_norm = float(np.clip(vec_21[3], 0.0, 0.98))
        agl_m = 20.0 * agl_norm / max(0.02, 1.0 - agl_norm)
        ceil_margin = float(vec_21[5])
        r_zone = _invert_soft_rel(vec_21[9:12], 25.0)
        zone_dist = float(np.linalg.norm(r_zone))
        horiz_zone = math.hypot(float(r_zone[0]), float(r_zone[2]))

        dists, hit_static = _invert_lidar_distances(lidar_111)
        min_d = float(np.min(dists[hit_static])) if np.any(hit_static) else 45.0

        zone_dir = r_zone / max(zone_dist, 0.5)
        v_des = zone_dir * self.ref_speed
        if horiz_zone > 42.0:
            v_des[1] = float(np.clip((26.0 - agl_m) * 0.55, -5.0, 6.5))
        elif horiz_zone > 18.0:
            v_des[1] = float(np.clip((r_zone[1] + 6.0) * 0.45, -7.5, 5.0))
        else:
            v_des = zone_dir * self.ref_speed

        evade = np.zeros(3, dtype=np.float32)
        for idx, row in enumerate(buf_16x10):
            if row[7] > 0.5:
                r_p = _invert_soft_rel(row[0:3], 25.0)
                dp = float(np.linalg.norm(r_p))
                if 0.2 < dp < 65.0:
                    away = -r_p / dp
                    lat = np.array([-away[2], 0.0, away[0]], dtype=np.float32)
                    ln = float(np.linalg.norm(lat))
                    if ln > 1e-3:
                        lat /= ln
                    side = 1.0 if (idx % 2 == 0) else -1.0
                    urgency = (65.0 - dp) / 65.0
                    evade += (away * 0.60 + lat * (0.95 * side)) * (urgency * 14.0)
            elif row[9] > 0.5:
                r_h = _invert_soft_rel(row[0:3], 25.0)
                dh = float(np.linalg.norm(r_h))
                if 0.2 < dh < 25.0:
                    evade -= (r_h / dh) * (25.0 - dh) * 1.4

        repulse = np.zeros(3, dtype=np.float32)
        apf_range = 16.0
        for k in range(37):
            if not hit_static[k]:
                continue
            d = float(dists[k])
            if d < apf_range:
                strength = ((1.0 / max(d, 0.9)) - (1.0 / apf_range)) * 24.0
                repulse -= LIDAR_DIRS[k] * min(strength, 26.0)

        if np.any(hit_static[:7] & (dists[:7] < 14.0)) and ceil_margin > 0.22:
            repulse[1] += 10.5
        if horiz_zone > 16.0 and agl_m < 8.5:
            repulse[1] += (8.5 - agl_m) * 2.2

        evade_scale = float(np.clip((min_d - 4.0) / 8.0, 0.15, 1.0))
        v_tot = v_des + evade * evade_scale + repulse

        max_h = self.ref_speed * (0.65 if min_d < 7.0 else 1.0)
        horiz = math.hypot(float(v_tot[0]), float(v_tot[2]))
        if horiz > max_h:
            s = max_h / horiz
            v_tot[0] *= s
            v_tot[2] *= s

        act_r = float(np.clip(v_tot[0] / self.ref_speed, -1.0, 1.0))
        act_u = float(np.clip(v_tot[1] / 8.0, -1.0, 1.0))
        act_f = float(np.clip(v_tot[2] / self.ref_speed, -1.0, 1.0))
        yaw_rad = math.atan2(float(v_tot[0]), float(v_tot[2])) if horiz > 0.5 else 0.0
        act_y = float(np.clip(yaw_rad / 0.85, -1.0, 1.0))
        return np.array([act_r, act_u, act_f, act_y], dtype=np.float32)

    def act(self, agent_ids: np.ndarray, obs_list: list[np.ndarray]) -> np.ndarray:
        n = len(agent_ids)
        if n == 0:
            return np.zeros((0, 4), dtype=np.float32)
        out = np.zeros((n, 4), dtype=np.float32)
        for i in range(n):
            out[i] = self._act_single(obs_list[0][i], obs_list[1][i], obs_list[2][i])
        return out


@dataclass
class ScenarioSpec:
    name: str
    description: str
    interceptor_mode: str  # "rl" | "classical_pn" | "hybrid_rl_pn"
    district_split: int    # 0=train(16), 1=eval(4 zero-shot), 2=all(20)
    safety_shield: int     # 1=ON, 0=OFF (Pure)
    active_interceptors: int = 4
    intruder_mode: str = "rl"  # "rl" | "classical_evasive"
    num_hazards: float = 4.0
    wind_strength: float = 4.0
    num_vehicles: float = 54.0


STANDARD_SCENARIOS: dict[str, ScenarioSpec] = {
    "train_rl_shield_on": ScenarioSpec(
        name="train_rl_shield_on",
        description="16 Train Cities | MA-POCA+LSTM RL | Safety Filter ON | 4v1",
        interceptor_mode="rl",
        district_split=0,
        safety_shield=1,
    ),
    "zeroshot_rl_shield_on": ScenarioSpec(
        name="zeroshot_rl_shield_on",
        description="4 Unseen Zero-Shot Cities | MA-POCA+LSTM RL | Safety Filter ON | 4v1",
        interceptor_mode="rl",
        district_split=1,
        safety_shield=1,
    ),
    "train_rl_pure": ScenarioSpec(
        name="train_rl_pure",
        description="16 Train Cities | Pure RL (Safety Filter OFF) | 4v1",
        interceptor_mode="rl",
        district_split=0,
        safety_shield=0,
    ),
    "zeroshot_rl_pure": ScenarioSpec(
        name="zeroshot_rl_pure",
        description="4 Unseen Zero-Shot Cities | Pure RL (Safety Filter OFF) | 4v1",
        interceptor_mode="rl",
        district_split=1,
        safety_shield=0,
    ),
    "zeroshot_rl_3v1": ScenarioSpec(
        name="zeroshot_rl_3v1",
        description="4 Unseen Zero-Shot Cities | Degraded Swarm RL (1 Drone Lost) | 3v1",
        interceptor_mode="rl",
        district_split=1,
        safety_shield=1,
        active_interceptors=3,
    ),
    "train_classical_pn": ScenarioSpec(
        name="train_classical_pn",
        description="16 Train Cities | Classical 3D Proportional Nav + LiDAR APF | 4v1",
        interceptor_mode="classical_pn",
        district_split=0,
        safety_shield=1,
    ),
    "zeroshot_classical_pn": ScenarioSpec(
        name="zeroshot_classical_pn",
        description="4 Unseen Zero-Shot Cities | Classical 3D Proportional Nav + LiDAR APF | 4v1",
        interceptor_mode="classical_pn",
        district_split=1,
        safety_shield=1,
    ),
    "zeroshot_classical_pn_pure": ScenarioSpec(
        name="zeroshot_classical_pn_pure",
        description="4 Unseen Zero-Shot Cities | Classical 3D PN + APF (Safety Filter OFF) | 4v1",
        interceptor_mode="classical_pn",
        district_split=1,
        safety_shield=0,
    ),
    "train_hybrid_rl_pn": ScenarioSpec(
        name="train_hybrid_rl_pn",
        description="16 Train Cities | Hybrid MA-POCA+LSTM -> 3D PN | Safety Filter ON | 4v1",
        interceptor_mode="hybrid_rl_pn",
        district_split=0,
        safety_shield=1,
    ),
    "zeroshot_hybrid_rl_pn": ScenarioSpec(
        name="zeroshot_hybrid_rl_pn",
        description="4 Unseen Zero-Shot Cities | Hybrid MA-POCA+LSTM -> 3D PN | Safety Filter ON | 4v1",
        interceptor_mode="hybrid_rl_pn",
        district_split=1,
        safety_shield=1,
    ),
    "zeroshot_hybrid_rl_pn_pure": ScenarioSpec(
        name="zeroshot_hybrid_rl_pn_pure",
        description="4 Unseen Zero-Shot Cities | Hybrid MA-POCA+LSTM -> 3D PN (Safety Filter OFF) | 4v1",
        interceptor_mode="hybrid_rl_pn",
        district_split=1,
        safety_shield=0,
    ),
    "zeroshot_rl_vs_classical_intr": ScenarioSpec(
        name="zeroshot_rl_vs_classical_intr",
        description="4 Unseen Zero-Shot Cities | MA-POCA+LSTM RL vs. Classical Evasive Intruder | 4v1",
        interceptor_mode="rl",
        intruder_mode="classical_evasive",
        district_split=1,
        safety_shield=1,
    ),
    "zeroshot_hybrid_vs_classical_intr": ScenarioSpec(
        name="zeroshot_hybrid_vs_classical_intr",
        description="4 Unseen Zero-Shot Cities | Hybrid RL -> 3D PN vs. Classical Evasive Intruder | 4v1",
        interceptor_mode="hybrid_rl_pn",
        intruder_mode="classical_evasive",
        district_split=1,
        safety_shield=1,
    ),
    "zeroshot_pn_vs_classical_intr": ScenarioSpec(
        name="zeroshot_pn_vs_classical_intr",
        description="4 Unseen Zero-Shot Cities | Classical 3D PN + APF vs. Classical Evasive Intruder | 4v1",
        interceptor_mode="classical_pn",
        intruder_mode="classical_evasive",
        district_split=1,
        safety_shield=1,
    ),
}


def summarize_metric(values: list[float]) -> dict[str, float]:
    if not values:
        return {"mean": float("nan"), "std": float("nan"), "ci95": float("nan"), "n": 0}
    arr = np.asarray(values, dtype=np.float64)
    mean = float(np.mean(arr))
    std = float(np.std(arr, ddof=1)) if len(arr) > 1 else 0.0
    ci95 = float(1.96 * std / math.sqrt(len(arr))) if len(arr) > 1 else 0.0
    return {"mean": round(mean, 4), "std": round(std, 4), "ci95": round(ci95, 4), "n": int(len(arr))}


def run_scenario(
    spec: ScenarioSpec,
    build_path: Path,
    interceptor_onnx: Path,
    intruder_onnx: Path,
    target_episodes: int,
    base_port: int,
    seed: int,
    deterministic: bool,
) -> dict[str, Any]:
    from mlagents_envs.base_env import ActionTuple
    from mlagents_envs.environment import UnityEnvironment
    from mlagents_envs.side_channel.engine_configuration_channel import EngineConfigurationChannel
    from mlagents_envs.side_channel.environment_parameters_channel import EnvironmentParametersChannel
    from mlagents_envs.side_channel.stats_side_channel import StatsSideChannel

    engine_ch = EngineConfigurationChannel()
    env_params = EnvironmentParametersChannel()
    stats_ch = StatsSideChannel()

    # Exact Stage 4 operational evaluation parameters
    env_params.set_float_parameter("num_buildings", 50.0)
    env_params.set_float_parameter("num_bridges_tunnels", 14.0)
    env_params.set_float_parameter("num_hazard_zones", spec.num_hazards)
    env_params.set_float_parameter("num_target_zones", 2.0)
    env_params.set_float_parameter("wind_strength", spec.wind_strength)
    env_params.set_float_parameter("spawn_distance_scale", 1.0)
    env_params.set_float_parameter("capture_radius", 3.8)
    env_params.set_float_parameter("intruder_speed_ratio", 0.76)
    env_params.set_float_parameter("shaping_weight", 0.0)
    env_params.set_float_parameter("occlusion_enabled", 1.0)
    env_params.set_float_parameter("blind_start", 1.0)
    env_params.set_float_parameter("sensor_noise_scale", 1.0)
    env_params.set_float_parameter("num_vehicles", spec.num_vehicles)
    env_params.set_float_parameter("sim_to_real_scale", 1.0)
    env_params.set_float_parameter("district_split", float(spec.district_split))
    env_params.set_float_parameter("safety_shield_enabled", float(spec.safety_shield))
    env_params.set_float_parameter("active_interceptors", float(spec.active_interceptors))
    engine_ch.set_configuration_parameters(time_scale=20.0, quality_level=0)

    if spec.interceptor_mode == "rl":
        inter_policy: Any = OnnxRecurrentPolicy(interceptor_onnx, deterministic=deterministic)
    elif spec.interceptor_mode == "hybrid_rl_pn":
        inter_policy = HybridRLPNInterceptorPolicy(interceptor_onnx, deterministic=deterministic)
    else:
        inter_policy = ClassicalPNInterceptorPolicy()

    intr_policy: Any = (
        OnnxRecurrentPolicy(intruder_onnx, deterministic=deterministic)
        if spec.intruder_mode == "rl"
        else ClassicalEvasiveIntruderPolicy()
    )

    env = UnityEnvironment(
        file_name=str(build_path),
        base_port=base_port,
        seed=seed,
        no_graphics=True,
        side_channels=[engine_ch, env_params, stats_ch],
        additional_args=["-logFile", f"/tmp/rlswarm_eval_{spec.name}.log"],
        timeout_wait=90,
    )

    collected: dict[str, list[float]] = {}
    t0 = time.perf_counter()
    decision_steps = 0
    try:
        env.reset()
        bnames = list(env.behavior_specs.keys())
        inter_beh = next(b for b in bnames if b.startswith("InterceptorDrone"))
        intr_beh = next(b for b in bnames if b.startswith("IntruderDrone"))

        # Clear any stats from initial reset
        stats_ch.get_and_reset_stats()

        while len(collected.get("Pursuit/CaptureRate", [])) < target_episodes:
            for beh, policy in ((inter_beh, inter_policy), (intr_beh, intr_policy)):
                dec, term = env.get_steps(beh)
                if len(term.agent_id) > 0:
                    policy.reset_agents(term.agent_id)
                if len(dec.agent_id) > 0:
                    acts = policy.act(dec.agent_id, dec.obs)
                    env.set_actions(beh, ActionTuple(continuous=acts))

            env.step()
            decision_steps += 1

            batch_stats = stats_ch.get_and_reset_stats()
            for key, entries in batch_stats.items():
                bucket = collected.setdefault(key, [])
                for val, _ in entries:
                    if math.isfinite(val):
                        bucket.append(float(val))
    finally:
        env.close()

    elapsed = time.perf_counter() - t0
    ep_count = len(collected.get("Pursuit/CaptureRate", []))
    metrics = {k: summarize_metric(v[:target_episodes] if k.startswith("Pursuit/") else v) for k, v in sorted(collected.items())}
    if isinstance(inter_policy, HybridRLPNInterceptorPolicy):
        metrics["Hybrid/PnHandoffDutyCycle"] = {
            "mean": round(inter_policy.pn_duty_cycle, 4),
            "std": 0.0,
            "ci95": 0.0,
            "n": int(inter_policy.tick_count),
        }
    return {
        "scenario": asdict(spec),
        "episodes": min(ep_count, target_episodes),
        "total_collected_episodes": ep_count,
        "decision_steps": decision_steps,
        "elapsed_sec": round(elapsed, 2),
        "deterministic": deterministic,
        "seed": seed,
        "metrics": metrics,
    }


def format_markdown_table(results: list[dict[str, Any]]) -> str:
    header = (
        "| Scenario | Episodes | Capture % | Breach % | Intruder Crash % | Interc. Crashes / Ep | "
        "Interc. Shield % | Close Flank (deg) | Mean Duration (s) | Avg Buildings |\n"
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"
    )
    rows = [header]
    for r in results:
        m = r["metrics"]
        def pct(k: str) -> str:
            d = m.get(k)
            if not d or d["n"] == 0:
                return "-"
            return f"{d['mean']*100:.1f} +/- {d['ci95']*100:.1f}"

        def num(k: str, fmt: str = ".2f") -> str:
            d = m.get(k)
            if not d or d["n"] == 0:
                return "-"
            return f"{d['mean']:{fmt}}"

        rows.append(
            f"| {r['scenario']['description']} | {r['episodes']} | "
            f"{pct('Pursuit/CaptureRate')} | {pct('Pursuit/BreachRate')} | "
            f"{pct('Pursuit/IntruderCrashRate')} | {num('Pursuit/InterceptorCrashes', '.3f')} | "
            f"{pct('Safety/InterceptorShieldActiveRate')} | {num('Tactics/CloseFlankAngleDeg', '.1f')} | "
            f"{num('Tactics/EpisodeDurationSec', '.1f')} | {num('Pursuit/ActiveBuildings', '.0f')} |"
        )
    return "\n".join(rows)


def main() -> int:
    parser = argparse.ArgumentParser(description="Reproducible RL-Swarm 4v1 C-UAS evaluation & ablation benchmark.")
    parser.add_argument("--build", type=Path, default=DEFAULT_BUILD, help="Path to headless Linux Unity executable.")
    parser.add_argument("--interceptor-onnx", type=Path, default=DEFAULT_MODELS_DIR / "InterceptorDrone.onnx")
    parser.add_argument("--intruder-onnx", type=Path, default=DEFAULT_MODELS_DIR / "IntruderDrone.onnx")
    parser.add_argument("--suite", choices=["full", "core", "hybrid_and_cross", "custom"], default="full")
    parser.add_argument("--scenario", action="append", choices=sorted(STANDARD_SCENARIOS.keys()), default=[])
    parser.add_argument("--episodes", type=int, default=160, help="Completed episodes per scenario (default: 160).")
    parser.add_argument("--base-port", type=int, default=5110)
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--stochastic", action="store_true", help="Use stochastic policy actions instead of deterministic mean.")
    parser.add_argument("--merge-into", type=Path, default=None, help="Optional existing benchmark JSON to merge new/updated scenarios into.")
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "ml" / "results" / "benchmark_report.json")
    args = parser.parse_args()

    if args.scenario:
        selected = [STANDARD_SCENARIOS[s] for s in args.scenario]
    elif args.suite == "core":
        selected = [
            STANDARD_SCENARIOS["train_rl_shield_on"],
            STANDARD_SCENARIOS["zeroshot_rl_shield_on"],
            STANDARD_SCENARIOS["zeroshot_hybrid_rl_pn"],
            STANDARD_SCENARIOS["zeroshot_classical_pn"],
        ]
    elif args.suite == "hybrid_and_cross":
        selected = [
            STANDARD_SCENARIOS["train_hybrid_rl_pn"],
            STANDARD_SCENARIOS["zeroshot_hybrid_rl_pn"],
            STANDARD_SCENARIOS["zeroshot_hybrid_rl_pn_pure"],
            STANDARD_SCENARIOS["zeroshot_rl_vs_classical_intr"],
            STANDARD_SCENARIOS["zeroshot_hybrid_vs_classical_intr"],
            STANDARD_SCENARIOS["zeroshot_pn_vs_classical_intr"],
        ]
    else:
        selected = list(STANDARD_SCENARIOS.values())

    deterministic = not args.stochastic
    all_results: list[dict[str, Any]] = []
    for idx, spec in enumerate(selected):
        print(f"\n[{idx + 1}/{len(selected)}] Running {spec.name}: {spec.description} (N={args.episodes})...", flush=True)
        res = run_scenario(
            spec=spec,
            build_path=args.build,
            interceptor_onnx=args.interceptor_onnx,
            intruder_onnx=args.intruder_onnx,
            target_episodes=args.episodes,
            base_port=args.base_port + idx * 4,
            seed=args.seed + idx * 100,
            deterministic=deterministic,
        )
        m = res["metrics"]
        print(
            f"    Done in {res['elapsed_sec']:.1f}s ({res['episodes']} eps) | "
            f"Capture={m['Pursuit/CaptureRate']['mean']*100:.1f}% | "
            f"Breach={m['Pursuit/BreachRate']['mean']*100:.1f}% | "
            f"IntrCrash={m['Pursuit/IntruderCrashRate']['mean']*100:.1f}% | "
            f"InterCrashes={m['Pursuit/InterceptorCrashes']['mean']:.3f} | "
            f"Shield={m.get('Safety/InterceptorShieldActiveRate', {}).get('mean', 0)*100:.2f}% | "
            f"AvgBldgs={m['Pursuit/ActiveBuildings']['mean']:.0f}",
            flush=True,
        )
        all_results.append(res)

    final_results = all_results
    if args.merge_into is not None and args.merge_into.exists():
        prev = json.loads(args.merge_into.read_text(encoding="utf-8"))
        by_name = {r["scenario"]["name"]: r for r in prev.get("results", [])}
        for r in all_results:
            by_name[r["scenario"]["name"]] = r
        ordered = [by_name[k] for k in STANDARD_SCENARIOS if k in by_name]
        for k, v in by_name.items():
            if k not in STANDARD_SCENARIOS:
                ordered.append(v)
        final_results = ordered

    md = format_markdown_table(final_results)
    print("\n=== BENCHMARK SUMMARY ===\n")
    print(md)

    args.out.parent.mkdir(parents=True, exist_ok=True)
    payload = {
        "generated_at_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "interceptor_onnx": str(args.interceptor_onnx),
        "intruder_onnx": str(args.intruder_onnx),
        "episodes_per_scenario": args.episodes,
        "deterministic": deterministic,
        "results": final_results,
        "markdown_table": md,
    }
    args.out.write_text(json.dumps(payload, indent=2), encoding="utf-8")
    print(f"\n[OK] Saved benchmark report to {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
