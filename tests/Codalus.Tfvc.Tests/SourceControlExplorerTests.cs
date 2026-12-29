using System.Globalization;
using System.Security;
using Codalus.Plugins;
using Codalus.Plugins.Testing;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>
/// The Source Control Explorer (a view document, plugin API 1.7.0): its lazy folder tree, its items with what the
/// workspace and everyone else has of them, its actions on server paths, and reads of the server that don't wait for the
/// workspace's commands.
/// </summary>
public sealed partial class TfvcPluginTests
{
    private const string Explorer = SourceControlExplorer.ViewId;

    /// <summary>Other users' pending changes, for <c>tf status -user:*</c>: (server path, change, owner).</summary>
    private List<(string Server, string Type, string Owner)> Others { get; } = [];

    [Fact]
    public async Task The_explorer_opens_at_the_solutions_folder_and_shows_its_items_with_their_state()
    {
        Others.Add(("$/Contoso/Main/Contoso.slnx", "edit", "john"));
        _tf.Answer = ExplorerAnswer;
        await StartAsync();

        Assert.Equal("$/Contoso/Main", await _context.Commands.ExecuteAsync<string>("tfvc.showSourceControlExplorer"));
        await _plugin!.WhenIdleAsync();

        Assert.Equal("Source Control Explorer", _context.Window.ViewDocuments[Explorer].Title);

        // The folders above it were read (each once, at once) and expanded; its own folders wait to be expanded.
        var tree = _context.Window.FindElement(Explorer, SourceControlExplorer.FoldersTree)!;
        Assert.Equal("$/Contoso/Main", tree.Value);
        var root = Assert.Single(tree.Children!);
        Assert.True(root.Expanded);
        Assert.Equal(["$/Contoso", "$/Fabrikam"], root.Children!.Select(c => c.Id));
        var main = Assert.Single(root.Children![0].Children!);
        Assert.True(main.Expanded);
        Assert.Equal(["$/Contoso/Main/build", "$/Contoso/Main/src"], main.Children!.Select(c => c.Id));
        Assert.All(main.Children!, c => Assert.True(c.HasChildren));
        Assert.Equal(1, _tf.Requests.Count(r => r.Arguments is ["dir", "$/Contoso/Main", ..]));
        Assert.All(_tf.Requests.Where(r => r.Arguments[0] == "dir"), r => Assert.Contains("-collection:https://dev.azure.com/contoso/", r.Arguments));

        // Folders first; then the files, with everyone's pending changes, the latest version and the last check-in.
        var items = _context.Window.FindElement(Explorer, SourceControlExplorer.ItemsTable)!;
        Assert.Equal(["$/Contoso/Main/build", "$/Contoso/Main/src", "$/Contoso/Main/.gitignore", "$/Contoso/Main/Contoso.slnx", "$/Contoso/Main/README.md"], items.RowIds);
        Assert.Equal(["folder", "folder", "file", "file", "file"], items.RowContexts);
        Assert.Equal("file:Contoso.slnx", items.RowIcons![3]);
        Assert.Equal(["Name", "Pending Change", "User", "Latest", "Last Check-in"], items.Columns);
        // The last check-in as a short date and time in the user's format (QA: tf's long date was cut off).
        Assert.Equal(["Contoso.slnx", "edit", "john", "Not downloaded", new DateTime(2026, 11, 27, 11, 40, 5).ToString("g", CultureInfo.CurrentCulture)], items.Rows![3]);
        Assert.Equal("No", items.Rows![4][3]);
        Assert.Equal("Yes", items.Rows![2][3]);
        Assert.Equal(Root, _context.Window.FindElement(Explorer, "openLocal")!.Text);
        Assert.Contains(_tf.Requests, r => r.Arguments is ["properties", "-collection:https://dev.azure.com/contoso/", "-workspace:contoso-pc", "$/Contoso/Main/*"]);
        Assert.Contains(_tf.Requests, r => r.Arguments is ["status", "-collection:https://dev.azure.com/contoso/", "-user:*", "-format:xml", "$/Contoso/Main/*"]);

        // Expanding a folder reads its folders then.
        await _context.Window.ExpandAsync(Explorer, SourceControlExplorer.FoldersTree, "$/Contoso/Main/src");
        Assert.Contains(_tf.Requests, r => r.Arguments is ["dir", "$/Contoso/Main/src", ..]);
        var src = _context.Window.FindElement(Explorer, SourceControlExplorer.FoldersTree)!.Children![0].Children![0].Children![0].Children![1];
        Assert.True(src.Expanded);
        Assert.Equal(["$/Contoso/Main/src/App"], src.Children!.Select(c => c.Id));

        // Selecting a folder in the tree shows its items; double-clicking a folder's row too.
        await _context.Window.RaiseViewEventAsync(Explorer, new ViewEvent(SourceControlExplorer.FoldersTree, "select", "$/Contoso/Main/build"), Ct);
        Assert.Equal("$/Contoso/Main/build", _context.Window.FindElement(Explorer, "location")!.Value);
        Assert.Contains("This folder is empty.", Texts(Explorer).Split('\n'));
    }

    [Fact]
    public void A_check_in_date_tf_writes_otherwise_is_shown_as_tf_wrote_it()
    {
        Assert.Equal("2026-11-27 (build server time)", SourceControlExplorer.ShortDate("2026-11-27 (build server time)"));
        Assert.Equal(string.Empty, SourceControlExplorer.ShortDate(null));
    }

    [Fact]
    public async Task A_folder_tf_cant_read_says_so_in_the_tree_instead_of_loading_for_ever()
    {
        // QA in the IDE: the tree's root stayed on "Loading…" after tf refused to list it.
        _tf.Answer = request => request.Arguments is ["dir", "$/", ..] ? FakeTf.Failed(100, "TF14019: The item $/ could not be found.") : ExplorerAnswer(request);
        await StartAsync();

        await _context.Commands.ExecuteAsync<string>("tfvc.showSourceControlExplorer");
        await _plugin!.WhenIdleAsync();

        var root = Assert.Single(_context.Window.FindElement(Explorer, SourceControlExplorer.FoldersTree)!.Children!);
        Assert.False(root.HasChildren);
        var error = Assert.Single(root.Children!);
        Assert.Equal("Couldn't read this folder", error.Text);

        // Selecting it shows the folder, with tf's error; Refresh reads it again.
        await _context.Window.RaiseViewEventAsync(Explorer, new ViewEvent(SourceControlExplorer.FoldersTree, "select", error.Id), Ct);
        Assert.Equal("$/", _context.Window.FindElement(Explorer, "location")!.Value);
        Assert.Contains("Reading $/ failed: TF14019: The item $/ could not be found.", Texts(Explorer).Split('\n'));
        Assert.Null(_context.Window.FindElement(Explorer, "signIn"));
        _tf.Answer = ExplorerAnswer;
        await _context.Window.ClickAsync(Explorer, "refresh");
        await _plugin!.WhenIdleAsync();
        root = Assert.Single(_context.Window.FindElement(Explorer, SourceControlExplorer.FoldersTree)!.Children!);
        Assert.Equal(["$/Contoso", "$/Fabrikam"], root.Children!.Select(c => c.Id));
    }

    [Fact]
    public async Task A_folder_that_needs_tf_signed_in_offers_the_sign_in_and_reads_again()
    {
        // QA in the IDE: the explorer said tf wasn't signed in and left the user there, where Pending Changes offers it.
        _tf.Answer = request => request.Arguments is ["dir", ..] ? FakeTf.Failed(100, "TF30063: You are not authorized to access https://dev.azure.com/contoso/.") : ExplorerAnswer(request);
        await StartAsync();
        await _context.Commands.ExecuteAsync<string>("tfvc.showSourceControlExplorer");
        await _plugin!.WhenIdleAsync();
        Assert.Contains("Reading $/Contoso/Main failed: tf isn't signed in to the server.", Texts(Explorer).Split('\n'));

        _tf.Answer = ExplorerAnswer;
        await _context.Window.ClickAsync(Explorer, "signIn");
        await _plugin!.WhenIdleAsync();

        Assert.Single(_terminals.Opened);
        Assert.Null(_context.Window.FindElement(Explorer, "signIn"));
        Assert.Equal(5, _context.Window.FindElement(Explorer, SourceControlExplorer.ItemsTable)!.RowIds!.Count);
    }

    [Fact]
    public async Task The_explorers_actions_run_on_the_selected_items_in_the_workspace()
    {
        var readme = File("README.md");
        _tf.Answer = ExplorerAnswer;
        await StartAsync();
        await _context.Commands.ExecuteAsync<string>("tfvc.showSourceControlExplorer");
        await _plugin!.WhenIdleAsync();

        // README.md, selected: Check Out runs on its local file, Get Latest on its server path from the working folder.
        await _context.Window.RaiseViewEventAsync(Explorer, new ViewEvent(SourceControlExplorer.ItemsTable, "select", "4", 4), Ct);
        await _context.Window.ClickAsync(Explorer, "checkOut");
        Assert.Equal(["checkout", readme], _tf.Last("checkout").Arguments);

        await _context.Window.ClickAsync(Explorer, "getLatest");
        var get = _tf.Last("get");
        Assert.Equal(["get", "-noprompt", "-recursive", "$/Contoso/Main/README.md"], get.Arguments);
        Assert.Equal(Root, get.WorkingDirectory);

        // Get Specific Version…: a changeset.
        _context.Window.DialogResponder = async dialog =>
        {
            Assert.Equal("tfvc.getSpecificVersion", dialog.Options.Id);
            await dialog.ChangeAsync("version", "1180");
            await dialog.PressAsync("get");
        };
        await _context.Window.ClickAsync(Explorer, "getSpecificVersion");
        Assert.Equal(["get", "-noprompt", "-version:C1180", "-recursive", "$/Contoso/Main/README.md"], _tf.Last("get").Arguments);

        // The row menu's arguments: the view, the table, the rows' server paths.
        await _context.Commands.ExecuteAsync<string>("tfvc.sce.history", Explorer, SourceControlExplorer.ItemsTable, new[] { "$/Contoso/Main/README.md" });
        Assert.Equal(["history", "$/Contoso/Main/README.md", "-collection:https://dev.azure.com/contoso/", "-recursive", "-noprompt", "-format:brief", "-stopafter:25"], _tf.Last("history").Arguments);

        // An item outside the workspace's mappings: nothing runs, the user hears why.
        var before = _tf.Requests.Count;
        await _context.Commands.ExecuteAsync<object>("tfvc.sce.checkOut", Explorer, SourceControlExplorer.ItemsTable, new[] { "$/Fabrikam/Readme.md" });
        Assert.Equal(before, _tf.Requests.Count);
        Assert.Contains(_context.Window.Notifications, n => n.Message.Contains("isn't mapped in the workspace contoso-pc", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reads_of_the_server_dont_wait_for_the_workspaces_commands_and_the_busy_bar_says_whats_running()
    {
        using var release = new ManualResetEventSlim();
        _tf.Answer = r =>
        {
            if (r.Arguments[0] == "get")
            {
                release.Wait(TimeSpan.FromSeconds(30));
            }

            return ExplorerAnswer(r);
        };
        await StartAsync();
        await _context.Commands.ExecuteAsync<string>("tfvc.showSourceControlExplorer");
        await _plugin!.WhenIdleAsync();

        var getting = Task.Run(() => _context.Window.ClickAsync(Explorer, "getLatest"), Ct);
        while (!_tf.Commands.Contains("get"))
        {
            Assert.False(getting.IsCompleted, "get never ran");
            await Task.Delay(10, Ct);
        }

        // The button is disabled, and both windows say what tf is doing.
        Assert.True(_context.Window.FindElement(Explorer, "getLatest")!.Disabled);
        Assert.Contains("Getting files…", Progress(Explorer), StringComparison.Ordinal);
        Assert.Contains("Getting files…", Progress(TeamExplorer.ViewId), StringComparison.Ordinal);

        // A folder's items are read while get still runs.
        var expanding = _context.Window.ExpandAsync(Explorer, SourceControlExplorer.FoldersTree, "$/Contoso/Main/src");
        Assert.Same(expanding, await Task.WhenAny(expanding, Task.Delay(TimeSpan.FromSeconds(20), Ct)));
        Assert.False(getting.IsCompleted);

        release.Set();
        await getting;
        await _plugin.WhenIdleAsync();
        Assert.False(_context.Window.FindElement(Explorer, "getLatest")!.Disabled);
        Assert.Null(Progress(Explorer));
    }

    [Fact]
    public async Task Pending_changes_cover_every_working_folder_of_the_workspace()
    {
        var other = Path.Combine(_work, "Tools");
        Directory.CreateDirectory(other);
        var tool = Path.Combine(other, "build.ps1");
        System.IO.File.WriteAllText(tool, "text\n");
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.AddRange([(program, "edit"), (tool, "edit")]);
        _tf.Answer = r => r.Arguments[0] == "workfold"
            ? FakeTf.Ok(Workfold("$/Contoso/Main", Root) + $" $/Contoso/Tools: {other}\n (cloaked) $/Contoso/Main/build:\n")
            : Answer(r);

        await StartAsync();

        Assert.Equal(["status", Root, other, "-recursive", "-format:xml"], _tf.Last("status").Arguments);
        Assert.Equal(Root, Provider().Root);
        Assert.Contains(tool, Provider().State!.Groups[0].Resources.Select(r => r.Path));

        // A file of the other working folder is the workspace's too.
        Assert.Equal(tool, await _context.Commands.ExecuteAsync<string>("tfvc.checkOut", tool));
        Assert.Equal(["checkout", tool], _tf.Last("checkout").Arguments);

        // Check in names both working folders.
        await Provider().Provider.AcceptAsync("Both", Ct);
        Assert.Equal([Root, other], _tf.Last("checkin").Arguments.TakeLast(2));
    }

    [Fact]
    public async Task The_workspace_drop_down_switches_the_current_workspace()
    {
        var elsewhere = Path.Combine(_work, "Dev");
        Directory.CreateDirectory(elsewhere);
        _tf.Answer = r => r.Arguments switch
        {
            ["workspaces", ..] => FakeTf.Ok("Collection: https://dev.azure.com/contoso/\nWorkspace   Owner Computer   Comment\n----------- ----- ---------- -------\ncontoso-pc  jane  contoso-pc\ncontoso-dev jane  contoso-pc\n"),
            ["workfold", _, "-workspace:contoso-dev"] => FakeTf.Ok($"===============\nWorkspace:  contoso-dev\n $/Contoso/Dev: {elsewhere}\n"),
            _ => Answer(r),
        };
        await StartAsync();
        var names = _context.Window.FindElement(TeamExplorer.ViewId, "workspace")!.Options!;
        Assert.Equal(["contoso-pc", "contoso-dev"], names);

        await _context.Window.ChangeAsync(TeamExplorer.ViewId, "workspace", "contoso-dev");
        await _plugin!.WhenIdleAsync();

        Assert.Contains(_tf.Requests, r => r.Arguments is ["workfold", "-collection:https://dev.azure.com/contoso/", "-workspace:contoso-dev"]);
        var provider = Provider();
        Assert.Equal("TFVC: contoso-dev", provider.Label);
        Assert.Equal(elsewhere, provider.Root);
        Assert.Equal(["status", elsewhere, "-recursive", "-format:xml"], _tf.Last("status").Arguments);
        Assert.Equal("contoso-dev", _context.Window.FindElement(TeamExplorer.ViewId, "workspace")!.Value);
    }

    [Fact]
    public async Task Home_shows_the_project_its_tiles_and_the_workspaces_solutions()
    {
        File(Path.Combine("src", "App.slnx"));
        File(Path.Combine("Tools.sln"));
        File(Path.Combine("bin", "Copy.sln")); // build output: left out
        File(Path.Combine("a", "b", "c", "d", "e", "Deep.sln")); // five folders down: left out
        string? opened = null;
        _context.Commands.OnShellCommand("workbench.openExternal", args => opened = args[0].GetString());
        _context.Commands.OnShellCommand("workbench.openSolution", args => opened = args[0].GetString());
        await StartAsync();
        await _context.Window.ClickAsync(TeamExplorer.ViewId, "navBack");
        await _plugin!.WhenIdleAsync();
        await _plugin.Solutions.WhenScannedAsync();
        await _context.Window.ClickAsync(TeamExplorer.ViewId, "navHome");

        Assert.Contains("Contoso", Texts(TeamExplorer.ViewId).Split('\n'));
        Assert.Contains("https://dev.azure.com/contoso/", Texts(TeamExplorer.ViewId).Split('\n'));
        Assert.Equal(
            ["myWork", "pendingChanges", "sourceControlExplorer", "workItems", "builds", "settings"],
            All(_context.Window.GetView(TeamExplorer.ViewId)!).Where(n => n.Style == "tile").Select(n => n.Id));
        Assert.True(_context.Window.FindElement(TeamExplorer.ViewId, "navBack")!.Disabled);

        await _context.Window.ClickAsync(TeamExplorer.ViewId, "workItems");
        Assert.Equal("https://dev.azure.com/contoso/Contoso/_workitems", opened);
        await _context.Window.ClickAsync(TeamExplorer.ViewId, "webPortal");
        Assert.Equal("https://dev.azure.com/contoso/Contoso/", opened);

        var solutions = _context.Window.FindElement(TeamExplorer.ViewId, "solutions")!;
        Assert.Equal([Path.Combine(Solution, "App.slnx"), Path.Combine(Root, "Tools.sln")], solutions.Children!.Select(c => c.Id));
        await _context.Window.RaiseViewEventAsync(TeamExplorer.ViewId, new ViewEvent("solutions", "activate", Path.Combine(Root, "Tools.sln")), Ct);
        Assert.Equal(Path.Combine(Root, "Tools.sln"), opened);

        // A tile goes to its page; Back returns.
        await _context.Window.ClickAsync(TeamExplorer.ViewId, "settings");
        Assert.NotNull(_context.Window.FindElement(TeamExplorer.ViewId, "manageWorkspaces"));
        await _context.Window.ClickAsync(TeamExplorer.ViewId, "navBack");
        Assert.NotNull(_context.Window.FindElement(TeamExplorer.ViewId, "solutions"));
    }

    /// <summary>The busy bar's text, or null when there's none.</summary>
    private string? Progress(string viewId) => _context.Window.GetView(viewId) is { } view ? All(view).FirstOrDefault(n => n.Kind == "progress")?.Text : null;

    private static IEnumerable<ViewNode> All(ViewNode node) => [node, .. (node.Children ?? []).SelectMany(All)];

    private string Texts(string viewId) => string.Join('\n', All(_context.Window.GetView(viewId)!).Select(n => n.Text).OfType<string>());

    /// <summary>tf for the explorer: <c>$/</c> holds Contoso and Fabrikam, <c>$/Contoso</c> holds Main, Main the recorded items.</summary>
    private ProcessResult ExplorerAnswer(ProcessRequest request) => request.Arguments switch
    {
        ["dir", "$/", ..] => FakeTf.Ok(Recorded.Read("dir-exe.txt")),
        ["dir", "$/Contoso", ..] => FakeTf.Ok("$/Contoso:\n$Main\n\n1 item(s)\n"),
        ["dir", "$/Contoso/Main", ..] => FakeTf.Ok(Recorded.Read("dir-items-exe.txt")),
        ["dir", "$/Contoso/Main/src", ..] => FakeTf.Ok("$/Contoso/Main/src:\n$App\n\n1 item(s)\n"),
        ["dir", var folder, ..] => FakeTf.Ok($"{folder}:\n\n0 item(s)\n"),
        ["properties", ..] when request.Arguments[^1] == "$/Contoso/Main/*" => FakeTf.Ok(Recorded.Read("properties-exe.txt")),
        ["properties", ..] => FakeTf.Failed(1, "No items match."),
        ["status", ..] when request.Arguments.Contains("-user:*") => FakeTf.Ok(OthersXml()),
        _ => Answer(request),
    };

    private string OthersXml() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<status>\n<pending-changes>\n"
        + string.Concat(Others.Select(o => $"<pending-change server-item=\"{SecurityElement.Escape(o.Server)}\" change-type=\"{o.Type}\" owner=\"{o.Owner}\" workspace=\"fabrikam-pc\" local-item=\"/work/{SecurityElement.Escape(Path.GetFileName(o.Server))}\"/>\n"))
        + "</pending-changes>\n<candidate-pending-changes>\n</candidate-pending-changes>\n</status>\n";
}
