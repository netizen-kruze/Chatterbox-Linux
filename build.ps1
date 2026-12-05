#Requires -Version 5.1
# Cross-build the Chatterbox Linux release FROM WINDOWS: one self-contained
# linux-x64 file (no Linux toolchain needed) — the .NET runtime, the
# interface and the speech natives are all inside it — written to
# releases\Chatterbox-<version>-linux-x64. The binary installs itself into
# the app grid (--install), so nothing else ships beside it. Linux never
# keeps an executable bit on a downloaded file, so the README's chmod step
# applies to every download regardless of where it was built.
#
# The release is checked and signed: <file>.manifest.json + <file>.manifest.sig
# go beside it and are uploaded with it (the in-app updater installs nothing
# without them). The private signing key is never in this repository. Its
# path comes from -SigningKey, else $env:CHATTERBOX_SIGNING_KEY, else the
# default below.
[CmdletBinding()]
param(
  [string]$Configuration = 'Release',
  [string]$SigningKey = $(if ($env:CHATTERBOX_SIGNING_KEY) { $env:CHATTERBOX_SIGNING_KEY } else { Join-Path $env:USERPROFILE 'Claude\Keys\chatterbox-release-signing.pem' }),
  # A local build that will not be published may skip signing.
  [switch]$NoSign
)
$ErrorActionPreference = 'Stop'
$proj = Join-Path $PSScriptRoot 'src\Chatterbox\Chatterbox.csproj'
[xml]$x = Get-Content $proj
$ver = ($x.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if (-not $ver) { throw 'No <Version> in the csproj.' }
if (-not $NoSign -and -not (Test-Path $SigningKey)) { throw "Signing key not found: $SigningKey (pass -SigningKey, set CHATTERBOX_SIGNING_KEY, or -NoSign for a local build)" }
$out = Join-Path $PSScriptRoot 'publish'
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
Write-Host "==> Publishing Chatterbox $ver ($Configuration, linux-x64, self-contained, single file)" -ForegroundColor Cyan
dotnet publish $proj -c $Configuration -r linux-x64 --self-contained -o $out -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

$releases = Join-Path $PSScriptRoot 'releases'
New-Item -ItemType Directory -Force $releases | Out-Null
$file = Join-Path $releases "Chatterbox-$ver-linux-x64"
Copy-Item (Join-Path $out 'Chatterbox') $file -Force

# The release must be one x86-64 ELF program, not a script or an empty file.
$head = [System.IO.File]::ReadAllBytes($file)[0..3]
if (-not ($head[0] -eq 0x7F -and $head[1] -eq 0x45 -and $head[2] -eq 0x4C -and $head[3] -eq 0x46)) {
  throw "Unexpected release file: $file is not an ELF program"
}

foreach ($ext in '.manifest.json', '.manifest.sig') { if (Test-Path ($file + $ext)) { Remove-Item -Force ($file + $ext) } }
if ($NoSign) {
  Write-Host '==> NOT signed (-NoSign): the in-app updater will refuse this file' -ForegroundColor Yellow
} else {
  $signer = Join-Path $PSScriptRoot 'tools\ReleaseSigner\ReleaseSigner.csproj'
  $shaLine = dotnet run --project $signer -c Release -- sign $file $ver $SigningKey linux-x64
  if ($LASTEXITCODE -ne 0) { throw 'signing failed' }
  # The check the app itself makes, with the key built into it.
  dotnet run --project $signer -c Release --no-build -- verify $file -
  if ($LASTEXITCODE -ne 0) { throw 'the signed file does not verify against the key built into the app' }
  Write-Host "==> Signed. Release-notes line (read by versions before 1.8.0): $shaLine" -ForegroundColor Cyan
}
$mb = [math]::Round((Get-Item $file).Length / 1MB, 1)
$sha = (Get-FileHash $file -Algorithm SHA256).Hash
Write-Host "==> Done: $file ($mb MB)" -ForegroundColor Green
Write-Host "    SHA-256: $sha"
