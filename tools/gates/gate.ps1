<#
.SYNOPSIS
FSync 门禁（规范 §14 + 开发文档 §1.5 的第 10/11/12 条）。

.DESCRIPTION
所有检查对 src/ 生效，tests/ 不扫（测试允许 .Wait()/async void 等手段）。
每个门禁先在 selftest 的临时夹具上被证明"会红"，再对真实仓库跑——只测"会绿"的门禁等于没测。

用法：
  pwsh tools/gates/gate.ps1 all                # 全部（默认）
  pwsh tools/gates/gate.ps1 layers             # 单项：layers/banned/logging/sql/core-purity/
                                               #       deps/abstractions/exception/ui-tokens/ui-deps/events
  pwsh tools/gates/gate.ps1 selftest           # 夹具证明每个门禁会红、干净夹具会绿
  pwsh tools/gates/gate.ps1 exception-manifest # 重新冻结 catch 清单（有意放宽 catch 时才用）

与文档的偏差（有意）：
  * .sh → .ps1：开发环境是 Windows，bash 脚本跑不起来就是死脚本。
  * 12 个脚本 → 1 个文件：全是 grep/解析级检查，12 份样板只维护起来贵。
  * check-aot（完整 AOT 发布）与 check-di（CompositionRoot 定型）暂以 SKIP 输出，不冒充通过。
#>
#Requires -Version 7
param([string]$Check = 'all')

$ErrorActionPreference = 'Stop'
$script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
$script:ManifestPath = Join-Path $PSScriptRoot 'exception-manifest.txt'
$script:failures = 0

# ---------- 基础设施 ----------

function Get-SourceCs([string]$root) {
    Get-ChildItem (Join-Path $root 'src') -Recurse -Filter *.cs |
        Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' }
}

function Get-CatchCounts([string]$root) {
    $counts = @{}
    foreach ($file in (Get-SourceCs $root)) {
        $n = 0
        foreach ($line in (Select-String -Path $file.FullName -Pattern '\bcatch\b' -AllMatches)) {
            $n += $line.Matches.Count
        }
        if ($n -gt 0) {
            $counts[$file.FullName.Substring($root.Length + 1).Replace('\', '/')] = $n
        }
    }
    return $counts
}

function Report([string]$name, [bool]$ok, [string]$detail = '') {
    $suffix = $detail.Length -gt 0 ? "（$detail）" : ''
    if (-not $ok) { $script:failures++ }
    Write-Host "$(if ($ok) { '  PASS  ' } else { '  FAIL  ' })$name$suffix"
}

# ---------- 允许边（开发文档 §1.3）----------

$script:LayerAllow = @{
    'FileSync.Core'      = @()
    'FileSync.Ipc'       = @()
    'FileSync.Protocol'  = @('FileSync.Core')
    'FileSync.Storage'   = @('FileSync.Core')
    'FileSync.Scanner'   = @('FileSync.Core')
    'FileSync.Transport' = @('FileSync.Protocol', 'FileSync.Core')
    'FileSync.Engine'    = @('FileSync.Storage', 'FileSync.Scanner', 'FileSync.Transport', 'FileSync.Protocol', 'FileSync.Core')
    'FileSync.Host'      = @('FileSync.Ipc', 'FileSync.Engine', 'FileSync.Storage', 'FileSync.Scanner', 'FileSync.Transport', 'FileSync.Protocol', 'FileSync.Core')
    'FileSync.Ui.Core'   = @('FileSync.Ipc')
    'FileSync.Ui'        = @('FileSync.Ui.Core', 'FileSync.Ipc')
}

# ---------- 各项检查（记入 $script:failures）----------

function Test-Layers([string]$root) {
    $before = $script:failures
    foreach ($csproj in (Get-ChildItem (Join-Path $root 'src') -Recurse -Filter *.csproj)) {
        $project = $csproj.BaseName
        if (-not $script:LayerAllow.ContainsKey($project)) {
            Report "layers: 项目 $project 不在允许表里" $false '新项目必须先在 gate.ps1 登记依赖边'
            continue
        }

        foreach ($ref in (Select-String -Path $csproj.FullName -Pattern '<ProjectReference Include="([^"]+)' -AllMatches).Matches) {
            $target = [IO.Path]::GetFileNameWithoutExtension($ref.Groups[1].Value)
            if ($script:LayerAllow[$project] -notcontains $target) {
                Report "layers: $project → $target 是禁止边" $false '见开发文档 §1.3'
            }
        }
    }
    Report 'layers: 依赖边全部合法' ($script:failures -eq $before)
}

function Test-UiDeps([string]$root) {
    # 专项复查文档 §1.5 第 12 条：UI/UIVM 不得引用同步域项目（layers 的重复保险，绕过 layers 也会被抓）。
    $before = $script:failures
    $allow = @{ 'FileSync.Ui' = @('FileSync.Ui.Core', 'FileSync.Ipc'); 'FileSync.Ui.Core' = @('FileSync.Ipc') }
    foreach ($project in $allow.Keys) {
        $csproj = Join-Path $root "src/$project/$project.csproj"
        if (-not (Test-Path $csproj)) { continue }
        foreach ($ref in (Select-String -Path $csproj -Pattern '<ProjectReference Include="([^"]+)' -AllMatches).Matches) {
            $target = [IO.Path]::GetFileNameWithoutExtension($ref.Groups[1].Value)
            if ($allow[$project] -notcontains $target) {
                Report "ui-deps: $project → $target 是禁止边" $false
            }
        }
    }
    Report 'ui-deps: UI/UIVM 未引用同步域项目' ($script:failures -eq $before)
}

function Test-Banned([string]$root) {
    # 规范 §14 check-banned。放行清单是"现状冻结"：现有用法有注释说明理由，新增 = 红。
    $before = $script:failures
    $patterns = [ordered]@{
        'Type.GetType('            = 'Type\.GetType\('
        'Activator.CreateInstance' = 'Activator\.CreateInstance'
        'Assembly.Load'            = 'Assembly\.Load'
        'Expression.'              = 'Expression\.'
        'dynamic '                 = '\bdynamic\s'
        'DllImport'                = 'DllImport'
        'File.ReadAllBytes'        = 'File\.ReadAllBytes'
        'GetFiles('                = 'GetFiles\('
        'GC.Collect'               = 'GC\.Collect\s*\('   # 只禁"强制回收"这个**调用**；GC.CollectionCount / GetTotalAllocatedBytes 是只读计数器（B6 度量用）
        '.Result'                  = '\.Result\b'
        '.Wait()'                  = '\.Wait\(\)'
        'async void'               = 'async\s+void\s+\w+\s*\('
        'Thread.Sleep'             = 'Thread\.Sleep'
    }
    $allow = @{
        'FileSync.Transport/DeviceIdentity.cs'       = @('File.ReadAllBytes')              # 证书是小文件，非同步路径（ponytail 注释）
        'FileSync.Ui.Core/Connection/IpcClient.cs'   = @('.Result')                        # 事件回调，无 async 上下文
        'FileSync.Storage/FailureStore.cs'           = @('.Wait()')
        'FileSync.Storage/IndexStore.Ids.cs'         = @('.Wait()')
        'FileSync.Ui.Core/Mvvm/RelayCommand.cs'      = @('async void')                     # ICommand 契约就是 void
        'FileSync.Ui/Views/FoldersView.axaml.cs'     = @('async void', 'GetFiles(')        # UI 事件契约就是 void；TryGetFiles 是 Avalonia 12 的拖拽取文件 API（非 Directory.GetFiles）
        'FileSync.Transport/TokenBucket.cs'          = @('Thread.Sleep')
    }
    foreach ($file in (Get-SourceCs $root)) {
        $rel = $file.FullName.Substring((Join-Path $root 'src').Length + 1).Replace('\', '/')
        foreach ($name in $patterns.Keys) {
            $hits = @(Select-String -Path $file.FullName -Pattern $patterns[$name] -AllMatches)
            if ($hits.Count -eq 0) { continue }
            if ($allow[$rel] -contains $name) { continue }
            Report "banned: $rel 含禁用 API [$name]" $false "行 $($hits[0].LineNumber)"
        }
    }
    Report 'banned: 无清单外禁用 API' ($script:failures -eq $before)
}

function Test-Logging([string]$root) {
    $before = $script:failures
    $hits = @((Get-SourceCs $root).FullName | ForEach-Object {
        Select-String -Path $_ -Pattern 'Log(Information|Warning|Error)\("' -AllMatches
    })
    Report 'logging: 无直接日志字符串调用（须走 LoggerMessage）' ($hits.Count -eq 0)
}

function Test-Sql([string]$root) {
    # 跨行常量拼接的 SQL 字面量放行（无插值、无变量，注入面为零）；插值与 SELECT * 一律红。
    $before = $script:failures
    $patterns = @('\$"\s*(SELECT|INSERT|UPDATE|DELETE)', 'SELECT\s+\*', 'BEGIN(?!\s+IMMEDIATE)')
    $hits = @($patterns | ForEach-Object {
        Select-String -Path (Join-Path $root 'src/FileSync.Storage/*.cs') -Pattern $_ -CaseSensitive -AllMatches
    })
    Report 'sql: 无插值 SQL / SELECT * / 非 IMMEDIATE 事务' ($hits.Count -eq 0)
}

function Test-CorePurity([string]$root) {
    # Core 零 I/O（L1-02）。注释里的提法不算——只匹配代码形态的调用。
    $before = $script:failures
    $patterns = @(
        'File\.(Open|Read|Write|Create|Delete|Exists|Copy|Move)',
        'Directory\.(Create|Delete|Exists|Enumerate|Get)',
        'Socket|SqliteConnection|HttpClient|Process\.Start',
        'Console\.(Write|Read|Out|Error)', 'Environment\.',
        'DateTime\.(Now|UtcNow)', 'Thread\.Sleep', 'Task\.Delay', 'DllImport'
    )
    $hits = @($patterns | ForEach-Object {
        Select-String -Path (Join-Path $root 'src/FileSync.Core/*.cs') -Pattern $_ -AllMatches
    })
    Report 'core-purity: Core 零 I/O / 零时钟' ($hits.Count -eq 0)
}

function Test-Deps([string]$root) {
    $before = $script:failures
    foreach ($csproj in (Get-ChildItem (Join-Path $root 'src') -Recurse -Filter *.csproj)) {
        $n = (Select-String -Path $csproj.FullName -Pattern '<PackageReference' -AllMatches).Matches.Count
        if ($n -gt 8) {
            Report "deps: $($csproj.BaseName) 直接依赖 $n > 8" $false 'PR2-01：新增必须论证'
        }
    }
    Report 'deps: 单项目直接依赖 ≤ 8' ($script:failures -eq $before)
}

function Test-UiTokens([string]$root) {
    # 文档 §1.5 第 11 条。Styles.axaml 是唯一放行的设计令牌源（文件头注释明说了这件事）。
    $before = $script:failures
    $files = Get-ChildItem (Join-Path $root 'src/FileSync.Ui') -Recurse -Filter *.axaml |
        Where-Object { $_.Name -ne 'Styles.axaml' }
    $hits = @($files | ForEach-Object { Select-String -Path $_.FullName -Pattern '#[0-9a-fA-F]{3,8}\b' -AllMatches } | Where-Object { $_ })
    Report 'ui-tokens: axaml 无裸十六进制颜色（令牌只住 Styles.axaml）' ($hits.Count -eq 0)
}

function Test-Exception([string]$root, [string]$manifest) {
    # catch 是"捕获边界"，规范只允许固定几处。现有位置冻结在 manifest：新增 = 红。
    $before = $script:failures
    $current = Get-CatchCounts $root
    $frozen = @{}
    if (Test-Path $manifest) {
        foreach ($line in (Get-Content $manifest)) {
            if ($line -match '^(.+?)\t(\d+)$') { $frozen[$Matches[1]] = [int]$Matches[2] }
        }
    }
    else {
        Report 'exception: 清单不存在' $false '先跑 exception-manifest 生成'
        return
    }

    foreach ($file in $current.Keys) {
        if (-not $frozen.ContainsKey($file)) {
            Report "exception: 新增 catch 点 $file（$($current[$file])）未登记" $false '先评审，确属捕获边界再更新清单'
        }
        elseif ($current[$file] -gt $frozen[$file]) {
            Report "exception: $file catch $($current[$file]) > 冻结值 $($frozen[$file])" $false
        }
    }
    foreach ($file in $frozen.Keys) {
        if (-not $current.ContainsKey($file)) {
            Report "exception: 清单里的 $file 已不存在" $false '跑 exception-manifest 重新冻结'
        }
    }
    Report 'exception: catch 位置无新增（冻结清单比对）' ($script:failures -eq $before)
}

function Test-Events([string]$root) {
    $before = $script:failures
    $ids = @{}
    foreach ($file in (Get-SourceCs $root)) {
        foreach ($m in (Select-String -Path $file.FullName -Pattern 'EventId\s*=\s*(\d+)' -AllMatches).Matches) {
            $ids[$m.Groups[1].Value]++
        }
    }
    foreach ($dup in ($ids.GetEnumerator() | Where-Object { $_.Value -gt 1 })) {
        Report "events: EventId $($dup.Key) 出现 $($dup.Value) 次" $false 'O1-01：段号不得重复'
    }
    Report 'events: LoggerMessage EventId 无重复' ($script:failures -eq $before)
}

function Test-Abstractions([string]$root) {
    # 警告不阻断（规范原文）：单实现接口列出来由评审决定去留。
    $files = (Get-SourceCs $root).FullName
    foreach ($m in (Select-String -Path $files -Pattern '\binterface\s+I([A-Z]\w+)' -AllMatches).Matches) {
        $name = 'I' + $m.Groups[1].Value
        $impls = @(Select-String -Path $files -Pattern ":\s+[^\r\n]*\b$name\b" -AllMatches |
            Where-Object { $_.Line -notmatch "\binterface\s+$name\b" }).Count
        if ($impls -le 1) {
            Write-Host "  WARN  abstractions: $name 只有 $impls 个实现（PR1-01：评审是否删除）"
        }
    }
    Write-Host '  WARN  abstractions: 单实现接口已列出（不阻断，评审用）'
}

# ---------- selftest：先证明会红，再证明会绿 ----------

function Invoke-Selftest {
    $temp = Join-Path ([IO.Path]::GetTempPath()) ("fsync-gate-" + [Guid]::NewGuid().ToString('N'))
    $green = Join-Path $temp 'green'
    $red = Join-Path $temp 'red'

    # 干净夹具：一个无依赖的 Core、一个引用 Core 的 Storage、一个只引 Ui.Core 的 Ui。
    New-Item -ItemType Directory -Path "$green/src/FileSync.Core", "$green/src/FileSync.Storage", "$green/src/FileSync.Ui" | Out-Null
    Set-Content "$green/src/FileSync.Core/FileSync.Core.csproj" '<Project Sdk="Microsoft.NET.Sdk" />'
    Set-Content "$green/src/FileSync.Core/Clean.cs" 'public sealed class Clean { }'
    Set-Content "$green/src/FileSync.Storage/FileSync.Storage.csproj" '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="..\FileSync.Core\FileSync.Core.csproj" /></ItemGroup></Project>'
    Set-Content "$green/src/FileSync.Storage/Snap.cs" @'
public sealed class Snap { public void Run() { try { } catch (System.IO.IOException) { } } }
'@
    Set-Content "$green/src/FileSync.Ui/FileSync.Ui.csproj" '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="..\FileSync.Ui.Core\FileSync.Ui.Core.csproj" /></ItemGroup></Project>'
    Set-Content "$green/src/FileSync.Ui/Clean.axaml" '<Styles xmlns="https://github.com/avaloniaui" />'

    $manifest = Join-Path $temp 'manifest.txt'
    $counts = Get-CatchCounts $green
    Set-Content $manifest ($counts.GetEnumerator() | ForEach-Object { "$($_.Key)`t$($_.Value)" })

    # 红夹具 = 干净夹具 + 每种违规各一条。
    New-Item -ItemType Directory -Path "$red/src/FileSync.Core", "$red/src/FileSync.Storage", "$red/src/FileSync.Host", "$red/src/FileSync.Ui" | Out-Null
    Set-Content "$red/src/FileSync.Core/FileSync.Core.csproj" '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="..\FileSync.Storage\FileSync.Storage.csproj" /></ItemGroup></Project>'
    Set-Content "$red/src/FileSync.Core/Bad.cs" 'public sealed class Bad { public void X() { GC.Collect(); File.Exists("a"); } }'
    Set-Content "$red/src/FileSync.Storage/FileSync.Storage.csproj" '<Project Sdk="Microsoft.NET.Sdk" />'
    Set-Content "$red/src/FileSync.Storage/BadSql.cs" 'public sealed class BadSql { public void X() { Execute($"SELECT * FROM t"); } }'
    Set-Content "$red/src/FileSync.Storage/Extra.cs" 'public sealed class Extra { public void Y() { try { } catch (System.Exception) { } } }'
    Set-Content "$red/src/FileSync.Host/Program.cs" 'public sealed class Log { public void A() { LogInformation("x"); } public void B() { LogInformation("y"); } }'
    Set-Content "$red/src/FileSync.Storage/Ev.cs" @'
public sealed class Ev
{
    [Microsoft.Extensions.Logging.LoggerMessage(EventId = 1, Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "a")]
    public static partial void A(Microsoft.Extensions.Logging.ILogger l);
    [Microsoft.Extensions.Logging.LoggerMessage(EventId = 1, Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "b")]
    public static partial void B(Microsoft.Extensions.Logging.ILogger l);
}
'@
    Set-Content "$red/src/FileSync.Ui/FileSync.Ui.csproj" '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="..\FileSync.Storage\FileSync.Storage.csproj" /></ItemGroup></Project>'
    Set-Content "$red/src/FileSync.Ui/Bad.axaml" '<TextBlock Color="#FF0000" />'

    try {
        $checks = @(
            @{ Name = 'layers'; Fn = 'Layers' },
            @{ Name = 'banned'; Fn = 'Banned' },
            @{ Name = 'core-purity'; Fn = 'CorePurity' },
            @{ Name = 'sql'; Fn = 'Sql' },
            @{ Name = 'exception'; Fn = 'Exception' },
            @{ Name = 'ui-tokens'; Fn = 'UiTokens' },
            @{ Name = 'ui-deps'; Fn = 'UiDeps' },
            @{ Name = 'logging'; Fn = 'Logging' },
            @{ Name = 'events'; Fn = 'Events' }
        )
        $allOk = $true
        foreach ($c in $checks) {
            # 绿：干净夹具必须通过（exception 用夹具自己的冻结清单）
            $script:failures = 0
            & (Get-Item "function:Test-$($c.Fn)").ScriptBlock $green $manifest | Out-Null
            $greenOk = $script:failures -eq 0

            # 红：违规夹具必须失败
            $script:failures = 0
            & (Get-Item "function:Test-$($c.Fn)").ScriptBlock $red $manifest | Out-Null
            $redFailed = $script:failures -gt 0

            $script:failures = 0
            if ($greenOk -and $redFailed) {
                Write-Host "  PASS  selftest/$($c.Name)：干净夹具绿、违规夹具红"
            }
            else {
                $allOk = $false
                Write-Host "  FAIL  selftest/$($c.Name)：绿=$greenOk 红=$redFailed"
            }
        }
        return $allOk
    }
    finally {
        Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ---------- 入口 ----------

$checks = @{
    'layers'       = { param($r) Test-Layers $r }
    'ui-deps'      = { param($r) Test-UiDeps $r }
    'banned'       = { param($r) Test-Banned $r }
    'logging'      = { param($r) Test-Logging $r }
    'sql'          = { param($r) Test-Sql $r }
    'core-purity'  = { param($r) Test-CorePurity $r }
    'deps'         = { param($r) Test-Deps $r }
    'ui-tokens'    = { param($r) Test-UiTokens $r }
    'exception'    = { param($r) Test-Exception $r $script:ManifestPath }
    'events'       = { param($r) Test-Events $r }
    'abstractions' = { param($r) Test-Abstractions $r }
}

if ($Check -eq 'exception-manifest') {
    $counts = Get-CatchCounts $script:Root
    $total = ($counts.Values | Measure-Object -Sum).Sum
    Set-Content -Path $script:ManifestPath `
        -Value ($counts.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Key)`t$($_.Value)" }) `
        -Encoding utf8
    Write-Host "已冻结 $total 处 catch（$($counts.Count) 个文件）→ $script:ManifestPath"
    exit 0
}

if ($Check -eq 'selftest') {
    Write-Host '门禁自证（临时夹具）'
    $ok = Invoke-Selftest
    Write-Host ''
    Write-Host ($ok ? 'selftest 通过' : 'selftest 失败')
    exit ($ok ? 0 : 1)
}

if ($Check -eq 'all') {
    Write-Host "门禁（根：$script:Root）"
    foreach ($name in ($checks.Keys | Sort-Object)) { & $checks[$name] $script:Root }
    Write-Host '  SKIP  check-aot（跑 tests/FileSync.Aot.Guards 的 publish 模式：反射断言 + AOT 冒烟）'
    Write-Host '  SKIP  check-di（等待 Host 组合根定型）'
    Write-Host ''
    if ($script:failures -gt 0) {
        Write-Host "失败 $script:failures 项"
        exit 1
    }
    Write-Host '全部通过'
    exit 0
}

if ($checks.ContainsKey($Check)) {
    & $checks[$Check] $script:Root
    exit ($script:failures -gt 0 ? 1 : 0)
}

Write-Error "未知检查：$Check（可用：all / selftest / exception-manifest / $($checks.Keys -join ' / ')）"
exit 2
