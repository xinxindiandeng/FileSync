#!/usr/bin/env bash
# check-banned.sh —— AOT 与工程纪律的禁用 API 清单（规范 A1-01~03、I2-05/06、Y1-01~03）。
#
# 判定方式：**按行首判注释**。行首是 // /// * /* 的行整行跳过，
# 因此"文档里提到禁用词"不会喂饱它。行尾注释仍可能误报 —— 这是刻意的：
# 误报只需加白名单，假绿会让一条真违规活到发布。
#
# 不覆盖（诚实边界）：
#   * 只扫 src/。tests/ 允许用临时目录与直接读文件做断言；测试里的反射由 check-aot 的发布警告兜住。
#   * `Task.Result` / `.Wait()` 因与 DTO 属性同名（envelope.Result）误报率过高，未纳入；
#     阻塞式等待靠 code review 与 async 分析器保证。
#   * 反射通过 `typeof(X).GetMethod(...)` 等未覆盖，只在 check-aot 的发布警告里暴露。
#   * 白名单是**逐文件逐模式**的，新增一处同类用法必须显式加行 —— 不允许整目录豁免。
#
# 负向对照（已做）：在 src/FileSync.Core 临时放一个含 GC.Collect() 的文件 → exit 1。
set -u
. "$(dirname "$0")/lib.sh"

printf '== check-banned ==\n'

ALLOW_FILE="$ROOT/tools/banned-allow.txt"

PATTERNS=(
  'Type\.GetType\('
  'Activator\.CreateInstance'
  'Assembly\.Load'
  'Expression\.'
  'GC\.Collect'
  'Thread\.Sleep'
  'async void'
  '\.GetAwaiter\(\)\.GetResult\(\)'
  'File\.ReadAllBytes'
  'DllImport'
  'Path\.Combine'
)

is_allowed() {
  # $1 = 相对路径, $2 = 模式；白名单每行 path|pattern|reason
  # 模式在白名单里写成**字面形式**（File.ReadAllBytes），这里去掉正则转义再比，
  # 免得同一个 API 在脚本里写 File\.ReadAllBytes、在白名单里写 File.ReadAllBytes 就永远匹配不上。
  [ -f "$ALLOW_FILE" ] || return 1
  local key="${2//\\/}"
  while IFS='|' read -r apath apat _rest; do
    case "$apath" in ''|'#'*) continue ;; esac
    if [ "$apath" = "$1" ] && [ "$apat" = "$key" ]; then
      return 0
    fi
  done < "$ALLOW_FILE"
  return 1
}

for pat in "${PATTERNS[@]}"; do
  raw="$(grep -rnE --include='*.cs' -- "$pat" "$ROOT/src" 2>/dev/null \
         | grep -v '/obj/' | grep -v '/bin/' \
         | grep -vE '^[^:]+:[0-9]+:[[:space:]]*(//|\*|/\*)' || true)"

  kept=""
  kept_count=0
  while IFS= read -r hit; do
    [ -z "$hit" ] && continue
    abs="${hit%%:*}"
    rel="${abs#$ROOT/}"
    rel="${rel//\\//}"
    if is_allowed "$rel" "$pat"; then
      continue
    fi
    kept="$kept$hit"$'\n'
    kept_count=$((kept_count + 1))
  done <<< "$raw"

  if [ "$kept_count" -eq 0 ]; then
    ok "无未白名单化的 $pat"
  else
    bad "$kept_count 处未白名单化的 $pat" "$(printf '%s' "$kept" | head -3 | tr '\n' ' ')"
  fi
done

MIN_CHECKS=${#PATTERNS[@]}
summary
