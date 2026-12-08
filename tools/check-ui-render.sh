#!/usr/bin/env bash
# check-ui-render.sh —— 把真实窗口渲成 PNG，证明 XAML 在运行时能解析、且不是白屏。
#
# 为什么需要它：XAML 里的令牌类型（Thickness / BoxShadows / x:Double）编译期只检查语法，
# "到底能不能解析、排出来是什么样"只有跑起来才知道。这台机器上跑 GUI 会弹窗，
# 所以用 Avalonia.Headless + Skia 离屏渲染——不弹窗、不开桌面会话，产出 PNG 供人眼评审。
#
# 断言（由 tests/FileSync.Ui.Render 自己打印 PASS/FAIL，本脚本判退出码、PASS 下限与产物数）：
#   * 空白对照窗口明显小于阈值（证明"体积阈值"有分辨力，而不是随便就能过）
#   * 每一页都能渲染出 1180×760 的帧，且体积超过阈值
#   * 三套强调色都能把语义槽换掉（换色前后 PrimaryBrush 不是同一个对象）
#   * 侧栏每段可见文字与最近一层实色底的对比度 ≥ 4.5:1（浅色/深色各一条）
#   * 差异面板 5000 行只建视口内的节点（虚拟化没生效就会红：数字会跳到 5000）
#   * 连接中 / 概览 / 文件夹 / 冲突 / 设备 / 活动 / 设置 / 文件 / 差异 / 计划（浅色+深色）+ 空白对照
#     + 第二强调色，共 14 张产物齐全
#
# 不覆盖：像素级视觉回归（没有基线图对比）。这一层靠人眼看 out/ui-render/*.png。
set -u
. "$(dirname "$0")/lib.sh"

printf '== check-ui-render ==\n'

export TMP="${TMP:-$ROOT/out/tmp}"
export TEMP="$TMP"
mkdir -p "$TMP" "$ROOT/out" 2>/dev/null || true
cd "$ROOT" || exit 1

# 交给 dotnet 的必须是**相对路径**：run-all 带 MSYS_NO_PATHCONV=1，POSIX 绝对路径
# 会被 MSBuild 当成未知开关（MSB1001，见 docs/门禁说明.md §4.2）。脚本已 cd 到 $ROOT。
PROJ="tests/FileSync.Ui.Render/FileSync.Ui.Render.csproj"
OUT="$ROOT/out/ui-render"

# 实测 42 条；PGN 齐全不代表断言没被删，退出码为 0 也不代表某一页没被跳过。
MIN_RENDER_PASS=40

# 原生程序不认 POSIX 路径（本脚本可能带着 MSYS_NO_PATHCONV=1 运行）：
# 用参数展开转成 Windows 形态，不用 sed（反斜杠在 sed 里是双重转义）。
to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
    printf '%s' "${p//\//\\}"
  else
    printf '%s' "$p"
  fi
}

BUILD_LOG="$ROOT/out/ui-render-build.log"
if dotnet build "$PROJ" -v m > "$BUILD_LOG" 2>&1; then
  WARN="$(grep -cE 'warning [A-Z]+[0-9]+' "$BUILD_LOG" || true)"
  if [ "$WARN" -eq 0 ]; then
    ok "渲染工程构建（0 警告）"
  else
    bad "渲染工程构建有 $WARN 条警告" "$(grep -E 'warning [A-Z]+[0-9]+' "$BUILD_LOG" | head -2 | tr '\n' ' ')"
  fi
else
  bad "渲染工程构建失败" "$(grep -E 'error [A-Z]+[0-9]+' "$BUILD_LOG" | head -2 | tr '\n' ' ')"
  MIN_CHECKS=2
  summary
fi

RUN_LOG="$ROOT/out/ui-render-run.log"
if dotnet run --no-build --project "$PROJ" -- "$(to_win "$OUT")" > "$RUN_LOG" 2>&1; then
  PASSED="$(grep -c '^PASS' "$RUN_LOG" || true)"
  if [ "$PASSED" -ge "$MIN_RENDER_PASS" ]; then
    ok "离屏渲染 $PASSED 项断言通过"
  else
    bad "离屏渲染断言不足：$PASSED < $MIN_RENDER_PASS" "$(grep '^FAIL' "$RUN_LOG" | head -3 | tr '\n' ' ')"
  fi
else
  bad "离屏渲染断言失败" "$(grep '^FAIL' "$RUN_LOG" | head -3 | tr '\n' ' ')"
fi

# 产物清单：少一张就说明某一页没渲出来（例如某个 DataTemplate 崩了）。
EXPECTED="shell-overview-light-blue shell-overview-light-green shell-overview-dark-violet
shell-conflicts-light-blue shell-peers-light-blue
shell-activity-light-blue shell-settings-light-blue shell-plan-light-blue shell-plan-dark-violet
page-files-light-blue page-files-preview-light-blue page-files-diff-light-blue page-files-detail-dark-violet
shell-connecting-light"
MISSING=""
for name in $EXPECTED; do
  [ -s "$OUT/$name.png" ] || MISSING="$MISSING $name"
done

if [ -z "$MISSING" ]; then
  ok "14 张截图产物齐全（$OUT）"
else
  bad "截图产物缺失" "$MISSING"
fi

MIN_CHECKS=3
summary
