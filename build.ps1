# ============================================================================
#  build.ps1 —— 编译 sidecar 并组装可安装的插件目录
# ----------------------------------------------------------------------------
#  用法：
#    .\build.ps1             编译到 hw-bar\server\netmon2.exe
#    .\build.ps1 -Clean      先清理产物再编译
#
#  依赖：
#    仅需系统自带的 .NET Framework 4.x 编译器（csc.exe），无需安装 SDK
# ============================================================================

param(
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

# ---------------------------------------------------------------------------
# 定位 csc.exe
# ---------------------------------------------------------------------------
$cscCandidates = @(
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe',
    'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $csc) {
    Write-Host '[错误] 找不到 csc.exe，请确认已安装 .NET Framework 4.x' -ForegroundColor Red
    exit 1
}

Write-Host "编译器: $csc" -ForegroundColor Cyan

# ---------------------------------------------------------------------------
# 清理
# ---------------------------------------------------------------------------
$outExe = Join-Path $root 'hw-bar\server\netmon2.exe'

if ($Clean) {
    Write-Host '清理产物...' -ForegroundColor Yellow
    Remove-Item $outExe -Force -ErrorAction SilentlyContinue
    Get-ChildItem $root -Recurse -Include '*.pdb','*.obj' -File | Remove-Item -Force -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------------------
# 编译
# ---------------------------------------------------------------------------
$src = Join-Path $root 'src\NetMon.cs'
if (-not (Test-Path $src)) {
    Write-Host "[错误] 找不到源码: $src" -ForegroundColor Red
    exit 1
}

Write-Host '正在编译 sidecar...' -ForegroundColor Cyan

& $csc /nologo /target:exe /optimize+ `
        "/out:$outExe" `
        /r:System.dll `
        /r:System.Management.dll `
        $src

if ($LASTEXITCODE -ne 0) {
    Write-Host "[错误] 编译失败，退出码 $LASTEXITCODE" -ForegroundColor Red
    exit $LASTEXITCODE
}

# ---------------------------------------------------------------------------
# 校验产物
# ---------------------------------------------------------------------------
if (-not (Test-Path $outExe)) {
    Write-Host '[错误] 编译成功但产物不存在' -ForegroundColor Red
    exit 1
}

$size = [math]::Round((Get-Item $outExe).Length / 1KB, 1)
Write-Host "编译完成: hw-bar\server\netmon2.exe ($size KB)" -ForegroundColor Green

# ---------------------------------------------------------------------------
# 组装校验：确认四件套齐全
# ---------------------------------------------------------------------------
$required = @(
    'hw-bar\manifest.json',
    'hw-bar\index.html',
    'hw-bar\server\netmon2.exe'
)

Write-Host ''
Write-Host '插件文件检查:' -ForegroundColor Cyan
$missing = 0
foreach ($f in $required) {
    $full = Join-Path $root $f
    if (Test-Path $full) {
        $sz = [math]::Round((Get-Item $full).Length / 1KB, 1)
        Write-Host ("  [OK]   {0,-30} {1,7} KB" -f $f, $sz) -ForegroundColor Green
    } else {
        Write-Host ("  [缺失] {0}" -f $f) -ForegroundColor Red
        $missing++
    }
}

if ($missing -gt 0) {
    Write-Host ''
    Write-Host "有 $missing 个文件缺失" -ForegroundColor Red
    exit 1
}

Write-Host ''
Write-Host '构建成功。安装方式：' -ForegroundColor Cyan
Write-Host '  复制 hw-bar 文件夹到 %APPDATA%\OpenRevo\plugins\' -ForegroundColor White
Write-Host '  然后在 OpenRevo 控制中心启用插件' -ForegroundColor White
