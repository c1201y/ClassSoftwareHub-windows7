# 把 ci-plugin 的 Release 产物打成 .cipx（ClassIsland 插件包 = zip）
# 用法: pwsh -File tools/pack-ci-widget.ps1
#   产出：
#     Assets/ci-widget/ClassSoftwareHub.CiWidget.cipx       ← net8（CI 2.0/2.1）
#     Assets/ci-widget/ClassSoftwareHub.CiWidget.net10.cipx ← net10（CI 2.2+，2026-12-08 新增）
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root 'ci-plugin'
$out  = Join-Path $root 'Assets\ci-widget'
New-Item -ItemType Directory $out -Force | Out-Null

$icon   = Get-ChildItem $proj -Filter 'icon.png' -File | Select-Object -First 1
$readme = Get-ChildItem $proj -Filter 'README*.md' -File | Select-Object -First 1
$manifest = Join-Path $proj 'manifest.yml'

foreach ($tfm in @('net8.0-windows', 'net10.0-windows')) {
    $bin = Join-Path $proj "bin\Release\$tfm"
    if (-not (Test-Path $bin)) { Write-Host "跳过 $tfm（没编译产物）"; continue }

    $stage = Join-Path $env:TEMP ('cipx-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $stage -Force | Out-Null
    try {
        # 运行必需的三个文件
        foreach ($n in @('ClassSoftwareHub.CiWidget.dll',
                         'ClassSoftwareHub.CiWidget.deps.json',
                         'ClassSoftwareHub.CiWidget.runtimeconfig.json')) {
            $src = Join-Path $bin $n
            if (Test-Path $src) { Copy-Item $src $stage -Force }
        }
        if ($icon)   { Copy-Item $icon.FullName   (Join-Path $stage 'icon.png')  -Force }
        if ($readme) { Copy-Item $readme.FullName (Join-Path $stage 'README.md') -Force }
        if (Test-Path $manifest) { Copy-Item $manifest (Join-Path $stage 'manifest.yml') -Force }

        $name = if ($tfm -like 'net10*') { 'ClassSoftwareHub.CiWidget.net10.cipx' }
                else                    { 'ClassSoftwareHub.CiWidget.cipx' }
        $dest = Join-Path $out $name
        if (Test-Path $dest) { Remove-Item $dest -Force }
        Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $dest -CompressionLevel Optimal
        $kb = [int]((Get-Item $dest).Length / 1024)
        Write-Host "✔ $name  ($kb KB)  ← $tfm"
    }
    finally {
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ''
Write-Host '=== Assets/ci-widget ==='
Get-ChildItem $out -File | ForEach-Object {
    Write-Host ('  {0,-42} {1,5} KB' -f $_.Name, [int]($_.Length / 1024))
}
