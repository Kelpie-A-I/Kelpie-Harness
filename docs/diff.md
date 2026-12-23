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
remain context. If two receipts do not join exactly, the journal does not
claim a combined agent-authored patch.

For writable tasks with a workspace, the Harness also takes read-only
observations before execution and after the turn and its delegates end. This
works without Git and covers persistent changes made through shell commands,
Code Mode, local effects of MCP calls, and same-workspace delegates. The
`observed` layer shows the net creation, modification or deletion, including
rename as deletion plus creation. Where an exact receipt already describes the
net change, there is only a `task` entry. Otherwise the observed patch is
not proof of authorship: a concurrent user or process could also have made
changes. Entries from isolated writable delegates carry a `worktree` UUID and
are not changes applied to the parent checkout. A disposable shell copy that
was never written back is not a workspace change.

`workspaceObservation` is `pending` during execution, `complete` when the
bounded scan finished, `partial` when the scanner could not inspect all
eligible files, or `not-applicable` when no writable workspace was scanned.
Receipts remain available while scanning and if a snapshot fails. An
incomplete inventory does not turn missing observations into deletions.
Effects outside the configured roots, remote-only effects, transient changes
reverted before the final snapshot, protected paths and empty directories
are outside this file review. The scanner never reads a symlink's target.

Each observation is limited to 4 seconds, 4,096 directory entries, 1 MiB of
retained text, and 32 MiB of file hashing. Large files and exhausted hashing
budgets fall back to size and timestamp, so these scans are marked partial.
At most four isolated worktrees and 32 total entries are retained for review.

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
