#!/usr/bin/env bash
# check-index.sh —— 端到端断言"磁盘 → 索引库"这条通路（ENGN-M09 / STOR-M01-F4 / STOR-M10 / STOR-M11）。
#
# 它测的是**行为**，不是语法：
#   1. 首扫必须新增"文件数 + 目录数"条；
#   2. 进程重启后重扫必须 0 新增、全部 Unchanged（id 复用与快速跳过都生效）；
#   3. 改一个文件必须只更新 1 条；改名必须判为"移动"而不是"删除 + 新增"；
#   4. 库文件必须真的落盘（DemoData 时代这条根本没得测）；
#   5. **两个文件夹里同名的文件必须各自成行，且各自只数自己**（ADR-016 的可观测结果）。
#
# 负向对照（已做，见 docs/门禁说明.md）：
#   EXPECT_ADDED_OVERRIDE=5 跑本脚本 → 第 4 项 FAIL（证明断言真在比较，而不是恒真）。
#
# 不覆盖：并发扫描（单写连接下不存在）、权限拒绝目录（需要造 ACL，见 SCAN 自检）、
#         块哈希与 journal（ENGN-M04 未实现）。
set -u
. "$(dirname "$0")/lib.sh"

if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

printf '== check-index ==\n'

# 产物路径用**相对路径**：MSYS_NO_PATHCONV=1 下 POSIX 绝对路径会被 dotnet 当成开关
# （报 "dotnet-/g/..."），run-all 里踩过同一个坑。
DLL_REL="src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll"
if [ ! -f "$ROOT/$DLL_REL" ]; then
  bad "Host 产物存在" "$DLL_REL（先 dotnet build）"
  MIN_CHECKS=1
  summary
fi

# 每次跑用全新的唯一目录；PASS 后只回收本次目录（单目录、文件数有限，不撞"批量删除"护栏）。
WORK="$ROOT/out/gate-index/run-$(date +%Y%m%d-%H%M%S)-$$"
CLEAN_ON_PASS=1
CLEAN_TARGET="$WORK"
TREE="$WORK/tree"
mkdir -p "$TREE/sub" "$TREE/empty" || {
  bad "建立临时目录" "$WORK"
  MIN_CHECKS=1
  summary
}

# ⚠ 必须把 POSIX 路径转成 Windows 路径再交给 dotnet：
# run-all 会设 MSYS_NO_PATHCONV=1（否则 cl.exe 的 /nologo 会被改写），
# 于是 `/g/repo/out/...` 会原样传给 daemon，Directory.Exists 直接返回 false。
# 转换用 bash 参数展开，不用 sed —— 两份不同的转义写法迟早漂移（见工作区记忆）。
to_win() {
  local p="$1"
  if [[ "$p" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    p="${BASH_REMATCH[1]^^}:\\${BASH_REMATCH[2]}"
  fi
  printf '%s' "${p//\//\\}"
}

WIN_TREE="$(to_win "$TREE")"
WIN_DB="$(to_win "$WORK/index.db")"

printf 'alpha' > "$TREE/a.txt"
printf 'beta-beta' > "$TREE/b.txt"
printf 'nested' > "$TREE/sub/c.txt"

DB="$WORK/index.db"
scan() { (cd "$ROOT" && dotnet "$DLL_REL" --scan "$WIN_TREE" --db "$WIN_DB" --json 2>/dev/null); }

# 字段提取：JSON 是单行、键唯一。注意不能按子串匹配 —— "indexFiles" 里含 "Files"，
# 所以模式里必须带上键两侧的引号。
field() {
  printf '%s' "$1" | sed -n "s/.*\"$2\":\(-*[0-9][0-9]*\).*/\1/p"
}

first="$(scan)"
if [ -z "$first" ]; then
  bad "首扫产出 JSON" "命令没有输出"
  MIN_CHECKS=1
  summary
fi

files="$(field "$first" files)"
dirs="$(field "$first" directories)"
root1="$(field "$first" root)"
expected=$((files + dirs))

if [ "$(field "$first" added)" = "$expected" ]; then
  ok "首扫新增 = 文件 $files + 目录 $dirs"
else
  bad "首扫新增应等于 $expected" "实得 $(field "$first" added)｜$first"
fi

if [ "$(field "$first" unchanged)" = "0" ] && [ "$(field "$first" updated)" = "0" ]; then
  ok "首扫没有任何 Unchanged/Updated"
else
  bad "首扫不该出现未变或更新" "$first"
fi

if [ -s "$DB" ]; then
  ok "索引库已落盘（$(wc -c < "$DB" | tr -d ' ') 字节）"
else
  bad "索引库文件为空" "$DB"
fi

# ---- 重扫：进程已退出、库还在 ----
second="$(scan)"
override="${EXPECT_ADDED_OVERRIDE:-0}"

if [ "$(field "$second" added)" = "$override" ]; then
  ok "重扫新增 = $override（id 复用生效）"
else
  bad "重扫新增应为 $override" "实得 $(field "$second" added)｜$second"
fi

if [ "$(field "$second" unchanged)" = "$expected" ]; then
  ok "重扫 $expected 条全部 Unchanged（快速跳过生效）"
else
  bad "重扫未变数应为 $expected" "实得 $(field "$second" unchanged)｜$second"
fi

if [ "$(field "$second" root)" = "$root1" ] && [ "$root1" != "" ]; then
  ok "根条目 id 跨进程稳定（$root1）"
else
  bad "根条目 id 不稳定" "首扫 $root1 → 重扫 $(field "$second" root)"
fi

# ---- 改一个文件 ----
printf 'alpha-changed' > "$TREE/a.txt"
third="$(scan)"
if [ "$(field "$third" updated)" = "1" ] && [ "$(field "$third" added)" = "0" ]; then
  ok "改 1 个文件 → 更新 1、新增 0"
else
  bad "改 1 个文件应只更新 1 条" "$third"
fi

# ---- 改名：FileId 命中应判为移动 ----
mv "$TREE/b.txt" "$TREE/b-renamed.txt"
fourth="$(scan)"
if [ "$(field "$fourth" moved)" = "1" ] && [ "$(field "$fourth" added)" = "0" ]; then
  ok "改名 → 判为移动、未计为新增"
else
  bad "改名应判为移动 1 条" "$fourth"
fi

# ---- 多文件夹：同名文件各自成行，统计只算自己（STOR-M11 / ADR-016）----
# 这一段用**配置驱动**的第二个库（cfg/index.db），与上面的离线库完全隔离：
# 上面验证的是"单目录能不能正确落库"，这里验证"两个目录能不能互不干扰"。
TREE2="$WORK/tree2"
mkdir -p "$TREE2"
printf 'zz' > "$TREE2/a.txt"   # 与 tree/a.txt 同名，但大小和内容都不同
WIN_TREE2="$(to_win "$TREE2")"
WIN_CFG="$(to_win "$WORK/cfg/fsync.json")"

scan_cfg() { (cd "$ROOT" && dotnet "$DLL_REL" --scan "$1" --config "$WIN_CFG" --json 2>/dev/null); }

one="$(scan_cfg "$WIN_TREE")"
two="$(scan_cfg "$WIN_TREE2")"
listing="$(cd "$ROOT" && dotnet "$DLL_REL" --folders --config "$WIN_CFG" --json 2>/dev/null)"

# tree 现在有 3 个文件（a.txt 已改、b.txt 改名为 b-renamed、sub/c.txt），共 28 字节。
# EXPECT_FOLDER_FILES_OVERRIDE 是这一项的反证开关（见 docs/门禁说明.md 第 10 条）。
expect_tree="${EXPECT_FOLDER_FILES_OVERRIDE:-3}"
if [ "$(field "$one" folderFiles)" = "$expect_tree" ] && [ "$(field "$two" folderFiles)" = "1" ]; then
  ok "两个文件夹各自只数自己的文件（$expect_tree / 1）"
else
  bad "按文件夹统计不独立" "tree=$(field "$one" folderFiles)｜tree2=$(field "$two" folderFiles)"
fi

if [ "$(field "$two" folderBytes)" = "2" ] && [ "$(field "$two" indexFiles)" = "4" ]; then
  ok "同名 a.txt 落成另一行（本文件夹 2 字节，全库 4 个文件）"
else
  bad "同名文件应各自成行" "$two"
fi

# 顶层 count/files 在 JSON 里排在最前，而每个文件夹也各有一个 "files"：
# 用贪心 sed 会取到**最后**一个（也就是某个文件夹的），所以这里用 grep 取第一次出现。
top_count="$(printf '%s' "$listing" | grep -o '"count":[0-9]*' | head -1 | sed 's/.*://')"
top_files="$(printf '%s' "$listing" | grep -o '"files":[0-9]*' | head -1 | sed 's/.*://')"
if [ "$top_count" = "2" ] && [ "$top_files" = "4" ]; then
  ok "同步根合计 = 各文件夹之和（2 个 / 4 文件）"
else
  bad "合计应等于各文件夹之和" "count=$top_count files=$top_files｜$listing"
fi

# 重扫 tree2 不该动 tree 的数字（这也是"作用域写在行上"的直接后果）。
three="$(scan_cfg "$WIN_TREE2")"
if [ "$(field "$three" added)" = "0" ] && [ "$(field "$three" unchanged)" = "1" ] \
   && [ "$(field "$three" folderFiles)" = "1" ]; then
  ok "重扫 tree2：0 新增、1 未变，tree 的数字没被带走"
else
  bad "重扫 tree2 影响到了别的文件夹" "$three"
fi

MIN_CHECKS=12
summary
