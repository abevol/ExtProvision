using System.Text.Json.Nodes;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Platform;
using ExtProvision.Core.Storage;
using ExtProvision.Core.Tests.TestHelpers;
using Xunit;

namespace ExtProvision.Core.Tests;

public sealed class TransactionRollbackTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ExtProvTx_{Guid.NewGuid():N}");

    [Fact]
    public void RollbackDeletesNewlyCreatedRegistryKey_AndRestoresDeletedForcelistIndices()
    {
        var reg = new InMemoryRegistryStore();
        var paths = new AppPaths(_tempRoot, _tempRoot);
        var service = new ProvisionService(reg, paths, () => (false, null));

        var chrome = new BrowserInstance
        {
            Id = "chrome-stable",
            Family = BrowserFamily.Chrome,
            Channel = BrowserChannel.Stable,
            DisplayName = "Google Chrome",
            ExecutablePath = @"C:\Chrome\chrome.exe",
            InstallDirectory = @"C:\Chrome"
        };

        string id1 = new string('a', 32);
        string id2 = new string('b', 32);

        // 事务 1：新增推荐扩展（应能完整删除新建的 Extensions\<id1> 子键）
        var addRes = service.AddOrUpdateOnlineExtension(chrome, id1, StoreUrlParser.ChromeWebStoreUpdateUrl, ProvisionMode.Recommended);
        Assert.True(addRes.Success);
        string userSubKey = $@"{ChromiumRegistryEngine.GetUserExtensionsKey(chrome)}\{id1}";
        Assert.True(reg.KeyExists(RegistryHiveKind.CurrentUser, RegistryViewKind.Default, userSubKey));

        var rollbackAdd = service.RollbackTransaction(addRes.TransactionId!);
        Assert.True(rollbackAdd.Success);
        Assert.False(reg.KeyExists(RegistryHiveKind.CurrentUser, RegistryViewKind.Default, userSubKey));

        // 事务 2 & 3：写入两个 Forcelist 项，然后删除第一项，再回滚删除操作，验证原有索引与条目精准恢复
        Assert.True(service.AddOrUpdateOnlineExtension(chrome, id1, StoreUrlParser.ChromeWebStoreUpdateUrl, ProvisionMode.ForceInstalled).Success);
        Assert.True(service.AddOrUpdateOnlineExtension(chrome, id2, StoreUrlParser.ChromeWebStoreUpdateUrl, ProvisionMode.ForceInstalled).Success);

        var entry1 = service.AuditBrowser(chrome).Entries.Single(e => e.ExtensionId == id1);
        var delRes = service.DeleteExtension(chrome, entry1);
        Assert.True(delRes.Success);

        string forcelistKey = ChromiumRegistryEngine.GetForcelistKey(chrome);
        Assert.Single(reg.GetValueNames(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey));

        var rollbackDel = service.RollbackTransaction(delRes.TransactionId!);
        Assert.True(rollbackDel.Success);

        var restoredNames = reg.GetValueNames(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey);
        Assert.Equal(2, restoredNames.Count);
        Assert.StartsWith(id1, reg.GetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey, "1")!.ToString()!);
        Assert.StartsWith(id2, reg.GetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey, "2")!.ToString()!);
    }

    [Fact]
    public void RollbackFirefoxPolicyChange_PreservesUnrelatedPolicies()
    {
        var reg = new InMemoryRegistryStore();
        var paths = new AppPaths(_tempRoot, _tempRoot);
        var service = new ProvisionService(reg, paths, () => (false, null));

        string ffDir = Path.Combine(_tempRoot, "Firefox");
        var ff = new BrowserInstance
        {
            Id = "firefox-release",
            Family = BrowserFamily.Firefox,
            Channel = BrowserChannel.Stable,
            DisplayName = "Firefox",
            ExecutablePath = Path.Combine(ffDir, "firefox.exe"),
            InstallDirectory = ffDir
        };

        string policiesPath = FirefoxPolicyEngine.GetPoliciesJsonPath(ff);
        Directory.CreateDirectory(Path.GetDirectoryName(policiesPath)!);
        File.WriteAllText(policiesPath, """
        {
          "policies": {
            "DontCheckDefaultBrowser": true
          }
        }
        """);

        var addRes = service.AddOrUpdateOnlineExtension(
            ff,
            "uBlock0@raymondhill.net",
            "https://addons.mozilla.org/firefox/downloads/latest/ublock-origin/latest.xpi",
            ProvisionMode.ForceInstalled);

        Assert.True(addRes.Success);
        Assert.True(service.RollbackTransaction(addRes.TransactionId!).Success);

        var root = JsonNode.Parse(File.ReadAllText(policiesPath))!.AsObject();
        var policies = root["policies"]!.AsObject();
        Assert.True(policies["DontCheckDefaultBrowser"]!.GetValue<bool>());
        Assert.False(policies.ContainsKey("ExtensionSettings"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
