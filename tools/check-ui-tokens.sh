#!/usr/bin/env bash
# check-ui-tokens.sh —— 颜色只允许出现在 Styles.axaml 的调色板里（开发文档 §1.5 第 11 条）。
#
# 为什么不是"全仓 0 个色值"：调色板本身必须定义色值，否则这条规则只能靠 Arc 主题，
# 而 Arc 的语义色不覆盖侧栏这种深色面。把规则收敛成"**视图不得直接写色值**"，
# 既保住单一来源（一个颜色只有一个定义），又不会把合法的调色板判成故障。
#
# 覆盖：src/FileSync.Ui/**/*.axaml 的十六进制字面量。
# 不覆盖：C# 代码里的 Color.Parse、运行期主题切换、Arc 控件自身的默认色。
#
# 负向对照（已做）：在 Views/OverviewView.axaml 临时插入 Foreground="#FF0000" → 本脚本 exit 1。
set -u
. "$(dirname "$0")/lib.sh"

printf '== check-ui-tokens ==\n'

UI_DIR="$ROOT/src/FileSync.Ui"
PALETTE="$UI_DIR/Styles.axaml"

if [ ! -f "$PALETTE" ]; then
  bad "调色板 Styles.axaml 不存在" "$PALETTE"
  MIN_CHECKS=2
  summary
fi

# 视图里不得出现十六进制色值（Styles.axaml 除外）。
HITS="$(grep -rnE '#[0-9A-Fa-f]{3,8}' --include='*.axaml' "$UI_DIR" 2>/dev/null \
        | grep -v '/Styles.axaml:' || true)"
HIT_COUNT="$(printf '%s' "$HITS" | grep -c . || true)"

if [ "$HIT_COUNT" -eq 0 ]; then
  ok "视图层 0 处硬编码色值"
else
  bad "视图层出现 $HIT_COUNT 处硬编码色值" "$(printf '%s' "$HITS" | head -3 | tr '\n' ' ')"
fi

# 调色板必须真有内容：把它清空后"0 处硬编码"同样成立，所以要单独钉住下限。
BRUSH_COUNT="$(grep -c 'SolidColorBrush' "$PALETTE" 2>/dev/null || echo 0)"
if [ "$BRUSH_COUNT" -ge 8 ]; then
  ok "调色板包含 $BRUSH_COUNT 个画刷定义"
else
  bad "调色板只有 $BRUSH_COUNT 个画刷（下限 8）" "调色板被掏空时这条会拦住"
fi

# 反向检查：视图必须真的在用令牌，否则它可能整块被注释掉了。
USAGE="$(grep -rc 'DynamicResource' --include='*.axaml' "$UI_DIR" 2>/dev/null | awk -F: '{s+=$2} END {print s+0}')"
if [ "$USAGE" -ge 10 ]; then
  ok "视图引用 DynamicResource $USAGE 次"
else
  bad "视图只引用 DynamicResource $USAGE 次（下限 10）" "令牌没被使用等于没有令牌"
fi

MIN_CHECKS=3
summary
