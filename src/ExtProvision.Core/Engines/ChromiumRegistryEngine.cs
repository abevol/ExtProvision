using System.Text.Json;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Platform;

namespace ExtProvision.Core.Engines;

/// <summary>
/// Chromium 系浏览器（Chrome / Edge）注册表与策略引擎。
/// 严格区分 HKLM\SOFTWARE\Policies 非重定向共享键与 HKLM\SOFTWARE\...\Extensions 32/64 位视图。
/// </summary>
public sealed class ChromiumRegistryEngine
{
    private readonly IRegistryStore _registry;

    public ChromiumRegistryEngine(IRegistryStore registry)
    {
        _registry = registry;
    }

    public static (string ExtensionsSubKey, string PolicySubKey) GetRegistryPaths(BrowserInstance browser)
    {
        return browser.Family switch
        {
            BrowserFamily.Chrome when browser.Channel == BrowserChannel.Canary =>
                (@"Google\Chrome SxS", @"Google\Chrome"),
            BrowserFamily.Chrome =>
                (@"Google\Chrome", @"Google\Chrome"),
            BrowserFamily.Edge when browser.Channel == BrowserChannel.Canary =>
                (@"Microsoft\Edge SxS", @"Microsoft\Edge"),
            BrowserFamily.Edge =>
                (@"Microsoft\Edge", @"Microsoft\Edge"),
            _ => throw new ArgumentOutOfRangeException(nameof(browser), "Chromium 引擎仅支持 Chrome 与 Edge。")
        };
    }

    public static string GetUserExtensionsKey(BrowserInstance browser) =>
        $@"Software\{GetRegistryPaths(browser).ExtensionsSubKey}\Extensions";

    public static string GetMachineExtensionsKey(BrowserInstance browser) =>
        $@"SOFTWARE\{GetRegistryPaths(browser).ExtensionsSubKey}\Extensions";

    public static string GetPolicyRootKey(BrowserInstance browser) =>
        $@"SOFTWARE\Policies\{GetRegistryPaths(browser).PolicySubKey}";

    public static string GetForcelistKey(BrowserInstance browser) =>
        $@"{GetPolicyRootKey(browser)}\ExtensionInstallForcelist";

    public static string GetAllowlistKey(BrowserInstance browser) =>
        $@"{GetPolicyRootKey(browser)}\ExtensionInstallAllowlist";

    public static string GetBlocklistKey(BrowserInstance browser) =>
        $@"{GetPolicyRootKey(browser)}\ExtensionInstallBlocklist";

    /// <summary>
    /// 扫描并合并指定 Chromium 浏览器当前生效的全部外部预装项、策略强制项及高阶/阻断策略。
    /// </summary>
    public BrowserAuditResult Audit(
        BrowserInstance browser,
        IReadOnlyDictionary<string, (string Name, string Version)>? localMetadata = null)
    {
        var result = new BrowserAuditResult { Browser = browser };

        // 1. 扫描 HKCU\Software\...\Extensions
        ScanExtensionsKey(
            browser,
            RegistryHiveKind.CurrentUser,
            RegistryViewKind.Default,
            GetUserExtensionsKey(browser),
            ProvisionSource.UserRegistry,
            localMetadata,
            result);

        // 2. 扫描 HKLM\SOFTWARE\...\Extensions（同时检查 32 位 WOW6432Node 与 64 位原生视图）
        string machineExtKey = GetMachineExtensionsKey(browser);
        ScanExtensionsKey(
            browser,
            RegistryHiveKind.LocalMachine,
            RegistryViewKind.Registry32,
            machineExtKey,
            ProvisionSource.SystemRegistry32,
            localMetadata,
            result);

        ScanExtensionsKey(
            browser,
            RegistryHiveKind.LocalMachine,
            RegistryViewKind.Registry64,
            machineExtKey,
            ProvisionSource.SystemRegistry64,
            localMetadata,
            result);

        // 3. 扫描 HKLM 与 HKCU 策略层 ExtensionInstallForcelist（Policies 属于共享非重定向键，使用 Registry64）
        string forcelistKey = GetForcelistKey(browser);
        ScanForcelistKey(browser, RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, forcelistKey, ProvisionSource.MachineForcelist, localMetadata, result);
        ScanForcelistKey(browser, RegistryHiveKind.CurrentUser, RegistryViewKind.Default, forcelistKey, ProvisionSource.UserForcelist, localMetadata, result);

        // 4. 只读审计高阶策略与阻断策略（ExtensionSettings / BlockExternalExtensions / ExtensionInstallBlocklist）
        AuditBlockingAndAdvancedPolicies(browser, localMetadata, result);

        return result;
    }

    /// <summary>
    /// 写入“推荐预装”扩展（HKCU 或 HKLM\WOW6432Node 下的 Extensions\&lt;ID&gt;）。
    /// </summary>
    public void WriteRecommendedExtension(
        BrowserInstance browser,
        string extensionId,
        string updateUrl,
        bool useMachineScope,
        ProvisionTransaction transaction)
    {
        string normalizedId = extensionId.Trim().ToLowerInvariant();
        var hive = useMachineScope ? RegistryHiveKind.LocalMachine : RegistryHiveKind.CurrentUser;
        var view = useMachineScope ? RegistryViewKind.Registry32 : RegistryViewKind.Default;
        string baseKey = useMachineScope ? GetMachineExtensionsKey(browser) : GetUserExtensionsKey(browser);
        string extKey = $@"{baseKey}\{normalizedId}";

        bool keyExisted = _registry.KeyExists(hive, view, extKey);
        if (!keyExisted)
        {
            _registry.CreateKey(hive, view, extKey);
            transaction.Operations.Add(new TransactionOperation
            {
                OperationType = TransactionOperationType.RegistryKeyChange,
                Hive = hive,
                View = view,
                KeyPath = extKey,
                KeyExistedBefore = false,
                KeyExistedAfter = true
            });
        }

        SetValueWithLog(hive, view, extKey, "update_url", updateUrl, RegistryValueKindKind.String, transaction);
    }

    /// <summary>
    /// 写入或更新 HKLM\SOFTWARE\Policies\...\ExtensionInstallForcelist，并确保索引连续无断号。
    /// </summary>
    public void UpsertForcelistExtension(
        BrowserInstance browser,
        string extensionId,
        string updateUrl,
        ProvisionTransaction transaction)
    {
        string normalizedId = extensionId.Trim().ToLowerInvariant();
        string forcelistKey = GetForcelistKey(browser);
        const RegistryHiveKind hive = RegistryHiveKind.LocalMachine;
        const RegistryViewKind view = RegistryViewKind.Registry64;

        bool keyExisted = _registry.KeyExists(hive, view, forcelistKey);
        if (!keyExisted)
        {
            _registry.CreateKey(hive, view, forcelistKey);
            transaction.Operations.Add(new TransactionOperation
            {
                OperationType = TransactionOperationType.RegistryKeyChange,
                Hive = hive,
                View = view,
                KeyPath = forcelistKey,
                KeyExistedBefore = false,
                KeyExistedAfter = true
            });
        }

        string entryValue = $"{normalizedId};{updateUrl}";
        var existingEntries = ReadOrderedForcelistRawEntries(hive, view, forcelistKey);

        int existingIndex = existingEntries.FindIndex(x =>
            x.ParsedExtensionId != null &&
            string.Equals(x.ParsedExtensionId, normalizedId, StringComparison.OrdinalIgnoreCase));

        if (existingIndex >= 0)
        {
            var current = existingEntries[existingIndex];
            existingEntries[existingIndex] = current with { RawValue = entryValue };
        }
        else
        {
            existingEntries.Add(new RawForcelistItem(string.Empty, entryValue, normalizedId));
        }

        RewriteContiguousForcelist(hive, view, forcelistKey, existingEntries, transaction);
    }

    /// <summary>
    /// 从指定来源删除扩展；若来自 ExtensionInstallForcelist，自动重排剩余项为连续正整数。
    /// </summary>
    public bool RemoveExtension(
        BrowserInstance browser,
        string extensionId,
        ProvisionSource source,
        ProvisionTransaction transaction)
    {
        string normalizedId = extensionId.Trim().ToLowerInvariant();

        switch (source)
        {
            case ProvisionSource.UserRegistry:
                return DeleteExtensionSubKey(RegistryHiveKind.CurrentUser, RegistryViewKind.Default, $@"{GetUserExtensionsKey(browser)}\{normalizedId}", transaction);

            case ProvisionSource.SystemRegistry32:
                return DeleteExtensionSubKey(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, $@"{GetMachineExtensionsKey(browser)}\{normalizedId}", transaction);

            case ProvisionSource.SystemRegistry64:
                return DeleteExtensionSubKey(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, $@"{GetMachineExtensionsKey(browser)}\{normalizedId}", transaction);

            case ProvisionSource.MachineForcelist:
                return RemoveFromForcelist(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, GetForcelistKey(browser), normalizedId, transaction);

            case ProvisionSource.UserForcelist:
                return RemoveFromForcelist(RegistryHiveKind.CurrentUser, RegistryViewKind.Default, GetForcelistKey(browser), normalizedId, transaction);

            default:
                return false;
        }
    }

    private void ScanExtensionsKey(
        BrowserInstance browser,
        RegistryHiveKind hive,
        RegistryViewKind view,
        string baseKey,
        ProvisionSource source,
        IReadOnlyDictionary<string, (string Name, string Version)>? localMetadata,
        BrowserAuditResult result)
    {
        foreach (var extId in _registry.GetSubKeyNames(hive, view, baseKey))
        {
            string fullSubKey = $@"{baseKey}\{extId}";
            string? updateUrl = _registry.GetValue(hive, view, fullSubKey, "update_url")?.ToString();
            string? localPath = _registry.GetValue(hive, view, fullSubKey, "path")?.ToString();

            var entry = new ExtensionEntry
            {
                BrowserId = browser.Id,
                BrowserFamily = browser.Family,
                ExtensionId = extId,
                Mode = ProvisionMode.Recommended,
                Source = source,
                UpdateUrl = updateUrl,
                LocalPackagePath = localPath,
                IsEnabled = true
            };

            ApplyLocalMetadata(entry, localMetadata);

            if (!StoreUrlParser.IsValidChromiumId(extId))
            {
                var anomaly = new AuditAnomaly
                {
                    Severity = AnomalySeverity.Warning,
                    Code = "CHR_INVALID_ID",
                    ExtensionId = extId,
                    Message = $"扩展 ID “{extId}” 不是有效的 32 位 a-p 字符串。"
                };
                entry.Anomalies.Add(anomaly);
                result.Anomalies.Add(anomaly);
            }

            if (!string.IsNullOrWhiteSpace(localPath))
            {
                var anomaly = new AuditAnomaly
                {
                    Severity = AnomalySeverity.Error,
                    Code = "CHR_DEPRECATED_LOCAL_PATH",
                    ExtensionId = extId,
                    Message = $"检测到已失效的注册表本地 path 配置（{localPath}）。Windows 版 Chrome/Edge 已禁用 Extensions\\<ID> 本地 path 加载，请迁移为托管离线包策略。"
                };
                entry.Anomalies.Add(anomaly);
                result.Anomalies.Add(anomaly);
            }

            result.Entries.Add(entry);
        }
    }

    private void ScanForcelistKey(
        BrowserInstance browser,
        RegistryHiveKind hive,
        RegistryViewKind view,
        string forcelistKey,
        ProvisionSource source,
        IReadOnlyDictionary<string, (string Name, string Version)>? localMetadata,
        BrowserAuditResult result)
    {
        var valueNames = _registry.GetValueNames(hive, view, forcelistKey)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToList();

        if (valueNames.Count == 0)
        {
            return;
        }

        var numericMap = new SortedDictionary<int, string>();
        foreach (var name in valueNames)
        {
            if (int.TryParse(name, out int idx) && idx > 0)
            {
                numericMap[idx] = name;
            }
            else
            {
                result.Anomalies.Add(new AuditAnomaly
                {
                    Severity = AnomalySeverity.Warning,
                    Code = "FORCELIST_NON_NUMERIC_KEY",
                    Message = $"ExtensionInstallForcelist 中存在非正整数键名 “{name}”，浏览器将忽略该项。"
                });
            }
        }

        // 检查从 1 开始的连续性（如缺少 "2" 会导致 "3" 及之后所有项被浏览器忽略）
        int expected = 1;
        int? firstMissingIndex = null;
        foreach (var idx in numericMap.Keys)
        {
            if (idx != expected && firstMissingIndex == null)
            {
                firstMissingIndex = expected;
                result.Anomalies.Add(new AuditAnomaly
                {
                    Severity = AnomalySeverity.Error,
                    Code = "FORCELIST_INDEX_GAP",
                    Message = $"ExtensionInstallForcelist 存在索引断号（缺少 \"{expected}\"），序号 \"{idx}\" 及后续强制策略将被浏览器忽略。",
                    RemediationHint = "执行一次重排或编辑任一强制条目即可自动修复连续编号。"
                });
                break;
            }
            expected++;
        }

        foreach (var (idx, name) in numericMap)
        {
            string raw = _registry.GetValue(hive, view, forcelistKey, name)?.ToString() ?? string.Empty;
            var (extId, updateUrl) = ParseForcelistRaw(raw);
            bool isOffline = updateUrl != null && updateUrl.StartsWith("file:///", StringComparison.OrdinalIgnoreCase);

            var entry = new ExtensionEntry
            {
                BrowserId = browser.Id,
                BrowserFamily = browser.Family,
                ExtensionId = extId,
                Mode = isOffline ? ProvisionMode.OfflinePackage : ProvisionMode.ForceInstalled,
                Source = source,
                UpdateUrl = updateUrl,
                ForcelistIndex = idx,
                IsEnabled = true
            };

            ApplyLocalMetadata(entry, localMetadata);

            if (firstMissingIndex != null && idx > firstMissingIndex.Value)
            {
                entry.Anomalies.Add(new AuditAnomaly
                {
                    Severity = AnomalySeverity.Error,
                    Code = "FORCELIST_SHADOWED_BY_GAP",
                    ExtensionId = extId,
                    Message = $"受前面索引断号（缺少 \"{firstMissingIndex.Value}\"）影响，此项当前未生效。"
                });
            }

            if (!StoreUrlParser.IsValidChromiumId(extId))
            {
                var anomaly = new AuditAnomaly
                {
                    Severity = AnomalySeverity.Error,
                    Code = "FORCELIST_INVALID_ID",
                    ExtensionId = extId,
                    Message = $"Forcelist 条目 #{idx} 的扩展 ID 格式错误：“{raw}”。"
                };
                entry.Anomalies.Add(anomaly);
                result.Anomalies.Add(anomaly);
            }

            if (isOffline && updateUrl != null)
            {
                try
                {
                    string localXmlPath = new Uri(updateUrl).LocalPath;
                    entry.LocalPackagePath = localXmlPath;
                    if (!File.Exists(localXmlPath))
                    {
                        var anomaly = new AuditAnomaly
                        {
                            Severity = AnomalySeverity.Error,
                            Code = "FORCELIST_MISSING_UPDATES_XML",
                            ExtensionId = extId,
                            Message = $"本地 updates.xml 不存在：{localXmlPath}"
                        };
                        entry.Anomalies.Add(anomaly);
                        result.Anomalies.Add(anomaly);
                    }
                }
                catch
                {
                    // 忽略非法 file URI
                }
            }

            result.Entries.Add(entry);
        }
    }

    private void AuditBlockingAndAdvancedPolicies(
        BrowserInstance browser,
        IReadOnlyDictionary<string, (string Name, string Version)>? localMetadata,
        BrowserAuditResult result)
    {
        string policyRoot = GetPolicyRootKey(browser);

        foreach (var (hive, view) in new[]
        {
            (RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64),
            (RegistryHiveKind.CurrentUser, RegistryViewKind.Default)
        })
        {
            // BlockExternalExtensions == 1
            var blockExternal = _registry.GetValue(hive, view, policyRoot, "BlockExternalExtensions");
            if (blockExternal != null && int.TryParse(blockExternal.ToString(), out int bVal) && bVal == 1)
            {
                result.HasBlockingPolicy = true;
                result.Anomalies.Add(new AuditAnomaly
                {
                    Severity = AnomalySeverity.Warning,
                    Code = "POLICY_BLOCK_EXTERNAL_EXTENSIONS",
                    Message = $@"{hive}\{policyRoot}\BlockExternalExtensions = 1，所有“推荐预装”外部注册表扩展将被浏览器阻止。"
                });
            }

            // ExtensionInstallBlocklist == "*"
            string blocklistKey = GetBlocklistKey(browser);
            foreach (var vName in _registry.GetValueNames(hive, view, blocklistKey))
            {
                var blockedId = _registry.GetValue(hive, view, blocklistKey, vName)?.ToString();
                if (string.Equals(blockedId, "*", StringComparison.Ordinal))
                {
                    result.HasBlockingPolicy = true;
                    result.Anomalies.Add(new AuditAnomaly
                    {
                        Severity = AnomalySeverity.Warning,
                        Code = "POLICY_BLOCKLIST_WILDCARD",
                        Message = $@"{hive}\{blocklistKey} 存在全局通配符阻断 ""*""，未列入 Allowlist 或 Forcelist 的扩展将无法安装。"
                    });
                }
            }

            // ExtensionSettings (JSON string) 只读解析
            string? extSettingsJson = _registry.GetValue(hive, view, policyRoot, "ExtensionSettings")?.ToString();
            if (!string.IsNullOrWhiteSpace(extSettingsJson))
            {
                ParseReadOnlyExtensionSettings(browser, extSettingsJson, localMetadata, result);
            }
        }
    }

    private static void ParseReadOnlyExtensionSettings(
        BrowserInstance browser,
        string json,
        IReadOnlyDictionary<string, (string Name, string Version)>? localMetadata,
        BrowserAuditResult result)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string modeStr = prop.Value.ValueKind == JsonValueKind.Object &&
                                 prop.Value.TryGetProperty("installation_mode", out var modeEl)
                    ? modeEl.GetString() ?? string.Empty
                    : string.Empty;

                if (prop.Name == "*")
                {
                    if (string.Equals(modeStr, "blocked", StringComparison.OrdinalIgnoreCase))
                    {
                        result.HasBlockingPolicy = true;
                        result.Anomalies.Add(new AuditAnomaly
                        {
                            Severity = AnomalySeverity.Warning,
                            Code = "EXT_SETTINGS_WILDCARD_BLOCKED",
                            Message = "ExtensionSettings 策略对 \"*\" 设为 blocked（优先级高于 Forcelist），请注意策略冲突。"
                        });
                    }
                    continue;
                }

                string? updateUrl = prop.Value.ValueKind == JsonValueKind.Object &&
                                    prop.Value.TryGetProperty("update_url", out var urlEl)
                    ? urlEl.GetString()
                    : null;

                var entry = new ExtensionEntry
                {
                    BrowserId = browser.Id,
                    BrowserFamily = browser.Family,
                    ExtensionId = prop.Name,
                    Mode = string.Equals(modeStr, "force_installed", StringComparison.OrdinalIgnoreCase)
                        ? ProvisionMode.ForceInstalled
                        : ProvisionMode.Recommended,
                    Source = ProvisionSource.ChromiumExtensionSettings,
                    UpdateUrl = updateUrl,
                    IsEnabled = !string.Equals(modeStr, "blocked", StringComparison.OrdinalIgnoreCase),
                    IsReadOnlyExternal = true
                };
                ApplyLocalMetadata(entry, localMetadata);
                result.Entries.Add(entry);
            }
        }
        catch (Exception ex)
        {
            result.Anomalies.Add(new AuditAnomaly
            {
                Severity = AnomalySeverity.Warning,
                Code = "EXT_SETTINGS_PARSE_WARN",
                Message = $"只读解析 ExtensionSettings JSON 时出错：{ex.Message}"
            });
        }
    }

    private bool DeleteExtensionSubKey(
        RegistryHiveKind hive,
        RegistryViewKind view,
        string subKeyPath,
        ProvisionTransaction transaction)
    {
        if (!_registry.KeyExists(hive, view, subKeyPath))
        {
            return false;
        }

        // 先逐项记录键值，确保回滚时能完整重建该扩展键与全部值
        foreach (var valName in _registry.GetValueNames(hive, view, subKeyPath))
        {
            var currentVal = _registry.GetValue(hive, view, subKeyPath, valName);
            var currentKind = _registry.GetValueKind(hive, view, subKeyPath, valName) ?? RegistryValueKindKind.String;
            transaction.Operations.Add(new TransactionOperation
            {
                OperationType = TransactionOperationType.RegistryValueChange,
                Hive = hive,
                View = view,
                KeyPath = subKeyPath,
                ValueName = valName,
                BeforeValue = new RegistryValueSnapshot { Exists = true, Value = currentVal?.ToString(), ValueKind = currentKind },
                AfterValue = new RegistryValueSnapshot { Exists = false }
            });
        }

        _registry.DeleteKeyTree(hive, view, subKeyPath);
        transaction.Operations.Add(new TransactionOperation
        {
            OperationType = TransactionOperationType.RegistryKeyChange,
            Hive = hive,
            View = view,
            KeyPath = subKeyPath,
            KeyExistedBefore = true,
            KeyExistedAfter = false
        });

        return true;
    }

    private bool RemoveFromForcelist(
        RegistryHiveKind hive,
        RegistryViewKind view,
        string forcelistKey,
        string extensionId,
        ProvisionTransaction transaction)
    {
        if (!_registry.KeyExists(hive, view, forcelistKey))
        {
            return false;
        }

        var existingEntries = ReadOrderedForcelistRawEntries(hive, view, forcelistKey);
        int removed = existingEntries.RemoveAll(x =>
            x.ParsedExtensionId != null &&
            string.Equals(x.ParsedExtensionId, extensionId, StringComparison.OrdinalIgnoreCase));

        if (removed == 0)
        {
            return false;
        }

        RewriteContiguousForcelist(hive, view, forcelistKey, existingEntries, transaction);
        return true;
    }

    private sealed record RawForcelistItem(string OriginalValueName, string RawValue, string? ParsedExtensionId);

    private List<RawForcelistItem> ReadOrderedForcelistRawEntries(
        RegistryHiveKind hive,
        RegistryViewKind view,
        string forcelistKey)
    {
        var list = new List<(int SortOrder, RawForcelistItem Item)>();
        foreach (var name in _registry.GetValueNames(hive, view, forcelistKey))
        {
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            string raw = _registry.GetValue(hive, view, forcelistKey, name)?.ToString() ?? string.Empty;
            var (extId, _) = ParseForcelistRaw(raw);
            int sortOrder = int.TryParse(name, out int idx) && idx > 0 ? idx : int.MaxValue;
            list.Add((sortOrder, new RawForcelistItem(name, raw, extId)));
        }

        return list
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Item.OriginalValueName, StringComparer.Ordinal)
            .Select(x => x.Item)
            .ToList();
    }

    private void RewriteContiguousForcelist(
        RegistryHiveKind hive,
        RegistryViewKind view,
        string forcelistKey,
        List<RawForcelistItem> targetEntries,
        ProvisionTransaction transaction)
    {
        var existingNames = _registry.GetValueNames(hive, view, forcelistKey)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToList();

        // 1. 写入连续正整数键 "1" .. "N"
        for (int i = 0; i < targetEntries.Count; i++)
        {
            string keyName = (i + 1).ToString();
            SetValueWithLog(hive, view, forcelistKey, keyName, targetEntries[i].RawValue, RegistryValueKindKind.String, transaction);
        }

        // 2. 清除多余的旧键名（如缩容后的尾部索引或原断号残留键）
        var targetKeyNames = Enumerable.Range(1, targetEntries.Count)
            .Select(i => i.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var oldName in existingNames)
        {
            if (!targetKeyNames.Contains(oldName))
            {
                DeleteValueWithLog(hive, view, forcelistKey, oldName, transaction);
            }
        }
    }

    private void SetValueWithLog(
        RegistryHiveKind hive,
        RegistryViewKind view,
        string keyPath,
        string valueName,
        string newValue,
        RegistryValueKindKind kind,
        ProvisionTransaction transaction)
    {
        var existing = _registry.GetValue(hive, view, keyPath, valueName);
        var existingKind = _registry.GetValueKind(hive, view, keyPath, valueName);

        if (existing != null && string.Equals(existing.ToString(), newValue, StringComparison.Ordinal))
        {
            return;
        }

        _registry.SetValue(hive, view, keyPath, valueName, newValue, kind);
        transaction.Operations.Add(new TransactionOperation
        {
            OperationType = TransactionOperationType.RegistryValueChange,
            Hive = hive,
            View = view,
            KeyPath = keyPath,
            ValueName = valueName,
            BeforeValue = existing == null
                ? new RegistryValueSnapshot { Exists = false }
                : new RegistryValueSnapshot { Exists = true, Value = existing.ToString(), ValueKind = existingKind ?? RegistryValueKindKind.String },
            AfterValue = new RegistryValueSnapshot { Exists = true, Value = newValue, ValueKind = kind }
        });
    }

    private void DeleteValueWithLog(
        RegistryHiveKind hive,
        RegistryViewKind view,
        string keyPath,
        string valueName,
        ProvisionTransaction transaction)
    {
        var existing = _registry.GetValue(hive, view, keyPath, valueName);
        if (existing == null)
        {
            return;
        }

        var existingKind = _registry.GetValueKind(hive, view, keyPath, valueName) ?? RegistryValueKindKind.String;
        _registry.DeleteValue(hive, view, keyPath, valueName);
        transaction.Operations.Add(new TransactionOperation
        {
            OperationType = TransactionOperationType.RegistryValueChange,
            Hive = hive,
            View = view,
            KeyPath = keyPath,
            ValueName = valueName,
            BeforeValue = new RegistryValueSnapshot { Exists = true, Value = existing.ToString(), ValueKind = existingKind },
            AfterValue = new RegistryValueSnapshot { Exists = false }
        });
    }

    private static (string ExtensionId, string? UpdateUrl) ParseForcelistRaw(string raw)
    {
        int sep = raw.IndexOf(';');
        if (sep < 0)
        {
            return (raw.Trim(), null);
        }

        return (raw[..sep].Trim(), raw[(sep + 1)..].Trim());
    }

    private static void ApplyLocalMetadata(
        ExtensionEntry entry,
        IReadOnlyDictionary<string, (string Name, string Version)>? localMetadata)
    {
        if (localMetadata != null && localMetadata.TryGetValue(entry.ExtensionId, out var meta))
        {
            entry.Name = meta.Name;
            entry.Version = meta.Version;
        }
    }
}
