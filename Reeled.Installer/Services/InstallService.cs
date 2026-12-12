using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Reeled.Installer.Services;

public record InstallProgress(double Percentage, string StatusText, string? DetailLeft = null, string? DetailRight = null);

public class InstallService
{
    public const string DefaultPayloadUrl = "https://github.com/k25jura/Reeled/releases/latest/download/payload.zip";

    private readonly SystemIntegrationService _systemIntegration = new();
    private static readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    static InstallService()
    {
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("ReeledSetup/1.0 (Windows NT; x64)");
    }

    public string DefaultInstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Reeled");

    /// <summary>
    /// Uninstall deletes the install directory recursively, so never install straight into a folder that
    /// already holds unrelated files (e.g. a typed "C:\Games"): use a "Reeled" subfolder instead.
    /// </summary>
    public static string ResolveInstallDirectory(string requested)
    {
        try
        {
            string full = Path.GetFullPath(requested.Trim());
            bool isExistingReeledInstall = File.Exists(Path.Combine(full, "Reeled.exe"));
            bool isNamedReeled = string.Equals(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar)), "Reeled", StringComparison.OrdinalIgnoreCase);
            bool hasOtherContent = Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any();
            bool isDriveRoot = string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase);

            if (isDriveRoot || (hasOtherContent && !isExistingReeledInstall && !isNamedReeled))
            {
                return Path.Combine(full, "Reeled");
            }
            return full;
        }
        catch
        {
            return requested;
        }
    }

    public long GetDriveFreeSpaceBytes(string path)
    {
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(path)) ?? "C:\\";
            var drive = new DriveInfo(root);
            return drive.AvailableFreeSpace;
        }
        catch
        {
            return 10L * 1024 * 1024 * 1024; // Fallback 10GB
        }
    }

    public async Task InstallAsync(
        string destinationDir,
        bool createDesktopShortcut,
        bool createStartMenuShortcut,
        bool registerVideoPlayer,
        IProgress<InstallProgress> progress,
        CancellationToken cancellationToken = default)
    {
        var loc = LocalizationService.Instance;
        string? tempDownloadedFile = null;

        try
        {
            progress.Report(new InstallProgress(0, loc["Installing_Status_Preparing"]));

            // Terminate any running Reeled processes so files are not locked during extraction
            foreach (var proc in Process.GetProcessesByName("Reeled"))
            {
                try
                {
                    proc.Kill();
                    proc.WaitForExit(2000);
                }
                catch { }
            }

            Directory.CreateDirectory(destinationDir);

            // 1. Check if payload exists locally first
            string? localPayloadPath = GetLocalPayloadPath();
            Stream? payloadStream = null;
            bool isLocalPayload = !string.IsNullOrEmpty(localPayloadPath) && File.Exists(localPayloadPath);

            if (isLocalPayload)
            {
                progress.Report(new InstallProgress(5, loc["Installing_Status_Extracting"]));
                payloadStream = File.OpenRead(localPayloadPath!);
            }
            else
            {
                // 2. Download from GitHub Releases
                progress.Report(new InstallProgress(2, loc["Installing_Status_Connecting"]));

                tempDownloadedFile = Path.Combine(Path.GetTempPath(), $"Reeled_payload_{Guid.NewGuid():N}.zip");
                await DownloadPayloadAsync(DefaultPayloadUrl, tempDownloadedFile, progress, loc, cancellationToken);

                payloadStream = File.OpenRead(tempDownloadedFile);
            }

            using (payloadStream)
            {
                using var archive = new ZipArchive(payloadStream, ZipArchiveMode.Read);
                int totalEntries = archive.Entries.Count;
                int current = 0;
                long totalBytesExtracted = 0;

                double startPct = isLocalPayload ? 5.0 : 50.0;
                double spanPct = isLocalPayload ? 83.0 : 38.0;

                string destinationRoot = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Reject entries that would escape the install folder ("..\" or rooted paths)
                    string fullPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName));
                    if (!fullPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Blocked unsafe path in installation package: {entry.FullName}");
                    }

                    // Handle directory entries
                    if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\") || string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(fullPath);
                        current++;
                        continue;
                    }

                    string? parent = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    entry.ExtractToFile(fullPath, overwrite: true);
                    totalBytesExtracted += entry.Length;
                    current++;

                    double pct = startPct + ((double)current / totalEntries * spanPct);
                    progress.Report(new InstallProgress(pct, loc["Installing_Status_ExtractingLabel"], $"{current} / {totalEntries}"));
                }

                // Copy installer as both Uninstall.exe and ReeledSetup.exe for redundancy
                progress.Report(new InstallProgress(90, loc["Installing_Status_Shortcuts"]));
                string currentExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
                string uninstallTarget = Path.Combine(destinationDir, "Uninstall.exe");
                string setupTarget = Path.Combine(destinationDir, "ReeledSetup.exe");
                if (!string.IsNullOrEmpty(currentExe) && File.Exists(currentExe))
                {
                    try
                    {
                        if (!File.Exists(uninstallTarget))
                        {
                            File.Copy(currentExe, uninstallTarget, overwrite: true);
                        }
                        if (!File.Exists(setupTarget))
                        {
                            File.Copy(currentExe, setupTarget, overwrite: true);
                        }
                    }
                    catch { }
                }

                // Create Shortcuts
                string targetAppExe = Path.Combine(destinationDir, "Reeled.exe");
                _systemIntegration.CreateShortcuts(targetAppExe, createDesktopShortcut, createStartMenuShortcut);

                // Windows Capabilities & Context Menu Registration
                progress.Report(new InstallProgress(95, loc["Installing_Status_Registering"]));
                _systemIntegration.RegisterWindowsIntegration(destinationDir, registerVideoPlayer);

                // Add/Remove Programs Registration
                _systemIntegration.RegisterUninstaller(destinationDir, totalBytesExtracted);

                progress.Report(new InstallProgress(100, loc["Installing_Status_Finishing"]));
            }
        }
        finally
        {
            // Clean up temporary downloaded payload
            if (!string.IsNullOrEmpty(tempDownloadedFile) && File.Exists(tempDownloadedFile))
            {
                try { File.Delete(tempDownloadedFile); } catch { }
            }
        }
    }

    private async Task DownloadPayloadAsync(
        string url,
        string destinationFilePath,
        IProgress<InstallProgress> progress,
        LocalizationService loc,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new FileNotFoundException(
                loc["Installing_Status_DownloadNotFound"] ?? 
                "Installation package not found on GitHub (404). Please place payload.zip in the same folder as ReeledSetup.exe or ensure the GitHub Release is published.");
        }
        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength;
        double totalMb = (totalBytes ?? (148L * 1024 * 1024)) / (1024.0 * 1024.0);

        await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var fileStream = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

        byte[] buffer = new byte[81920];
        long totalRead = 0;
        int bytesRead;

        var stopwatch = Stopwatch.StartNew();
        long lastSpeedCalcTicks = 0;
        long lastSpeedBytes = 0;
        double currentSpeedMbSec = 0;

        while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
        {
            await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);
            totalRead += bytesRead;

            long elapsedTicks = stopwatch.ElapsedMilliseconds;
            if (elapsedTicks - lastSpeedCalcTicks > 400)
            {
                double seconds = (elapsedTicks - lastSpeedCalcTicks) / 1000.0;
                if (seconds > 0)
                {
                    currentSpeedMbSec = ((totalRead - lastSpeedBytes) / (1024.0 * 1024.0)) / seconds;
                }
                lastSpeedCalcTicks = elapsedTicks;
                lastSpeedBytes = totalRead;
            }

            double downloadedMb = totalRead / (1024.0 * 1024.0);
            double downloadFraction = totalBytes.HasValue && totalBytes.Value > 0
                ? (double)totalRead / totalBytes.Value
                : Math.Min(downloadedMb / 150.0, 0.95);

            // Download spans 2% to 50%
            double pct = 2.0 + (downloadFraction * 48.0);
            string sizeText = loc.Format("Installing_Metric_Size", downloadedMb, totalMb);
            string speedText = loc.Format("Installing_Metric_Speed", currentSpeedMbSec);
            progress.Report(new InstallProgress(pct, loc["Installing_Status_DownloadingLabel"], sizeText, speedText));
        }
    }

    private string? GetLocalPayloadPath()
    {
        // 1. Check directory where current executable is located (Environment.ProcessPath)
        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath))
        {
            string? exeDir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrEmpty(exeDir))
            {
                string p = Path.Combine(exeDir, "payload.zip");
                if (File.Exists(p)) return p;

                string parentPayload = Path.Combine(exeDir, "..", "payload.zip");
                if (File.Exists(parentPayload)) return parentPayload;
            }
        }

        // 2. Base directory of AppDomain
        string b1 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "payload.zip");
        if (File.Exists(b1)) return b1;

        // 3. Current working directory
        string b2 = Path.Combine(Environment.CurrentDirectory, "payload.zip");
        if (File.Exists(b2)) return b2;

        // 4. Resources subfolder
        string resPayload = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "payload.zip");
        if (File.Exists(resPayload)) return resPayload;

        // 5. Parent artifacts folder (for dev / local builds)
        string devPayload = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "artifacts", "payload.zip");
        if (File.Exists(devPayload)) return devPayload;

        return null;
    }

    public async Task UninstallAsync(string installDir, bool wipeUserData, IProgress<InstallProgress> progress)
    {
        await Task.Run(() =>
        {
            var loc = LocalizationService.Instance;
            progress.Report(new InstallProgress(5, loc["Uninstall_Status_Preparing"]));

            // Terminate any running Reeled processes first
            foreach (var proc in Process.GetProcessesByName("Reeled"))
            {
                try
                {
                    proc.Kill();
                    proc.WaitForExit(2000);
                }
                catch { }
            }

            // 1. Remove Shortcuts
            progress.Report(new InstallProgress(25, loc["Uninstall_Status_Shortcuts"]));
            _systemIntegration.RemoveShortcuts();

            // 2. Remove Registry entries
            progress.Report(new InstallProgress(45, loc["Uninstall_Status_Registry"]));
            _systemIntegration.RemoveWindowsIntegration();

            // 3. Remove App Data if requested
            if (wipeUserData)
            {
                progress.Report(new InstallProgress(60, loc["Uninstall_Status_Removing"]));
                try
                {
                    string localAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Reeled");
                    if (Directory.Exists(localAppData))
                    {
                        Directory.Delete(localAppData, recursive: true);
                    }
                }
                catch { }
            }

            // 4. Remove Files in installDir (since uninstaller is staged in %TEMP%, installDir can be completely purged)
            progress.Report(new InstallProgress(75, loc["Uninstall_Status_Removing"]));
            try
            {
                if (Directory.Exists(installDir))
                {
                    try
                    {
                        Directory.Delete(installDir, recursive: true);
                    }
                    catch
                    {
                        // Fallback file by file if any handle is briefly lingering
                        foreach (var file in Directory.GetFiles(installDir, "*", SearchOption.AllDirectories))
                        {
                            try { File.Delete(file); } catch { }
                        }
                        foreach (var dir in Directory.GetDirectories(installDir, "*", SearchOption.AllDirectories))
                        {
                            try { Directory.Delete(dir, recursive: true); } catch { }
                        }
                    }
                }
            }
            catch { }

            // 5. Schedule self-deletion via cmd
            progress.Report(new InstallProgress(100, loc["Uninstall_Status_Done"]));

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    // Retry for ~30s: the launcher Uninstall.exe in the install folder keeps a lock until
                    // the uninstall window closes and it exits
                    Arguments = $"/c for /L %i in (1,1,30) do (rmdir /s /q \"{installDir}\" 2>nul & if exist \"{installDir}\" (timeout /t 1 /nobreak >nul) else (exit /b 0))",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                Process.Start(psi);
            }
            catch { }
        });
    }
}
