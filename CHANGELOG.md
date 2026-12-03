# Changelog

## 1.0.0 (2026-12-03)

First release.

### Visual Studio extension (`ClaudeChanges-1.0.0.vsix`)
- **Claude Changes** tool window, docked as a tab next to Solution Explorer. It lists the files Claude Code changed, with one change set per Claude turn and the newest set expanded.
- Four view modes: flat, tree by folder, grouped by project, and project › folder. Search box.
- Diffs side-by-side or inline, against HEAD or against the file's content before the turn.
- Per-file details: status, +/− line counts, time touched, and a reviewed checkbox that is remembered per repo. Marks for files changed after Claude touched them (✎), changed again in a later set (↻), or already committed.
- Context menus:
  - files: open, diff, pin, locate in Solution Explorer, copy path, Git history or blame;
  - change-set headers: copy session ID, copy a `claude --resume` command.
- Key bindings Ctrl+Shift+Alt+F1–F5: show the panel, previous/next file, toggle reviewed and go to the next file, pin the last set.
- Optional auto-pin of new change sets, and a status bar message for each new set.
- View-only: never stages, commits or discards.

### Claude Code hooks (`ClaudeChanges-hooks-1.0.0.zip`)
- `UserPromptSubmit`, `PostToolUse` and `Stop` hooks record what each turn changed in `<git-dir>/claude-review/turns.jsonl`, including files written by Bash.
- The pre-turn snapshot takes ~1 s even in repos with tens of thousands of untracked files.
- `/vs-review` slash command: opens the changed files as pinned tabs in the matching VS 2026 instance and lists them in an Output-window pane. It works without the extension.
- `install-hooks.ps1` merges the hooks into `settings.json`, after writing a backup. It can install user-wide or for one project, and can uninstall.

### Requirements
- Windows, PowerShell 7 (`pwsh`), git, Claude Code.
- Visual Studio 2026; VS 2022 17.14+ should work but is untested.
