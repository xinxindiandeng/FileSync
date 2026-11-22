#!/usr/bin/env bash
# check-ui-deps.sh —— 呈现层不得引用同步域（开发文档 §1.5 第 12 条）。
#
# 覆盖：UI / Ui.Core 的 ProjectReference 与 Ui.Core 的 PackageReference。
# 不覆盖：运行期通过反射/动态加载建立的依赖（本项目没有）。
#
# 负向对照（已做）：在 Ui.Core.csproj 临时加一条指向 Storage 的 ProjectReference → exit 1。
set -u
. "$(dirname "$0")/lib.sh"

printf '== check-ui-deps ==\n'

SYNC_DOMAIN="FileSync.Engine FileSync.Storage FileSync.Scanner FileSync.Transport FileSync.Protocol FileSync.Core FileSync.Host"

for proj in FileSync.Ui FileSync.Ui.Core; do
  csproj="$ROOT/src/$proj/$proj.csproj"
  if [ ! -f "$csproj" ]; then
    bad "$proj.csproj 不存在" ""
    continue
  fi

  refs="$(grep -o 'ProjectReference[[:space:]]*Include="[^"]*"' "$csproj" 2>/dev/null \
          | tr -d '\r' | sed -e 's/.*Include="//' -e 's/"$//')"

  for refpath in $refs; do
    ref="$(basename "$refpath" .csproj)"
    blocked=0
    for bad_proj in $SYNC_DOMAIN; do
      [ "$ref" = "$bad_proj" ] && blocked=1
    done
    if [ "$blocked" -eq 1 ]; then
      bad "$proj -> $ref: 呈现层不得依赖同步域" "一个数字只有一个来源（UI 设计 P2）"
    else
      ok "$proj -> $ref"
    fi
  done
done

# Ui.Core 是"状态与文案"，不该拖进任何 UI 工具包；否则 ViewModel 会在测试里拉窗口。
count="$(grep -c 'PackageReference' "$ROOT/src/FileSync.Ui.Core/FileSync.Ui.Core.csproj" 2>/dev/null || true)"
count="$(printf '%s' "$count" | head -1)"
if [ "$count" -eq 0 ]; then
  ok "Ui.Core 无第三方包依赖"
else
  bad "Ui.Core 出现 $count 条 PackageReference" "ViewModel 层应只依赖 BCL + Ipc"
fi

MIN_CHECKS=3
summary
