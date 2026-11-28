using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using RetroIde.Testing;
using RetroIde.Workbench;

namespace RetroIde.NativeTests;

internal static class RemoteControlDesktop
{
    internal static AppBuilder BuildApp()
    {
        var app = AppBuilder.Configure<WorkbenchApp>().UsePlatformDetect();
        if (OperatingSystem.IsWindows())
        {
            // Session 0 has native windows but no hardware composition desktop.
            app.With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Software],
                CompositionMode = [Win32CompositionMode.RedirectionSurface],
            });
        }
        return app;
    }

    internal static int Run()
    {
        try
        {
            return BuildApp().StartWithClassicDesktopLifetime(["--mcp-mutate"], lifetime =>
                lifetime.Startup += (_, _) => _ = Task.Run(() => RunCommandsAsync(lifetime)));
        }
        finally
        {
            if (WorkbenchApp.Instance is { } app)
                Task.Run(app.StopMcpAsync).GetAwaiter().GetResult();
        }
    }

    private static async Task RunCommandsAsync(IClassicDesktopStyleApplicationLifetime lifetime)
    {
        try
        {
            while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } command && command is not "close")
            {
                await Dispatcher.UIThread.InvokeAsync<Task>(() => ExecuteAsync(lifetime.MainWindow!, command))
                    .GetTask().Unwrap().ConfigureAwait(false);
                if (command is not "focus")
                    Console.WriteLine($"retro-ide-native:{command}:ok");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            Console.Error.WriteLine(ex);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => lifetime.MainWindow?.Close()).GetTask().ConfigureAwait(false);
        }
    }

    private static async Task ExecuteAsync(Window window, string command)
    {
        if (command.Split(' ') is ["observe-session", var id, var status] && Guid.TryParseExact(id, "D", out var instance))
        {
            var label = status switch
            {
                "connected" => "Connected",
                "feed" => "Event feed unavailable",
                "faulted" => "Worker faulted",
                "faulted-details" => "Worker faulted · worker process exited with code ",
                "disconnected" => "Disconnected",
                _ => throw new InvalidOperationException("Unknown session observation in the native fixture."),
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await RemoteControlWorkflowTests.FindAsync(window, (TextBlock text) =>
                text.Text?.Contains($"{instance:D} · {label}", StringComparison.Ordinal) == true, deadline.Token).ConfigureAwait(true);
            return;
        }

        switch (command)
        {
            case "focus":
                await WorkbenchRemoteControl.ClickAsync(window, "workbench.view.focus.toolbar").ConfigureAwait(true);
                break;
            case "start-debugging":
            case "reattach-emulator":
                await InvokeEmulatorCommandAsync(window, command == "reattach-emulator").ConfigureAwait(true);
                break;
            case "float-registers":
                var dock = window.GetVisualDescendants().OfType<DockControl>().Single();
                var registers = FindPane(dock.Layout as IDock, "registers")
                    ?? throw new InvalidOperationException("The initial layout has no docked Registers pane.");
                dock.Factory!.FloatDockable(registers);
                await VerifyFloatAsync(window).ConfigureAwait(true);
                break;
            case "verify-float":
                await VerifyFloatAsync(window).ConfigureAwait(true);
                break;
            default:
                throw new InvalidOperationException($"Unknown native fixture command {command}.");
        }
    }

    private static async Task InvokeEmulatorCommandAsync(Window window, bool reattach)
    {
        var view = (WorkbenchViewModel)window.DataContext!;
        var command = reattach ? view.ReattachEmulatorCommand : view.StartDebuggingCommand;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!command.CanExecute(null))
            await Task.Delay(25, deadline.Token).ConfigureAwait(true);

        var automationId = reattach ? "project.debug.reattach.toolbar" : "project.debug.start.toolbar";
        await WorkbenchRemoteControl.ClickAsync(window, automationId).ConfigureAwait(true);
        var pending = command.ExecutionTask ?? throw new InvalidOperationException("The emulator button did not dispatch.");
        await pending.WaitAsync(deadline.Token).ConfigureAwait(true);
        if (view.LastResult is not { Code: "ok" })
            throw new InvalidOperationException($"The emulator button did not succeed: {view.LastResult?.Summary}");
    }

    private static async Task VerifyFloatAsync(Window window)
    {
        var root = (IRootDock)window.GetVisualDescendants().OfType<DockControl>().Single().Layout!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!HasFloatingRegisters(window, root))
            await Task.Delay(25, deadline.Token).ConfigureAwait(true);
    }

    private static bool HasFloatingRegisters(Window main, IRootDock root)
    {
        var floating = root.Windows?.SingleOrDefault(item => FindPane(item.Layout, "registers") is not null)?.Host as Window;
        return floating is { IsVisible: true } && floating.TryGetPlatformHandle() is { } floatingHandle &&
            main.TryGetPlatformHandle() is { } mainHandle && floatingHandle.Handle != mainHandle.Handle;
    }

    private static IDockable? FindPane(IDock? dock, string id)
    {
        foreach (var item in dock?.VisibleDockables ?? [])
        {
            if (string.Equals(item.Id, id, StringComparison.Ordinal))
                return item;
            if (item is IDock nested && FindPane(nested, id) is { } found)
                return found;
        }
        return null;
    }
}
