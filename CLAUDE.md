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
- Every change reaches `main` through a pull request; never push to `main` or push a tag. Merging into `main` releases a version that has no release yet (`release.yml` tags `v<version>` itself): raise the version in the pull request to release.

## Build, test

```bash
dotnet build Codalus.Tfvc.slnx      # warnings are errors
dotnet test
dotnet pack src/Codalus.Tfvc -c Release -o artifacts
```

## Plugin API

The manifest asks for `^1.7.0`: the Pending Changes page's trees, links, menu buttons and text area, row menus and multi-select (`view/row`), the shell commands `sourceControl.openChange` and `workbench.openDiff` (1.5.0); modal dialogs (`ShowDialogAsync`, `ShowMessageAsync`, `PickFolderAsync`) and the source control provider's answers about read-only files (`PrepareEditAsync`, `PrepareSaveAsync`) (1.6.0); lazy tree items, split panes, progress bars, sections, tiles, icon buttons, resizable table columns and view documents (`ShowViewDocumentAsync`: the Source Control Explorer) (1.7.0). The code compiles against `Codalus.Plugins.Abstractions` 1.7.0 from nuget.org (Codalus IDE 1.4 publishes it); until it's there, `eng/ide-packages.sh <codalus-ide checkout>` packs it into `.ide-packages/`, a package source the build uses only when the folder exists, and CI and the release pack it from the Codalus IDE tag in `eng/ide-ref.txt` (`.github/actions/ide-packages`; delete the file once nuget.org has the API). A newer API needs a Codalus IDE build that has it before the plugin can ask for it, and a stable plugin version needs a stable Codalus IDE release: against a nightly, the plugin is a `-preview.N` prerelease. The manifest's `engines` and the package reference move together. Since 0.1.0 the versions are stable: a fix raises the patch version, a feature the minor version; a `-preview.N` suffix makes a prerelease, for something to try before it ships.
