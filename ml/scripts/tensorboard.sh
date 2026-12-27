#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
TB_BIN="${TB_BIN:-$(command -v tensorboard || echo "${HOME}/miniconda3/envs/mlagents/bin/tensorboard")}"
RESULTS_DIR="${REPO_ROOT}/ml/results"
mkdir -p "${RESULTS_DIR}"

exec "${TB_BIN}" --logdir "${RESULTS_DIR}" --port "${1:-6006}"
