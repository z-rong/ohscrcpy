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
    [switch]$KeepBuild,
    # 发布成单个 exe（每次启动解包到 %TEMP%）。默认发布目录版，见第 3 节说明。
    [switch]$SingleFile
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# ── 路径约定 ─────────────────────────────────────────────────────────────────
$DesktopDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot   = Split-Path -Parent $DesktopDir
$Project    = Join-Path $DesktopDir 'OhScrcpyDesktop.csproj'
$DistDir    = Join-Path $RepoRoot   'dist'
# 目录版发布到这里；单文件版也是（-SingleFile 时）。
$PublishDir = Join-Path $DistDir    'app'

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
# 默认发布【目录版】（app\ 下一个 exe + 若干 dll），而不是单文件 exe。
#
# 为什么不再默认单文件：WPF 的单文件必须开 IncludeAllContentForSelfExtract，
# 也就是每次启动都往 %TEMP%\.net\<名字>\<随机 4 位>\ 解压约 240 个文件。
# 这条路在受限/被加固的机器上很脆 —— 实测在某个工作区里解压目录直接创建失败：
#
#     Failure processing application bundle.
#     Failed to create directory [...\Temp\.net\OhScrcpyDesktop\<xxxx>] ... Error code: 5
#
# Error code 5 = 拒绝访问，程序**根本起不来**，且发生在任何我们自己的代码之前，
# 连日志都来不及写。目录版把这个环节整个去掉，启动路径里没有任何解包。
#
# 单文件仍然保留（-SingleFile），用于需要「拷走一个文件」的分发场景；
# 但要知道这个取舍，别在受限机器上用它排查启动问题。
if ($SingleFile) {
    Write-Step '发布自包含单文件（每次启动会解包到 %TEMP%）'
    $outDir  = $PublishDir
    $outExe  = Join-Path $PublishDir 'OhScrcpyDesktop.exe'
    $publishArgs = @(
        'publish', $Project,
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:EnableCompressionInSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:IncludeAllContentForSelfExtract=true',
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-o', $PublishDir,
        '--nologo'
    )
} else {
    Write-Step '发布自包含目录版（启动无需解包）'
    $outDir  = $PublishDir
    $outExe  = Join-Path $PublishDir 'OhScrcpyDesktop.exe'
    $publishArgs = @(
        'publish', $Project,
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=false',
        '-p:IncludeAllContentForSelfExtract=false',
        '-p:IncludeNativeLibrariesForSelfExtract=false',
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-o', $PublishDir,
        '--nologo'
    )
}
if ($Ffmpeg) { $publishArgs += "-p:FfmpegPath=$Ffmpeg" }

New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null
Remove-Item -LiteralPath $outExe -Force -ErrorAction SilentlyContinue

& $Dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "发布失败（exit=$LASTEXITCODE）" }
if (-not (Test-Path -LiteralPath $outExe)) { throw "发布成功但没找到产物: $outExe" }

$outSize = [math]::Round((Get-Item -LiteralPath $outExe).Length / 1MB, 1)

# ── 4. 校验产物：两个外部资源必须真的在发布目录里 ───────────────────────────
# 它们不再内嵌，程序运行时只认 exe 同目录。少了任何一个，程序能启动但连不上，
# 所以必须在这里硬性检查并把缺的文件补上。
Write-Step '校验产物'

$devBinOut = Join-Path $PublishDir 'ohscrcpy'
if (-not (Test-Path -LiteralPath $devBinOut)) {
    # 兜底：msbuild 的 Content/CopyToPublishDirectory 在某些配置下不会带出来，
    # 这里直接补一次，确保产物自洽。
    Copy-Item -LiteralPath $devBin -Destination $devBinOut -Force
}
if (Test-Path -LiteralPath $devBinOut) {
    Write-Ok ("设备端二进制 ✓  ohscrcpy  ({0:N0} 字节)" -f (Get-Item -LiteralPath $devBinOut).Length)
} else {
    throw "发布目录里没有设备端二进制 ohscrcpy，程序会连不上。请检查 csproj 的 Content 项。"
}

$ffOut = Join-Path $PublishDir 'ffmpeg.exe'
if ($Ffmpeg) {
    if (-not (Test-Path -LiteralPath $ffOut)) {
        Copy-Item -LiteralPath $Ffmpeg -Destination $ffOut -Force
    }
    if (Test-Path -LiteralPath $ffOut) {
        Write-Ok ("ffmpeg ✓  ffmpeg.exe  ({0:N1} MB)" -f ((Get-Item -LiteralPath $ffOut).Length / 1MB))
    } else {
        throw "发布目录里没有 ffmpeg.exe。请用 -FfmpegPath 指定或检查 csproj 的 Content 项。"
    }
} else {
    Write-Warn2 '未内嵌/未附带 ffmpeg（目标机器需自备 ffmpeg.exe 或在 PATH 中）'
}

# 确认这两个文件**不是**作为内嵌资源进去的（那样又会回到运行时解包的老问题）
$builtDll = Join-Path $DesktopDir 'bin\Release\net11.0-windows\win-x64\OhScrcpyDesktop.dll'
if (Test-Path -LiteralPath $builtDll) {
    try {
        $asm = [System.Reflection.Assembly]::LoadFrom($builtDll)
        $names = $asm.GetManifestResourceNames()
        if ($names -contains 'OhScrcpyDesktop.Assets.ohscrcpy' -or
            $names -contains 'OhScrcpyDesktop.Assets.ffmpeg.exe') {
            Write-Warn2 '检测到仍有内嵌资源（会导致运行时解包到 %TEMP%），请清理 obj/bin 后重编'
        } else {
            Write-Ok '确认无内嵌资源（运行时不解包）'
        }
    } catch {
        Write-Warn2 "无法反射检查程序集: $($_.Exception.Message)"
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

    dist\app\OhScrcpyDesktop.exe

⚠ 整个 dist\app 目录一起拷走，不要只复制 exe —— 目录版依赖旁边的 dll。

发布形态：$(if ($SingleFile) { '单文件 exe（启动时解包到 %TEMP%，受限机器上可能报 Error code: 5）' } else { '目录版（启动无需解包，推荐）' })

纯 UI 操作：点左上角「+」选设备即可投屏，不需要任何参数。

开箱即用程度：
    运行时 (.NET)    已内嵌
    ffmpeg           $($(if ($Ffmpeg) { '已内嵌' } else { '❌ 未内嵌，需自备' }))
    设备端二进制      已内嵌（运行时自动推送到设备）

日志：默认只在内存里，不写文件。投屏失败时画面里直接显示执行日志，
      点「导出日志…」或按 Ctrl+L 可保存。

可选参数（一般用不到）：

    -v, --verbose        输出详细日志
        --log <文件>      启动即写日志文件（默认不写）
        --server-args <s> 追加设备端编码参数
        --decode-threads <n>  ffmpeg 解码线程数（默认 1）
        --hdc <路径>      指定 hdc 路径
    -h, --help           显示完整帮助

快捷键：

    Ctrl+T  新建标签        Ctrl+W  关闭当前标签
    Ctrl+Tab 切换标签       Ctrl+1..9  跳到第 N 个标签
    Ctrl+S  截图  Ctrl+L 导出日志   Esc  关闭窗口

"@ -ForegroundColor Gray
