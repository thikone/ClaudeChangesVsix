---
description: Open the files Claude changed (still uncommitted) in the matching VS 2026 instance as pinned tabs and list them in the "Claude Changes" Output pane
argument-hint: "[turn|session|uncommitted|last-commit|HEAD~N]"
allowed-tools: Bash(pwsh:*)
---
!`pwsh -NoProfile -File ~/.claude/vs-review/VsBridge.ps1 -Action Open,Panel -Scope "$ARGUMENTS"`

The output above is from opening Claude's changed files in Visual Studio 2026. Tell the user in two or three lines which VS instance and solution were used and how many files were opened, plus any warning in the output (no matching instance, files not pinned, files skipped). Do nothing else: don't run more commands, don't touch git.
