#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 1 ]]; then
  echo "Usage: $0 <run-id>" >&2
  exit 1
fi

RUN_ID="$1"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SRC_DIR="${REPO_ROOT}/ml/results/${RUN_ID}"
DST_DIR="${REPO_ROOT}/unity-project/Assets/Models"
PY_BIN="${PY_BIN:-$(command -v python || echo "${HOME}/miniconda3/envs/mlagents/bin/python")}"

for model in InterceptorDrone.onnx IntruderDrone.onnx; do
  if [[ ! -f "${SRC_DIR}/${model}" ]]; then
    echo "Error: ${SRC_DIR}/${model} not found." >&2
    exit 1
  fi
  cp -f "${SRC_DIR}/${model}" "${DST_DIR}/${model}"
  echo "[OK] Exported ${SRC_DIR}/${model} -> ${DST_DIR}/${model}"
done

"${PY_BIN}" "${REPO_ROOT}/ml/scripts/benchmark_onnx.py" --models-dir "${DST_DIR}" --iters 500 --threads 1
"${PY_BIN}" -m pytest -q "${REPO_ROOT}/ml/tests/test_onnx_and_classical_pn.py"
