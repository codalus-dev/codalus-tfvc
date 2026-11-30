using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>Reading tf's output: tf.exe's text formats and Team Explorer Everywhere's XML (Recorded/).</summary>
public sealed class TfOutputTests
{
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
}
