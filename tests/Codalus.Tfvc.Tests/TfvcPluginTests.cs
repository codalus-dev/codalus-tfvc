using System.Security;
using System.Text.Json;
using Codalus.Plugins;
using Codalus.Plugins.Testing;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>The plugin in memory (Codalus.Plugins.Testing) with a stand-in tf: no server, no real tf.</summary>
public sealed partial class TfvcPluginTests : IAsyncDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("codalus-tfvc-").FullName;
    private readonly FakeTf _tf = new();
    private readonly FakeWorkspace _workspace = new();
    private readonly FakeTerminals _terminals = new();
    private readonly TestPluginContext _context;
    private TfvcPlugin? _plugin;
    private bool _hasTf = true;

    public TfvcPluginTests()
    {
        Root = Path.Combine(_work, "Main");
        Solution = Path.Combine(Root, "src");
        Directory.CreateDirectory(Solution);
        _context = new TestPluginContext("codalus.tfvc") { Workspace = _workspace, Terminals = _terminals };
        _context.Commands.OnShellCommand("workbench.view." + TeamExplorer.ViewId, _ => null); // shows the window
        _tf.Answer = Answer;
    }

    private string Root { get; }

    private string Solution { get; }

    /// <summary>What tf status reports: (path, change-type) pairs.</summary>
    private List<(string Path, string Type)> Pending { get; } = [];

    private List<(string Path, string Type)> Detected { get; } = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_solution_in_a_workspace_lists_its_pending_and_detected_changes()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        var added = File(Path.Combine("src", "New.cs"));
        var notes = File("notes.txt");
        Pending.AddRange([(program, "edit"), (added, "add")]);
        Detected.Add((notes, "add"));

        await StartAsync();

        var provider = Assert.Single(_context.SourceControl.Providers.Values);
        Assert.Equal(TfvcWorkspace.ProviderId, provider.Id);
        Assert.Equal("TFVC: contoso-pc", provider.Label);
        Assert.Equal(Root, provider.Root);
        var state = provider.State!;
        Assert.Equal("Check In", state.AcceptLabel);
        Assert.Equal("contoso-pc", state.Status);
        Assert.Equal(["pending", "detected"], state.Groups.Select(g => g.Id));
        Assert.Equal([(added, "A"), (program, "M")], state.Groups[0].Resources.Select(r => (r.Path, r.Status)));
        Assert.Equal([(notes, "A")], state.Groups[1].Resources.Select(r => (r.Path, r.Status)));

        // workfold asked about the solution's folder, status about the whole working folder.
        Assert.Equal(["workfold", Solution], _tf.Last("workfold").Arguments);
        Assert.Equal(["status", Root, "-recursive", "-format:xml"], _tf.Last("status").Arguments);
        Assert.Equal("1033", _tf.Last("status").Environment!["VSLANG"]);
    }

    [Fact]
    public async Task A_solution_outside_any_workspace_has_no_provider()
    {
        _tf.Answer = r => r.Arguments[0] == "workfold" ? FakeTf.Failed(100, Recorded.Read("workfold-none-exe.txt")) : Answer(r);

        await StartAsync();

        Assert.Empty(_context.SourceControl.Providers);
        Assert.DoesNotContain("status", _tf.Commands);
        Assert.Contains("isn't in a TFVC workspace", _context.Window.OutputChannels["TFVC"].Text, StringComparison.Ordinal);
        Assert.Empty(_context.Window.Notifications);
    }

    [Fact]
    public async Task Without_tf_it_says_so_in_the_output_and_when_asked()
    {
        await StartAsync(withTf: false);
        Assert.Empty(_context.SourceControl.Providers);
        Assert.Empty(_context.Window.Notifications); // a solution that isn't TFVC's: nothing to say
        Assert.Contains("No tf command-line client was found", _context.Window.OutputChannels["TFVC"].Text, StringComparison.Ordinal);

        Assert.Null(await _context.Commands.ExecuteAsync<int?>("tfvc.refresh"));
        await _plugin!.WhenIdleAsync();
        Assert.Contains(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Warning && n.Message.Contains("No tf command-line client", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_tf_a_local_workspaces_folder_says_so_at_once()
    {
        Directory.CreateDirectory(Path.Combine(_work, "$tf"));

        await StartAsync(withTf: false);

        Assert.Contains(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Warning && n.Message.Contains("No tf command-line client", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_looks_for_tf_again()
    {
        await StartAsync(withTf: false);
        _hasTf = true;

        Assert.Equal(0, await _context.Commands.ExecuteAsync<int?>("tfvc.refresh"));

        Assert.Single(_context.SourceControl.Providers);
    }

    [Fact]
    public async Task Check_in_passes_the_comment_in_a_file_and_reads_the_changes_again()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, "edit"));
        string? comment = null;
        _tf.Answer = r =>
        {
            if (r.Arguments[0] == "checkin")
            {
                comment = System.IO.File.ReadAllText(r.Arguments.Single(a => a.StartsWith("-comment:@", StringComparison.Ordinal))["-comment:@".Length..]);
                Pending.Clear();
                return FakeTf.Ok("Checking in edit: Program.cs\n\nChangeset #1205 checked in.\n");
            }

            return Answer(r);
        };
        await StartAsync();

        await Provider().Provider.AcceptAsync("Fix the start-up\n\nSecond line", Ct);

        Assert.Equal("Fix the start-up\n\nSecond line", comment);
        var checkin = _tf.Last("checkin").Arguments;
        Assert.Equal(["checkin", "-recursive", "-noprompt"], checkin.Take(3));
        Assert.Equal(Root, checkin[^1]);
        Assert.False(System.IO.File.Exists(checkin[3]["-comment:@".Length..])); // the comment's file is gone
        Assert.Equal("status", _tf.Commands[^1]);
        Assert.Empty(Provider().State!.Groups[0].Resources);
    }

    [Fact]
    public async Task Check_in_without_pending_changes_runs_nothing()
    {
        await StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Provider().Provider.AcceptAsync("Nothing", Ct));
        Assert.DoesNotContain("checkin", _tf.Commands);
    }

    [Fact]
    public async Task A_failed_check_in_says_why_and_how_to_sign_in()
    {
        Pending.Add((File("a.txt"), "edit"));
        _tf.Answer = r => r.Arguments[0] == "checkin" ? FakeTf.Failed(100, "TF30063: You are not authorized to access https://dev.azure.com/contoso/.") : Answer(r);
        await StartAsync();

        var failure = await Assert.ThrowsAsync<TfException>(() => Provider().Provider.AcceptAsync("A change", Ct));

        Assert.Contains("isn't signed in", failure.Message, StringComparison.Ordinal);
        Assert.Contains("TF30063", failure.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Comparing_reads_the_workspace_version_and_nothing_for_a_new_file()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        var added = File(Path.Combine("src", "New.cs"));
        Pending.AddRange([(program, "edit"), (added, "add")]);
        _tf.Answer = r => r.Arguments[0] == "print" ? FakeTf.Ok("the original\n") : Answer(r);
        await StartAsync();

        Assert.Equal("the original\n", await Provider().Provider.GetOriginalAsync(program, Ct));
        Assert.Equal(["print", "-version:W", program], _tf.Last("print").Arguments);
        Assert.Null(await Provider().Provider.GetOriginalAsync(added, Ct));
        Assert.Single(_tf.Requests, r => r.Arguments[0] == "print");
    }

    [Fact]
    public async Task Comparing_with_tf_exe_has_it_write_the_version_to_a_file()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, "edit"));
        _tf.Answer = r =>
        {
            if (r.Arguments[0] == "status")
            {
                return FakeTf.Ok($"$/Contoso/Main/src/Program.cs;C1\n  Change     : edit\n  Local item : [CONTOSO-PC] {program}\n");
            }

            if (r.Arguments[0] == "view")
            {
                System.IO.File.WriteAllText(r.Arguments.Single(a => a.StartsWith("-output:", StringComparison.Ordinal))["-output:".Length..], "﻿the original\n");
            }

            return Answer(r);
        };
        await StartAsync(tfPath: Path.Combine(_work, "tf.exe"));

        Assert.Equal("the original\n", await Provider().Provider.GetOriginalAsync(program, Ct));
        Assert.Equal(["view", program, "-version:W", "-noprompt"], _tf.Last("view").Arguments.Take(4));
        Assert.Equal(["status", Root, "-recursive", "-format:detailed"], _tf.Last("status").Arguments);
    }

    [Fact]
    public async Task Undo_asks_first()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, "edit"));
        await StartAsync();

        Assert.False(await _context.Commands.ExecuteAsync<bool>("tfvc.undo", program, "pending", "tfvc"));
        Assert.DoesNotContain("undo", _tf.Commands);

        _context.Window.MessageResponder = m => m.Buttons.Contains("Undo Changes") ? "Undo Changes" : null;
        Assert.True(await _context.Commands.ExecuteAsync<bool>("tfvc.undo", program, "pending", "tfvc"));
        Assert.Equal(["undo", "-noprompt", program], _tf.Last("undo").Arguments);
        var question = _context.Window.Messages[^1];
        Assert.Equal("Undo Pending Changes", question.Options.Title);
        Assert.Equal("Cancel", question.Options.DefaultButton);
    }

    [Fact]
    public async Task The_editors_menu_passes_a_file_uri()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        await StartAsync();

        Assert.Equal(program, await _context.Commands.ExecuteAsync<string>("tfvc.checkOut", new Uri(program).AbsoluteUri, 4, 0));

        Assert.Equal(["checkout", program], _tf.Last("checkout").Arguments);
    }

    [Fact]
    public async Task A_file_outside_the_working_folder_is_refused()
    {
        var elsewhere = Path.Combine(_work, "elsewhere.txt");
        await StartAsync();

        Assert.Null(await _context.Commands.ExecuteAsync<string>("tfvc.checkOut", elsewhere));

        Assert.DoesNotContain("checkout", _tf.Commands);
        Assert.Contains(_context.Window.Notifications, n => n.Message.Contains("isn't in the workspace contoso-pc's working folders", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Including_a_detected_change_adds_a_new_file_and_deletes_a_missing_one()
    {
        var notes = File("notes.txt");
        var gone = Path.Combine(Root, "gone.txt");
        Detected.AddRange([(notes, "add"), (gone, "delete")]);
        await StartAsync();

        await _context.Commands.ExecuteAsync<string>("tfvc.include", notes, "detected", "tfvc");
        await _context.Commands.ExecuteAsync<string>("tfvc.include", gone, "detected", "tfvc");

        Assert.Equal(["add", notes], _tf.Last("add").Arguments);
        Assert.Equal(["delete", gone], _tf.Last("delete").Arguments);
    }

    [Fact]
    public async Task Editing_a_read_only_file_checks_it_out_first()
    {
        var readOnly = File(Path.Combine("src", "Program.cs"));
        await StartAsync();

        var answer = await Provider().Provider.PrepareEditAsync([readOnly, Path.Combine(_work, "outside.cs")], Ct);

        Assert.Equal(ReadOnlyEditAnswer.Writable, answer);
        Assert.Equal(["checkout", readOnly], _tf.Last("checkout").Arguments);
        Assert.Equal("status", _tf.Commands[^1]); // read again after the check-out
        Assert.Equal(ReadOnlyEditAnswer.Default, await Provider().Provider.PrepareEditAsync([Path.Combine(_work, "outside.cs")], Ct));
        Assert.Single(_tf.Requests, r => r.Arguments[0] == "checkout");
    }

    /// <summary>
    /// The IDE read a suspended (or undone) file again and took that for an edit, so it was checked out again at once, with
    /// no change in it (a user's server workspace).
    /// </summary>
    [Fact]
    public async Task A_file_tf_has_just_written_is_not_checked_out_again()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, "edit"));
        await StartAsync();
        _context.Window.MessageResponder = m => m.Buttons.Contains("Undo Changes") ? "Undo Changes" : null;
        Assert.True(await _context.Commands.ExecuteAsync<bool>("tfvc.undo", program, "pending", "tfvc"));

        Assert.Equal(ReadOnlyEditAnswer.InMemory, await Provider().Provider.PrepareEditAsync([program], Ct));
        Assert.DoesNotContain("checkout", _tf.Commands);

        // Later, an edit is the user's.
        _plugin!.Workspace!.Tf.RewriteSettles = TimeSpan.Zero;
        Assert.Equal(ReadOnlyEditAnswer.Writable, await Provider().Provider.PrepareEditAsync([program], Ct));
        Assert.Equal(["checkout", program], _tf.Last("checkout").Arguments);
    }

    [Fact]
    public async Task Editing_does_nothing_when_set_and_the_edits_stay_in_the_editor_unless_checked_in_items_are_locked()
    {
        var readOnly = File(Path.Combine("src", "Program.cs"));
        await StartAsync();
        _context.Settings.Set(CheckOut.EditingSetting, "nothing");

        Assert.Equal(ReadOnlyEditAnswer.InMemory, await Provider().Provider.PrepareEditAsync([readOnly], Ct));
        _context.Settings.Set(CheckOut.AllowEditingSetting, false);
        Assert.Equal(ReadOnlyEditAnswer.Refused, await Provider().Provider.PrepareEditAsync([readOnly], Ct));

        Assert.DoesNotContain("checkout", _tf.Commands);
    }

    [Fact]
    public async Task Editing_can_prompt_with_the_check_out_dialog_its_files_and_lock()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        var other = File(Path.Combine("src", "Other.cs"));
        await StartAsync();
        _context.Settings.Set(CheckOut.EditingSetting, "prompt");
        TestDialog? shown = null;
        _context.Window.DialogResponder = async dialog =>
        {
            shown = dialog;
            await dialog.ChangeAsync(program, "false");
            await dialog.ChangeAsync(other, "false");
            Assert.False(await dialog.PressAsync(CheckOut.CheckOutButton)); // nothing checked: the dialog says so
            Assert.Equal("Check at least one item.", dialog.Content.Children![^1].Text);
            await dialog.ChangeAsync(other, "true");
            await dialog.ChangeAsync("lock", CheckOut.LockTypes[3].Label);
            Assert.True(await dialog.PressAsync(CheckOut.CheckOutButton));
        };

        var answer = await Provider().Provider.PrepareEditAsync([program, other], Ct);

        Assert.Equal("Check Out", shown!.Options.Title);
        Assert.Equal([program, other], shown.Find("files")!.Children!.Select(i => i.Id));
        Assert.Equal(["checkout", "-lock:checkout", other], _tf.Last("checkout").Arguments);
        Assert.Equal(ReadOnlyEditAnswer.InMemory, answer); // Program.cs stays read-only, its edits in the editor

        _context.Window.DialogResponder = dialog => { dialog.Cancel(); return Task.CompletedTask; };
        Assert.Equal(ReadOnlyEditAnswer.InMemory, await Provider().Provider.PrepareEditAsync([program], Ct));
        Assert.Single(_tf.Requests, r => r.Arguments[0] == "checkout");
    }

    [Fact]
    public async Task Saving_a_read_only_file_checks_it_out_or_saves_it_as_another_or_asks()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        await StartAsync();

        Assert.Equal(ReadOnlySaveAnswer.Writable, await Provider().Provider.PrepareSaveAsync([program], Ct));
        Assert.Equal(["checkout", program], _tf.Last("checkout").Arguments);

        _context.Settings.Set(CheckOut.SavingSetting, "saveAs");
        Assert.Equal(ReadOnlySaveAnswer.SaveAs, await Provider().Provider.PrepareSaveAsync([program], Ct));

        _context.Settings.Set(CheckOut.SavingSetting, "prompt");
        _context.Window.DialogResponder = dialog => { dialog.Cancel(); return Task.CompletedTask; };
        Assert.Equal(ReadOnlySaveAnswer.Cancel, await Provider().Provider.PrepareSaveAsync([program], Ct));
        Assert.Single(_tf.Requests, r => r.Arguments[0] == "checkout");

        _tf.Answer = r => r.Arguments[0] == "checkout" ? FakeTf.Failed(100, "TF14098: Access Denied.") : Answer(r);
        _context.Settings.Set(CheckOut.SavingSetting, "checkOut");
        Assert.Equal(ReadOnlySaveAnswer.Default, await Provider().Provider.PrepareSaveAsync([program], Ct)); // the IDE asks: overwrite, save as
        Assert.Contains(_context.Window.Notifications, n => n.Message.Contains("TF14098", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_command_tf_isnt_signed_in_for_signs_in_in_a_terminal_and_runs_again()
    {
        var signedIn = false;
        _tf.Answer = r => r.Arguments[0] == "get" && !signedIn ? FakeTf.Failed(100, "TF30063: You are not authorized to access https://dev.azure.com/contoso/.") : Answer(r);
        _terminals.OnOpen = () => signedIn = true;
        _context.Window.MessageResponder = m => m.Buttons.Contains(TfSignIn.SignInInTerminal) ? TfSignIn.SignInInTerminal : null;
        await StartAsync();

        await _context.Commands.ExecuteAsync<string>("tfvc.getLatest");

        var question = Assert.Single(_context.Window.Messages);
        Assert.Equal("tf isn't signed in to https://dev.azure.com/contoso/.", question.Options.Message);
        var terminal = Assert.Single(_terminals.Opened);
        Assert.Equal(["workspaces", "-collection:https://dev.azure.com/contoso/"], terminal.Arguments);
        Assert.Equal(2, _tf.Requests.Count(r => r.Arguments[0] == "get")); // and again, signed in
        Assert.DoesNotContain(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error);
    }

    [Fact]
    public async Task Declining_to_sign_in_runs_nothing_more_and_a_second_refusal_isnt_asked_again()
    {
        _tf.Answer = r => r.Arguments[0] == "get" ? FakeTf.Failed(100, "TF400813: The user is not authorized to access this resource.") : Answer(r);
        await StartAsync();

        await _context.Commands.ExecuteAsync<string>("tfvc.getLatest"); // declined
        Assert.Empty(_terminals.Opened);
        Assert.Single(_tf.Requests, r => r.Arguments[0] == "get");

        // Signed in, and tf still refuses: said once, not asked in a loop.
        _context.Window.MessageResponder = m => TfSignIn.SignInInTerminal;
        await _context.Commands.ExecuteAsync<string>("tfvc.getLatest");
        Assert.Single(_terminals.Opened);
        Assert.Equal(3, _tf.Requests.Count(r => r.Arguments[0] == "get"));
        Assert.Contains(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error && n.Message.Contains("isn't signed in", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refresh_tf_isnt_signed_in_for_offers_to_sign_in_and_reads_again()
    {
        var signedIn = false;
        _tf.Answer = r => r.Arguments[0] == "status" && !signedIn ? FakeTf.Failed(100, "TF30063: You are not authorized to access https://dev.azure.com/contoso/.") : Answer(r);
        _terminals.OnOpen = () => signedIn = true;
        _context.Window.NotificationResponder = n => n.Actions.Contains(TfSignIn.SignInInTerminal) ? TfSignIn.SignInInTerminal : null;

        await StartAsync();
        await _plugin!.WhenIdleAsync();

        Assert.Single(_terminals.Opened);
        Assert.Empty(_context.Window.Messages); // the notification's button was the user's answer
        Assert.Equal("status", _tf.Commands[^1]); // read again, signed in
    }

    [Fact]
    public async Task Get_latest_shows_progress_and_what_tf_said()
    {
        _tf.Answer = r => r.Arguments[0] == "get" ? FakeTf.Ok("Getting src\nReplacing Program.cs\n") : Answer(r);
        await StartAsync();

        Assert.Equal("Replacing Program.cs", await _context.Commands.ExecuteAsync<string>("tfvc.getLatest"));
        await _plugin!.WhenIdleAsync();

        Assert.Equal(["get", Root, "-recursive", "-noprompt"], _tf.Last("get").Arguments);
        Assert.Equal("Getting the latest version", Assert.Single(_context.Window.Progress).Title);
        Assert.Contains(_context.Window.Notifications, n => n.Message == "TFVC: Replacing Program.cs");
    }

    [Fact]
    public async Task Team_explorer_everywheres_unaccepted_license_is_explained()
    {
        _tf.Answer = r => r.Arguments[0] == "status" ? FakeTf.Failed(100, "You must accept the End User License Agreement for this product. Run 'tf eula' to accept it.") : Answer(r);

        await StartAsync();

        Assert.Contains(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error && n.Message.Contains("tf eula -accept", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Another_solution_moves_the_provider_and_none_closes_it()
    {
        await StartAsync();
        var other = Path.Combine(_work, "Other");
        Directory.CreateDirectory(other);
        _tf.Answer = r => r.Arguments[0] == "workfold" && r.Arguments[1] == other ? FakeTf.Ok(Workfold("$/Contoso/Other", other)) : Answer(r);

        _workspace.Open(other);
        await _plugin!.WhenIdleAsync();
        Assert.Equal(other, Provider().Root);

        _workspace.Open(null);
        await _plugin.WhenIdleAsync();
        Assert.Empty(_context.SourceControl.Providers);
    }

    [Fact]
    public async Task The_manifest_declares_the_registered_commands_and_matches_the_package()
    {
        await StartAsync();
        var repo = AppContext.BaseDirectory;
        while (!System.IO.File.Exists(Path.Combine(repo, "Codalus.Tfvc.slnx")))
        {
            repo = Path.GetDirectoryName(repo)!;
        }

        var project = Path.Combine(repo, "src", "Codalus.Tfvc");
        using var manifest = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(project, "codalus-plugin.json")));
        var root = manifest.RootElement;
        var declared = root.GetProperty("contributes").GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("id").GetString()!).Order().ToList();
        Assert.Equal(declared, _context.Commands.Registered.Order());

        var csproj = System.IO.File.ReadAllText(Path.Combine(project, "Codalus.Tfvc.csproj"));
        Assert.Contains($"<PackageId>{root.GetProperty("id").GetString()}</PackageId>", csproj, StringComparison.Ordinal);
        Assert.Contains($"<Version>{root.GetProperty("version").GetString()}</Version>", csproj, StringComparison.Ordinal);
        Assert.Equal("^1.8.0", root.GetProperty("engines").GetProperty("codalus").GetString());

        // Team Explorer opens with the classic IDE's Ctrl+\, Ctrl+M (QA: it had no shortcut), a command it declares.
        var bindings = root.GetProperty("contributes").GetProperty("keybindings").EnumerateArray().ToList();
        var teamExplorer = Assert.Single(bindings, b => b.GetProperty("command").GetString() == "tfvc.showTeamExplorer");
        Assert.Equal("primary+\\ primary+m", teamExplorer.GetProperty("key").GetString());
        Assert.All(bindings, b => Assert.Contains(b.GetProperty("command").GetString(), declared));

        // View → Team Explorer has the window's icon, as the View menu's other entries have theirs (QA; plugin API 1.7.0,
        // codalus-dev/codalus-ide#810).
        var window = Assert.Single(root.GetProperty("contributes").GetProperty("toolWindows").EnumerateArray(), w => w.GetProperty("id").GetString() == "tfvc.teamExplorer");
        var command = Assert.Single(root.GetProperty("contributes").GetProperty("commands").EnumerateArray(), c => c.GetProperty("id").GetString() == "tfvc.showTeamExplorer");
        Assert.Equal(window.GetProperty("icon").GetString(), command.TryGetProperty("icon", out var icon) ? icon.GetString() : null);
    }

    public async ValueTask DisposeAsync()
    {
        if (_plugin is not null)
        {
            await _plugin.DeactivateAsync(CancellationToken.None);
        }

        _context.DisposeSubscriptions();
        foreach (var file in Directory.EnumerateFiles(_work, "*", SearchOption.AllDirectories))
        {
            System.IO.File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_work, recursive: true);
    }

    private async Task StartAsync(bool withTf = true, string? tfPath = null)
    {
        _hasTf = withTf;
        _workspace.Solution = new WorkspaceSolution(Path.Combine(Solution, "App.slnx"), true, "Debug", "Any CPU", null, []);
        // Team Explorer Everywhere's tf as this system names it, found on PATH as the plugin looks for it here.
        var fakeTf = Path.Combine(_work, "bin", OperatingSystem.IsWindows() ? "tf.cmd" : "tf");
        if (tfPath is not null)
        {
            _context.Settings.Set("tfvc.location", tfPath);
        }

        _plugin = new TfvcPlugin(_tf, runner => new TfLocator(runner, OperatingSystem.IsWindows(), p => _hasTf && (p == fakeTf || p == tfPath), name => name == "PATH" ? Path.Combine(_work, "bin") : null))
        {
            RefreshDelay = TimeSpan.Zero,
            DataFolder = Path.Combine(_work, "data"),
        };
        await _plugin.ActivateAsync(_activatedWith ?? _context, Ct);
        await _plugin.WhenIdleAsync();
        if (_context.Window.FindElement(TeamExplorer.ViewId, "pendingChanges") is not null)
        {
            // Team Explorer opens at Home: most tests are about Pending Changes.
            await _context.Window.ClickAsync(TeamExplorer.ViewId, "pendingChanges");
        }
    }

    private TestSourceControlProvider Provider() => Assert.Single(_context.SourceControl.Providers.Values);

    private string File(string relative)
    {
        var path = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, "text\n");
        return path;
    }

    private ProcessResult Answer(ProcessRequest request) => request.Arguments[0] switch
    {
        "workfold" => FakeTf.Ok(Workfold("$/Contoso/Main", Root)),
        "status" => FakeTf.Ok(StatusXml()),
        _ => FakeTf.Ok(),
    };

    private static string Workfold(string server, string local) =>
        $"===============\nWorkspace:  contoso-pc\nServer   :  https://dev.azure.com/contoso/\n {server}: {local}\n";

    private string StatusXml()
    {
        static string Changes(IEnumerable<(string Path, string Type)> changes) =>
            string.Concat(changes.Select(c => $"<pending-change server-item=\"$/Contoso/Main/{SecurityElement.Escape(Path.GetFileName(c.Path))}\" change-type=\"{c.Type}\" local-item=\"{SecurityElement.Escape(c.Path)}\"/>\n"));

        return $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<status>\n<pending-changes>\n{Changes(Pending)}</pending-changes>\n<candidate-pending-changes>\n{Changes(Detected)}</candidate-pending-changes>\n</status>\n";
    }
}
