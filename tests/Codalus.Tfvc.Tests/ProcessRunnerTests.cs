using System.Diagnostics;
using System.Text;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>The real process runner, with programs every system has standing in for tf.</summary>
public sealed class ProcessRunnerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host) ? host : "dotnet";

    [Fact]
    public async Task It_returns_the_exit_code_and_output_and_gives_no_input()
    {
        var result = await new ProcessRunner().RunAsync(new ProcessRequest(Dotnet, ["--version"], null, Encoding.UTF8, new Dictionary<string, string> { ["VSLANG"] = "1033" }), Ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Matches(@"^\d+\.\d+\.\d+", result.Output.Trim());
    }

    [Fact]
    public async Task A_missing_program_is_file_not_found() =>
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            new ProcessRunner().RunAsync(new ProcessRequest(Path.Combine(Path.GetTempPath(), "no-such-tf-" + Guid.NewGuid().ToString("N")), [], null, Encoding.UTF8), Ct));

    [Fact]
    public async Task Cancelling_ends_the_program()
    {
        var request = OperatingSystem.IsWindows()
            ? new ProcessRequest("ping", ["-n", "60", "127.0.0.1"], null, Encoding.UTF8)
            : new ProcessRequest("sleep", ["60"], null, Encoding.UTF8);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(500));
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ProcessRunner().RunAsync(request, cancel.Token));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"It took {clock.Elapsed} to end.");
    }
}
