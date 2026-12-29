using System.Reflection;
using Codalus.Plugins;
using Codalus.Plugins.Testing;

namespace Codalus.Tfvc.Tests;

public sealed partial class TfvcPluginTests
{
    private IPluginContext? _activatedWith;

    /// <summary>As in the IDE: a notification's task ends when the user dismisses it, and nobody does.</summary>
    [Fact]
    public async Task A_click_doesnt_wait_for_its_notification_to_be_dismissed()
    {
        Pending.Add((File("a.txt"), "edit"));
        var checkInFails = true;
        _tf.Answer = r => r.Arguments[0] switch
        {
            "checkin" when checkInFails => FakeTf.Failed(100, Recorded.Read("checkin-policies-exe.txt")),
            "checkin" => FakeTf.Ok(),
            _ => Shelvesets(r),
        };
        List<string> shown = [];
        var window = Intercept<IWindow>(_context.Window, (m, args) =>
        {
            if (m.Name != nameof(IWindow.ShowNotificationAsync))
            {
                return null;
            }

            shown.Add((string)args![1]!);
            return new TaskCompletionSource<string?>().Task;
        });
        _activatedWith = Intercept<IPluginContext>(_context, (m, _) => m.Name == "get_" + nameof(IPluginContext.Window) ? window : null);
        await StartAsync();

        // Refused by tf, then by the plugin (no reason), then checked in; suspended and resumed. Each says so.
        await ClickAsync("checkIn");
        await ClickAsync("overrideCheckIn");
        checkInFails = false;
        await ClickAsync("checkIn");
        await _context.Commands.ExecuteAsync<object>("tfvc.myWork");
        await ClickAsync("suspend");
        await ClickAsync("resume");
        Assert.Equal(["say why you override the check-in policies.", "Checked in.", "Suspended 1 change. Resume it from My Work.", "Resumed 1 change."], shown.Select(m => m["TFVC: ".Length..]));

        Task ClickAsync(string id) => _context.Window.ClickAsync(View, id).WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    /// <summary>An object of the plugin API with some of its members answered by the test (null: by the object).</summary>
    private static T Intercept<T>(T inner, Func<MethodInfo, object?[]?, object?> answer)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, Interceptor>();
        ((Interceptor)(object)proxy).Call = (m, args) => answer(m, args) ?? m.Invoke(inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        return proxy;
    }

    public class Interceptor : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Call { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Call(targetMethod!, args);
    }
}
