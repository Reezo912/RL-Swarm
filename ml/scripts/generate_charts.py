#!/usr/bin/env python3
"""Generate publication-quality PNG charts from TensorBoard logs and evaluate.py benchmark JSON."""
from __future__ import annotations

import argparse
import glob
import json
from pathlib import Path

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
from tensorboard.backend.event_processing.event_accumulator import EventAccumulator

REPO_ROOT = Path(__file__).resolve().parents[2]


def _smooth(vals: np.ndarray, alpha: float = 0.85) -> np.ndarray:
    out = np.empty_like(vals, dtype=np.float64)
    if len(vals) == 0:
        return out
    out[0] = vals[0]
    for i in range(1, len(vals)):
        out[i] = alpha * out[i - 1] + (1.0 - alpha) * vals[i]
    return out


def plot_training_curves(run_dir: Path, out_png: Path) -> None:
    ea_inter = EventAccumulator(str(run_dir / "InterceptorDrone"))
    ea_inter.Reload()
    ea_intr = EventAccumulator(str(run_dir / "IntruderDrone"))
    ea_intr.Reload()

    def get_xy(ea: EventAccumulator, tag: str, step_scale: float = 1e-6) -> tuple[np.ndarray, np.ndarray]:
        evs = ea.Scalars(tag)
        xs = np.array([e.step * step_scale for e in evs], dtype=np.float64)
        ys = np.array([e.value for e in evs], dtype=np.float64)
        return xs, ys

    plt.rcParams.update({
        "figure.facecolor": "#0f172a",
        "axes.facecolor": "#1e293b",
        "axes.edgecolor": "#475569",
        "axes.labelcolor": "#e2e8f0",
        "text.color": "#f8fafc",
        "xtick.color": "#cbd5e1",
        "ytick.color": "#cbd5e1",
        "grid.color": "#334155",
        "grid.alpha": 0.6,
        "font.size": 10,
    })

    fig, axes = plt.subplots(1, 3, figsize=(15.5, 4.4), dpi=160)

    # Panel 1: Self-Play ELO (normalize progress to Interceptor steps in Millions, Intruder x4)
    ax = axes[0]
    x_ie, y_ie = get_xy(ea_inter, "Self-play/ELO", 1e-6)
    x_ir, y_ir = get_xy(ea_intr, "Self-play/ELO", 4e-6)
    ax.plot(x_ie, y_ie, color="#38bdf8", alpha=0.22, lw=1.0)
    ax.plot(x_ie, _smooth(y_ie, 0.80), color="#38bdf8", lw=2.3, label="Interceptors (4x MA-POCA+LSTM)")
    ax.plot(x_ir, y_ir, color="#fb7185", alpha=0.22, lw=1.0)
    ax.plot(x_ir, _smooth(y_ir, 0.80), color="#fb7185", lw=2.3, label="Intruder (1x PPO+LSTM)")
    ax.axvline(8.0, color="#fbbf24", ls="--", lw=1.2, alpha=0.8, label="Stage 4B (r=3.8m, shaping=0.05)")
    ax.set_title("Asymmetric 4v1 Self-Play ELO", fontweight="bold", pad=8)
    ax.set_xlabel("Interceptor Steps (Millions)")
    ax.set_ylabel("ELO Rating")
    ax.grid(True)
    ax.legend(loc="lower right", fontsize=8, framealpha=0.35, facecolor="#0f172a")

    # Panel 2: Capture vs Breach Rate
    ax = axes[1]
    x_cap, y_cap = get_xy(ea_inter, "Pursuit/CaptureRate", 1e-6)
    x_br, y_br = get_xy(ea_inter, "Pursuit/BreachRate", 1e-6)
    ax.plot(x_cap, y_cap * 100, color="#34d399", alpha=0.20, lw=1.0)
    ax.plot(x_cap, _smooth(y_cap * 100, 0.88), color="#34d399", lw=2.3, label="Capture Rate (%)")
    ax.plot(x_br, y_br * 100, color="#f97316", alpha=0.20, lw=1.0)
    ax.plot(x_br, _smooth(y_br * 100, 0.88), color="#f97316", lw=2.3, label="Helipad Breach Rate (%)")
    ax.axvline(8.0, color="#fbbf24", ls="--", lw=1.2, alpha=0.8)
    ax.set_title("Combat Outcomes (16 Real DEM Cities)", fontweight="bold", pad=8)
    ax.set_xlabel("Interceptor Steps (Millions)")
    ax.set_ylabel("Episode Outcome (%)")
    ax.set_ylim(0, 85)
    ax.grid(True)
    ax.legend(loc="upper right", fontsize=8.5, framealpha=0.35, facecolor="#0f172a")

    # Panel 3: Flight Safety & Safety Filter Independence
    ax = axes[2]
    x_ic, y_ic = get_xy(ea_inter, "Pursuit/InterceptorCrashes", 1e-6)
    x_rc, y_rc = get_xy(ea_inter, "Pursuit/IntruderCrashRate", 1e-6)
    x_sh, y_sh = get_xy(ea_inter, "Safety/InterceptorShieldActiveRate", 1e-6)
    ax.plot(x_rc, _smooth(y_rc * 100, 0.85), color="#fb7185", lw=2.2, label="Intruder Crash Rate (%)")
    ax.plot(x_ic, _smooth((y_ic / 4.0) * 100, 0.85), color="#38bdf8", lw=2.2, label="Per-Interceptor Crash Rate (%)")
    ax.plot(x_sh, _smooth(y_sh * 100, 0.85), color="#a78bfa", lw=2.2, label="CBF Shield Active Rate (%)")
    ax.axvline(8.0, color="#fbbf24", ls="--", lw=1.2, alpha=0.8)
    ax.set_title("3D DEM Terrain Adaptation & Safety", fontweight="bold", pad=8)
    ax.set_xlabel("Interceptor Steps (Millions)")
    ax.set_ylabel("Rate (%)")
    ax.set_ylim(0, 16)
    ax.grid(True)
    ax.legend(loc="upper right", fontsize=8, framealpha=0.35, facecolor="#0f172a")

    fig.suptitle("RL-Swarm Stage 4 Co-Evolution on 16 OpenStreetMap + Bare-Earth DEM Cities (64 Parallel Arenas)", fontsize=12, fontweight="bold", y=1.01)
    fig.tight_layout()
    out_png.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out_png, bbox_inches="tight", facecolor=fig.get_facecolor())
    plt.close(fig)
    print(f"[OK] Saved training curves -> {out_png}")


def plot_benchmark_comparison(report_json: Path, out_png: Path) -> None:
    data = json.loads(report_json.read_text(encoding="utf-8"))
    results = data["results"]

    short_labels = {
        "train_rl_shield_on": "RL + Shield\n(16 Train)",
        "zeroshot_rl_shield_on": "RL + Shield\n(4 Zero-Shot)",
        "train_rl_pure": "Pure RL\n(16 Train)",
        "zeroshot_rl_pure": "Pure RL\n(4 Zero-Shot)",
        "zeroshot_rl_3v1": "RL 3v1\n(4 Zero-Shot)",
        "train_classical_pn": "3D PN+APF\n(16 Train)",
        "zeroshot_classical_pn": "3D PN+APF\n(4 Zero-Shot)",
        "zeroshot_classical_pn_pure": "3D PN Pure\n(4 Zero-Shot)",
    }

    labels = [short_labels.get(r["scenario"]["name"], r["scenario"]["name"]) for r in results]
    cap = [r["metrics"]["Pursuit/CaptureRate"]["mean"] * 100.0 for r in results]
    cap_ci = [r["metrics"]["Pursuit/CaptureRate"]["ci95"] * 100.0 for r in results]
    breach = [r["metrics"]["Pursuit/BreachRate"]["mean"] * 100.0 for r in results]
    breach_ci = [r["metrics"]["Pursuit/BreachRate"]["ci95"] * 100.0 for r in results]
    inter_crash_pct = [(r["metrics"]["Pursuit/InterceptorCrashes"]["mean"] / max(1, r["scenario"]["active_interceptors"])) * 100.0 for r in results]
    inter_crash_ci = [(r["metrics"]["Pursuit/InterceptorCrashes"]["ci95"] / max(1, r["scenario"]["active_interceptors"])) * 100.0 for r in results]

    plt.rcParams.update({
        "figure.facecolor": "#0f172a",
        "axes.facecolor": "#1e293b",
        "axes.edgecolor": "#475569",
        "axes.labelcolor": "#e2e8f0",
        "text.color": "#f8fafc",
        "xtick.color": "#cbd5e1",
        "ytick.color": "#cbd5e1",
        "grid.color": "#334155",
        "grid.alpha": 0.55,
        "font.size": 9.5,
    })

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(15.0, 4.8), dpi=160, gridspec_kw={"width_ratios": [2.2, 1.0]})
    x = np.arange(len(labels))
    w = 0.36

    b1 = ax1.bar(x - w / 2, cap, w, yerr=cap_ci, capsize=3.5, color="#34d399", edgecolor="#065f46", label="Capture Rate (%) +/- 95% CI")
    b2 = ax1.bar(x + w / 2, breach, w, yerr=breach_ci, capsize=3.5, color="#f97316", edgecolor="#7c2d12", label="Helipad Breach Rate (%) +/- 95% CI")
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, fontsize=8.5)
    ax1.set_ylabel("Episode Outcome (%)")
    ax1.set_ylim(0, 108)
    ax1.set_title(f"Zero-Shot Generalization, Safety Ablation & Classical 3D PN Baseline (N={data['episodes_per_scenario']} eps/scenario)", fontweight="bold", pad=8)
    ax1.grid(axis="y")
    ax1.legend(loc="upper left", fontsize=8.5, framealpha=0.45, facecolor="#0f172a")
    for bar, ci in zip(b1, cap_ci):
        h = bar.get_height()
        ax1.text(bar.get_x() + bar.get_width() / 2, h + ci + 1.5, f"{h:.1f}%", ha="center", va="bottom", fontsize=7.6, color="#a7f3d0", fontweight="bold")

    colors2 = ["#38bdf8" if "classical" not in r["scenario"]["name"] else "#fb7185" for r in results]
    b3 = ax2.bar(x, inter_crash_pct, 0.56, yerr=inter_crash_ci, capsize=3.0, color=colors2, edgecolor="#0f172a")
    ax2.set_xticks(x)
    ax2.set_xticklabels(labels, fontsize=7.2, rotation=24, ha="right")
    ax2.set_ylabel("Per-Interceptor Crash Rate (%)")
    top_y = max(h + ci for h, ci in zip(inter_crash_pct, inter_crash_ci))
    ax2.set_ylim(0, max(9.0, top_y * 1.25))
    ax2.set_title("Per-Drone Attrition Rate (% +/- 95% CI)", fontweight="bold", pad=8)
    ax2.grid(axis="y")
    for bar, ci in zip(b3, inter_crash_ci):
        h = bar.get_height()
        ax2.text(bar.get_x() + bar.get_width() / 2, h + ci + 0.22, f"{h:.1f}%", ha="center", va="bottom", fontsize=7.4, color="#f8fafc", fontweight="bold")

    fig.tight_layout()
    out_png.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out_png, bbox_inches="tight", facecolor=fig.get_facecolor())
    plt.close(fig)
    print(f"[OK] Saved benchmark comparison chart -> {out_png}")


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate training & benchmark charts for README.")
    parser.add_argument("--run-dir", type=Path, default=REPO_ROOT / "ml" / "results" / "cuas_v2_stage4_dem_2h")
    parser.add_argument("--report", type=Path, default=REPO_ROOT / "ml" / "results" / "benchmark_report.json")
    parser.add_argument("--out-dir", type=Path, default=REPO_ROOT / "docs" / "assets")
    args = parser.parse_args()

    if args.run_dir.exists():
        plot_training_curves(args.run_dir, args.out_dir / "training_curves.png")
    if args.report.exists():
        plot_benchmark_comparison(args.report, args.out_dir / "benchmark_comparison.png")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
