using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Reeled.Helpers;
using Reeled.Models;

namespace Reeled.Services.Agents;

/// <summary>A problem the agent should read and can act on.</summary>
internal sealed class AgentException(string message) : Exception(message);

/// <summary>
/// The app's end of the agent pipe. It only exists while agents are allowed in Settings; only programs running
/// as the same Windows user can connect. Permissions are checked here for every call, whatever the bridge says.
/// </summary>
internal static class AgentServer
{
    private static readonly Lock Gate = new();
    private static CancellationTokenSource? _running;

    /// <summary>A question was turned off from the question itself, so an open Settings page has to catch up. UI thread.</summary>
    internal static event Action? PreferencesChanged;
    internal static void NotifyPreferencesChanged() => PreferencesChanged?.Invoke();

    private static AgentPreferences Prefs => App.GetService<ILocalStorageService>().CurrentSettings.Agents;

    /// <summary>Starts or stops listening to match the setting. Stopping also ends calls in progress.</summary>
    public static void Apply()
    {
        lock (Gate)
        {
            if (!Prefs.Enabled) { StopCore(); return; }
            if (_running != null) return;
            _running = new CancellationTokenSource();
            var token = _running.Token;
            _ = Task.Run(() => ListenAsync(token));
        }
    }

    public static void Stop()
    {
        lock (Gate) StopCore();
    }

    private static void StopCore()
    {
        var running = _running;
        _running = null;
        running?.Cancel();
    }

    private static async Task ListenAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(SingleInstanceService.AgentPipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => ServeAsync(connected, token), CancellationToken.None);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error("AgentServer.Listen", ex);
                try { await Task.Delay(1000, token); } catch (OperationCanceledException) { }
            }
            finally
            {
                if (pipe != null) await pipe.DisposeAsync();
            }
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stopped)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(stopped);
        try
        {
            await using (pipe)
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                string? line = await reader.ReadLineAsync(ended.Token);
                if (line == null) return;
                var call = JsonSerializer.Deserialize<AgentCall>(line);
                if (call == null) return;

                // The bridge sends nothing more, so a finished read means it hung up: the call was cancelled
                _ = reader.ReadAsync(new char[1], ended.Token).AsTask().ContinueWith(_ =>
                {
                    try { ended.Cancel(); } catch (ObjectDisposedException) { }
                }, TaskScheduler.Default);

                var reply = await AnswerAsync(call, ended.Token);
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply) + "\n"), ended.Token);
                pipe.WaitForPipeDrain(); // closing right away could cut the answer off
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
        catch (Exception ex) { Log.Error("AgentServer.Serve", ex); }
    }

    private static async Task<AgentReply> AnswerAsync(AgentCall call, CancellationToken token)
    {
        string client = CleanName(call.Client);
        AgentReply reply;
        string outcome;
        try
        {
            var tool = AgentCatalog.Find(call.Tool) ?? throw new AgentException($"Unknown tool: {call.Tool}");
            string text = await OnUiAsync(() =>
            {
                Require(tool.Permission);
                return new AgentTools(client, token).RunAsync(tool, call.Arguments);
            });
            reply = new(true, text);
            outcome = "ok";
        }
        catch (AgentException ex) { reply = new(false, ex.Message); outcome = ex.Message; }
        catch (OperationCanceledException) { reply = new(false, "The call was cancelled."); outcome = "cancelled"; }
        catch (Exception ex)
        {
            Log.Error($"AgentServer.{call.Tool}", ex);
            reply = new(false, "Reeled ran into an error: " + ex.Message);
            outcome = "error: " + ex.Message;
        }
        AgentLog.Add(client, call.Tool, outcome);
        return reply;
    }

    /// <summary>Checked before a call and again after the user confirmed it, since the switches can change meanwhile.</summary>
    internal static void Require(AgentPermission permission)
    {
        if (!Prefs.Enabled) throw new AgentException("The user has turned off agents in Reeled.");
        if (!Prefs.Allows(permission))
            throw new AgentException($"The user hasn't allowed this. It is the \"{SwitchName(permission)}\" switch under AI agents in Reeled's settings.");
    }

    internal static string SwitchName(AgentPermission permission) =>
        App.GetService<ILocalizationService>()["Agents_Allow" + permission];

    /// <summary>The program's own claim about its name: shown to the user, so short and on one line.</summary>
    private static string CleanName(string? name)
    {
        string clean = new string((name ?? string.Empty).Where(c => !char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format).ToArray()).Trim();
        return clean.Length == 0 ? string.Empty : clean.Length > 40 ? clean[..40] + "…" : clean;
    }

    private static Task<string> OnUiAsync(Func<Task<string>> work)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool queued = App.DispatcherQueue.TryEnqueue(async () =>
        {
            try { done.TrySetResult(await work()); }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        if (!queued) done.TrySetException(new AgentException("Reeled is closing."));
        return done.Task;
    }
}

/// <summary>What agents did, for "View details" in Settings. A plain text file that never grows past two small parts.</summary>
internal static class AgentLog
{
    private static readonly string FilePath = Path.Combine(Log.LogDirectory, "agents.log");
    private static readonly Lock Gate = new();

    public static void Add(string client, string tool, string outcome)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Log.LogDirectory);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 256 * 1024) File.Move(FilePath, FilePath + ".old", overwrite: true);
                string line = outcome.ReplaceLineEndings(" ");
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {(client.Length > 0 ? client : "?")}  {tool}  {(line.Length > 200 ? line[..200] + "…" : line)}{Environment.NewLine}");
            }
        }
        catch (Exception ex) { Log.Error("AgentLog", ex); }
    }

    /// <summary>The latest entries, newest first.</summary>
    public static Task<IReadOnlyList<string>> ReadAsync(int count) => Task.Run<IReadOnlyList<string>>(() =>
    {
        try
        {
            lock (Gate) return File.Exists(FilePath) ? File.ReadLines(FilePath).TakeLast(count).Reverse().ToList() : [];
        }
        catch (Exception ex)
        {
            Log.Error("AgentLog.Read", ex);
            return [];
        }
    });
}
