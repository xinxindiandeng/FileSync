#!/usr/bin/env bash
# check-deps.sh —— 直接依赖白名单与版本锁定（规范 PR1-03、PR2-01）。
#
# 覆盖：
#   * 每个项目的直接 PackageReference 数量（默认上限 8，可用 MAX_DEPS 覆盖）；
#   * 每条引用必须有明确的 Version 或 VersionOverride，不接受 "*" / 浮动版本；
#   * 全仓去重后的包种类上限（默认 12）。
# 不覆盖：传递依赖、漏洞公告、许可证合规。
#
# 负向对照（已做）：MAX_DEPS=1 跑一次 → 本脚本 exit 1（门禁层对照）。
set -u
. "$(dirname "$0")/lib.sh"

printf '== check-deps ==\n'

MAX_DEPS="${MAX_DEPS:-8}"
MAX_DISTINCT="${MAX_DISTINCT:-12}"

DISTINCT="$(grep -ho 'PackageReference Include="[^"]*"' --include='*.csproj' -r "$ROOT/src" "$ROOT/tests" 2>/dev/null \
            | sed 's/.*Include="//; s/"$//' | sort -u)"
DISTINCT_COUNT="$(printf '%s\n' "$DISTINCT" | grep -c . || true)"

if [ "$DISTINCT_COUNT" -le "$MAX_DISTINCT" ]; then
  ok "全仓直接依赖 $DISTINCT_COUNT 种（上限 $MAX_DISTINCT）"
else
  bad "全仓直接依赖 $DISTINCT_COUNT 种，超过上限 $MAX_DISTINCT" "$(printf '%s' "$DISTINCT" | tr '\n' ' ')"
fi

for csproj in "$ROOT"/src/*/*.csproj "$ROOT"/tests/*/*.csproj; do
  [ -f "$csproj" ] || continue
  proj="$(basename "$csproj" .csproj)"

  # 只取 XML 标签本身，避免把 <!-- 注释里的 PackageReference 计入。
  refs="$(grep -o '<PackageReference[^>]*>' "$csproj" 2>/dev/null | tr -d '\r')"
  count="$(printf '%s' "$refs" | grep -c '<PackageReference' || true)"

  if [ "$count" -le "$MAX_DEPS" ]; then
    ok "$proj: $count 条直接依赖"
  else
    bad "$proj: $count 条直接依赖，超过上限 $MAX_DEPS" "$(printf '%s' "$refs" | head -3 | tr '\n' ' ')"
  fi

  if [ "$count" -eq 0 ]; then
    continue
  fi

  unpinned="$(printf '%s\n' "$refs" | grep -v 'Version=' || true)"
  floating="$(printf '%s\n' "$refs" | grep -E 'Version="\*"|Version="[0-9]+\.[0-9]+\.[0-9]+-\*"' || true)"

  if [ -z "$unpinned" ] && [ -z "$floating" ]; then
    ok "$proj: 版本均已锁定"
  else
    bad "$proj: 存在未锁定/浮动版本" "$(printf '%s' "$unpinned$floating" | head -2 | tr '\n' ' ')"
  fi
done

MIN_CHECKS=4
summary
