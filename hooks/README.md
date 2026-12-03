# Claude Code hooks for Visual Studio review

These scripts record which files Claude Code changed in each turn. They feed:
- the **Claude Changes** extension (`../src`), through `turns.jsonl`;
- the `/vs-review` slash command and the "Claude Changes" pane of the VS Output window (`VsBridge.ps1`, no extension needed).

The scripts are read-only towards git. They never stage, commit or discard. Their only git writes are unreferenced blobs, which hold the pre-turn content of files (see below).

## Requirements
- Windows, [PowerShell 7](https://aka.ms/powershell) (`pwsh` on PATH), git on PATH.
- Claude Code with hooks enabled.
- For `/vs-review` and the Output pane: Visual Studio 2026 running at the **same elevation** as Claude Code. The Running Object Table does not cross integrity levels: an elevated Claude Code cannot see a non-elevated VS, and the other way round. The extension is not affected.

## Install
```powershell
pwsh -File hooks\install-hooks.ps1
```
- Copies `track.ps1`, `common.ps1`, `VsBridge.ps1` and this README to `~/.claude/vs-review/`.
- Copies `commands/vs-review.md` to `~/.claude/commands/`.
- Merges three hooks into `~/.claude/settings.json`. It first writes a backup `settings.json.bak-<timestamp>`, keeps every other hook, and replaces older entries of its own, so running it again updates an existing install.

Options:

| Option | Effect |
|---|---|
| `-SettingsFile <repo>\.claude\settings.local.json` | Enable the hooks for one project only (the scripts still go to `~/.claude/vs-review`). |
| `-ClaudeDir <dir>` | Install somewhere else. Hook commands then use the absolute path. |
| `-NoSlashCommand` | Skip `/vs-review`. |
| `-Uninstall` | Remove the hook entries, scripts and command. Per-repo state is kept. |
| `-WhatIf` | Show what would change. |

The hooks apply to sessions started after the install. In a running session, open `/hooks` or restart it.

### Manual install
Copy the three scripts to `~/.claude/vs-review/` and add the following to `settings.json` under `"hooks"`, merging with existing events:
```json
"UserPromptSubmit": [ { "hooks": [ { "type": "command", "command": "pwsh -NoProfile -File ~/.claude/vs-review/track.ps1 -Mode Snapshot", "timeout": 30 } ] } ],
"PostToolUse": [ { "matcher": "Edit|Write|MultiEdit|NotebookEdit",
                   "hooks": [ { "type": "command", "command": "pwsh -NoProfile -File ~/.claude/vs-review/track.ps1 -Mode Record", "async": true } ] } ],
"Stop": [ { "hooks": [ { "type": "command", "command": "pwsh -NoProfile -File ~/.claude/vs-review/track.ps1 -Mode Finalize", "async": true } ] } ]
```

## What each hook does
| Hook | Mode | Sync? | Work |
|---|---|---|---|
| UserPromptSubmit | `Snapshot` | **yes** (~1 s, 20 s budget) | Takes signatures of the *tracked* dirty files and of untracked files Claude touched before. Saves their content as git blobs (≤ 5 MB, at most 2000 files). |
| PostToolUse (Edit/Write/…) | `Record` | async | Appends the file to `pending.txt`. When the snapshot has no copy of the file, it saves the hook's `tool_response.originalFile` as the pre-edit blob (`preblobs.txt`). |
| Stop | `Finalize` | async | Builds the change set from `pending.txt`, the signature changes, and untracked files created or modified after the prompt (this also catches files written by Bash). It appends the set to `turns.jsonl` and refreshes the Output pane. |

The snapshot must be synchronous: it has to finish before Claude's first edit. It skips the untracked-file scan on purpose, because `git status -uall` takes seconds in repos full of build output.

Saved blobs are unreferenced objects. `git gc` prunes them after about two weeks; after that, the "before turn" diff falls back to HEAD.

## State (`<git-dir>/claude-review/`, never tracked)
| File | Writer | Content |
|---|---|---|
| `snapshot.json` | Snapshot / Finalize | `session`, `time`, `untrackedSince` (UTC ticks), `entries` (rel → `XY\|len\|ticks` or `XY\|deleted`), `blobs` (rel → sha) |
| `pending.txt` | Record | Relative paths edited in the current turn |
| `preblobs.txt` | Record | `rel<TAB>sha-or-empty<TAB>ticks`; the earliest entry wins |
| `turns.jsonl` | Finalize | One change set per line (schema below), read by the extension |
| `last-turn.json`, `session-<id>.json`, `current-session.txt` | Finalize | Read by `/vs-review` scopes |
| `pinned.json` | `/vs-review`, extension | Tabs pinned by the last "pin" action; only unmodified ones are closed again |
| `reviewed.json`, `hidden.json` | extension | Review marks and removed or cleared sets |

`~/.claude/vs-review/track.log` holds errors. The hooks always exit 0, so a failure never blocks Claude. `~/.claude/vs-review/sessions/<id>.txt` lists the repos each session touched.

### `turns.jsonl` line
```json
{"id":"<32 hex>","session":"<session id>","title":"<custom title or empty>","cwd":"<session cwd>",
 "time":"<ISO 8601>","files":[{"rel":"src/a.cpp","base":"<blob sha>|HEAD|empty","status":" M","touchedTicks":639310484905377751}]}
```
- `base` is the "before turn" content.
- `status` is the `git status --porcelain` XY code at the end of the turn (empty if the file is clean again).
- `touchedTicks` is the file's UTC last-write time, in .NET ticks, when the set closed. The extension shows ✎ when the file changes after that.

## `/vs-review`
`/vs-review [turn|session|uncommitted|last-commit|HEAD~N]` finds the VS 2026 instance whose solution contains the changed files. It opens them as pinned tabs, at their first change, and fills the Output pane.

Other ways to run it:
- Directly: `pwsh -File ~/.claude/vs-review/VsBridge.ps1 -Action List -Scope session` prints the list without VS. The other actions are `Open` and `Panel`.
- From VS: Tools › External Tools › Add.
  - Command: `pwsh.exe`
  - Arguments: `-NoProfile -File "%USERPROFILE%\.claude\vs-review\VsBridge.ps1" -Action Open,Panel -Path "$(SolutionDir)" -Solution "$(SolutionPath)"`. Use the real path; VS does not expand `%USERPROFILE%`.
  - Check **Use Output window**.

Recommended VS settings:
- Tools › Options › Environment › Tabs and Windows › **Show pinned tabs in a separate row**.
- Documents › **Reload modified files unless there are unsaved changes**.

## Settings
- `CLAUDE_VS_REVIEW_PANEL=0`: don't refresh the Output pane after each turn, for when only the extension is used. Set it in the `"env"` block of `settings.json`.
- Limits at the top of `track.ps1`: `$BudgetMs` (snapshot time budget) and `$MaxBlobs`. The 5 MB per-file limit is in `Save-Blobs` (`common.ps1`).

## Behaviour notes
- "Turn" means the last Claude turn that changed something. A turn without edits keeps the previous list.
- Files you edit yourself in VS *during* a Claude turn are counted as touched in that turn.
- Two sessions working in the same repo at the same time share `snapshot.json`. A snapshot from another session is ignored, and only that turn's Edit/Write files are recorded.
- An untracked file that Claude edits for the first time has no snapshot copy; its pre-edit content comes from `originalFile`. Bash can change an existing untracked file Claude never touched; its "before" is then unknown and the diff shows the whole file as added.

## Troubleshooting
- **"UserPromptSubmit hook … timed out"**: check `track.log`, and time `git status --porcelain -uno` in that repo. The snapshot only lists tracked files, so this is usually a slow disk, antivirus, or a huge index.
- **Nothing in the panel:** check that `<git-dir>/claude-review/turns.jsonl` grows after a turn, and that the session's `cwd` or the edited files are inside the solution's repo.
- **`/vs-review` finds no VS:** check the elevation (see Requirements) and that VS 2026 has the solution open.
