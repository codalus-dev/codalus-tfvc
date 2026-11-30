# Changelog

## 0.1.0-preview.3

Needs Codalus IDE's plugin API 1.4.0.

- **The Pending Changes window**, TFVC's own as Git Changes is Git's: the workspace, a comment and Check In, Included, Excluded and Detected Changes, several files selected at once, and a file's right-click menu (Compare with Workspace Version, Exclude or Include, Undo, View History, Include in Pending Changes). Connect opens it; TFVC: Show Pending Changes too.
- **Excluded changes**: left out of Check In (in either window), and remembered per workspace across restarts.
- Undo, Check Out and Include work on several files at once.

## 0.1.0-preview.2

- **Connect to TFVC Workspace…** (File menu, the Source Control Providers window's toolbar, the command palette): pick one of your workspaces on a collection or create one (local or server), browse to a server folder and map it to a local folder, get the files and open the folder. When tf isn't signed in, tf's own sign-in runs in a terminal. The setting `tfvc.collection` suggests the collection.

## 0.1.0-preview.1

The first preview, for Codalus IDE with plugin API 1.3.0:

- The workspace of the open solution in the Source Control Providers window: pending changes, a local workspace's detected changes, and compare with the workspace version.
- Check in with a comment, Get Latest Version, Refresh.
- Check out on edit for server workspaces (`tfvc.checkOutOnEdit`), and Check Out for Edit, Undo, Include and View History on a file's menus.
- The user's tf on every system: the classic IDE's tf.exe on Windows, Team Explorer Everywhere's command-line client anywhere (`tfvc.location`).
