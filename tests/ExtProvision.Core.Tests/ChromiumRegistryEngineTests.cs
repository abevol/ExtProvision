using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Platform;
using ExtProvision.Core.Storage;
using ExtProvision.Core.Tests.TestHelpers;
using Xunit;

namespace ExtProvision.Core.Tests;

public sealed class ChromiumRegistryEngineTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ExtProvTest_{Guid.NewGuid():N}");

    private static BrowserInstance CreateChrome() => new()
    {
        Id = "chrome-stable",
        Family = BrowserFamily.Chrome,
        Channel = BrowserChannel.Stable,
        DisplayName = "Google Chrome (Stable)",
        ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
        InstallDirectory = @"C:\Program Files\Google\Chrome\Application"
    };

    [Fact]
    public void PoliciesUseSharedRegistry64_AndSystemExtensionsUseRegistry32View()
    {
        var reg = new InMemoryRegistryStore();
        var engine = new ChromiumRegistryEngine(reg);
        var txMgr = new TransactionManager(new AppPaths(_tempRoot, _tempRoot));
        var tx = txMgr.CreateTransaction("test");
        var chrome = CreateChrome();

        string extId = new string('a', 32);
        engine.WriteRecommendedExtension(chrome, extId, StoreUrlParser.ChromeWebStoreUpdateUrl, useMachineScope: true, tx);
        engine.UpsertForcelistExtension(chrome, extId, StoreUrlParser.ChromeWebStoreUpdateUrl, tx);

        // System Extensions 写入 Registry32 (WOW6432Node)，Policies 写入 Registry64（禁止双写 WOW6432Node\Policies）
        Assert.True(reg.KeyExists(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, $@"SOFTWARE\Google\Chrome\Extensions\{extId}"));
        Assert.False(reg.KeyExists(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, $@"SOFTWARE\Google\Chrome\Extensions\{extId}"));

        Assert.True(reg.KeyExists(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, @"SOFTWARE\Policies\Google\Chrome\ExtensionInstallForcelist"));
        Assert.False(reg.KeyExists(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, @"SOFTWARE\Policies\Google\Chrome\ExtensionInstallForcelist"));
    }

    [Fact]
    public void AuditDetectsForcelistGap_AndRemoveReordersContiguously()
    {
        var reg = new InMemoryRegistryStore();
        var engine = new ChromiumRegistryEngine(reg);
        var txMgr = new TransactionManager(new AppPaths(_tempRoot, _tempRoot));
        var chrome = CreateChrome();

        string id1 = new string('a', 32);
        string id2 = new string('b', 32);
        string id3 = new string('c', 32);
        string forcelistKey = ChromiumRegistryEngine.GetForcelistKey(chrome);

        // 制造断号（缺少 "2"）
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey, "1", $"{id1};{StoreUrlParser.ChromeWebStoreUpdateUrl}");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey, "3", $"{id2};{StoreUrlParser.ChromeWebStoreUpdateUrl}");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey, "4", $"{id3};{StoreUrlParser.ChromeWebStoreUpdateUrl}");

        var audit = engine.Audit(chrome);
        Assert.Contains(audit.Anomalies, a => a.Code == "FORCELIST_INDEX_GAP");
        Assert.Contains(audit.Entries.First(e => e.ExtensionId == id2).Anomalies, a => a.Code == "FORCELIST_SHADOWED_BY_GAP");

        // 删除 id1 后，id2 与 id3 应自动重排为连续的 "1" 和 "2"，且旧 "3"、"4" 被清理
        var tx = txMgr.CreateTransaction("remove-first");
        bool removed = engine.RemoveExtension(chrome, id1, ProvisionSource.MachineForcelist, tx);
        Assert.True(removed);

        var names = reg.GetValueNames(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey);
        Assert.Equal(2, names.Count);
        Assert.Contains("1", names);
        Assert.Contains("2", names);
        Assert.StartsWith(id2, reg.GetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey, "1")!.ToString()!);
        Assert.StartsWith(id3, reg.GetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey, "2")!.ToString()!);

        var reAudit = engine.Audit(chrome);
        Assert.DoesNotContain(reAudit.Anomalies, a => a.Code == "FORCELIST_INDEX_GAP");
    }

    [Fact]
    public void AuditDetectsBlockingPolicies_AndReadOnlyExtensionSettings()
    {
        var reg = new InMemoryRegistryStore();
        var engine = new ChromiumRegistryEngine(reg);
        var chrome = CreateChrome();
        string policyRoot = ChromiumRegistryEngine.GetPolicyRootKey(chrome);

        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, policyRoot, "BlockExternalExtensions", 1, RegistryValueKindKind.DWord);
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, ChromiumRegistryEngine.GetBlocklistKey(chrome), "1", "*");

        string extId = new string('d', 32);
        string settingsJson = $$"""
        {
          "*": { "installation_mode": "blocked" },
          "{{extId}}": { "installation_mode": "force_installed", "update_url": "{{StoreUrlParser.ChromeWebStoreUpdateUrl}}" }
        }
        """;
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, policyRoot, "ExtensionSettings", settingsJson);

        var audit = engine.Audit(chrome);
        Assert.True(audit.HasBlockingPolicy);
        Assert.Contains(audit.Anomalies, a => a.Code == "POLICY_BLOCK_EXTERNAL_EXTENSIONS");
        Assert.Contains(audit.Anomalies, a => a.Code == "POLICY_BLOCKLIST_WILDCARD");
        Assert.Contains(audit.Anomalies, a => a.Code == "EXT_SETTINGS_WILDCARD_BLOCKED");

        var settingsEntry = audit.Entries.Single(e => e.ExtensionId == extId);
        Assert.True(settingsEntry.IsReadOnlyExternal);
        Assert.Equal(ProvisionSource.ChromiumExtensionSettings, settingsEntry.Source);
        Assert.Equal(ProvisionMode.ForceInstalled, settingsEntry.Mode);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
