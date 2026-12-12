#!/usr/bin/env bash
# Private M1 gate only. Run with ct run verify from the repository root.
set -euo pipefail
cd "$(dirname "$0")/.."
source build/toolchain.sh
exec python3 -B build/verify.py
