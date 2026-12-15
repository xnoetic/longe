#!/usr/bin/env bash
# M1 verification runs here. No external scheduler or deployment.
set -euo pipefail
cd "$(dirname "$0")/.."
source build/toolchain.sh
python3 -B build/check-board.py --check-target
exec python3 -B build/verify.py
