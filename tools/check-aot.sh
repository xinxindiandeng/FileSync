#!/usr/bin/env bash
# check-aot.sh —— daemon 的 AOT 发布门禁（架构 §17.E.4、§13.3）。
#
# 覆盖：
#   * 能发布出 win-x64 AOT 产物（ILC 不报错）；
#   * 单文件 ≤ 25 MiB、目录内 0 个 dll；
#   * --selftest 退出码 0 且检查项 ≥ MinimumChecks；
#   * **--inject-failure=3 必须返回 3** —— 这是探针自己的负向对照，不是可选项。
# 不覆盖：
#   * 冷启动时延（这里只测功能；时延由 tools/bench-startup.sh 采，避免门禁抖动）；
#   * win-arm64 / linux-x64（交叉编译不支持，需各自 runner，见架构 §8.5）。
#
# 前置：ILC 需要 MSVC 的 lib 路径。本机 VS 不在默认位置，必须显式给 LIB：
#   export LIB='D:\...\MSVC\14.52.37025\lib\x64;D:\Windows Kits\10\Lib\...\um\x64;...\ucrt\x64'
set -u
. "$(dirname "$0")/lib.sh"

printf '== check-aot ==\n'

if ! command -v dotnet >/dev/null 2>&1; then
  bad "找不到 dotnet" "把 SDK 放进 PATH"
  MIN_CHECKS=1
  summary
fi

export TMP="${TMP:-$ROOT/out/tmp}"
export TEMP="$TMP"
mkdir -p "$TMP" "$ROOT/out" 2>/dev/null || true

if [ -z "${LIB:-}" ]; then
  printf '  note  LIB 未设置：若 ILC 报 LNK1181，按脚本头部注释补上 MSVC/Windows Kits 的 lib 路径\n'
fi

OUT="$ROOT/out/aot-check"
export MSYS_NO_PATHCONV=1
export MSYS2_ARG_CONV_EXCL='*'

# ⚠ 必须用**相对路径**调 dotnet：脚本里设了 MSYS_NO_PATHCONV=1（ILC 需要），
# POSIX 绝对路径不会被转成 Windows 路径，dotnet 会把它当成未知开关 →
#   error MSB1001: 未知开关 /g/学习demo/...
# 这是本机独有的坑，CI（纯 Windows）不设该变量时不会出现。
PUB_LOG="$ROOT/out/aot-check.log"
cd "$ROOT" || exit 1
if dotnet publish "src/FileSync.Host/FileSync.Host.csproj" \
      -c Release -r win-x64 -o "out/aot-check" -p:DeleteExistingFiles=true \
      -v m > "$PUB_LOG" 2>&1; then
  ok "AOT 发布成功"
else
  bad "AOT 发布失败" "$(grep -E 'error|LNK' "$PUB_LOG" | head -3 | tr '\n' ' ')"
  MIN_CHECKS=3
  summary
fi

EXE="$OUT/FileSync.Host.exe"
if [ -f "$EXE" ]; then
  ok "产物存在 FileSync.Host.exe"
else
  bad "产物缺失 FileSync.Host.exe" "$OUT"
  MIN_CHECKS=3
  summary
fi

SIZE="$(wc -c < "$EXE" | tr -d ' ')"
MAX_MB="${MAX_SIZE_MB:-25}"
LIMIT=$((MAX_MB * 1024 * 1024))
if [ "$SIZE" -le "$LIMIT" ]; then
  ok "单文件 $((SIZE / 1024)) KiB ≤ $((MAX_MB * 1024)) KiB"
else
  bad "单文件 $((SIZE / 1024)) KiB 超过 $((MAX_MB * 1024)) KiB" "检查是否误引入大依赖"
fi

DLL_COUNT="$(ls "$OUT"/*.dll 2>/dev/null | wc -l | tr -d ' ')"
if [ "$DLL_COUNT" -eq 0 ]; then
  ok "目录内 0 个 dll"
else
  bad "目录内有 $DLL_COUNT 个 dll，不是单文件" "$(ls "$OUT"/*.dll | head -3 | tr '\n' ' ')"
fi

"$EXE" --selftest > "$ROOT/out/aot-selftest.log" 2>&1
SELF_EXIT=$?
PASS_COUNT="$(grep -c '^PASS' "$ROOT/out/aot-selftest.log" || true)"
if [ "$SELF_EXIT" -eq 0 ] && [ "$PASS_COUNT" -ge 9 ]; then
  ok "AOT --selftest 通过（$PASS_COUNT 项）"
else
  bad "AOT --selftest 失败（exit=$SELF_EXIT, PASS=$PASS_COUNT）" "$(tail -2 "$ROOT/out/aot-selftest.log" | tr '\n' ' ')"
fi

# 探针自证：把第 3 项断言判红，退出码必须是 3。若这条绿了，说明自检「永远返回 0」。
"$EXE" --selftest --inject-failure=3 > "$ROOT/out/aot-inject.log" 2>&1
INJECT_EXIT=$?
if [ "$INJECT_EXIT" -eq 3 ]; then
  ok "负向对照：--inject-failure=3 → exit 3"
else
  bad "负向对照失败：--inject-failure=3 返回 $INJECT_EXIT（期望 3）" "自检没有能力变红"
fi

MIN_CHECKS=6
summary
