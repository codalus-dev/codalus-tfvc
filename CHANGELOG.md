# Changelog

## 0.5.0-preview.2

What the first try on a real server found, with everything in 0.5.0-preview.1. Needs Codalus IDE 1.6 or later (plugin API 1.8.0).

- **View History** opens a window of its own, as the classic IDE's, instead of writing to the Output window: the changesets with their change, user, date, path and comment, the files each one changed, and Compare, Compare with Local, View and Get This Version.
- **New and deleted files of a server workspace** show in Pending Changes. Files you add or delete while the solution is open are pended by themselves (`tfvc.pendNewFiles`); those that were already there are listed under Detected. `.tfignore` files are followed.
- **Fixed: a file you undo or suspend was checked out again** when it was open in the editor, so it stayed in Pending Changes without a change, and Resume asked about work in progress that wasn't there.
- **Fixed: dates and names in Greek (and other languages) were broken** in the Source Control Explorer's Last Check-in, and dates now show in your own short format.
- **Fixed: conflicts that tf names by a relative path** didn't show in Resolve Conflicts.
- **Fixed: SQL Server Management Studio's tf.exe was used** instead of the classic IDE's when both are installed.

## 0.5.0-preview.1

A preview to try on a real TFVC server, with everything in 0.4.0-preview.1. Needs Codalus IDE 1.6 or later (plugin API 1.8.0).

- **My Work**, a page of Team Explorer: **Suspend** moves the included changes and their comment to a shelveset and takes them out of the workspace, and **Resume** brings them back and deletes it. With work in progress, Resume asks whether to suspend that first. A shelveset whose changes left a conflict stays.
- **Related Work Items** on Pending Changes: work item numbers go in the comment as `#123`, and the server links them when you check in.
- **Check-in policies and notes**: when tf stops a check-in, Pending Changes says which policies failed, with a reason to **Override and Check In**, and asks for the check-in notes that need a value.
- **Fixed: Check In, Shelve and other buttons stayed disabled** after a warning until you closed its notification.

## 0.4.0-preview.1

A preview to try on a real TFVC server before 0.4.0. Needs Codalus IDE 1.6 or later (plugin API 1.8.0). It has all of 0.3.0, which wasn't released on its own.

- **Branch…, Merge… and View Hierarchy…** in the Source Control Explorer, from **Branching and Merging** in its toolbar and an item's right-click menu. **Branch…** copies a folder or a file with its history from any version; **Merge…** merges everything up to a version, or the changesets you select from those the target doesn't have; **View Hierarchy…** shows an item's branches. Branches and merges are pending changes until you check them in.
- **A branch merge's conflicts in Resolve Conflicts**: changes that don't overlap are merged by themselves (`tfvc.autoMerge`), and **Merge in Merge Editor** opens the rest with your branch's version, the source branch's and the version before the merged changesets.

## 0.3.0

Needs Codalus IDE 1.6 or later (plugin API 1.8.0).

- **Resolve Conflicts**, a page of Team Explorer as in the classic IDE: the files that changed both here and on the server, after a get or an unshelve. **Merge in Merge Editor** (or a double-click) merges one in the IDE's merge editor, over the version your change is based on, and saves the text you accept in the file's own encoding; **Take Server Version…** and **Keep Local Version** take a whole file; **Auto-Resolve All** has tf merge those whose changes don't overlap. Actions → Resolve Conflicts…, a link on Pending Changes while there are conflicts, and TFVC: Resolve Conflicts open it.
- **Get Latest Version and Unshelve merge what doesn't overlap by themselves** (`tfvc.autoMerge`, on by default), say how many files they merged, and lead to the rest with a **Resolve Conflicts** button instead of failing. So does a check-in tf refuses because of conflicts.
- **Compare with files that aren't UTF-8**: with `tf.exe`, a server version in a legacy encoding no longer shows replacement characters.

## 0.2.0

Needs Codalus IDE 1.4 or later (plugin API 1.7.0).

- **Team Explorer** replaces the Pending Changes window: pages under Back and Home buttons. **Home** shows the team project with tiles for Pending Changes, the Source Control Explorer, Work Items and Builds (the web portal), and Settings; the Web Portal and Task Board links; and the solutions in the workspace's working folders, to open. **Settings** has Manage Workspaces and the TFVC settings. View → Team Explorer opens it.
- **The Source Control Explorer**, in a document tab: the collection's folders as a tree (each read when it's expanded), the selected folder's items with everyone's pending changes, whether you have the latest version and the last check-in, and the source location. Its toolbar and right-click menu: Get Latest Version, Get Specific Version…, Check Out for Edit, Check In, Undo, Compare with Latest Version, View History, Open, Map to Local Folder…, New Folder…, Add Items to Folder…, Rename…, Delete…, Cloak, Decloak and Properties…. View → Other Windows opens it.
- **Pending Changes covers the whole workspace**: the pending changes of every working folder, not only the one the open solution is in. Check In, Shelve and Get Latest act on all of them.
- **The Workspace drop-down** switches to another of your workspaces on the collection, without closing the solution.
- **Ctrl+\, Ctrl+M** opens Team Explorer, as in the classic IDE.
- **Busy indicators**: a bar in Team Explorer and the Source Control Explorer says what tf is doing, and the button you pressed stays disabled until it's done. Reading folders, properties, history and shelvesets no longer waits for the workspace's other tf commands.

## 0.1.1

- **A check-in that fails says so.** When tf refused a check-in from the Pending Changes window (Check In, or Ctrl+Enter in the comment), nothing showed: the window stayed as it was and the error went only to the IDE's Plugins output. It now shows the error with **Show Output**, keeps your comment to try again, and when tf isn't signed in it offers **Sign In in a Terminal** and then checks in, as the commands do. The same holds for everything else the window runs with tf: Shelve, Find Shelvesets, Unshelve, Delete Shelveset, Promote, opening a shelveset and comparing its files.

## 0.1.0

The first release that isn't a preview, the same as 0.1.0-preview.7. Needs Codalus IDE 1.3 or later (plugin API 1.6.0).

- **Connect to TFVC Workspace…**: pick or create a workspace on a collection, map a server folder, get the files and open the folder.
- **Manage Workspaces…** and **Edit Workspace**: your workspaces on this computer or every one, their working folders (active or cloaked), Add, Edit and Remove.
- **The Pending Changes window**: Check In, Shelve and Find Shelvesets, Get Latest Version, Undo, included and excluded changes as trees or lists, detected adds and deletes to promote, compare with the workspace version and View History.
- **Read-only files of a server workspace** are checked out on edit or save (`tfvc.editing`, `tfvc.saving`), or through the **Check Out** dialog.
- **Signing in**: when tf isn't signed in, any command offers to run tf's sign-in in a terminal, then runs again. The plugin never asks for or stores credentials.
- Works with `tf.exe` (Windows) and Team Explorer Everywhere (Windows, macOS, Linux).

## 0.1.0-preview.7

- **Adding a workspace with `tf.exe`** (Manage Workspaces' **Add…**, and Connect's **New workspace…**) no longer fails with "The option collection is not allowed". `tf.exe` refuses `/collection` when it unmaps a folder, which the plugin does right after creating a workspace (to drop the `$/` mapping `tf.exe` adds) and when you remove a working folder in **Edit Workspace**.

## 0.1.0-preview.6

- **Signing in from any command.** When tf isn't signed in to the collection (TF30063, TF400813), every TFVC command (Get Latest Version, Check In, Shelve, Undo, Manage Workspaces…) asks to **Sign In in a Terminal**, runs tf's own sign-in there and then runs again. A refresh that fails the same way shows a notification with the same button. Before, only Connect offered it, and everything else just said tf wasn't authorized.

## 0.1.0-preview.5

Needs Codalus IDE 1.3 or later (plugin API 1.6.0).

- **Read-only files of a server workspace** follow the classic IDE's options. Editing one checks it out (`tfvc.editing`: check out automatically, prompt for check out, or do nothing), and so does saving it (`tfvc.saving`: check out automatically, prompt, or save as). Prompt shows the **Check Out** dialog, with the files to check out and the lock to take. A file that isn't checked out keeps your edits in the editor until you save (`tfvc.allowEditingCheckedIn`). Saving one no longer fails with "access denied". The setting `tfvc.checkOutOnEdit` is replaced by `tfvc.editing`.
- **Manage Workspaces…** (File menu, Pending Changes' Actions, Connect's list, the command palette): your workspaces on a collection, on this computer or on every one; Add…, Edit… (name, comment, working folders active or cloaked, server folders browsed) and Remove.
- Confirmations (Undo, Delete Shelveset, a folder that isn't empty, signing in) are modal dialogs, not notifications that can be missed.

## 0.1.0-preview.4

- **Connect** no longer maps the whole collection (`$/`) to the folder Codalus IDE runs in, usually your home folder, when it creates a workspace with `tf.exe`. That mapping stopped the next new workspace with "The path … is already mapped in workspace …". A new workspace now has only the folder you chose. A workspace an earlier version created keeps the extra mapping: remove it with `tf workfold /unmap /workspace:<name> <folder>`.

## 0.1.0-preview.2

Needs Codalus IDE 1.2 or later (plugin API 1.5.0).

- **Connect to TFVC Workspace…** (File menu, the Source Control Providers window's toolbar, the command palette): pick one of your workspaces on a collection or create one (local or server), browse to a server folder and map it to a local folder, get the files and open the folder. When tf isn't signed in, tf's own sign-in runs in a terminal. The setting `tfvc.collection` suggests the collection.
- **The Pending Changes window**, TFVC's own as Git Changes is Git's, laid out as the classic IDE's: Check In, Shelve and Actions; the comment (Ctrl+Enter checks in); Included and Excluded Changes as folder trees with file icons (or a list), Exclude All, Include All and a Detected link to Promote Candidate Changes; several files selected at once, and a file's or folder's right-click menu (Compare with Workspace Version, Exclude or Include, Undo, View History). Connect opens it; TFVC: Show Pending Changes too.
- **Shelve** the included changes (keeping them or not), and **Find Shelvesets**: a shelveset's files compared with the versions they were shelved from, Unshelve and Delete.
- **Excluded changes**: left out of Check In (in either window), and remembered per workspace across restarts.
- Undo, Check Out and Include work on several files at once.

## 0.1.0-preview.1

The first preview, for Codalus IDE with plugin API 1.3.0:

- The workspace of the open solution in the Source Control Providers window: pending changes, a local workspace's detected changes, and compare with the workspace version.
- Check in with a comment, Get Latest Version, Refresh.
- Check out on edit for server workspaces (`tfvc.checkOutOnEdit`), and Check Out for Edit, Undo, Include and View History on a file's menus.
- The user's tf on every system: the classic IDE's tf.exe on Windows, Team Explorer Everywhere's command-line client anywhere (`tfvc.location`).
