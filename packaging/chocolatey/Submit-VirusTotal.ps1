#Requires -Version 7.0
<#
.SYNOPSIS
  Ensures a release zip is known to VirusTotal before Chocolatey Package Scanner runs.

.NOTES
  Chocolatey's scanner cannot upload files over 200MB. If the SHA-256 is already in
  VirusTotal (from a prior upload), it reuses those results instead of failing with a
  size exemption. See https://github.com/chocolatey/home/issues/48
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)]
  [string] $ZipPath,

  [Parameter(Mandatory = $true)]
  [string] $ApiKey,

  [int] $TimeoutMinutes = 20,

  [int] $PollSeconds = 30
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ZipPath)) {
  throw "File not found: $ZipPath"
}

if ([string]::IsNullOrWhiteSpace($ApiKey)) {
  throw 'VirusTotal API key is empty.'
}

$fileInfo = Get-Item -LiteralPath $ZipPath
$sizeMb = [math]::Round($fileInfo.Length / 1MB, 2)
if ($fileInfo.Length -gt (650MB)) {
  throw "VirusTotal rejects files over 650MB; this file is ${sizeMb}MB."
}

$sha256 = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "VirusTotal: $ZipPath ($sizeMb MB), SHA256=$sha256"

$headers = @{
  'x-apikey' = $ApiKey
  'accept'   = 'application/json'
}

function Get-VtFileReport {
  param([string] $Hash)
  try {
    return Invoke-RestMethod -Method Get -Uri "https://www.virustotal.com/api/v3/files/$Hash" -Headers $headers
  }
  catch {
    $status = $null
    if ($_.Exception.Response) {
      $status = [int]$_.Exception.Response.StatusCode
    }
    if ($status -eq 404) {
      return $null
    }
    throw
  }
}

function Get-VtStatCount {
  param($Stats, [string] $Name)
  $prop = $Stats.PSObject.Properties[$Name]
  if (-not $prop) {
    return 0
  }
  return [int]$prop.Value
}

function Test-VtAnalysisComplete {
  param($FileReport)
  if (-not $FileReport) {
    return $false
  }
  $stats = $FileReport.data.attributes.last_analysis_stats
  if (-not $stats) {
    return $false
  }
  # A completed report has at least one engine result bucket populated.
  $names = @(
    'malicious', 'suspicious', 'undetected', 'harmless',
    'timeout', 'type-unsupported', 'confirmed-timeout', 'failure'
  )
  $total = 0
  foreach ($name in $names) {
    $total += Get-VtStatCount -Stats $stats -Name $name
  }
  return $total -gt 0
}

function Write-VtStats {
  param($FileReport)
  $stats = $FileReport.data.attributes.last_analysis_stats
  $link = "https://www.virustotal.com/gui/file/$sha256"
  Write-Host ("VirusTotal results: malicious={0} suspicious={1} undetected={2} harmless={3} timeout={4}" -f `
      $stats.malicious, $stats.suspicious, $stats.undetected, $stats.harmless, $stats.timeout)
  Write-Host "VirusTotal report: $link"
}

$existing = Get-VtFileReport -Hash $sha256
if (Test-VtAnalysisComplete $existing) {
  Write-Host 'VirusTotal already has a completed analysis for this SHA-256; skipping upload.'
  Write-VtStats $existing
  return
}

function Send-VtLargeFileUpload {
  param(
    [string] $UploadUrl,
    [string] $Path,
    [string] $ApiKey
  )

  # VirusTotal's one-time upload URL (App Engine) rejects some multipart encodings
  # that PowerShell -Form / MultipartFormDataContent produce ("Malformed multipart body"),
  # especially around Content-Disposition filename*. curl's -F form is accepted.
  $curl = Get-Command -Name curl.exe -ErrorAction SilentlyContinue
  if (-not $curl) {
    throw 'curl.exe is required to upload large files to VirusTotal.'
  }

  $responsePath = Join-Path ([System.IO.Path]::GetTempPath()) ("vt-upload-{0}.json" -f [guid]::NewGuid().ToString('n'))
  $fileName = [System.IO.Path]::GetFileName($Path)
  # Quote the path for curl's multipart file source; keep filename ASCII-simple.
  $form = 'file=@"{0}";filename={1};type=application/octet-stream' -f $Path, $fileName
  $curlArgs = @(
    '--silent',
    '--show-error',
    '--location',
    '-X', 'POST',
    '--url', $UploadUrl,
    '-H', "x-apikey: $ApiKey",
    '-F', $form,
    '--max-time', '1800',
    '--output', $responsePath,
    '--write-out', '%{http_code}'
  )

  try {
    $httpCode = & $curl.Source @curlArgs
    if ($LASTEXITCODE -ne 0) {
      $errBody = if (Test-Path -LiteralPath $responsePath) { Get-Content -LiteralPath $responsePath -Raw } else { '' }
      throw "curl VirusTotal upload failed (exit $LASTEXITCODE, http $httpCode): $errBody"
    }

    $body = Get-Content -LiteralPath $responsePath -Raw
    if ([string]::IsNullOrWhiteSpace($body)) {
      throw "VirusTotal upload returned an empty body (http $httpCode)."
    }
    if ($httpCode -notmatch '^2\d\d$') {
      throw "VirusTotal upload failed (http $httpCode): $body"
    }

    return ($body | ConvertFrom-Json)
  }
  finally {
    Remove-Item -LiteralPath $responsePath -Force -ErrorAction SilentlyContinue
  }
}

Write-Host 'Requesting VirusTotal large-file upload URL...'
$uploadUrlResponse = Invoke-RestMethod -Method Get -Uri 'https://www.virustotal.com/api/v3/files/upload_url' -Headers $headers
$uploadUrl = [string]$uploadUrlResponse.data
if ([string]::IsNullOrWhiteSpace($uploadUrl)) {
  throw 'VirusTotal did not return an upload URL.'
}

Write-Host "Uploading to VirusTotal ($sizeMb MB)..."
$uploadResult = Send-VtLargeFileUpload -UploadUrl $uploadUrl -Path $ZipPath -ApiKey $ApiKey
$analysisId = [string]$uploadResult.data.id
if ([string]::IsNullOrWhiteSpace($analysisId)) {
  throw 'VirusTotal upload did not return an analysis id.'
}
Write-Host "VirusTotal analysis id: $analysisId"

$deadline = [datetime]::UtcNow.AddMinutes($TimeoutMinutes)
$analysisStatus = 'unknown'
do {
  Start-Sleep -Seconds $PollSeconds
  $analysis = Invoke-RestMethod -Method Get -Uri "https://www.virustotal.com/api/v3/analyses/$analysisId" -Headers $headers
  $analysisStatus = [string]$analysis.data.attributes.status
  Write-Host "VirusTotal analysis status: $analysisStatus"

  if ($analysisStatus -eq 'completed') {
    break
  }

  if ([datetime]::UtcNow -ge $deadline) {
    throw "Timed out after $TimeoutMinutes minutes waiting for VirusTotal analysis (last status: $analysisStatus)."
  }
} while ($true)

$final = Get-VtFileReport -Hash $sha256
if (-not (Test-VtAnalysisComplete $final)) {
  throw 'VirusTotal analysis completed but no file report with stats was found.'
}

Write-VtStats $final
