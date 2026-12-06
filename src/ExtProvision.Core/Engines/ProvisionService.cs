using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Platform;
using ExtProvision.Core.Storage;

namespace ExtProvision.Core.Engines;

/// <summary>
/// 统一扩展预装与生命周期编排服务（整合前置环境校验、双引擎读写、停用暂存与事务回滚）。
/// </summary>
public sealed class ProvisionService
{
    public IRegistryStore Registry { get; }
    public AppPaths Paths { get; }
    public DeviceManagementDetector DeviceDetector { get; }
    public BrowserDetector BrowserDetector { get; }
    public TransactionManager Transactions { get; }
    public DisabledStateStore DisabledStore { get; }
    public PackageHostManager PackageHost { get; }
    public ChromiumRegistryEngine ChromiumEngine { get; }
    public FirefoxPolicyEngine FirefoxEngine { get; }

    public ProvisionService(
        IRegistryStore? registry = null,
        AppPaths? paths = null,
        Func<(bool IsDomainJoined, string? DomainName)>? adJoinProbe = null)
    {
        Registry = registry ?? new WindowsRegistryStore();
        Paths = paths ?? new AppPaths();
        DeviceDetector = new DeviceManagementDetector(Registry, adJoinProbe);
        BrowserDetector = new BrowserDetector(Registry, Paths);
        Transactions = new TransactionManager(Paths);
        DisabledStore = new DisabledStateStore(Paths);
        PackageHost = new PackageHostManager(Paths, Transactions);
        ChromiumEngine = new ChromiumRegistryEngine(Registry);
        FirefoxEngine = new FirefoxPolicyEngine(Registry);
    }

    public DeviceManagementStatus DetectDeviceStatus() => DeviceDetector.Detect();

    /// <summary>
    /// 审计指定浏览器当前已配置与已停用的扩展条目。
    /// </summary>
    public BrowserAuditResult AuditBrowser(BrowserInstance browser)
    {
        var localMeta = BrowserDetector.ReadLocalProfileMetadata(browser);
        var result = browser.Family == BrowserFamily.Firefox
            ? FirefoxEngine.Audit(browser, localMeta)
            : ChromiumEngine.Audit(browser, localMeta);

        foreach (var disabled in DisabledStore.GetForBrowser(browser.Id))
        {
            result.Entries.Add(new ExtensionEntry
            {
                BrowserId = browser.Id,
                BrowserFamily = browser.Family,
                ExtensionId = disabled.ExtensionId,
                Name = disabled.Name,
                Version = disabled.Version,
                Mode = disabled.Mode,
                Source = ProvisionSource.DisabledLocalStore,
                UpdateUrl = disabled.UpdateUrl,
                LocalPackagePath = disabled.LocalPackagePath,
                LocalPackageSha256 = disabled.LocalPackageSha256,
                IsAmoSigned = disabled.IsAmoSigned,
                IsEnabled = false
            });
        }

        return result;
    }

    /// <summary>
    /// 添加或更新商店扩展配置。
    /// </summary>
    public ProvisionOperationResult AddOrUpdateOnlineExtension(
        BrowserInstance browser,
        string extensionId,
        string updateOrInstallUrl,
        ProvisionMode mode,
        bool useMachineScopeForRecommended = false,
        string actor = "GUI")
    {
        var deviceStatus = DetectDeviceStatus();
        var warnings = new List<string>();

        if (browser.Family == BrowserFamily.Firefox)
        {
            if (!StoreUrlParser.IsValidGeckoId(extensionId))
            {
                return ProvisionOperationResult.Fail($"无效的 Firefox Gecko ID：{extensionId}");
            }

            if (FirefoxEngine.HasRegistryPolicyOverride())
            {
                warnings.Add("警告：检测到 HKLM\\SOFTWARE\\Policies\\Mozilla\\Firefox 注册表项存在，Firefox 当前会忽略 policies.json。");
            }
        }
        else
        {
            if (!StoreUrlParser.IsValidChromiumId(extensionId))
            {
                return ProvisionOperationResult.Fail($"无效的 32 位 Chromium 扩展 ID：{extensionId}");
            }

            if (mode == ProvisionMode.ForceInstalled && !IsOfficialStoreUrlForFamily(browser.Family, updateOrInstallUrl))
            {
                bool managed = browser.Family == BrowserFamily.Chrome
                    ? deviceStatus.IsManagedForChromeOffStore
                    : deviceStatus.IsManagedForEdgeOffStore;

                if (!managed)
                {
                    return ProvisionOperationResult.Fail(
                        $"{browser.DisplayName} 在非托管个人设备上会忽略非官方商店（{updateOrInstallUrl}）的强制安装策略，请改用官方商店 URL 或在 AD 域 / MDM 托管主机运行。",
                        blockedByEnvironment: true);
                }
            }
        }

        var tx = Transactions.CreateTransaction($"添加/更新扩展 {extensionId} ({mode})", browser.Id, actor);
        ApplyOnlineInternal(browser, extensionId, updateOrInstallUrl, mode, useMachineScopeForRecommended, tx);
        DisabledStore.Remove(browser.Id, extensionId);
        Transactions.Commit(tx);

        return ProvisionOperationResult.Ok($"已写入 {browser.DisplayName} 扩展配置：{extensionId}。", tx.TransactionId, warnings);
    }

    /// <summary>
    /// 部署本地 .crx / .xpi 离线包（自动校验托管环境与 AMO 签名门槛）。
    /// </summary>
    public ProvisionOperationResult DeployOfflinePackage(
        BrowserInstance browser,
        ParsedPackage parsedPackage,
        bool forceInstalledForFirefox = true,
        string actor = "GUI")
    {
        var deviceStatus = DetectDeviceStatus();
        var warnings = new List<string>();

        if (browser.Family is BrowserFamily.Chrome or BrowserFamily.Edge)
        {
            if (parsedPackage.PackageKind != "crx")
            {
                return ProvisionOperationResult.Fail($"目标浏览器 {browser.DisplayName} 仅支持 .crx 安装包。");
            }

            bool managed = browser.Family == BrowserFamily.Chrome
                ? deviceStatus.IsManagedForChromeOffStore
                : deviceStatus.IsManagedForEdgeOffStore;

            if (!managed)
            {
                return ProvisionOperationResult.Fail(
                    $"当前设备处于非托管个人环境，{browser.DisplayName} 禁止通过策略强制加载非官方商店本地 .crx 包（需加入 AD 域、Entra ID / MDM 或配置 Chrome Enterprise Core）。",
                    blockedByEnvironment: true);
            }
        }
        else
        {
            if (parsedPackage.PackageKind != "xpi")
            {
                return ProvisionOperationResult.Fail($"Firefox 仅支持 .xpi 安装包。");
            }

            if (parsedPackage.IsAmoSigned == false)
            {
                if (browser.Channel == BrowserChannel.Stable)
                {
                    return ProvisionOperationResult.Fail(
                        "Firefox Release 发行版强制要求扩展具备 AMO 签名（含 unlisted 私发签名），未签名 .xpi 将被拒绝加载。请改用签名包或切换至 Firefox ESR / Developer 版。",
                        blockedByEnvironment: true);
                }

                warnings.Add("提示：该 .xpi 未检测到 AMO 签名，仅在非 Release 版本且关闭 xpinstall.signatures.required 时可加载。");
            }

            if (FirefoxEngine.HasRegistryPolicyOverride())
            {
                warnings.Add("警告：检测到 HKLM\\SOFTWARE\\Policies\\Mozilla\\Firefox 存在，policies.json 当前被注册表策略屏蔽。");
            }
        }

        var tx = Transactions.CreateTransaction($"部署本地离线包 {parsedPackage.Name} ({parsedPackage.ExtensionId})", browser.Id, actor);
        var hosted = PackageHost.HostPackage(browser.Family, parsedPackage, tx);

        if (browser.Family == BrowserFamily.Firefox)
        {
            FirefoxEngine.UpsertPolicyEntry(
                browser,
                parsedPackage.ExtensionId,
                ProvisionMode.OfflinePackage,
                hosted.InstallOrUpdateUrl,
                tx,
                forceWhenOffline: forceInstalledForFirefox);
        }
        else
        {
            ChromiumEngine.UpsertForcelistExtension(browser, parsedPackage.ExtensionId, hosted.InstallOrUpdateUrl, tx);
        }

        DisabledStore.Remove(browser.Id, parsedPackage.ExtensionId);
        Transactions.Commit(tx);

        return ProvisionOperationResult.Ok(
            $"已托管离线包至 {hosted.HostedPackagePath} 并写入 {browser.DisplayName} 策略。",
            tx.TransactionId,
            warnings);
    }

    /// <summary>
    /// 在“推荐预装”与“强制静默”模式间切换。
    /// </summary>
    public ProvisionOperationResult SwitchMode(
        BrowserInstance browser,
        ExtensionEntry entry,
        ProvisionMode targetMode,
        string actor = "GUI")
    {
        if (entry.IsReadOnlyExternal)
        {
            return ProvisionOperationResult.Fail("ExtensionSettings 来源条目为只读审计项，请通过对应策略源修改。");
        }

        if (!entry.IsEnabled)
        {
            var disabled = DisabledStore.Find(browser.Id, entry.ExtensionId);
            if (disabled == null)
            {
                return ProvisionOperationResult.Fail("未找到对应停用记录。");
            }

            disabled.Mode = targetMode;
            DisabledStore.SaveDisabled(disabled);
            return ProvisionOperationResult.Ok($"已更新已停用条目 {entry.ExtensionId} 的目标模式为 {targetMode}。");
        }

        string url = !string.IsNullOrWhiteSpace(entry.UpdateUrl)
            ? entry.UpdateUrl
            : DefaultStoreUrl(browser.Family, entry.ExtensionId);

        if (browser.Family is BrowserFamily.Chrome or BrowserFamily.Edge &&
            targetMode == ProvisionMode.ForceInstalled &&
            !IsOfficialStoreUrlForFamily(browser.Family, url))
        {
            var deviceStatus = DetectDeviceStatus();
            bool managed = browser.Family == BrowserFamily.Chrome
                ? deviceStatus.IsManagedForChromeOffStore
                : deviceStatus.IsManagedForEdgeOffStore;
            if (!managed)
            {
                return ProvisionOperationResult.Fail(
                    $"非托管环境下无法将非官方商店扩展 {entry.ExtensionId} 切换为强制静默模式。",
                    blockedByEnvironment: true);
            }
        }

        var tx = Transactions.CreateTransaction($"切换扩展 {entry.ExtensionId} 模式为 {targetMode}", browser.Id, actor);

        if (browser.Family == BrowserFamily.Firefox)
        {
            FirefoxEngine.UpsertPolicyEntry(browser, entry.ExtensionId, targetMode, url, tx);
        }
        else
        {
            ChromiumEngine.RemoveExtension(browser, entry.ExtensionId, entry.Source, tx);
            if (targetMode == ProvisionMode.Recommended)
            {
                bool useMachine = entry.Source is ProvisionSource.SystemRegistry32 or ProvisionSource.SystemRegistry64;
                ChromiumEngine.WriteRecommendedExtension(browser, entry.ExtensionId, url, useMachine, tx);
            }
            else
            {
                ChromiumEngine.UpsertForcelistExtension(browser, entry.ExtensionId, url, tx);
            }
        }

        Transactions.Commit(tx);
        return ProvisionOperationResult.Ok($"已将 {entry.ExtensionId} 切换为 {targetMode}。", tx.TransactionId);
    }

    /// <summary>
    /// 停用扩展：转存完整配置到本地停用状态库并从生效注册表/policies.json 中移除。
    /// </summary>
    public ProvisionOperationResult DisableExtension(BrowserInstance browser, ExtensionEntry entry, string actor = "GUI")
    {
        if (!entry.IsEnabled)
        {
            return ProvisionOperationResult.Ok($"扩展 {entry.ExtensionId} 已处于停用状态。");
        }

        if (entry.IsReadOnlyExternal)
        {
            return ProvisionOperationResult.Fail("ExtensionSettings 来源条目为只读审计项，不支持直接停用。");
        }

        var tx = Transactions.CreateTransaction($"停用扩展 {entry.ExtensionId}", browser.Id, actor);
        bool removed = browser.Family == BrowserFamily.Firefox
            ? FirefoxEngine.RemovePolicyEntry(browser, entry.ExtensionId, tx)
            : ChromiumEngine.RemoveExtension(browser, entry.ExtensionId, entry.Source, tx);

        if (!removed)
        {
            return ProvisionOperationResult.Fail($"未能在生效配置中找到扩展 {entry.ExtensionId}。");
        }

        DisabledStore.SaveDisabled(new DisabledEntryRecord
        {
            BrowserId = browser.Id,
            BrowserFamily = browser.Family,
            ExtensionId = entry.ExtensionId,
            Name = entry.Name,
            Version = entry.Version,
            Mode = entry.Mode,
            OriginalSource = entry.Source,
            UpdateUrl = entry.UpdateUrl,
            LocalPackagePath = entry.LocalPackagePath,
            LocalPackageSha256 = entry.LocalPackageSha256,
            IsAmoSigned = entry.IsAmoSigned,
            DisabledAtUtc = DateTimeOffset.UtcNow
        });

        Transactions.Commit(tx);
        return ProvisionOperationResult.Ok($"已停用扩展 {entry.ExtensionId}（原配置已暂存，可随时恢复启用）。", tx.TransactionId);
    }

    /// <summary>
    /// 重新启用处于停用状态库的扩展条目。
    /// </summary>
    public ProvisionOperationResult EnableExtension(BrowserInstance browser, string extensionId, string actor = "GUI")
    {
        var record = DisabledStore.Find(browser.Id, extensionId);
        if (record == null)
        {
            return ProvisionOperationResult.Fail($"在停用库中未找到扩展 {extensionId}。");
        }

        string url = !string.IsNullOrWhiteSpace(record.UpdateUrl)
            ? record.UpdateUrl
            : DefaultStoreUrl(browser.Family, record.ExtensionId);

        var tx = Transactions.CreateTransaction($"恢复启用扩展 {extensionId}", browser.Id, actor);
        if (browser.Family == BrowserFamily.Firefox)
        {
            FirefoxEngine.UpsertPolicyEntry(browser, record.ExtensionId, record.Mode, url, tx);
        }
        else if (record.Mode == ProvisionMode.Recommended)
        {
            bool useMachine = record.OriginalSource is ProvisionSource.SystemRegistry32 or ProvisionSource.SystemRegistry64;
            ChromiumEngine.WriteRecommendedExtension(browser, record.ExtensionId, url, useMachine, tx);
        }
        else
        {
            ChromiumEngine.UpsertForcelistExtension(browser, record.ExtensionId, url, tx);
        }

        DisabledStore.Remove(browser.Id, extensionId);
        Transactions.Commit(tx);
        return ProvisionOperationResult.Ok($"已重新启用扩展 {extensionId}。", tx.TransactionId);
    }

    /// <summary>
    /// 彻底删除扩展（同时移除生效配置与停用暂存库）。
    /// </summary>
    public ProvisionOperationResult DeleteExtension(BrowserInstance browser, ExtensionEntry entry, string actor = "GUI")
    {
        if (entry.IsReadOnlyExternal)
        {
            return ProvisionOperationResult.Fail("ExtensionSettings 来源条目为只读审计项，不支持直接删除。");
        }

        if (!entry.IsEnabled)
        {
            DisabledStore.Remove(browser.Id, entry.ExtensionId);
            return ProvisionOperationResult.Ok($"已从停用暂存库彻底移除 {entry.ExtensionId}。");
        }

        var tx = Transactions.CreateTransaction($"删除扩展 {entry.ExtensionId}", browser.Id, actor);
        bool removed = browser.Family == BrowserFamily.Firefox
            ? FirefoxEngine.RemovePolicyEntry(browser, entry.ExtensionId, tx)
            : ChromiumEngine.RemoveExtension(browser, entry.ExtensionId, entry.Source, tx);

        DisabledStore.Remove(browser.Id, entry.ExtensionId);
        if (removed)
        {
            Transactions.Commit(tx);
            return ProvisionOperationResult.Ok($"已删除扩展 {entry.ExtensionId}。", tx.TransactionId);
        }

        return ProvisionOperationResult.Fail($"未能删除扩展 {entry.ExtensionId}。");
    }

    public ProvisionOperationResult RollbackTransaction(string transactionId) =>
        Transactions.Rollback(transactionId, Registry);

    internal void ApplyOnlineInternal(
        BrowserInstance browser,
        string extensionId,
        string updateOrInstallUrl,
        ProvisionMode mode,
        bool useMachineScopeForRecommended,
        ProvisionTransaction tx)
    {
        if (browser.Family == BrowserFamily.Firefox)
        {
            FirefoxEngine.UpsertPolicyEntry(browser, extensionId, mode, updateOrInstallUrl, tx);
            return;
        }

        if (mode == ProvisionMode.Recommended)
        {
            ChromiumEngine.WriteRecommendedExtension(browser, extensionId, updateOrInstallUrl, useMachineScopeForRecommended, tx);
        }
        else
        {
            ChromiumEngine.UpsertForcelistExtension(browser, extensionId, updateOrInstallUrl, tx);
        }
    }

    public static bool IsOfficialStoreUrlForFamily(BrowserFamily family, string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        return family switch
        {
            BrowserFamily.Chrome => url.StartsWith("https://clients2.google.com/service/update2/crx", StringComparison.OrdinalIgnoreCase),
            BrowserFamily.Edge => url.StartsWith("https://edge.microsoft.com/extensionwebstorebase/v1/crx", StringComparison.OrdinalIgnoreCase),
            BrowserFamily.Firefox => url.StartsWith("https://addons.mozilla.org/", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static string DefaultStoreUrl(BrowserFamily family, string extensionId) => family switch
    {
        BrowserFamily.Chrome => StoreUrlParser.ChromeWebStoreUpdateUrl,
        BrowserFamily.Edge => StoreUrlParser.EdgeAddonsUpdateUrl,
        BrowserFamily.Firefox => $"https://addons.mozilla.org/firefox/downloads/latest/{Uri.EscapeDataString(extensionId)}/latest.xpi",
        _ => string.Empty
    };
}
