# Claude Changes: review Claude Code's edits in Visual Studio

A read-only review panel in Visual Studio 2026 (and 2022 17.14+) that lists the files Claude Code changed, one change set per Claude turn. You can diff each file against HEAD or against its state before the turn, mark files as reviewed, and step through them from the keyboard. It never stages, commits or discards anything.

It has two parts:

| Part | Folder | What it does |
|---|---|---|
| **Hooks** | [`hooks/`](hooks/README.md) | Claude Code hooks record what each turn changed in `<git-dir>/claude-review/turns.jsonl`. They also provide `/vs-review` (opens the files as pinned tabs and fills an Output-window pane) without the extension. |
| **Extension** | `src/` | The **Claude Changes** tool window that reads those change sets. |

The extension shows nothing without the hooks. The hooks and `/vs-review` work without the extension.

## Install
Requirements:
- Windows
- PowerShell 7 (`pwsh`)
- git
- Claude Code
- Visual Studio 2026; 2022 17.14+ should work but is untested

To build the extension yourself, you also need the **Visual Studio extension development** workload.

1. **Hooks** (details and options in [hooks/README.md](hooks/README.md)):
   ```powershell
   pwsh -File hooks\install-hooks.ps1                     # all projects (~/.claude/settings.json)
   pwsh -File hooks\install-hooks.ps1 -SettingsFile C:\src\myrepo\.claude\settings.local.json   # one project
   ```
2. **Extension:** close all Visual Studio windows, then:
   ```powershell
   pwsh -File tools\build.ps1 -Install Normal
   ```
   Or build with `pwsh -File tools\build.ps1` and double-click `src\bin\Debug\net472\ClaudeChanges.vsix`.
3. Open a solution whose folder is in the same git repo as the Claude Code session. Then press `Ctrl+Shift+Alt+F1`, or use View › Other Windows › Claude Changes. The window docks as a tab next to Solution Explorer.

To uninstall:
- the hooks: `pwsh -File hooks\install-hooks.ps1 -Uninstall`;
- the extension: Extensions › Manage Extensions, or `pwsh -File tools\build.ps1 -Install Normal -Uninstall`.

## Panel
- **Toolbar**
  - View mode: Flat, Tree by Folder, Group by Project, Project › Folder.
  - Double-click action: open the file, side-by-side diff, or inline diff.
  - Diff base: HEAD, or the state before the turn.
  - Toggles: Hide committed (default on) and Auto-pin new sets (default off).
  - Buttons: Previous/Next, Collapse all, Refresh, Clear history, Options.
- **Search box:** filters by path, or by session name, ID or time.
- **Set header:** time · file count (reviewed count) · +/− · session name · [session id].
- **File row:** reviewed checkbox, status (M/A/D/R), +/−, time touched, plus three marks:
  - ✎ changed since Claude touched it;
  - ↻ changed again in a later set;
  - *committed*.
- **Context menus**
  - File: Open, Open With…, Diff split/inline, Pin, Locate in Solution Explorer, Open Containing Folder, Copy Full/Relative Path, Git › View History / Blame, Mark reviewed.
  - Set: Copy Session ID, Copy Resume Command (`Set-Location '<cwd>'; claude --resume <id>`), Open All as Pinned Tabs, Mark All Reviewed, Collapse Other Sets, Remove from History.
- **New set:** a status bar message. With Auto-pin on, the set's files are also opened as pinned tabs; the unmodified tabs pinned last time are closed. `/vs-review` uses the same `pinned.json`.
- **Options:** Tools › Options › Claude Changes › General: history depth, poll interval, git executable, status bar message.

### Keyboard (rebind in Tools › Options › Keyboard, `ClaudeChanges.*`)
| Shortcut | Command |
|---|---|
| Ctrl+Shift+Alt+F1 | Show Claude Changes |
| Ctrl+Shift+Alt+F2 / F3 | Previous / next changed file of the current set |
| Ctrl+Shift+Alt+F4 | Toggle reviewed and open the next unreviewed file |
| Ctrl+Shift+Alt+F5 | Pin all files of the last change set |

Tip: in Tools › Options › Environment › Tabs and Windows, turn on **Show pinned tabs in a separate row**.

## Develop
```powershell
pwsh -File tools\build.ps1 -Install Exp                              # build and install into the experimental instance
pwsh -File tools\simulate-turn.ps1 -Repo C:\temp\cc-scratch -Init    # scratch repo + one simulated Claude turn
devenv /rootsuffix Exp C:\temp\cc-scratch\Test.sln
pwsh -File tools\simulate-turn.ps1 -Repo C:\temp\cc-scratch          # more turns while VS is open
```
F5 in Visual Studio also starts the experimental instance. [AGENTS.md](AGENTS.md) covers the architecture, the data contract, known pitfalls and how to extend the project.

## Layout
```
hooks/      track.ps1, common.ps1, VsBridge.ps1, commands/vs-review.md, install-hooks.ps1
src/        the VSIX (AsyncPackage, tool window, VSCT command table)
tools/      build.ps1 (vswhere + MSBuild + VSIXInstaller), simulate-turn.ps1
```

## License
[GNU Affero General Public License v3.0](LICENSE) © Andrey Kharitonkin
