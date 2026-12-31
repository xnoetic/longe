#!/usr/bin/env bash
# 标题字体只留页面里用到的字，改了 public/ 里的中文要重跑一次，check.mjs 会拦。
# 用法：PY=装了 fonttools 和 brotli 的 python FONT=朱雀仿宋.ttf bash scripts/subset-fonts.sh
# 朱雀仿宋从 https://github.com/TrionesType/zhuque 下载
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
chars=scripts/zhuque-chars.txt
{ cat public/*.html public/*.js; printf '%s' '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz，。、；：？！「」『』《》（）—…· '; } |
  "${PY:-python3}" -c 'import sys; t = sys.stdin.read(); print("".join(sorted({c for c in t if c.isprintable()})))' > "$chars"
"${PY:-python3}" -m fontTools.subset "${FONT:?要给出朱雀仿宋的 ttf}" --text-file="$chars" --flavor=woff2 --layout-features='*' --output-file=public/fonts/zhuque.woff2
ls -la public/fonts/zhuque.woff2 "$chars"
