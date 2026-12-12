#!/usr/bin/env bash
# Container-free Lean/formal verification gate. 一条命令，结论只有通过或不通过。
# 依次：Lean 构建 → 向量连续生成两次并逐字节比较 → 与 vectors/ 里提交的文件比较 → 公理审计 →
# 源码检查（禁用写法、native_decide 白名单、每条定理都有审计条目、向量文件形状）→ 回放测试。
# 向量生成到临时目录，不改动工作区；比较的是磁盘上的 vectors/，不依赖 git。
set -euo pipefail

FORMAL_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
GATE_DIR="$FORMAL_ROOT/gate"
WHITELIST="$GATE_DIR/axiom-whitelist.txt"
# 改造点：回放测试项目。相对 FORMAL_ROOT 或绝对路径，多个用空格分开。
REPLAY_TESTS="${FORMAL_GATE_REPLAY_TESTS:-dotnet/Formal.Replay.Tests}"

export PATH="$HOME/.elan/bin:$PATH"
if ! command -v dotnet >/dev/null 2>&1 && [ -x "$HOME/.dotnet/dotnet" ]; then
  export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
fi

die() { echo "formal gate: $*" >&2; exit 1; }
step() { echo "== formal gate: $*"; }
command -v lake >/dev/null 2>&1 || die "找不到 lake/Lean；先用 elan 装好 lean-toolchain 里钉的工具链"
command -v python3 >/dev/null 2>&1 || die "找不到 python3"
command -v dotnet >/dev/null 2>&1 || die "找不到 dotnet（回放测试需要 .NET SDK）"
[ -f "$WHITELIST" ] || die "缺少 native_decide 白名单: $WHITELIST"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

cd "$FORMAL_ROOT"
step "lake build"
lake build

step "向量连续生成两次，逐字节比较"
lake exe vectors "$work/pass1"
lake exe vectors "$work/pass2"
diff -r "$work/pass1" "$work/pass2" >/dev/null || die "连续两次生成的向量不一致（生成器里有不确定的东西）"

step "与 vectors/ 里提交的文件比较"
diff -rq "$work/pass1" "$FORMAL_ROOT/vectors" ||
  die "vectors/ 与模型生成的不一致：改了模型或向量清单后要重新生成并提交（lake exe vectors）"

step "公理审计"
audit_output="$work/axiom-audit.txt"
if ! lake env lean AxiomAudit.lean >"$audit_output" 2>&1; then
  cat "$audit_output" >&2
  die "lake env lean AxiomAudit.lean 失败"
fi
cat "$audit_output"

step "源码检查：禁用写法、native_decide 白名单、审计完整性、向量文件形状"
python3 "$GATE_DIR/formal_gate.py" check \
  --formal-root "$FORMAL_ROOT" \
  --whitelist "$WHITELIST" \
  --audit-output "$audit_output" || die "源码或审计检查未通过（明细见上方输出）"

step "回放测试"
for project in $REPLAY_TESTS; do
  case "$project" in /*) ;; *) project="$FORMAL_ROOT/$project" ;; esac
  results="$work/replay/$(basename "$project")"
  dotnet_status=0
  dotnet test "$project" --logger "trx;LogFileName=replay.trx" --results-directory "$results" || dotnet_status=$?
  # 结论读测试结果文件，退出码只作补充。
  python3 "$GATE_DIR/formal_gate.py" replay-results "$results" || die "回放测试未通过: $project"
  [ "$dotnet_status" -eq 0 ] || die "dotnet test 退出码 $dotnet_status: $project"
  if [[ -n "${LONGE_FORMAL_REPORT:-}" ]]; then
    cp "$results/replay.trx" "$LONGE_FORMAL_REPORT"
  fi
done
echo "formal gate: pass"
