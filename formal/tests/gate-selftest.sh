#!/usr/bin/env bash
# 门禁自测：在临时副本里制造该拦的情况，确认门禁每一种都拦得住，原样的副本能通过。
# 用法：tests/gate-selftest.sh [Lean 工程目录]。需要 lake、python3、dotnet；不改动原目录。
# 不给目录时：在 xp 里用 ../src，复制到项目后（src → formal/、tests → formal/tests/）用上一级目录。
set -uo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
if [ $# -ge 1 ]; then SOURCE="$1"
elif [ -f "$HERE/../lakefile.lean" ]; then SOURCE="$HERE/.."
else SOURCE="$HERE/../src"
fi
SOURCE="$(cd "$SOURCE" && pwd)" || exit 2
[ -f "$SOURCE/lakefile.lean" ] && [ -f "$SOURCE/gate/formal-gate.sh" ] ||
  { echo "gate selftest: 不是带门禁的 Lean 工程目录: $SOURCE" >&2; exit 2; }
# 库目录按 VectorKit.lean 所在位置找，改了库名不用改这里。
LIB="$(basename "$(dirname "$(find "$SOURCE" -name VectorKit.lean -not -path '*/.lake/*' | head -n 1)")")"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failures=0
# The replay assembly references the real Longe.Core project outside the formal directory.
mkdir -p "$work/host"
tar -C "$SOURCE/../host" --exclude=bin --exclude=obj -cf - Directory.Build.props Longe.Core | tar -C "$work/host" -xf -

fresh_copy() {  # $1 = 情况名；副本放在 $work/$1
  mkdir -p "$work/$1"
  tar -C "$SOURCE" --exclude=.lake --exclude=bin --exclude=obj --exclude=TestResults --exclude=__pycache__ -cf - . |
    tar -C "$work/$1" -xf -
}

add_theorem() {  # $1 = 情况名，$2 = 定理名，$3 = 证明，$4 = audited 时同时补审计条目
  local copy="$work/$1"
  printf 'namespace GateSelftest\ntheorem %s : (2 : Nat) + 2 = 4 := %s\nend GateSelftest\n' "$2" "$3" \
    >"$copy/$LIB/GateSelftest.lean"
  if [ "${4:-}" = audited ]; then
    { echo "import $LIB.GateSelftest"; cat "$copy/AxiomAudit.lean"; echo "#print axioms GateSelftest.$2"; } \
      >"$copy/AxiomAudit.lean.new"
    mv "$copy/AxiomAudit.lean.new" "$copy/AxiomAudit.lean"
  fi
}

expect_pass() {  # $1 = 情况名
  if bash "$work/$1/gate/formal-gate.sh" >"$work/$1.log" 2>&1; then
    echo "ok    $1: 门禁通过"
  else
    echo "FAIL  $1: 门禁应该通过"; tail -n 20 "$work/$1.log"; failures=$((failures + 1))
  fi
}

expect_blocked() {  # $1 = 情况名，$2 = 输出里必须出现的文字
  if bash "$work/$1/gate/formal-gate.sh" >"$work/$1.log" 2>&1; then
    echo "FAIL  $1: 门禁通过了，应该拦住"; failures=$((failures + 1))
  elif ! grep -qF -- "$2" "$work/$1.log"; then
    echo "FAIL  $1: 门禁失败了，但输出里没有「$2」"; tail -n 20 "$work/$1.log"; failures=$((failures + 1))
  else
    echo "ok    $1: $(grep -F -m 1 -- "$2" "$work/$1.log")"
  fi
}

fresh_copy pristine
expect_pass pristine

fresh_copy sorry
add_theorem sorry unfinished 'by sorry' audited
expect_blocked sorry "forbidden sorry"

fresh_copy unaudited
add_theorem unaudited forgotten 'rfl'
expect_blocked unaudited "theorem GateSelftest.forgotten has no"

fresh_copy native-decide
add_theorem native-decide computed 'by native_decide' audited
expect_blocked native-decide "native_decide outside whitelist (GateSelftest.computed)"

fresh_copy native-decide-whitelisted
add_theorem native-decide-whitelisted computed 'by native_decide' audited
echo "GateSelftest.computed" >>"$work/native-decide-whitelisted/gate/axiom-whitelist.txt"
expect_pass native-decide-whitelisted

# 提交的向量和模型对不上：等价于改了模型或向量清单却没有重新生成。
fresh_copy stale-vectors
stale="$(find "$work/stale-vectors/vectors" -name '*.json' | sort | head -n 1)"
sed '1s/"name":"/"name":"stale-/' "$stale" >"$stale.new" && mv "$stale.new" "$stale"
expect_blocked stale-vectors "vectors/ 与模型生成的不一致"

if [ "$failures" -eq 0 ]; then
  echo "gate selftest: pass"
else
  echo "gate selftest: $failures 项不符" >&2
  exit 1
fi
