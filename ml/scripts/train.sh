#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
MLAGENTS_BIN="${MLAGENTS_BIN:-$(command -v mlagents-learn || echo "${HOME}/miniconda3/envs/mlagents/bin/mlagents-learn")}"

MODE="editor"
CONFIG="${REPO_ROOT}/ml/config/pursuit_evasion.yaml"
RUN_ID="pursuit_v1"
NUM_ENVS="6"
TIME_SCALE="20"
BUILD_PATH="${REPO_ROOT}/builds/linux/pursuit_env.x86_64"
EXTRA_ARGS=()

while [[ $# -gt 0 ]]; do
  case "$1" in
    --editor) MODE="editor"; shift ;;
    --build) MODE="build"; shift ;;
    --fast) CONFIG="${REPO_ROOT}/ml/config/pursuit_open_fast.yaml"; shift ;;
    --config) CONFIG="$2"; shift 2 ;;
    --run-id) RUN_ID="$2"; shift 2 ;;
    --num-envs) NUM_ENVS="$2"; shift 2 ;;
    --time-scale) TIME_SCALE="$2"; shift 2 ;;
    --env) BUILD_PATH="$2"; shift 2 ;;
    *) EXTRA_ARGS+=("$1"); shift ;;
  esac
done

if [[ ! -x "${MLAGENTS_BIN}" ]]; then
  echo "Error: mlagents-learn not found at ${MLAGENTS_BIN}" >&2
  echo "Activate your conda env or set MLAGENTS_BIN=/path/to/mlagents-learn" >&2
  exit 1
fi

RESULTS_DIR="${REPO_ROOT}/ml/results"
mkdir -p "${RESULTS_DIR}"

if [[ "${MODE}" == "editor" ]]; then
  echo "[RL-Swarm] Starting Editor training (run-id=${RUN_ID}, config=${CONFIG})"
  echo "[RL-Swarm] Press Play in Unity Editor when prompted."
  exec "${MLAGENTS_BIN}" "${CONFIG}" \
    --run-id="${RUN_ID}" \
    --results-dir="${RESULTS_DIR}" \
    --torch-device=cuda \
    --time-scale="${TIME_SCALE}" \
    "${EXTRA_ARGS[@]}"
else
  if [[ ! -f "${BUILD_PATH}" ]]; then
    echo "Error: Linux build not found at ${BUILD_PATH}" >&2
    echo "In Unity Editor, run: RL-Swarm -> 4. Build Linux Training Executable" >&2
    exit 1
  fi
  chmod +x "${BUILD_PATH}"
  echo "[RL-Swarm] Starting Headless training (run-id=${RUN_ID}, num-envs=${NUM_ENVS}, 16 arenas/env = $((NUM_ENVS * 16)) parallel arenas)"
  exec "${MLAGENTS_BIN}" "${CONFIG}" \
    --env="${BUILD_PATH}" \
    --no-graphics \
    --num-envs="${NUM_ENVS}" \
    --run-id="${RUN_ID}" \
    --results-dir="${RESULTS_DIR}" \
    --torch-device=cuda \
    --time-scale="${TIME_SCALE}" \
    "${EXTRA_ARGS[@]}"
fi
