# RL-Swarm: Asymmetric 4v1 Urban Counter-UAS Swarm MARL

[![CI](https://github.com/Reezo912/RL-Swarm/actions/workflows/ci.yml/badge.svg)](https://github.com/Reezo912/RL-Swarm/actions/workflows/ci.yml)
[![Unity 6](https://img.shields.io/badge/Unity-6000.0%20LTS-black?logo=unity)](https://unity.com/)
[![ML-Agents](https://img.shields.io/badge/ML--Agents-4.0%20%2F%201.1.0-blue)](https://github.com/Unity-Technologies/ml-agents)
[![ONNX Edge C++17](https://img.shields.io/badge/Edge%20Inference-C%2B%2B17%20%3C0.13ms%20p99-brightgreen)](edge/cpp_onnx_runner/README.md)

**RL-Swarm** is a decentralized multi-agent reinforcement learning (**MARL**) simulation, evaluation, and edge-deployment stack for **asymmetric 4v1 urban Counter-UAS (anti-drone)** interception across **20 real-world OpenStreetMap + bare-earth DEM cities** (`16` training districts + `4` geographically unseen zero-shot hold-out cities) and live **Cesium Google Photorealistic 3D Tiles**.

<p align="center">
  <img src="docs/assets/cesium_demo.gif" alt="RL-Swarm 4v1 Counter-UAS Swarm Intercept on Live Google Photorealistic 3D Tiles (Cesium)" width="880" />
  <br />
  <em>Live 4v1 Counter-UAS swarm engagement (<code>SWARM ALERT</code> / EO-IR lock) flying directly against Google Photorealistic 3D Tiles photogrammetry in Unity 6 + Cesium.</em>
</p>

---

## Highlights

- **Non-Privileged Deployable Sensors Only**: Neither team receives global map coordinates or city IDs. All observations are yaw-local egocentric with hyperbolic distance compression (`v / (|v| + s)`), combining a **37-ray IMU-stabilized 3D ToF depth abstraction** (`111` floats), asymmetric target sensing (`120 deg` EO/IR + `360 deg` close RF + base radar vs. `120 deg` FPV + `18 m` passive RF alert), and a delayed/lossy swarm mesh data-link (`40-200 ms` latency, dropouts, micro-Doppler traffic clutter, and kinematic coasting under occlusion).
- **Realistic Asymmetric Quadrotor Dynamics**: Agile kinetic interceptors (`23.0 m/s`, `TWR 3.65`, `52 deg` tilt) vs. stealthy payload-bearing hostile intruder (`17.5 m/s`, `TWR 2.40`, `39 deg` tilt), with PX4-style actuator lag, ground effect (*Cheeseman-Bennett*), rotor downwash, urban wake turbulence, discovered-only EW jamming zones, and moving OSM lane traffic.
- **MA-POCA + PPO + LSTM Co-Evolution**: `4x` cooperative interceptors trained with **MA-POCA** (`LSTM-256`, attention `BufferSensor 16x10`) against `1x` adversarial intruder trained with **PPO** (`LSTM-128`) across **64 parallel arenas** (`16M / 4M` steps).
- **Decoupled Last-Resort 3D Reactive Safety Layer**: 50 Hz CBF-inspired stopping-distance velocity barrier (`ObstacleSafetyShield.cs`, `< 3.5 m` halo, `<= 7.5 m` braking probes, `1.45 m` stand-off) with quadratic RL intervention penalties so policies fly cleanly on their own (`< 0.3%` filter activity) and can be ablated live (`[B]` / `safety_shield_enabled=0`).
- **Rigorous 1,280-Episode Benchmark & Honest Classical Baseline**: Reproducible headless suite (`ml/scripts/evaluate.py`, `N=160` episodes/scenario, `95% CI`) evaluating zero-shot transfer on 4 unseen cities, Pure RL without the safety filter, degraded `3v1` swarm attrition, and a **non-privileged Classical 3D True Proportional Navigation (`N=3.5`) + 3D LiDAR APF** controller on identical observations.
- **Unity-Independent C++17 Edge Runner**: Standalone C++17 ONNX Runtime C API flight-loop runner (`edge/cpp_onnx_runner/`) with zero per-step heap allocations and persistent LSTM state propagation running at **`0.068 ms p50` / `0.122 ms p99` (`14,669 Hz`)** on a single CPU thread.

For full mathematical formulations, sensor tradeoffs, safety-filter caveats, and sim-to-real gap analysis, see **[`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)**.

---

## System Architecture

| Subsystem | Interceptor Squad (`Team 0`, 4x) | Hostile Intruder (`Team 1`, 1x) |
| --- | --- | --- |
| **Policy & Memory** | `MA-POCA` + `LSTM (256, seq=64)` (`1.74 MB` ONNX) | `PPO` + `LSTM (128, seq=64)` (`1.27 MB` ONNX) |
| **Airframe Dynamics** | `23.0 m/s`, `TWR 3.65`, `52 deg` max tilt, `+11/-15 m/s` vertical | `17.5 m/s`, `TWR 2.40`, `39 deg` max tilt, `+8/-11 m/s` vertical |
| **Depth / Obstacle Sensing** | 37-ray 3D ToF (`111` floats, `d/(d+8 m)`, IMU `0.90`) | 37-ray 3D ToF (`111` floats, `d/(d+8 m)`, IMU `0.90`) |
| **Target Sensing** | `120 deg` EO/IR (`175 m` LOS) + `360 deg` RF (`45 m` LOS / `24 m` NLOS) + helipad radar (`145 m` LOS) | `120 deg` FPV (`80 m` LOS) + `360 deg` passive RF proximity alert (`18 m`, bearing/range only) |
| **Entity Attention Buffer** | `16 x 10` (`BufferSensor`: noisy teammates, active helipads, RF-discovered EW jammers) | `16 x 10` (`BufferSensor`: active helipads, RF-discovered EW jammers) |
| **Vector Observations** | `34` floats (EKF2 vel, AGL/geofence, IMU, datalink track, tactical pincer aim, shield feedback) | `21` floats (EKF2 vel, AGL/geofence, IMU, nearest FPV/RF threat, goal helipad, shield feedback) |
| **Control Output (10 Hz)** | Continuous `[right, up, forward, yaw]` in `[-1, 1]^4` -> 50 Hz barrier filter -> PX4-style velocity/tilt loop | Continuous `[right, up, forward, yaw]` in `[-1, 1]^4` -> 50 Hz barrier filter -> velocity/tilt loop |

---

## Training Co-Evolution (`cuas_v2_stage4_dem_2h`)

Trained on 16 real OpenStreetMap + bare-earth DEM cities (`64` parallel arenas = `4` headless Linux Unity workers x `16` arenas) with constant LR (`2e-4`) and constant entropy (`beta = 0.015 / 0.005`) to avoid premature freezing in non-stationary self-play. At `8.0M` interceptor steps, Stage 4B tightens kinetic capture radius to `3.8 m` and drops reward shaping to `0.05` (near-pure zero-sum ELO).

- Final self-play ELO at `16.0M / 4.0M` steps: **`InterceptorDrone = 1506.6`** (`+176.6` from `1330.0`), **`IntruderDrone = 1529.0`** (`+99.0` from `1430.0`).
- Within the first `1.5M` steps on 3D hills, per-interceptor crash rate dropped from **`14.3% -> ~1.0%`** and intruder crash rate dropped from **`>16% -> ~3-5%`**, while CBF safety-filter activity stayed below **`0.3%`**.

<p align="center">
  <img src="docs/assets/training_curves.png" alt="RL-Swarm Stage 4 Co-Evolution Curves over 16M Steps on 16 OSM+DEM Cities" width="940" />
</p>

---

## Reproducible Evaluation & Ablation Benchmark (1,280 Episodes)

All 8 configurations were evaluated headlessly on the exact same Stage 4 operational parameters (`capture_radius=3.8 m`, `blind_start=1`, `occlusion=1`, `sensor_noise=1`, `wind=4.0 m/s`, `4` EW jammers, `54` moving urban vehicles, deterministic policy mean, `seed=42`, `N=160` completed episodes per scenario). Raw JSON output is checked into [`docs/benchmark_report.json`](docs/benchmark_report.json).

<p align="center">
  <img src="docs/assets/benchmark_comparison.png" alt="RL-Swarm 8-Scenario Benchmark: Zero-Shot Generalization, Pure RL Ablation, 3v1 Attrition & Classical 3D PN Baseline" width="940" />
</p>

| Scenario (`N=160` eps each) | Capture % (`95% CI`) | Breach % (`95% CI`) | Intruder Crash % | Interc. Crashes / Ep | Per-Drone Attrition % | Shield Active % | Close Flank | Mean Dur. | Avg Bldgs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **16 Train Cities \| MA-POCA+LSTM RL \| Shield ON \| 4v1** | 35.0 +/- 7.4 | 55.6 +/- 7.7 | 5.0 +/- 3.4 | **0.025** | **0.6%** | 0.2 +/- 0.1 | 46.4 deg | 20.8 s | 726 |
| **4 Unseen Zero-Shot Cities \| MA-POCA+LSTM RL \| Shield ON \| 4v1** | **37.5 +/- 7.5** | **48.1 +/- 7.8** | 8.8 +/- 4.4 | **0.081** | **2.0%** | 0.3 +/- 0.1 | 43.4 deg | 21.2 s | 1,014 |
| **16 Train Cities \| Pure RL (Shield OFF) \| 4v1** | 40.6 +/- 7.6 | 45.6 +/- 7.7 | 9.4 +/- 4.5 | 0.119 | 3.0% | 0.0 | 47.7 deg | 21.1 s | 670 |
| **4 Unseen Zero-Shot Cities \| Pure RL (Shield OFF) \| 4v1** | **41.9 +/- 7.7** | 50.0 +/- 7.8 | 5.0 +/- 3.4 | **0.069** | **1.7%** | 0.0 | 48.2 deg | 19.1 s | 1,051 |
| **4 Unseen Zero-Shot Cities \| Degraded Swarm RL \| 3v1** | 23.8 +/- 6.6 | 66.2 +/- 7.3 | 7.5 +/- 4.1 | 0.069 | 2.3% | 0.2 +/- 0.1 | 54.1 deg | 21.2 s | 1,011 |
| **16 Train Cities \| Classical 3D PN + LiDAR APF \| Shield ON \| 4v1** | **86.2 +/- 5.3** | 10.6 +/- 4.8 | 0.6 +/- 1.2 | 0.225 | 5.6% | 0.4 +/- 0.1 | 77.3 deg | 14.1 s | 699 |
| **4 Unseen Zero-Shot Cities \| Classical 3D PN + LiDAR APF \| Shield ON \| 4v1** | **87.5 +/- 5.1** | 10.0 +/- 4.7 | 1.2 +/- 1.7 | 0.206 | 5.2% | 0.3 +/- 0.1 | 77.7 deg | 13.9 s | 1,099 |
| **4 Unseen Zero-Shot Cities \| Classical 3D PN + LiDAR APF (Shield OFF) \| 4v1** | **86.9 +/- 5.2** | 8.1 +/- 4.2 | 1.9 +/- 2.1 | 0.219 | 5.5% | 0.0 | 82.9 deg | 13.3 s | 1,050 |

### Key Engineering Findings

1. **Strong Zero-Shot Transfer to Denser Unseen Cities**: Despite the 4 hold-out cities (`Hong Kong`, `Amsterdam`, `Istanbul`, `Chicago`) averaging **~40% more buildings** (`1,014-1,099` vs. `~700`) and steep unseen DEM slopes, MA-POCA+LSTM maintains **`37.5%`** direct capture + **`8.8%`** forced intruder crashes (**`46.3%`** total neutralization vs. `40.0%` on training cities), confirming zero memorization of training city layouts.
2. **Safety Filter Independence (Pure RL Ablation)**: Completely disabling `ObstacleSafetyShield` (`safety_shield_enabled=0`) still yields **`41.9 +/- 7.7%`** capture and **`98.3%`** per-drone survival (`0.069` crashes/ep) on unseen cities. With the filter enabled on the 16 training cities, interceptor attrition drops by **`4.8x`** (`0.119 -> 0.025` crashes/ep, `99.4%` per-drone survival) while intervening on only **`0.18%`** of ticks.
3. **Graceful Degradation Under Attrition (`4v1 -> 3v1`)**: Losing one defender mid-deployment without retraining preserves safe flight (`0.069` crashes/ep) and **`31.3%`** total intruder neutralization (`23.8%` capture + `7.5%` intruder crash), while quantifying the physical EO/IR perimeter coverage penalty (`Breach` rises from `48.1% -> 66.2%` when one patrol quadrant is unguarded).
4. **Honest RL vs. Classical 3D True Proportional Navigation Analysis (Safety-Aggression Pareto & Self-Play Non-Transitivity)**:
   - Evaluated strictly on the **exact same non-privileged observations**, our tuned Classical 3D True Proportional Navigation (`N=3.5`) + role-assigned pincer + 3D LiDAR APF controller captures **`86.2-87.5%`** of episodes against the self-play RL Intruder, **at the cost of `2.5x-9.0x` higher interceptor airframe attrition** (`0.206-0.225` crashes/ep vs. RL's `0.025-0.081` crashes/ep; `5.2-5.6%` per-drone crash rate vs. `0.6-2.0%`).
   - **Diagnosis**: This reflects two fundamental multi-agent defense autonomy phenomena rather than a broken policy:
     1. *Safety-Aggression Pareto Trade-off*: RL optimizes the full joint objective (airframe preservation `-1.0`, wall clearance, and motor smoothness -> lower thrust usage `0.376` vs. `0.409`), whereas full-throttle PN trades airframes for terminal speed.
     2. *Self-Play Non-Transitivity (OOD Opponent Exploitation)*: Because `IntruderDrone` co-evolved strictly against RL policies, it never faced a fixed-gain full-throttle missile-law pursuer during training.
   - **Next-Step Defense Architecture**: Combine both strengths via **PSRO / League Self-Play** (injecting Classical 3D PN policies into the training opponent pool so intruders harden against missile-law pursuit and RL defenders learn calibrated terminal aggression) or a **hierarchical hybrid controller** where MA-POCA+LSTM handles urban search, attrition-minimizing canyon transit, and encirclement before handing off to 3D True PN inside verified clear-LOS terminal envelopes.

---

## Real-World Geospatial Dataset (20 OSM + Bare-Earth DEM Cities)

Every district combines real **OpenStreetMap** footprints (closed multipolygons with courtyard holes, roads, bridges, railways, parks, water, and open helipad plazas) with **AWS Mapzen Terrarium DEM** bare-earth filtered 3D terrain (`65 x 65` mesh, `0-26 m` relief) and calibrated WGS84 GPS anchors for **Cesium Google Photorealistic 3D Tiles**. All 4 hold-out cities are verified geographically disjoint (`> 50 km` minimum separation from every training city) in `ml/tests/test_osm_dem_districts.py`.

| Split | Cities (`4` yaw rotations each) |
| --- | --- |
| **Train (`16` districts = `64` layouts)** | Madrid Atocha, Madrid Nuevos Ministerios (AZCA), Bilbao Abando/Ria, Paris Bastille, London Borough Viaducts, Tokyo Shibuya, Barcelona Clot/Diagonal, Zurich Limmat, Lisbon Baixa/Chiado, San Francisco Nob Hill, Granada Centro/Albaicin, Rome Trastevere/Tiber, Seoul Gangnam, New York Midtown East, Edinburgh Old Town, Prague Mala Strana/Vltava |
| **Zero-Shot Hold-Out Eval (`4` districts = `16` layouts)** | **Hong Kong Central / Mid-Levels** (steep hillside skyscrapers, `26 m` relief), **Amsterdam Jordaan Canals** (`1,171` dense historic buildings, `42` bridges), **Istanbul Galata / Karakoy** (irregular Golden Horn slope, `26 m` relief), **Chicago Loop / River** (river canyon + elevated L-train viaducts, `56` bridges) |

---

## Edge Deployment Latency (Unity-Independent C++17 & Python ONNX Runtime)

Measured single-threaded on CPU (`2,000` ticks after warmup, persistent LSTM recurrent state propagation, zero per-step heap allocations in C++17):

| Runtime | Model (`Size`) | Batch | Threads | Mean (ms) | p50 (ms) | p95 (ms) | p99 (ms) | Rate (Hz) | Budget vs. 10 Hz Tick |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **C++17 ORT C API** | `InterceptorDrone.onnx` (`1.74 MB`, LSTM-256) | 1 | 1 | 0.068 | **0.068** | 0.078 | **0.122** | **14,669 Hz** | **0.12%** |
| **C++17 ORT C API** | `InterceptorDrone.onnx` (full 4-drone squad) | 4 | 1 | 0.118 | **0.110** | 0.152 | **0.191** | **8,474 Hz** | **0.19%** |
| **C++17 ORT C API** | `IntruderDrone.onnx` (`1.27 MB`, LSTM-128) | 1 | 1 | 0.055 | **0.049** | 0.079 | **0.091** | **18,215 Hz** | **0.09%** |
| **Python ONNX Runtime** | `InterceptorDrone.onnx` (`1.74 MB`, LSTM-256) | 1 | 1 | 0.068 | 0.063 | 0.099 | 0.129 | 14,796 Hz | 0.13% |
| **Python ONNX Runtime** | `InterceptorDrone.onnx` (full 4-drone squad) | 4 | 1 | 0.125 | 0.119 | 0.160 | 0.197 | 7,996 Hz | 0.20% |
| **Python ONNX Runtime** | `IntruderDrone.onnx` (`1.27 MB`, LSTM-128) | 1 | 1 | 0.059 | 0.058 | 0.067 | 0.082 | 16,875 Hz | 0.08% |

See [`edge/cpp_onnx_runner/README.md`](edge/cpp_onnx_runner/README.md) for CMake build instructions and PX4/ROS 2 offboard integration notes.

---

## Quickstart

### 1. Python Environment & Automated Test Suite (`36` tests)

```bash
conda env create -f ml/environment.yml
conda activate mlagents
pytest -v ml/tests
python ml/scripts/benchmark_onnx.py
```

### 2. Standalone C++17 ONNX Runtime Edge Runner (No Unity Required)

```bash
cmake -S edge/cpp_onnx_runner -B edge/cpp_onnx_runner/build -DCMAKE_BUILD_TYPE=Release
cmake --build edge/cpp_onnx_runner/build -j
./edge/cpp_onnx_runner/build/cuas_onnx_runner unity-project/Assets/Models/InterceptorDrone.onnx 1 2000 1
./edge/cpp_onnx_runner/build/cuas_onnx_runner unity-project/Assets/Models/InterceptorDrone.onnx 4 2000 1
```

### 3. Unity 6 One-Click Scene & Headless Binary Rebuild

Generated OSM meshes and prefabs are omitted from Git to keep the repository lightweight; they rebuild in one click from the 20 checked-in JSON districts under `unity-project/Assets/Resources/OsmDistricts/`:

1. Install **Unity 6 (`6000.0 LTS`)** with **Linux Build Support**.
2. Open `unity-project/` in Unity Hub.
3. Run **`RL-Swarm -> 7. Rebuild All V2 Scenes & Linux Binary`**.
   This builds all 20 OSM+DEM city prefabs, `PursuitTraining.unity` (16 arenas), `PursuitDemo.unity`, `PursuitShowcase_Cesium.unity`, and `builds/linux/pursuit_env.x86_64`.

#### Interactive Demo / Cesium Showcase Controls
- **`[1-5]`**: Camera modes (Action Director, Sector Orbit, Follow Hostile, Follow Interceptor, FPV).
- **`[N]`**: Switch live to the next real OSM+DEM city (including Google 3D Tiles GPS teleport in `PursuitShowcase_Cesium.unity`).
- **`[B]`**: Toggle 3D CBF-inspired reactive safety filter live (**ON / OFF — Pure RL**).
- **`[T]`**: Toggle tactical data-link and tracking lines.
- **`[H]`**: Toggle manual hostile control (`WASD` + `E/Q` + arrows).
- **`[U]`**: Clean recording mode (hides HUD).

### 4. Reproducible Evaluation, Training & Chart Generation

```bash
# Run the full 8-scenario x 160-episode benchmark (1,280 episodes)
python ml/scripts/evaluate.py --suite full --episodes 160 --out ml/results/benchmark_report.json

# Regenerate README charts from TensorBoard logs + benchmark JSON
python ml/scripts/generate_charts.py --report docs/benchmark_report.json

# Launch 64-arena headless CUDA training (4 workers x 16 arenas)
python ml/scripts/patch_mlagents_worker_restart.py   # optional upstream ML-Agents 1.1.0 multi-worker guard
./ml/scripts/train.sh --build --num-envs 4 --config ml/config/pursuit_evasion_stage4_2h.yaml --run-id cuas_v2_dem

# Export trained ONNX models to Unity Assets/Models/ and run ONNX verification
./ml/scripts/export_models.sh cuas_v2_dem
```

---

## Repository Structure

```text
RL-swarm/
├── .github/workflows/ci.yml              # GitHub Actions CI: pytest + Python & C++17 ONNX inference
├── docs/
│   ├── ARCHITECTURE.md                   # Design doc: MARL, sensor models, barrier math, sim-to-real gaps
│   ├── benchmark_report.json             # Checked-in raw 1,280-episode evaluation report (95% CI)
│   └── assets/                           # cesium_demo.gif, training_curves.png, benchmark_comparison.png
├── edge/cpp_onnx_runner/                 # Standalone zero-allocation C++17 ONNX Runtime C API runner
├── ml/
│   ├── environment.yml / requirements.txt
│   ├── config/                           # 4-stage curriculum & Stage 4 DEM fine-tune YAML configs
│   ├── scripts/
│   │   ├── evaluate.py                   # 8-scenario headless benchmark + non-privileged 3D PN baseline
│   │   ├── benchmark_onnx.py             # Python ONNX Runtime CPU latency profiler
│   │   ├── generate_charts.py            # Publication PNG chart generator
│   │   ├── fetch_osm_districts.py        # OpenStreetMap + AWS Terrarium bare-earth DEM fetcher (20 cities)
│   │   ├── export_models.sh              # One-command ONNX export + verification
│   │   ├── patch_mlagents_worker_restart.py
│   │   └── train.sh / tensorboard.sh / validate_config.py / inspect_run.py
│   └── tests/                            # 36 pytest checks (YAML, OSM/DEM integrity, ONNX & 3D PN baseline)
└── unity-project/
    ├── Packages/manifest.json            # Unity 6 URP, com.unity.ml-agents 4.0.0, Cesium for Unity
    └── Assets/
        ├── Models/                       # Exported 16M/4M InterceptorDrone.onnx & IntruderDrone.onnx
        ├── Resources/OsmDistricts/       # 20 real OSM+DEM city JSONs (16 train + 4 eval) + manifest.json
        ├── Textures/RealWorld/           # Esri aerial orthophotos for all 20 districts + PBR/HDRI
        └── Scripts/                      # Drones/, Agents/, Arena/, Utils/, Editor/
```
