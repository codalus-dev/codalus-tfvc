# Recorded tf output

What a real tf wrote, with the names replaced (`Contoso`, `$/Contoso/Main`, `contoso-pc`). `FakeTf` answers the tests
with it, and `TfOutputTests` parses it.

`history-detailed-exe.txt`, `history-folder-detailed-exe.txt`, `changeset-exe.txt`, `dir-workspace-exe.txt`,
`workspaces-detailed-exe.txt` and `properties-folder-exe.txt` come from tf.exe 18.13 on a Greek Windows, in a server
workspace: with `VSLANG=1033` its labels are English, and its dates stay in the Windows regional format. tf.exe writes
redirected output in the system's ANSI code page (windows-1253 there); the files here are UTF-8.

## Stand-ins still to record

These follow tf.exe's documented formats, but no real tf wrote them yet. Record them with `eng/record-tf.ps1` (tf.exe)
or `eng/record-tf.sh` (Team Explorer Everywhere) in a workspace, replace the names, and keep the file names:

| File | Command |
|---|---|
| `dir-items-exe.txt` | `tf dir $/Contoso/Main /collection:<url>` |
| `properties-exe.txt` | `tf properties $/Contoso/Main/* /collection:<url> /workspace:<name>` |
| `status-user-detailed.txt` | `tf status $/Contoso/Main/* /collection:<url> /user:* /format:detailed` |
| `resolve-preview-exe.txt` | `tf resolve <folder> /recursive /preview /noprompt`, in a workspace with conflicts |
| `checkin-policies-exe.txt` | `tf checkin …` that check-in policies and a required check-in note stop: no script records it, since a check-in that passes is real. Copy it from the Output window's TFVC channel |
| `resolve-preview.txt` | the same with Team Explorer Everywhere |
| `branches-exe.txt` | `tf branches $/Contoso/Main /collection:<url>`, of a branch with a parent and children |
| `merge-candidate-exe.txt` | `tf merge /candidate /recursive /noprompt <source> <target>` |
| `history-range-exe.txt` | `tf history <source> /collection:<url> /recursive /noprompt /format:brief /version:C<first>~C<last>` |
