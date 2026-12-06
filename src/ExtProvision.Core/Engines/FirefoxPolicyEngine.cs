using System.Text.Json;
using System.Text.Json.Nodes;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Platform;
using ExtProvision.Core.Storage;

namespace ExtProvision.Core.Engines;

/// <summary>
/// Mozilla Firefox 策略引擎：处理 distribution\policies.json 节点级增量读写与 HKLM 注册表冲突探测。
/// </summary>
public sealed class FirefoxPolicyEngine
{
    public const string FirefoxRegistryPolicyKey = @"SOFTWARE\Policies\Mozilla\Firefox";
    private static readonly JsonSerializerOptions WriteJsonOptions = new() { WriteIndented = true };

    private readonly IRegistryStore _registry;

    public FirefoxPolicyEngine(IRegistryStore registry)
    {
        _registry = registry;
    }

    public static string GetPoliciesJsonPath(BrowserInstance browser) =>
        Path.Combine(browser.InstallDirectory, "distribution", "policies.json");

    /// <summary>
    /// 检测 Windows 注册表是否存在 HKLM\SOFTWARE\Policies\Mozilla\Firefox（即使为空键也会屏蔽 policies.json）。
    /// </summary>
    public bool HasRegistryPolicyOverride() =>
        _registry.KeyExists(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, FirefoxRegistryPolicyKey) ||
        _registry.KeyExists(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, FirefoxRegistryPolicyKey);

    /// <summary>
    /// 审计 Firefox 当前 policies.json 与注册表策略冲突。
    /// </summary>
    public BrowserAuditResult Audit(
        BrowserInstance browser,
        IReadOnlyDictionary<string, (string Name, string Version)>? localMetadata = null)
    {
        var result = new BrowserAuditResult { Browser = browser };

        bool regOverride = HasRegistryPolicyOverride();
        result.HasFirefoxRegistryOverride = regOverride;
        if (regOverride)
        {
            result.Anomalies.Add(new AuditAnomaly
            {
                Severity = AnomalySeverity.Error,
                Code = "FF_REG_OVERRIDE",
                Message = $@"检测到注册表项 HKLM\{FirefoxRegistryPolicyKey} 存在。Firefox 在该键存在时（即使为空键）将完全忽略 distribution\policies.json。",
                RemediationHint = @"如欲使用 policies.json 生效，请在确认无企业 GPO 下发后移除该空注册表键。"
            });
        }

        string policiesPath = GetPoliciesJsonPath(browser);
        if (!File.Exists(policiesPath))
        {
            return result;
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(policiesPath)) as JsonObject;
        }
        catch (Exception ex)
        {
            result.Anomalies.Add(new AuditAnomaly
            {
                Severity = AnomalySeverity.Error,
                Code = "FF_POLICIES_PARSE_ERROR",
                Message = $"policies.json 解析失败：{ex.Message}"
            });
            return result;
        }

        var extSettings = root?["policies"]?["ExtensionSettings"] as JsonObject;
        if (extSettings == null)
        {
            return result;
        }

        foreach (var kv in extSettings)
        {
            if (kv.Key == "*")
            {
                if (kv.Value is JsonObject wildcardObj &&
                    string.Equals(wildcardObj["installation_mode"]?.GetValue<string>(), "blocked", StringComparison.OrdinalIgnoreCase))
                {
                    result.HasBlockingPolicy = true;
                    result.Anomalies.Add(new AuditAnomaly
                    {
                        Severity = AnomalySeverity.Warning,
                        Code = "FF_WILDCARD_BLOCKED",
                        Message = "ExtensionSettings 中的通配符 \"*\" 设为 blocked，未显式放行的扩展将被禁用或阻止安装。"
                    });
                }
                continue;
            }

            if (kv.Value is not JsonObject itemObj)
            {
                continue;
            }

            string? modeStr = itemObj["installation_mode"]?.GetValue<string>();
            string? installUrl = itemObj["install_url"]?.GetValue<string>();

            var mode = string.Equals(modeStr, "force_installed", StringComparison.OrdinalIgnoreCase)
                ? (installUrl?.StartsWith("file://", StringComparison.OrdinalIgnoreCase) == true
                    ? ProvisionMode.OfflinePackage
                    : ProvisionMode.ForceInstalled)
                : (installUrl?.StartsWith("file://", StringComparison.OrdinalIgnoreCase) == true
                    ? ProvisionMode.OfflinePackage
                    : ProvisionMode.Recommended);

            if (string.Equals(modeStr, "blocked", StringComparison.OrdinalIgnoreCase))
            {
                result.Anomalies.Add(new AuditAnomaly
                {
                    Severity = AnomalySeverity.Info,
                    Code = "FF_EXT_BLOCKED",
                    ExtensionId = kv.Key,
                    Message = $"扩展 {kv.Key} 在 policies.json 中被设为 blocked。"
                });
                continue;
            }

            var entry = new ExtensionEntry
            {
                BrowserId = browser.Id,
                BrowserFamily = BrowserFamily.Firefox,
                ExtensionId = kv.Key,
                Mode = mode,
                Source = ProvisionSource.FirefoxPoliciesJson,
                UpdateUrl = installUrl,
                IsEnabled = true
            };

            if (localMetadata != null && localMetadata.TryGetValue(kv.Key, out var meta))
            {
                entry.Name = meta.Name;
                entry.Version = meta.Version;
            }

            if (!StoreUrlParser.IsValidGeckoId(kv.Key))
            {
                var anomaly = new AuditAnomaly
                {
                    Severity = AnomalySeverity.Warning,
                    Code = "FF_INVALID_GECKO_ID",
                    ExtensionId = kv.Key,
                    Message = $"Firefox 扩展 ID “{kv.Key}” 不符合常规 Gecko ID 格式。"
                };
                entry.Anomalies.Add(anomaly);
                result.Anomalies.Add(anomaly);
            }

            if (installUrl != null && installUrl.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    string localPath = new Uri(installUrl).LocalPath;
                    entry.LocalPackagePath = localPath;
                    if (!File.Exists(localPath))
                    {
                        var anomaly = new AuditAnomaly
                        {
                            Severity = AnomalySeverity.Error,
                            Code = "FF_MISSING_XPI",
                            ExtensionId = kv.Key,
                            Message = $"本地离线包路径不存在：{localPath}"
                        };
                        entry.Anomalies.Add(anomaly);
                        result.Anomalies.Add(anomaly);
                    }
                }
                catch
                {
                    // 非法 URI
                }
            }

            result.Entries.Add(entry);
        }

        return result;
    }

    /// <summary>
    /// 节点级增量写入或更新 Firefox ExtensionSettings（严格保留代理、书签等无关策略节点）。
    /// </summary>
    public void UpsertPolicyEntry(
        BrowserInstance browser,
        string geckoId,
        ProvisionMode mode,
        string installUrl,
        ProvisionTransaction transaction,
        bool forceWhenOffline = true)
    {
        string policiesPath = GetPoliciesJsonPath(browser);
        bool fileExistedBefore = File.Exists(policiesPath);
        string? dir = Path.GetDirectoryName(policiesPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        JsonObject root = fileExistedBefore
            ? (JsonNode.Parse(File.ReadAllText(policiesPath)) as JsonObject ?? new JsonObject())
            : new JsonObject();

        var policies = root["policies"] as JsonObject ?? new JsonObject();
        root["policies"] = policies;

        var extSettings = policies["ExtensionSettings"] as JsonObject ?? new JsonObject();
        policies["ExtensionSettings"] = extSettings;

        string? beforeNodeJson = extSettings[geckoId]?.ToJsonString();

        string installMode = mode switch
        {
            ProvisionMode.Recommended => "normal_installed",
            ProvisionMode.ForceInstalled => "force_installed",
            ProvisionMode.OfflinePackage => forceWhenOffline ? "force_installed" : "normal_installed",
            _ => "normal_installed"
        };

        var newNode = new JsonObject
        {
            ["installation_mode"] = installMode,
            ["install_url"] = installUrl
        };

        extSettings[geckoId] = newNode;
        string afterNodeJson = newNode.ToJsonString();

        transaction.Operations.Add(new TransactionOperation
        {
            OperationType = TransactionOperationType.FirefoxPolicyEntryChange,
            PolicyFilePath = policiesPath,
            PolicyExtensionId = geckoId,
            BeforePolicyNodeJson = beforeNodeJson,
            AfterPolicyNodeJson = afterNodeJson,
            PolicyFileExistedBefore = fileExistedBefore
        });

        File.WriteAllText(policiesPath, root.ToJsonString(WriteJsonOptions));
    }

    /// <summary>
    /// 节点级移除 Firefox ExtensionSettings 中的指定扩展节点，保留其他全部策略。
    /// </summary>
    public bool RemovePolicyEntry(
        BrowserInstance browser,
        string geckoId,
        ProvisionTransaction transaction)
    {
        string policiesPath = GetPoliciesJsonPath(browser);
        if (!File.Exists(policiesPath))
        {
            return false;
        }

        var root = JsonNode.Parse(File.ReadAllText(policiesPath)) as JsonObject;
        var policies = root?["policies"] as JsonObject;
        var extSettings = policies?["ExtensionSettings"] as JsonObject;
        if (root == null || policies == null || extSettings == null || !extSettings.ContainsKey(geckoId))
        {
            return false;
        }

        string? beforeNodeJson = extSettings[geckoId]?.ToJsonString();
        extSettings.Remove(geckoId);

        if (extSettings.Count == 0)
        {
            policies.Remove("ExtensionSettings");
        }

        transaction.Operations.Add(new TransactionOperation
        {
            OperationType = TransactionOperationType.FirefoxPolicyEntryChange,
            PolicyFilePath = policiesPath,
            PolicyExtensionId = geckoId,
            BeforePolicyNodeJson = beforeNodeJson,
            AfterPolicyNodeJson = null,
            PolicyFileExistedBefore = true
        });

        File.WriteAllText(policiesPath, root.ToJsonString(WriteJsonOptions));
        return true;
    }
}
