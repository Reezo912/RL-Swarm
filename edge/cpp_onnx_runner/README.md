# C++17 ONNX Runtime Edge Inference Runner

Standalone, Unity-independent C++17 flight-loop inference runner for the trained `InterceptorDrone.onnx` and `IntruderDrone.onnx` policies, including optional **Hybrid `MA-POCA+LSTM -> 3D True Proportional Navigation`** terminal guidance handoff (`--hybrid`).

## Design
- Uses the stable ONNX Runtime C API (`v17+`) with zero per-step heap allocations (`OrtValue` tensors pre-allocated once at startup).
- Maintains persistent LSTM recurrent states (`recurrent_out -> recurrent_in`) across control ticks even during `--hybrid` terminal PN handoff so memory stays synchronized on LOS loss.
- Validates action finiteness on every tick and profiles single-thread CPU `p50 / p95 / p99 / max` latency.

## Build & Run
```bash
cmake -S edge/cpp_onnx_runner -B edge/cpp_onnx_runner/build -DCMAKE_BUILD_TYPE=Release
cmake --build edge/cpp_onnx_runner/build -j
./edge/cpp_onnx_runner/build/cuas_onnx_runner unity-project/Assets/Models/InterceptorDrone.onnx 1 2000 1
./edge/cpp_onnx_runner/build/cuas_onnx_runner unity-project/Assets/Models/InterceptorDrone.onnx 4 2000 1
./edge/cpp_onnx_runner/build/cuas_onnx_runner unity-project/Assets/Models/InterceptorDrone.onnx 1 2000 1 --hybrid
./edge/cpp_onnx_runner/build/cuas_onnx_runner unity-project/Assets/Models/InterceptorDrone.onnx 4 2000 1 --hybrid
```
