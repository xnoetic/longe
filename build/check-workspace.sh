#!/usr/bin/env bash
# Independent project checks. This command does not certify the host or its Lean model.
set -euo pipefail
cd "$(dirname "$0")/.."
source build/toolchain.sh
python3 -B build/check-board.py --check-target
node tools/package/workbench.mjs --check
node tools/package/baici.mjs --check
node --test --test-reporter=junit --test-reporter-destination="$report/lg.xml" tests/lg.test.mjs || {
  head -c 4000 "$report/lg.xml" >&2
  exit 1
}
node --test --test-reporter=junit --test-reporter-destination="$report/longe-cli.xml" tests/longe-cli.test.mjs || {
  head -c 4000 "$report/longe-cli.xml" >&2
  exit 1
}
python3 build/check-results.py lg.xml longe-cli.xml
python3 build/check-docs.py
python3 -B build/check-postmortems.py
python3 -B build/review-alma.py --check
python3 -B build/check-typography.py
(
  cd docs-site
  npm ci --prefer-offline --ignore-scripts --no-audit --no-fund
  npm run check -- --report "$report/docs.json"
  node --test --test-reporter=junit --test-reporter-destination="$report/docs-tests.xml" \
    scripts/diagrams/test/*.test.mjs scripts/test/*.test.mjs scripts/content.test.mjs || {
    grep -A 14 '<failure\|<error' "$report/docs-tests.xml" | cut -c 1-190 | head -28 >&2 || true
    exit 1
  }
  npm run build
  test -s dist/index.html
)
python3 -B board/board.py check
python3 -B board/private.py --check
python3 -B build/check-board.py
npm --prefix tests/browser ci --prefer-offline --ignore-scripts --no-audit --no-fund
node --test --test-reporter=junit --test-reporter-destination="$report/docs-browser.xml" tests/browser/docs.test.mjs || {
  head -c 4100 "$report/docs-browser.xml" >&2
  exit 1
}
python3 build/check-results.py lg.xml longe-cli.xml docs.json docs-tests.xml docs-browser.xml board.json
echo 'XP workspace checks passed'
