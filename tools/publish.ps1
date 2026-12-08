#Requires -Version 7.0
<#
.SYNOPSIS
    发布 AOT 产物（Host + UI），并保证两者同源。

.DESCRIPTION
    审计 P1-1：`dotnet publish -o <dir>` **不清理**目标目录，旧的 FileSync.Host.exe 会一直
    留在 out\aot-ui 里；而 DaemonLauncher 会优先启动「UI 同目录」的 daemon，于是从
    out\aot-ui 启动界面时拉起的是旧服务（缺少新能力位，静默降级，包体还虚增约 9 MB）。

    本脚本把这套手工步骤固化下来：
      1. 停掉正在运行的 FSync.Desktop / FileSync.Host（AOT exe 被占用时发布会失败）；
      2. 清空 out\aot-host、out\aot-ui；
      3. 调 vcvars64 后分别发布 Host 与 UI（ILC 需要 MSVC 的 lib 路径）；
      4. 显式把最新的 Host 与 e_sqlite3.dll 拷进 UI 目录，确保两个进程来自同一次构建。

.PARAMETER VcVars
    vcvars64.bat 路径。默认依次查 $env:VCVARS64 与 VS 2022 Enterprise 的常见位置。

.EXAMPLE
    pwsh tools\publish.ps1
#>
[CmdletBinding()]
param(
    [string]$VcVars = ''
)

$ErrorActionPreference = 'Stop'

$Root = Split-Path $PSScriptRoot -Parent
Set-Location $Root

if (-not $VcVars) {
    $candidates = @(
        $env:VCVARS64,
        'D:\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat',
        'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat',
        'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat'
    ) | Where-Object { $_ -and (Test-Path $_) }

    $VcVars = $candidates | Select-Object -First 1
    if (-not $VcVars) {
        throw '未找到 vcvars64.bat：用 -VcVars 指定，或设置环境变量 VCVARS64。'
    }
}

# 停进程：Windows 上正在运行的 exe 不能被覆盖，publish 会报文件占用。
foreach ($name in 'FSync.Desktop', 'FileSync.Host') {
    Get-Process $name -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}
Start-Sleep -Milliseconds 500

foreach ($dir in 'out\aot-host', 'out\aot-ui') {
    if (Test-Path $dir) {
        Remove-Item $dir -Recurse -Force
    }
}

function Invoke-Publish {
    param([string]$Project, [string]$Output)

    # vcvars64 只在它自己的 cmd 进程里生效，所以「call + publish」必须放进同一个 cmd，
    # 不能先 call 再在 PowerShell 里 dotnet（环境变量不会回传）。
    # cmd 用绝对路径：某些启动方式（bash 派生、精简 PATH）里 %SystemRoot%\System32 不在 PATH。
    #
    # 系统目录必须在 call vcvars64 **之前**补：vcvars 自己要用 where 找 Windows SDK，
    # 缺了 System32 会把 WindowsSdkDir 留空（本机 Machine PATH 就没有 System32）。
    # --disable-build-servers 同样不是可选项：常驻的 MSBuild 节点会沿用启动时的环境，
    # 一旦它是从精简 PATH 里起来的，ILC 的 Exec 找不到 cmd.exe，报的却是
    # “vswhere.exe failed to locate Visual Studio” —— 把人带去装根本不缺的 C++ 工作负载。
    $line = 'set "PATH=%SystemRoot%\System32;%SystemRoot%;%SystemRoot%\System32\Wbem;%SystemRoot%\System32\WindowsPowerShell\v1.0;%PATH%" && call "{0}" >nul 2>&1 && dotnet publish "{1}" -c Release -r win-x64 -o "{2}" -v m --disable-build-servers' -f $VcVars, $Project, $Output
    Write-Host "==> publish $Project -> $Output"
    & (Join-Path $env:SystemRoot 'System32\cmd.exe') /c $line
    if ($LASTEXITCODE -ne 0) {
        throw "发布失败：$Project（exit=$LASTEXITCODE）"
    }
}

Invoke-Publish 'src\FileSync.Host\FileSync.Host.csproj' 'out\aot-host'
Invoke-Publish 'src\FileSync.Ui\FileSync.Ui.csproj' 'out\aot-ui'

# UI 目录必须带一份**同一次构建**的 daemon：DaemonLauncher 优先启动 UI 同目录的 exe。
# e_sqlite3.dll 是 Host 的原生依赖（SQLite 无法静态链进 AOT），一起拷过去。
foreach ($file in 'FileSync.Host.exe', 'e_sqlite3.dll') {
    $source = Join-Path 'out\aot-host' $file
    if (-not (Test-Path $source)) {
        throw "Host 产物缺少 $file，无法同步到 UI 目录"
    }
    Copy-Item $source (Join-Path 'out\aot-ui' $file) -Force
}

foreach ($dir in 'out\aot-host', 'out\aot-ui') {
    $bytes = (Get-ChildItem $dir -File | Measure-Object Length -Sum).Sum
    Write-Host ("{0}: {1:N1} MB" -f $dir, ($bytes / 1MB))
}

$hostExe = Get-Item 'out\aot-ui\FileSync.Host.exe'
$hostRef = Get-Item 'out\aot-host\FileSync.Host.exe'
if ($hostExe.Length -ne $hostRef.Length) {
    throw "UI 目录的 Host 与 aot-host 不一致（$($hostExe.Length) != $($hostRef.Length)）"
}

Write-Host '发布完成：out\aot-host、out\aot-ui（Host 已对齐）。'
