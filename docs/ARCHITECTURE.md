# RL-Swarm System Architecture & Design Decisions

This document captures the autonomy architecture, control-theoretic tradeoffs, sensor abstractions, training methodology, and known sim-to-real gaps of **RL-Swarm** (Asymmetric 4v1 Urban Counter-UAS MARL).

---

## 1. Mission Formulation & Threat Model

A cooperative defending squad of **4 agile kinetic interceptor quadrotors** (`Team 0`) must detect, track, flank, and kinetically intercept **1 stealthy payload-bearing hostile UAS** (`Team 1`) infiltrating from a 230–315 m urban perimeter toward **2–3 grounded protected helipads** inside a `550 × 100 × 550 m` real-world 3D city canyon (with `740 × 740 m` surrounding skyline).

The mission enforces realistic Counter-UAS operational doctrine:
1. **Blind Surveillance (`NO CONTACT`)**: Episodes start without privileged intruder coordinates. Interceptors face outward on perimeter patrol until an onboard EO/IR cone, close-range RF/acoustic sensor, or grounded base radar establishes line-of-sight (LOS) contact.
2. **Swarm Data-Link Alert & Track Coasting**: On first detection, the team broadcasts target tracks across a delayed, lossy mesh data-link (`40–200 ms` latency, packet drops, Ornstein-Uhlenbeck radar drift, and moving-vehicle micro-Doppler clutter). Under occlusion, the track coasts via exponentially damped kinematic extrapolation ($\tau = 1.6\text{ s}$) and expires back to `NO CONTACT` after `7.5 s` without LOS.
3. **Coordinated 4v1 Intercept**: Defenders must combine multi-angle encirclement (pincer + goalkeeper cut-off) to deny low-altitude dives onto the protected helipads without colliding with terrain, buildings, overhead cables, trees, or teammates.

---

## 2. Multi-Agent RL Architecture: Why MA-POCA + PPO + LSTM?

| Component | Interceptor Squad (Team 0, 4 agents) | Hostile Intruder (Team 1, 1 agent) | Rationale |
| --- | --- | --- | --- |
| **Algorithm** | `MA-POCA` (CTDE attention critic) | `PPO` | Handles variable active team size cleanly when an interceptor crashes mid-episode (`4v1 -> 3v1 -> 2v1`) without breaking critic dimensions. |
| **Recurrent Memory** | `LSTM (256 units, seq=64)` | `LSTM (128 units, seq=64)` | Urban canyons are strongly partially observable (POMDP): agents must remember occluded tracks, building corners, and patrol sweeps across frames. |
| **Entity Encoding** | `BufferSensor (16 × 10)` attention | `BufferSensor (16 × 10)` attention | Permutation-invariant encoding of teammates, active helipads, and discovered EW jammers. |
| **Schedules** | `constant` LR (`2e-4`) & `constant` beta (`0.015`) | `constant` LR (`2e-4`) & `constant` beta (`0.005`) | Adversarial self-play is non-stationary; decaying LR or entropy prematurely freezes policies in local equilibria before counter-tactics emerge. |
| **Self-Play** | `ELO`, `window=12`, `0.5` latest opponent ratio, 4:1 step ratio | `ELO`, `window=12`, `0.5` latest opponent ratio | Prevents cyclic forgetting while keeping training cadence synchronized across the 4:1 agent ratio. |

### Solving Cooperative Credit Assignment & Free-Riding
Pure team-level zero-sum rewards (`+1.0` capture / `-1.0` breach) often collapse into a single "chaser" drone while the other 3 hover passively. We resolve this using:
1. **MA-POCA counterfactual baseline**: marginalizes each agent's contribution against the attention-weighted squad state.
2. **Terminal role credit (`AwardCaptureCredits`)**: credits the capturing drone and nearby flanking teammates with positive capture participation while keeping group reward dominant.
3. **2-Phase Stage 4 Curriculum**: starts fine-tuning on real DEM hills with mild tactical guidance (`shaping_weight = 0.20`, `capture_radius = 4.0 m`) and transitions at 50% progress to near-pure zero-sum (`shaping_weight = 0.05`, `capture_radius = 3.8 m`).

---

## 3. Egocentric Non-Privileged Observation Design

Neither team receives global `(x, z)` map coordinates or city identifiers. Every feature is expressed in the agent's local yaw-aligned frame with hyperbolic distance compression:

$$\tilde{\mathbf{r}} = \frac{\mathbf{r}}{\|\mathbf{r}\| + s_{1/2}}, \qquad \tilde{d}_{\text{LiDAR}} = \frac{d}{d + 8.0\text{ m}} \cdot \frac{d_{\max} + 8.0\text{ m}}{d_{\max}}$$

Hyperbolic compression allocates >50% of dynamic range to the critical `0–8 m` close-proximity envelope while preserving directional bearing across the entire `550 m` district.

### Sensor Abstraction Tradeoffs
- **37-Ray Solid-State 3D ToF / Stereo Depth Abstraction (`111` floats)**: Real micro-interceptors (`< 1.5 kg`) typically carry lightweight stereo/monocular depth cameras + optical flow rather than heavy mechanical 3D LiDARs. The 37-ray IMU-stabilized (`0.90`) sphere-cast sensor models a low-dimensional depth map with angular jitter, range noise, and >10 m miss-returns so tactical MARL iterates at ~2,200 steps/s without paying RGB rendering overhead.
- **Asymmetric Target Sensing**:
  - **Interceptors**: `120°` frontal EO/IR optical cone (`175 m` LOS) + `360°` close RF/acoustic (`45 m` LOS / `24 m` NLOS) + helipad perimeter radar (`145 m` LOS).
  - **Intruder**: `120°` frontal FPV optical camera (`80 m` LOS) + `360°` passive RF proximity alert (`18 m`, bearing/distance only, no velocity).
- **Discovered-Only EW Hazards**: EW jamming towers are invisible until an agent's passive RF receiver encounters them, preventing omniscient pathing around hidden emitters.

---

## 4. Safety Layer: CBF-Inspired Reactive Velocity Barrier (`ObstacleSafetyShield.cs`)

To keep flight-critical collision avoidance decoupled from tactical RL policy learning, each drone includes a 50 Hz myopic **CBF-inspired reactive velocity barrier filter**:

- **Strict locality**: Only probes static obstacles and vehicles (never other drones, so kinetic capture is unimpeded) using a 10-ray `3.5 m` omnidirectional halo plus two dynamic braking probes along $\hat{\mathbf{v}}$ and $\hat{\mathbf{v}}_{\text{cmd}}$ capped at `7.5 m`.
- **Kinematic stopping-distance barrier**: Given surface distance $d$, outward surface normal $\hat{\mathbf{n}}$, hard stand-off $d_{\text{hard}} = 1.45\text{ m}$, and conservative braking deceleration $a_{\text{brake}} = 8.5\text{ m/s}^2$, the maximum permitted inward velocity is:

$$v_{\text{in,max}}(d) = \begin{cases} \sqrt{2 \, a_{\text{brake}} \, (d - d_{\text{hard}})}, & d > d_{\text{hard}} \\ -\min\big(5.0,\; 3.8 \, (d_{\text{hard}} - d)\big), & d \le d_{\text{hard}} \end{cases}$$

- **Minimal projection + tangential slip**: Whenever $v_{\text{in}} = -\mathbf{v}_{\text{cmd}} \cdot \hat{\mathbf{n}} > v_{\text{in,max}}(d)$, only the excess inward component is projected out along $\hat{\mathbf{n}}$, with light tangential slip (`0.25`) to avoid sticking on facades.
- **RL Penalty to Prevent Crutching**: Peak filter intervention $\iota \in [0, 1]$ is fed back as an observation and penalized quadratically (`-0.014 * iota^2`) at every RL step. As a result, trained policies learn to anticipate terrain and buildings early — driving shield intervention rate down to **~0.1–0.3%** and allowing **Pure RL (`[B]` toggle / `safety_shield_enabled=0`)** ablation testing.
- **Control-Theoretic Caveat**: This filter is an analytical sequential half-space velocity projection inspired by discrete-time Control Barrier Functions, not a multi-constraint Quadratic Program (QP-CBF) with formal simultaneous feasibility proofs in tight concave corners.

---

## 5. Geospatial Pipeline: OpenStreetMap + Bare-Earth DEM + Cesium 3D Tiles

- **20 Real-World Urban Districts (`16 train / 4 zero-shot hold-out`)**: Built by `ml/scripts/fetch_osm_districts.py` from Overpass OpenStreetMap footprints (strict closed multipolygons with real courtyard holes, roads, bridges, railways, parks, water, and verified open helipad plazas) combined with **AWS Mapzen Terrarium DEM** tiles.
- **Bare-Earth Filtering**: Raw urban DSM tiles contain skyscraper radar spikes. `_bare_earth_filter()` applies a circular 15th-percentile lower-envelope filter (~95 m diameter) followed by 6 separable Gaussian smoothing passes, preserving real hills and valleys (`0–26 m` capped relief) while anchoring building foundations, street meshes, traffic lanes, props, and spawns to the 3D terrain grid (`65 × 65`).
- **Sim-to-Sim Photogrammetry Test (`PursuitShowcase_Cesium.unity`)**: Streams live Google Photorealistic 3D Tiles (Cesium ion asset `2275207`) using calibrated WGS84 ellipsoid heights (orthometric Terrarium elevation + EGM96 geoid undulation) and disables OSM visual/collider meshes so drones fly directly against noisy real-world photogrammetric triangles.

---

## 6. Deployment Path Outside Unity (Edge / PX4 / ROS 2)

Although training uses Unity 6 headless Linux builds (`64` parallel arenas on CUDA), the exported policies are standard self-contained **ONNX** graphs (`1.74 MB` Interceptor, `1.27 MB` Intruder).

`edge/cpp_onnx_runner/` demonstrates Unity-independent C++17 execution over the ONNX Runtime C API with zero per-step heap allocations, persistent LSTM state propagation, and built-in `--hybrid` clearance-gated 3D True PN guidance handoff. On a single CPU thread it achieves **`0.055 ms p50` / `0.091 ms p99` (`17,559 Hz`)** per single interceptor and **`0.110 ms p50` / `0.186 ms p99` (`8,522 Hz`)** for the full 4-drone squad (< 0.2% of a 10 Hz companion-computer decision loop sending velocity setpoints to PX4 offboard via MAVSDK / ROS 2 XRCE-DDS).

---

## 7. Hierarchical Hybrid Guidance (`MA-POCA+LSTM -> 3D True PN`) & 2,240-Episode Benchmark Analysis

### Clearance- & LOS-Gated Terminal Handoff Formulation
Baseline evaluation revealed a sharp **safety-aggression Pareto trade-off**: `MA-POCA+LSTM` flew safely through dense 3D canyons (`0.6-2.0%` per-drone attrition) but stayed conservative in terminal closure (`35.0-37.5%` capture), whereas full-throttle Classical 3D True PN (`N=3.5`) + LiDAR APF reached `86.2-87.5%` capture at `2.5x-9.0x` higher airframe attrition (`5.2-5.6%/drone`).

`HybridRLPNInterceptorPolicy` (`ml/scripts/evaluate.py` and `edge/cpp_onnx_runner/main.cpp --hybrid`) resolves this trade-off without retraining by keeping the ONNX LSTM policy running unconditionally at every tick (preserving recurrent memory across occlusions) and smoothly blending into non-privileged 3D True Proportional Navigation only inside verified clear-air envelopes:

$$\alpha = \mathbb{I}\!\left(\text{valid} \land \text{LOS} \land s_{\text{stale}} < 0.25 \land j_{\text{EW}} < 0.20\right) \cdot \operatorname{clip}\!\left(\frac{d_{\min} - 8}{6}, 0, 1\right) \cdot \operatorname{clip}\!\left(\frac{d_{\text{fwd}} - 10}{6}, 0, 1\right) \cdot c_{\text{AGL}}$$

$$\mathbf{u}_{\text{hybrid}} = (1 - \alpha)\,\mathbf{u}_{\text{MA-POCA+LSTM}} + \alpha\,\mathbf{u}_{\text{3D-PN+APF}}$$

where $d_{\min}$ is minimum static-obstacle distance across all 37 LiDAR rays, $d_{\text{fwd}}$ is minimum frontal-cone (`|az| <= 30 deg`) obstacle distance, and $c_{\text{AGL}} = 1$ inside terminal capture range (`< 12 m`) or $\operatorname{clip}((\text{AGL} - 6)/4, 0, 1)$ otherwise. Whenever LOS drops, EW jamming spikes, or the drone enters a tight building canyon, $\alpha \to 0$ immediately and the already-synchronized `MA-POCA+LSTM` resumes control seamlessly.

### Empirical Findings Across 14 Scenarios (2,240 Episodes, `N=160` Each)
1. **Pareto Dominance**: On the 16 training cities, Hybrid `MA-POCA+LSTM -> 3D PN` achieves **`80.6 +/- 6.1%` capture** with only **`0.019` crashes/ep (`0.5%/drone`, 11.8x safer than Classical PN)**. On the 4 denser zero-shot hold-out cities (`1,072` avg buildings), it achieves **`82.5 +/- 5.9%` capture (`85.0%` neutralization)** with **`0.056` crashes/ep (`1.4%/drone`, 3.7x safer than Classical PN)** while keeping **`68.8%` of ticks under `MA-POCA+LSTM`** (`31.2%` PN duty cycle). Even with the CBF safety filter completely disabled (`Shield OFF`), Pure Hybrid achieves **`78.1 +/- 6.4%` capture** at `2.3%/drone` attrition (`2.3x` safer than unshielded PN).
2. **3x2 Out-of-Distribution (OOD) Opponent Cross-Evaluation**: Against a non-privileged `ClassicalEvasiveIntruderPolicy` (roof-skimming ingress + lateral FPV/RF jink + 3D LiDAR APF) never seen during self-play, pure self-play RL's direct capture drops to `17.5%` (though it herds `33.1%` of intruders into crashes for `50.6%` neutralization, leaving `38.8%` breach). **Hybrid `MA-POCA+LSTM -> 3D PN` closes this OOD gap**, achieving **`95.6%` total neutralization** (`71.9%` capture + `23.8%` forced crash) and **`2.5%` breach** at `2.2%/drone` attrition (`1.65x` safer than Classical PN's `3.6%/drone`).
3. **Future Training Extension (PSRO League Self-Play)**: Injecting both `ClassicalEvasiveIntruderPolicy` and `ClassicalPNInterceptorPolicy` into a Policy-Space Response Oracle (PSRO) training pool is the natural next training stage to harden pure end-to-end RL policies against fixed-law opponents as well.

---

## 8. Known Limitations & Remaining Sim-to-Real Gap

1. **Perception Gap**: Real field deployment requires replacing raycast depth with stereo/monocular visual-inertial depth estimation or external ground radar tracks subject to motion blur, lighting variation, and visual clutter.
2. **State Estimation Drift**: Current EKF2 velocity/attitude observations add noise and OU drift but assume no catastrophic GPS-denied VIO divergence.
3. **Rigid-Body Physics Fidelity**: `DroneController.cs` models TWR, tilt authority, actuator lag, ground effect, downwash, and wind gusts, but omits flexible rotor aerodynamics, battery voltage sag curves under high-C maneuvers, and motor failure asymmetry.
4. **Upstream ML-Agents 1.1.0 Multi-Worker Patch**: During long multi-worker runs (`--num-envs >= 4`), `mlagents/trainers/agent_processor.py::AgentProcessor.end_episode()` only cleans IDs present in `_experience_buffers`, leaving stale entries in `_last_step_result`, `_last_take_action_outputs`, `_group_status`, and `_current_group_obs` on worker restart. Run `python ml/scripts/patch_mlagents_worker_restart.py` to apply the idempotent cleanup fix.
