using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>A server workspace's new and deleted files, which tf doesn't look for (a user's first try showed none).</summary>
public sealed partial class TfvcPluginTests
{
    /// <summary>What the server workspace has, by path under <see cref="Root"/>.</summary>
    private readonly List<string> _workspaceHas = [];

    [Fact]
    public async Task A_server_workspaces_new_files_are_detected()
    {
        _workspaceHas.AddRange(["src/App.slnx", "src/App/Program.cs"]);
        File("src/App.slnx");
        File("src/App/Program.cs");
        var added = File("src/App/Class1.cs");
        File("src/App/bin/Debug/App.dll");
        File("src/App/obj/project.assets.json");
        File("src/.vs/state.json");
        File("src/App/App.csproj.user");
        File("elsewhere.txt"); // not the solution's

        await StartServerAsync();

        Assert.Equal([(added, "$/Contoso/Main/src/App/Class1.cs", "A")], _plugin!.Workspace!.Status.Detected.Select(c => (c.LocalPath, c.ServerPath, c.Letter)));
        Assert.Equal(["dir", Solution, "-recursive", "-version:W"], _tf.Last("dir").Arguments);
        Assert.DoesNotContain("add", _tf.Commands); // there before the solution opened: the user's to include
        Assert.Contains("Detected: 1 add(s)", Texts(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Files_added_and_deleted_while_the_solution_is_open_are_pended()
    {
        _workspaceHas.AddRange(["src/App/Program.cs", "src/App/Old.cs"]);
        File("src/App/Program.cs");
        var old = File("src/App/Old.cs");
        await StartServerAsync();
        Assert.Empty(_plugin!.Workspace!.Status.Detected);

        var added = File("src/App/Class 1.cs");
        System.IO.File.Delete(old);
        await _plugin.Workspace.RefreshAsync(Ct);

        Assert.Equal(["add", added], _tf.Last("add").Arguments);
        Assert.Equal(["delete", old], _tf.Last("delete").Arguments);
        Assert.Equal([(added, "add"), (old, "delete")], _plugin.Workspace.Status.Pending.Select(c => (c.LocalPath, c.ChangeTypes[0])).Order());
        Assert.Empty(_plugin.Workspace.Status.Detected);

        // Undoing the add leaves the file: it isn't added again.
        Pending.RemoveAll(p => p.Path == added);
        await _plugin.Workspace.RefreshAsync(Ct);
        await _plugin.Workspace.RefreshAsync(Ct);
        Assert.Single(_tf.Requests, r => r.Arguments[0] == "add");
        Assert.Equal([added], _plugin.Workspace.Status.Detected.Select(c => c.LocalPath));
    }

    [Fact]
    public async Task A_new_file_is_noticed_by_itself()
    {
        await StartServerAsync();

        var added = File("src/App/Class1.cs");

        for (var i = 0; i < 200 && !_tf.Commands.Contains("add"); i++)
        {
            await Task.Delay(50, Ct);
        }

        await _plugin!.WhenIdleAsync();
        Assert.Equal([added], _plugin.Workspace!.Status.Pending.Select(c => c.LocalPath));
    }

    [Fact]
    public async Task Files_another_tf_got_are_not_added()
    {
        await StartServerAsync();

        File("src/App/Theirs.cs");
        _workspaceHas.Add("src/App/Theirs.cs");
        await _plugin!.Workspace!.RefreshAsync(Ct);

        Assert.DoesNotContain("add", _tf.Commands);
        Assert.Empty(_plugin.Workspace.Status.Detected);
    }

    [Fact]
    public async Task With_the_setting_off_or_when_tf_refuses_they_stay_detected()
    {
        await StartServerAsync();
        _context.Settings.Set("tfvc.pendNewFiles", false);
        var first = File("src/App/First.cs");
        await _plugin!.Workspace!.RefreshAsync(Ct);
        Assert.Equal([first], _plugin.Workspace.Status.Detected.Select(c => c.LocalPath));
        Assert.DoesNotContain("add", _tf.Commands);

        _context.Settings.Set("tfvc.pendNewFiles", true);
        var answer = _tf.Answer;
        _tf.Answer = r => r.Arguments[0] == "add" ? FakeTf.Failed(100, "TF10125") : answer(r);
        var second = File("src/App/Second.cs");
        await _plugin.Workspace.RefreshAsync(Ct);
        await _plugin.Workspace.RefreshAsync(Ct);
        Assert.Equal([first, second], _plugin.Workspace.Status.Detected.Select(c => c.LocalPath).Order());
        Assert.Equal(["add", second], Assert.Single(_tf.Requests, r => r.Arguments[0] == "add").Arguments);
    }

    [Fact]
    public async Task A_solution_that_isnt_on_the_server_yet_is_all_new()
    {
        var solution = File("src/App.slnx");
        await StartServerAsync();
        Assert.Equal([solution], _plugin!.Workspace!.Status.Detected.Select(c => c.LocalPath));
    }

    [Fact]
    public void Ignore_files_exclude_include_and_stay_in_their_folder()
    {
        File(".tfignore");
        System.IO.File.WriteAllText(Path.Combine(Root, ".tfignore"), "# ours\n*.gen.cs\n\\local.json\ndocs\\drafts\n!keep.log\n");
        File("src/.tfignore");
        System.IO.File.WriteAllText(Path.Combine(Root, "src", ".tfignore"), "!Kept.gen.cs\n");
        var rules = new IgnoreRules(Root);
        bool Ignored(string path) => rules.Matches(Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar)));

        Assert.True(Ignored("src/A.GEN.cs"));
        Assert.False(Ignored("src/Kept.gen.cs"));
        Assert.True(Ignored("Kept.gen.cs"));
        Assert.True(Ignored("local.json"));
        Assert.False(Ignored("src/local.json"));
        Assert.True(Ignored("docs/drafts/a.md"));
        Assert.True(Ignored("src/App/bin/Debug/App.dll"));
        Assert.True(Ignored("trace.log"));
        Assert.False(Ignored("keep.log"));
        Assert.False(Ignored("src/Binary.cs"));
        Assert.False(Ignored("src/App/Program.cs"));
    }

    [Fact]
    public void The_real_outputs_a_server_workspace_is_read_from()
    {
        Assert.True(TfOutput.IsServerWorkspace(Recorded.Read("workspaces-detailed-exe.txt")));
        Assert.False(TfOutput.IsServerWorkspace(Recorded.Read("workspaces-detailed-exe.txt").Replace(": Server", ": Local", StringComparison.Ordinal)));
        Assert.Equal(["$/Contoso/Main/App.slnx", "$/Contoso/Main/App/App.csproj", "$/Contoso/Main/App/Program.cs"], TfOutput.ParseDirItems(Recorded.Read("dir-workspace-exe.txt")).Where(i => !i.IsFolder).Select(i => i.ServerPath));

        // The folder itself has an empty server block; its files have the latest changeset.
        var properties = TfOutput.ParseProperties(Recorded.Read("properties-folder-exe.txt"));
        Assert.Equal(["$/Contoso/Main/App/App.csproj", "$/Contoso/Main/App/Program.cs"], properties.Select(p => p.ServerPath));
        Assert.Equal((8, "Yes", "Δευτέρα, 7 Δεκεμβρίου 2026 4:55:57 μμ"), (properties[1].ServerChangeset!.Value, properties[1].Latest, properties[1].LastModified));
    }

    /// <summary>Starts with a server workspace whose tf keeps the pending changes it's asked for.</summary>
    private async Task StartServerAsync()
    {
        _tf.Answer = r =>
        {
            switch (r.Arguments)
            {
                case ["workspaces", "contoso-pc", ..]:
                    return FakeTf.Ok(Recorded.Read("workspaces-detailed-exe.txt"));
                case ["dir", ..] when _workspaceHas.Count == 0:
                    return new ProcessResult(1, Recorded.Read("dir-none-exe.txt"), string.Empty);
                case ["dir", ..]:
                    return FakeTf.Ok(string.Concat(_workspaceHas.GroupBy(f => f[..f.LastIndexOf('/')]).Select(g => $"$/Contoso/Main/{g.Key}:\n{string.Join('\n', g.Select(f => f[(f.LastIndexOf('/') + 1)..]))}\n\n")) + _workspaceHas.Count + " item(s)\n");
                case ["add" or "delete", ..]:
                    lock (Pending)
                    {
                        Pending.AddRange(r.Arguments.Skip(1).Select(p => (p, r.Arguments[0])));
                    }

                    return FakeTf.Ok();
                default:
                    return Answer(r);
            }
        };
        await StartAsync();
    }
}
