using System.Text.Json.Nodes;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Platform;
using ExtProvision.Core.Storage;
using ExtProvision.Core.Tests.TestHelpers;
using Xunit;

namespace ExtProvision.Core.Tests;

public sealed class FirefoxPolicyEngineTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ExtProvFF_{Guid.NewGuid():N}");

    private BrowserInstance CreateFirefox() => new()
    {
        Id = "firefox-release",
        Family = BrowserFamily.Firefox,
        Channel = BrowserChannel.Stable,
        DisplayName = "Mozilla Firefox",
        ExecutablePath = Path.Combine(_tempRoot, "firefox.exe"),
        InstallDirectory = _tempRoot
    };

    [Fact]
    public void UpsertAndRemovePreserveUnrelatedPoliciesInPoliciesJson()
    {
        var reg = new InMemoryRegistryStore();
        var engine = new FirefoxPolicyEngine(reg);
        var txMgr = new TransactionManager(new AppPaths(_tempRoot, _tempRoot));
        var ff = CreateFirefox();

        string policiesPath = FirefoxPolicyEngine.GetPoliciesJsonPath(ff);
        Directory.CreateDirectory(Path.GetDirectoryName(policiesPath)!);
        File.WriteAllText(policiesPath, """
        {
          "policies": {
            "DisableTelemetry": true,
            "Proxy": { "Mode": "manual", "HTTPProxy": "127.0.0.1:8080" },
            "Homepage": { "URL": "https://intranet.example.com" }
          }
        }
        """);

        var tx = txMgr.CreateTransaction("ff-upsert");
        engine.UpsertPolicyEntry(ff, "uBlock0@raymondhill.net", ProvisionMode.ForceInstalled, "https://addons.mozilla.org/firefox/downloads/latest/ublock-origin/latest.xpi", tx);

        var parsed = JsonNode.Parse(File.ReadAllText(policiesPath))!.AsObject();
        var policies = parsed["policies"]!.AsObject();

        Assert.True(policies["DisableTelemetry"]!.GetValue<bool>());
        Assert.Equal("manual", policies["Proxy"]!["Mode"]!.GetValue<string>());
        Assert.Equal("https://intranet.example.com", policies["Homepage"]!["URL"]!.GetValue<string>());
        Assert.Equal("force_installed", policies["ExtensionSettings"]!["uBlock0@raymondhill.net"]!["installation_mode"]!.GetValue<string>());

        var txDel = txMgr.CreateTransaction("ff-remove");
        Assert.True(engine.RemovePolicyEntry(ff, "uBlock0@raymondhill.net", txDel));

        var afterDel = JsonNode.Parse(File.ReadAllText(policiesPath))!.AsObject()["policies"]!.AsObject();
        Assert.False(afterDel.ContainsKey("ExtensionSettings"));
        Assert.Equal("127.0.0.1:8080", afterDel["Proxy"]!["HTTPProxy"]!.GetValue<string>());
    }

    [Fact]
    public void AuditDetectsEmptyHklmRegistryOverrideKey()
    {
        var reg = new InMemoryRegistryStore();
        var engine = new FirefoxPolicyEngine(reg);
        var ff = CreateFirefox();

        // 即使注册表是空键，Firefox 也会完全忽略 policies.json
        reg.CreateKey(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, FirefoxPolicyEngine.FirefoxRegistryPolicyKey);

        var audit = engine.Audit(ff);
        Assert.True(audit.HasFirefoxRegistryOverride);
        Assert.Contains(audit.Anomalies, a => a.Code == "FF_REG_OVERRIDE" && a.Severity == AnomalySeverity.Error);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
