#!/usr/bin/env python3
"""
Standalone ONNX Runtime CPU latency & numerical sanity benchmark for exported RL-Swarm policies.
Measures onboard single-drone (batch=1) and centralized 4-drone squad (batch=4) p50/p95/p99 latency
with recurrent LSTM hidden-state propagation outside Unity.
"""
from __future__ import annotations

import argparse
import json
import time
from pathlib import Path
from typing import Any

import numpy as np
import onnxruntime as ort

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_MODELS_DIR = REPO_ROOT / "unity-project" / "Assets" / "Models"


def benchmark_model(onnx_path: Path, batch_size: int, iters: int, warmup: int, threads: int) -> dict[str, Any]:
    opts = ort.SessionOptions()
    opts.intra_op_num_threads = threads
    opts.inter_op_num_threads = 1
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    sess = ort.InferenceSession(str(onnx_path), sess_options=opts, providers=["CPUExecutionProvider"])

    inputs = sess.get_inputs()
    outputs = sess.get_outputs()
    out_names = [o.name for o in outputs]
    act_name = "deterministic_continuous_actions" if "deterministic_continuous_actions" in out_names else "continuous_actions"
    fetch = [act_name, "recurrent_out"] if "recurrent_out" in out_names else [act_name]

    rng = np.random.default_rng(1234)
    feeds: dict[str, np.ndarray] = {}
    for inp in inputs:
        shape = [batch_size if (isinstance(d, str) or d is None) else int(d) for d in inp.shape]
        feeds[inp.name] = rng.uniform(-0.5, 0.5, size=shape).astype(np.float32)

    for _ in range(warmup):
        res = sess.run(fetch, feeds)
        if len(res) > 1:
            feeds["recurrent_in"] = res[1]

    latencies_ms = np.empty(iters, dtype=np.float64)
    for i in range(iters):
        t0 = time.perf_counter_ns()
        res = sess.run(fetch, feeds)
        t1 = time.perf_counter_ns()
        latencies_ms[i] = (t1 - t0) * 1e-6
        acts = np.asarray(res[0])
        if not np.all(np.isfinite(acts)):
            raise RuntimeError(f"Non-finite action detected in {onnx_path.name}")
        if len(res) > 1:
            if not np.all(np.isfinite(res[1])):
                raise RuntimeError(f"Non-finite LSTM recurrent_out detected in {onnx_path.name}")
            feeds["recurrent_in"] = res[1]

    mean_ms = float(np.mean(latencies_ms))
    p50_ms = float(np.percentile(latencies_ms, 50))
    p95_ms = float(np.percentile(latencies_ms, 95))
    p99_ms = float(np.percentile(latencies_ms, 99))
    max_ms = float(np.max(latencies_ms))
    hz = 1000.0 / max(mean_ms, 1e-6)
    return {
        "model": onnx_path.name,
        "size_kb": round(onnx_path.stat().st_size / 1024.0, 1),
        "batch_size": batch_size,
        "threads": threads,
        "iters": iters,
        "mean_ms": round(mean_ms, 4),
        "p50_ms": round(p50_ms, 4),
        "p95_ms": round(p95_ms, 4),
        "p99_ms": round(p99_ms, 4),
        "max_ms": round(max_ms, 4),
        "throughput_hz": round(hz, 1),
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Benchmark ONNX Runtime CPU inference latency.")
    parser.add_argument("--models-dir", type=Path, default=DEFAULT_MODELS_DIR)
    parser.add_argument("--iters", type=int, default=2000)
    parser.add_argument("--warmup", type=int, default=100)
    parser.add_argument("--threads", type=int, default=1)
    parser.add_argument("--out", type=Path, default=None)
    args = parser.parse_args()

    inter = args.models_dir / "InterceptorDrone.onnx"
    intr = args.models_dir / "IntruderDrone.onnx"
    rows = [
        benchmark_model(inter, batch_size=1, iters=args.iters, warmup=args.warmup, threads=args.threads),
        benchmark_model(inter, batch_size=4, iters=args.iters, warmup=args.warmup, threads=args.threads),
        benchmark_model(intr, batch_size=1, iters=args.iters, warmup=args.warmup, threads=args.threads),
    ]
    print("| Model | Size (KB) | Batch | Threads | Mean (ms) | p50 (ms) | p95 (ms) | p99 (ms) | Max (ms) | Rate (Hz) |")
    print("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
    for r in rows:
        print(
            f"| {r['model']} | {r['size_kb']:.1f} | {r['batch_size']} | {r['threads']} | "
            f"{r['mean_ms']:.3f} | {r['p50_ms']:.3f} | {r['p95_ms']:.3f} | {r['p99_ms']:.3f} | "
            f"{r['max_ms']:.3f} | {r['throughput_hz']:.0f} |"
        )
    if args.out:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(json.dumps(rows, indent=2), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
