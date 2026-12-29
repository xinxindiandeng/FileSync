# FSync · 文件同步

以 **Native AOT 为第一约束**、无中心、双向、块级增量的文件同步系统。
多台设备之间对一个或多个本地文件夹持续同步；进程以单文件分发，无运行时依赖。

> 设计目标、架构决策（ADR）与里程碑见 [docs/架构开发文档.md](docs/架构开发文档.md)。

## 特性

- **无中心**：设备间直连（TLS + 证书固定），没有中继服务器。
- **块级增量**：内容定义分块（FastCDC），只传改动块，局部修改不再整文件重传。
- **双向同步**：版本向量判新旧，冲突双保留，按确定性命名留证据，可裁定。
- **安全删除**：删除写墓碑传播，删除过半会被保护拦住；被删内容先进版本库。
- **Windows 原生扫描**：USN Journal 增量 + 文件系统监听，百万级文件不靠反复全量遍历。
- **Native AOT**：单个 exe，冷启动毫秒级；Windows x64 首发。
- **桌面 UI**：Avalonia 双进程（UI + daemon），经命名管道 IPC 取数。

## 界面

截图由离屏渲染门禁产出（`tests/FileSync.Ui.Render`，Avalonia.Headless + Skia，与运行时同一套 XAML），
三套主题 × 三套强调色，浅/深双色：

| 概览（浅色） | 概览（深色） |
|---|---|
| ![概览·浅色](docs/screenshots/shell-overview-light-blue.png) | ![概览·深色](docs/screenshots/shell-overview-dark-violet.png) |

| 同步与文件 | 冲突 |
|---|---|
| ![同步与文件](docs/screenshots/page-files-light-blue.png) | ![冲突](docs/screenshots/shell-conflicts-light-blue.png) |

| 设备 | 同步计划 |
|---|---|
| ![设备](docs/screenshots/shell-peers-light-blue.png) | ![同步计划](docs/screenshots/shell-plan-light-blue.png) |

| 活动 | 设置 |
|---|---|
| ![活动](docs/screenshots/shell-activity-light-blue.png) | ![设置](docs/screenshots/shell-settings-light-blue.png) |

## 仓库结构

```
src/
  FileSync.Core        值对象、CDC、路径防护、冲突裁决、错误与重试
  FileSync.Protocol    帧编解码、消息目录、能力协商
  FileSync.Storage     SQLite 索引、原子落盘、版本库、Journal、失败表
  FileSync.Scanner     USN / FSW 扫描与变更去抖
  FileSync.Transport   TLS 连接、块流水线、信用窗口、限速
  FileSync.Engine      同步编排、传输/删除/冲突执行、需求计算
  FileSync.Ipc         IPC 契约（DTO + NDJSON）
  FileSync.Host        daemon：组合根、IPC 服务、崩溃兜底、自检
  FileSync.Ui.Core     呈现层 ViewModel（不依赖同步域）
  FileSync.Ui          Avalonia 桌面端
tests/                 各层断言、端到端与故障注入、离屏渲染门禁
tools/                 AOT 发布脚本、静态/端到端门禁
docs/                  架构、开发、UI、规范、审计文档
```

## 环境要求

- Windows 10/11 x64
- .NET SDK **11.0.100**（见 `global.json`）
- PowerShell 7（门禁与发布脚本）
- AOT 发布另需：Visual Studio 2022 的 MSVC 工具链 + Windows SDK（或设置 `VCVARS64` 指向 `vcvars64.bat`）

## 构建

```powershell
dotnet build FSync.slnx
```

## 测试与门禁

```powershell
# 静态门禁（依赖边 / 禁用 API / UI 令牌 / 异常清单等）
pwsh tools/gates/gate.ps1 all

# 各层断言（逐个项目运行）
dotnet run --project tests/FileSync.Core.Tests
dotnet run --project tests/FileSync.Protocol.Tests
dotnet run --project tests/FileSync.Scanner.Tests
dotnet run --project tests/FileSync.Storage.Tests
dotnet run --project tests/FileSync.Transport.Tests
dotnet run --project tests/FileSync.Engine.Tests
dotnet run --project tests/FileSync.Integration.Tests
dotnet run --project tests/FileSync.MultiInstance.Tests
dotnet run --project tests/FileSync.AutoSync.Tests
dotnet run --project tests/FileSync.FaultInjection
dotnet run --project tests/FileSync.FullChain.Tests
dotnet run --project tests/FileSync.Ui.Core.SelfCheck
dotnet run --project tests/FileSync.Ui.Render

# daemon 自检
dotnet src/FileSync.Host/bin/Debug/net11.0/FileSync.Host.dll --selftest
```

装有 Git Bash 时，可用一条命令跑完全部构建、断言、静态门禁与端到端场景：

```bash
bash tools/run-all.sh --fast   # 跳过 AOT 发布
bash tools/run-all.sh          # 全量（含 AOT）
```

产物与构建缓存（`out/`、各项目 `bin/` 与 `obj/`）都是可再生的，可整体清理：

```bash
bash tools/clean.sh         # 只列体积，不删除
bash tools/clean.sh --yes   # 删除；下次构建/门禁会重新生成
```

## AOT 发布

```powershell
pwsh tools/publish.ps1
```

产物在 `out/aot-host`（daemon）与 `out/aot-ui`（桌面端 + 同源 daemon）。

旧版本地脚本 `pwsh tools/publish.ps1` 只编 Windows；脚本会先停掉占用进程、清空输出目录，并保证两端来自同一次构建。产物在 `out/aot-host`（daemon）与 `out/aot-ui`（桌面端 + 同源 daemon）。

发布版本由 GitHub Actions 生成：推送 `v*` 标签触发 `Release` 工作流（`.github/workflows/release.yml`），矩阵在各自 runner 上编译三平台 Native AOT 产物（AOT 不能跨 OS 编译）并跑 `--selftest` 冒烟，全部通过后创建 GitHub Release：

| 平台 | 资产 |
|---|---|
| windows-latest → `win-x64` | `fsync-host-windows-x64.zip`、`fsync-desktop-windows-x64.zip` |
| ubuntu-latest → `linux-x64` | `fsync-host-linux-x64.zip`、`fsync-desktop-linux-x64.zip` |
| macos-latest → `osx-arm64` | `fsync-host-macos-arm64.zip`、`fsync-desktop-macos-arm64.zip` |

另附 `SHA256SUMS.txt` 与三份 `selftest-<平台>.log`。`workflow_dispatch` 只产 artifact，不建 Release。

## 文档

| 文档 | 内容 |
|---|---|
| [架构开发文档](docs/架构开发文档.md) | 目标、约束、架构、数据模型、协议、ADR |
| [开发文档](docs/开发文档.md) | 五层与模块级接口设计 |
| [UI 设计文档](docs/UI设计文档.md) | 双进程、六页、五态机、设计令牌 |
| [开发编程规范](docs/开发编程规范.md) | 编码与评审规则 |
| [门禁说明](docs/门禁说明.md) | 每道门禁的断言与诚实边界 |
| [项目进度审计](docs/项目进度审计.md) | 逐轮改动、实测数据与遗留问题 |
| [代码质量审计](docs/代码质量审计.md) | 分阶段质量审计与门禁演化 |
| [架构评审意见](docs/架构评审意见.md) | 外部评审结论与取舍 |
| [AOT 架构差异预研](docs/AOT架构差异预研.md) | AOT 约束下的取舍 |

## 许可

暂未附带开源许可证。对外发布前请先确定并添加 `LICENSE`。
