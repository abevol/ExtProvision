using ExtProvision.Core.Cli;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Snapshots;
using ExtProvision.Core.Storage;
using ExtProvision.Core.Tests.TestHelpers;
using Xunit;

namespace ExtProvision.Core.Tests;

public sealed class SnapshotAndCliTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ExtProvSnap_{Guid.NewGuid():N}");

    [Fact]
    public void SnapshotExportPreviewApply_AndCliExitCodesWorkAsSpecified()
    {
        Directory.CreateDirectory(_tempRoot);

        var sourceReg = new InMemoryRegistryStore();
        var sourceService = new ProvisionService(
            sourceReg,
            new AppPaths(Path.Combine(_tempRoot, "srcData"), Path.Combine(_tempRoot, "srcPkg")),
            () => (false, null));

        var chrome = new BrowserInstance
        {
            Id = "chrome-stable",
            Family = BrowserFamily.Chrome,
            Channel = BrowserChannel.Stable,
            DisplayName = "Google Chrome",
            ExecutablePath = @"C:\Chrome\chrome.exe",
            InstallDirectory = @"C:\Chrome"
        };

        string extId = new string('f', 32);
        Assert.True(sourceService.AddOrUpdateOnlineExtension(chrome, extId, StoreUrlParser.ChromeWebStoreUpdateUrl, ProvisionMode.ForceInstalled).Success);

        string snapshotPath = Path.Combine(_tempRoot, "backup.extprovision.json");
        var sourceSnapshots = new SnapshotService(sourceService);
        sourceSnapshots.Export(new[] { chrome }, snapshotPath);
        Assert.True(File.Exists(snapshotPath));

        // 目标主机模拟：未提权时 CLI --apply 强制策略应返回 InsufficientPrivileges (2) 而不弹 UAC
        var targetReg = new InMemoryRegistryStore();
        var targetService = new ProvisionService(
            targetReg,
            new AppPaths(Path.Combine(_tempRoot, "dstData"), Path.Combine(_tempRoot, "dstPkg")),
            () => (false, null));

        var unprivilegedCli = new CliRunner(targetService, isElevated: () => false, new StringWriter(), new StringWriter());
        int deniedCode = unprivilegedCli.Run(new[] { "--apply", snapshotPath, "--silent" }, new[] { chrome });
        Assert.Equal((int)CliExitCode.InsufficientPrivileges, deniedCode);

        // --dry-run 不要求写系统，应返回 Success (0) 且不写入目标注册表
        int dryRunCode = unprivilegedCli.Run(new[] { "--apply", snapshotPath, "--dry-run" }, new[] { chrome });
        Assert.Equal((int)CliExitCode.Success, dryRunCode);
        Assert.Empty(targetService.AuditBrowser(chrome).Entries);

        // 已提权会话下执行 CLI --apply --mode merge --silent 应成功写入
        var elevatedCli = new CliRunner(targetService, isElevated: () => true, new StringWriter(), new StringWriter());
        int okCode = elevatedCli.Run(new[] { "--apply", snapshotPath, "--mode", "merge", "--silent" }, new[] { chrome });
        Assert.Equal((int)CliExitCode.Success, okCode);

        var applied = targetService.AuditBrowser(chrome).Entries.Single(e => e.ExtensionId == extId);
        Assert.Equal(ProvisionMode.ForceInstalled, applied.Mode);
    }

    [Fact]
    public void SnapshotZip_RoundTripsOfflineXpiPackageAcrossMachines()
    {
        Directory.CreateDirectory(_tempRoot);

        string srcFfDir = Path.Combine(_tempRoot, "srcFf");
        var srcFf = new BrowserInstance
        {
            Id = "firefox-esr",
            Family = BrowserFamily.Firefox,
            Channel = BrowserChannel.Esr,
            DisplayName = "Firefox ESR",
            ExecutablePath = Path.Combine(srcFfDir, "firefox.exe"),
            InstallDirectory = srcFfDir
        };

        string xpiPath = Path.Combine(_tempRoot, "corp-addon.xpi");
        using (var ms = new MemoryStream())
        {
            using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                var m = z.CreateEntry("manifest.json");
                using var sw = new StreamWriter(m.Open());
                sw.Write("""{"manifest_version":2,"name":"Corp Addon","version":"1.0.0","browser_specific_settings":{"gecko":{"id":"corp-addon@corp.local"}}}""");
            }
            File.WriteAllBytes(xpiPath, ms.ToArray());
        }

        var srcService = new ProvisionService(
            new InMemoryRegistryStore(),
            new AppPaths(Path.Combine(_tempRoot, "zSrcData"), Path.Combine(_tempRoot, "zSrcPkg")),
            () => (true, "corp.local"));

        Assert.True(srcService.DeployOfflinePackage(srcFf, PackageParser.Parse(xpiPath)).Success);

        string zipSnapshot = Path.Combine(_tempRoot, "bundle.extprovision.zip");
        new SnapshotService(srcService).Export(new[] { srcFf }, zipSnapshot);
        Assert.True(File.Exists(zipSnapshot));

        string dstFfDir = Path.Combine(_tempRoot, "dstFf");
        var dstFf = new BrowserInstance
        {
            Id = "firefox-esr",
            Family = BrowserFamily.Firefox,
            Channel = BrowserChannel.Esr,
            DisplayName = "Firefox ESR",
            ExecutablePath = Path.Combine(dstFfDir, "firefox.exe"),
            InstallDirectory = dstFfDir
        };

        var dstPkgRoot = Path.Combine(_tempRoot, "zDstPkg");
        var dstService = new ProvisionService(
            new InMemoryRegistryStore(),
            new AppPaths(Path.Combine(_tempRoot, "zDstData"), dstPkgRoot),
            () => (true, "corp.local"));

        var dstSnapshots = new SnapshotService(dstService);
        var (loaded, extractedDir) = dstSnapshots.Load(zipSnapshot);
        var res = dstSnapshots.Apply(loaded, new[] { dstFf }, SnapshotApplyMode.Merge, extractedDir);

        Assert.True(res.Success);
        Assert.Equal(1, res.AppliedCount);
        Assert.True(File.Exists(Path.Combine(dstPkgRoot, "corp-addon@corp.local.xpi")));
        Assert.Single(dstService.AuditBrowser(dstFf).Entries, e => e.ExtensionId == "corp-addon@corp.local");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
