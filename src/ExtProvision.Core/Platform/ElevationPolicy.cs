using ExtProvision.Core.Models;
using ExtProvision.Core.Storage;

namespace ExtProvision.Core.Platform;

/// <summary>
/// 全项目唯一的权限判定策略（GUI 与 CLI 共用），精确判定写操作是否涉及受保护位置并需要 UAC 提权。
/// </summary>
public sealed class ElevationPolicy
{
    private readonly Func<string, bool> _isProtectedPath;

    public ElevationPolicy(Func<string, bool>? isProtectedPathOverride = null)
    {
        _isProtectedPath = isProtectedPathOverride ?? DefaultIsPathProtected;
    }

    /// <summary>
    /// 判断指定磁盘路径是否位于受 Windows UAC 保护的系统目录（Program Files / ProgramData / Windows）。
    /// </summary>
    public bool IsPathProtected(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return _isProtectedPath(path);
    }

    /// <summary>
    /// 在线商店添加/更新操作是否需要管理员权限。
    /// </summary>
    public bool RequiresElevationForOnlineWrite(BrowserInstance browser, ProvisionMode mode, bool useMachineScope)
    {
        if (browser.Family == BrowserFamily.Firefox)
        {
            return IsPathProtected(browser.InstallDirectory);
        }

        return mode != ProvisionMode.Recommended || useMachineScope;
    }

    /// <summary>
    /// 本地离线包部署操作是否需要管理员权限。
    /// </summary>
    public bool RequiresElevationForOfflineDeploy(BrowserInstance browser, AppPaths paths)
    {
        if (IsPathProtected(paths.ManagedPackagesRoot))
        {
            return true;
        }

        if (browser.Family == BrowserFamily.Firefox)
        {
            return IsPathProtected(browser.InstallDirectory);
        }

        // Chromium 离线部署写入 HKLM\SOFTWARE\Policies\...\ExtensionInstallForcelist
        return true;
    }

    /// <summary>
    /// 对已存在扩展卡片执行切换模式、停用、启用或删除时是否需要管理员权限。
    /// </summary>
    public bool RequiresElevationForEntryAction(BrowserInstance browser, ExtensionEntry entry, string action)
    {
        if (entry.IsReadOnlyExternal)
        {
            return false;
        }

        // 删除或修改已停用条目仅读写 %LocalAppData%\ExtProvision\disabled-entries.json
        if (entry.Source == ProvisionSource.DisabledLocalStore || !entry.IsEnabled)
        {
            if (string.Equals(action, "Delete", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(action, "SwitchMode", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.Equals(action, "Enable", StringComparison.OrdinalIgnoreCase))
            {
                if (browser.Family == BrowserFamily.Firefox)
                {
                    return IsPathProtected(browser.InstallDirectory);
                }

                return entry.Mode != ProvisionMode.Recommended;
            }
        }

        if (browser.Family == BrowserFamily.Firefox || entry.Source == ProvisionSource.FirefoxPoliciesJson)
        {
            return IsPathProtected(browser.InstallDirectory);
        }

        // Chromium 源层级为 HKLM 或 Forcelist 时，任何写删改均涉及 HKLM
        if (entry.Source is ProvisionSource.SystemRegistry32
            or ProvisionSource.SystemRegistry64
            or ProvisionSource.MachineForcelist)
        {
            return true;
        }

        // 当前源为 HKCU (UserRegistry / UserForcelist)
        if (string.Equals(action, "SwitchMode", StringComparison.OrdinalIgnoreCase))
        {
            // 推荐预装 -> 强制静默 需写入 HKLM\Policies
            return entry.Mode == ProvisionMode.Recommended;
        }

        // Disable / Delete 纯 HKCU 条目无需 UAC
        return false;
    }

    /// <summary>
    /// 回滚指定结构化事务时是否需要管理员权限（逐条扫描事务中的原子操作）。
    /// </summary>
    public bool RequiresElevationForTransaction(ProvisionTransaction transaction)
    {
        foreach (var op in transaction.Operations)
        {
            switch (op.OperationType)
            {
                case TransactionOperationType.RegistryValueChange:
                case TransactionOperationType.RegistryKeyChange:
                    if (op.Hive == RegistryHiveKind.LocalMachine)
                    {
                        return true;
                    }
                    break;

                case TransactionOperationType.FirefoxPolicyEntryChange:
                    if (IsPathProtected(op.PolicyFilePath))
                    {
                        return true;
                    }
                    break;

                case TransactionOperationType.FileCopyOrReplace:
                    if (IsPathProtected(op.TargetFilePath))
                    {
                        return true;
                    }
                    break;
            }
        }

        return false;
    }

    /// <summary>
    /// 应用配置快照是否需要管理员权限。
    /// </summary>
    public bool RequiresElevationForSnapshot(
        ProvisionSnapshot snapshot,
        IReadOnlyList<BrowserInstance> browsers,
        AppPaths paths,
        SnapshotApplyMode applyMode = SnapshotApplyMode.Merge)
    {
        if (snapshot.Items.Any(i => i.Mode == ProvisionMode.OfflinePackage) &&
            IsPathProtected(paths.ManagedPackagesRoot))
        {
            return true;
        }

        foreach (var item in snapshot.Items)
        {
            if (item.BrowserFamily == BrowserFamily.Firefox)
            {
                var ff = browsers.FirstOrDefault(b => b.Family == BrowserFamily.Firefox && b.Channel == item.BrowserChannel)
                    ?? browsers.FirstOrDefault(b => b.Family == BrowserFamily.Firefox);
                if (ff != null && IsPathProtected(ff.InstallDirectory))
                {
                    return true;
                }
                continue;
            }

            if (item.Mode != ProvisionMode.Recommended ||
                item.PreferredScope is ProvisionSource.SystemRegistry32
                    or ProvisionSource.SystemRegistry64
                    or ProvisionSource.MachineForcelist)
            {
                return true;
            }
        }

        if (applyMode == SnapshotApplyMode.Overwrite)
        {
            // 覆盖模式下可能移除现有的 HKLM 或 Program Files Firefox 策略
            return snapshot.Items.Any(i => i.BrowserFamily != BrowserFamily.Firefox) ||
                   browsers.Any(b => b.Family == BrowserFamily.Firefox && IsPathProtected(b.InstallDirectory));
        }

        return false;
    }

    private static bool DefaultIsPathProtected(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return true;
        }

        string[] protectedRoots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        };

        foreach (var root in protectedRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Equals(normRoot, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
