# Simulates one Claude Code turn against a git repo by feeding the hooks the same JSON Claude Code sends,
# so the hooks and the extension can be tested without a Claude session.
#
#   pwsh -File tools\simulate-turn.ps1 -Repo C:\temp\scratch -Init     # create a scratch repo with a solution first
#   pwsh -File tools\simulate-turn.ps1 -Repo C:\temp\scratch           # one turn: edit, Write-update, Bash-created file
#   pwsh -File tools\simulate-turn.ps1 -Repo C:\temp\scratch -Session my-session -Title "Test session"
#
# Uses the scripts in this repo's hooks\ folder (not the installed copy), unless -HooksDir is given.
# Never run it against a repo with work you care about: it modifies files in it.
param(
    [Parameter(Mandatory)][string]$Repo,
    [switch]$Init,
    [string]$Session = 'sim-' + (Get-Date -Format 'yyyyMMdd'),
    [string]$Title = 'Simulated session',
    [string]$HooksDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'hooks')
)

$ErrorActionPreference = 'Stop'
$track = Join-Path $HooksDir 'track.ps1'
$Repo = [IO.Path]::GetFullPath($Repo)

if ($Init) {
    if ((Test-Path -LiteralPath $Repo) -and (Get-ChildItem -LiteralPath $Repo -Force | Select-Object -First 1)) { throw "$Repo is not empty." }
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $Repo 'src'), (Join-Path $Repo 'lib')
    Set-Content -LiteralPath (Join-Path $Repo 'src\a.cpp') -Value "int a() {`r`n    return 1;`r`n}" -NoNewline
    Set-Content -LiteralPath (Join-Path $Repo 'lib\b.h') -Value "#pragma once`r`nint b();" -NoNewline
    Set-Content -LiteralPath (Join-Path $Repo 'src\Core.csproj') -Value '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>'
    Set-Content -LiteralPath (Join-Path $Repo '.gitignore') -Value 'bin/', 'obj/', '.vs/'
    git -C $Repo init -q
    git -C $Repo add -A
    git -C $Repo -c user.name=sim -c user.email=sim@example.invalid commit -q -m 'initial'
    Push-Location $Repo
    try { dotnet new sln -n Test --format sln 2>$null | Out-Null; dotnet sln Test.sln add src\Core.csproj 2>$null | Out-Null } catch { } finally { Pop-Location }
    Write-Host "Scratch repo ready: $Repo (open Test.sln in VS)"
}

# Fake transcript with a custom title, as written by /rename.
$transcript = Join-Path ([IO.Path]::GetTempPath()) "sim-transcript-$Session.jsonl"
Set-Content -LiteralPath $transcript -Value ('{"type":"custom-title","customTitle":' + (ConvertTo-Json $Title) + '}') -Encoding utf8

function Send-Hook([string]$Mode, [hashtable]$Payload) {
    $Payload['session_id'] = $Session
    $Payload['cwd'] = $Repo
    $Payload['transcript_path'] = $transcript
    $json = ConvertTo-Json -InputObject $Payload -Depth 10 -Compress
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $json | pwsh -NoProfile -File $track -Mode $Mode
    Write-Host ("{0,-9} {1,6} ms" -f $Mode, $sw.ElapsedMilliseconds)
}

Send-Hook 'Snapshot' @{ prompt = 'simulated prompt' }

# 1) Edit of a tracked file (the hook gets the content before the edit as originalFile).
$a = Join-Path $Repo 'src\a.cpp'
$before = [IO.File]::ReadAllText($a)
[IO.File]::WriteAllText($a, $before.Replace('return', "// changed $(Get-Date -Format HH:mm:ss)`r`n    return"))
Send-Hook 'Record' @{ tool_name = 'Edit'; tool_input = @{ file_path = $a }; tool_response = @{ filePath = $a; originalFile = $before } }

# 2) Write of a new file (originalFile is null for a new file).
$n = Join-Path $Repo ("src\new-{0}.cpp" -f (Get-Date -Format HHmmss))
[IO.File]::WriteAllText($n, "// new file`r`n")
Send-Hook 'Record' @{ tool_name = 'Write'; tool_input = @{ file_path = $n }; tool_response = @{ type = 'create'; filePath = $n; originalFile = $null } }

# 3) A file created by a Bash command: no Record hook, found by Finalize.
[IO.File]::WriteAllText((Join-Path $Repo ("lib\generated-{0}.h" -f (Get-Date -Format HHmmss))), "// from a script`r`n")

Send-Hook 'Finalize' @{ stop_hook_active = $false }

$gitDir = (git -C $Repo rev-parse --absolute-git-dir).Trim()
$turns = Join-Path $gitDir 'claude-review\turns.jsonl'
if (Test-Path -LiteralPath $turns) {
    Write-Host "`nLast set in ${turns}:"
    Get-Content -LiteralPath $turns -Tail 1 | ConvertFrom-Json | ConvertTo-Json -Depth 5
}
else { Write-Warning "No turns.jsonl written; see $(Join-Path $HooksDir 'track.log')" }
