#!/usr/bin/env bash
# check-observability.sh —— 日志、度量与自愈的硬约束（P3-1 / P2-5）。
#
# 为什么这些能做成静态门禁：
#   "有没有日志"是文件内容问题，不是运行期行为问题。"异常之后还在不在跑"才是运行期，
#   那一条交给 Core.Tests 的 RestartingLoop 用例（本脚本只断言用例存在且数量够）。
#
# 负向对照（docs/门禁说明.md 有登记）：
#   往 Storage 任一文件加一行 Console.WriteLine → 本脚本第 1 项红；
#   删掉 LogEvents.cs 里一个事件 → 第 3 项的事件数下限红。
set -u
. "$(dirname "$0")/lib.sh"

printf '== check-observability ==\n'

# ── 1. 库层不得直接写控制台 ────────────────────────────────────────────────
# 库被 Host/UI/测试三处调用，"往哪写"必须由调用方决定；库自己写 stdout 就等于
# 把输出格式钉死在库的版本上（--json 的输出会被一行 [journal] 污染，那是解析失败）。
lib_hits=""
for p in Core Protocol Storage Scanner Transport Engine; do
  h="$(grep -rn 'Console\.' "$ROOT/src/FileSync.$p" --include=*.cs \
        --exclude-dir=obj --exclude-dir=bin 2>/dev/null | head -3)"
  [ -n "$h" ] && lib_hits="$lib_hits$h"$'\n'
done
if [ -z "$lib_hits" ]; then
  ok "库层零 Console 直调（6 个项目）"
else
  bad "库层出现 Console 直调" "$(printf '%s' "$lib_hits" | head -3 | tr '\n' ' ')"
fi

# ── 2. Host 侧唯一出口 ────────────────────────────────────────────────────
# 留一个出口而不是"哪都能写"，是为了让 `--json` 与用法输出有唯一可审的地方：
# 只要 ConsoleOut 的字节没变，CLI 契约就没变。
stray="$(grep -rln 'Console\.' "$ROOT/src" --include=*.cs \
          --exclude-dir=obj --exclude-dir=bin 2>/dev/null \
          | grep -v 'FileSync.Host/ConsoleOut.cs' | head -5)"
if [ -z "$stray" ]; then
  ok "src 下只有 ConsoleOut.cs 直接调 Console"
else
  bad "Console 直调散落在 $(printf '%s\n' "$stray" | wc -l) 个文件" \
      "$(printf '%s\n' "$stray" | sed 's|.*/src/||' | tr '\n' ' ')"
fi

# ── 3. EventId 清单：存在、足量、编号不重复 ────────────────────────────────
# 编号重复比没有日志更坏：两条不同原因的事件在检索里合成一条，
# 排障时看到的是"块不可用"和"磁盘满"混在一起。
EVENTS="$ROOT/src/FileSync.Core/Diagnostics/LogEvents.cs"
if [ -f "$EVENTS" ]; then
  # 数"声明"而不是数 `new EventId(`：清单里用 target-typed `new(1101, "...")`，
  # 按构造语法数会得到 0，那正是"探针自己在空转"的样子。
  n_events="$(grep -c 'public static readonly EventId' "$EVENTS" || true)"
  if [ "$n_events" -ge 12 ]; then
    ok "EventId 清单有 $n_events 个事件（下限 12）"
  else
    bad "EventId 事件数不足：$n_events < 12" "运行期日志必须能按 EventId 归因"
  fi

  dups="$(grep -oE 'new\([0-9]{4},' "$EVENTS" | grep -oE '[0-9]{4}' | sort | uniq -d | tr '\n' ' ')"
  if [ -z "$dups" ]; then
    ok "EventId 编号无重复"
  else
    bad "EventId 编号重复" "$dups"
  fi

  # 每个声明的事件必须真的有人写。这条比"数量达标"重要得多：
  # 一个没人写的 EventId 不是预留位，是"排障时按它去搜，什么也搜不到"。
  unused=""
  for name in $(grep -oE 'EventId [A-Za-z]+' "$EVENTS" | awk '{print $2}'); do
    used="$(grep -r "LogEvents\.$name" "$ROOT/src" --include=*.cs \
            --exclude-dir=obj --exclude-dir=bin 2>/dev/null \
            | grep -v 'LogEvents.cs' | wc -l)"
    [ "$used" -eq 0 ] && unused="$unused$name "
  done
  if [ -z "$unused" ]; then
    ok "每个 EventId 都被真实写过"
  else
    bad "有声明但没人写的事件" "$(printf '%s' "$unused" | sed 's/ $//')"
  fi
else
  bad "缺少 Core/Diagnostics/LogEvents.cs" "库层日志无法带 EventId"
fi

# ── 4. 运行期组件确实在写日志 ─────────────────────────────────────────────
# 只定义接口不算数：没有消费者，日志永远不会被写出来。
# 口径是"引用了日志设施"：声明 ILogger 字段，或者直接调用 HostDiagnostics.Log.Log（Host 侧没有实例可注入）。
n_inject="$(grep -rl -e 'ILogger' -e 'HostDiagnostics\.Log\.Log' "$ROOT/src" --include=*.cs \
            --exclude-dir=obj --exclude-dir=bin 2>/dev/null \
            | grep -v 'Diagnostics/' | grep -v 'HostDiagnostics.cs' | wc -l)"
if [ "$n_inject" -ge 6 ]; then
  ok "$n_inject 个运行期组件在写日志（下限 6）"
else
  bad "写日志的组件只有 $n_inject 个（下限 6）" "接口存在但没有消费者"
fi

# ── 5. 自愈：组件存在且被后台循环真正使用 ─────────────────────────────────
# 必须查两件事：`new RestartingLoop` 只证明"对象被造出来了"，把 body 交给它是另一步。
# 第一版只 grep 了 'RestartingLoop'，负向对照（把 loop.RunAsync 换回直接 await）
# 依然全绿 —— 自愈整段失效、门禁无感（见 docs/门禁说明.md §4.12）。
if [ -f "$ROOT/src/FileSync.Core/Diagnostics/RestartingLoop.cs" ]; then
  ok "RestartingLoop 组件存在"
else
  bad "缺少 Core/Diagnostics/RestartingLoop.cs" "自愈策略无处安放"
fi

if grep -q 'new RestartingLoop' "$ROOT/src/FileSync.Host/DaemonData.cs" 2>/dev/null \
   && grep -qE '\.RunAsync\([^)]*RunBackgroundOnceAsync' "$ROOT/src/FileSync.Host/DaemonData.cs" 2>/dev/null; then
  ok "DaemonData 的后台循环接入了 RestartingLoop"
else
  bad "DaemonData 未接入 RestartingLoop" "一次异常仍会让自动同步永久停摆"
fi

# ── 6. 自愈必须有用例，且用例名可检索 ──────────────────────────────────────
# 静态断言"文件里有 RestartingLoop"只能证明调用了；能不能继续跑要由用例证明。
# 这里只断言用例存在，真正的红绿由 Core.Tests 自己判（run-all 有 PASS 下限）。
n_cases="$(grep -c 'RestartingLoop' "$ROOT/tests/FileSync.Core.Tests/Program.cs" 2>/dev/null || true)"
if [ "$n_cases" -ge 3 ]; then
  ok "RestartingLoop 有 $n_cases 处用例引用（下限 3）"
else
  bad "RestartingLoop 用例不足：$n_cases < 3" "自愈策略没有证据"
fi

# ── 7. 后台循环的失败必须进度量 ───────────────────────────────────────────
if grep -q 'IMetrics' "$ROOT/src/FileSync.Host/DaemonData.cs" 2>/dev/null; then
  ok "后台循环的连续失败进 IMetrics"
else
  bad "DaemonData 未使用 IMetrics" "连续失败次数无法被观察到"
fi

# ── 8. 结构化字段：接口有重载，且每个事件都真的带了字段 ───────────────────
# "有 ILogger"不等于"日志结构化"。结构化 = 消息之外还有具名字段，
# 否则排障时仍然是在一段中文里找数字。判据落在**调用点**上（见 §4.12）。
if grep -q 'ReadOnlySpan<LogField>' "$ROOT/src/FileSync.Core/Diagnostics/Diagnostics.cs" 2>/dev/null; then
  ok "ILogger 有 ReadOnlySpan<LogField> 重载"
else
  bad "ILogger 没有字段重载" "结构化日志无处落脚"
fi

n_structured="$(grep -rc 'new LogField(' "$ROOT/src" --include=*.cs \
                --exclude-dir=obj --exclude-dir=bin 2>/dev/null | awk -F: '{s+=$2} END {print s+0}')"
if [ "$n_structured" -ge 30 ]; then
  ok "带字段的日志调用点 $n_structured 处（下限 30）"
else
  bad "带字段的日志调用点只有 $n_structured 处（下限 30）" "多数日志仍只有一段自然语言"
fi

# 每个事件号至少要有一处带字段的写法。允许同一事件在别处只有消息，
# 但"这个事件从来不带字段"说明它根本没被结构化过。
unstructured=""
for name in $(grep -oE 'EventId [A-Za-z]+' "$EVENTS" | awk '{print $2}'); do
  hits="$(grep -rh -A 8 "LogEvents\.$name" "$ROOT/src" --include=*.cs \
          --exclude-dir=obj --exclude-dir=bin 2>/dev/null | grep -c 'new LogField(' || true)"
  [ "$hits" -eq 0 ] && unstructured="$unstructured$name "
done
if [ -z "$unstructured" ]; then
  ok "每个 EventId 都至少有一处带字段的写入"
else
  bad "这些事件号从没带过字段" "$(printf '%s' "$unstructured" | sed 's/ $//')"
fi

# ── 9. 日志要能离开进程：文件 sink（诊断包要打包日志尾）───────────────────
# 只写 stderr 的日志在 `--diagnostics` 里拿不到 —— 那是另一个进程。
if grep -q 'fsyncd.log' "$ROOT/src/FileSync.Host/FileLogSink.cs" 2>/dev/null; then
  ok "日志文件 sink 存在（fsyncd.log）"
else
  bad "缺少 Host/FileLogSink.cs 或默认文件名" "诊断包拿不到日志尾"
fi

if grep -q 'LocalApplicationData' "$ROOT/src/FileSync.Host/FileLogSink.cs" 2>/dev/null; then
  ok "日志默认落在 %LOCALAPPDATA%"
else
  bad "日志默认路径不在 %LOCALAPPDATA%" "同步根里写日志会被自己扫描"
fi

# ── 10. --diagnostics：有分派、有用法、白名单字段齐全 ──────────────────────
if grep -q '"--diagnostics"' "$ROOT/src/FileSync.Host/Program.cs" 2>/dev/null \
   && grep -q 'FileSync.Host --diagnostics' "$ROOT/src/FileSync.Host/Program.cs" 2>/dev/null; then
  ok "--diagnostics 有分派与用法行"
else
  bad "--diagnostics 未接线" "用户拿不到诊断包"
fi

missing_fields=""
for field in schemaVersion logTail failedFiles pending; do
  grep -q "\"$field\"" "$ROOT/src/FileSync.Host/DiagnosticsBundle.cs" 2>/dev/null || missing_fields="$missing_fields$field "
done

# 脱敏不是"有没有写 <redacted> 这个字面量"，而是"配置值统一走 Redaction.Mask"。
# 数常量而不是数字面量：同一个记号以后可能还会变（比如改成 <hidden>）。
grep -q 'Redaction\.Mask' "$ROOT/src/FileSync.Host/DiagnosticsBundle.cs" 2>/dev/null || missing_fields="${missing_fields}redaction "

if [ -z "$missing_fields" ]; then
  ok "诊断包含白名单字段（schema/logTail/pending/failedFiles）且配置值已脱敏"
else
  bad "诊断包缺字段" "$(printf '%s' "$missing_fields" | sed 's/ $//')"
fi

MIN_CHECKS=15
summary
