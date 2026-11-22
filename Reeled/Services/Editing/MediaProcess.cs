using System.Diagnostics;
using System.Globalization;

namespace Reeled.Services.Editing;

internal static class MediaProcess
{
    public static string Number(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

    public static async Task RunAsync(string executable, IEnumerable<string> args,
        Func<Stream, Task> consume, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException($"Could not start {executable}.");
        void Stop()
        {
            try { process.Kill(entireProcessTree: true); }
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

    public static async Task<byte[]> CaptureAsync(string executable, IEnumerable<string> args, CancellationToken ct)
    {
        using var data = new MemoryStream();
        await RunAsync(executable, args, stream => stream.CopyToAsync(data, ct), ct).ConfigureAwait(false);
        return data.ToArray();
    }
}
