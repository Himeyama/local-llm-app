[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,
    [string]$HsisSource,
    [string]$ServerExe,
    [switch]$SelectServerExe,
    [switch]$SkipBuild,
    [switch]$Help
)
$ErrorActionPreference = 'Stop'
if ($Help) {
    Write-Output @'
Usage: .\Build-Installer.ps1 [-Version <version>] [-HsisSource <path>]
                             [-ServerExe <path>] [-SkipBuild] [-Help]

  -Version     Application version (must match LocalLlm.Gui.csproj).
  -HsisSource  Path to the pinned hsis source checkout.
  -ServerExe   Include the specified local-rocm.exe in the installer.
  -SelectServerExe  Choose local-rocm.exe using a file picker.
  -SkipBuild   Reuse the built hsis binary; the GUI is still published.
  -Help        Display this help without building the installer.

Examples:
  .\Build-Installer.ps1
  .\Build-Installer.ps1 -ServerExe .\runtime\native\local-rocm.exe
  .\Build-Installer.ps1 -SelectServerExe
'@
    return
}
$arguments = @((Join-Path $PSScriptRoot 'Packaging\build_installer.py'))
if ($Version) { $arguments += @('--version', $Version) }
if ($HsisSource) { $arguments += @('--hsis-source', $HsisSource) }
if ($ServerExe) { $arguments += @('--server-exe', $ServerExe) }
if ($SkipBuild) { $arguments += '--skip-build' }
& python @arguments
if ($LASTEXITCODE -ne 0) { throw 'インストーラーの作成に失敗しました。' }
