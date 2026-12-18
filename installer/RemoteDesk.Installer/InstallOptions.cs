using System.IO;
using System.Security.Principal;

namespace RemoteDesk.Installer;

public sealed class InstallOptions
{
    public const string ProductDisplayName = "LDR (Local Device Remote)";
    public const string PublisherName = "LDR Team";
    public const string RegistryKeyName = "LDR_LocalDeviceRemote";
    public const string MainExecutableName = "LDR.exe";

    public bool IsInstallMode { get; set; }
    public bool IsSilent { get; set; }
    public bool IsUninstall { get; set; }
    public bool AllUsers { get; set; }
    public string InstallDirectory { get; set; } = string.Empty;
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool RunAtStartup { get; set; }
    public bool ConfigureFirewall { get; set; }
    public bool RemoveUserDataOnUninstall { get; set; }
    public bool ModifySystemIntegration { get; set; } = true;
    public string? ExternalPayloadPath { get; set; }

    public bool ShouldEnterInstallerFlow => IsInstallMode || IsUninstall;

    public static bool IsProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string GetDefaultInstallDirectory(bool allUsers)
    {
        if (allUsers)
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "LDR");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "LDR");
    }

    public static InstallOptions Parse(string[] args, bool isElevated, string? executableName = null)
    {
        var opts = new InstallOptions
        {
            AllUsers = isElevated,
            ConfigureFirewall = false
        };

        if (!string.IsNullOrWhiteSpace(executableName))
        {
            if (executableName.Contains("uninstall", StringComparison.OrdinalIgnoreCase))
            {
                opts.IsUninstall = true;
            }
            else if (executableName.Contains("setup", StringComparison.OrdinalIgnoreCase))
            {
                opts.IsInstallMode = true;
            }
        }

        var dirExplicitlySet = false;

        foreach (var raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var arg = raw.Trim();
            var lower = arg.ToLowerInvariant();

            if (lower is "/install" or "--install")
            {
                opts.IsInstallMode = true;
            }
            else if (lower is "/silent" or "--silent" or "-s" or "/s" or "/quiet" or "/qn")
            {
                opts.IsSilent = true;
            }
            else if (lower is "/uninstall" or "--uninstall" or "-u")
            {
                opts.IsUninstall = true;
                opts.IsInstallMode = false;
            }
            else if (lower is "/allusers" or "--allusers")
            {
                opts.AllUsers = true;
            }
            else if (lower is "/peruser" or "--peruser")
            {
                opts.AllUsers = false;
            }
            else if (lower is "/nodesktop" or "--nodesktop")
            {
                opts.CreateDesktopShortcut = false;
            }
            else if (lower is "/nostartmenu" or "--nostartmenu")
            {
                opts.CreateStartMenuShortcut = false;
            }
            else if (lower is "/autostart" or "--autostart")
            {
                opts.RunAtStartup = true;
            }
            else if (lower is "/firewall" or "--firewall")
            {
                opts.ConfigureFirewall = true;
            }
            else if (lower is "/nofirewall" or "--nofirewall")
            {
                opts.ConfigureFirewall = false;
            }
            else if (lower is "/remove-data" or "--remove-data")
            {
                opts.RemoveUserDataOnUninstall = true;
            }
            else if (lower is "/no-system-integration" or "--no-system-integration")
            {
                opts.ModifySystemIntegration = false;
                opts.CreateDesktopShortcut = false;
                opts.CreateStartMenuShortcut = false;
                opts.ConfigureFirewall = false;
                opts.RunAtStartup = false;
            }
            else if (TryExtractValue(arg, "/dir=", out var dirVal) ||
                     TryExtractValue(arg, "--dir=", out dirVal))
            {
                opts.InstallDirectory = dirVal;
                dirExplicitlySet = true;
            }
            else if (TryExtractValue(arg, "/payload=", out var payloadVal) ||
                     TryExtractValue(arg, "--payload=", out payloadVal))
            {
                opts.ExternalPayloadPath = payloadVal;
            }
        }

        if (!dirExplicitlySet)
        {
            opts.InstallDirectory = GetDefaultInstallDirectory(opts.AllUsers);
        }

        return opts;
    }

    private static bool TryExtractValue(string arg, string prefix, out string value)
    {
        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = arg[prefix.Length..].Trim().Trim('"');
            return true;
        }

        value = string.Empty;
        return false;
    }
}
