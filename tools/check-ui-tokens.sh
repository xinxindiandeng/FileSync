#!/usr/bin/env bash
# check-ui-tokens.sh —— 视图层不得自带"外观常量"（开发文档 §1.5 第 11 条）。
#
# 为什么不是"全仓 0 个色值"：调色板本身必须定义色值，否则这条规则只能靠主题包，
# 而语义色不覆盖侧栏这种深色面。把规则收敛成"**视图不得直接写外观常量**"，
# 既保住单一来源（一个颜色/一个字号只有一个定义），又不会把合法的调色板判成故障。
#
# 覆盖：src/FileSync.Ui/Views/**/*.axaml
# 不覆盖：C# 里的 Color.Parse、运行期主题切换、Arc 控件自身的默认值。
#
# 七条断言（每条都做过负向对照，见 docs/门禁说明.md）：
#   1. 视图无十六进制色值
#   2. 视图无字号 / 圆角 / 字体族字面量（必须走 Styles.axaml 的阶梯与类）
#   3. 视图无裸尺寸（Width/Height/MinWidth/MinHeight/MaxWidth/MaxHeight 的数字）
#   4. 视图间距只允许阶梯值 0/4/8/12/16/24/32（UI 设计文档 §7.3）
#   5. 三套强调色 × 六个语义槽 × 两种主题全部定义
#   6. 调色板里没有"多出来的" Accent* 键（反向检查，防止改名后残留）
#   7. 视图必须真的在用令牌
set -u
. "$(dirname "$0")/lib.sh"

printf '== check-ui-tokens ==\n'

UI_DIR="$ROOT/src/FileSync.Ui"
VIEWS="$UI_DIR/Views"
PALETTE="$UI_DIR/Styles.axaml"
OPTIONS="$ROOT/src/FileSync.Ui.Core/ViewModels/AppearanceOptions.cs"
APPLICATOR="$UI_DIR/Appearance/AccentApplicator.cs"

if [ ! -f "$PALETTE" ] || [ ! -d "$VIEWS" ]; then
  bad "调色板或视图目录不存在" "$PALETTE"
  MIN_CHECKS=2
  summary
fi

# ── 1. 色值 ──────────────────────────────────────────────────────────────────
HITS="$(grep -rnE '#[0-9A-Fa-f]{3,8}' --include='*.axaml' "$VIEWS" 2>/dev/null || true)"
HIT_COUNT="$(printf '%s' "$HITS" | grep -c . || true)"
if [ "$HIT_COUNT" -eq 0 ]; then
  ok "视图层 0 处硬编码色值"
else
  bad "视图层出现 $HIT_COUNT 处硬编码色值" "$(printf '%s' "$HITS" | head -3 | tr '\n' ' ')"
fi

# ── 2. 字号 / 圆角 / 字体族 ──────────────────────────────────────────────────
# 只放行 {DynamicResource ...} / 空值；任何字面量都红（含 FontFamily="Consolas"）。
TYPE_HITS="$(grep -rnE '(^|[[:space:]])(FontSize|CornerRadius|FontFamily|RadiusX|RadiusY)="[^"{]' \
  --include='*.axaml' "$VIEWS" 2>/dev/null || true)"
TYPE_COUNT="$(printf '%s' "$TYPE_HITS" | grep -c . || true)"
if [ "$TYPE_COUNT" -eq 0 ]; then
  ok "视图层 0 处字号/圆角/字体族字面量"
else
  bad "视图层出现 $TYPE_COUNT 处字号/圆角/字体族字面量" "$(printf '%s' "$TYPE_HITS" | head -3 | tr '\n' ' ')"
fi

# ── 3. 裸尺寸 ────────────────────────────────────────────────────────────────
# 只匹配"属性名前面是空白或行首"的形态：d:DesignWidth 是设计器用的，不算。
SIZE_HITS="$(grep -rnE '(^|[[:space:]])(Width|Height|MinWidth|MinHeight|MaxWidth|MaxHeight)="[0-9]' \
  --include='*.axaml' "$VIEWS" 2>/dev/null || true)"
SIZE_COUNT="$(printf '%s' "$SIZE_HITS" | grep -c . || true)"
if [ "$SIZE_COUNT" -eq 0 ]; then
  ok "视图层 0 处裸尺寸（一律走 DynamicResource）"
else
  bad "视图层出现 $SIZE_COUNT 处裸尺寸" "$(printf '%s' "$SIZE_HITS" | head -3 | tr '\n' ' ')"
fi

# ── 4. 间距阶梯 ──────────────────────────────────────────────────────────────
OFF_LADDER="$(grep -rhoE '(Spacing|Margin|Padding|RowSpacing|ColumnSpacing)="[0-9][0-9,]*"' \
  --include='*.axaml' "$VIEWS" 2>/dev/null \
  | grep -oE '"[0-9][0-9,]*"' | tr -d '"' | tr ',' '\n' \
  | grep -vxE '0|4|8|12|16|24|32' | sort -u || true)"
if [ -z "$OFF_LADDER" ]; then
  ok "视图间距全部落在 0/4/8/12/16/24/32 阶梯上"
else
  bad "视图间距出现阶梯外的值" "$(printf '%s' "$OFF_LADDER" | tr '\n' ' ')"
fi

# ── 5. 强调色覆盖 ────────────────────────────────────────────────────────────
# 期望集合从两处代码解析，不在脚本里抄一份：
#   颜色列表 ← AppearanceOptions.Accents（产品里唯一的色名清单）
#   槽位后缀 ← AccentApplicator.Slots（产品里唯一的"槽 → 调色板键"映射）
# 这一点是踩过的坑：槽叫 PrimaryBorderBrush、调色板键叫 AccentBlueBorderBrush，
# 用"槽名加前缀"拼接就会漏掉，且只在运行时表现为"强调色没生效"。
ACCENTS="$(sed -n '/IReadOnlyList<FilterOption> Accents =/,/];/p' "$OPTIONS" 2>/dev/null \
  | grep -oE 'new\("[a-z]+"' | sed -e 's/new("//' -e 's/"$//' || true)"
SUFFIXES="$(grep -oE ', "[A-Za-z]+Brush"\)' "$APPLICATOR" 2>/dev/null \
  | sed -e 's/, "//' -e 's/")$//' || true)"

if [ -z "$ACCENTS" ] || [ -z "$SUFFIXES" ]; then
  bad "解析不到强调色清单或槽位映射" "ACCENTS=[$(printf '%s' "$ACCENTS" | tr '\n' ' ')] SUFFIXES=[$(printf '%s' "$SUFFIXES" | tr '\n' ' ')]"
  ACCENTS=""
  SUFFIXES=""
fi

MISSING=""
EXPECTED=0
for accent in $ACCENTS; do
  cap="${accent^}"
  for suffix in $SUFFIXES; do
    EXPECTED=$((EXPECTED + 1))
    key="Accent${cap}${suffix}"
    # 浅色 + 深色各一份，所以期望出现 2 次。
    n="$(grep -c "\"$key\"" "$PALETTE" 2>/dev/null || true)"
    if [ "$n" -ne 2 ]; then
      MISSING="$MISSING $key($n)"
    fi
  done
done

if [ -n "$SUFFIXES" ] && [ -z "$MISSING" ]; then
  ok "强调色 $EXPECTED 个键 × 2 主题全部定义"
else
  bad "强调色调色板不完整（期望每键 2 份）" "$MISSING"
fi

# ── 6. 反向：没有多余的 Accent* 键 ──────────────────────────────────────────
EXTRA=""
KEYS="$(grep -oE 'x:Key="Accent[A-Za-z]+Brush"' "$PALETTE" 2>/dev/null \
  | sed -e 's/x:Key="//' -e 's/"$//' | sort -u || true)"
for key in $KEYS; do
  rest=""
  for accent in $ACCENTS; do
    case "$key" in
      "Accent${accent^}"*) rest="${key#Accent${accent^}}"; break ;;
    esac
  done
  if [ -z "$rest" ]; then
    EXTRA="$EXTRA $key"
    continue
  fi

  known=0
  for suffix in $SUFFIXES; do
    [ "$rest" = "$suffix" ] && known=1
  done
  [ "$known" -eq 0 ] && EXTRA="$EXTRA $key"
done

if [ -z "$EXTRA" ]; then
  ok "调色板无多余 Accent* 键"
else
  bad "调色板存在无人使用的 Accent* 键" "$EXTRA"
fi

# ── 7. 令牌真的被使用 ────────────────────────────────────────────────────────
USAGE="$(grep -rc 'DynamicResource' --include='*.axaml' "$VIEWS" 2>/dev/null | awk -F: '{s+=$2} END {print s+0}')"
if [ "$USAGE" -ge 32 ]; then
  ok "视图引用 DynamicResource $USAGE 次"
else
  bad "视图只引用 DynamicResource $USAGE 次（下限 32）" "令牌没被使用等于没有令牌"
fi

MIN_CHECKS=7
summary
