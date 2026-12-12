<#
  Istanbul icin cevrimdisi harita verisini hazirlar (bir kez calistirilir, internet gerekir).

  Indirdikleri:
    1. Resmi protomaps/go-pmtiles surumu (sabit surum) -> web/scripts/.bin/pmtiles
    2. Protomaps gunluk yapisindan Istanbul kesiti    -> web/public/map/istanbul.pmtiles   (git'e GIRMEZ)
    3. Taban harita yazi tipleri (glyph) ve sprite'lar -> web/public/map/fonts, web/public/map/sprites

  Calisma zamaninda hicbir dis sunucuya istek atilmaz: harita yalnizca /map/ altindaki bu dosyalari kullanir.

  Kullanim:  pwsh web/scripts/fetch-map.ps1 [-BuildDate 20261212] [-Bbox "27.9,40.8,29.95,41.6"] [-MaxZoom 14]
#>
param(
  [string]$BuildDate = '',
  [string]$Bbox = '27.9,40.8,29.95,41.6',
  [int]$MaxZoom = 14,
  [string]$PmtilesVersion = '1.31.2'
)
$ErrorActionPreference = 'Stop'
$web = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $PSScriptRoot '.bin'
$out = Join-Path $web 'public/map'
New-Item -ItemType Directory -Force $bin, $out | Out-Null

# 1) pmtiles CLI (resmi release)
$isWin = $env:OS -eq 'Windows_NT'
$exe = Join-Path $bin ($(if ($isWin) { 'pmtiles.exe' } else { 'pmtiles' }))
if (-not (Test-Path $exe)) {
  if ($isWin) { $asset = "go-pmtiles_${PmtilesVersion}_Windows_x86_64.zip" }
  elseif ($IsMacOS) { $asset = "go-pmtiles_${PmtilesVersion}_Darwin_x86_64.tar.gz" }
  else { $asset = "go-pmtiles_${PmtilesVersion}_Linux_x86_64.tar.gz" }
  $url = "https://github.com/protomaps/go-pmtiles/releases/download/v$PmtilesVersion/$asset"
  $tmp = Join-Path $bin $asset
  Write-Host "pmtiles indiriliyor: $url"
  Invoke-WebRequest $url -OutFile $tmp
  if ($asset.EndsWith('.zip')) { Expand-Archive $tmp -DestinationPath $bin -Force } else { tar -xzf $tmp -C $bin }
  Remove-Item $tmp
}

# 2) Istanbul kesiti (resmi Protomaps gunluk yapisi)
if (-not $BuildDate) { $BuildDate = (Get-Date).ToUniversalTime().AddDays(-1).ToString('yyyyMMdd') }
$source = "https://build.protomaps.com/$BuildDate.pmtiles"
$target = Join-Path $out 'istanbul.pmtiles'
Write-Host "Kesit cikariliyor: $source  bbox=$Bbox  maxzoom=$MaxZoom"
& $exe extract $source $target --bbox=$Bbox --maxzoom=$MaxZoom
if ($LASTEXITCODE -ne 0) { throw 'pmtiles extract basarisiz' }
$mb = [math]::Round((Get-Item $target).Length / 1MB, 1)
Write-Host "Yazildi: $target ($mb MB)"

# 3) Yazi tipleri (glyph) ve sprite'lar: protomaps/basemaps-assets
$assets = 'https://raw.githubusercontent.com/protomaps/basemaps-assets/main'
$fonts = 'Noto Sans Regular', 'Noto Sans Medium', 'Noto Sans Italic'
$ranges = '0-255', '256-511', '512-767', '7680-7935'   # Latin + Turkce harfler (ğ ş İ ı ...)
foreach ($f in $fonts) {
  $dir = Join-Path $out "fonts/$f"
  New-Item -ItemType Directory -Force $dir | Out-Null
  foreach ($r in $ranges) {
    Invoke-WebRequest ("$assets/fonts/" + [uri]::EscapeDataString($f) + "/$r.pbf") -OutFile (Join-Path $dir "$r.pbf")
  }
}
$sdir = Join-Path $out 'sprites/v4'
New-Item -ItemType Directory -Force $sdir | Out-Null
foreach ($theme in 'light', 'dark') {
  foreach ($suffix in '.json', '.png', '@2x.json', '@2x.png') {
    Invoke-WebRequest "$assets/sprites/v4/$theme$suffix" -OutFile (Join-Path $sdir "$theme$suffix")
  }
}
Write-Host 'Tamam. Harita dosyalari web/public/map altinda.'
