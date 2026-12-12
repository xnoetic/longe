#!/usr/bin/env bash
# Independent project checks. This command does not certify the host or its Lean model.
set -euo pipefail
cd "$(dirname "$0")/.."
source build/toolchain.sh
node tools/package/workbench.mjs --check
node --test --test-reporter=junit --test-reporter-destination="$report/lg.xml" tests/lg.test.mjs || {
  head -c 4000 "$report/lg.xml" >&2
  exit 1
}
python3 build/check-results.py lg.xml
python3 build/check-docs.py
(
  cd docs-site
  npm ci --prefer-offline --ignore-scripts --no-audit --no-fund
  npm run check -- --report "$report/docs.json"
  node --test --test-reporter=junit --test-reporter-destination="$report/docs-tests.xml" \
    scripts/diagrams/test/*.test.mjs scripts/test/*.test.mjs scripts/content.test.mjs || {
    head -c 3000 "$report/docs-tests.xml" >&2
    exit 1
  }
  npm run build
  test -s dist/index.html
)
python3 -B board/board.py check
python3 -B board/private.py --check
python3 build/check-python.py board/tests 'test_*.py' "$report/board.json"
python3 build/check-results.py lg.xml docs.json docs-tests.xml board.json
echo 'XP private workspace checks passed'
