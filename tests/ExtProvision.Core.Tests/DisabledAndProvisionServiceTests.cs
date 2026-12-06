using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Platform;
using ExtProvision.Core.Storage;
using ExtProvision.Core.Tests.TestHelpers;
using Xunit;

namespace ExtProvision.Core.Tests;

public sealed class DisabledAndProvisionServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ExtProvSvc_{Guid.NewGuid():N}");

    [Fact]
    public void DisableAndEnable_PreservesConfigurationInLocalStoreAndRestoresActivePolicy()
    {
        var reg = new InMemoryRegistryStore();
        var paths = new AppPaths(_tempRoot, Path.Combine(_tempRoot, "packages"));
        var service = new ProvisionService(reg, paths, () => (false, null));

        var edge = new BrowserInstance
        {
            Id = "edge-stable",
            Family = BrowserFamily.Edge,
            Channel = BrowserChannel.Stable,
            DisplayName = "Microsoft Edge",
            ExecutablePath = @"C:\Edge\msedge.exe",
            InstallDirectory = @"C:\Edge"
        };

        string extId = new string('e', 32);
        Assert.True(service.AddOrUpdateOnlineExtension(edge, extId, StoreUrlParser.EdgeAddonsUpdateUrl, ProvisionMode.ForceInstalled).Success);

        var active = service.AuditBrowser(edge).Entries.Single(e => e.ExtensionId == extId);
        Assert.True(active.IsEnabled);

        // 停用：从 Forcelist 移除并保存到 DisabledLocalStore
        Assert.True(service.DisableExtension(edge, active).Success);
        Assert.Empty(reg.GetValueNames(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, ChromiumRegistryEngine.GetForcelistKey(edge)));

        var disabledAudit = service.AuditBrowser(edge).Entries.Single(e => e.ExtensionId == extId);
        Assert.False(disabledAudit.IsEnabled);
        Assert.Equal(ProvisionSource.DisabledLocalStore, disabledAudit.Source);

        // 重新启用：按原模式回写 Forcelist 并清除停用库记录
        Assert.True(service.EnableExtension(edge, extId).Success);
        var restored = service.AuditBrowser(edge).Entries.Single(e => e.ExtensionId == extId);
        Assert.True(restored.IsEnabled);
        Assert.Equal(ProvisionMode.ForceInstalled, restored.Mode);
        Assert.Equal(ProvisionSource.MachineForcelist, restored.Source);
    }

    [Fact]
    public void UnmanagedDeviceBlocksOffStoreCrx_WhileManagedDeviceHostsAndGeneratesUpdatesXml()
    {
        Directory.CreateDirectory(_tempRoot);
        string crxPath = CreateSampleCrx3(Path.Combine(_tempRoot, "internal.crx"));
        var parsed = PackageParser.Parse(crxPath);

        var chrome = new BrowserInstance
        {
            Id = "chrome-stable",
            Family = BrowserFamily.Chrome,
            Channel = BrowserChannel.Stable,
            DisplayName = "Google Chrome",
            ExecutablePath = @"C:\Chrome\chrome.exe",
            InstallDirectory = @"C:\Chrome"
        };

        // 非托管环境拦截
        var unmanagedReg = new InMemoryRegistryStore();
        var unmanagedService = new ProvisionService(unmanagedReg, new AppPaths(Path.Combine(_tempRoot, "u"), Path.Combine(_tempRoot, "upkg")), () => (false, null));
        var blocked = unmanagedService.DeployOfflinePackage(chrome, parsed);
        Assert.False(blocked.Success);
        Assert.True(blocked.BlockedByEnvironment);

        // AD 域托管环境放行并生成 updates.xml
        var managedReg = new InMemoryRegistryStore();
        var managedPkgDir = Path.Combine(_tempRoot, "mpkg");
        var managedService = new ProvisionService(managedReg, new AppPaths(Path.Combine(_tempRoot, "m"), managedPkgDir), () => (true, "corp.local"));
        var allowed = managedService.DeployOfflinePackage(chrome, parsed);

        Assert.True(allowed.Success);
        string expectedXml = Path.Combine(managedPkgDir, $"{parsed.ExtensionId}.updates.xml");
        Assert.True(File.Exists(expectedXml));
        Assert.Contains(parsed.ExtensionId, File.ReadAllText(expectedXml));
    }

    private static string CreateSampleCrx3(string path)
    {
        using var zipMs = new MemoryStream();
        using (var zip = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            var m = zip.CreateEntry("manifest.json");
            using var sw = new StreamWriter(m.Open());
            sw.Write("""{"manifest_version":3,"name":"Corp Helper","version":"1.0.2"}""");
        }
        byte[] zipBytes = zipMs.ToArray();

        byte[] crxId16 = Enumerable.Repeat((byte)0x12, 16).ToArray();
        byte[] signedData = new byte[18];
        signedData[0] = 0x0A;
        signedData[1] = 0x10;
        Array.Copy(crxId16, 0, signedData, 2, 16);

        var hdr = new MemoryStream();
        hdr.Write(new byte[] { 0x82, 0xF1, 0x04 });
        hdr.WriteByte((byte)signedData.Length);
        hdr.Write(signedData);
        byte[] hdrBytes = hdr.ToArray();

        using var fs = File.Create(path);
        fs.Write(Encoding.ASCII.GetBytes("Cr24"));
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 3);
        fs.Write(u32);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)hdrBytes.Length);
        fs.Write(u32);
        fs.Write(hdrBytes);
        fs.Write(zipBytes);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
