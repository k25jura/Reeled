using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Reeled;

/// <summary>
/// Starts the app, or with <c>--mcp</c> the small bridge an AI agent's program runs to reach the open app.
/// The bridge is the same file so the installer, the updater and code signing need to know nothing about it.
/// </summary>
public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains(Services.Agents.AgentBridge.Argument, StringComparer.OrdinalIgnoreCase))
        {
            Task.Run(() => Services.Agents.AgentBridge.RunAsync()).GetAwaiter().GetResult();
            return;
        }
        StartApp();
    }

    // Kept apart so the bridge never loads the UI framework
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartApp()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
    }
}
