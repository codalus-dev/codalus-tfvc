using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>Finding the user's tf: the setting, PATH, then the classic IDE's installations (vswhere).</summary>
public sealed class TfLocatorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_setting_wins_and_is_the_only_place_looked_at()
    {
        var files = new HashSet<string> { "/opt/tee/tf", System.IO.Path.Combine("/usr/bin", "tf") };
        var locator = new TfLocator(new FakeTf(), windows: false, files.Contains, Path("/usr/bin"));

        Assert.Equal(new TfTool("/opt/tee/tf", TfFlavor.Clc), await locator.FindAsync("/opt/tee/tf", Ct));
        Assert.Null(await locator.FindAsync("/opt/missing/tf", Ct));
        Assert.Equal(new TfTool(System.IO.Path.Combine("/usr/bin", "tf"), TfFlavor.Clc), await locator.FindAsync("", Ct));
    }

    [Fact]
    public async Task On_windows_path_has_tf_exe_before_team_explorer_everywheres_tf_cmd()
    {
        var exe = System.IO.Path.Combine(@"C:\tools", "tf.exe");
        var cmd = System.IO.Path.Combine(@"C:\tee", "tf.cmd");
        var locator = new TfLocator(new FakeTf(), windows: true, new HashSet<string> { exe, cmd }.Contains, Path(@"C:\tee;C:\tools"));
        Assert.Equal(new TfTool(cmd, TfFlavor.Clc), await locator.FindAsync(null, Ct));

        locator = new TfLocator(new FakeTf(), windows: true, new HashSet<string> { exe }.Contains, Path(@"C:\tee;""C:\tools"""));
        Assert.Equal(new TfTool(exe, TfFlavor.Exe), await locator.FindAsync(null, Ct));
    }

    [Fact]
    public async Task On_windows_without_tf_on_path_vswhere_finds_team_explorers()
    {
        var vswhere = System.IO.Path.Combine(@"C:\Program Files (x86)", "Microsoft Visual Studio", "Installer", "vswhere.exe");
        const string Found = @"C:\IDE\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe";
        var runner = new FakeTf { Answer = _ => FakeTf.Ok(Found + "\r\n") };
        var locator = new TfLocator(runner, windows: true, new HashSet<string> { vswhere, Found }.Contains, name => name switch
        {
            "PATH" => @"C:\Windows",
            "ProgramFiles(x86)" => @"C:\Program Files (x86)",
            _ => null,
        });

        Assert.Equal(new TfTool(Found, TfFlavor.Exe), await locator.FindAsync(null, Ct));
        var request = Assert.Single(runner.Requests);
        Assert.Equal(vswhere, request.FileName);
        Assert.Contains(TfLocator.TeamExplorerTf, request.Arguments);
    }

    /// <summary>SQL Server Management Studio brings a tf.exe too, and vswhere called it the newest product (a user's PC had both).</summary>
    [Fact]
    public async Task On_windows_the_classic_ides_tf_exe_comes_before_another_products()
    {
        var vswhere = System.IO.Path.Combine(@"C:\Program Files (x86)", "Microsoft Visual Studio", "Installer", "vswhere.exe");
        const string Ide = @"C:\IDE\TF.exe", Other = @"C:\SqlTools\TF.exe";
        var runner = new FakeTf { Answer = r => FakeTf.Ok(r.Arguments.Contains("*") ? $"{Other}\r\n{Ide}\r\n" : Ide + "\r\n") };
        TfLocator Locator() => new(runner, windows: true, new HashSet<string> { vswhere, Ide, Other }.Contains, name => name == "ProgramFiles(x86)" ? @"C:\Program Files (x86)" : null);

        Assert.Equal(Ide, (await Locator().FindAsync(null, Ct))!.Path);

        // Only the other product is there: its tf.exe will do.
        runner.Answer = r => FakeTf.Ok(r.Arguments.Contains("*") ? Other + "\r\n" : string.Empty);
        Assert.Equal(Other, (await Locator().FindAsync(null, Ct))!.Path);
    }

    [Fact]
    public async Task Elsewhere_without_tf_on_path_there_is_none()
    {
        var runner = new FakeTf();
        Assert.Null(await new TfLocator(runner, windows: false, _ => false, Path("/usr/bin:/bin")).FindAsync(null, Ct));
        Assert.Empty(runner.Requests);
    }

    private static Func<string, string?> Path(string path) => name => name == "PATH" ? path : null;
}
