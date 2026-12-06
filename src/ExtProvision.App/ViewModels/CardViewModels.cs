using System.Windows.Media;
using ExtProvision.Core.Models;
using ExtProvision.Core.Platform;

namespace ExtProvision.App.ViewModels;

public sealed class BrowserCardViewModel
{
    public BrowserInstance Browser { get; }
    public string DisplayName => Browser.DisplayName;
    public string InstallDirectory => Browser.InstallDirectory;
    public bool IsPortable => Browser.IsPortable;
    public bool IsRunning => Browser.IsRunning;

    public string ShortBrandTag => Browser.Family switch
    {
        BrowserFamily.Chrome => "GC",
        BrowserFamily.Edge => "ME",
        BrowserFamily.Firefox => "FF",
        _ => "?"
    };

    public Brush BrandBadgeBrush => Browser.Family switch
    {
        BrowserFamily.Chrome => CreateBrush("#1A73E8"),
        BrowserFamily.Edge => CreateBrush("#0078D4"),
        BrowserFamily.Firefox => CreateBrush("#EA580C"),
        _ => CreateBrush("#64748B")
    };

    public string VersionLabel => string.IsNullOrWhiteSpace(Browser.Version) ? "版本未知" : $"v{Browser.Version}";

    public string RunningBadgeText
    {
        get
        {
            if (!Browser.IsRunning) return "未运行";
            return Browser.BackgroundProcessCount > 0 && Browser.RunningProcessCount == 0
                ? $"后台常驻 ({Browser.BackgroundProcessCount})"
                : $"运行中 ({Browser.RunningProcessCount + Browser.BackgroundProcessCount})";
        }
    }

    public Brush RunningBadgeBgBrush => Browser.IsRunning ? CreateBrush("#FEF3C7") : CreateBrush("#F1F5F9");
    public Brush RunningBadgeFgBrush => Browser.IsRunning ? CreateBrush("#B45309") : CreateBrush("#64748B");

    public BrowserCardViewModel(BrowserInstance browser)
    {
        Browser = browser;
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class AnomalyCardItem
{
    public AuditAnomaly Anomaly { get; }
    public string Code => Anomaly.Code;
    public string Message => Anomaly.Message;
    public string? RemediationHint => Anomaly.RemediationHint;
    public bool HasRemediationHint => !string.IsNullOrWhiteSpace(Anomaly.RemediationHint);

    public string SeverityLabel => Anomaly.Severity switch
    {
        AnomalySeverity.Error => "错误",
        AnomalySeverity.Warning => "警告",
        _ => "提示"
    };

    public Brush BackgroundBrush => Anomaly.Severity switch
    {
        AnomalySeverity.Error => CreateBrush("#FEF2F2"),
        AnomalySeverity.Warning => CreateBrush("#FFFBEB"),
        _ => CreateBrush("#EFF6FF")
    };

    public Brush BorderBrush => Anomaly.Severity switch
    {
        AnomalySeverity.Error => CreateBrush("#FECACA"),
        AnomalySeverity.Warning => CreateBrush("#FDE68A"),
        _ => CreateBrush("#BFDBFE")
    };

    public Brush ForegroundBrush => Anomaly.Severity switch
    {
        AnomalySeverity.Error => CreateBrush("#B91C1C"),
        AnomalySeverity.Warning => CreateBrush("#B45309"),
        _ => CreateBrush("#1D4ED8")
    };

    public AnomalyCardItem(AuditAnomaly anomaly)
    {
        Anomaly = anomaly;
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class ExtensionCardViewModel
{
    public BrowserInstance Browser { get; }
    public ExtensionEntry Entry { get; }
    public IReadOnlyList<AnomalyCardItem> Anomalies { get; }

    public string ExtensionId => Entry.ExtensionId;
    public string Title => string.IsNullOrWhiteSpace(Entry.Name) ? Entry.ExtensionId : Entry.Name;
    public bool ShowIdSubline => !string.IsNullOrWhiteSpace(Entry.Name);
    public string VersionLabel => string.IsNullOrWhiteSpace(Entry.Version) ? "版本未知" : $"v{Entry.Version}";
    public bool IsEnabled => Entry.IsEnabled;
    public bool CanMutate => !Entry.IsReadOnlyExternal;

    public bool HasAnomalies => Anomalies.Count > 0;
    public bool HasError => Anomalies.Any(a => a.Anomaly.Severity == AnomalySeverity.Error);
    public bool HasWarning => !HasError && Anomalies.Any(a => a.Anomaly.Severity == AnomalySeverity.Warning);

    public string ModeLabel => Entry.Mode switch
    {
        ProvisionMode.Recommended => "推荐预装",
        ProvisionMode.ForceInstalled => "强制静默",
        ProvisionMode.OfflinePackage => "本地离线包",
        _ => Entry.Mode.ToString()
    };

    public Brush ModeBgBrush => Entry.Mode switch
    {
        ProvisionMode.Recommended => CreateBrush("#EFF6FF"),
        ProvisionMode.ForceInstalled => CreateBrush("#F5F3FF"),
        ProvisionMode.OfflinePackage => CreateBrush("#ECFEFF"),
        _ => CreateBrush("#F1F5F9")
    };

    public Brush ModeFgBrush => Entry.Mode switch
    {
        ProvisionMode.Recommended => CreateBrush("#1D4ED8"),
        ProvisionMode.ForceInstalled => CreateBrush("#6D28D9"),
        ProvisionMode.OfflinePackage => CreateBrush("#0E7490"),
        _ => CreateBrush("#475569")
    };

    public string SourceLabel => Entry.Source switch
    {
        ProvisionSource.UserRegistry => "当前用户 (HKCU)",
        ProvisionSource.SystemRegistry32 => "系统级 (WOW6432Node)",
        ProvisionSource.SystemRegistry64 => "系统级 (64位视图)",
        ProvisionSource.MachineForcelist => "系统强制策略 (HKLM)",
        ProvisionSource.UserForcelist => "用户强制策略 (HKCU)",
        ProvisionSource.ChromiumExtensionSettings => "ExtensionSettings (只读)",
        ProvisionSource.FirefoxPoliciesJson => "policies.json",
        ProvisionSource.FirefoxRegistryPolicy => "Firefox 注册表策略",
        ProvisionSource.DisabledLocalStore => "已停用暂存库",
        _ => Entry.Source.ToString()
    };

    public string StatusLabel
    {
        get
        {
            if (HasError) return "异常";
            if (HasWarning) return "警告";
            return Entry.IsEnabled ? "生效中" : "已停用";
        }
    }

    public Brush StatusBgBrush
    {
        get
        {
            if (HasError) return CreateBrush("#FEE2E2");
            if (HasWarning) return CreateBrush("#FEF3C7");
            return Entry.IsEnabled ? CreateBrush("#D1FAE5") : CreateBrush("#F1F5F9");
        }
    }

    public Brush StatusFgBrush
    {
        get
        {
            if (HasError) return CreateBrush("#B91C1C");
            if (HasWarning) return CreateBrush("#B45309");
            return Entry.IsEnabled ? CreateBrush("#047857") : CreateBrush("#64748B");
        }
    }

    public Brush CardLeftAccentBrush
    {
        get
        {
            if (HasError) return CreateBrush("#DC2626");
            if (HasWarning) return CreateBrush("#D97706");
            return Entry.IsEnabled ? CreateBrush("#2563EB") : CreateBrush("#CBD5E1");
        }
    }

    public Brush CardBorderBrush
    {
        get
        {
            if (HasError) return CreateBrush("#FCA5A5");
            if (HasWarning) return CreateBrush("#FCD34D");
            return CreateBrush("#E2E8F0");
        }
    }

    public string LocationSummary
    {
        get
        {
            var parts = new List<string>();
            if (Entry.ForcelistIndex != null)
            {
                parts.Add($"索引 #{Entry.ForcelistIndex}");
            }
            if (!string.IsNullOrWhiteSpace(Entry.LocalPackagePath))
            {
                parts.Add($"本地路径：{Entry.LocalPackagePath}");
            }
            else if (!string.IsNullOrWhiteSpace(Entry.UpdateUrl))
            {
                parts.Add($"更新源：{Entry.UpdateUrl}");
            }
            return parts.Count == 0 ? "使用默认商店更新源" : string.Join(" · ", parts);
        }
    }

    public string SwitchModeLabel => Entry.Mode == ProvisionMode.ForceInstalled ? "转为推荐" : "转为强制";
    public string ToggleEnableLabel => Entry.IsEnabled ? "停用" : "启用";

    public bool SwitchModeRequiresUac { get; }
    public bool ToggleEnableRequiresUac { get; }
    public bool DeleteRequiresUac { get; }

    public ExtensionCardViewModel(
        BrowserInstance browser,
        ExtensionEntry entry,
        ElevationPolicy elevationPolicy,
        bool isAdministrator)
    {
        Browser = browser;
        Entry = entry;
        Anomalies = entry.Anomalies.Select(a => new AnomalyCardItem(a)).ToList();

        SwitchModeRequiresUac = !isAdministrator &&
            elevationPolicy.RequiresElevationForEntryAction(browser, entry, "SwitchMode");

        ToggleEnableRequiresUac = !isAdministrator &&
            elevationPolicy.RequiresElevationForEntryAction(browser, entry, entry.IsEnabled ? "Disable" : "Enable");

        DeleteRequiresUac = !isAdministrator &&
            elevationPolicy.RequiresElevationForEntryAction(browser, entry, "Delete");
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class TransactionCardViewModel
{
    public ProvisionTransaction Transaction { get; }
    public string TransactionId => Transaction.TransactionId;
    public string Summary => Transaction.Summary;
    public string Actor => Transaction.Actor;
    public bool RolledBack => Transaction.RolledBack;
    public bool CanRollback => !Transaction.RolledBack;
    public string LocalTimeText => Transaction.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string OperationCountLabel => $"{Transaction.Operations.Count} 项原子变更";
    public string StatusLabel => Transaction.RolledBack ? "已回滚" : "可回滚";
    public Brush StatusBgBrush => Transaction.RolledBack ? CreateBrush("#F1F5F9") : CreateBrush("#DBEAFE");
    public Brush StatusFgBrush => Transaction.RolledBack ? CreateBrush("#64748B") : CreateBrush("#1D4ED8");
    public bool RollbackRequiresUac { get; }

    public TransactionCardViewModel(
        ProvisionTransaction transaction,
        ElevationPolicy elevationPolicy,
        bool isAdministrator)
    {
        Transaction = transaction;
        RollbackRequiresUac = !isAdministrator && elevationPolicy.RequiresElevationForTransaction(transaction);
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class SnapshotDiffCardViewModel
{
    public SnapshotDiffItem Diff { get; }
    public string ExtensionId => Diff.Item.ExtensionId;
    public string BrowserLabel => Diff.Item.BrowserFamily.ToString();
    public string ModeLabel => Diff.Item.Mode switch
    {
        ProvisionMode.Recommended => "推荐预装",
        ProvisionMode.ForceInstalled => "强制静默",
        ProvisionMode.OfflinePackage => "本地离线包",
        _ => Diff.Item.Mode.ToString()
    };
    public string Reason => Diff.Reason;

    public string DiffLabel => Diff.DiffKind switch
    {
        SnapshotDiffKind.Add => "新增",
        SnapshotDiffKind.Update => "更新",
        SnapshotDiffKind.Unchanged => "无变化",
        SnapshotDiffKind.Conflict => "策略覆盖",
        SnapshotDiffKind.UnsupportedInEnvironment => "环境受限",
        SnapshotDiffKind.MissingOfflinePackage => "缺失离线包",
        _ => Diff.DiffKind.ToString()
    };

    public Brush DiffBgBrush => Diff.DiffKind switch
    {
        SnapshotDiffKind.Add => CreateBrush("#D1FAE5"),
        SnapshotDiffKind.Update or SnapshotDiffKind.Conflict => CreateBrush("#FEF3C7"),
        SnapshotDiffKind.UnsupportedInEnvironment or SnapshotDiffKind.MissingOfflinePackage => CreateBrush("#FEE2E2"),
        _ => CreateBrush("#F1F5F9")
    };

    public Brush DiffFgBrush => Diff.DiffKind switch
    {
        SnapshotDiffKind.Add => CreateBrush("#047857"),
        SnapshotDiffKind.Update or SnapshotDiffKind.Conflict => CreateBrush("#B45309"),
        SnapshotDiffKind.UnsupportedInEnvironment or SnapshotDiffKind.MissingOfflinePackage => CreateBrush("#B91C1C"),
        _ => CreateBrush("#64748B")
    };

    public SnapshotDiffCardViewModel(SnapshotDiffItem diff)
    {
        Diff = diff;
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
