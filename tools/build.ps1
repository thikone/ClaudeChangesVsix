# Builds the Claude Changes VSIX and optionally installs it.
#
#   pwsh -File tools\build.ps1                       # build only -> src\bin\<Configuration>\net472\ClaudeChanges.vsix
#   pwsh -File tools\build.ps1 -Install Exp          # (re)install into the experimental instance (devenv /rootsuffix Exp)
#   pwsh -File tools\build.ps1 -Install Normal       # install into the normal VS; all VS windows must be closed
#   pwsh -File tools\build.ps1 -Install Normal -Uninstall
#
# Finds Visual Studio with vswhere (any edition with the VS SDK, version 17.14 to 18.x).
# Never passes /shutdownprocesses: closing someone's Visual Studio is their decision.
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [ValidateSet('None', 'Exp', 'Normal')][string]$Install = 'None',
    [switch]$Uninstall,
    [string]$VsVersionRange = '[17.14,19.0)'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\ClaudeChanges.csproj'
$vsixId = ([xml](Get-Content -LiteralPath (Join-Path $repo 'src\source.extension.vsixmanifest') -Raw)).PackageManifest.Metadata.Identity.Id

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) { throw "vswhere not found ($vswhere). Is Visual Studio installed?" }
$vs = & $vswhere -version $VsVersionRange -latest -prerelease -requires Microsoft.VisualStudio.Component.VSSDK -format json | ConvertFrom-Json | Select-Object -First 1
if (-not $vs) { throw "No Visual Studio $VsVersionRange with the 'Visual Studio extension development' workload (VSSDK) found." }
Write-Host "Visual Studio: $($vs.displayName) $($vs.installationVersion) at $($vs.installationPath)"
$msbuild = Join-Path $vs.installationPath 'MSBuild\Current\Bin\MSBuild.exe'
$installer = Join-Path $vs.installationPath 'Common7\IDE\VSIXInstaller.exe'

function Invoke-VsixInstaller([string[]]$InstallerArgs) {
    $p = Start-Process -FilePath $installer -ArgumentList $InstallerArgs -Wait -PassThru
    $p.ExitCode
}

if (-not $Uninstall) {
    & $msbuild $project -restore "/p:Configuration=$Configuration" /p:DeployExtension=false /nologo /v:m
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
}
$vsix = Join-Path $repo "src\bin\$Configuration\net472\ClaudeChanges.vsix"
if (-not $Uninstall) { Write-Host "VSIX: $vsix" }
if ($Install -eq 'None') { return }

$common = @('/quiet', "/instanceIds:$($vs.instanceId)")
if ($Install -eq 'Exp') { $common += '/rootSuffix:Exp' }
elseif (Get-Process devenv -ErrorAction SilentlyContinue) {
    throw 'Close all Visual Studio windows first (the installer cannot update a running VS, and this script will not close it).'
}

# VSIXInstaller exit codes: 0 = ok, 1002 = already installed / not installed (for /u).
$u = Invoke-VsixInstaller ($common + "/u:$vsixId")
if ($Uninstall) { Write-Host "Uninstall exit code: $u"; return }
$i = Invoke-VsixInstaller ($common + "`"$vsix`"")
if ($i -ne 0) { throw "VSIXInstaller failed with exit code $i (log: %TEMP%\dd_VSIXInstaller_*.log)." }
Write-Host "Installed into the $(if ($Install -eq 'Exp') { 'experimental' } else { 'normal' }) instance. Start it with: devenv$(if ($Install -eq 'Exp') { ' /rootsuffix Exp' })"
