<#
.SYNOPSIS
    编译 ohscrcpy Desktop（WPF 原生客户端）并发布为单文件 exe。

.DESCRIPTION
    ohscrcpy 的 Windows 桌面客户端，用 .NET 11 + WPF 重写 Python 版界面：
    无边框 Terminal 风格窗口、多标签投屏、ffmpeg 解码、鼠标键盘注入。

    产出两种版本（默认都构建）：

      dist\OhScrcpyDesktop.exe          自包含便携版（约 64 MB）
                                        目标机器无需任何运行时，拷走即用。

      dist\lite\OhScrcpyDesktop.exe     框架依赖版（约 330 KB）
                                        体积极小，但目标机器需装 .NET 11 桌面运行时。

    两者都是单文件，设备端 ohscrcpy 二进制已内嵌，运行时自动推送到设备。

.PARAMETER Portable
    只构建自包含便携版。

.PARAMETER Lite
    只构建框架依赖精简版。

.PARAMETER DotnetRoot
    指定 .NET SDK 目录。缺省时依次尝试：$env:DOTNET_ROOT、PATH 中的 dotnet、
    C:\Program Files\dotnet。

.PARAMETER KeepBuild
    保留 obj/bin 中间产物（排查编译问题时用）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File desktop\build.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File desktop\build.ps1 -Lite
#>
[CmdletBinding()]
param(
    [switch]$Portable,
    [switch]$Lite,
    [string]$DotnetRoot,
    [switch]$KeepBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# ── 路径约定 ─────────────────────────────────────────────────────────────────
$DesktopDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot   = Split-Path -Parent $DesktopDir
$Project    = Join-Path $DesktopDir 'OhScrcpyDesktop.csproj'
$DistDir    = Join-Path $RepoRoot   'dist'
$LiteDir    = Join-Path $DistDir    'lite'

# 默认两个版本都构建；显式指定时只构建指定的
if (-not $Portable -and -not $Lite) { $Portable = $true; $Lite = $true }

function Write-Step($msg) { Write-Host "`n==> $msg" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "    $msg" -ForegroundColor Green }
function Write-Warn2($msg){ Write-Host "    $msg" -ForegroundColor Yellow }

# ── 1. 定位 .NET SDK ─────────────────────────────────────────────────────────
Write-Step '检查构建环境'

$Dotnet = $null
$candidates = New-Object System.Collections.Generic.List[string]
if ($DotnetRoot) { $candidates.Add($DotnetRoot) }
if ($env:DOTNET_ROOT) { $candidates.Add($env:DOTNET_ROOT) }
$cmdDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($cmdDotnet) {
    $cmdDir = Split-Path -Parent $cmdDotnet.Source
    if ($cmdDir) { $candidates.Add($cmdDir) }
}
$candidates.Add('C:\Program Files\dotnet')

foreach ($cand in $candidates) {
    if (-not $cand) { continue }
    $exe = Join-Path $cand 'dotnet.exe'
    if (Test-Path -LiteralPath $exe) { $Dotnet = $exe; break }
}
if (-not $Dotnet) {
    throw "找不到 .NET SDK。请安装 .NET 11 SDK，或用 -DotnetRoot 指定目录。"
}
$DotnetRootResolved = Split-Path -Parent $Dotnet
Write-Ok "dotnet  $Dotnet"

# 确认 SDK 主版本够用（WPF 需要 net11.0-windows）
$sdkVer = (& $Dotnet --version).Trim()
Write-Ok "SDK 版本  $sdkVer"
if ([int]($sdkVer.Split('.')[0]) -lt 11) {
    Write-Warn2 "SDK 主版本低于 11，net11.0-windows 目标可能无法编译"
}

if (-not (Test-Path -LiteralPath $Project)) { throw "找不到工程文件: $Project" }

# 设备端二进制（内嵌进 exe，运行时推送到设备 /data/local/tmp）
$devBin = Join-Path $DesktopDir 'Assets\ohscrcpy'
if (-not (Test-Path -LiteralPath $devBin)) {
    throw "找不到设备端二进制: $devBin`n  请先把编译产物 ohscrcpy 放到 desktop\Assets\ 下"
}
Write-Ok ("设备端二进制  $devBin  ({0:N1} MB)" -f ((Get-Item -LiteralPath $devBin).Length / 1MB))

# 图标资源
$icon = Join-Path $DesktopDir 'Assets\app.ico'
if (-not (Test-Path -LiteralPath $icon)) {
    Write-Warn2 "缺少图标 $icon，将使用默认图标。需要时执行: python desktop\make_icon.py"
} else {
    Write-Ok '图标资源齐全'
}

# ── 2. 自包含便携版 ──────────────────────────────────────────────────────────
if ($Portable) {
    Write-Step '构建自包含便携版（约 64 MB，无需运行时）'

    New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
    $outExe = Join-Path $DistDir 'OhScrcpyDesktop.exe'
    Remove-Item -LiteralPath $outExe -Force -ErrorAction SilentlyContinue

    & $Dotnet publish $Project -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none -p:DebugSymbols=false `
        -o $DistDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "便携版发布失败（exit=$LASTEXITCODE）" }
    if (-not (Test-Path -LiteralPath $outExe)) { throw "发布成功但没找到产物: $outExe" }

    Write-Ok ("dist\OhScrcpyDesktop.exe  ({0:N1} MB)" -f ((Get-Item -LiteralPath $outExe).Length / 1MB))
}

# ── 3. 框架依赖精简版 ────────────────────────────────────────────────────────
if ($Lite) {
    Write-Step '构建框架依赖精简版（约 330 KB，需 .NET 11 桌面运行时）'

    New-Item -ItemType Directory -Path $LiteDir -Force | Out-Null
    $outLite = Join-Path $LiteDir 'OhScrcpyDesktop.exe'
    Remove-Item -LiteralPath $outLite -Force -ErrorAction SilentlyContinue

    # 注意：框架依赖 + 单文件压缩不被支持（NETSDK1176），必须关掉压缩
    & $Dotnet publish $Project -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=false `
        -p:DebugType=none -p:DebugSymbols=false `
        -o $LiteDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "精简版发布失败（exit=$LASTEXITCODE）" }
    if (-not (Test-Path -LiteralPath $outLite)) { throw "发布成功但没找到产物: $outLite" }

    Write-Ok ("dist\lite\OhScrcpyDesktop.exe  ({0:N0} KB)" -f ((Get-Item -LiteralPath $outLite).Length / 1KB))
}

# ── 4. 收尾 ─────────────────────────────────────────────────────────────────
if (-not $KeepBuild) {
    Remove-Item -LiteralPath (Join-Path $DesktopDir 'obj') -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $DesktopDir 'bin') -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Step '完成'
Write-Host @"

用法（目标机器需要 hdc 在 PATH 中）：

    dist\OhScrcpyDesktop.exe              自包含版，直接运行
    dist\lite\OhScrcpyDesktop.exe         需 .NET 11 桌面运行时

纯 UI 操作：点左上角「+」选设备即可投屏，不需要任何参数。
多设备时在下拉列表里选，不是命令行指定。

可选参数（一般用不到）：

    -v, --verbose        输出详细日志
        --log <文件>      把日志写入文件
        --server-args <s> 追加设备端编码参数
        --decode-threads <n>  ffmpeg 解码线程数（默认 1）
        --hdc <路径>      指定 hdc 路径
    -h, --help           显示完整帮助

快捷键：

    Ctrl+T  新建标签        Ctrl+W  关闭当前标签
    Ctrl+Tab 切换标签       Ctrl+1..9  跳到第 N 个标签
    Ctrl+S  截图            Esc     关闭窗口

提示：
  · 设备端二进制已内嵌，运行时自动推送到设备；关闭标签页会自动清理。
  · 设备数据不常驻显示，需要时看日志。

"@ -ForegroundColor Gray