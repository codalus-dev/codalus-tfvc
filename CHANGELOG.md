# Changelog

## 0.1.0-preview.2

- **Connect to TFVC Workspace…** (File menu, the Source Control Providers window's toolbar, the command palette): pick one of your workspaces on a collection or create one (local or server), browse to a server folder and map it to a local folder, get the files and open the folder. When tf isn't signed in, tf's own sign-in runs in a terminal. The setting `tfvc.collection` suggests the collection.

## 0.1.0-preview.1

The first preview, for Codalus IDE with plugin API 1.3.0:

- The workspace of the open solution in the Source Control Providers window: pending changes, a local workspace's detected changes, and compare with the workspace version.
- Check in with a comment, Get Latest Version, Refresh.
- Check out on edit for server workspaces (`tfvc.checkOutOnEdit`), and Check Out for Edit, Undo, Include and View History on a file's menus.
- The user's tf on every system: the classic IDE's tf.exe on Windows, Team Explorer Everywhere's command-line client anywhere (`tfvc.location`).
