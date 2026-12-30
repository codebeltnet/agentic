---
name: git-worktree-hardlink
description: >
  Use when the user invokes `/git-worktree-hardlink` or asks to share selected Git-ignored local files, such as keys or local settings, across existing and future Git worktrees with hard links, or to check or uninstall that. Do not use to create, merge or remove worktrees.
---

# Git Worktree Hardlink

Provision explicitly selected Git-ignored files from the primary checkout into every linked worktree as filesystem hard links. A native `post-checkout` hook does the same for worktrees created later, without this skill.

`scripts/worktree-hardlink.sh` performs every check and change. Run it from any checkout of the repository. Never recreate its steps with your own `ln`, `cp`, `git config` or hook edits, and never open, print or compare the contents of the selected files: they may be secrets.

- With a POSIX shell, including Git Bash: `sh <skill>/scripts/worktree-hardlink.sh <command>`
- From PowerShell on Windows: `& (Join-Path (git --exec-path) '../../../bin/sh.exe') '<skill>/scripts/worktree-hardlink.sh' <command>`

## Choose the command

| Request | Command |
| --- | --- |
| no arguments | `status` |
| `any *.snk in root`, `*.snk` | `add '--match=*.snk'` |
| `any *.json in .local` | `add '--match=.local/*.json'` |
| `any .local/settings.json`, `.local/settings.json` | `add '--file=.local/settings.json'` |
| `all` | `add '--match=**'` |
| `all in root folder`, `all in <directory>` | `add '--match=*'`, `add '--match=<directory>/*'` |
| `all below <directory>` | `add '--match=<directory>/**'` |
| `all except bin and obj` | `add '--match=**' --exclude=bin --exclude=obj` |
| what a selection would include | `preview` with the same arguments |
| `uninstall`, `remove` | `uninstall` |

Repeat `--file`, `--match` and `--exclude` as needed. Paths are relative to the repository root and use forward slashes. Quote each argument so the shell does not expand it. If the request names a pattern without a directory, use the root. A pattern covers one directory; only `**` includes its subdirectories. `--exclude` takes a name, which it removes at any depth with everything below it, or a path from the root. Letter case does not matter for it.

`all` means every eligible ignored file in the whole primary checkout. The request is the authorization: run it directly, without a preview or a question, and add only the exclusions the user names. Never leave out files because they look like build output, caches or secrets.

The script stores the resolved paths, not the pattern, so repeat the request to include files that appear later. Repeating it is safe and also restores missing links. A narrower request adds to the stored files and never removes any.

## Act on the exit code

- **0** - done. For `status`, read the lines. Mention each `excluded` path, such as a nested repository or a link.
- **1** - failed or incomplete. Report each `conflict`, `failed`, `unavailable`, `ineligible`, `invalid` and `exposed` line with its reason; group them by cause when there are many. `exposed` is urgent: a linked file is tracked or no longer ignored there, so the next commit can include it. Completed links stay valid. Never delete or replace a conflicting file, copy a file or create a symbolic link to work around it.
- **2** - wrong arguments.
- **3** - confirmation required, nothing changed. The hook to change holds someone else's commands, or other hooks are active or shared. Explain what the output names, ask, and only after the user agrees repeat the same command with `--confirm`.

`hook not active` means that existing worktrees are provisioned but new ones will not be. Give the reason. When the hooks directory is inside a working tree, as with some hook managers, offer the printed block for the user to add directly below the `#!` line of their own `post-checkout` hook; the script then reports that hook as active. Do not edit tracked hooks or `core.hooksPath` yourself.

## Report

State the configured files, or their number and main directories when there are many, the result per worktree, and whether the hook is active. When files are configured for the first time, also tell the user:

- A hard link is the same file under another name. An edit, permission change or truncation in one worktree affects all of them, so link files that are meant to be read, not files that each worktree changes. If the selection holds build output, say that a build in one worktree then changes the others.
- A tool that saves by replacing the file breaks the link. `status` then reports a `conflict`, and the affected worktree keeps its own version until the user removes it and repeats the request.
- The hook acts when a worktree is created, not on branch switches. Repeat the request to restore a link later.
- Removing a worktree removes only its link. The file remains in the primary checkout.

After an uninstall, state that existing hard links remain. To stop provisioning a single file, run `git config --local --fixed-value --unset localworktree.linkFile <path>`.

## Requirements

Git 2.31 or later, a primary checkout (not a bare repository), and all worktrees on one filesystem with hard links, such as NTFS, ext4 or APFS. Links cannot cross drives or volumes, and FAT and exFAT have none. Verified on Windows and Linux; macOS is expected to work but has not been verified.
