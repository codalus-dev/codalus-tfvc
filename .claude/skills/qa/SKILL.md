---
name: qa
description: The QA pass on a change to the TFVC plugin that users can see, before calling it done: load it into the real Codalus IDE, look at it, use it as a user would, try to break it, and judge the experience. Use after implementing a new feature, a new or changed window, dialog, command, setting or message, or a fix users see, before pushing or opening its pull request; also when asked to "QA", "test it by hand", "try it out" or "check how it looks". Not for a change no user can see (a refactor, a test, CI).
---

Tests prove what you thought of, against output a real tf wrote once. QA finds what you didn't: a row cut off at the
pane's edge, a tf failure that shows nothing, a dialog that asks twice, a command nobody finds. A change isn't done
until it has been seen, used and attacked in the real IDE, and what that found is fixed.

Do the pass as a user who has never seen the feature and doesn't know the plugin's code: start from the IDE's menus,
not from the command's id. The IDE's own skill (codalus-ide, `.claude/skills/qa/`) has the general steps; this one
is the plugin's.

## 0. Run the plugin in the real IDE

Build the plugin and load it from its build folder with `codalus --plugin-dir`. On Linux, codalus-ide's `eng/qa.sh`
runs the IDE on a virtual display and gives you one action per call and a screenshot to look at. It needs a checkout of
codalus-ide next to this one, its shell built (`dotnet build src/Codalus.Shell` there):

```bash
dotnet build src/Codalus.Tfvc
mkdir -p /tmp/tfvc-qa/Main/src/App                         # the folder the IDE opens: a workspace's folder
ide=../codalus-ide
bash $ide/eng/qa.sh start --plugin-dir "$PWD/src/Codalus.Tfvc/bin/Debug/net10.0" \
  --setting "tfvc.location=\"$PWD/eng/stand-in-tf/tf\"" /tmp/tfvc-qa/Main
bash $ide/eng/qa.sh key ctrl+shift+p                       # one action per call
bash $ide/eng/qa.sh type "pending changes"
bash $ide/eng/qa.sh key Return
bash $ide/eng/qa.sh shot pending                           # prints the screenshot's path: Read it
bash $ide/eng/qa.sh stop
```

`bash $ide/eng/qa.sh` with no command lists the rest (`click`, `hover`, `drag`, `resize`, `--theme`, `--locale`,
`--scale`, `--keep`). Rebuild the plugin and `start` again after each change: the IDE loads it once.

**Which tf:**

- **The stand-in** (`eng/stand-in-tf/tf`, Linux and macOS) answers `workspaces`, `workfold <folder>` and
  `status <folder>` with the recorded output in `tests/Codalus.Tfvc.Tests/Recorded/`, the opened folder standing for
  the recorded workspace's: the workspace `contoso-mac`, three pending changes and two detected ones. For the Source
  Control Explorer it answers `dir`, `properties` and everyone's `status` of `$/Contoso/Main` (its other folders show
  the explorer's error state). Every other
  command fails with "isn't recorded", which is how you see the plugin's error states. It can't show what a check-in,
  a shelve or a get really does.
- **A real tf** against a real collection (Team Explorer Everywhere, or tf.exe on Windows) is the only check of what a
  command does. It's on the maintainer's machine, with their sign-in: run the pass there, through a session on that
  machine, or say in the report that it wasn't run. Never sign in for them, and never put a collection's, workspace's
  or server's name in a screenshot, a recording or the pull request: rename to `Contoso` before anything leaves the
  machine.
- **No tf at all** (`tfvc.location` pointing nowhere): the state a new user meets first.

New output a real tf writes during the pass goes into `Recorded/`, with a test, and the stand-in can then replay it.

## 1. Look at it

Take a shot of every state the change has and look at each one, at full size:

- **Its states**: no TFVC workspace open, a workspace with nothing pending, with changes, with many (a long list, a
  deep tree), with long server and local paths, tf missing, tf refusing (the stand-in's error), tf asking to sign in.
- **Themes**: a dark, a light and a high-contrast theme (`--theme harbor.dark`, `harbor.light`,
  `harbor.highContrast`); the plugin's views draw with the IDE's controls, so a wrong color is the IDE's or a wrong
  kind of item.
- **Sizes**: the window narrowed (`resize`) and the Pending Changes window at its narrowest; text trims with an
  ellipsis and a tooltip, nothing overlaps.
- **Against its neighbors**: the IDE's Git Changes window and the classic IDE's Team Explorer Pending Changes page:
  the same order of sections, the same words (Check In, Shelve, Included Changes, Excluded Changes), the same
  right-click menu.

## 2. Use it as a user

- **Find it**: from the File menu, the Source Control Providers window, the command palette by the words a user would
  type, the editor's right-click menu. If you can only reach it by knowing it's there, that's a finding.
- **Do the job end to end**, the way the README says, step by step and literally: where the README and the plugin
  disagree, one of them is wrong.
- **With the keyboard only**: Tab through the window, `Shift+F10` for a row's menu, Ctrl+Enter in the comment.
- **Back out**: Cancel and Escape in every dialog, cancelling a running tf (Get Latest), closing the window or the
  folder while tf runs.
- **Restart** (`start --keep`): what should persist (excluded changes, per workspace) did.

## 3. Try to break it

- **Input**: an empty comment, a very long one, one with quotes, `@`, newlines and non-ASCII text; a shelveset name
  that exists, or is invalid; a workspace name with spaces.
- **Paths**: a folder with spaces and non-ASCII characters, a very long path, a file deleted or made read-only on
  disk while it's listed, a folder that's in no workspace.
- **Timing**: Check In twice fast, Refresh during a Get Latest, switching folders while tf runs.
- **tf**: missing, failing (the stand-in's every unrecorded command), slow, asking to sign in, writing something the
  plugin doesn't expect. Every failure must reach the user in words, with what to do: a failure that shows up only in
  the IDE's **Plugins** output channel ("view event … failed") is a bug.

Afterwards, read the Output window's **TFVC** channel (every tf command and its output) and the **Plugins** channel
(the plugin's own errors).

## 4. Judge the experience

- **Consistent**: the classic IDE's words and layout, the IDE's controls and dialogs, the same behavior as the IDE's
  Git windows where they do the same job.
- **Easy**: Connect gets a new user to a workspace with no setup; nothing asks for what tf can tell; every dead end
  (no tf, not signed in, no workspace) says what to do and offers it.
- **Top quality**: it answers at once and shows progress while tf runs, nothing flickers or jumps, nothing is cut off,
  messages are specific ("tf isn't signed in to https://dev.azure.com/contoso/: Sign In in a Terminal", not "Check In
  failed").

## 5. Fix, prove, look again

- Fix what you found in the same change; each bug gets a test that fails without the fix (with `FakeTf` and the
  recorded output that shows it).
- A finding in the IDE itself (its controls, its windows, the plugin API) goes to codalus-ide as an issue or a pull
  request there, not a workaround here.
- Run the parts of the pass the fix touched again.

## 6. Report it

In your reply and in the pull request, a **QA** section: the IDE version and platform, which tf (stand-in, Team
Explorer Everywhere, tf.exe) and against what, the themes and sizes; what you tried; what you found and how each was
fixed, or that it's open; what wasn't checked (a real tf, other platforms). Send the key screenshots to the user;
they show only `Contoso` names. Don't call the pass clean when a step was skipped: name what wasn't done.
