#Requires -Version 7
<#
.SYNOPSIS
    Builds the Musicaar Jellyfin plugin and packages it for a Jellyfin plugin repository.

.DESCRIPTION
    Publishes the plugin in Release, zips the plugin dll together with a meta.json into
    artifacts/musicaar_<version>.zip and writes (or updates) artifacts/manifest.json, the
    repository manifest Jellyfin reads from Dashboard -> Plugins -> Repositories.
    Name, version, targetAbi, texts and changelog come from build.yaml.

.PARAMETER SourceBaseUrl
    Where the zip will be downloadable from, without the file name: the version's sourceUrl
    is "<SourceBaseUrl>/musicaar_<version>.zip" (e.g. a release's download folder).

.EXAMPLE
    ./scripts/package.ps1 -SourceBaseUrl https://example.invalid/releases/download/v0.1.0.0
#>
param(
    [Parameter(Mandatory = $true)]
    [string] $SourceBaseUrl
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'Jellyfin.Plugin.Musicaar/Jellyfin.Plugin.Musicaar.csproj'
$artifacts = Join-Path $root 'artifacts'

# --- build.yaml (flat keys, "quoted" scalars, folded ">" blocks, "- item" lists) ---
function Read-BuildYaml([string] $path) {
    $result = [ordered]@{}
    $key = $null
    $mode = $null
    foreach ($line in Get-Content -LiteralPath $path) {
        if ($line -match '^---\s*$' -or $line -match '^\s*#') { continue }
        if ($line -match '^([A-Za-z]+):\s*(.*)$') {
            $key = $Matches[1]
            $value = $Matches[2].Trim()
            if ($value -eq '>' -or $value -eq '|') { $mode = 'block'; $result[$key] = '' }
            elseif ($value -eq '') { $mode = 'list'; $result[$key] = @() }
            else { $mode = $null; $result[$key] = $value.Trim('"', "'") }
        }
        elseif ($mode -eq 'list' -and $line -match '^\s*-\s*(.+)$') {
            $result[$key] += $Matches[1].Trim().Trim('"', "'")
        }
        elseif ($mode -eq 'block' -and $line.Trim() -ne '') {
            $result[$key] = ($result[$key] + ' ' + $line.Trim()).Trim()
        }
    }
    return $result
}

$meta = Read-BuildYaml (Join-Path $root 'build.yaml')
$version = $meta.version
$zipName = "musicaar_$version.zip"
$timestamp = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)

# --- build ---
$publishDir = Join-Path $artifacts 'publish'
$stageDir = Join-Path $artifacts 'stage'
Remove-Item -LiteralPath $publishDir, $stageDir -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish $project -c Release -o $publishDir -p:Version=$version
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# --- zip: the plugin dll(s) listed in build.yaml + meta.json ---
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
foreach ($artifact in $meta.artifacts) {
    Copy-Item -LiteralPath (Join-Path $publishDir $artifact) -Destination $stageDir
}

# meta.json as Jellyfin's PluginManifest reads it from the plugin folder (manual installs).
$pluginMeta = [ordered]@{
    category    = $meta.category
    changelog   = $meta.changelog
    description = $meta.description
    guid        = $meta.guid
    name        = $meta.name
    overview    = $meta.overview
    owner       = $meta.owner
    targetAbi   = $meta.targetAbi
    timestamp   = $timestamp
    version     = $version
    status      = 'Active'
    autoUpdate  = $false
    imagePath   = ''
    assemblies  = @()
}
$pluginMeta | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $stageDir 'meta.json') -Encoding utf8NoBOM

$zipPath = Join-Path $artifacts $zipName
Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $zipPath)
$checksum = (Get-FileHash -LiteralPath $zipPath -Algorithm MD5).Hash.ToLowerInvariant()

# --- repository manifest: keep the other versions, replace this one ---
$manifestPath = Join-Path $artifacts 'manifest.json'
$versions = @()
if (Test-Path -LiteralPath $manifestPath) {
    $existing = @(Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json) | Where-Object { $_.guid -eq $meta.guid } | Select-Object -First 1
    if ($existing) { $versions = @($existing.versions | Where-Object { $_.version -ne $version }) }
}
$versions = @([ordered]@{
        version   = $version
        changelog = $meta.changelog
        targetAbi = $meta.targetAbi
        sourceUrl = $SourceBaseUrl.TrimEnd('/') + '/' + $zipName
        checksum  = $checksum
        timestamp = $timestamp
    }) + $versions
$versions = @($versions | Sort-Object -Property { [version] $_.version } -Descending)

$manifest = @([ordered]@{
        guid        = $meta.guid
        name        = $meta.name
        description = $meta.description
        overview    = $meta.overview
        owner       = $meta.owner
        category    = $meta.category
        versions    = $versions
    })
ConvertTo-Json -InputObject $manifest -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM

Remove-Item -LiteralPath $publishDir, $stageDir -Recurse -Force
Write-Host "Packaged $zipPath (md5 $checksum)"
Write-Host "Manifest  $manifestPath"
