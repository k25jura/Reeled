using System.Diagnostics;
using System.Globalization;

namespace Reeled.Services.Editing;

internal static class MediaProcess
{
    public static string Number(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

    public static async Task RunAsync(string executable, IEnumerable<string> args,
        Func<Stream, Task> consume, CancellationToken ct, string? workingDirectory = null)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (workingDirectory != null) info.WorkingDirectory = workingDirectory;
        foreach (var arg in args) info.ArgumentList.Add(arg);
        // Start external processes off the UI thread so spawning ffmpeg/ffprobe never freezes the window
        using var process = await Task.Run(() => Process.Start(info), ct).ConfigureAwait(false)
            ?? throw new IOException($"Could not start {executable}.");
        void Stop()
        {
            // FFmpeg and ffprobe run directly. Walking the Windows process tree can
            // throw an aggregate error into the UI's cancellation callback.
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        using var registration = ct.Register(Stop);
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await consume(process.StandardOutput.BaseStream).ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var detail = (await errors.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0)
                throw new InvalidDataException(detail.Length == 0 ? $"{Path.GetFileName(executable)} exited with code {process.ExitCode}." : detail);
        }
        finally
        {
            if (!process.HasExited) Stop();
            await process.WaitForExitAsync().ConfigureAwait(false);
            await errors.ConfigureAwait(false);
        }
    }

    public static async Task<byte[]> CaptureAsync(string executable, IEnumerable<string> args, CancellationToken ct,
        string? workingDirectory = null)
    {
        using var data = new MemoryStream();
        await RunAsync(executable, args, stream => stream.CopyToAsync(data, ct), ct, workingDirectory).ConfigureAwait(false);
        return data.ToArray();
    }
}
