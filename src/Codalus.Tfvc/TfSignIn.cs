using System.Globalization;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// tf isn't signed in to a collection (TF30063, TF400813): tf's own sign-in runs in a terminal, where tf asks for what it
/// needs (a browser or a dialog for the classic IDE's tf.exe, a user name and token for Team Explorer Everywhere), and the
/// operation that needed it runs again. The plugin never sees credentials.
/// </summary>
internal sealed class TfSignIn(IPluginContext context)
{
    public const string SignInInTerminal = "Sign In in a Terminal";

    /// <summary>
    /// Asks first (unless <paramref name="ask"/> is false: the user already chose to sign in), then signs in; true when tf's
    /// sign-in finished well and the operation can run again.
    /// </summary>
    public async Task<bool> SignInAsync(TfClient tf, string collection, string title, string afterwards, CancellationToken cancellationToken, bool ask = true)
    {
        if (ask)
        {
            var choice = await context.Window.ShowMessageAsync(
                new MessageOptions($"tf isn't signed in to {collection}.", [SignInInTerminal, "Cancel"])
                {
                    Title = title,
                    Detail = $"Sign in with tf in a terminal, where tf asks for what it needs; {afterwards}",
                    Severity = NotificationSeverity.Warning,
                    DefaultButton = SignInInTerminal,
                },
                cancellationToken).ConfigureAwait(false);
            if (choice != SignInInTerminal)
            {
                return false;
            }
        }

        ITerminal terminal;
        try
        {
            terminal = await context.Terminals.CreateAsync(
                new TerminalOptions { Name = "TFVC sign-in", Program = tf.Tool.Path, Arguments = ["workspaces", "-collection:" + collection] },
                cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            await context.Window.ShowNotificationAsync(NotificationSeverity.Error, $"TFVC: run \"tf workspaces -collection:{collection}\" in a terminal to sign in, then try again.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return false;
        }

        // 1: signed in, with no workspace on this computer.
        var exitCode = await terminal.Exited.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (exitCode is 0 or 1)
        {
            return true;
        }

        await context.Window.ShowNotificationAsync(NotificationSeverity.Error, $"TFVC: tf's sign-in didn't finish (exit code {exitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}).", cancellationToken: cancellationToken).ConfigureAwait(false);
        return false;
    }
}
