using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Reeled.Helpers;
using Reeled.Services;
using Reeled.ViewModels;

namespace Reeled;

public partial class App : Application
{
    public static Window Window { get; private set; } = null!;
    public static Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; private set; } = null!;
    public static nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(Window);
    public static IServiceProvider Services { get; private set; } = null!;

    public static T GetService<T>() where T : class =>
        Services.GetRequiredService<T>();

    public App()
    {
        InitializeComponent();

        UnhandledException += (sender, args) =>
        {
            Helpers.CursorHelper.RestoreGlobalCursor(force: true);
            Helpers.Log.Error("UnhandledException", $"{args.Message}\n{args.Exception}");
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
        {
            Helpers.CursorHelper.Shutdown();
            Helpers.Log.Error("AppDomain Unhandled", args.ExceptionObject?.ToString() ?? "unknown");
        };

        AppDomain.CurrentDomain.ProcessExit += (sender, args) =>
        {
            Helpers.CursorHelper.Shutdown();
            try { SingleInstanceService.Stop(); } catch { }
        };

        Services = ConfigureServices();
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        // Core Services
        services.AddSingleton<ILocalStorageService, LocalStorageService>();
        services.AddSingleton<IClipMetadataCacheService, ClipMetadataCacheService>();
        services.AddSingleton<IThumbnailService, ThumbnailService>();
        services.AddSingleton<IClipMetadataService, ClipMetadataService>();
        services.AddSingleton<IClipIndexerService, ClipIndexerService>();
        services.AddSingleton<IFileOperationService, FileOperationService>();
        services.AddSingleton<ILibVlcPlaybackService, LibVlcPlaybackService>();
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<ILocalizationService, LocalizationService>();
        services.AddSingleton<IUpdateService, UpdateService>();
        services.AddSingleton<Services.Sharing.ShareService>();
        services.AddSingleton<BackgroundMediaService>();

        // ViewModels
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<PlayerViewModel>();
        services.AddSingleton<SettingsViewModel>();

        return services.BuildServiceProvider();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var launchFiles = ParseFileArguments(args);
        DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (!SingleInstanceService.TryRegisterSingleInstance(launchFiles))
        {
            // Another instance is already running and was notified via IPC
            Environment.Exit(0);
            return;
        }

        // Repairs cursors a previous run left blank (it may have been killed while the cursor was hidden)
        Helpers.CursorHelper.RestoreGlobalCursor(force: true);
        // Before any UI exists, so every control is created with the chosen accent
        Helpers.Accent.ApplyFromSettings();
        Window = new MainWindow();
        var storage = GetService<ILocalStorageService>();
        var loc = GetService<ILocalizationService>();
        loc.SetLanguage(storage.CurrentSettings.Language ?? "System");
        ApplyTheme(storage.CurrentSettings.AppTheme);
        WindowReveal.ActivateWhenDrawn(Window);
        _ = System.Threading.Tasks.Task.Run(ProjectFileRegistration.Ensure);
        Services.GetRequiredService<ILocalStorageService>().CurrentSettings.Agents ??= new();
        Reeled.Services.Agents.AgentServer.Apply();

        if (launchFiles.Count > 0) await OpenFilesAsync(launchFiles);

        try
        {
            GetService<SettingsViewModel>().StartUpdateMonitoring(DispatcherQueue);
        }
        catch (Exception ex)
        {
            Helpers.Log.Error("UpdateMonitoring", ex);
        }
    }

    internal static bool CanOpenFile(string path) => File.Exists(path) &&
        (EditorLauncher.IsProjectFilePath(path) || NavigationService.IsVideoFilePath(path));

    internal static async System.Threading.Tasks.Task OpenFilesAsync(IReadOnlyList<string> files)
    {
        var videos = files.Where(NavigationService.IsVideoFilePath).ToArray();
        if (videos.Length > 0) await GetService<INavigationService>().OpenVideoFilesAsync(videos);
        foreach (var project in files.Where(EditorLauncher.IsProjectFilePath).Distinct(StringComparer.OrdinalIgnoreCase))
            EditorLauncher.Open(projectPath: project);
    }

    private static List<string> ParseFileArguments(LaunchActivatedEventArgs args)
    {
        var result = new List<string>();
        try
        {
            var cmdArgs = Environment.GetCommandLineArgs();
            if (cmdArgs.Length > 1)
            {
                foreach (var arg in cmdArgs.Skip(1))
                {
                    var clean = arg.Trim('"', '\'', ' ');
                    if (CanOpenFile(clean))
                    {
                        result.Add(clean);
                    }
                }
            }
        }
        catch { }

        if (result.Count == 0 && !string.IsNullOrWhiteSpace(args.Arguments))
        {
            try
            {
                var clean = args.Arguments.Trim('"', '\'', ' ');
                if (CanOpenFile(clean))
                {
                    result.Add(clean);
                }
            }
            catch { }
        }

        return result;
    }

    public static bool IsWindowsInLightTheme()
    {
        try
        {
            var uiSettings = new Windows.UI.ViewManagement.UISettings();
            var bg = uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
            return (bg.R + bg.G + bg.B) > 384;
        }
        catch { }

        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
            {
                return val != 0;
            }
        }
        catch { }

        return false;
    }

    public static ElementTheme CurrentTheme { get; private set; } = ElementTheme.Dark;

    public static void ApplyTheme(string themeSetting)
    {
        if (Window?.Content is FrameworkElement root)
        {
            ElementTheme targetTheme = themeSetting switch
            {
                "Dark" => ElementTheme.Dark,
                "Light" => ElementTheme.Light,
                _ => IsWindowsInLightTheme() ? ElementTheme.Light : ElementTheme.Dark
            };

            CurrentTheme = targetTheme;
            root.RequestedTheme = targetTheme;

            if (Window is MainWindow mainWindow)
            {
                mainWindow.ContentRoot.RequestedTheme = targetTheme;
                mainWindow.NavigationFrame.RequestedTheme = targetTheme;
                if (mainWindow.NavigationFrame.Content is FrameworkElement page)
                {
                    page.RequestedTheme = targetTheme;
                    if (page is Views.SettingsPage settingsPage)
                    {
                        settingsPage.ApplyThemeVisuals(targetTheme);
                    }
                    if (page is Views.HomePage homePage)
                    {
                        homePage.ApplyThemeVisuals(targetTheme);
                    }
                }

                if (mainWindow.IsPlayerVisible)
                {
                    mainWindow.UpdateTitleBarTheme(ElementTheme.Dark);
                }
                else
                {
                    mainWindow.UpdateTitleBarTheme(targetTheme);
                }
            }
        }
    }
}
