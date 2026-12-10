# Desktop 冒烟：用临时小仓库启动真实桌面程序并截图。
# 用法：pwsh tools/ci/smoke-desktop.ps1 [-Root <repo>] [-Configuration Release] [-ScreenshotPath <png>]

param(
    [string]$Root = '',
    [string]$Configuration = 'Release',
    [string]$ScreenshotPath = ''
)

$ErrorActionPreference = 'Stop'
$env:GIT_TERMINAL_PROMPT = '0'

if (-not $Root) {
    $Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
}
$Root = (Resolve-Path $Root).Path.TrimEnd('\', '/')

$exe = Join-Path $Root "Desktop\bin\$Configuration\net10.0\GitOrbita.Desktop.exe"
if (-not (Test-Path -LiteralPath $exe)) {
    throw "Desktop executable not found: $exe"
}

if (-not $ScreenshotPath) {
    $ScreenshotPath = Join-Path ([System.IO.Path]::GetTempPath()) ("gitorbita-smoke-" + [Guid]::NewGuid().ToString('N') + ".png")
}
$ScreenshotPath = [System.IO.Path]::GetFullPath($ScreenshotPath)
$screenshotDirectory = Split-Path -Parent $ScreenshotPath
if ($screenshotDirectory) {
    New-Item -ItemType Directory -Path $screenshotDirectory -Force | Out-Null
}

$repo = Join-Path ([System.IO.Path]::GetTempPath()) ("gitorbita-smoke-repo-" + [Guid]::NewGuid().ToString('N'))
$stdout = Join-Path ([System.IO.Path]::GetTempPath()) ("gitorbita-smoke-" + [Guid]::NewGuid().ToString('N') + ".out")
$stderr = Join-Path ([System.IO.Path]::GetTempPath()) ("gitorbita-smoke-" + [Guid]::NewGuid().ToString('N') + ".err")

try {
    New-Item -ItemType Directory -Path $repo -Force | Out-Null
    & git -C $repo init -q
    if ($LASTEXITCODE -ne 0) { throw 'git init failed' }
    & git -C $repo config user.name 'GitOrbita Smoke'
    & git -C $repo config user.email 'smoke@example.invalid'
    & git -C $repo config commit.gpgsign false
    Set-Content -LiteralPath (Join-Path $repo 'README.md') -Value '# Smoke' -Encoding utf8
    & git -C $repo add README.md
    & git -C $repo commit -q -m 'initial'
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed' }

    $process = Start-Process `
        -FilePath $exe `
        -ArgumentList @('--repo', $repo, '--screenshot', $ScreenshotPath) `
        -WorkingDirectory (Split-Path -Parent $exe) `
        -RedirectStandardOutput $stdout `
        -RedirectStandardError $stderr `
        -PassThru

    if (-not $process.WaitForExit(60000)) {
        try { $process.Kill($true) } catch { }
        throw 'Desktop smoke timed out after 60s'
    }

    $process.Refresh()
    $exitCode = $process.ExitCode
    $outText = if (Test-Path -LiteralPath $stdout) { Get-Content -LiteralPath $stdout -Raw } else { '' }
    $errText = if (Test-Path -LiteralPath $stderr) { Get-Content -LiteralPath $stderr -Raw } else { '' }
    Write-Host $outText
    if ($errText) { Write-Host $errText }

    if ($null -ne $exitCode -and $exitCode -ne 0) {
        throw "Desktop smoke exited with code $exitCode"
    }

    if (-not (Test-Path -LiteralPath $ScreenshotPath)) {
        throw "Screenshot was not created: $ScreenshotPath"
    }

    $screenshot = Get-Item -LiteralPath $ScreenshotPath
    if ($screenshot.Length -lt 10000) {
        throw "Screenshot looks empty: $($screenshot.Length) bytes"
    }

    $bytes = [System.IO.File]::ReadAllBytes($ScreenshotPath)
    $pngSignature = [byte[]](0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
    for ($i = 0; $i -lt $pngSignature.Length; $i++) {
        if ($bytes[$i] -ne $pngSignature[$i]) {
            throw 'Screenshot is not a PNG file'
        }
    }

    if ($outText -notmatch 'SCREENSHOT\s+') {
        throw 'Desktop did not report a successful screenshot'
    }

    Write-Host "Desktop smoke OK: $($screenshot.Length) bytes -> $ScreenshotPath"
}
finally {
    try { Remove-Item -LiteralPath $repo -Recurse -Force } catch { }
    Remove-Item -LiteralPath $stdout, $stderr -Force -ErrorAction SilentlyContinue
}
