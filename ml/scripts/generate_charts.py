#!/usr/bin/env python3
"""Generate publication-quality PNG charts from TensorBoard logs and evaluate.py benchmark JSON."""
from __future__ import annotations

import argparse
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


def _apply_dark_style() -> None:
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

    _apply_dark_style()
    fig, axes = plt.subplots(1, 3, figsize=(15.5, 4.4), dpi=160)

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

    fig.suptitle(
        "RL-Swarm Stage 4 Co-Evolution on 16 OpenStreetMap + Bare-Earth DEM Cities (64 Parallel Arenas)",
        fontsize=12,
        fontweight="bold",
        y=1.01,
    )
    fig.tight_layout()
    out_png.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out_png, bbox_inches="tight", facecolor=fig.get_facecolor())
    plt.close(fig)
    print(f"[OK] Saved training curves -> {out_png}")


def _index_results(data: dict) -> dict[str, dict]:
    return {r["scenario"]["name"]: r for r in data["results"]}


def _per_drone_attrition(r: dict) -> tuple[float, float]:
    n_active = max(1, int(r["scenario"]["active_interceptors"]))
    m = r["metrics"]["Pursuit/InterceptorCrashes"]
    return (m["mean"] / n_active) * 100.0, (m["ci95"] / n_active) * 100.0


def plot_benchmark_comparison(report_json: Path, out_png: Path) -> None:
    data = json.loads(report_json.read_text(encoding="utf-8"))
    by_name = _index_results(data)
    n_eps = int(data["episodes_per_scenario"])

    bar_order = [
        ("zeroshot_rl_shield_on", "RL + Shield\n(4 Zero-Shot)"),
        ("zeroshot_rl_pure", "Pure RL\n(Shield OFF)"),
        ("zeroshot_rl_3v1", "RL Degraded\n(3v1)"),
        ("train_hybrid_rl_pn", "Hybrid RL->PN\n(16 Train)"),
        ("zeroshot_hybrid_rl_pn", "Hybrid RL->PN\n(4 Zero-Shot)"),
        ("zeroshot_hybrid_rl_pn_pure", "Hybrid Pure\n(Shield OFF)"),
        ("zeroshot_classical_pn", "3D PN+APF\n(4 Zero-Shot)"),
    ]
    present = [(k, lbl) for k, lbl in bar_order if k in by_name]

    _apply_dark_style()
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(15.8, 5.2), dpi=160, gridspec_kw={"width_ratios": [1.55, 1.15]})

    # Left panel: Capture vs Breach across controllers & ablations
    x = np.arange(len(present))
    w = 0.36
    caps = [by_name[k]["metrics"]["Pursuit/CaptureRate"]["mean"] * 100.0 for k, _ in present]
    cap_ci = [by_name[k]["metrics"]["Pursuit/CaptureRate"]["ci95"] * 100.0 for k, _ in present]
    breaches = [by_name[k]["metrics"]["Pursuit/BreachRate"]["mean"] * 100.0 for k, _ in present]
    breach_ci = [by_name[k]["metrics"]["Pursuit/BreachRate"]["ci95"] * 100.0 for k, _ in present]

    cap_colors = ["#38bdf8" if "hybrid" in k else "#34d399" for k, _ in present]
    cap_edges = ["#bae6fd" if "hybrid" in k else "#065f46" for k, _ in present]
    b1 = ax1.bar(
        x - w / 2,
        caps,
        w,
        yerr=cap_ci,
        capsize=3.2,
        color=cap_colors,
        edgecolor=cap_edges,
        linewidth=1.1,
        label="Capture Rate (%) +/- 95% CI  [Cyan = Hybrid RL->PN]",
    )
    ax1.bar(
        x + w / 2,
        breaches,
        w,
        yerr=breach_ci,
        capsize=3.2,
        color="#f97316",
        edgecolor="#7c2d12",
        label="Helipad Breach Rate (%) +/- 95% CI",
    )
    ax1.set_xticks(x)
    ax1.set_xticklabels([lbl for _, lbl in present], fontsize=8.3)
    ax1.set_ylabel("Episode Outcome (%)")
    ax1.set_ylim(0, 108)
    ax1.set_title(f"Urban Intercept Performance & Safety Ablation (N={n_eps} eps/scenario)", fontweight="bold", pad=10)
    ax1.grid(axis="y")
    ax1.legend(loc="upper left", fontsize=8.0, framealpha=0.45, facecolor="#0f172a")
    for bar, ci, (k, _) in zip(b1, cap_ci, present):
        h = bar.get_height()
        txt_col = "#7dd3fc" if "hybrid" in k else "#a7f3d0"
        ax1.text(bar.get_x() + bar.get_width() / 2, h + ci + 1.5, f"{h:.1f}%", ha="center", va="bottom", fontsize=7.8, color=txt_col, fontweight="bold")

    # Right panel: Safety-Aggression Pareto Frontier (Capture % vs Per-Drone Attrition %)
    # Tuples: (key, label, color, marker, text_data_xy, use_arrow)
    pareto_specs = [
        ("train_rl_shield_on", "RL+Shield (Train)", "#34d399", "o", (0.05, 25.2), False),
        ("zeroshot_rl_shield_on", "RL+Shield (Zero-Shot)", "#34d399", "s", (3.35, 31.0), True),
        ("zeroshot_rl_pure", "Pure RL (Zero-Shot)", "#a78bfa", "D", (3.35, 45.8), True),
        ("train_hybrid_rl_pn", "Hybrid RL->PN (Train)\n80.6% cap | 0.5% attr.", "#38bdf8", "*", (0.05, 63.5), True),
        ("zeroshot_hybrid_rl_pn", "Hybrid RL->PN (Zero-Shot)\n82.5% cap | 1.4% attr.", "#38bdf8", "P", (2.05, 92.5), True),
        ("zeroshot_hybrid_rl_pn_pure", "Hybrid Pure (Zero-Shot)", "#7dd3fc", "^", (3.35, 66.2), True),
        ("train_classical_pn", "3D PN+APF (Train)", "#fb7185", "o", (4.85, 74.5), True),
        ("zeroshot_classical_pn", "3D PN+APF (Zero-Shot)\n87.5% cap | 5.2% attr.", "#fb7185", "s", (4.95, 93.8), True),
    ]

    # Shade top-left Pareto-optimal region
    ax2.axvspan(0.0, 2.2, ymin=0.68, ymax=1.0, color="#0ea5e9", alpha=0.10)
    ax2.text(0.10, 96.4, "Pareto Target Zone", fontsize=7.8, color="#7dd3fc", fontweight="bold")

    # Connect zero-shot controllers with dashed tradeoff curve
    zs_chain = ["zeroshot_rl_shield_on", "zeroshot_hybrid_rl_pn", "zeroshot_classical_pn"]
    if all(k in by_name for k in zs_chain):
        xs_c = [_per_drone_attrition(by_name[k])[0] for k in zs_chain]
        ys_c = [by_name[k]["metrics"]["Pursuit/CaptureRate"]["mean"] * 100.0 for k in zs_chain]
        ax2.plot(xs_c, ys_c, ls="--", lw=1.3, color="#94a3b8", alpha=0.70, zorder=1)

    for key, label, color, marker, text_xy, use_arrow in pareto_specs:
        if key not in by_name:
            continue
        r = by_name[key]
        att, att_ci = _per_drone_attrition(r)
        cap = r["metrics"]["Pursuit/CaptureRate"]["mean"] * 100.0
        cap_ci_v = r["metrics"]["Pursuit/CaptureRate"]["ci95"] * 100.0
        ms = 12 if marker == "*" else (9 if marker == "P" else 7)
        ax2.errorbar(
            att,
            cap,
            xerr=att_ci,
            yerr=cap_ci_v,
            fmt=marker,
            color=color,
            ecolor=color,
            elinewidth=1.0,
            capsize=2.5,
            markersize=ms,
            markeredgecolor="#0f172a",
            markeredgewidth=0.8,
            zorder=4,
        )
        weight = "bold" if "hybrid" in key else "normal"
        arrow_kw = dict(arrowstyle="-", color=color, lw=0.85, alpha=0.75) if use_arrow else None
        ax2.annotate(
            label,
            xy=(att, cap),
            xytext=text_xy,
            textcoords="data",
            fontsize=7.3,
            color=color,
            fontweight=weight,
            arrowprops=arrow_kw,
            bbox=dict(boxstyle="round,pad=0.18", facecolor="#0f172a", edgecolor="none", alpha=0.72),
            zorder=5,
        )

    ax2.set_xlabel("Per-Interceptor Airframe Attrition Rate (% +/- 95% CI)  [Lower is Safer]")
    ax2.set_ylabel("Capture Rate (% +/- 95% CI)  [Higher is Better]")
    ax2.set_xlim(-0.25, 7.9)
    ax2.set_ylim(23, 102)
    ax2.set_title("Safety-Aggression Pareto Frontier (vs. Trained RL Intruder)", fontweight="bold", pad=10)
    ax2.grid(True)

    fig.tight_layout()
    out_png.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out_png, bbox_inches="tight", facecolor=fig.get_facecolor())
    plt.close(fig)
    print(f"[OK] Saved benchmark comparison & Pareto chart -> {out_png}")


def plot_cross_eval_matrix(report_json: Path, out_png: Path) -> None:
    data = json.loads(report_json.read_text(encoding="utf-8"))
    by_name = _index_results(data)
    n_eps = int(data["episodes_per_scenario"])

    required = [
        "zeroshot_rl_shield_on",
        "zeroshot_hybrid_rl_pn",
        "zeroshot_classical_pn",
        "zeroshot_rl_vs_classical_intr",
        "zeroshot_hybrid_vs_classical_intr",
        "zeroshot_pn_vs_classical_intr",
    ]
    if not all(k in by_name for k in required):
        print("[SKIP] Cross-evaluation scenarios not present in report JSON.")
        return

    _apply_dark_style()
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(15.5, 4.9), dpi=160, gridspec_kw={"width_ratios": [1.45, 1.0]})

    controllers = ["MA-POCA+LSTM RL\n(Shield ON)", "Hybrid RL -> 3D PN\n(31-34% PN Duty)", "Classical 3D PN\n+ LiDAR APF"]
    rl_intr_keys = ["zeroshot_rl_shield_on", "zeroshot_hybrid_rl_pn", "zeroshot_classical_pn"]
    cl_intr_keys = ["zeroshot_rl_vs_classical_intr", "zeroshot_hybrid_vs_classical_intr", "zeroshot_pn_vs_classical_intr"]

    x = np.arange(len(controllers))
    w = 0.34

    def _extract(keys: list[str]):
        cap = [by_name[k]["metrics"]["Pursuit/CaptureRate"]["mean"] * 100.0 for k in keys]
        intr_c = [by_name[k]["metrics"]["Pursuit/IntruderCrashRate"]["mean"] * 100.0 for k in keys]
        br = [by_name[k]["metrics"]["Pursuit/BreachRate"]["mean"] * 100.0 for k in keys]
        att = [_per_drone_attrition(by_name[k])[0] for k in keys]
        att_ci = [_per_drone_attrition(by_name[k])[1] for k in keys]
        return cap, intr_c, br, att, att_ci

    cap_rl, ic_rl, br_rl, att_rl, att_ci_rl = _extract(rl_intr_keys)
    cap_cl, ic_cl, br_cl, att_cl, att_ci_cl = _extract(cl_intr_keys)

    # Left panel: Total Neutralization (Direct Capture + Forced Intruder Crash) against both opponent classes
    ax1.bar(x - w / 2, cap_rl, w, color="#38bdf8", edgecolor="#0f172a", label="vs. Self-Play RL Intruder: Direct Capture")
    ax1.bar(x - w / 2, ic_rl, w, bottom=cap_rl, color="#0284c7", edgecolor="#0f172a", hatch="///", alpha=0.85, label="vs. Self-Play RL Intruder: Forced Crash")

    ax1.bar(x + w / 2, cap_cl, w, color="#34d399", edgecolor="#0f172a", label="vs. Unseen Classical Intruder: Direct Capture")
    ax1.bar(x + w / 2, ic_cl, w, bottom=cap_cl, color="#059669", edgecolor="#0f172a", hatch="///", alpha=0.85, label="vs. Unseen Classical Intruder: Forced Crash")

    for i in range(len(controllers)):
        tot_rl = cap_rl[i] + ic_rl[i]
        tot_cl = cap_cl[i] + ic_cl[i]
        ax1.text(x[i] - w / 2, tot_rl + 1.8, f"{tot_rl:.1f}%\n(Br {br_rl[i]:.1f}%)", ha="center", va="bottom", fontsize=7.8, color="#bae6fd", fontweight="bold")
        ax1.text(x[i] + w / 2, tot_cl + 1.8, f"{tot_cl:.1f}%\n(Br {br_cl[i]:.1f}%)", ha="center", va="bottom", fontsize=7.8, color="#a7f3d0", fontweight="bold")

    ax1.set_xticks(x)
    ax1.set_xticklabels(controllers, fontsize=9.0, fontweight="bold")
    ax1.set_ylabel("Total Intruder Neutralization (%)")
    ax1.set_ylim(0, 118)
    ax1.set_title(f"3x2 OOD Opponent Cross-Evaluation on 4 Unseen Cities (N={n_eps} eps/cell)", fontweight="bold", pad=10)
    ax1.grid(axis="y")
    ax1.legend(loc="upper left", fontsize=7.6, framealpha=0.45, facecolor="#0f172a", ncol=2)

    # Right panel: Per-Drone Airframe Attrition across both opponent classes
    b_a1 = ax2.bar(x - w / 2, att_rl, w, yerr=att_ci_rl, capsize=3.5, color="#38bdf8", edgecolor="#0f172a", label="vs. Self-Play RL Intruder")
    b_a2 = ax2.bar(x + w / 2, att_cl, w, yerr=att_ci_cl, capsize=3.5, color="#fb7185", edgecolor="#0f172a", label="vs. Unseen Classical Evasive Intruder")
    for bars, cis, col in [(b_a1, att_ci_rl, "#bae6fd"), (b_a2, att_ci_cl, "#fecdd3")]:
        for bar, ci in zip(bars, cis):
            h = bar.get_height()
            ax2.text(bar.get_x() + bar.get_width() / 2, h + ci + 0.18, f"{h:.1f}%", ha="center", va="bottom", fontsize=8.0, color=col, fontweight="bold")

    ax2.set_xticks(x)
    ax2.set_xticklabels(controllers, fontsize=8.8, fontweight="bold")
    ax2.set_ylabel("Per-Interceptor Attrition (% +/- 95% CI)")
    ax2.set_ylim(0, 7.6)
    ax2.set_title("Airframe Attrition Across Opponent Classes", fontweight="bold", pad=10)
    ax2.grid(axis="y")
    ax2.legend(loc="upper left", fontsize=8.2, framealpha=0.45, facecolor="#0f172a")

    fig.tight_layout()
    out_png.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out_png, bbox_inches="tight", facecolor=fig.get_facecolor())
    plt.close(fig)
    print(f"[OK] Saved OOD cross-evaluation chart -> {out_png}")


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate training & benchmark charts for README.")
    parser.add_argument("--run-dir", type=Path, default=REPO_ROOT / "ml" / "results" / "cuas_v2_stage4_dem_2h")
    parser.add_argument("--report", type=Path, default=REPO_ROOT / "docs" / "benchmark_report.json")
    parser.add_argument("--out-dir", type=Path, default=REPO_ROOT / "docs" / "assets")
    args = parser.parse_args()

    if args.run_dir.exists():
        plot_training_curves(args.run_dir, args.out_dir / "training_curves.png")
    if args.report.exists():
        plot_benchmark_comparison(args.report, args.out_dir / "benchmark_comparison.png")
        plot_cross_eval_matrix(args.report, args.out_dir / "cross_eval_matrix.png")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
