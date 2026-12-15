#Requires -Version 5.1
<#
.SYNOPSIS
  Submits VideoAbridge to microsoft/winget-pkgs for a GitHub Release zip.

.NOTES
  Auth: set env WINGET_CREATE_GITHUB_TOKEN to a classic GitHub PAT with public_repo
  (fine-grained tokens are not supported by WingetCreate).

  First publish fills packaging/winget templates and runs `wingetcreate submit`.
  Later versions use `wingetcreate update ... --submit` so moderator edits are kept.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)]
  [string] $Version,

  [string] $ZipPath = '',

  [string] $PackageIdentifier = 'IgnacioCalvo.VideoAbridge',

  [string] $PackagingDir = (Split-Path -Parent $MyInvocation.MyCommand.Definition),

  [string] $OutputDirectory = (Join-Path ([System.IO.Path]::GetTempPath()) 'videoabridge-winget'),

  [string] $WingetCreateUrl = 'https://aka.ms/wingetcreate/latest',

  [switch] $SkipSubmit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Version = $Version.TrimStart('v', 'V')
if ([string]::IsNullOrWhiteSpace($Version)) {
  throw 'Version is empty.'
}

$tag = "v$Version"
$zipName = "VideoAbridge-$tag-win-x64.zip"
$installerUrl = "https://github.com/icalvo/VideoAbridge/releases/download/$tag/$zipName"

$token = [string] $env:WINGET_CREATE_GITHUB_TOKEN
if (-not $SkipSubmit -and [string]::IsNullOrWhiteSpace($token)) {
  throw 'Environment variable WINGET_CREATE_GITHUB_TOKEN is not set (classic PAT with public_repo).'
}

function Get-ReleaseDate {
  param([string] $ReleaseTag)
  if (Get-Command gh -ErrorAction SilentlyContinue) {
    $published = & gh release view $ReleaseTag --json publishedAt --jq .publishedAt 2>$null
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($published)) {
      return ([datetime]$published).ToString('yyyy-MM-dd')
    }
  }
  return (Get-Date).ToString('yyyy-MM-dd')
}

function Test-WingetPackageExists {
  param([string] $Id)
  $parts = $Id.Split('.')
  if ($parts.Length -lt 2) {
    return $false
  }
  $publisher = $parts[0]
  $name = $parts[1]
  $letter = $publisher.Substring(0, 1).ToLowerInvariant()
  $apiUrl = "https://api.github.com/repos/microsoft/winget-pkgs/contents/manifests/$letter/$publisher/$name"
  try {
    Invoke-RestMethod -Uri $apiUrl -Headers @{ 'User-Agent' = 'VideoAbridge-winget-publish' } | Out-Null
    return $true
  }
  catch {
    $resp = $_.Exception.Response
    if ($resp -and [int]$resp.StatusCode -eq 404) {
      return $false
    }
    throw
  }
}

function Install-WingetCreate {
  param([string] $Directory)
  New-Item -ItemType Directory -Path $Directory -Force | Out-Null
  $exe = Join-Path $Directory 'wingetcreate.exe'
  Write-Host "Downloading WingetCreate from $WingetCreateUrl"
  & curl.exe -fsSL -o $exe $WingetCreateUrl
  if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $exe)) {
    throw "Failed to download wingetcreate.exe (exit $LASTEXITCODE)"
  }
  return $exe
}

function Resolve-ZipPath {
  param(
    [string] $ProvidedZip,
    [string] $ExpectedName,
    [string] $Url
  )
  if (-not [string]::IsNullOrWhiteSpace($ProvidedZip)) {
    if (-not (Test-Path -LiteralPath $ProvidedZip)) {
      throw "Release zip not found: $ProvidedZip"
    }
    return (Resolve-Path -LiteralPath $ProvidedZip).Path
  }

  $dest = Join-Path $OutputDirectory $ExpectedName
  New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
  Write-Host "Downloading $Url"
  & curl.exe -fsSL -L -o $dest $Url
  if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $dest)) {
    throw "Failed to download release zip (exit $LASTEXITCODE)"
  }
  return $dest
}

function Write-FilledManifests {
  param(
    [string] $SourceDir,
    [string] $DestDir,
    [hashtable] $Replacements
  )
  New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
  $files = @(
    'IgnacioCalvo.VideoAbridge.yaml',
    'IgnacioCalvo.VideoAbridge.installer.yaml',
    'IgnacioCalvo.VideoAbridge.locale.en-US.yaml'
  )
  foreach ($name in $files) {
    $src = Join-Path $SourceDir $name
    if (-not (Test-Path -LiteralPath $src)) {
      throw "Manifest template missing: $src"
    }
    $text = Get-Content -LiteralPath $src -Raw
    foreach ($key in $Replacements.Keys) {
      $text = $text.Replace($key, [string]$Replacements[$key])
    }
    if ($text -match '__[A-Z0-9_]+__') {
      throw "Unresolved placeholder in $name"
    }
    Set-Content -LiteralPath (Join-Path $DestDir $name) -Value $text -NoNewline
  }
}

$resolvedZip = Resolve-ZipPath -ProvidedZip $ZipPath -ExpectedName $zipName -Url $installerUrl
$sha256 = (Get-FileHash -LiteralPath $resolvedZip -Algorithm SHA256).Hash.ToUpperInvariant()
$releaseDate = Get-ReleaseDate -ReleaseTag $tag
Write-Host "InstallerUrl: $installerUrl"
Write-Host "SHA256: $sha256"
Write-Host "ReleaseDate: $releaseDate"

$toolsDir = Join-Path $OutputDirectory 'tools'
$wingetcreate = Install-WingetCreate -Directory $toolsDir
$packageExists = Test-WingetPackageExists -Id $PackageIdentifier
Write-Host "Package already in winget-pkgs: $packageExists"

$prTitle = "New version: $PackageIdentifier version $Version"

if ($packageExists) {
  $urlArg = "$installerUrl|x64"
  $submitArgs = @(
    'update', $PackageIdentifier,
    '--version', $Version,
    '--urls', $urlArg,
    '--prtitle', $prTitle,
    '--no-open'
  )
  if (-not $SkipSubmit) {
    $submitArgs += '--submit'
  }
  else {
    $outDir = Join-Path $OutputDirectory 'manifests'
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    $submitArgs += @('--out', $outDir)
  }

  Write-Host "Running: wingetcreate $($submitArgs -join ' ')"
  & $wingetcreate @submitArgs
  if ($LASTEXITCODE -ne 0) {
    throw "wingetcreate update failed with exit code $LASTEXITCODE"
  }
}
else {
  $manifestDir = Join-Path $OutputDirectory $Version
  Write-FilledManifests -SourceDir $PackagingDir -DestDir $manifestDir -Replacements @{
    '__VERSION__'         = $Version
    '__INSTALLER_URL__'   = $installerUrl
    '__INSTALLER_SHA256__' = $sha256
    '__RELEASE_DATE__'    = $releaseDate
  }

  if ($SkipSubmit) {
    Write-Host "SkipSubmit set; manifests written to $manifestDir"
    return
  }

  $submitArgs = @(
    'submit', $manifestDir,
    '--prtitle', $prTitle,
    '--no-open'
  )
  Write-Host "Running: wingetcreate $($submitArgs -join ' ')"
  & $wingetcreate @submitArgs
  if ($LASTEXITCODE -ne 0) {
    throw "wingetcreate submit failed with exit code $LASTEXITCODE"
  }
}

Write-Host "Submitted $PackageIdentifier $Version to winget-pkgs."
