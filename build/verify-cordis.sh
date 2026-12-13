#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
source build/toolchain.sh
exec python3 -B build/verify-cordis.py
