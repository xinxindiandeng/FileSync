#!/usr/bin/env bash
# clean.sh —— 清理可再生输出：out/、.screenshots/、各项目的 bin/ 与 obj/。
# 默认只列体积；加 --yes 才删除。不碰 .git/ 与 .workbuddy/（本地记忆）。
set -u

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT" || exit 1

TARGETS=()
for fixed in out .screenshots ui-run.out ui-run.err; do
  [ -e "$fixed" ] && TARGETS+=("$fixed")
done
while IFS= read -r dir; do
  TARGETS+=("$dir")
done < <(find src tests spike tools -maxdepth 2 -type d \( -name bin -o -name obj \) -print 2>/dev/null)

if [ "${#TARGETS[@]}" -eq 0 ]; then
  printf '没有可清理的目录。\n'
  exit 0
fi

total_kb=0
for t in "${TARGETS[@]}"; do
  kb="$(du -sk "$t" 2>/dev/null | cut -f1)"
  [ -n "$kb" ] || kb=0
  total_kb=$((total_kb + kb))
  printf '%9s KB  %s\n' "$kb" "$t"
done
printf '合计 %d MB（%d 项）\n' $((total_kb / 1024)) "${#TARGETS[@]}"

if [ "${1:-}" != "--yes" ]; then
  printf '未删除。确认后运行：bash tools/clean.sh --yes\n'
  exit 0
fi

for t in "${TARGETS[@]}"; do
  rm -rf "$t"
done
printf '已删除。\n'
