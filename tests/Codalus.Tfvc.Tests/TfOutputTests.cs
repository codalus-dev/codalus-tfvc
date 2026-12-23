using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>Reading tf's output: tf.exe's text formats and Team Explorer Everywhere's XML (Recorded/).</summary>
public sealed class TfOutputTests
{
    [Theory]
    [InlineData("resolve-preview-exe.txt", @"C:\src\Contoso\Main\src\App\Program.cs")]
    [InlineData("resolve-preview.txt", "/Users/jane/src/Contoso/Main/src/App/Program.cs")]
    public void Resolve_preview_has_each_conflicts_path_and_what_conflicts(string recorded, string first)
    {
        var conflicts = TfOutput.ParseConflicts(Recorded.Read(recorded));

        Assert.Equal(2, conflicts.Count);
        Assert.Equal(first, conflicts[0].Path);
        Assert.StartsWith("The item content has changed", conflicts[0].Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_preview_may_list_names_under_their_folder_and_errors_are_not_conflicts()
    {
        Assert.Equal(
            [new TfConflictLine(@"C:\src\App\Program.cs", "changed"), new TfConflictLine("$/Contoso/a.txt", "changed")],
            TfOutput.ParseConflicts("C:\\src\\App:\r\nProgram.cs: changed\r\n\r\n$/Contoso/a.txt: changed\r\nTF10141: No files checked in\r\n"));
        Assert.Empty(TfOutput.ParseConflicts("There are no conflicts to resolve.\n"));
    }

    [Fact]
    public void Workfold_of_tf_exe_has_the_workspace_its_collection_and_its_uncloaked_folders()
    {
        var info = TfOutput.ParseWorkfold(Recorded.Read("workfold-exe.txt"));

        Assert.NotNull(info);
        Assert.Equal("CONTOSO-PC", info.Name);
        Assert.Equal("https://dev.azure.com/contoso/", info.Collection);
        Assert.Equal(
            [new TfMapping("$/Contoso/Main", @"C:\src\Contoso\Main"), new TfMapping("$/Contoso/Tools", @"C:\src\Contoso\Tools")],
            info.Mappings);
    }

    [Fact]
    public void Workfold_of_team_explorer_everywhere_names_the_server()
    {
        var info = TfOutput.ParseWorkfold(Recorded.Read("workfold-clc.txt"));

        Assert.NotNull(info);
        Assert.Equal("contoso-mac", info.Name);
        Assert.Equal("https://dev.azure.com/contoso/", info.Collection);
        Assert.Equal([new TfMapping("$/Contoso/Main", "/Users/jane/src/Contoso/Main")], info.Mappings);
    }

    [Fact]
    public void Workfold_outside_a_workspace_is_none() =>
        Assert.Null(TfOutput.ParseWorkfold(Recorded.Read("workfold-none-exe.txt")));

    [Fact]
    public void Detailed_status_has_each_change_with_its_type_local_path_and_a_renames_source()
    {
        var status = TfOutput.ParseDetailed(Recorded.Read("status-detailed.txt"));

        Assert.Equal(
            [
                (@"C:\src\Contoso\Main\src\App\Program.cs", "$/Contoso/Main/src/App/Program.cs", "M"),
                (@"C:\src\Contoso\Main\src\App\Startup.cs", "$/Contoso/Main/src/App/Startup.cs", "A"),
                (@"C:\src\Contoso\Main\src\App\Settings.cs", "$/Contoso/Main/src/App/Settings.cs", "R"),
                (@"C:\src\Contoso\Main\README.md", "$/Contoso/Main/README.md", "D"),
            ],
            status.Pending.Select(c => (c.LocalPath, c.ServerPath!, c.Letter)));
        var renamed = status.Pending[2];
        Assert.Equal(["edit", "rename"], renamed.ChangeTypes);
        Assert.Equal("$/Contoso/Main/src/App/Config.cs", renamed.SourceServerPath);
        Assert.Equal("edit, rename (from $/Contoso/Main/src/App/Config.cs)", renamed.Tooltip);

        var detected = Assert.Single(status.Detected);
        Assert.Equal(@"C:\src\Contoso\Main\src\App\Notes.txt", detected.LocalPath);
        Assert.True(detected.IsNew);
    }

    [Fact]
    public void Detailed_status_without_changes_is_empty()
    {
        var status = TfOutput.ParseDetailed(Recorded.Read("status-none-exe.txt"));

        Assert.Empty(status.Pending);
        Assert.Empty(status.Detected);
    }

    [Fact]
    public void Xml_status_has_the_pending_changes_and_the_candidates()
    {
        var status = TfOutput.ParseXml(Recorded.Read("status-xml.txt"));

        Assert.Equal(
            [
                ("/Users/jane/src/Contoso/Main/src/App/Program.cs", "M"),
                ("/Users/jane/src/Contoso/Main/src/App/Startup.cs", "A"),
                ("/Users/jane/src/Contoso/Main/src/App/Settings.cs", "R"),
            ],
            status.Pending.Select(c => (c.LocalPath, c.Letter)));
        Assert.Equal("$/Contoso/Main/src/App/Config.cs", status.Pending[2].SourceServerPath);
        Assert.Equal(
            [("/Users/jane/src/Contoso/Main/src/App/Notes.txt", "A"), ("/Users/jane/src/Contoso/Main/docs/old.md", "D")],
            status.Detected.Select(c => (c.LocalPath, c.Letter)));
    }

    [Fact]
    public void Xml_status_skips_what_tf_writes_before_the_xml()
    {
        var status = TfOutput.ParseXml("Picked up JAVA_TOOL_OPTIONS: -Dfile.encoding=UTF-8\n" + Recorded.Read("status-xml.txt"));

        Assert.Equal(3, status.Pending.Count);
    }

    [Fact]
    public void Xml_status_without_changes_or_xml()
    {
        Assert.Same(TfStatus.Empty, TfOutput.ParseXml("There are no pending changes.\n"));
        Assert.Throws<FormatException>(() => TfOutput.ParseXml("An argument error occurred: Option 'format' is not allowed."));
        Assert.Throws<FormatException>(() => TfOutput.ParseXml("<?xml version=\"1.0\"?><status><pending-changes>"));
    }

    [Theory]
    [InlineData("edit", "M")]
    [InlineData("add", "A")]
    [InlineData("branch", "A")]
    [InlineData("undelete", "A")]
    [InlineData("delete", "D")]
    [InlineData("rename", "R")]
    [InlineData("edit, rename", "R")]
    [InlineData("merge, edit", "M")]
    [InlineData("lock", "L")]
    [InlineData("encoding", "M")]
    public void A_changes_letter(string changeTypes, string letter) =>
        Assert.Equal(letter, new TfChange("/a", "$/a", changeTypes.Split(", ")).Letter);

    [Fact]
    public void Workfold_keeps_the_cloaked_folders_apart()
    {
        var info = TfOutput.ParseWorkfold("===============\nWorkspace:  contoso-pc\n $/Contoso/Main: C:\\src\\Main\n (cloaked) $/Contoso/Main/build:\n");

        Assert.NotNull(info);
        Assert.Equal([new TfMapping("$/Contoso/Main", @"C:\src\Main")], info.Mappings);
        Assert.Equal(["$/Contoso/Main/build"], info.Cloaked);
    }

    [Fact]
    public void Dir_lists_a_folders_folders_and_files()
    {
        Assert.Equal(
            [
                new TfItem("$/Contoso/Main/build", true),
                new TfItem("$/Contoso/Main/src", true),
                new TfItem("$/Contoso/Main/.gitignore", false),
                new TfItem("$/Contoso/Main/Contoso.slnx", false),
                new TfItem("$/Contoso/Main/README.md", false),
            ],
            TfOutput.ParseDirItems(Recorded.Read("dir-items-exe.txt")));
        Assert.Equal([new TfItem("$/Contoso", true), new TfItem("$/Fabrikam", true)], TfOutput.ParseDirItems(Recorded.Read("dir-exe.txt")));
    }

    [Fact]
    public void Properties_have_what_the_workspace_and_the_server_have()
    {
        var items = TfOutput.ParseProperties(Recorded.Read("properties-exe.txt"));

        Assert.Equal(["$/Contoso/Main/build", "$/Contoso/Main/src", "$/Contoso/Main/.gitignore", "$/Contoso/Main/Contoso.slnx", "$/Contoso/Main/README.md"], items.Select(i => i.ServerPath));
        Assert.True(items[0].IsFolder);
        Assert.Equal(@"C:\src\Contoso\Main\build", items[0].LocalPath);

        // Not downloaded: no local block, and a check-out lock by someone else.
        var solution = items[3];
        Assert.False(solution.IsFolder);
        Assert.Null(solution.LocalPath);
        Assert.Equal("Not downloaded", solution.Latest);
        Assert.Equal(("checkout", "John Smith", 1873L, "utf-8"), (solution.Lock, solution.LockOwner, solution.Size, solution.FileType));
        Assert.Equal("Friday, November 27, 2026 11:40:05 AM", solution.LastModified);

        // An older version, edited.
        var readme = items[4];
        Assert.Equal((1180, 1204, "edit", "No"), (readme.LocalChangeset, readme.ServerChangeset, readme.Change, readme.Latest));
        Assert.Equal("Yes", items[2].Latest);
    }

    [Fact]
    public void Everyones_pending_changes_name_their_owner_and_workspace()
    {
        var changes = TfOutput.ParseDetailed(Recorded.Read("status-user-detailed.txt")).Pending;

        Assert.Equal(
            [
                ("$/Contoso/Main/Contoso.slnx", "John Smith", "FABRIKAM-PC"),
                ("$/Contoso/Main/README.md", "Jane Doe", "CONTOSO-PC"),
                ("$/Contoso/Main/README.md", "John Smith", "FABRIKAM-PC"),
            ],
            changes.Select(c => (c.ServerPath!, c.Owner!, c.Workspace!)));
    }
}
