using System;
using System.IO;
using Microsoft.UI.Xaml;

namespace InkFlow.App;

public partial class App : Application
{
    private static readonly object LogLock = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StitchInk",
        "startup.log");

    private Window? _window;

    public App()
    {
        RegisterDiagnostics();
        LogDiagnostic("App constructor starting.");
        InitializeComponent();
        LogDiagnostic("App InitializeComponent completed.");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        LogDiagnostic("OnLaunched invoked.");
        _window = new MainWindow();
        _window.Activate();
        LogDiagnostic("MainWindow activated.");
    }

    private void RegisterDiagnostics()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogDiagnostic($"AppDomain.UnhandledException (IsTerminating={e.IsTerminating}): {e.ExceptionObject}");

        UnhandledException += (_, e) =>
            LogDiagnostic($"Application.UnhandledException: {e.Message}\n{e.Exception}");
    }

    internal static void LogDiagnostic(string message)
    {
        try
        {
            lock (LogLock)
            {
                var directory = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
        }
    }
}
