using ExtProvision.Core.Platform;

namespace ExtProvision.Core.Models;

/// <summary>
/// 结构化事务逆操作类型。
/// </summary>
public enum TransactionOperationType
{
    RegistryValueChange,
    RegistryKeyChange,
    FirefoxPolicyEntryChange,
    FileCopyOrReplace
}

/// <summary>
/// 注册表值快照，用于精确还原。
/// </summary>
public sealed class RegistryValueSnapshot
{
    public bool Exists { get; init; }
    public string? Value { get; init; }
    public RegistryValueKindKind ValueKind { get; init; } = RegistryValueKindKind.String;
}

/// <summary>
/// 单条原子逆操作记录（Undo Diff）。
/// </summary>
public sealed class TransactionOperation
{
    public required TransactionOperationType OperationType { get; init; }

    // 注册表相关字段
    public RegistryHiveKind? Hive { get; init; }
    public RegistryViewKind? View { get; init; }
    public string? KeyPath { get; init; }
    public string? ValueName { get; init; }
    public RegistryValueSnapshot? BeforeValue { get; init; }
    public RegistryValueSnapshot? AfterValue { get; init; }
    public bool? KeyExistedBefore { get; init; }
    public bool? KeyExistedAfter { get; init; }

    // Firefox policies.json 单节点字段
    public string? PolicyFilePath { get; init; }
    public string? PolicyExtensionId { get; init; }
    public string? BeforePolicyNodeJson { get; init; }
    public string? AfterPolicyNodeJson { get; init; }
    public bool PolicyFileExistedBefore { get; init; }

    // 文件备份还原字段
    public string? TargetFilePath { get; init; }
    public bool FileExistedBefore { get; init; }
    public string? BackupCopyPath { get; init; }
}

/// <summary>
/// 一次用户或 CLI 写入事务的完整日志记录。
/// </summary>
public sealed class ProvisionTransaction
{
    public required string TransactionId { get; init; }
    public required DateTimeOffset TimestampUtc { get; init; }
    public required string Summary { get; init; }
    public string? BrowserId { get; init; }
    public string Actor { get; init; } = "GUI";
    public bool RolledBack { get; set; }
    public DateTimeOffset? RolledBackAtUtc { get; set; }
    public List<TransactionOperation> Operations { get; set; } = new();
}

/// <summary>
/// 本地停用暂存条目。
/// </summary>
public sealed class DisabledEntryRecord
{
    public required string BrowserId { get; init; }
    public required BrowserFamily BrowserFamily { get; init; }
    public required string ExtensionId { get; init; }
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public ProvisionMode Mode { get; set; }
    public ProvisionSource OriginalSource { get; set; }
    public string? UpdateUrl { get; set; }
    public string? LocalPackagePath { get; set; }
    public string? LocalPackageSha256 { get; set; }
    public bool? IsAmoSigned { get; set; }
    public DateTimeOffset DisabledAtUtc { get; init; }
}
