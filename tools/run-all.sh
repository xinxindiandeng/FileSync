#!/usr/bin/env bash
# run-all.sh —— 一条命令跑完全部门禁（CI 的唯一入口）。
#
# 用法：
#   bash tools/run-all.sh          # 全量（含 AOT 发布，约 1–2 分钟）
#   bash tools/run-all.sh --fast   # 跳过 AOT 发布（改代码时用这个）
#
# 覆盖：构建、12 个自检程序、daemon --selftest、静态门禁、UI 令牌/离屏渲染、
#       端到端传输/删除/冲突/大文件/冷启动/失败修复/写共享文件、
#       大文件（257/300 MiB，跨 CDC 第 4 档）、冷启动（5 万文件的批量提交与时间预算）、AOT 门禁。
# 不覆盖：UI 的 AOT 发布（体积大、耗时长，暂未纳入门禁）；
#         跨机器网络（check-transfer/check-delete/check-conflict/check-bigfile 走回环）；
#         断点续传（STOR-M04/M07 的恢复路径未接）。
#
# 判定纪律：每个测试不只判退出码，还判 **PASS 条数下限**。
# 只判退出码会被"零项检查"喂饱（探针骨架被改坏时 failed=0 照样成立）。
set -u
. "$(dirname "$0")/lib.sh"

FAST=0
if [ "${1:-}" = "--fast" ]; then
  FAST=1
fi

export TMP="${TMP:-$ROOT/out/tmp}"
export TEMP="$TMP"
export MSYS_NO_PATHCONV=1
mkdir -p "$TMP" "$ROOT/out" 2>/dev/null || true

printf '== run-all (fast=%s) ==\n' "$FAST"

if ! command -v dotnet >/dev/null 2>&1; then
  bad "找不到 dotnet" "把 SDK 放进 PATH"
  MIN_CHECKS=1
  summary
fi

# ⚠ 同 check-aot：设了 MSYS_NO_PATHCONV=1 之后，POSIX 绝对路径会被 dotnet 当成开关（MSB1001）。
# 统一 cd 到仓库根 + 相对路径，脚本在 Git Bash 与纯 Windows 下行为一致。
cd "$ROOT" || exit 1

BUILD_LOG="$ROOT/out/run-all-build.log"
if dotnet build "FSync.slnx" -v m > "$BUILD_LOG" 2>&1; then
  WARN="$(grep -cE 'warning [A-Z]+[0-9]+' "$BUILD_LOG" || true)"
  if [ "$WARN" -eq 0 ]; then
    ok "dotnet build（0 警告）"
  else
    bad "dotnet build 有 $WARN 条警告" "$(grep -E 'warning [A-Z]+[0-9]+' "$BUILD_LOG" | head -2 | tr '\n' ' ')"
  fi
else
  bad "dotnet build 失败" "$(grep -E 'error [A-Z]+[0-9]+' "$BUILD_LOG" | head -3 | tr '\n' ' ')"
  MIN_CHECKS=2
  summary
fi

# name|dll|PASS 下限（下限 = 当前值留约 5% 余量；删减检查项必须有意为之并同步改这里）
TESTS="
Core|tests/FileSync.Core.Tests/bin/Debug/net11.0/FileSync.Core.Tests.dll|245
Engine|tests/FileSync.Engine.Tests/bin/Debug/net11.0/FileSync.Engine.Tests.dll|185
Integration|tests/FileSync.Integration.Tests/bin/Debug/net11.0/FileSync.Integration.Tests.dll|36
MultiInstance|tests/FileSync.MultiInstance.Tests/bin/Debug/net11.0/FileSync.MultiInstance.Tests.dll|30
AutoSync|tests/FileSync.AutoSync.Tests/bin/Debug/net11.0/FileSync.AutoSync.Tests.dll|18
FaultInjection|tests/FileSync.FaultInjection/bin/Debug/net11.0/FileSync.FaultInjection.dll|13
FullChain|tests/FileSync.FullChain.Tests/bin/Debug/net11.0/FileSync.FullChain.Tests.dll|150
Protocol|tests/FileSync.Protocol.Tests/bin/Debug/net11.0/FileSync.Protocol.Tests.dll|64
Scanner|tests/FileSync.Scanner.Tests/bin/Debug/net11.0/FileSync.Scanner.Tests.dll|60
Storage|tests/FileSync.Storage.Tests/bin/Debug/net11.0/FileSync.Storage.Tests.dll|230
Transport|tests/FileSync.Transport.Tests/bin/Debug/net11.0/FileSync.Transport.Tests.dll|64
Ui.Core|tests/FileSync.Ui.Core.SelfCheck/bin/Debug/net11.0/FileSync.Ui.Core.SelfCheck.dll|65
"

for row in $TESTS; do
  name="${row%%|*}"
  rest="${row#*|}"
  dll="${rest%%|*}"
  min="${rest##*|}"

  if [ ! -f "$ROOT/$dll" ]; then
    bad "$name: 找不到测试产物" "$dll"
    continue
  fi

  LOG="$ROOT/out/test-$name.log"
  dotnet "$dll" > "$LOG" 2>&1
  code=$?
  pass="$(grep -cE '^[[:space:]]*PASS' "$LOG" || true)"

  if [ "$code" -eq 0 ] && [ "$pass" -ge "$min" ]; then
    ok "$name：$pass 条通过"
  else
    bad "$name：exit=$code PASS=$pass（下限 $min）" "$(grep -E 'FAIL' "$LOG" | head -2 | tr '\n' ' ')"
  fi
done

SELF_LOG="$ROOT/out/test-host-selftest.log"
dotnet "src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll" --selftest > "$SELF_LOG" 2>&1
self_code=$?
self_pass="$(grep -c '^PASS' "$SELF_LOG" || true)"
if [ "$self_code" -eq 0 ] && [ "$self_pass" -ge 107 ]; then
  ok "daemon --selftest：$self_pass 项通过"
else
  bad "daemon --selftest：exit=$self_code PASS=$self_pass（下限 107）" "$(grep '^FAIL' "$SELF_LOG" | head -2 | tr '\n' ' ')"
fi

# 静态门禁（依赖边/禁用 API/UI 令牌/异常冻结清单等 10 项）已收敛到 gate.ps1；
# 行为级场景门禁（index/config/mode/transfer/delete/conflict/bigfile/coldstart）是 daemon 端到端断言，
# 与 C# 自检互补，保留。pwsh 在本仓库为硬依赖（Windows 开发机默认可用）。
#
# ⚠ 路径必须自己转成 Windows 形态：本脚本开头设了 MSYS_NO_PATHCONV=1（否则 dotnet 会把 /g/...
# 当成开关），代价是**传给原生程序时 /g/... 不再自动转换** —— pwsh 于是报"无法识别为脚本文件名"。
# 用参数展开转，不用 sed（反斜杠在 sed 里是双重转义，已经踩过一次）。
GATE_PS1="$ROOT/tools/gates/gate.ps1"
if [[ "$GATE_PS1" =~ ^/([a-zA-Z])/(.*)$ ]]; then
  GATE_PS1="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  GATE_PS1="${GATE_PS1//\//\\}"
fi

if pwsh -NoProfile -File "$GATE_PS1" all > "$ROOT/out/gate-ps1.log" 2>&1; then
  ok "gate.ps1 静态门禁（10 项）"
else
  bad "gate.ps1 静态门禁" "$(grep -E 'FAIL' "$ROOT/out/gate-ps1.log" | head -3 | tr '\n' ' ')"
fi

GATES="check-ui-tokens check-index check-config check-mode check-share check-preview check-compare check-observability check-crash check-transfer check-delete check-conflict check-bigfile check-coldstart check-repair check-io check-ui-render"
if [ "$FAST" -eq 0 ]; then
  GATES="$GATES check-aot"
fi

for gate in $GATES; do
  GLOG="$ROOT/out/gate-$gate.log"

  # 大文件门禁在 fast 模式下用 257 MiB：刚好跨过 256 MiB（第 4 档）这道门槛，
  # 仍然会让"块上限 vs 帧上限"这条不变量碰面，但省掉 40 MiB 的生成与传输。
  GATE_ENV=""
  if [ "$gate" = "check-bigfile" ] && [ "$FAST" -eq 1 ]; then
    GATE_ENV="BIGFILE_MIB=257"
  fi

  if env $GATE_ENV bash "$ROOT/tools/$gate.sh" > "$GLOG" 2>&1 && grep -q '^RESULT=PASS' "$GLOG"; then
    ok "$gate"
  else
    bad "$gate" "$(grep -E '^  FAIL' "$GLOG" | head -3 | tr '\n' ' ')"
  fi
done

MIN_CHECKS="${MIN_CHECKS:-30}"
summary
