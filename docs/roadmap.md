# Roadmap

The maintainer's plan of 2026-12-21: the README's **Not yet** list, one minor version at a time, each shipped alongside a Codalus IDE minor release (the IDE's plan is in codalus-ide's `docs/roadmap.md`, *Release plan*). A version is released by raising it in its last pull request (CLAUDE.md). Open questions are settled with the maintainer before each version is built, and each version gets its QA pass in the real IDE.

| Version | With Codalus IDE | What it adds |
|---|---|---|
| 0.3 | 1.6 | **Resolving conflicts**: Team Explorer's Resolve Conflicts page after a Get, Unshelve or Merge that leaves conflicts (`tf resolve`): Take Server, Keep Local, and Merge in the IDE's merge editor, with Get Latest's notification leading there |
| 0.4 | 1.7 | **Branching and merging**: Branch… and View Hierarchy… in the Source Control Explorer, Merge… with the source, the target and the changesets to merge (`tf merge`, its candidates), conflicts through 0.3's page |
| 0.5 | 1.8 | **Check-in policies, work items and My Work**: associating work items with a check-in, the policies' warnings and an override reason where tf has them, and My Work's suspend and resume (shelvesets) |

## Open questions, settled before each version

- **0.3** (settled 2026-12-23: plugin API 1.8.0's `ShowMergeEditorAsync`, in Codalus IDE 1.6; conflicts whose changes don't overlap are merged after a get, with `tfvc.autoMerge` to turn it off): does the IDE's plugin API open its merge editor (three versions, a result)? If not, the API comes first, in the IDE release before the plugin's (and the manifest's `engines` and the package reference move together).
- **0.4**: both tf clients have `branch`, `branches` and `merge` (with its candidates); neither has a command for Convert to Branch, nor says which folders are branches. Convert to Branch is left out, the maintainer's choice (2026-12-26): it would need the classic IDE's own libraries, on Windows only. Its output formats are still to be recorded from a real tf (`Recorded/README.md`).
- **0.5** (settled 2026-12-29): work items are named by their numbers in the comment (`#123`), which the server links; tf has no option to associate them. Policies show after Check In, with a reason to override: tf evaluates them only then. What tf writes when it stops a check-in is still to be recorded from a real tf (`Recorded/README.md`).
