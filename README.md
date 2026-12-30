# TFVC for Codalus IDE

A [Codalus IDE](https://github.com/codalus-dev/codalus-ide) plugin for TFVC (Team Foundation Version Control), on Azure DevOps Services and Azure DevOps Server. It works through **your own tf command-line client**, on Windows, macOS and Linux, and signs in with the credentials tf already keeps.

It needs Codalus IDE 1.6 or later (plugin API 1.8.0). Install it from the Plugin Gallery.

## What it does

**Connect to TFVC Workspace…** (File menu, the Source Control Providers window's toolbar, the command palette) gets you started:

1. The collection's URL (`https://dev.azure.com/<organization>/`, or a server's collection; `tfvc.collection` suggests one).
2. One of your workspaces on it, or **New workspace…**, local or server (**Manage workspaces…** is in the same list).
3. For a new mapping: a team project and a folder in it, browsed level by level (**Map this folder**), and a local folder for it.
4. It creates the workspace, maps the folder, gets the files (cancellable) and opens the folder. A workspace that has a mapping already just opens its folder.

When tf isn't signed in to the collection, **Sign In in a Terminal** runs tf's own sign-in in a terminal, and Connect goes on when it's done (every other TFVC command offers the same, then runs again).

**Manage Workspaces…** (File menu, Team Explorer's Settings and Pending Changes' Actions, Connect's list, the command palette) is the classic IDE's dialog: your workspaces on the open workspace's collection (or one you name), on this computer or, with **Show remote workspaces**, on every computer. **Add…** and **Edit…** open **Edit Workspace**: the name, the comment, a new workspace's location (local or server), and the working folders, each added or edited in a dialog of its own (active or cloaked, the server folder browsed with **Browse…**, the local folder with your system's folder picker). Nothing changes until OK; when tf refuses something, the dialog says why and stays open. **Remove** deletes a workspace after asking: its pending changes are lost, its files stay on disk.

### Team Explorer

**Team Explorer** (View → Team Explorer, `Ctrl+\`, `Ctrl+M`, or TFVC: Team Explorer; Connect opens it) is the workspace's window, as the classic IDE's: pages under **Back** and **Home** buttons and a **Refresh** button. While tf works, a bar under them says what's running ("Getting files…", "Reading the pending changes…"), and the button you pressed stays disabled until it's done. Long operations (Get Latest, Check In, Shelve) also show their progress in the status bar.

- **Home**: the team project and its collection, and tiles for **My Work**, **Pending Changes**, **Source Control Explorer**, **Work Items** and **Builds** (the project's pages on the web portal, in your browser) and **Settings**. **Project** has the **Web Portal** and **Task Board** links. **Solutions** lists the solutions (`.sln`, `.slnx`) in the workspace's working folders (found in the background, four folders deep, past `bin`, `obj`, `node_modules` and cloaked folders): double-click one to open it. **New…**, **Open…** and **Show Folder View** are there too, with the **Workspace** drop-down.
- **Settings**: **Manage Workspaces…**, Connect, the TFVC settings and tf's output.
- **The Workspace drop-down** (Home, Pending Changes and the Source Control Explorer) switches to another of your workspaces on the collection: Team Explorer, the Source Control Explorer and the Source Control Providers window follow it. The open solution stays open.

### Pending Changes

The daily loop, for the current workspace (the one your solution or folder is in, until you pick another): every pending change in **all of its working folders**, not only the folder that's open. On Team Explorer's **Pending Changes** page (TFVC: Show Pending Changes), laid out as the classic IDE's:

- **Check In**, **Shelve** (Shelve…, Find Shelvesets) and **Actions** (Get Latest Version, Refresh, Undo All…, Connect to TFVC Workspace…, Manage Workspaces…) at the top, then the **Comment** (Ctrl+Enter checks in).
- **Related Work Items** takes work item numbers (`123, 456`). They're written in the comment as `#123`, and the server links those items when you check in; each number is a link to the item on the web portal. A `#123` you type in the comment shows up in the box too.
- **Policy Warnings** and **Check-in Notes** appear when tf stops a check-in: the policies that failed, with a reason to **Override and Check In**, and the notes that need a value.
- **Included Changes**, with **Exclude All** and **View Options** (a folder tree with the icon theme's file icons, or a list), and **Excluded Changes**, with **Include All** and a **Detected: N add(s)** link to **Promote Candidate Changes** (the new and deleted files on disk that aren't pending: promote the selected ones, or all). See [New and deleted files](#new-and-deleted-files).
- Select several files with Ctrl and Shift; double-click one to compare it with its workspace version. A file's **right-click menu** (or `Shift+F10`): **Compare with Workspace Version**, **Exclude** or **Include**, **Undo Pending Changes…** and **View History**; a folder's acts on its files.
- **Check In** checks in the included changes only. The excluded ones stay excluded across restarts, per workspace, until they're checked in or undone.
- **Shelve…**: a name, the comment and **Preserve pending changes locally** (off: the changes are undone once shelved), for the included changes.
- **Find Shelvesets**: yours, or an owner's (`*` for everyone's). A shelveset's page shows its comment and files: double-click one to compare it with the version it was shelved from, then **Unshelve** or **Delete…**; the list's right-click menu has the same.

The same changes are in the IDE's shared **Source Control Providers** window, with its own commit box and a file's menu there.
- **Read-only files of a server workspace**, as the classic IDE's options for checked-in items: start typing in one and it's checked out (`tfvc.editing`: check out automatically, prompt for check out, or do nothing), and saving one checks it out too (`tfvc.saving`: check out automatically, prompt, or save as another file). **Prompt for check out** shows the **Check Out** dialog: the files with check boxes and the lock to take (unchanged, none, check-in or check-out). While a file isn't checked out, your edits stay in the editor, under a bar with **Make Writable**, until you save (`tfvc.allowEditingCheckedIn`; off, the file can't be edited). Local workspaces need no check-out.
- Confirmations (Undo, Delete Shelveset, Remove Workspace) are the IDE's modal dialogs.
- **Check Out for Edit**, **Undo** and **View History** on the editor's right-click menu.

### New and deleted files

- **In a local workspace**, tf finds them itself: they're listed under **Detected**, and you promote the ones to check in.
- **In a server workspace**, tf doesn't look for them, so the plugin does, in the open solution's folder: it compares the files on disk with the ones the workspace has (`tf dir -version:W`). A file you add while the solution is open is pended as an add by itself, and one you delete as a delete, as the classic IDE does (`tfvc.pendNewFiles`; off, they're listed under **Detected**, as are more than 200 at once). Files that were already there when the solution opened are listed under **Detected**, for you to choose from. A new file whose add you undo goes back there, and isn't added again.
- **Left out**: what the classic IDE's local workspaces ignore by default (`bin`, `obj`, `.vs`, `packages`, `node_modules`, `.git`, `*.user`, `*.log` and the like), and what your `.tfignore` files say, `!` patterns included.

### View History

**View History** (the editor's right-click menu, a pending change's, or the Source Control Explorer's) opens the item's **History** in a document tab, as the classic IDE's: **Changeset**, **Change**, **User**, **Date**, **Path** and **Comment**, the latest 100 first, with **Show More** for older ones. **Source location** takes another path.

- **Changeset Details** (or a double-click) shows the whole comment and every file the changeset changed, beside the list. Double-click one of those to compare it with the version before.
- **Compare** opens the diff with the version before, or between two changesets when two are selected. **Compare with Local** takes your copy. **View** opens the version, read-only.
- **Get This Version** gets the file or folder as of that changeset.
- A folder's history has everything under it: compare its files from Changeset Details.

### My Work

**My Work** (Team Explorer's Home, or TFVC: My Work) puts work aside and brings it back, as the classic IDE's:

- **Suspend** moves the included changes and their comment to a shelveset on the server, named `Suspended - <description>`, and takes them out of your workspace. Excluded changes stay. Without a description, the comment's first line names it.
- **Suspended Work** lists them. **Resume** brings the changes and the comment back, then deletes the shelveset. With work in progress it asks first: suspend that, or bring the changes in beside it. When a conflict is left to resolve, the shelveset stays until you delete it.
- **View Changes** (or a double-click) shows a suspended shelveset's files, and **Delete…** removes it after asking.

Suspended work is an ordinary shelveset, so another computer's Codalus or the classic IDE's Find Shelvesets has it too. The list has only the work suspended here in Codalus: bring back any other shelveset with Find Shelvesets. The open documents, breakpoints and window layout aren't kept.

### Resolving conflicts

A file has a conflict when you and someone else changed it since you got it, and tf won't check it in until it's resolved. **Get Latest Version** and **Unshelve** merge the files whose changes don't overlap by themselves (tf's own merge; turn it off with `tfvc.autoMerge`), and a notification leads to the rest with **Resolve Conflicts**. The page is also in Pending Changes' **Actions**, behind a link there while there are conflicts, and in the command palette (TFVC: Resolve Conflicts).

- **Merge in Merge Editor** (or double-click the file) opens the IDE's merge editor on your version and the server's (or the shelved one), over the version your change is based on. **Accept Merge** saves the text to the file, in its encoding, and resolves the conflict; closing the tab leaves it. Save the file first if it has unsaved edits: the merge is of the file on disk.
- **Take Server Version…** replaces your edits with the server's version, after asking. **Keep Local Version** keeps the file as you have it: checking it in then replaces the server's changes.
- **Auto-Resolve All** has tf merge the files whose changes don't overlap.
- The merge editor takes text files with an edit on both sides. A conflict of a rename, a delete, an add or a binary file takes one of the versions, and a conflict that something else left (a `tf merge` in a terminal) is resolved with `tf resolve`. A branch merge's conflicts are under [Branching and merging](#branching-and-merging).

### Source Control Explorer

**Source Control Explorer** (View → Other Windows, Team Explorer's Home, or TFVC: Source Control Explorer) opens in a document tab, at the open solution's server folder, as the classic IDE's:

- The collection's folders as a tree on the left. Each folder is read from the server (`tf dir`) when you first expand it, and kept until **Refresh**.
- On the right, the selected folder's **Local Path** (or **Not mapped**, a link to map it) over its items: **Name**, **Pending Change** and **User** (everyone's pending changes, not only yours), **Latest** (whether your workspace has the latest version: Yes, No, Not downloaded) and **Last Check-in** (a short date and time; Properties… has tf's own). A folder tf can't read says so in the tree and on the right, with tf's error; when tf isn't signed in, **Sign In in a Terminal** signs in and reads it again. The names come first; the rest follows as tf answers. Your workspace's pending adds are listed too. Double-click a folder to open it, a file to open it in the editor (the workspace's copy, or the server's latest version, read-only, when you don't have it).
- **Source location** takes a server path to go to; the **Workspace** drop-down switches the workspace.
- The toolbar and an item's right-click menu: **Refresh**, **New Folder…**, **Add Items to Folder…** (the files and folders in its local folder that the server doesn't have, to check), **Get Latest Version**, **Check Out for Edit**, **Check In Pending Changes…** (Team Explorer's Pending Changes), **Undo Pending Changes…**, **Compare with Latest Version** and **View History**, and under **Advanced**: **Get Specific Version…** (a changeset, a date, a label or the workspace's version, and whether to overwrite writable files or get every file again), **Map to Local Folder…**, **Open**, **Rename…**, **Delete…**, **Cloak**, **Decloak** and **Properties…**.

### Branching and merging

**Branching and Merging** in the Source Control Explorer's toolbar, and an item's right-click menu:

- **Branch…** copies a folder or a file, with its history, to a new server path: from the latest version, a changeset, a date, a label or the workspace's version. The target must be mapped (or in a mapped folder), and **Download the target item to your workspace** gets its files too. The branch is a pending change: check it in to create it on the server.
- **Merge…** is the classic IDE's merge wizard in one dialog. Pick the source and the target (the branches tf knows as the source's parent and children are offered), then **All changes up to a specific version** or **Selected changesets**: the ones the target doesn't have, with their comments, of which you select one or several that follow each other. The merge is pending changes in the target, to look at and check in. For two folders that were never branched from each other, check **The branches aren't related (baseless merge)**.
- A merge's conflicts go to **Resolve Conflicts**, as a get's do: the changes that don't overlap are merged by themselves (`tfvc.autoMerge`), **Merge in Merge Editor** opens your branch's version and the source branch's over the version before the merged changesets, and **Take Server Version…** takes the source branch's. After the IDE restarts, it no longer knows which branch a conflict came from: resolve a merge's conflicts before you close it, or take one of the versions.
- **View Hierarchy…** shows an item's branches, each under the one it was branched from.

tf has no command to convert a folder to a branch, or to tell a branch from a folder: the explorer shows branches as folders, and **Convert to Branch** stays in the classic IDE. Branching and merging work on folders too.

Reading folders, properties, history and shelvesets doesn't wait for the workspace's own tf commands: you can browse while Get Latest runs.
- **Get Latest Version** and **Refresh** also in the command palette (TFVC: …).

Every tf command it runs, and what tf wrote, is in the Output window's **TFVC** channel (TFVC: Show Output).

### Limits

- tf checks policies and notes only when it checks in, so the warnings appear after **Check In**, not before.
- tf can't associate a work item itself. A policy that requires one always fails with tf: name the items in Related Work Items, and override it.
- Team Explorer Everywhere evaluates only its own policies, not the ones installed for the classic IDE.
- A check-in note can't have a semicolon: tf ends the value there.
- Work items and builds open in the web portal, not in the IDE.
- In a server workspace, a file renamed in Solution Explorer is pended as a delete and an add, so its history starts over: **Rename…** in the Source Control Explorer keeps it.
- History has no Labels tab, and doesn't follow a file past a rename or a branch.

## Your tf

| System | tf | Status format it reads |
|---|---|---|
| Windows | the classic IDE's `tf.exe` (Team Explorer), or Team Explorer Everywhere's `tf.cmd` | detailed text (`tf.exe`), XML (Team Explorer Everywhere) |
| macOS, Linux | Team Explorer Everywhere's command-line client (`tf`, on Java) | XML |

The plugin looks in the `tfvc.location` setting, then on `PATH`, then (Windows) in the newest installation of the classic IDE that has Team Explorer, through `vswhere` (another product that brings `tf.exe`, such as SQL Server Management Studio, comes last). It runs one tf process per operation, never waits for input (`-noprompt` where tf has it, and no standard input), and runs `tf.exe` in English (`VSLANG=1033`) so its output can be read whatever the classic IDE's language.

Team Explorer Everywhere: download `TEE-CLC-<version>.zip` from its [releases](https://github.com/microsoft/team-explorer-everywhere/releases), unzip it, put the folder on `PATH` (or set `tfvc.location`), and accept its license once: `tf eula -accept`.

### Signing in

The plugin never asks for or stores credentials: tf does.

- `tf.exe` uses your Windows account and the credentials the classic IDE saved.
- Team Explorer Everywhere: sign in once in a terminal, with a [personal access token](https://learn.microsoft.com/azure/devops/organizations/accounts/use-personal-access-tokens-to-authenticate) for Azure DevOps Services, and tf keeps it:

  ```bash
  tf workspaces -collection:https://dev.azure.com/<organization>/ -login:<you>,<token>
  ```

When tf isn't signed in (TF30063, TF400813), the plugin doesn't wait on a prompt nobody sees: Connect, every TFVC command and the notification of a failed refresh offer **Sign In in a Terminal**, which runs tf's sign-in there (`tf workspaces -collection:<url>`), where tf asks for what it needs. The command then runs again.

## Settings

| Setting | Default | |
|---|---|---|
| `tfvc.location` | empty | The tf to use. Empty: `PATH`, then the classic IDE's installations (Windows). |
| `tfvc.collection` | empty | The collection Connect suggests when you aren't in a workspace. |
| `tfvc.editing` | `checkOut` | Editing a read-only file of a server workspace: `checkOut` (automatically), `prompt` (the Check Out dialog) or `nothing`. |
| `tfvc.saving` | `checkOut` | Saving one: `checkOut`, `prompt`, or `saveAs` (another file). |
| `tfvc.pendNewFiles` | `true` | In a server workspace, pend files added to or deleted from the open solution's folder by themselves. Off: they're listed under Detected. |
| `tfvc.autoMerge` | `true` | After Get Latest Version, Unshelve or Merge…, merge the files in conflict whose changes don't overlap. Off: every conflict is left for you. Team Explorer Everywhere's `tf get` may still merge some by itself. |
| `tfvc.allowEditingCheckedIn` | `true` | Keep your edits of a file that isn't checked out in the editor until you save. Off: it can't be edited. |

## Building and testing

```bash
dotnet build Codalus.Tfvc.slnx
dotnet test
dotnet pack src/Codalus.Tfvc -c Release -o artifacts
```

The tests run the plugin in memory (`Codalus.Plugins.Testing`) with a stand-in for tf: they never reach a server or need a real tf. tf's output formats are in `tests/Codalus.Tfvc.Tests/Recorded/`; when a real tf writes something they don't cover, add its output there with a test. Its `README.md` lists the files that are stand-ins until a real tf records them (`eng/record-tf.ps1` for `tf.exe`, `eng/record-tf.sh` for Team Explorer Everywhere).

Until Codalus IDE publishes the plugin API a change needs, `eng/ide-packages.sh <codalus-ide checkout>` packs it into `.ide-packages/`, which the build uses when the folder is there. CI and the release do the same while `eng/ide-ref.txt` names a Codalus IDE tag (a nightly that has the API): delete that file once nuget.org has it.

To try it in Codalus IDE: `codalus --plugin-dir src/Codalus.Tfvc/bin/Debug/net10.0`, or open `Codalus.Tfvc.slnx` and use **Debug → Run Plugin in Development Instance**.

## Releasing

Every change reaches `main` through a pull request, and merging one releases it: there's no tag to push. The version is in two places that must agree: `src/Codalus.Tfvc/Codalus.Tfvc.csproj` (`<Version>`) and `src/Codalus.Tfvc/codalus-plugin.json` (`version`); a test checks. To release, raise both in the pull request. When it merges, the release workflow tests on Windows, macOS and Linux and releases the version:

- It creates the tag `v<version>` on the merged commit and a GitHub release with the package (a prerelease for a version with a suffix).
- It pushes the package to nuget.org, where the Plugin Gallery finds it.

A merge that keeps a released version only runs the tests. When a step fails, nothing stays published: the release and its tag are removed, and the next merge tries the same version again.

nuget.org's trusted publishing, once:

- On nuget.org, add a policy for **Repository Owner** `codalus-dev`, **Repository** `codalus-tfvc`, **Workflow File** `release.yml`, **Environment** `nuget`.
- On GitHub, create the environment `nuget`, with deployments from the `main` branch only, and the secret `NUGET_USER` (the nuget.org user who made the policy). Without `NUGET_USER` the release skips nuget.org.

## License

MIT.
