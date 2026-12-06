namespace ExtProvision.Core.Models;

/// <summary>
/// 跨设备迁移的配置快照文件结构（*.extprovision.json）。
/// </summary>
public sealed class ProvisionSnapshot
{
    public string SchemaVersion { get; set; } = "1.0";
    public DateTimeOffset ExportedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string MachineName { get; set; } = Environment.MachineName;
    public List<SnapshotItem> Items { get; set; } = new();
}

/// <summary>
/// 快照中的单条扩展配置项。
/// </summary>
public sealed class SnapshotItem
{
    public required BrowserFamily BrowserFamily { get; set; }
    public BrowserChannel BrowserChannel { get; set; } = BrowserChannel.Stable;
    public required string ExtensionId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public ProvisionMode Mode { get; set; }
    public ProvisionSource PreferredScope { get; set; }
    public string? UpdateUrl { get; set; }
    public string? PackageFileName { get; set; }
    public string? PackageSha256 { get; set; }
    public bool? IsAmoSigned { get; set; }
    public bool IsEnabled { get; set; } = true;
}

/// <summary>
/// 快照导入前的差异预览类型。
/// </summary>
public enum SnapshotDiffKind
{
    Add,
    Update,
    Unchanged,
    Conflict,
    UnsupportedInEnvironment,
    MissingOfflinePackage
}

/// <summary>
/// 单条快照导入差异预览项。
/// </summary>
public sealed class SnapshotDiffItem
{
    public required SnapshotItem Item { get; init; }
    public required SnapshotDiffKind DiffKind { get; init; }
    public string? TargetBrowserId { get; init; }
    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// 快照应用模式。
/// </summary>
public enum SnapshotApplyMode
{
    Merge,
    Overwrite
}

/// <summary>
/// 快照应用结果摘要。
/// </summary>
public sealed class SnapshotApplyResult
{
    public bool Success { get; init; }
    public int AppliedCount { get; init; }
    public int SkippedCount { get; init; }
    public int FailedCount { get; init; }
    public string? TransactionId { get; init; }
    public List<string> Messages { get; } = new();
    public List<SnapshotDiffItem> PreviewItems { get; } = new();
}

/// <summary>
/// CLI 退出码契约。
/// </summary>
public enum CliExitCode
{
    Success = 0,
    InvalidArguments = 1,
    InsufficientPrivileges = 2,
    EnvironmentBlocked = 3,
    PartialFailure = 4,
    UnexpectedError = 5
}
