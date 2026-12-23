# Roadmap

The maintainer's plan of 2026-12-21: the README's **Not yet** list, one minor version at a time, each shipped alongside a Codalus IDE minor release (the IDE's plan is in codalus-ide's `docs/roadmap.md`, *Release plan*). A version is released by raising it in its last pull request (CLAUDE.md). Open questions are settled with the maintainer before each version is built, and each version gets its QA pass in the real IDE.

| Version | With Codalus IDE | What it adds |
|---|---|---|
| 0.3 | 1.6 | **Resolving conflicts**: Team Explorer's Resolve Conflicts page after a Get, Unshelve or Merge that leaves conflicts (`tf resolve`): Take Server, Keep Local, and Merge in the IDE's merge editor, with Get Latest's notification leading there |
| 0.4 | 1.7 | **Branching and merging**: Branch… and Convert to Branch in the Source Control Explorer, branches shown as such, Merge… with the source, the target and the changesets to merge (`tf merge`, its candidates), conflicts through 0.3's page |
| 0.5 | 1.8 | **Check-in policies, work items and My Work**: associating work items with a check-in, the policies' warnings and an override reason where tf has them, and My Work's suspend and resume (shelvesets) |

## Open questions, settled before each version

- **0.3** (settled 2026-12-23: plugin API 1.8.0's `ShowMergeEditorAsync`, in Codalus IDE 1.6; conflicts whose changes don't overlap are merged after a get, with `tfvc.autoMerge` to turn it off): does the IDE's plugin API open its merge editor (three versions, a result)? If not, the API comes first, in the IDE release before the plugin's (and the manifest's `engines` and the package reference move together).
- **0.4**: which branch operations Team Explorer Everywhere's `tf` and `tf.exe` both offer, and what the plugin does where only one does.
- **0.5**: how work items are found and associated without the plugin signing in itself (tf's own sign-in only), and which check-in policies tf evaluates on the client.
