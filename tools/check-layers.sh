#!/usr/bin/env bash
# check-layers.sh —— 断言 fsproj 依赖图只出现允许的边（规范 L1-01~03、开发文档 §1.3）。
#
# 覆盖：ProjectReference 的**方向**与**目标是否存在**。
# 不覆盖：运行期通过反射/DI 容器建立的依赖（本项目没有 DI 容器，故可忽略；
#         若将来引入，必须补一条"组合根注册清单 → 依赖图"的断言）。
#
# 负向对照（已做过，见 docs/门禁说明.md）：
#   放一个 src/_probe/Bad.csproj 引用 Storage（Core 的禁止边）→ 本脚本 exit 1。
set -u
. "$(dirname "$0")/lib.sh"

declare -A ALLOW
ALLOW[FileSync.Core]=""
ALLOW[FileSync.Protocol]="FileSync.Core"
ALLOW[FileSync.Storage]="FileSync.Core"
ALLOW[FileSync.Scanner]="FileSync.Core"
ALLOW[FileSync.Transport]="FileSync.Protocol FileSync.Core"
ALLOW[FileSync.Engine]="FileSync.Storage FileSync.Scanner FileSync.Transport FileSync.Core"
ALLOW[FileSync.Ipc]=""
ALLOW[FileSync.Host]="FileSync.Engine FileSync.Storage FileSync.Scanner FileSync.Transport FileSync.Protocol FileSync.Core FileSync.Ipc"
ALLOW[FileSync.Ui.Core]="FileSync.Ipc"
ALLOW[FileSync.Ui]="FileSync.Ui.Core FileSync.Ipc"

printf '== check-layers ==\n'

for csproj in "$ROOT"/src/*/*.csproj; do
  [ -f "$csproj" ] || continue
  proj="$(basename "$csproj" .csproj)"

  if [ -z "${ALLOW[$proj]+x}" ]; then
    bad "$proj: 未在允许表中声明" "新增项目必须先在这里登记依赖白名单"
    continue
  fi

  refs="$(grep -o 'ProjectReference[[:space:]]*Include="[^"]*"' "$csproj" 2>/dev/null \
          | tr -d '\r' \
          | sed -e 's/.*Include="//' -e 's/"$//')"

  if [ -z "$refs" ]; then
    ok "$proj: 无项目引用"
    continue
  fi

  for refpath in $refs; do
    ref="$(basename "$refpath" .csproj)"
    if [ ! -f "$ROOT/src/$ref/$ref.csproj" ]; then
      bad "$proj -> $ref: 目标项目不存在" "路径 $refpath"
      continue
    fi
    case " ${ALLOW[$proj]} " in
      *" $ref "*) ok "$proj -> $ref" ;;
      *) bad "$proj -> $ref: 禁止的依赖边" "允许：${ALLOW[$proj]:-（无）}" ;;
    esac
  done
done

# 测试项目只允许引用"被测层"，不允许引用 Host/UI（否则测试会拉进进程与窗口）。
for csproj in "$ROOT"/tests/*/*.csproj; do
  [ -f "$csproj" ] || continue
  tproj="$(basename "$csproj" .csproj)"
  refs="$(grep -o 'ProjectReference[[:space:]]*Include="[^"]*"' "$csproj" 2>/dev/null \
          | tr -d '\r' | sed -e 's/.*Include="//' -e 's/"$//')"
  for refpath in $refs; do
    ref="$(basename "$refpath" .csproj)"
    case "$ref" in
      FileSync.Host|FileSync.Ui)
        bad "$tproj -> $ref: 测试不得引用进程/界面项目" "";
        ;;
      *) ok "$tproj -> $ref" ;;
    esac
  done
done

MIN_CHECKS=10
summary
