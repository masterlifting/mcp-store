# Workflow cleanup and archive

`task_clean` accepts exactly `projectRoot`, `taskId`, and `operation` (`cleanup`
or `archive`). Before either operation can inspect or mutate task content, it
must validate the requested project/task identity and parse the strict runtime
format. The DTO task ID must equal the requested task-directory ID. An identity
mismatch or an invalid schema fails closed without mutation; such files are not
migrated or rewritten.

Cleanup requires a complete task with a current terminal handoff and removes only
the contents of `temp/` and `.src/`, preserving each empty directory when present. Archive
requires a complete task, removes `temp/` and `.src/`, then moves the whole remaining task
directory to `.tasks/.archive/<TASK-ID>` without replacing an existing entry.
Neither operation changes runtime bytes, complete state, or revision; archive is not
looked up by active task operations.

Identity is checked against the original task directory before archive; the move
retains the runtime bytes. Do not rebind an archive as a task under its new
filesystem location. Cleanup/archive are not
recovery, migration, or installation procedures.

The consumer must stop or await its own task processes before requesting cleanup.
The existing Workflow mutex coordinates participating Workflow operations only.
Traversal uses managed `System.IO` and deletes files and empty directories
explicitly. Inside `temp/` and `.src/`, which holds the task's repository clones, a link or
reparse point is deleted as an entry and its target is never visited, and the
ReadOnly attribute is cleared before deletion (Git writes read-only object
files); uncommitted or unpublished clone work is deleted without a further
check. Neither `temp/` nor `.src/` itself may be a link, and a link in durable content
(`runtime.json`, `docs/`, `scripts/`) fails closed. Files written outside
`temp/` and `.src/` are never scanned or deleted. Filesystem and access
errors are returned as failures; temporary cleanup may be partial if interrupted,
but retained files are not selected for deletion. Archive uses a normal whole-
directory move on the same volume; it is not a copy/rollback transaction and
does not claim protection against unrelated hostile filesystem writers.

## Manual qualification

Use an authorized disposable project root, never real task data. Create eligible
fixtures through supported Workflow operations; do not edit runtime files to
manufacture complete state (see [manual verification](Verification.md#native-user-confirmation-disposable-only)).
Verify the requested identity is checked before cleanup and archive, and that
unrecognized-format and wrong-task copies reject without any byte changes. Then verify cleanup and repeat cleanup preserve runtime, scripts,
and docs bytes; verify absent `temp/` and `.src/` succeed and empty directories are retained.
Verify archive moves the complete
durable tree without `temp/` or `.src/`, preserves file hashes, rejects tasks without a current handoff and any occupied
destination, and reports filesystem/access failures. Verify that a clone with
read-only object files and a junction or symbolic link inside `.src/` are
deleted while the link target survives; check the same link behavior inside `temp/`.
Verify links at `.src/` and `temp/`, a file in either directory's place, and a link in `docs/` fail closed.
Exercise observed file-in-use errors only where they can be created safely.
Record unrun cases as unqualified; this document is guidance, not execution
evidence.
