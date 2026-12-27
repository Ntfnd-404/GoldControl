using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WpfApplication = System.Windows.Application;

namespace GoldControl.App;

public partial class App : WpfApplication
{
    private const string MutexName = @"Local\GoldControl_SingleInstance_Mutex";
    private const string ActivationEventName = @"Local\GoldControl_SingleInstance_Activate";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activationEvent;
    private CancellationTokenSource? _activationCancellation;
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEventName);
        _instanceMutex = new Mutex(initiallyOwned: true, name: MutexName, createdNew: out _ownsMutex);

        if (!_ownsMutex)
        {
            try { _activationEvent.Set(); } catch { }
            Shutdown();
            return;
        }

        ThemeManager.Initialize();
        var activationCancellation = new CancellationTokenSource();
        _activationCancellation = activationCancellation;
        _ = Task.Run(() => ListenForActivation(activationCancellation.Token));

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private void ListenForActivation(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (_activationEvent?.WaitOne(300) == true)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (this.MainWindow is global::GoldControl.App.MainWindow mainWindow)
                            mainWindow.RestoreFromExternalLaunch();
                    }));
                }
            }
            catch (ObjectDisposedException) { return; }
            catch { Thread.Sleep(300); }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activationCancellation?.Cancel();
        _activationEvent?.Dispose();
        _activationCancellation?.Dispose();
        ThemeManager.Shutdown();

        if (_ownsMutex)
        {
            try { _instanceMutex?.ReleaseMutex(); }
            catch { }
        }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
