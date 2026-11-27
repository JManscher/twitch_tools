# Builds publish/ — CharityAlerts.exe (Native AOT, no runtime
# needed) plus the .cmd launchers. Copy that folder to the streaming PC.
# Needs the .NET 10 SDK and Visual Studio Build Tools with the C++ workload.

$ErrorActionPreference = 'Stop'
# The AOT linker lookup shells out to vswhere.exe and expects it on PATH.
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"
dotnet publish "$PSScriptRoot" -nologo -o "$PSScriptRoot\publish"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Published to $PSScriptRoot\publish"
