using System.Threading;
using System.Windows;

namespace Erebor;

/// <summary>
/// One running Erebor per user: a second launch (desktop shortcut, startup) only brings the first one forward.
/// "--baslangic" (Windows startup) starts with just the mini tile; opening a .kdbx path runs a separate instance.
/// </summary>
public partial class App : Application
{
    private const string MutexName = @"Local\Erebor.Tek";
    private const string ShowEventName = @"Local\Erebor.Goster";
    private Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var startup = e.Args.Any(a => a.Equals("--baslangic", StringComparison.OrdinalIgnoreCase));
        var explicitFile = e.Args.Any(a => a.EndsWith(".kdbx", StringComparison.OrdinalIgnoreCase));

        if (!explicitFile)
        {
            _mutex = new Mutex(true, MutexName, out var first);
            if (!first)
            {
                if (!startup && EventWaitHandle.TryOpenExisting(ShowEventName, out var ev)) ev.Set();
                Shutdown();
                return;
            }
        }

        var main = new MainWindow(showMini: !explicitFile);
        MainWindow = main;
        if (!explicitFile) ListenForShow(main);
        if (!startup) main.ShowMain();
    }

    private static void ListenForShow(MainWindow main)
    {
        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        new Thread(() =>
        {
            while (ev.WaitOne()) main.Dispatcher.BeginInvoke(main.ShowMain);
        }) { IsBackground = true, Name = "Erebor.Goster" }.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mutex?.ReleaseMutex(); } catch { /* not owned */ }
        base.OnExit(e);
    }
}
