# AGENTS.md: Claude Changes (VS extension + Claude Code hooks)

Notes for coding agents asked to install, adapt or extend this project. Start with `README.md` (user view) and `hooks/README.md` (hooks, state files, `turns.jsonl` schema).

## Ground rules
- **View-only towards git.** Never add stage, commit, discard, checkout or reset to the hooks or to the extension. This is the reason the project exists: the original user had VS's Git window stage everything with one accidental click. The only git writes allowed are `hash-object -w` (unreferenced blobs) and the files under `<git-dir>/claude-review/`.
  - All read calls use `--no-optional-locks`, so they never refresh `.git/index`; VS and the extension watch that file.
- **Never close someone's Visual Studio.** Don't use `VSIXInstaller /shutdownprocesses`, and don't kill `devenv`. Ask the user to close VS, or use the experimental instance (`/rootSuffix Exp`).
- **Ask before installing into the user's normal VS**, and before changing their `~/.claude/settings.json`. `install-hooks.ps1` writes a backup, but tell them anyway.
- Hooks must **never fail or block Claude**. Catch everything, log to `track.log`, `exit 0`. Only `Snapshot` is synchronous, and it must stay well under its 30 s hook timeout (target ~1 s).

## How it works
```
Claude Code                         <git-dir>/claude-review/                     Visual Studio
───────────                         ─────────────────────────                    ─────────────
UserPromptSubmit → track.ps1 Snapshot ─→ snapshot.json (+ git blobs)
PostToolUse      → track.ps1 Record   ─→ pending.txt, preblobs.txt (+ blobs)
Stop             → track.ps1 Finalize ─→ turns.jsonl, last-turn.json, session-*.json ──→ ClaudeChanges.vsix (FileSystemWatcher)
                              └─→ VsBridge.ps1 -Action Panel ─(DTE/ROT)───────────────→ Output pane "Claude Changes"
/vs-review       → VsBridge.ps1 Open,Panel ─(DTE/ROT)──────────────────────────────────→ pinned tabs + Output pane
```
- **`turns.jsonl` is the contract** between the hooks and the extension. The schema is in `hooks/README.md`. Treat it as append-only and backwards compatible: add fields, never rename or remove them. `StateStore.cs` ignores unknown fields and must keep tolerating missing ones.
- **The "before turn" base** of a file is, in priority order:
  1. the snapshot blob;
  2. `empty` if the snapshot recorded the file as deleted;
  3. the Record `originalFile` blob (earliest one per turn);
  4. `HEAD` if the file was in the snapshot without a blob (locked or > 5 MB);
  5. `empty` for untracked, added, renamed or copied files;
  6. otherwise `HEAD`.

  See `Get-TurnBase` in `track.ps1`.
- **The snapshot lists tracked files only** (`git status -uno`), plus untracked files from earlier sets. `git status -uall` took 4 s with 38k untracked build files, and blob-hashing them all made the hook time out. `Finalize` (async) runs the full `-uall` scan and counts an untracked file as touched when its write or creation time is ≥ `untrackedSince`.

### Extension (`src/`, SDK-style VSIX, net472)
| File | Role |
|---|---|
| `ClaudeChangesPackage.cs` | AsyncPackage. Autoloads in the background when a solution or folder is open. Registers the tool window (tabbed with Solution Explorer) and the options page. Handles the status bar message, auto-pin and the RDT save listener. |
| `ClaudeChanges.vsct`, `PackageIds.cs` | Command table: toolbar, file/set/group context menus, Git submenu, key bindings. The IDs must match in both files. |
| `Commands.cs` | Command handlers and `BeforeQueryStatus` (checked states, dynamic texts). |
| `ReviewController.cs` | Finds the repo from the solution. FileSystemWatcher on `turns.jsonl`, `index`, `HEAD` and refs, plus a poll timer. Its refresh computes +/− and status, project membership (DTE `FindProjectItem`) and the ✎/↻ marks. |
| `Data/GitReader.cs` | All git calls: `status`, `cat-file --batch`, `diff --numstat -p -U0`, `diff --no-index` for blob-vs-file stats. Read-only. |
| `Data/StateStore.cs` | Reads `turns.jsonl`. Reads and writes `reviewed.json`, `hidden.json`, `pinned.json`. |
| `Model/ChangeModel.cs` | `ChangeSet`, `ChangedFile`. |
| `UI/*` | ToolWindowPane with native search (`IVsWindowSearch`), themed WPF TreeView, nodes, and `TreeBuilder` for the four view modes. |
| `Services/Actions.cs` | Open at first change, diff (`IVsDifferenceService` plus a temp left file), pin and unpin, locate, copy, VS Git commands, navigation. |
| `Settings.cs` | Toolbar state (settings store) and the options page. |

## Build, run, test
- `pwsh -File tools/build.ps1 [-Install Exp|Normal] [-Uninstall]` finds VS with vswhere (needs the VSSDK component), builds with MSBuild, and installs with VSIXInstaller.
  - `dotnet build` does **not** work. VSIX projects need full MSBuild from VS.
  - `DeployExtension=true` from the command line did not deploy; that is why the script uses VSIXInstaller.
- `pwsh -File tools/simulate-turn.ps1 -Repo <scratch> [-Init]` feeds the hooks the same stdin JSON Claude Code sends (Snapshot → Edit/Write Record → a file written by "Bash" → Finalize) and prints the new set. Use it to test hook changes and to produce sets for the experimental instance.
- **Hooks by hand:** `'{"session_id":"x","cwd":"C:/repo"}' | pwsh -File hooks/track.ps1 -Mode Snapshot`. In Git Bash, use `printf '%s'` and forward slashes; `echo` mangles backslashes into invalid JSON.
- **Visual checks:** run `devenv /rootsuffix Exp <sln>` and look at the panel. To script VS for checks, get DTE from the ROT (`!VisualStudio.DTE.18.0:<pid>`) in an STA pwsh, with an `IOleMessageFilter` for retries. `VsBridge.ps1` shows how.
- **Verification checklist** before calling a change done:
  - a new set appears expanded and older sets collapse; the status bar message shows;
  - all four view modes; search;
  - double-click in all three modes, with both diff bases (labels "@ HEAD" / "before HH:mm");
  - a committed file is hidden or dimmed according to the toggle;
  - ✎ after editing in VS (it also unticks reviewed); ↻ on repeated files;
  - context menus, including the clipboard text of Copy Resume Command;
  - the key bindings; auto-pin on and off;
  - history and review marks survive restarting the experimental instance;
  - `/vs-review` still works.

## Pitfalls already hit (don't rediscover them)
- **Commands missing:** SDK-style VSIX needs `<VSCTCompile Include="ClaudeChanges.vsct"><ResourceName>Menus.ctmenu</ResourceName></VSCTCompile>` and `VSPackage.resx` with `MergeWithCTO=true`. Without them no commands appear, and there is no error.
- **Commands without names:** commands that live only on a tool-window toolbar get no canonical name, so they can't be bound in Options › Keyboard. Also place them in a context menu (Prev/Next are in the file menu for this reason).
- **Key bindings:** check them against the real keymap before assigning. VS writes modifiers in the order `Ctrl+Shift+Alt`. Ctrl+Alt+F7–F10 and Ctrl+Shift+Alt+F6–F8/F11/F12 are taken in VS 2026. F1–F5 with Ctrl+Shift+Alt were free.
- **Type locations:** `IVsDifferenceCodeWindow` is in `Microsoft.VisualStudio.Editor`; `SearchSettingsDataSource` is in `Microsoft.VisualStudio.PlatformUI`. The diff view mode is set via `DifferenceViewer.ViewMode`.
- **net472:** there is no `Dictionary.TryAdd`. `Process`, `Thread` and `DTE` names are ambiguous, so the code uses aliases.
- **Horizontal tree scrolling:** WPF scrolls a TreeView horizontally to bring a long row into view, which hides the expanders. The fix is an `EventSetter` for `RequestBringIntoView` on the TreeViewItem style (vertical-only scroll), plus `VirtualizingPanel.ScrollUnit="Pixel"`. A handler on the TreeView itself is too late, because the ScrollViewer handles the event first.
- **`git hash-object --stdin-paths`** fails as a whole if one file is locked (VS keeps `.vs/*` open). The code drops unreadable files and retries.
  - Always read git's stdout asynchronously before writing stdin; a long path list otherwise deadlocks.
- **PowerShell DTE:**
  - COM void calls leak `$null` into the pipeline (assign to `$null`).
  - `Window.Object` needs `[System.__ComObject].InvokeMember`.
  - Functions unroll COM collections.
  - `$input` is an automatic variable.
- **Mixed line endings** in test data trigger VS's "Inconsistent Line Endings" dialog, which blocks automation.
- **Elevation:** DTE/ROT does not cross integrity levels. An elevated Claude Code cannot drive a non-elevated VS (`/vs-review`, Output pane). The extension is unaffected, because it only reads files.
- **Experimental hive:** VS launched elevated (e.g. from an elevated Claude Code shell) loads per-user extensions only when `EnableAdminExtensions=1` is set. It was set in the hive used for development. If the panel is missing in an elevated Exp instance, check Extensions › Manage Extensions first.

## How to change things
- **New command:**
  1. Add the ID in `PackageIds.cs` and in the `<Symbols>` of the `.vsct`.
  2. Add a `<Button>`, placed in a group (toolbar or menu).
  3. Add a `<KeyBinding>` if wanted.
  4. Add the handler and query-status in `Commands.cs`.
  5. Bump the manifest version so VS rebuilds its command cache.
- **New field in a change set:**
  1. Write it in `track.ps1` Finalize (`$set` / `$setFiles`).
  2. Read it in `StateStore.cs` with a default for older lines.
  3. Document it in `hooks/README.md`.
- **New view mode:** add an enum value in `Settings.cs`, a case in `TreeBuilder.BuildChildren`, a `MenuControllerLatched` item in the `.vsct`, and a handler in `Commands.cs`.
- **New toolbar or option default:** `ViewSettings` (toolbar state, persisted in the settings store) or `OptionsPage` in `Settings.cs`. Users who already have stored values keep them.
- **Hook tuning:**
  - `$BudgetMs` and `$MaxBlobs` at the top of `track.ps1`;
  - the 5 MB limit in `Save-Blobs` (`common.ps1`);
  - the `turns.jsonl -Tail 200` look-back in `Get-KnownUntracked`.
- **After editing `hooks/`,** re-run `install-hooks.ps1`. It copies the scripts to `~/.claude/vs-review`, which is what the hooks actually run. Running sessions pick up script changes at the next hook call.

## What to offer someone who asks you to install this
Ask only what matters for their setup, recommend a default, then install. Typical questions:
1. **Which parts?**
   - Hooks + `/vs-review` only: no build needed, Output pane plus pinned tabs.
   - Hooks + extension (recommended): the full panel.
   - The extension alone shows nothing.
2. **Hook scope:**
   - user-wide (`~/.claude/settings.json`, default);
   - one project (`-SettingsFile <repo>/.claude/settings.local.json`, not committed);
   - shared with a team (`<repo>/.claude/settings.json`). Their teammates then need pwsh 7 and the scripts at the same path. Use `-ClaudeDir` or adapt the command paths.
3. **The Output pane refresh after every turn:** keep it, or set `CLAUDE_VS_REVIEW_PANEL=0` in the `env` block of `settings.json` when they use the extension.
4. **`/vs-review`:** install it, or skip with `-NoSlashCommand`. It can be renamed by renaming `commands/vs-review.md`.
5. **Key bindings:** Ctrl+Shift+Alt+F1–F5. Check them against their keymap (ReSharper and other extensions remap a lot), and change them in the `.vsct` or in Options › Keyboard.
6. **Defaults:**
   - auto-pin new sets (off);
   - hide committed (on);
   - double-click action (open);
   - diff base (HEAD);
   - view mode (Tree by Folder);
   - history depth (100), poll interval (5 s), git executable (`git`);
   - status bar message (on).

   All are changeable later in the toolbar or Options. Edit `Settings.cs` only if they want different defaults for a team build.
7. **Large repos:** if `git status -uno` is slow there, raise the hook `timeout`, or lower `$BudgetMs` and `$MaxBlobs`. Suggest that they add build output to `.gitignore`.
8. **VS version:**
   - The manifest allows 17.14–18.x. VS 2022 is untested.
   - `VsBridge.ps1` targets VS 2026 only: `$VsMoniker = '!VisualStudio.DTE.18.0:'`, use `17.0` for VS 2022.
   - `tools/build.ps1 -VsVersionRange` selects which VS to build with.
9. **Elevation:** run Claude Code and VS at the same elevation if they want `/vs-review` and the Output pane.
10. **Publishing or forking:**
    - Change the manifest `Identity Id`, `Publisher` and version.
    - Change the package/command-set/tool-window GUIDs in `PackageIds.cs` and the `.vsct`, so the fork can sit next to the original.
    - Add a LICENSE.

Not supported (say so rather than improvise): macOS/Linux, VS Code (it would need a separate extension; the `turns.jsonl` contract could be reused), and multiple repos per solution (one repo per solution by design).
