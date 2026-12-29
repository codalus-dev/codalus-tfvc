using Codalus.Plugins;

namespace Codalus.Tfvc;

internal static class WindowExtensions
{
    /// <summary>
    /// Shows a notification with nothing to choose, without waiting for it: the window's own task ends when the user
    /// dismisses the notification, and until then a button whose click awaits it stays disabled.
    /// </summary>
    public static void Notify(this IWindow window, NotificationSeverity severity, string message) =>
        _ = window.ShowNotificationAsync(severity, message).ContinueWith(
            t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
