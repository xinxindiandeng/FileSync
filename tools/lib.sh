#!/usr/bin/env bash
# 门禁脚本公共部分。被 source，不单独执行。
#
# 为什么需要 PATH 自愈：本机 Git Bash 的 PATH 里常常没有 /usr/bin，
# 于是 sed/awk/basename/dirname 全部消失，而 git 还在 —— 很容易被误判成"脚本坏了"。
# 这段只用 shell 内建，自己是安全的。
#
# ⚠ 顺序很关键：C:\Windows\System32 里有 **bash.exe，那是 WSL 的垫片**。
# 只要 System32 排在 /usr/bin 前面，嵌套的 `bash xxx.sh` 就会被送去 WSL，
# 表现为沙箱报 "wsl.exe 被拦截" + 乱码输出（真实原因与 WSL 无关）。
# 所以这里不是"补齐 /usr/bin"，而是"把 /usr/bin 提到最前"。
case "$PATH" in
  /usr/bin:*) : ;;
  *) export PATH="/usr/bin:/bin:$PATH" ;;
esac
case ":$PATH:" in
  *":/c/Windows/System32:"*) : ;;
  *) export PATH="$PATH:/c/Windows/System32:/c/Windows" ;;
esac

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHECKS=0
FAILED=0

ok() {
  CHECKS=$((CHECKS + 1))
  printf '  ok    %s\n' "$1"
}

bad() {
  CHECKS=$((CHECKS + 1))
  FAILED=$((FAILED + 1))
  printf '  FAIL  %s\n' "$1"
  if [ -n "${2:-}" ]; then
    printf '        实得：%s\n' "$2"
  fi
}

# 结论行必须纯 ASCII：跨进程/跨代码页时中文会被毁，grep 就失配。
# MIN_CHECKS 是"探针跑过了"的下限，防止脚本骨架被改坏后 0 检查也能通过。
#
# 工作区回收：门禁脚本用 CLEAN_ON_PASS=1 + CLEAN_TARGET=<目录> 显式开启。
# 只在 PASS 时删除，FAIL 保留现场供排查。默认不动任何目录。
summary() {
  printf 'checks=%d failed=%d\n' "$CHECKS" "$FAILED"
  local min="${MIN_CHECKS:-1}"
  if [ "$FAILED" -eq 0 ] && [ "$CHECKS" -ge "$min" ]; then
    if [ "${CLEAN_ON_PASS:-0}" = "1" ] && [ -n "${CLEAN_TARGET:-}" ]; then
      rm -rf "$CLEAN_TARGET"
    fi
    printf 'RESULT=PASS\n'
    exit 0
  fi
  if [ "$CHECKS" -lt "$min" ]; then
    printf 'RESULT=FAIL (checks=%d < MIN_CHECKS=%d)\n' "$CHECKS" "$min"
  else
    printf 'RESULT=FAIL\n'
  fi
  exit 1
}
