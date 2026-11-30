# TFVC for Codalus IDE

A [Codalus IDE](https://github.com/codalus-dev/codalus-ide) plugin for TFVC (Team Foundation Version Control), on Azure DevOps Services and Azure DevOps Server. It works through **your own tf command-line client**, on Windows, macOS and Linux, and signs in with the credentials tf already keeps.

> **Preview.** It needs Codalus IDE's plugin API 1.3.0 (a file's menu in the Source Control Providers window), which no release has yet. Until one does, its versions are previews (`0.1.0-preview.N`): turn on the setting `plugins.prerelease` to see them in the Plugin Gallery.

## What it does

**Connect to TFVC Workspace…** (File menu, the Source Control Providers window's toolbar, the command palette) gets you started:

1. The collection's URL (`https://dev.azure.com/<organization>/`, or a server's collection; `tfvc.collection` suggests one).
2. One of your workspaces on it, or **New workspace…**, local or server.
3. For a new mapping: a team project and a folder in it, browsed level by level (**Map this folder**), and a local folder for it.
4. It creates the workspace, maps the folder, gets the files (cancellable) and opens the folder. A workspace that has a mapping already just opens its folder.

When tf isn't signed in to the collection, **Sign In in a Terminal** runs tf's own sign-in in a terminal, and Connect goes on when it's done.

Then the daily loop, for the workspace your solution or folder is in:

- **Pending changes** in the **Source Control Providers** window (View → Other Windows): *Included Changes*, and a local workspace's *Detected Changes* (new and deleted files tf found on disk). Opening a file compares it with its workspace version.
- **Check in**: write a comment in the window's box and press **Check In** (Ctrl+Enter). Every pending change under the working folder is checked in.
- **Check out on edit**: start typing in a read-only file of a server workspace and it's checked out first (`tfvc.checkOutOnEdit`, on by default). Local workspaces need no check-out.
- **Undo**, **Include** (add a detected new file, delete a detected missing one) and **View History** on a file's right-click menu in the window; **Check Out for Edit**, **Undo** and **View History** on the editor's right-click menu.
- **Get Latest Version** and **Refresh** on the window's toolbar and in the command palette (TFVC: …).

Every tf command it runs, and what tf wrote, is in the Output window's **TFVC** channel (TFVC: Show Output).

Not yet: shelvesets, branching and merging, resolving conflicts (Get Latest says when there are some: resolve them with `tf resolve`), excluding pending changes from a check-in, work items and check-in policies.

## Your tf

| System | tf | Status format it reads |
|---|---|---|
| Windows | the classic IDE's `tf.exe` (Team Explorer), or Team Explorer Everywhere's `tf.cmd` | detailed text (`tf.exe`), XML (Team Explorer Everywhere) |
| macOS, Linux | Team Explorer Everywhere's command-line client (`tf`, on Java) | XML |

The plugin looks in the `tfvc.location` setting, then on `PATH`, then (Windows) in the newest installation of the classic IDE that has Team Explorer, through `vswhere`. It runs one tf process per operation, never waits for input (`-noprompt` where tf has it, and no standard input), and runs `tf.exe` in English (`VSLANG=1033`) so its output can be read whatever the classic IDE's language.

Team Explorer Everywhere: download `TEE-CLC-<version>.zip` from its [releases](https://github.com/microsoft/team-explorer-everywhere/releases), unzip it, put the folder on `PATH` (or set `tfvc.location`), and accept its license once: `tf eula -accept`.

### Signing in

The plugin never asks for or stores credentials: tf does.

- `tf.exe` uses your Windows account and the credentials the classic IDE saved.
- Team Explorer Everywhere: sign in once in a terminal, with a [personal access token](https://learn.microsoft.com/azure/devops/organizations/accounts/use-personal-access-tokens-to-authenticate) for Azure DevOps Services, and tf keeps it:

  ```bash
  tf workspaces -collection:https://dev.azure.com/<organization>/ -login:<you>,<token>
  ```

When tf can't sign in, the plugin says so (TF30063, TF400813) instead of waiting; Connect offers to run tf's sign-in in a terminal (`tf workspaces -collection:<url>`), where tf asks for what it needs.

## Settings

| Setting | Default | |
|---|---|---|
| `tfvc.location` | empty | The tf to use. Empty: `PATH`, then the classic IDE's installations (Windows). |
| `tfvc.collection` | empty | The collection Connect suggests when you aren't in a workspace. |
| `tfvc.checkOutOnEdit` | `true` | Check a read-only file out when you start editing it. |

## Building and testing

```bash
dotnet build Codalus.Tfvc.slnx
dotnet test
dotnet pack src/Codalus.Tfvc -c Release -o artifacts
```

The tests run the plugin in memory (`Codalus.Plugins.Testing`) with a stand-in for tf: they never reach a server or need a real tf. tf's output formats are in `tests/Codalus.Tfvc.Tests/Recorded/`; when a real tf writes something they don't cover, add its output there with a test.

To try it in Codalus IDE: `codalus --plugin-dir src/Codalus.Tfvc/bin/Debug/net10.0`, or open `Codalus.Tfvc.slnx` and use **Debug → Run Plugin in Development Instance**.

## Releasing

The version is in two places that must agree: `src/Codalus.Tfvc/Codalus.Tfvc.csproj` (`<Version>`) and `src/Codalus.Tfvc/codalus-plugin.json` (`version`); a test checks. Push a tag `v<version>` (`v0.1.0-preview.2`): the release workflow builds and tests on Windows, macOS and Linux, makes a GitHub release with the package (a prerelease for a version with a suffix), and pushes it to nuget.org, where the Plugin Gallery finds it.

nuget.org's trusted publishing, once: on nuget.org, add a policy for **Repository Owner** `codalus-dev`, **Repository** `codalus-tfvc`, **Workflow File** `release.yml`, **Environment** `nuget`; on GitHub, create the environment `nuget` (deployments from `v*` tags only) and the secret `NUGET_USER` (the nuget.org user who made the policy). Without `NUGET_USER` the release skips nuget.org.

## License

MIT.
