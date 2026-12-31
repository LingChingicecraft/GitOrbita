# 校验 D15（目录与测试归属）。
# 用法：pwsh tools/ci/verify-layout.ps1 [-Root <repo>]

param(
    [string]$Root = ''
)

$ErrorActionPreference = 'Stop'

if (-not $Root) {
    $Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
}
$Root = (Resolve-Path $Root).Path.TrimEnd('\', '/')

$violations = New-Object System.Collections.Generic.List[string]
function Add-Violation([string]$message) {
    $script:violations.Add($message)
}

function Get-RelativePath([string]$full) {
    $r = $full.Substring($Root.Length).TrimStart('\', '/')
    return $r.Replace('\', '/')
}

# ---------------------------------------------------------------- projects
$projects = @(Get-ChildItem -LiteralPath $Root -Recurse -Filter *.csproj -File |
    Where-Object {
        $_.FullName -notmatch '\\(bin|obj)\\' -and
        $_.FullName -notmatch '\\tools\\' -and
        $_.FullName -notmatch '\\DeveloperDocuments\\'
    })

$refs = @{}
$projectSet = @{}
foreach ($p in $projects) {
    $projectSet[$p.FullName] = $true
    $text = Get-Content -LiteralPath $p.FullName -Raw
    $list = New-Object System.Collections.Generic.List[string]
    foreach ($m in [regex]::Matches($text, '<ProjectReference\s+Include="([^"]+)"')) {
        $resolved = [System.IO.Path]::GetFullPath((Join-Path $p.DirectoryName $m.Groups[1].Value))
        $list.Add($resolved)
    }
    $refs[$p.FullName] = $list
}

function Get-Closure([string]$start) {
    $seen = @{}
    $queue = New-Object System.Collections.Generic.Queue[string]
    $seen[$start] = $true
    $queue.Enqueue($start)
    while ($queue.Count -gt 0) {
        $cur = $queue.Dequeue()
        if (-not $refs.ContainsKey($cur)) { continue }
        foreach ($r in $refs[$cur]) {
            if (-not $seen.ContainsKey($r)) {
                $seen[$r] = $true
                $queue.Enqueue($r)
            }
        }
    }
    return $seen
}

# ------------------------------------------------- 1) 本地测试的引用闭包
foreach ($p in $projects) {
    $dir = $p.Directory
    if ($dir.Name -ne 'tests') { continue }
    if ($dir.Parent.FullName.TrimEnd('\', '/') -eq $Root) { continue }   # 根 tests，稍后单独校验

    $ownerProject = Get-ChildItem -LiteralPath $dir.Parent.FullName -Filter *.csproj -File |
        Select-Object -First 1
    if (-not $ownerProject) {
        Add-Violation "$(Get-RelativePath $p.FullName): 所在工程目录没有主工程 csproj"
        continue
    }

    $closure = Get-Closure $ownerProject.FullName
    foreach ($r in $refs[$p.FullName]) {
        if (-not $closure.ContainsKey($r)) {
            Add-Violation ("{0}: 引用了 {1}，不在 {2} 的依赖闭包内（D15.5）" -f `
                (Get-RelativePath $p.FullName), (Get-RelativePath $r), (Get-RelativePath $ownerProject.FullName))
        }
    }
}

# ------------------------------------------------- 2) 根 tests 必须是产品级验收
$referenced = @{}
foreach ($p in $projects) {
    foreach ($r in $refs[$p.FullName]) { $referenced[$r] = $true }
}

foreach ($p in $projects) {
    $dir = $p.Directory
    if ($dir.Name -ne 'tests') { continue }
    if ($dir.Parent.FullName.TrimEnd('\', '/') -ne $Root) { continue }

    $hasTop = $false
    foreach ($r in $refs[$p.FullName]) {
        if (-not $referenced.ContainsKey($r)) { $hasTop = $true }
    }
    if (-not $hasTop) {
        Add-Violation ("{0}: 根 tests 必须引用拓扑根工程（T1/T2/T3），当前没有（D15.4）" -f `
            (Get-RelativePath $p.FullName))
    }
}

# ------------------------------------------------- 3) 有 tests/ 的工程必须排除
foreach ($p in $projects) {
    $testsDir = Join-Path $p.Directory.FullName 'tests'
    if (-not (Test-Path -LiteralPath $testsDir)) { continue }
    $text = Get-Content -LiteralPath $p.FullName -Raw
    if ($text -notmatch 'Compile\s+Remove="tests/') {
        Add-Violation ("{0}: 存在 tests/ 子目录但缺少 <Compile Remove=""tests/**/*.cs"" />（D15.3）" -f `
            (Get-RelativePath $p.FullName))
    }
}

# ------------------------------------------------- 4) 根目录白名单
$allowedDirs = @(
    'Repository', 'History', 'Worldline', 'Exam', 'Layout', 'Protocol', 'Desktop',
    'Enclave', 'docs', 'tools', 'scripts', 'tests', 'DeveloperDocuments'
)
$allowedFiles = @(
    'GitOrbita.sln', 'global.json',
    'Directory.Build.props', 'Directory.Packages.props',
    'BUILD-WARNING.md', 'README.md', 'LICENSE', 'THIRD-PARTY-NOTICES',
    '.gitignore', '.gitattributes', 'starmap.json', 'run-starmap.bat',
    'NOTICE.md', '三档判定.md'
)
$ignoredDirs = @('.git', '.vs', '.idea', 'bin', 'obj', 'TestResults', 'artifacts')

foreach ($item in Get-ChildItem -LiteralPath $Root -Force) {
    if ($ignoredDirs -contains $item.Name) { continue }
    if ($item.Name.StartsWith('.')) { continue }          # 点文件/点目录
    if ($item.PSIsContainer) {
        if ($allowedDirs -notcontains $item.Name) {
            Add-Violation "根目录出现未允许的目录：$($item.Name)（D15.1）"
        }
    }
    else {
        if ($allowedFiles -notcontains $item.Name) {
            Add-Violation "根目录出现未允许的文件：$($item.Name)（D15.1）"
        }
    }
}

# ---------------------------------------------------------------- report
if ($violations.Count -eq 0) {
    Write-Host "OK: D15 布局与引用闭包校验通过（$($projects.Count) 个工程）。"
    exit 0
}

Write-Host "FAIL: 发现 $($violations.Count) 处违反 D15："
foreach ($v in $violations) { Write-Host "  - $v" }
exit 1
