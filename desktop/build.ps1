<#
.SYNOPSIS
    编译 ohscrcpy Desktop（WPF 原生客户端）并发布为单文件 exe。

.DESCRIPTION
    ohscrcpy 的 Windows 桌面客户端，用 .NET 11 + WPF 重写 Python 版界面：
    无边框 Terminal 风格窗口、多标签投屏、ffmpeg 解码、鼠标键盘注入。

    产物是一个自包含单文件 exe（约 106 MB）：

      dist\OhScrcpyDesktop.exe

    目标机器**什么都不用装** —— .NET 运行时、ffmpeg、设备端 riscv64 二进制
    全部打包在 exe 里，拷走一个文件就能投屏。这是主要分发形式。

    ffmpeg 从本机自动查找（也可用 -FfmpegPath 指定）。找不到时仍能编译，
    但产物不含 ffmpeg，目标机器需自备 —— 脚本会明确警告。

.PARAMETER FfmpegPath
    要内嵌的 ffmpeg.exe。缺省时依次在 OHSCRCPY_FFMPEG、exe 目录、PATH、
    常见安装位置里查找。

.PARAMETER NoFfmpeg
    不内嵌 ffmpeg，产物小很多（约 64 MB），但目标机器需自备 ffmpeg。

.PARAMETER DotnetRoot
    指定 .NET SDK 目录。缺省时依次尝试：$env:DOTNET_ROOT、PATH 中的 dotnet、
    C:\Program Files\dotnet。

.PARAMETER KeepBuild
    保留 obj/bin 中间产物（排查编译问题时用）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File desktop\build.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File desktop\build.ps1 -FfmpegPath C:\tools\ffmpeg.exe

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File desktop\build.ps1 -NoFfmpeg
#>
[CmdletBinding()]
param(
    [string]$FfmpegPath,
    [switch]$NoFfmpeg,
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
Write-Ok "dotnet  $Dotnet"

$sdkVer = (& $Dotnet --version).Trim()
Write-Ok "SDK 版本  $sdkVer"
if ([int]($sdkVer.Split('.')[0]) -lt 11) {
    Write-Warn2 "SDK 主版本低于 11，net11.0-windows 目标可能无法编译"
}

if (-not (Test-Path -LiteralPath $Project)) { throw "找不到工程文件: $Project" }

# 设备端二进制（内嵌进 exe，运行时推送到设备 /data/local/tmp）
# 直接复用 client/ 下那份，避免仓库里出现两份副本导致版本不一致
$devBin = Join-Path $RepoRoot 'client\ohscrcpy'
if (-not (Test-Path -LiteralPath $devBin)) {
    throw "找不到设备端二进制: $devBin`n  这是服务端的编译产物，需要先编译出来放到 client/ 目录。"
}
Write-Ok ("设备端二进制  $devBin  ({0:N1} MB)" -f ((Get-Item -LiteralPath $devBin).Length / 1MB))

# 图标资源
$icon = Join-Path $DesktopDir 'Assets\app.ico'
if (-not (Test-Path -LiteralPath $icon)) {
    Write-Warn2 "缺少图标 $icon，将使用默认图标。需要时执行: python desktop\make_icon.py"
} else {
    Write-Ok '图标资源齐全'
}

# ── 2. 定位 ffmpeg ───────────────────────────────────────────────────────────
Write-Step '定位 ffmpeg'

$Ffmpeg = $null
if ($NoFfmpeg) {
    Write-Warn2 '按参数要求不内嵌；目标机器需自行提供 ffmpeg（exe 同目录 / PATH / OHSCRCPY_FFMPEG）'
}
elseif ($FfmpegPath) {
    if (-not (Test-Path -LiteralPath $FfmpegPath)) {
        throw "指定的 ffmpeg 不存在: $FfmpegPath"
    }
    $Ffmpeg = (Resolve-Path -LiteralPath $FfmpegPath).Path
}
else {
    # 优先用仓库自带的精简构建（只含 h264 解码器，约 2.5 MB）
    # 这是 desktop/Assets/ffmpeg.exe，由 build-minimal-ffmpeg.sh 生成
    $bundledFf = Join-Path $DesktopDir 'Assets\ffmpeg.exe'
    if (Test-Path -LiteralPath $bundledFf) {
        $Ffmpeg = $bundledFf
    }

    if (-not $Ffmpeg) {
        $envFf = $env:OHSCRCPY_FFMPEG
        if ($envFf -and (Test-Path -LiteralPath $envFf)) { $Ffmpeg = (Resolve-Path -LiteralPath $envFf).Path }
    }
    if (-not $Ffmpeg) {
        $cmdFf = Get-Command ffmpeg -ErrorAction SilentlyContinue
        if ($cmdFf) { $Ffmpeg = $cmdFf.Source }
    }
    if (-not $Ffmpeg) {
        foreach ($cand in @(
            'C:\ffmpeg\bin\ffmpeg.exe',
            'C:\Program Files\ffmpeg\bin\ffmpeg.exe',
            (Join-Path $env:USERPROFILE 'Videos\ffmpeg\ffmpeg.exe')
        )) {
            if (Test-Path -LiteralPath $cand) { $Ffmpeg = $cand; break }
        }
    }
}

if ($Ffmpeg) {
    $sz = [math]::Round((Get-Item -LiteralPath $Ffmpeg).Length / 1MB, 2)
    if ($sz -gt 20) {
        Write-Warn2 "内嵌 ffmpeg  $Ffmpeg  ($sz MB) —— 这是完整构建，体积很大！"
        Write-Warn2 '  建议改用精简构建（只含 h264 解码器，约 2.5 MB）：'
        Write-Warn2 '    先执行 desktop\build-minimal-ffmpeg.sh 生成 Assets\ffmpeg.exe'
    } else {
        Write-Ok "内嵌 ffmpeg  $Ffmpeg  ($sz MB，精简构建)"
    }
} else {
    Write-Warn2 '⚠ 找不到 ffmpeg —— 产物不含 ffmpeg，目标机器需自备！'
    Write-Warn2 '  先执行 desktop\build-minimal-ffmpeg.sh 生成精简版，或指定 -FfmpegPath'
}

# ── 3. 发布 ──────────────────────────────────────────────────────────────────
Write-Step '发布自包含单文件（耗时约 1-2 分钟）'

New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
$outExe = Join-Path $DistDir 'OhScrcpyDesktop.exe'
Remove-Item -LiteralPath $outExe -Force -ErrorAction SilentlyContinue

$publishArgs = @(
    'publish', $Project,
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-o', $DistDir,
    '--nologo'
)
if ($Ffmpeg) { $publishArgs += "-p:FfmpegPath=$Ffmpeg" }

& $Dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "发布失败（exit=$LASTEXITCODE）" }
if (-not (Test-Path -LiteralPath $outExe)) { throw "发布成功但没找到产物: $outExe" }

$outSize = [math]::Round((Get-Item -LiteralPath $outExe).Length / 1MB, 1)

# ── 4. 校验产物真的内嵌了东西 ────────────────────────────────────────────────
Write-Step '校验产物'

if ($outSize -lt 20) {
    Write-Warn2 "产物只有 $outSize MB —— 看起来没内嵌运行时/ffmpeg，请检查发布参数"
}

# 用反射确认内嵌资源齐全（比体积判断可靠）
Add-Type -AssemblyName System.Reflection -ErrorAction SilentlyContinue
$builtDll = Join-Path $DesktopDir 'bin\Release\net11.0-windows\win-x64\OhScrcpyDesktop.dll'
if (Test-Path -LiteralPath $builtDll) {
    try {
        $asm = [System.Reflection.Assembly]::LoadFrom($builtDll)
        $names = $asm.GetManifestResourceNames()
        if ($names -contains 'OhScrcpyDesktop.Assets.ohscrcpy') {
            Write-Ok '内嵌设备端二进制 ✓'
        } else {
            Write-Warn2 '未找到设备端二进制内嵌资源'
        }
        if ($names -contains 'OhScrcpyDesktop.Assets.ffmpeg.exe') {
            Write-Ok '内嵌 ffmpeg ✓'
        } elseif ($Ffmpeg) {
            Write-Warn2 '未找到 ffmpeg 内嵌资源（与预期不符）'
        } else {
            Write-Warn2 '不含 ffmpeg（按预期，目标机器需自备）'
        }
    } catch {
        Write-Warn2 "无法反射检查产物: $($_.Exception.Message)"
    }
}

# ── 5. 收尾 ─────────────────────────────────────────────────────────────────
if (-not $KeepBuild) {
    Remove-Item -LiteralPath (Join-Path $DesktopDir 'obj') -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $DesktopDir 'bin') -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Step '完成'
Write-Host "`n    产物: $outExe  ($outSize MB)" -ForegroundColor Green
Write-Host @"

用法（目标机器只需要 hdc 在 PATH 中）：

    dist\OhScrcpyDesktop.exe

纯 UI 操作：点左上角「+」选设备即可投屏，不需要任何参数。

开箱即用程度：
    运行时 (.NET)    已内嵌
    ffmpeg           $($(if ($Ffmpeg) { '已内嵌' } else { '❌ 未内嵌，需自备' }))
    设备端二进制      已内嵌（运行时自动推送到设备）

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

"@ -ForegroundColor Gray
