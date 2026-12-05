using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using InkStone.App.Models;
using InkStone.App.Native;

namespace InkStone.App;

public partial class App : Application
{
    public const string RunningInstanceMutexName = @"Local\InkStone.App.Running";

    public static MainWindow? MainWindowInstance { get; private set; }
    public static StudioViewModel? SharedViewModel { get; private set; }

    private Mutex? _runningMutex;

    public App()
    {
        InitializeComponent();
        TryAcquireRunningMutex();

        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        bool demoStrokes = Environment.GetCommandLineArgs()
            .Any(a => string.Equals(a, "--demo-strokes", StringComparison.OrdinalIgnoreCase));

        SharedViewModel = new StudioViewModel();
        MainWindowInstance = new MainWindow(SharedViewModel, runDemoStrokes: demoStrokes);
        MainWindowInstance.Closed += (_, _) => ReleaseRunningMutex();
        MainWindowInstance.Activate();
    }

    private void TryAcquireRunningMutex()
    {
        try
        {
            _runningMutex = new Mutex(initiallyOwned: false, name: RunningInstanceMutexName);
        }
        catch
        {
            // Non-fatal: installer AppMutex detection falls back to Restart Manager.
        }
    }

    private void ReleaseRunningMutex()
    {
        var mutex = Interlocked.Exchange(ref _runningMutex, null);
        mutex?.Dispose();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        // Keep crash diagnostics durable in Release builds while avoiding silent swallowing on fatal errors.
        System.Diagnostics.Debug.WriteLine($"[InkStone] Unhandled UI exception: {e.Exception ?? (object?)e.Message}");
        CrashDiagnostics.WriteCrashLog(
            source: "Application.UnhandledException",
            exception: e.Exception,
            message: e.Message,
            isTerminating: true,
            nativeLastError: TryReadNativeLastError(),
            appVersion: GetAppVersion());
    }

    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception;
        string? message = exception == null ? e.ExceptionObject?.ToString() : null;
        System.Diagnostics.Debug.WriteLine($"[InkStone] Unhandled AppDomain exception: {e.ExceptionObject}");
        CrashDiagnostics.WriteCrashLog(
            source: "AppDomain.UnhandledException",
            exception: exception,
            message: message,
            isTerminating: e.IsTerminating,
            nativeLastError: TryReadNativeLastError(),
            appVersion: GetAppVersion());
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        System.Diagnostics.Debug.WriteLine($"[InkStone] Unobserved task exception: {e.Exception}");
        CrashDiagnostics.WriteCrashLog(
            source: "TaskScheduler.UnobservedTaskException",
            exception: e.Exception,
            message: e.Exception?.Message,
            isTerminating: false,
            nativeLastError: TryReadNativeLastError(),
            appVersion: GetAppVersion());
        e.SetObserved();
    }

    private static string GetAppVersion()
    {
        var assembly = typeof(App).Assembly;
        string? infoVersion = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            return infoVersion.Split('+', 2)[0].Trim();
        }
        return assembly.GetName().Version?.ToString(3) ?? "unknown";
    }

    private static string? TryReadNativeLastError()
    {
        try
        {
            if (SharedViewModel?.Session.IsNativeLoaded == true)
            {
                return InkStoneNative.GetLastError();
            }
        }
        catch
        {
            // Native DLL may be unloaded or unavailable during startup/teardown crashes.
        }
        return null;
    }
}
