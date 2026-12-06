using System.IO.Compression;
using System.Text.Json;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;

namespace ExtProvision.Core.Snapshots;

/// <summary>
/// 跨设备配置快照（*.extprovision.json 与 *.extprovision.zip）导出、预览与事务化应用服务。
/// </summary>
public sealed class SnapshotService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly ProvisionService _provision;

    public SnapshotService(ProvisionService provision)
    {
        _provision = provision;
    }

    /// <summary>
    /// 从指定浏览器集合构建当前预装扩展快照。
    /// </summary>
    public ProvisionSnapshot BuildSnapshot(IEnumerable<BrowserInstance> browsers)
    {
        var snapshot = new ProvisionSnapshot
        {
            SchemaVersion = "1.0",
            ExportedAtUtc = DateTimeOffset.UtcNow,
            MachineName = Environment.MachineName
        };

        foreach (var browser in browsers)
        {
            var audit = _provision.AuditBrowser(browser);
            foreach (var entry in audit.Entries)
            {
                if (entry.IsReadOnlyExternal)
                {
                    continue;
                }

                string? packageFileName = null;
                string? sha256 = entry.LocalPackageSha256;

                if (entry.Mode == ProvisionMode.OfflinePackage)
                {
                    string ext = browser.Family == BrowserFamily.Firefox ? ".xpi" : ".crx";
                    string candidate = _provision.PackageHost.FindManagedPackagePath($"{entry.ExtensionId}{ext}")
                        ?? entry.LocalPackagePath
                        ?? string.Empty;

                    if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate) &&
                        !candidate.EndsWith(".updates.xml", StringComparison.OrdinalIgnoreCase))
                    {
                        packageFileName = Path.GetFileName(candidate);
                        sha256 ??= PackageParser.ComputeFileSha256(candidate);
                    }
                    else
                    {
                        packageFileName = $"{entry.ExtensionId}{ext}";
                    }
                }

                snapshot.Items.Add(new SnapshotItem
                {
                    BrowserFamily = browser.Family,
                    BrowserChannel = browser.Channel,
                    ExtensionId = entry.ExtensionId,
                    Name = entry.Name,
                    Version = entry.Version,
                    Mode = entry.Mode,
                    PreferredScope = entry.Source,
                    UpdateUrl = entry.UpdateUrl,
                    PackageFileName = packageFileName,
                    PackageSha256 = sha256,
                    IsAmoSigned = entry.IsAmoSigned,
                    IsEnabled = entry.IsEnabled
                });
            }
        }

        return snapshot;
    }

    /// <summary>
    /// 导出快照至 *.extprovision.json 或随附离线包的 *.extprovision.zip。
    /// </summary>
    public void Export(IEnumerable<BrowserInstance> browsers, string outputPath)
    {
        var snapshot = BuildSnapshot(browsers);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (outputPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            using var archive = ZipFile.Open(outputPath, ZipArchiveMode.Create);
            var manifestEntry = archive.CreateEntry("manifest.extprovision.json");
            using (var writer = new StreamWriter(manifestEntry.Open()))
            {
                writer.Write(JsonSerializer.Serialize(snapshot, JsonOptions));
            }

            var addedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in snapshot.Items.Where(i => i.Mode == ProvisionMode.OfflinePackage && !string.IsNullOrWhiteSpace(i.PackageFileName)))
            {
                string? pkgPath = _provision.PackageHost.FindManagedPackagePath(item.PackageFileName!);
                if (pkgPath != null && addedFiles.Add(item.PackageFileName!))
                {
                    archive.CreateEntryFromFile(pkgPath, $"packages/{item.PackageFileName}");
                }
            }
            return;
        }

        File.WriteAllText(outputPath, JsonSerializer.Serialize(snapshot, JsonOptions));
    }

    /// <summary>
    /// 读取 *.extprovision.json 或 *.extprovision.zip（若为 zip 则解压离线包至临时目录）。
    /// </summary>
    public (ProvisionSnapshot Snapshot, string? ExtractedPackagesDir) Load(string inputPath)
    {
        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException("找不到指定的快照文件。", inputPath);
        }

        if (inputPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"ExtProvision_Import_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            using var archive = ZipFile.OpenRead(inputPath);
            var manifestEntry = archive.GetEntry("manifest.extprovision.json")
                ?? archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".extprovision.json", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("快照压缩包内缺少 manifest.extprovision.json。");

            ProvisionSnapshot? snapshot;
            using (var reader = new StreamReader(manifestEntry.Open()))
            {
                snapshot = JsonSerializer.Deserialize<ProvisionSnapshot>(reader.ReadToEnd(), JsonOptions);
            }

            if (snapshot == null)
            {
                throw new InvalidDataException("无法反序列化 manifest.extprovision.json。");
            }

            string pkgDir = Path.Combine(tempDir, "packages");
            Directory.CreateDirectory(pkgDir);
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.StartsWith("packages/", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(entry.Name))
                {
                    entry.ExtractToFile(Path.Combine(pkgDir, entry.Name), overwrite: true);
                }
            }

            return (snapshot, pkgDir);
        }

        var loaded = JsonSerializer.Deserialize<ProvisionSnapshot>(File.ReadAllText(inputPath), JsonOptions)
            ?? throw new InvalidDataException("无法解析配置快照 JSON。");
        return (loaded, null);
    }

    /// <summary>
    /// 导入前校验本机浏览器与环境约束，生成结构化变更预览。
    /// </summary>
    public IReadOnlyList<SnapshotDiffItem> Preview(
        ProvisionSnapshot snapshot,
        IReadOnlyList<BrowserInstance> installedBrowsers,
        string? extractedPackagesDir = null)
    {
        var deviceStatus = _provision.DetectDeviceStatus();
        var auditCache = installedBrowsers.ToDictionary(b => b.Id, b => _provision.AuditBrowser(b));
        var previews = new List<SnapshotDiffItem>();

        foreach (var item in snapshot.Items)
        {
            var target = ResolveTargetBrowser(item, installedBrowsers);
            if (target == null)
            {
                previews.Add(new SnapshotDiffItem
                {
                    Item = item,
                    DiffKind = SnapshotDiffKind.UnsupportedInEnvironment,
                    Reason = $"本机未检测到 {item.BrowserFamily} 浏览器实例。"
                });
                continue;
            }

            if (item.Mode == ProvisionMode.OfflinePackage)
            {
                string? pkgPath = ResolvePackageFile(item, extractedPackagesDir);
                if (pkgPath == null)
                {
                    previews.Add(new SnapshotDiffItem
                    {
                        Item = item,
                        TargetBrowserId = target.Id,
                        DiffKind = SnapshotDiffKind.MissingOfflinePackage,
                        Reason = $"缺失本地离线包文件：{item.PackageFileName ?? item.ExtensionId}（纯 JSON 快照不内嵌安装包，请补齐或改用 .extprovision.zip）。"
                    });
                    continue;
                }

                if (target.Family is BrowserFamily.Chrome or BrowserFamily.Edge)
                {
                    bool managed = target.Family == BrowserFamily.Chrome
                        ? deviceStatus.IsManagedForChromeOffStore
                        : deviceStatus.IsManagedForEdgeOffStore;
                    if (!managed)
                    {
                        previews.Add(new SnapshotDiffItem
                        {
                            Item = item,
                            TargetBrowserId = target.Id,
                            DiffKind = SnapshotDiffKind.UnsupportedInEnvironment,
                            Reason = "非托管个人设备不支持通过策略强制加载 Chromium 本地离线 .crx。"
                        });
                        continue;
                    }
                }
                else if (item.IsAmoSigned == false && target.Channel == BrowserChannel.Stable)
                {
                    previews.Add(new SnapshotDiffItem
                    {
                        Item = item,
                        TargetBrowserId = target.Id,
                        DiffKind = SnapshotDiffKind.UnsupportedInEnvironment,
                        Reason = "Firefox Release 通道禁止加载未签名 .xpi。"
                    });
                    continue;
                }
            }
            else if (item.Mode == ProvisionMode.ForceInstalled &&
                     target.Family is BrowserFamily.Chrome or BrowserFamily.Edge &&
                     !ProvisionService.IsOfficialStoreUrlForFamily(target.Family, item.UpdateUrl))
            {
                bool managed = target.Family == BrowserFamily.Chrome
                    ? deviceStatus.IsManagedForChromeOffStore
                    : deviceStatus.IsManagedForEdgeOffStore;
                if (!managed)
                {
                    previews.Add(new SnapshotDiffItem
                    {
                        Item = item,
                        TargetBrowserId = target.Id,
                        DiffKind = SnapshotDiffKind.UnsupportedInEnvironment,
                        Reason = "非托管设备不支持非官方商店 update_url 的强制安装策略。"
                    });
                    continue;
                }
            }

            var existing = auditCache[target.Id].Entries
                .FirstOrDefault(e => string.Equals(e.ExtensionId, item.ExtensionId, StringComparison.OrdinalIgnoreCase));

            if (existing == null)
            {
                previews.Add(new SnapshotDiffItem
                {
                    Item = item,
                    TargetBrowserId = target.Id,
                    DiffKind = SnapshotDiffKind.Add,
                    Reason = $"将新增至 {target.DisplayName}（{item.Mode}）。"
                });
            }
            else if (existing.Mode == item.Mode &&
                     string.Equals(existing.UpdateUrl, item.UpdateUrl, StringComparison.OrdinalIgnoreCase))
            {
                previews.Add(new SnapshotDiffItem
                {
                    Item = item,
                    TargetBrowserId = target.Id,
                    DiffKind = SnapshotDiffKind.Unchanged,
                    Reason = $"当前 {target.DisplayName} 已存在相同配置。"
                });
            }
            else
            {
                previews.Add(new SnapshotDiffItem
                {
                    Item = item,
                    TargetBrowserId = target.Id,
                    DiffKind = SnapshotDiffKind.Conflict,
                    Reason = $"当前已存在模式 {existing.Mode}，应用快照将更新为 {item.Mode}。"
                });
            }
        }

        return previews;
    }

    /// <summary>
    /// 按预览结果与指定模式（Merge / Overwrite）事务化应用配置快照。
    /// </summary>
    public SnapshotApplyResult Apply(
        ProvisionSnapshot snapshot,
        IReadOnlyList<BrowserInstance> installedBrowsers,
        SnapshotApplyMode applyMode,
        string? extractedPackagesDir = null,
        string actor = "GUI")
    {
        var previews = Preview(snapshot, installedBrowsers, extractedPackagesDir).ToList();
        var tx = _provision.Transactions.CreateTransaction($"应用配置快照 ({applyMode})", actor: actor);
        int applied = 0;
        int skipped = 0;
        int failed = 0;
        var messages = new List<string>();

        if (applyMode == SnapshotApplyMode.Overwrite)
        {
            var touchedFamilies = snapshot.Items.Select(i => i.BrowserFamily).Distinct().ToHashSet();
            foreach (var browser in installedBrowsers.Where(b => touchedFamilies.Contains(b.Family)))
            {
                var current = _provision.AuditBrowser(browser);
                foreach (var existing in current.Entries.Where(e => !e.IsReadOnlyExternal && e.IsEnabled))
                {
                    if (browser.Family == BrowserFamily.Firefox)
                    {
                        _provision.FirefoxEngine.RemovePolicyEntry(browser, existing.ExtensionId, tx);
                    }
                    else
                    {
                        _provision.ChromiumEngine.RemoveExtension(browser, existing.ExtensionId, existing.Source, tx);
                    }
                }
            }
        }

        foreach (var diff in previews)
        {
            if (diff.DiffKind is SnapshotDiffKind.UnsupportedInEnvironment or SnapshotDiffKind.MissingOfflinePackage)
            {
                skipped++;
                messages.Add($"跳过 {diff.Item.ExtensionId}：{diff.Reason}");
                continue;
            }

            if (diff.DiffKind == SnapshotDiffKind.Unchanged && applyMode == SnapshotApplyMode.Merge)
            {
                skipped++;
                continue;
            }

            var target = installedBrowsers.FirstOrDefault(b => b.Id == diff.TargetBrowserId);
            if (target == null)
            {
                failed++;
                continue;
            }

            try
            {
                if (diff.Item.Mode == ProvisionMode.OfflinePackage)
                {
                    string pkgPath = ResolvePackageFile(diff.Item, extractedPackagesDir)!;
                    var parsed = PackageParser.Parse(pkgPath);
                    var hosted = _provision.PackageHost.HostPackage(target.Family, parsed, tx);
                    if (target.Family == BrowserFamily.Firefox)
                    {
                        _provision.FirefoxEngine.UpsertPolicyEntry(target, parsed.ExtensionId, ProvisionMode.OfflinePackage, hosted.InstallOrUpdateUrl, tx);
                    }
                    else
                    {
                        _provision.ChromiumEngine.UpsertForcelistExtension(target, parsed.ExtensionId, hosted.InstallOrUpdateUrl, tx);
                    }
                }
                else
                {
                    string url = !string.IsNullOrWhiteSpace(diff.Item.UpdateUrl)
                        ? diff.Item.UpdateUrl
                        : diff.Item.BrowserFamily switch
                        {
                            BrowserFamily.Chrome => StoreUrlParser.ChromeWebStoreUpdateUrl,
                            BrowserFamily.Edge => StoreUrlParser.EdgeAddonsUpdateUrl,
                            _ => $"https://addons.mozilla.org/firefox/downloads/latest/{Uri.EscapeDataString(diff.Item.ExtensionId)}/latest.xpi"
                        };

                    bool useMachine = diff.Item.PreferredScope is ProvisionSource.SystemRegistry32 or ProvisionSource.SystemRegistry64;
                    _provision.ApplyOnlineInternal(target, diff.Item.ExtensionId, url, diff.Item.Mode, useMachine, tx);
                }

                applied++;
            }
            catch (Exception ex)
            {
                failed++;
                messages.Add($"应用 {diff.Item.ExtensionId} 失败：{ex.Message}");
            }
        }

        _provision.Transactions.Commit(tx);

        var result = new SnapshotApplyResult
        {
            Success = failed == 0,
            AppliedCount = applied,
            SkippedCount = skipped,
            FailedCount = failed,
            TransactionId = tx.Operations.Count > 0 ? tx.TransactionId : null
        };
        result.Messages.AddRange(messages);
        result.PreviewItems.AddRange(previews);
        return result;
    }

    private string? ResolvePackageFile(SnapshotItem item, string? extractedPackagesDir)
    {
        if (string.IsNullOrWhiteSpace(item.PackageFileName))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(extractedPackagesDir))
        {
            string fromZip = Path.Combine(extractedPackagesDir, Path.GetFileName(item.PackageFileName));
            if (File.Exists(fromZip))
            {
                return fromZip;
            }
        }

        return _provision.PackageHost.FindManagedPackagePath(item.PackageFileName);
    }

    private static BrowserInstance? ResolveTargetBrowser(SnapshotItem item, IReadOnlyList<BrowserInstance> installed)
    {
        return installed.FirstOrDefault(b => b.Family == item.BrowserFamily && b.Channel == item.BrowserChannel)
            ?? installed.FirstOrDefault(b => b.Family == item.BrowserFamily);
    }
}
