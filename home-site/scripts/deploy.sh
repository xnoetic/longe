#!/usr/bin/env bash
# 发布到 longe.io。只发已经提交的内容，线上每一版都对得上一个提交。
# 用法：bash scripts/deploy.sh [--dry-run]
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

case "${1:-}" in
  '' | --dry-run) ;;
  *) echo "只认 --dry-run，收到的是 $1" >&2; exit 2 ;;
esac
command -v cf >/dev/null || { echo '没找到 cf，先装 Cloudflare 的命令行工具' >&2; exit 1; }

node scripts/check.mjs
if [ -z "${1:-}" ] && [ -n "$(git status --porcelain -- .)" ]; then
  echo '还有没提交的改动，先提交再发：' >&2
  git status --short -- . >&2
  exit 1
fi

commit="$(git rev-parse --short HEAD)"
rm -rf .cloudflare/output
cf deploy public --message "home@${commit}" --tag "${commit}" "$@"
