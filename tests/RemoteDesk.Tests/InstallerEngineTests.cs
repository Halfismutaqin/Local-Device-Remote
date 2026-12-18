using System.IO;
using System.IO.Compression;
using RemoteDesk.Installer;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class InstallerEngineTests
{
    [Fact]
    public void InstallOptions_Parse_HandlesEnterpriseSilentFlagsAndUninstallExecutableName()
    {
        var installOpts = InstallOptions.Parse(
            new[] { "/silent", "/allusers", "/firewall", "/autostart", "/nodesktop", "/dir=\"D:\\Apps\\LDR\"" },
            isElevated: true,
            executableName: "LDR-Setup-1.0.0-win-x64.exe");

        Assert.True(installOpts.ShouldEnterInstallerFlow);
        Assert.True(installOpts.IsInstallMode);
        Assert.True(installOpts.IsSilent);
        Assert.False(installOpts.IsUninstall);
        Assert.True(installOpts.AllUsers);
        Assert.True(installOpts.ConfigureFirewall);
        Assert.True(installOpts.RunAtStartup);
        Assert.False(installOpts.CreateDesktopShortcut);
        Assert.Equal(@"D:\Apps\LDR", installOpts.InstallDirectory);

        var defaultElevatedOpts = InstallOptions.Parse(
            Array.Empty<string>(),
            isElevated: true,
            executableName: "LDR-Setup-1.0.0-win-x64.exe");

        Assert.True(defaultElevatedOpts.ShouldEnterInstallerFlow);
        Assert.False(defaultElevatedOpts.ConfigureFirewall);

        var normalAppOpts = InstallOptions.Parse(
            Array.Empty<string>(),
            isElevated: false,
            executableName: "LDR.exe");

        Assert.False(normalAppOpts.ShouldEnterInstallerFlow);

        var uninstallOpts = InstallOptions.Parse(
            new[] { "/uninstall", "/silent", "/remove-data" },
            isElevated: false,
            executableName: "LDR.exe");

        Assert.True(uninstallOpts.ShouldEnterInstallerFlow);
        Assert.True(uninstallOpts.IsSilent);
        Assert.True(uninstallOpts.IsUninstall);
        Assert.True(uninstallOpts.RemoveUserDataOnUninstall);
    }

    [Fact]
    public void FirewallCommandBuilder_StrictlyScopesRulesToDomainAndPrivateNeverPublic()
    {
        var specs = FirewallCommandBuilder.BuildAddRuleSpecs(@"C:\Program Files\LDR\LDR.exe");

        Assert.Equal(2, specs.Count);
        Assert.Contains(specs, s => s.Protocol == "UDP" && s.LocalPort == 49152);
        Assert.Contains(specs, s => s.Protocol == "TCP" && s.LocalPort == 49153);

        foreach (var spec in specs)
        {
            Assert.Contains("profile=domain,private", spec.NetshArguments, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("public", spec.NetshArguments, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("LDR.exe", spec.NetshArguments, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void InstallEngine_IsSafeInstallDirectory_RejectsSystemAndDriveRoots()
    {
        Assert.False(InstallEngine.IsSafeInstallDirectory(""));
        Assert.False(InstallEngine.IsSafeInstallDirectory(@"C:\"));
        Assert.False(InstallEngine.IsSafeInstallDirectory(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        Assert.False(InstallEngine.IsSafeInstallDirectory(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));

        var safeDir = Path.Combine(Path.GetTempPath(), "LDR-SafeTest-" + Guid.NewGuid().ToString("N"));
        Assert.True(InstallEngine.IsSafeInstallDirectory(safeDir));
    }

    [Fact]
    public async Task InstallEngine_InstallAndUninstall_ExtractsPayloadSafelyAndBlocksZipSlip()
    {
        var workRoot = Path.Combine(Path.GetTempPath(), "ldr-installer-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);

        try
        {
            var validZip = Path.Combine(workRoot, "valid-payload.zip");
            using (var archive = ZipFile.Open(validZip, ZipArchiveMode.Create))
            {
                var exeEntry = archive.CreateEntry("LDR.exe");
                using (var writer = new StreamWriter(exeEntry.Open()))
                {
                    await writer.WriteAsync("dummy-ldr-binary");
                }

                var cfgEntry = archive.CreateEntry("sub/readme.txt");
                using (var writer = new StreamWriter(cfgEntry.Open()))
                {
                    await writer.WriteAsync("hello-ldr");
                }
            }

            var targetDir = Path.Combine(workRoot, "installed");
            var engine = new InstallEngine();
            var installResult = await engine.InstallAsync(new InstallOptions
            {
                InstallDirectory = targetDir,
                ExternalPayloadPath = validZip,
                ModifySystemIntegration = false,
                AllUsers = false
            });

            Assert.True(installResult.Success, installResult.Message);
            Assert.True(File.Exists(Path.Combine(targetDir, "LDR.exe")));
            Assert.True(File.Exists(Path.Combine(targetDir, "sub", "readme.txt")));

            var uninstallResult = await engine.UninstallAsync(new InstallOptions
            {
                InstallDirectory = targetDir,
                ModifySystemIntegration = false,
                AllUsers = false
            });

            Assert.True(uninstallResult.Success, uninstallResult.Message);
            Assert.False(Directory.Exists(targetDir));

            // Verify Zip-Slip traversal is blocked
            var evilZip = Path.Combine(workRoot, "evil-payload.zip");
            using (var archive = ZipFile.Open(evilZip, ZipArchiveMode.Create))
            {
                var badEntry = archive.CreateEntry(@"..\..\escaped.txt");
                using var writer = new StreamWriter(badEntry.Open());
                await writer.WriteAsync("malicious");
            }

            var evilResult = await engine.InstallAsync(new InstallOptions
            {
                InstallDirectory = Path.Combine(workRoot, "evil-target"),
                ExternalPayloadPath = evilZip,
                ModifySystemIntegration = false,
                AllUsers = false
            });

            Assert.False(evilResult.Success);
            Assert.False(File.Exists(Path.Combine(workRoot, "escaped.txt")));
        }
        finally
        {
            if (Directory.Exists(workRoot))
            {
                Directory.Delete(workRoot, recursive: true);
            }
        }
    }
}
