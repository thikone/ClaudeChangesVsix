# Installs (or removes) the Claude Code hooks and the /vs-review command that feed the Claude Changes extension.
#
#   pwsh -File hooks\install-hooks.ps1                 # user-wide: ~/.claude/settings.json
#   pwsh -File hooks\install-hooks.ps1 -SettingsFile <repo>\.claude\settings.local.json   # one project only
#   pwsh -File hooks\install-hooks.ps1 -Uninstall
#
# The scripts are copied to <ClaudeDir>\vs-review (default ~/.claude/vs-review) and the slash command to
# <ClaudeDir>\commands\vs-review.md. Hook entries are merged into the settings file: existing entries that run
# vs-review/track.ps1 are replaced and everything else is kept. A timestamped backup of the settings file is
# written first. Running the script again updates an existing install.
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$ClaudeDir = (Join-Path $HOME '.claude'),
    [string]$SettingsFile,
    [switch]$NoSlashCommand,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 (pwsh) is required: the hooks run with pwsh.' }
if (-not (Get-Command git -ErrorAction SilentlyContinue)) { Write-Warning 'git is not on PATH: the hooks need it.' }

$ClaudeDir = [IO.Path]::GetFullPath($ClaudeDir)
if (-not $SettingsFile) { $SettingsFile = Join-Path $ClaudeDir 'settings.json' }
$SettingsFile = [IO.Path]::GetFullPath($SettingsFile)
$target = Join-Path $ClaudeDir 'vs-review'
$commandFile = Join-Path $ClaudeDir 'commands\vs-review.md'

# Path used inside hook commands. Claude Code runs hooks through a shell that expands ~; keep that form for the
# default location so settings.json stays portable between machines.
$defaultDir = [IO.Path]::GetFullPath((Join-Path $HOME '.claude'))
$scriptRef = if ($ClaudeDir -eq $defaultDir) { '~/.claude/vs-review' } else { ($target -replace '\\', '/') }

$hookDefs = [ordered]@{
    UserPromptSubmit = [ordered]@{ mode = 'Snapshot'; matcher = $null; extra = [ordered]@{ timeout = 30 } }   # synchronous: must finish before Claude edits
    PostToolUse      = [ordered]@{ mode = 'Record'; matcher = 'Edit|Write|MultiEdit|NotebookEdit'; extra = [ordered]@{ async = $true } }
    Stop             = [ordered]@{ mode = 'Finalize'; matcher = $null; extra = [ordered]@{ async = $true } }
}
$ourCommand = { param($mode) "pwsh -NoProfile -File $scriptRef/track.ps1 -Mode $mode" }
$isOurs = { param($cmd) [string]$cmd -match 'vs-review[\\/]+track\.ps1' }

# ---------------------------------------------------------------- settings.json
$settings = if (Test-Path -LiteralPath $SettingsFile) {
    $raw = Get-Content -LiteralPath $SettingsFile -Raw -Encoding utf8
    if ($raw.Trim()) { $raw | ConvertFrom-Json -AsHashtable } else { [ordered]@{} }
}
else { [ordered]@{} }
if (-not $settings.Contains('hooks') -or $null -eq $settings['hooks']) { $settings['hooks'] = [ordered]@{} }
$hooks = $settings['hooks']

foreach ($event in $hookDefs.Keys) {
    # Drop our previous entries (a matcher group that only contained our hook disappears with it).
    $groups = [Collections.Generic.List[object]]::new()
    if ($hooks.Contains($event)) {
        foreach ($g in @($hooks[$event])) {
            $kept = @(@($g['hooks']) | Where-Object { -not (& $isOurs $_['command']) })
            if ($kept.Count -gt 0) { $g['hooks'] = $kept; $groups.Add($g) }
        }
    }
    if (-not $Uninstall) {
        $d = $hookDefs[$event]
        $h = [ordered]@{ type = 'command'; command = (& $ourCommand $d.mode) }
        foreach ($k in $d.extra.Keys) { $h[$k] = $d.extra[$k] }
        $g = [ordered]@{}
        if ($d.matcher) { $g['matcher'] = $d.matcher }
        $g['hooks'] = @($h)
        $groups.Add($g)
    }
    if ($groups.Count -gt 0) { $hooks[$event] = $groups.ToArray() } elseif ($hooks.Contains($event)) { $hooks.Remove($event) }
}

if ($PSCmdlet.ShouldProcess($SettingsFile, $(if ($Uninstall) { 'remove vs-review hooks' } else { 'add vs-review hooks' }))) {
    $dir = Split-Path -Parent $SettingsFile
    if (-not (Test-Path -LiteralPath $dir)) { $null = New-Item -ItemType Directory -Path $dir }
    if (Test-Path -LiteralPath $SettingsFile) {
        $backup = "$SettingsFile.bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        Copy-Item -LiteralPath $SettingsFile -Destination $backup
        Write-Host "Backup: $backup"
    }
    $json = ConvertTo-Json -InputObject $settings -Depth 32
    [IO.File]::WriteAllText($SettingsFile, $json + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    Write-Host "$(if ($Uninstall) { 'Removed hooks from' } else { 'Hooks written to' }): $SettingsFile"
}

# ---------------------------------------------------------------- scripts and slash command
if ($Uninstall) {
    if ($PSCmdlet.ShouldProcess($target, 'remove scripts')) {
        foreach ($f in 'track.ps1', 'common.ps1', 'VsBridge.ps1', 'README.md') {
            $p = Join-Path $target $f
            if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p }
        }
        Write-Host "Scripts removed from $target (track.log and sessions\ are kept; delete the folder to remove them)."
    }
    if ((Test-Path -LiteralPath $commandFile) -and $PSCmdlet.ShouldProcess($commandFile, 'remove slash command')) {
        Remove-Item -LiteralPath $commandFile
        Write-Host "Removed $commandFile"
    }
    Write-Host 'Per-repo state in <git-dir>\claude-review\ is left in place.'
    return
}

if ($PSCmdlet.ShouldProcess($target, 'copy scripts')) {
    if (-not (Test-Path -LiteralPath $target)) { $null = New-Item -ItemType Directory -Path $target }
    foreach ($f in 'track.ps1', 'common.ps1', 'VsBridge.ps1') { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $f) -Destination $target -Force }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $target -Force
    Write-Host "Scripts copied to $target"
}

if (-not $NoSlashCommand -and $PSCmdlet.ShouldProcess($commandFile, 'install /vs-review')) {
    $cmdDir = Split-Path -Parent $commandFile
    if (-not (Test-Path -LiteralPath $cmdDir)) { $null = New-Item -ItemType Directory -Path $cmdDir }
    $text = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'commands\vs-review.md') -Raw -Encoding utf8) -replace '~/\.claude/vs-review', $scriptRef
    [IO.File]::WriteAllText($commandFile, $text, [Text.UTF8Encoding]::new($false))
    Write-Host "Slash command: $commandFile"
}

Write-Host 'Done. Hooks apply to Claude Code sessions started from now on (running sessions may need /hooks or a restart).'
