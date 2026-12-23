# Review workspace changes

The authenticated local Host exposes two views under `GET /sessions/{id}/diff`.
Neither view modifies, stages, reverts, or merges files. The agent does not
receive this endpoint as a tool, and the response is not cached.

- `?scope=task` (default) is the current task in this session. A new sent
  message starts its own task; continuation and retries of one Goal keep
  that task. The response is in memory and is not copied to forks or restored
  from checkpoints. A task on the first turn has its own ID even if it has
  not written anything.
- `?scope=git` shows the configured workspace worktree regardless of author.
  Each entry is labeled `staged` (HEAD to index), `unstaged` (index to
  working copy), `untracked`, or `conflict`. The same path may appear
  more than once. Renames are shown as a deletion and an addition.

Each file entry carries its relative path, layer, change and content kind.
Text hunks contain old and new ranges and `context`, `remove` and `add`
lines with line numbers and final-newline information. Binary, oversized,
non-regular and unavailable files are metadata-only. Protected paths are
omitted and recognizable credential lines are replaced with `[redacted]`.
Redaction is not a replacement for keeping secrets out of source files.

Task attribution comes from successful native `write` and `edit` receipts,
including calls routed through Code Mode. The prior image is the file
observed when the broker opens it, not HEAD. Prior edits by the user therefore
remain context. If two receipts do not join exactly, the file is reported as
`interleaved` without a combined patch. Shell operations and uncaptured
effects may set `unattributedChanges`; unmerged isolated worktree changes
are not attributed to the parent task. There is no native task delete
operation; deletions seen by Git are shown in Git Diff.

Git metadata uses standard status and object commands with optional locks,
hooks, filesystem monitors, and external filters disabled. Worktree text
is read only through the path-checked file broker. If the broker cannot
provide that text, the entry remains visible without a patch. The API fixes
review inputs to the session's configured workspace, exposes at most 32
entries, limits textual hunks to 600 lines per image and 48 KiB per image,
and rejects oversized Git inventories.

## Local verification

```sh
dotnet build -m:1 -c Release -warnaserror
dotnet run --no-build -c Release --project Checks -- --portable
python3 Checks/diff_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
```

On Unix, add `--native` to the Python command to exercise Task Diff after
real isolated broker edits and writes. This requires the platform's normal
native isolation to work. The standard native Checks suite also covers the
broker receipts. Tests use a synthetic repository and loopback model only.
