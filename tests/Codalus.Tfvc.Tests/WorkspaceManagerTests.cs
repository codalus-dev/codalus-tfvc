using System.Text.Json;
using Codalus.Plugins;
using Codalus.Plugins.Testing;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>Manage Workspaces, Edit Workspace and their working folders' dialogs, with a stand-in tf.</summary>
public sealed class WorkspaceManagerTests : IAsyncDisposable
{
    private const string Collection = "https://dev.azure.com/contoso/";
    private readonly string _work = Directory.CreateTempSubdirectory("codalus-tfvc-workspaces-").FullName;
    private readonly FakeTf _tf = new();
    private readonly TestPluginContext _context;
    private readonly Dictionary<string, Func<TestDialog, Task>> _dialogs = [];
    private TfvcPlugin? _plugin;

    public WorkspaceManagerTests()
    {
        _context = new TestPluginContext("codalus.tfvc") { Workspace = new FakeWorkspace() };
        _context.Window.InputBoxResponder = o => o.Title == "Collection URL" ? Collection : null;
        _context.Window.DialogResponder = dialog => _dialogs.TryGetValue(dialog.Options.Id, out var act) ? act(dialog) : Task.CompletedTask;
        _tf.Answer = Answer;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Manage_lists_the_workspaces_shows_remote_ones_and_removes_one_when_the_user_says_so()
    {
        _context.Window.MessageResponder = m => m.Buttons.Contains(WorkspaceManager.Remove) ? WorkspaceManager.Remove : null;
        ViewNode? table = null;
        On(WorkspaceManager.ManageId, async dialog =>
        {
            table = dialog.Find("workspaces");
            await dialog.ChangeAsync("remote", "true");
            Assert.Equal(["workspaces", "-collection:" + Collection, "-computer:*", "-format:brief"], _tf.Last("workspaces").Arguments);

            await dialog.SelectAsync("workspaces", string.Empty, 1);
            await dialog.ClickAsync("remove");
            await dialog.PressAsync(WorkspaceManager.Close);
        });

        Assert.True(await ManageAsync());

        Assert.Equal(["Name", "Computer", "Owner", "Comment"], table!.Columns);
        Assert.Equal([["CONTOSO-PC", "CONTOSO-PC", "Jane Doe", ""], ["Feature Work", "CONTOSO-PC", "Jane Doe", "The release branch, for fixes"]], table.Rows);
        Assert.Equal(["workspace", "-delete", "-noprompt", "-collection:" + Collection, "Feature Work"], _tf.Last("workspace").Arguments);
        var question = Assert.Single(_context.Window.Messages);
        Assert.Equal("Remove the workspace Feature Work?", question.Options.Message);
        Assert.Equal("Cancel", question.Options.DefaultButton);
    }

    [Fact]
    public async Task Edit_renames_the_workspace_and_changes_its_working_folders_on_ok()
    {
        var docs = Path.Combine(_work, "Docs");
        ViewNode? folders = null;
        On(WorkspaceManager.ManageId, async dialog =>
        {
            await dialog.SelectAsync("workspaces", string.Empty, 0);
            await dialog.ClickAsync("edit");
            await dialog.PressAsync(WorkspaceManager.Close);
        });
        On(WorkspaceManager.EditId, async dialog =>
        {
            folders = dialog.Find("folders");
            Assert.Equal("CONTOSO-PC", dialog.Find("name")!.Value);
            await dialog.ChangeAsync("name", "CONTOSO-PC2");
            await dialog.ChangeAsync("comment", "Fixes");
            await dialog.SelectAsync("folders", string.Empty, 2);
            await dialog.ClickAsync("removeFolder");
            await dialog.SelectAsync("folders", string.Empty, 1);
            await dialog.ClickAsync("removeFolder");
            await dialog.ClickAsync("addFolder");
            Assert.Equal(["$/Contoso/Main", "$/Contoso/Docs"], dialog.Find("folders")!.RowIds);
            Assert.DoesNotContain(_tf.Requests, r => r.Arguments is ["workfold", "-map" or "-unmap" or "-decloak", ..]); // nothing until OK
            Assert.True(await dialog.PressAsync("ok"));
        });
        On(WorkspaceManager.FolderId, async dialog =>
        {
            await dialog.ClickAsync("browseServer");
            Assert.False(await dialog.PressAsync("ok")); // no local folder yet
            Assert.Equal("The local folder is a full path.", dialog.Content.Children![^1].Text);
            await dialog.ChangeAsync("local", docs);
            Assert.True(await dialog.PressAsync("ok"));
        });
        On(WorkspaceManager.BrowseId, async dialog =>
        {
            Assert.Equal(["$/Contoso", "$/Fabrikam"], dialog.Find("folders")!.Children!.Select(i => i.Id));
            await dialog.ActivateAsync("folders", "$/Contoso");
            Assert.Equal([WorkspaceManager.Up, "$/Contoso/Main", "$/Contoso/Docs"], dialog.Find("folders")!.Children!.Select(i => i.Id));
            await dialog.SelectAsync("folders", "$/Contoso/Docs");
            Assert.True(await dialog.PressAsync("ok"));
        });

        Assert.True(await ManageAsync());

        Assert.Equal(["Active", "Cloaked", "Active"], folders!.Rows!.Select(r => r[0]));
        Assert.Equal(
            [
                ["workspace", "-noprompt", "-collection:" + Collection, "-newname:CONTOSO-PC2", "-comment:Fixes", "CONTOSO-PC"],
                ["workfold", "-decloak", "-collection:" + Collection, "-workspace:CONTOSO-PC2", "$/Contoso/Main/Assets"],
                ["workfold", "-unmap", "-collection:" + Collection, "-workspace:CONTOSO-PC2", @"C:\src\Contoso\Tools"],
                ["workfold", "-map", "-collection:" + Collection, "-workspace:CONTOSO-PC2", "$/Contoso/Docs", docs],
            ],
            _tf.Requests.Where(r => r.Arguments[0] is "workspace" || r.Arguments[1] is "-map" or "-unmap" or "-decloak").Select(r => r.Arguments));
        Assert.True(Directory.Exists(docs));
    }

    [Fact]
    public async Task Add_creates_a_workspace_and_a_failure_keeps_the_dialog_open_and_applies_only_what_is_left()
    {
        var main = Path.Combine(_work, "Main");
        var mapFails = true;
        _tf.Answer = r => r.Arguments is ["workfold", "-map", ..] && mapFails ? FakeTf.Failed(100, "TF14061: The workspace CONTOSO-NEW does not exist.") : Answer(r);
        On(WorkspaceManager.ManageId, async dialog =>
        {
            await dialog.ClickAsync("add");
            await dialog.PressAsync(WorkspaceManager.Close);
        });
        On(WorkspaceManager.EditId, async dialog =>
        {
            Assert.Equal("Add Workspace", dialog.Options.Title);
            await dialog.ChangeAsync("name", " ");
            Assert.False(await dialog.PressAsync("ok"));
            Assert.Equal("A workspace needs a name.", dialog.Content.Children![^1].Text);

            await dialog.ChangeAsync("name", "CONTOSO-NEW");
            await dialog.ChangeAsync("location", WorkspaceManager.Server);
            await dialog.ClickAsync("addFolder");
            Assert.False(await dialog.PressAsync("ok"));
            Assert.Contains("TF14061", dialog.Content.Children![^1].Text, StringComparison.Ordinal);

            mapFails = false;
            Assert.True(await dialog.PressAsync("ok"));
        });
        On(WorkspaceManager.FolderId, async dialog =>
        {
            await dialog.ChangeAsync("server", "$/Contoso/Main");
            await dialog.ChangeAsync("local", main);
            await dialog.PressAsync("ok");
        });

        Assert.True(await ManageAsync());

        Assert.Single(_tf.Requests, r => r.Arguments is ["workspace", "-new", ..]);
        Assert.Equal(["workspace", "-new", "-noprompt", "-collection:" + Collection, "-location:server", "CONTOSO-NEW"], _tf.Last("workspace").Arguments);
        Assert.Equal(2, _tf.Requests.Count(r => r.Arguments is ["workfold", "-map", ..]));
        Assert.Equal(["workfold", "-map", "-collection:" + Collection, "-workspace:CONTOSO-NEW", "$/Contoso/Main", main], _tf.Last("workfold").Arguments);
    }

    [Fact]
    public async Task A_cloaked_folder_needs_no_local_folder_and_the_local_one_is_picked_with_the_os_picker()
    {
        var picked = Path.Combine(_work, "Picked");
        TfWorkingFolder? cloaked = null;
        TfWorkingFolder? mapped = null;
        _context.Window.FolderPicker = (_, _) => picked;
        await StartAsync();
        var manager = new WorkspaceManager(_context);
        var tf = new TfClient(new TfTool("tf", TfFlavor.Exe), _tf, _context.Window.CreateOutputChannel("TFVC"));

        On(WorkspaceManager.FolderId, async dialog =>
        {
            await dialog.ChangeAsync("status", WorkspaceManager.Cloaked);
            await dialog.ChangeAsync("server", "$/Contoso/Main/Assets/");
            await dialog.PressAsync("ok");
        });
        cloaked = await manager.FolderAsync(tf, Collection, null, Ct);
        On(WorkspaceManager.FolderId, async dialog =>
        {
            await dialog.ClickAsync("browseLocal");
            await dialog.PressAsync("ok");
        });
        mapped = await manager.FolderAsync(tf, Collection, new TfWorkingFolder("$/Contoso/Main", Path.Combine(_work, "Old"), Cloaked: false), Ct);

        Assert.Equal(new TfWorkingFolder("$/Contoso/Main/Assets", string.Empty, Cloaked: true), cloaked);
        Assert.Equal(new TfWorkingFolder("$/Contoso/Main", picked, Cloaked: false), mapped);
    }

    [Fact]
    public async Task Tf_exe_unmaps_without_the_collection_which_it_refuses_there()
    {
        // tf.exe: "Creating the workspace failed: The option collection is not allowed." It maps $/ to the folder it
        // creates a workspace in, and the unmap that removes that mapping had /collection.
        string? createdIn = null;
        _tf.Answer = r =>
        {
            if (r.Arguments is ["workspace", "-new", ..])
            {
                createdIn = r.WorkingDirectory;
            }

            return r.Arguments switch
            {
                ["workfold", "-unmap", ..] when r.Arguments.Any(a => a.StartsWith("-collection:", StringComparison.Ordinal)) => FakeTf.Failed(100, "The option collection is not allowed."),
                ["workfold", "-collection:" + Collection, "-workspace:CONTOSO-NEW"] => FakeTf.Ok($"Workspace : CONTOSO-NEW (Jane Doe)\nCollection: {Collection}\n $/: {createdIn}\n"),
                _ => FakeTf.Ok(),
            };
        };
        var tf = new TfClient(new TfTool("tf.exe", TfFlavor.Exe), _tf, _context.Window.CreateOutputChannel("TFVC"));

        await tf.CreateWorkspaceAsync(Collection, "CONTOSO-NEW", local: false, Ct);
        await tf.RemoveWorkingFolderAsync(Collection, "CONTOSO-NEW", new TfWorkingFolder("$/Contoso/Tools", @"C:\src\Contoso\Tools", Cloaked: false), Ct);

        Assert.Equal(
            [["workfold", "-unmap", "-workspace:CONTOSO-NEW", createdIn!], ["workfold", "-unmap", "-workspace:CONTOSO-NEW", @"C:\src\Contoso\Tools"]],
            _tf.Requests.Where(r => r.Arguments is ["workfold", "-unmap", ..]).Select(r => r.Arguments));
    }

    [Fact]
    public async Task Manage_workspaces_is_in_connects_list_and_the_list_comes_again_after_it()
    {
        var picks = new Queue<string>([WorkspaceConnector.ManageWorkspaces]);
        _context.Window.QuickPickResponder = items => picks.TryDequeue(out var label) ? items.First(i => i.Label == label) : null;
        On(WorkspaceManager.ManageId, dialog => dialog.PressAsync(WorkspaceManager.Close));
        await StartAsync();

        await _context.Commands.ExecuteAsync("tfvc.connect", Ct);

        Assert.Single(_context.Window.Dialogs, d => d.Options.Id == WorkspaceManager.ManageId);
        Assert.Equal(3, _tf.Requests.Count(r => r.Arguments[0] == "workspaces")); // Connect's list, Manage's, then Connect's again
    }

    public async ValueTask DisposeAsync()
    {
        if (_plugin is not null)
        {
            await _plugin.DeactivateAsync(CancellationToken.None);
        }

        _context.DisposeSubscriptions();
        Directory.Delete(_work, recursive: true);
    }

    private void On(string dialogId, Func<TestDialog, Task> act) => _dialogs[dialogId] = act;

    private async Task<bool> ManageAsync()
    {
        await StartAsync();
        var result = await _context.Commands.ExecuteAsync("tfvc.manageWorkspaces", Ct);
        await _plugin!.WhenIdleAsync();
        return result is { ValueKind: JsonValueKind.True };
    }

    private async Task StartAsync()
    {
        var fakeTf = Path.Combine(_work, "bin", OperatingSystem.IsWindows() ? "tf.cmd" : "tf");
        _plugin = new TfvcPlugin(_tf, runner => new TfLocator(runner, OperatingSystem.IsWindows(), p => p == fakeTf, name => name == "PATH" ? Path.Combine(_work, "bin") : null))
        {
            DataFolder = Path.Combine(_work, "data"),
        };
        await _plugin.ActivateAsync(_context, Ct);
        await _plugin.WhenIdleAsync();
    }

    private ProcessResult Answer(ProcessRequest request) => request.Arguments switch
    {
        ["workspaces", ..] => FakeTf.Ok(Recorded.Read("workspaces-exe.txt")),
        ["workfold", "-collection:" + Collection, "-workspace:CONTOSO-PC"] => FakeTf.Ok(Recorded.Read("workfold-exe.txt")),
        ["dir", "$/", ..] => FakeTf.Ok(Recorded.Read("dir-exe.txt")),
        ["dir", "$/Contoso", ..] => FakeTf.Ok("$/Contoso:\n$Main\n$Docs\n\n2 item(s)\n"),
        _ => FakeTf.Ok(),
    };
}
