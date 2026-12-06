using System.Text.Json;
using Codalus.Plugins;
using Codalus.Plugins.Testing;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>Connect to TFVC Workspace…, with a stand-in tf, the user's answers and a stand-in terminal.</summary>
public sealed class ConnectTests : IAsyncDisposable
{
    private const string Collection = "https://dev.azure.com/contoso/";
    private readonly string _work = Directory.CreateTempSubdirectory("codalus-tfvc-connect-").FullName;
    private readonly FakeTf _tf = new();
    private readonly FakeTerminals _terminals = new();
    private readonly TestPluginContext _context;
    private readonly List<string> _opened = [];
    private int _shown;
    private TfvcPlugin? _plugin;

    public ConnectTests()
    {
        _context = new TestPluginContext("codalus.tfvc") { Workspace = new FakeWorkspace(), Terminals = _terminals };
        _context.Commands.OnShellCommand("workbench.openFolder", args =>
        {
            _opened.Add(args[0].GetString()!);
            return null;
        });
        _context.Commands.OnShellCommand("workbench.view.tfvc.pendingChanges", _ =>
        {
            _shown++;
            return null;
        });
        _tf.Answer = Answer;
        Folder = Path.Combine(_work, "Main");
    }

    private string Folder { get; }

    /// <summary>The user's answers: input boxes by title, quick picks by label (in order).</summary>
    private Dictionary<string, Queue<string?>> Inputs { get; } = [];

    private Queue<string?> Picks { get; } = new();

    private string Workspaces { get; set; } = Recorded.Read("workspaces-exe.txt");

    private string WorkspaceFolders { get; set; } = string.Empty;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_new_local_workspace_maps_the_browsed_folder_gets_it_and_opens_it()
    {
        Input("Collection URL", Collection);
        Input("Local folder", Folder);
        Pick(WorkspaceConnector.NewWorkspace, "Local", "Contoso", "Main", WorkspaceConnector.MapThisFolder);

        Assert.Equal(Folder, await ConnectAsync());

        var name = $"{Environment.MachineName}-Main";
        Assert.Equal(["workspaces", "-collection:" + Collection, "-format:brief"], _tf.Last("workspaces").Arguments);
        Assert.Equal(
            [["dir", "$/", "-folders", "-collection:" + Collection], ["dir", "$/Contoso", "-folders", "-collection:" + Collection], ["dir", "$/Contoso/Main", "-folders", "-collection:" + Collection]],
            _tf.Requests.Where(r => r.Arguments[0] == "dir").Select(r => r.Arguments));
        Assert.Equal(["workspace", "-new", "-noprompt", "-collection:" + Collection, "-location:local", name], _tf.Last("workspace").Arguments);
        Assert.Equal(["workfold", "-map", "-collection:" + Collection, "-workspace:" + name, "$/Contoso/Main", Folder], _tf.Last("workfold").Arguments);
        Assert.Equal(["get", Folder, "-recursive", "-noprompt"], _tf.Last("get").Arguments);
        Assert.Equal("Getting $/Contoso/Main", Assert.Single(_context.Window.Progress).Title);
        Assert.Equal([Folder], _opened);
        Assert.Equal(1, _shown); // then the Pending Changes window
    }

    [Fact]
    public async Task A_new_workspace_keeps_only_the_folder_the_user_mapped()
    {
        // tf.exe maps $/ to the folder it runs in when it creates a workspace: that folder was the IDE's (the user's home
        // folder), so the next workspace failed with "The path … is already mapped in workspace …".
        var name = $"{Environment.MachineName}-Main";
        string? createdIn = null;
        _tf.Answer = r =>
        {
            if (r.Arguments[0] == "workspace")
            {
                createdIn = r.WorkingDirectory;
                Assert.NotNull(createdIn);
                Assert.Empty(Directory.EnumerateFileSystemEntries(createdIn)); // a folder of its own, not the IDE's
                WorkspaceFolders = $"Workspace : {name} (Jane Doe)\nCollection: {Collection}\n $/: {createdIn}\n";
            }

            return Answer(r);
        };
        Input("Collection URL", Collection);
        Input("Local folder", Folder);
        Pick(WorkspaceConnector.NewWorkspace, "Local", "Contoso", "Main", WorkspaceConnector.MapThisFolder);

        await ConnectAsync();

        Assert.Equal(
            [
                ["workspace", "-new", "-noprompt", "-collection:" + Collection, "-location:local", name],
                ["workfold", "-collection:" + Collection, "-workspace:" + name],
                ["workfold", "-unmap", "-collection:" + Collection, "-workspace:" + name, createdIn!],
                ["workfold", "-map", "-collection:" + Collection, "-workspace:" + name, "$/Contoso/Main", Folder],
            ],
            _tf.Requests.Select(r => r.Arguments).Where(a => a[0] is "workspace" or "workfold"));
        Assert.False(Directory.Exists(createdIn));
    }

    [Fact]
    public async Task A_new_server_workspace_gets_a_name_no_other_has()
    {
        var taken = $"{Environment.MachineName}-Main";
        Workspaces = $"{"Workspace".PadRight(taken.Length)} Owner\n{new string('-', taken.Length)} -----\n{taken} jane\n"; // tf pads the column
        Input("Collection URL", Collection);
        Input("Local folder", Folder);
        Pick(WorkspaceConnector.NewWorkspace, "Server", "Contoso", "Main", WorkspaceConnector.MapThisFolder);

        await ConnectAsync();

        Assert.Equal(["-location:server", $"{Environment.MachineName}-Main-2"], _tf.Last("workspace").Arguments.TakeLast(2));
    }

    [Fact]
    public async Task An_existing_workspace_opens_its_folder_without_getting()
    {
        WorkspaceFolders = $"Workspace : CONTOSO-PC (Jane Doe)\nCollection: {Collection}\n $/Contoso/Main: {Folder}\n";
        Input("Collection URL", Collection);
        Pick("CONTOSO-PC");

        Assert.Equal(Folder, await ConnectAsync());

        Assert.Equal(["workfold", "-collection:" + Collection, "-workspace:CONTOSO-PC"], _tf.Last("workfold").Arguments);
        Assert.DoesNotContain("get", _tf.Commands);
        Assert.DoesNotContain("workspace", _tf.Commands);
        Assert.Equal([Folder], _opened);
    }

    [Fact]
    public async Task An_existing_workspace_can_map_another_folder()
    {
        var tools = Path.Combine(_work, "Tools");
        WorkspaceFolders = $"Workspace : CONTOSO-PC (Jane Doe)\n $/Contoso/Main: {Folder}\n $/Contoso/Docs: {Path.Combine(_work, "Docs")}\n";
        Input("Collection URL", Collection);
        Input("Local folder", tools);
        Pick("CONTOSO-PC", WorkspaceConnector.MapAnother, "Contoso", "Main", WorkspaceConnector.MapThisFolder);

        Assert.Equal(tools, await ConnectAsync());

        Assert.DoesNotContain("workspace", _tf.Commands);
        Assert.Equal(["workfold", "-map", "-collection:" + Collection, "-workspace:CONTOSO-PC", "$/Contoso/Main", tools], _tf.Last("workfold").Arguments);
    }

    [Fact]
    public async Task A_folder_with_files_is_used_only_when_the_user_says_so()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "notes.txt"), "mine\n");
        var other = Path.Combine(_work, "Other");
        Input("Collection URL", Collection);
        Input("Local folder", Folder, other);
        Pick(WorkspaceConnector.NewWorkspace, "Local", "Contoso", "Main", WorkspaceConnector.MapThisFolder);

        Assert.Equal(other, await ConnectAsync()); // the warning was dismissed: asked again

        var question = Assert.Single(_context.Window.Messages, m => m.Options.Message.Contains("isn't empty", StringComparison.Ordinal));
        Assert.Equal([WorkspaceConnector.UseIt, WorkspaceConnector.ChooseAnother], question.Options.Buttons);
    }

    [Fact]
    public async Task Not_signed_in_signs_in_with_tf_in_a_terminal_and_goes_on()
    {
        var signedIn = false;
        _tf.Answer = r => r.Arguments[0] == "workspaces" && !signedIn
            ? FakeTf.Failed(100, "TF30063: You are not authorized to access https://dev.azure.com/contoso/.")
            : Answer(r);
        _terminals.OnOpen = () => signedIn = true;
        _context.Window.MessageResponder = m => m.Buttons.Contains(WorkspaceConnector.SignInInTerminal) ? WorkspaceConnector.SignInInTerminal : null;
        WorkspaceFolders = $"Workspace : CONTOSO-PC (Jane Doe)\n $/Contoso/Main: {Folder}\n";
        Input("Collection URL", Collection);
        Pick("CONTOSO-PC");

        Assert.Equal(Folder, await ConnectAsync());

        var terminal = Assert.Single(_terminals.Opened);
        Assert.Equal(_tf.Requests[0].FileName, terminal.Program);
        Assert.Equal(["workspaces", "-collection:" + Collection], terminal.Arguments);
    }

    [Fact]
    public async Task Declining_to_sign_in_stops()
    {
        _tf.Answer = r => r.Arguments[0] == "workspaces" ? FakeTf.Failed(100, "TF400813: The user is not authorized to access this resource.") : Answer(r);
        Input("Collection URL", Collection);

        Assert.Null(await ConnectAsync());

        Assert.Empty(_terminals.Opened);
        Assert.Single(_tf.Requests, r => r.Arguments[0] == "workspaces");
    }

    [Fact]
    public async Task A_collection_that_isnt_a_url_is_asked_again_and_cancelling_runs_nothing()
    {
        Input("Collection URL", "contoso", null);

        Assert.Null(await ConnectAsync());

        Assert.Contains(_context.Window.Notifications, n => n.Message.Contains("isn't a collection's URL", StringComparison.Ordinal));
        Assert.Empty(_tf.Requests);
    }

    [Fact]
    public async Task The_collection_is_suggested_from_the_setting()
    {
        _context.Settings.Set("tfvc.collection", Collection);
        string? suggested = null;
        _context.Window.InputBoxResponder = o =>
        {
            suggested ??= o.Value;
            return null;
        };

        await ConnectAsync();

        Assert.Equal(Collection, suggested);
    }

    [Fact]
    public void Workspaces_and_folders_are_read_from_tfs_tables()
    {
        Assert.Equal(["CONTOSO-PC", "Feature Work"], TfOutput.ParseWorkspaces(Recorded.Read("workspaces-exe.txt")));
        Assert.Equal(["contoso-mac"], TfOutput.ParseWorkspaces(Recorded.Read("workspaces-clc.txt")));
        Assert.Empty(TfOutput.ParseWorkspaces(Recorded.Read("workspaces-none-exe.txt")));
        Assert.Equal(["Contoso", "Fabrikam"], TfOutput.ParseDir(Recorded.Read("dir-exe.txt")));
        Assert.Equal("name-3", WorkspaceConnector.UniqueName("name", ["NAME", "name-2"]));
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

    private async Task<string?> ConnectAsync()
    {
        var fakeTf = Path.Combine(_work, "bin", OperatingSystem.IsWindows() ? "tf.cmd" : "tf");
        _plugin = new TfvcPlugin(_tf, runner => new TfLocator(runner, OperatingSystem.IsWindows(), p => p == fakeTf, name => name == "PATH" ? Path.Combine(_work, "bin") : null))
        {
            DataFolder = Path.Combine(_work, "data"),
        };
        await _plugin.ActivateAsync(_context, Ct);
        await _plugin.WhenIdleAsync();
        if (Inputs.Count > 0) // else the test answers the input boxes itself
        {
            _context.Window.InputBoxResponder = o => Inputs.TryGetValue(o.Title, out var answers) && answers.Count > 0 ? answers.Dequeue() : null;
        }

        _context.Window.QuickPickResponder = items => Picks.Count > 0 && Picks.Dequeue() is { } label ? items.FirstOrDefault(i => i.Label == label) : null;
        var result = await _context.Commands.ExecuteAsync("tfvc.connect", Ct);
        await _plugin.WhenIdleAsync();
        return result is { ValueKind: JsonValueKind.String } folder ? folder.GetString() : null;
    }

    private void Input(string title, params string?[] answers) => Inputs[title] = new Queue<string?>(answers);

    private void Pick(params string[] labels)
    {
        foreach (var label in labels)
        {
            Picks.Enqueue(label);
        }
    }

    private ProcessResult Answer(ProcessRequest request) => request.Arguments switch
    {
        ["workspaces", ..] => FakeTf.Ok(Workspaces),
        ["workfold", "-collection:" + Collection, ..] => FakeTf.Ok(WorkspaceFolders),
        ["dir", "$/", ..] => FakeTf.Ok(Recorded.Read("dir-exe.txt")),
        ["dir", "$/Contoso", ..] => FakeTf.Ok("$/Contoso:\n$Main\n$Docs\n\n2 item(s)\n"),
        ["dir", ..] => FakeTf.Ok("$/Contoso/Main:\n\n0 item(s)\n"),
        _ => FakeTf.Ok(),
    };
}
