# Records what tf.exe writes for the commands the plugin runs, into tests/Codalus.Tfvc.Tests/Recorded/, with your names
# replaced by the fixtures' (Contoso). Run it in a folder of a workspace, on a server folder you can read:
#
#   eng/record-tf.ps1 -Collection https://dev.azure.com/org/ -Workspace my-pc -Folder '$/Project/Main' `
#       -Replace @{ 'org' = 'contoso'; 'Project' = 'Contoso'; 'my-pc' = 'contoso-pc'; 'MY-PC' = 'CONTOSO-PC' }
#
# Then read every file it wrote before you commit it: no name of yours may stay.
param(
    [Parameter(Mandatory)][string] $Collection,
    [Parameter(Mandatory)][string] $Workspace,
    [Parameter(Mandatory)][string] $Folder,
    # A branch of $Folder that has changesets $Folder doesn't, for the merge's recordings.
    [string] $Branch,
    [hashtable] $Replace = @{},
    [string] $Tf = 'tf.exe'
)

$ErrorActionPreference = 'Stop'
$env:VSLANG = '1033'
$recorded = Join-Path $PSScriptRoot '..\tests\Codalus.Tfvc.Tests\Recorded'

function Record([string] $name, [string[]] $arguments) {
    $text = (& $Tf @arguments 2>&1 | Out-String)
    foreach ($key in $Replace.Keys | Sort-Object Length -Descending) {
        $text = $text.Replace($key, $Replace[$key])
    }

    Set-Content -Path (Join-Path $recorded $name) -Value $text.TrimEnd() -Encoding utf8NoBOM
    Write-Host "Recorded $name (exit code $LASTEXITCODE)"
}

Record 'dir-items-exe.txt' @('dir', $Folder, "/collection:$Collection")
Record 'properties-exe.txt' @('properties', "$Folder/*", "/collection:$Collection", "/workspace:$Workspace")
Record 'status-user-detailed.txt' @('status', "$Folder/*", "/collection:$Collection", '/user:*', '/format:detailed')
# In the workspace's folder, with a conflict or two in it (get while a pending edit's file has a newer version).
Record 'resolve-preview-exe.txt' @('resolve', '.', '/recursive', '/preview', '/noprompt')
Record 'branches-exe.txt' @('branches', $Folder, "/collection:$Collection")
if ($Branch) {
    Record 'merge-candidate-exe.txt' @('merge', '/candidate', '/recursive', '/noprompt', $Branch, $Folder)
    Record 'history-range-exe.txt' @('history', $Branch, "/collection:$Collection", '/recursive', '/noprompt', '/format:brief', '/stopafter:25')
}
