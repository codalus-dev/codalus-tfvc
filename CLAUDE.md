# CLAUDE.md

The TFVC plugin for Codalus IDE (id `codalus.tfvc`). The IDE, its plugin API and its rules are in [codalus-dev/codalus-ide](https://github.com/codalus-dev/codalus-ide) (`docs/plugins.md`); this repository follows the same ones where they apply.

## Rules

- **Never name the maintainer's own projects** (solutions, repositories, servers, collections, workspaces, companies) anywhere: code, tests, recorded output, docs, commits, PRs. Fixtures use `Contoso`, `$/Contoso/Main`, `contoso-pc`.
- **Never credit Claude or any AI in git.** Author and committer are `Stavros Kasidis <stavroskasidis@gmail.com>`. No `Co-Authored-By` or "Generated with" lines in commits, tags, release notes or PRs.
- tf is the user's: one process per operation, no input, `-noprompt` where tf has it, cancellable. Read machine-readable output (Team Explorer Everywhere's XML); tf.exe's detailed text runs in English (`VSLANG=1033`).
- The plugin never asks for or stores credentials: tf signs in with its own.
- Tests never reach a server or need a real tf: `FakeTf` answers with output from `tests/Codalus.Tfvc.Tests/Recorded/`. New output a real tf writes goes there, with a test.
- A test that fails and then passes on a retry is a bug: find the cause.
- The version is in `Codalus.Tfvc.csproj` and `codalus-plugin.json`; they must agree (a test checks).
- Every change reaches `main` through a pull request, with its QA pass (QA before it's done); never push to `main` or push a tag. Merging into `main` releases a version that has no release yet (`release.yml` tags `v<version>` itself): raise the version in the pull request to release.

## QA before it's done

Every new feature, and every change users can see (a window, a dialog, a command, a setting, a message), gets a QA pass in the real Codalus IDE before it's called done, pushed or put in a pull request: skill `qa` (`.claude/skills/qa/`). Passing tests aren't the pass: they replay recorded output, and only the real IDE and a real tf show what users get.

1. **Look at it**: the plugin loaded into the IDE (`--plugin-dir`, with codalus-ide's `eng/qa.sh` on Linux), every state screenshotted (no workspace, empty, data, a lot of data, long paths, tf missing, tf refusing, signed out), in a dark, a light and a high-contrast theme, narrow and wide, and compared with the IDE's own windows and the classic IDE's Team Explorer.
2. **Use it as a user**: find it from the menus and the palette, do the job end to end as the README says, with the keyboard only; then **try to break it** (odd names and paths, double clicks, cancelling a long tf, closing mid-way, tf missing or failing, a file changed on disk).
3. **Judge the experience**: consistent with the IDE and the classic IDE, easy (good defaults, no dead ends, every tf failure said in words with what to do), top quality (responsive, nothing cut off or unfinished).

Where no tf or server is at hand, `eng/stand-in-tf/tf` (as `tfvc.location`) replays the recorded output, so the windows can be looked at with data and every other command shows the error state; what a command really does needs a real tf against a real collection (the maintainer's machine). Fix what the pass finds in the same change, each bug with a test that fails without the fix, and say in the pull request's **QA** section what was checked where, with which tf, and what wasn't.

## Build, test

```bash
dotnet build Codalus.Tfvc.slnx      # warnings are errors
dotnet test
dotnet pack src/Codalus.Tfvc -c Release -o artifacts
```

## Plugin API

The manifest asks for `^1.8.0`: the Pending Changes page's trees, links, menu buttons and text area, row menus and multi-select (`view/row`), the shell commands `sourceControl.openChange` and `workbench.openDiff` (1.5.0); modal dialogs (`ShowDialogAsync`, `ShowMessageAsync`, `PickFolderAsync`) and the source control provider's answers about read-only files (`PrepareEditAsync`, `PrepareSaveAsync`) (1.6.0); lazy tree items, split panes, progress bars, sections, tiles, icon buttons, resizable table columns and view documents (`ShowViewDocumentAsync`: the Source Control Explorer) (1.7.0); the merge editor (`ShowMergeEditorAsync`) (1.8.0, Codalus IDE 1.6). The code compiles against `Codalus.Plugins.Abstractions` 1.8.0. For an API nuget.org doesn't have yet, `eng/ide-packages.sh <codalus-ide checkout>` packs it into `.ide-packages/`, a package source the build uses only when the folder exists, and CI and the release pack it from the Codalus IDE tag that `eng/ide-ref.txt` names, while that file exists (`.github/actions/ide-packages`; delete it once nuget.org has the API). A newer API needs a Codalus IDE build that has it before the plugin can ask for it, and a stable plugin version needs a stable Codalus IDE release: against a nightly, the plugin is a `-preview.N` prerelease. The manifest's `engines` and the package reference move together. Since 0.1.0 the versions are stable: a fix raises the patch version, a feature the minor version; a `-preview.N` suffix makes a prerelease, for something to try before it ships.
