# Builds the Windows release zip of Parametrus (net48 + Tekla, win-x64).
#   powershell -ExecutionPolicy Bypass -File tools\make-release.ps1 -Version 0.3.3
# Result: publish\parametrus-v<Version>_win-x64.zip (contains only the publish folder, no bin\ build output; mcp\parametrus-mcp.exe = MCP server for AI agents)
#         and, if Inno Setup (iscc) is installed, publish\parametrus-v<Version>_win-x64-setup.exe (installer: this user / all users).
# Also writes publish\SHA256SUMS. Upload all three to the GitHub release (the update check looks for *_win-x64-setup.exe).
param([Parameter(Mandatory = $true)][string]$Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'publish\win-x64'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish (Join-Path $root 'src\Parametrus\Parametrus.csproj') -c Release -f net48 -r win-x64 --self-contained false -p:Version=$Version -p:ParametrusRelease=true -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
# MCP server for AI agents (Claude Desktop, ...): self-contained single file in the folder "mcp" (no .NET runtime needed); AI agent > Connect AI agent (MCP) and the installer connect it
# -m:1: parametrus-cli is built twice here (as reference of Parametrus.Agent and of the self-contained server); in parallel both write its
# runtimeconfig.json at once and the publish fails with "used by another process"
$mcp = Join-Path $out 'mcp'
dotnet publish (Join-Path $root 'src\Parametrus.Mcp\Parametrus.Mcp.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -p:Version=$Version -m:1 -o $mcp
if ($LASTEXITCODE -ne 0) { throw "dotnet publish (parametrus-mcp) failed ($LASTEXITCODE)" }
if (-not (Test-Path (Join-Path $mcp 'parametrus-mcp.exe'))) { throw 'parametrus-mcp.exe missing in the release' }
$zip = Join-Path $root "publish\parametrus-v$($Version)_win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip -CompressionLevel Optimal
'{0}  {1:N1} MB' -f $zip, ((Get-Item $zip).Length / 1MB)

$iscc = Get-Command iscc -ErrorAction SilentlyContinue
if (-not $iscc) { $p = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'; if (Test-Path $p) { $iscc = $p } }
if ($iscc) {
    & $iscc "/DAppVersion=$Version" "/DSourceDir=$out" (Join-Path $root 'installer\parametrus.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)" }
} else { Write-Warning 'Inno Setup (iscc) not found - installer skipped (winget install JRSoftware.InnoSetup).' }
$sums = Get-ChildItem (Join-Path $root 'publish') -File | Where-Object { $_.Name -like "parametrus-v$Version*" } |
    ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name }
Set-Content -Path (Join-Path $root 'publish\SHA256SUMS') -Value $sums -Encoding ascii
$sums
