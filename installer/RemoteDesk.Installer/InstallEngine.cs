using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace RemoteDesk.Installer;

public sealed record InstallProgress(int Percentage, string Message);

public sealed record InstallResult(bool Success, string Message, string? InstalledExecutablePath = null);

public sealed class InstallEngine
{
    private const string StartupRunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallRegistryBasePath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    public static bool IsSafeInstallDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        var root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(root) || string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var protectedDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };

        foreach (var dir in protectedDirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var normalizedProtected = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullPath, normalizedProtected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public async Task<InstallResult> InstallAsync(
        InstallOptions options,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!IsSafeInstallDirectory(options.InstallDirectory))
        {
            return new InstallResult(false, $"Direktori instalasi tidak aman atau tidak valid: {options.InstallDirectory}");
        }

        if (options.AllUsers && options.ModifySystemIntegration && !InstallOptions.IsProcessElevated())
        {
            return new InstallResult(false, "Instalasi untuk Semua Pengguna memerlukan hak Administrator.");
        }

        var installDir = Path.GetFullPath(options.InstallDirectory);
        var mainExePath = Path.Combine(installDir, InstallOptions.MainExecutableName);

        try
        {
            progress?.Report(new InstallProgress(8, "Memeriksa proses LDR yang sedang berjalan..."));
            StopRunningLdrProcesses(installDir);

            progress?.Report(new InstallProgress(18, $"Menyiapkan folder instalasi: {installDir}"));
            Directory.CreateDirectory(installDir);

            if (!string.IsNullOrWhiteSpace(options.ExternalPayloadPath))
            {
                progress?.Report(new InstallProgress(28, "Mengekstrak paket aplikasi LDR (Local Device Remote)..."));
                await using var payloadStream = File.OpenRead(options.ExternalPayloadPath);
                await ExtractZipSafelyAsync(payloadStream, installDir, progress, cancellationToken);
            }
            else
            {
                progress?.Report(new InstallProgress(35, "Memasang aplikasi tunggal LDR.exe..."));
                await CopySelfExecutableAsync(mainExePath, progress, cancellationToken);
            }

            if (!File.Exists(mainExePath))
            {
                return new InstallResult(false, $"File utama {InstallOptions.MainExecutableName} tidak ditemukan setelah proses pemasangan.");
            }

            // Clean up any legacy duplicate Uninstall-LDR.exe from older versions
            TryDeleteFile(Path.Combine(installDir, "Uninstall-LDR.exe"));

            if (options.ModifySystemIntegration)
            {
                progress?.Report(new InstallProgress(82, "Membuat pintasan (shortcut)..."));
                CreateShortcuts(options, mainExePath);

                progress?.Report(new InstallProgress(88, "Mendaftarkan aplikasi di Windows Apps & Features..."));
                RegisterUninstallEntry(options, installDir, mainExePath);
                ConfigureAutoStart(options.RunAtStartup, mainExePath);

                if (options.ConfigureFirewall && InstallOptions.IsProcessElevated())
                {
                    progress?.Report(new InstallProgress(94, "Mengonfigurasi Windows Defender Firewall (Domain & Private)..."));
                    await ConfigureFirewallRulesAsync(mainExePath, cancellationToken);
                }
            }

            progress?.Report(new InstallProgress(100, "Instalasi LDR (Local Device Remote) selesai."));
            return new InstallResult(true, $"Berhasil dipasang di {installDir}", mainExePath);
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(false, "Instalasi dibatalkan oleh pengguna.");
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"Gagal memasang aplikasi: {ex.Message}");
        }
    }

    public async Task<InstallResult> UninstallAsync(
        InstallOptions options,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!IsSafeInstallDirectory(options.InstallDirectory))
        {
            return new InstallResult(false, $"Direktori uninstall tidak valid atau dilindungi: {options.InstallDirectory}");
        }

        var installDir = Path.GetFullPath(options.InstallDirectory);

        try
        {
            progress?.Report(new InstallProgress(10, "Menghentikan proses LDR yang berjalan..."));
            StopRunningLdrProcesses(installDir);

            if (options.ModifySystemIntegration)
            {
                progress?.Report(new InstallProgress(25, "Menghapus pintasan Start Menu dan Desktop..."));
                RemoveShortcuts(options);

                progress?.Report(new InstallProgress(40, "Menghapus entri Startup dan Apps & Features..."));
                ConfigureAutoStart(false, string.Empty);
                RemoveUninstallEntry(options.AllUsers);

                if (InstallOptions.IsProcessElevated())
                {
                    progress?.Report(new InstallProgress(55, "Menghapus aturan Windows Defender Firewall LDR..."));
                    await RemoveFirewallRulesAsync(cancellationToken);
                }
            }

            progress?.Report(new InstallProgress(75, "Menghapus file aplikasi LDR..."));
            var currentProcessPath = Environment.ProcessPath;
            var selfInsideInstallDir = !string.IsNullOrWhiteSpace(currentProcessPath) &&
                                       Path.GetFullPath(currentProcessPath).StartsWith(
                                           installDir + Path.DirectorySeparatorChar,
                                           StringComparison.OrdinalIgnoreCase);

            if (Directory.Exists(installDir))
            {
                foreach (var file in Directory.GetFiles(installDir, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (selfInsideInstallDir &&
                        string.Equals(Path.GetFullPath(file), Path.GetFullPath(currentProcessPath!), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    TryDeleteFile(file);
                }

                if (!selfInsideInstallDir)
                {
                    try
                    {
                        Directory.Delete(installDir, recursive: true);
                    }
                    catch
                    {
                        // Ignore remaining locked files cleanly
                    }
                }
                else
                {
                    ScheduleSelfDirectoryCleanup(installDir);
                }
            }

            if (options.RemoveUserDataOnUninstall && options.ModifySystemIntegration)
            {
                progress?.Report(new InstallProgress(92, "Menghapus data lokal (%LOCALAPPDATA%\\LDR)..."));
                var userDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LDR");
                if (Directory.Exists(userDataDir))
                {
                    try
                    {
                        Directory.Delete(userDataDir, recursive: true);
                    }
                    catch
                    {
                        // Best-effort user data cleanup
                    }
                }
            }

            progress?.Report(new InstallProgress(100, "LDR (Local Device Remote) berhasil dihapus."));
            return new InstallResult(true, $"Berhasil menghapus instalasi dari {installDir}");
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(false, "Proses uninstall dibatalkan.");
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"Gagal menghapus instalasi: {ex.Message}");
        }
    }

    private static async Task CopySelfExecutableAsync(
        string destinationExePath,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            throw new InvalidOperationException("Tidak dapat menentukan lokasi executable installer saat ini.");
        }

        var sourceFull = Path.GetFullPath(currentExe);
        var destFull = Path.GetFullPath(destinationExePath);

        if (string.Equals(sourceFull, destFull, StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report(new InstallProgress(75, "LDR.exe sudah berada di direktori tujuan."));
            return;
        }

        const int bufferSize = 1024 * 1024;
        var buffer = new byte[bufferSize];

        await using var sourceStream = new FileStream(sourceFull, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
        await using var destStream = new FileStream(destFull, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);

        var totalBytes = Math.Max(1L, sourceStream.Length);
        long copiedBytes = 0;

        int bytesRead;
        while ((bytesRead = await sourceStream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await destStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
            copiedBytes += bytesRead;
            var pct = 35 + (int)Math.Round(copiedBytes * 42.0 / totalBytes);
            progress?.Report(new InstallProgress(pct, $"Menyalin LDR.exe ({copiedBytes / (1024 * 1024)} / {totalBytes / (1024 * 1024)} MB)..."));
        }
    }

    private static async Task ExtractZipSafelyAsync(
        Stream zipStream,
        string destinationDirectory,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var destRoot = Path.GetFullPath(destinationDirectory);
        if (!destRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            destRoot += Path.DirectorySeparatorChar;
        }

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false);
        var entries = archive.Entries;
        var total = Math.Max(1, entries.Count);
        var processed = 0;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var destPath = Path.GetFullPath(Path.Combine(destRoot, entry.FullName));
            if (!destPath.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Zip entry melampaui direktori tujuan: {entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destPath);
            }
            else
            {
                var parentDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                await using var entryStream = entry.Open();
                await using var outputStream = File.Create(destPath);
                await entryStream.CopyToAsync(outputStream, cancellationToken);
            }

            processed++;
            var pct = 28 + (int)Math.Round(processed * 50.0 / total);
            progress?.Report(new InstallProgress(pct, $"Mengekstrak {entry.Name}..."));
        }
    }

    private static void StopRunningLdrProcesses(string installDir)
    {
        try
        {
            var currentPid = Environment.ProcessId;
            var normalizedDir = Path.GetFullPath(installDir);
            foreach (var proc in Process.GetProcessesByName("LDR"))
            {
                try
                {
                    if (proc.Id == currentPid)
                    {
                        continue;
                    }

                    var procPath = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(procPath) &&
                        !Path.GetFullPath(procPath).StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    proc.CloseMainWindow();
                    if (!proc.WaitForExit(3000))
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(3000);
                    }
                }
                catch
                {
                    // Ignore process access errors
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore process enumeration errors
        }
    }

    private static void CreateShortcuts(InstallOptions options, string mainExePath)
    {
        var installDir = Path.GetDirectoryName(mainExePath) ?? options.InstallDirectory;
        var scopeFlag = options.AllUsers ? "/allusers" : "/peruser";

        if (options.CreateDesktopShortcut)
        {
            var desktopDir = options.AllUsers
                ? Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            CreateWindowsShortcut(
                Path.Combine(desktopDir, $"{InstallOptions.ProductDisplayName}.lnk"),
                mainExePath,
                string.Empty,
                "LDR (Local Device Remote) - Remote Desktop LAN P2P");
        }

        if (options.CreateStartMenuShortcut)
        {
            var programsDir = options.AllUsers
                ? Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
                : Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            var folder = Path.Combine(programsDir, "LDR (Local Device Remote)");
            Directory.CreateDirectory(folder);

            CreateWindowsShortcut(
                Path.Combine(folder, $"{InstallOptions.ProductDisplayName}.lnk"),
                mainExePath,
                string.Empty,
                "LDR (Local Device Remote) - Remote Desktop LAN P2P");

            CreateWindowsShortcut(
                Path.Combine(folder, "Uninstall LDR.lnk"),
                mainExePath,
                $"/uninstall {scopeFlag} /dir=\"{installDir}\"",
                "Hapus LDR (Local Device Remote)");
        }
    }

    private static void RemoveShortcuts(InstallOptions options)
    {
        var desktopDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            options.AllUsers ? Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) : string.Empty
        };

        foreach (var dir in desktopDirs.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            TryDeleteFile(Path.Combine(dir, $"{InstallOptions.ProductDisplayName}.lnk"));
        }

        var programDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            options.AllUsers ? Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms) : string.Empty
        };

        foreach (var dir in programDirs.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            var folder = Path.Combine(dir, "LDR (Local Device Remote)");
            if (Directory.Exists(folder))
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup
                }
            }
        }
    }

    private static void CreateWindowsShortcut(string shortcutPath, string targetPath, string arguments, string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            return;
        }

        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return;
            }

            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                null,
                shell,
                new object[] { shortcutPath });

            if (shortcut is null)
            {
                return;
            }

            var shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(targetPath) ?? string.Empty });
            shortcutType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { arguments });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { $"{targetPath},0" });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut))
            {
                Marshal.ReleaseComObject(shortcut);
            }

            if (shell is not null && Marshal.IsComObject(shell))
            {
                Marshal.ReleaseComObject(shell);
            }
        }
    }

    private static void RegisterUninstallEntry(
        InstallOptions options,
        string installDir,
        string mainExePath)
    {
        var root = options.AllUsers ? Registry.LocalMachine : Registry.CurrentUser;
        using var key = root.CreateSubKey($@"{UninstallRegistryBasePath}\{InstallOptions.RegistryKeyName}");
        if (key is null)
        {
            return;
        }

        var version = typeof(InstallEngine).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        var totalKb = CalculateDirectorySizeKb(installDir);
        var scopeFlag = options.AllUsers ? "/allusers" : "/peruser";

        key.SetValue("DisplayName", InstallOptions.ProductDisplayName);
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", InstallOptions.PublisherName);
        key.SetValue("DisplayIcon", $"\"{mainExePath}\",0");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("UninstallString", $"\"{mainExePath}\" /uninstall {scopeFlag} /dir=\"{installDir}\"");
        key.SetValue("QuietUninstallString", $"\"{mainExePath}\" /uninstall /silent {scopeFlag} /dir=\"{installDir}\"");
        key.SetValue("EstimatedSize", totalKb, RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void RemoveUninstallEntry(bool allUsers)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"{UninstallRegistryBasePath}\{InstallOptions.RegistryKeyName}", throwOnMissingSubKey: false);
        }
        catch
        {
            // Ignore
        }

        if (allUsers && InstallOptions.IsProcessElevated())
        {
            try
            {
                Registry.LocalMachine.DeleteSubKeyTree($@"{UninstallRegistryBasePath}\{InstallOptions.RegistryKeyName}", throwOnMissingSubKey: false);
            }
            catch
            {
                // Ignore
            }
        }
    }

    private static void ConfigureAutoStart(bool enable, string mainExePath)
    {
        try
        {
            using var runKey = Registry.CurrentUser.CreateSubKey(StartupRunRegistryPath);
            if (runKey is null)
            {
                return;
            }

            if (enable && !string.IsNullOrWhiteSpace(mainExePath))
            {
                runKey.SetValue("LDR_LocalDeviceRemote", $"\"{mainExePath}\"");
            }
            else
            {
                runKey.DeleteValue("LDR_LocalDeviceRemote", throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry access error
        }
    }

    private static async Task ConfigureFirewallRulesAsync(string mainExePath, CancellationToken cancellationToken)
    {
        await RemoveFirewallRulesAsync(cancellationToken);

        foreach (var spec in FirewallCommandBuilder.BuildAddRuleSpecs(mainExePath))
        {
            await RunNetshAsync(spec.NetshArguments, cancellationToken);
        }
    }

    private static async Task RemoveFirewallRulesAsync(CancellationToken cancellationToken)
    {
        foreach (var args in FirewallCommandBuilder.BuildDeleteRuleArguments())
        {
            await RunNetshAsync(args, cancellationToken);
        }
    }

    private static async Task RunNetshAsync(string arguments, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "netsh.exe",
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var process = Process.Start(psi);
        if (process is not null)
        {
            await process.WaitForExitAsync(cancellationToken);
        }
    }

    private static int CalculateDirectorySizeKb(string dir)
    {
        try
        {
            long bytes = 0;
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                bytes += new FileInfo(file).Length;
            }

            return (int)Math.Clamp(bytes / 1024, 1, int.MaxValue);
        }
        catch
        {
            return 1024;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore locked file
        }
    }

    private static void ScheduleSelfDirectoryCleanup(string installDir)
    {
        try
        {
            var safeDir = installDir.Replace("\"", string.Empty);
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C ping -n 3 127.0.0.1 >nul & rmdir /S /Q \"{safeDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
