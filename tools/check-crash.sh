#!/usr/bin/env bash
# check-crash.sh —— HOST-M08 崩溃兜底的**端到端**验证：真让进程崩，再查现场。
#
# 为什么必须起真进程：`CrashGuard` 的全部价值在于"进程正在死"这个时刻，
# 而那一刻的约束（不能 await、句柄可能被自己持有、目录可能不可写）在单元测试里造不出来。
# 所以这道门禁只做一件事：崩一次，看磁盘上留下什么。
#
# 覆盖：
#   1. Main 内抛出 → 退出码 70 + 包里有 exitCode/kind/exceptionType；
#   2. 非 Main 线程抛出 → AppDomain 钩子写包（**退出码改不了**，只能写现场，如实断言）；
#   3. 栈非空且带帧；日志尾非空（写者仍持有日志文件时也读得到）；
#   4. 脱敏：包内不得出现真实文件名、临时根、源码根；必须有 `<temp>#` 这类替换痕迹；
#   5. 原子写不留 .tmp；目录不可写时降级到 temp 的最小包；
#   6. Sweep 只清 crash-*.json 且保留 10 份，且不会误删刚写的这一份。
#
# 不覆盖（诚实边界）：
#   * `TaskScheduler.UnobservedTaskException` 的端到端需要 GC 时机，门禁不制造（`GC.Collect` 本身被禁）；
#     该钩子的 body 由 `--selftest` 直接调用覆盖，接线由 check-observability 的静态断言覆盖。
#   * 宿主为 Native AOT 时栈格式不同，本脚本只断言"有帧"。
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
. "$ROOT/tools/lib.sh"

printf '== check-crash ==\n'

# 固定成仓库内的 POSIX 路径，不继承外部 TMP：Git Bash 有时给的是 /tmp，
# 而 win() 只转 /x/... 形式 —— 子进程会把 "/tmp" 当成"当前盘根下的 tmp"（实测写到 G:\tmp），
# 脚本却还在 /tmp 里找最小包，于是"降级成功"被判成失败。
export TMP="$ROOT/out/tmp"
export TEMP="$TMP"
mkdir -p "$TMP" 2>/dev/null || true

DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

WORK="$ROOT/out/gate-crash/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
mkdir -p "$WORK" || {
  bad "建立工作目录" "$WORK"
  MIN_CHECKS=1
  summary
}

# POSIX → Windows 路径：bash 参数展开，不用 sed（反斜杠在 sed 里是双重转义，踩过）。
win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

# ⚠ 环境变量里的路径必须**自己**转成 Windows 形式，不能指望 MSYS 帮我们转：
# run-all 是带 MSYS_NO_PATHCONV=1 跑的，而 MSYS 到底转不转环境变量取决于调用方式 ——
# 依赖"这次恰好会转"就是依赖未定义行为。实测代价：崩溃包落到了 G://g//<repo>//...
# （POSIX 路径被 .NET 当成"当前盘根下的 g/..."），门禁于是报"没有包"，而进程退出码明明是 70。
#
# probe <mode> <crash_dir> <log_path>  —— 崩溃探针的唯一入口，退出码原样回传。
probe() {
  local mode="$1" crash_dir="$2" log_path="$3"
  FSYNC_CRASH_DIR="$(win "$crash_dir")" \
  FSYNC_LOG_FILE="$(win "$log_path")" \
  FSYNC_LOG=info \
  TMP="$(win "$TMP")" TEMP="$(win "$TMP")" \
    run_host --crash-probe "$mode"
}

run_host() { (cd "$ROOT" && dotnet "$DLL_REL" "$@"); }

# 每次崩都用一个干净的目录：混在一起就分不清"包里这条是不是这次写的"。
fresh_dir() {
  local d="$WORK/$1"
  mkdir -p "$d" || return 1
  printf '%s' "$d"
}

# ── 1. Main 内抛出：退出码 70 ─────────────────────────────────────────────
D1="$(fresh_dir main)"
probe main "$D1" "$WORK/log-main.log" > "$WORK/probe-main.log" 2>&1
CODE=$?
if [ "$CODE" -eq 70 ]; then
  ok "--crash-probe main 退出码 70"
else
  bad "--crash-probe main 退出码 70" "实得 $CODE（stderr: $(tail -1 "$WORK/probe-main.log" 2>/dev/null)）"
fi

BUNDLE="$(ls -1 "$D1"/crash-*.json 2>/dev/null | head -1)"
if [ -n "$BUNDLE" ] && [ -f "$BUNDLE" ]; then
  ok "崩溃包落在 FSYNC_CRASH_DIR：$(basename "$BUNDLE")"
else
  bad "崩溃包落在 FSYNC_CRASH_DIR" "目录里没有 crash-*.json（内容：$(ls -1 "$D1" 2>/dev/null | tr '\n' ' ')）"
  BUNDLE=""
fi

if [ -n "$BUNDLE" ]; then
  RAW="$(cat "$BUNDLE")"

  if printf '%s' "$RAW" | grep -q '"kind": "main-exception"' \
     && printf '%s' "$RAW" | grep -q '"exitCode": 70' \
     && printf '%s' "$RAW" | grep -q '"exceptionType": "System.InvalidOperationException"'; then
    ok "包里有 kind/exitCode/exceptionType"
  else
    bad "包里有 kind/exitCode/exceptionType" "$(printf '%s' "$RAW" | grep -E '"(kind|exitCode|exceptionType)"' | tr -d ' ' | tr '\n' ' ')"
  fi

  if printf '%s' "$RAW" | grep -q '"stack": "' && printf '%s' "$RAW" | grep -q '   at '; then
    ok "栈非空且带帧"
  else
    bad "栈非空且带帧" "stack 字段缺失或没有帧"
  fi

  if printf '%s' "$RAW" | grep -q '"source": "file"' \
     && printf '%s' "$RAW" | grep -q '"lines": [1-9]'; then
    ok "日志尾非空（写者仍持有文件时读得到）"
  else
    bad "日志尾非空" "$(printf '%s' "$RAW" | grep -E '"(source|lines)"' | tr -d ' ' | tr '\n' ' ')"
  fi

  # 探针的异常消息与栈里都带绝对路径 + 真实文件名；包内一个都不许留。
  LEAK=""
  printf '%s' "$RAW" | grep -q '工资表' && LEAK="$LEAK 真实文件名"
  printf '%s' "$RAW" | grep -q 'out/tmp' && LEAK="$LEAK 临时根"
  printf '%s' "$RAW" | grep -q '学习demo' && LEAK="$LEAK 源码根"
  if [ -z "$LEAK" ] && printf '%s' "$RAW" | grep -q '<temp>#'; then
    ok "脱敏：无真实路径/文件名，且留下 <temp># 替换痕迹"
  else
    bad "脱敏" "泄漏项：${LEAK:-无}；替换痕迹：$(printf '%s' "$RAW" | grep -c '<temp>#')"
  fi

  if ls -1 "$D1"/*.tmp >/dev/null 2>&1; then
    bad "原子写不留 .tmp" "$(ls -1 "$D1"/*.tmp | head -2 | tr '\n' ' ')"
  else
    ok "原子写不留 .tmp"
  fi
else
  bad "包内容断言：栈（无包）" "没有包可查"
  bad "包内容断言：日志尾（无包）" "没有包可查"
  bad "包内容断言：脱敏（无包）" "没有包可查"
  bad "包内容断言：原子写（无包）" "没有包可查"
fi

# ── 2. 非 Main 线程抛出：钩子只保现场，改不了退出码 ────────────────────────
D2="$(fresh_dir thread)"
probe thread "$D2" "$WORK/log-thread.log" > "$WORK/probe-thread.log" 2>&1
CODE2=$?

BUNDLE2="$(ls -1 "$D2"/crash-*.json 2>/dev/null | head -1)"
if [ -n "$BUNDLE2" ]; then
  RAW2="$(cat "$BUNDLE2")"
  if printf '%s' "$RAW2" | grep -q '"kind": "unhandled"' \
     && printf '%s' "$RAW2" | grep -q '"terminating": true' \
     && printf '%s' "$RAW2" | grep -q '"exitCode": null'; then
    ok "线程崩溃由 AppDomain 钩子出包（kind=unhandled，exitCode 如实为 null）"
  else
    bad "线程崩溃由 AppDomain 钩子出包" "$(printf '%s' "$RAW2" | grep -E '"(kind|terminating|exitCode)"' | tr -d ' ' | tr '\n' ' ')"
  fi
else
  bad "线程崩溃由 AppDomain 钩子出包" "没有包（退出码 $CODE2）"
fi

# 钩子里调 Environment.Exit(70) 能"让退出码好看"，但文档禁止（退出码只能有一个来源）。
# 所以这里断言的是**非 0**，而不是 70 —— 把"做不到的事"写成断言就成了自欺。
# 与上一条合取：只看退出码会被"参数写错 → 用法错误 2"喂饱（实现前实测过，就是这么绿的）。
if [ "$CODE2" -ne 0 ] && [ -n "$BUNDLE2" ]; then
  ok "线程崩溃进程非 0 退出（钩子不改退出码，符合文档约束）"
else
  bad "线程崩溃进程非 0 退出" "退出码 $CODE2，包 ${BUNDLE2:-无} —— 要么没崩，要么被吞了"
fi

# ── 3. 目录不可写 → 最小包兜底到 temp ────────────────────────────────────
NOTDIR="$WORK/not-a-dir"
printf 'x' > "$NOTDIR"
rm -f "$TMP"/fsync-crash-*.json 2>/dev/null || true
probe main "$NOTDIR" "$WORK/log-min.log" > "$WORK/probe-min.log" 2>&1

MIN_FILE="$(ls -1 "$TMP"/fsync-crash-*.json 2>/dev/null | head -1)"
if [ -n "$MIN_FILE" ] && grep -q '"minimal":true' "$MIN_FILE" \
   && grep -q 'InvalidOperationException' "$MIN_FILE"; then
  ok "完整包写不出时降级为 temp 里的最小包"
else
  bad "完整包写不出时降级为 temp 里的最小包" "temp 里没有 fsync-crash-*.json（实得：${MIN_FILE:-无}）"
fi

# ── 4. Sweep：只清 crash-*.json，保留 10 份，且不误删刚写的 ────────────────
D3="$(fresh_dir sweep)"
for i in $(seq 1 11); do
  printf '{}' > "$D3/crash-20260101T0000$(printf '%02d' "$i")Z.json"
done
# 别的包类型不能被崩溃清理顺手删掉（诊断包与崩溃包是两个保留策略）。
printf '{}' > "$D3/diag-20260101T000000Z.json"

probe main "$D3" "$WORK/log-sweep.log" > "$WORK/probe-sweep.log" 2>&1

KEPT="$(ls -1 "$D3"/crash-*.json 2>/dev/null | wc -l | tr -d ' ')"
NEW_KEPT=0
for f in "$D3"/crash-*.json; do
  [ -f "$f" ] || continue
  grep -q '"kind": "main-exception"' "$f" && NEW_KEPT=1
done

if [ "$KEPT" -eq 10 ] && [ "$NEW_KEPT" -eq 1 ] && [ -f "$D3/diag-20260101T000000Z.json" ]; then
  ok "Sweep：12 份收到 10 份，刚写的这份与 diag-* 都没被误删"
else
  bad "Sweep：12 份收到 10 份" "crash-* 剩 $KEPT 份，新包在=$NEW_KEPT，diag 包在=$([ -f "$D3/diag-20260101T000000Z.json" ] && echo 1 || echo 0)"
fi

MIN_CHECKS=11
summary
