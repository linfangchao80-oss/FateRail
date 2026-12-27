# PowerShell 7 + .NET 10 SDK on Windows x64. Supply the portable StarRail/pwsh folder.
param([Parameter(Mandatory)][string]$PwshDir)
$ErrorActionPreference="Stop"
Set-Location $PSScriptRoot
if (!(Test-Path "$PwshDir/pwsh.exe")) {throw "Provide the folder containing pwsh.exe"}
if (Test-Path dist) {throw "Move the previous dist folder before building."}
New-Item -Type Directory dist,dist/StarRail | Out-Null
dotnet publish ui-winui3/GenshinMulti.App.csproj -c Release -o dist/app
if ($LASTEXITCODE) {throw "Build failed"}
Copy-Item lib,Run-MultiDaily.ps1,*.cmd,*.txt dist -Recurse
Copy-Item accounts.template.json dist/accounts.json
Copy-Item StarRail/lib,StarRail/core dist/StarRail -Recurse
Copy-Item StarRail/accounts.template.json dist/StarRail/accounts.json
Copy-Item -LiteralPath $PwshDir -Destination dist/StarRail/pwsh -Recurse
