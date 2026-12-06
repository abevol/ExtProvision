namespace ExtProvision.Core.Models;

/// <summary>
/// 扩展预装与策略部署模式。
/// </summary>
public enum ProvisionMode
{
    Recommended,
    ForceInstalled,
    OfflinePackage
}

/// <summary>
/// 扩展条目来源层级。
/// </summary>
public enum ProvisionSource
{
    UserRegistry,
    SystemRegistry32,
    SystemRegistry64,
    MachineForcelist,
    UserForcelist,
    ChromiumExtensionSettings,
    FirefoxPoliciesJson,
    FirefoxRegistryPolicy,
    DisabledLocalStore
}

/// <summary>
/// 审计异常严重等级。
/// </summary>
public enum AnomalySeverity
{
    Info,
    Warning,
    Error
}

/// <summary>
/// 审计阶段发现的配置异常或策略冲突。
/// </summary>
public sealed class AuditAnomaly
{
    public required AnomalySeverity Severity { get; init; }
    public required string Code { get; init; }
    public required string Message { get; init; }
    public string? ExtensionId { get; init; }
    public string? RemediationHint { get; init; }
}

/// <summary>
/// 审计合并后展示的单个扩展策略条目。
/// </summary>
public sealed class ExtensionEntry
{
    public required string BrowserId { get; init; }
    public required BrowserFamily BrowserFamily { get; init; }
    public required string ExtensionId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public ProvisionMode Mode { get; set; }
    public ProvisionSource Source { get; set; }
    public string? UpdateUrl { get; set; }
    public string? LocalPackagePath { get; set; }
    public string? LocalPackageSha256 { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool IsReadOnlyExternal { get; set; }
    public int? ForcelistIndex { get; set; }
    public bool? IsAmoSigned { get; set; }
    public List<AuditAnomaly> Anomalies { get; } = new();

    public string DisplayTitle => string.IsNullOrWhiteSpace(Name) ? ExtensionId : $"{Name} ({ExtensionId})";
}

/// <summary>
/// 商店 URL 或 ID 解析结果。
/// </summary>
public sealed class StoreResolutionResult
{
    public bool Success { get; init; }
    public bool RequiresManualGeckoId { get; init; }
    public required BrowserFamily TargetFamily { get; init; }
    public string ExtensionId { get; init; } = string.Empty;
    public string? Name { get; init; }
    public string? UpdateOrInstallUrl { get; init; }
    public string? ExtractedSlug { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// 本地 .crx / .xpi 安装包解析结果。
/// </summary>
public sealed class ParsedPackage
{
    public required string FilePath { get; init; }
    public required string PackageKind { get; init; }
    public required string ExtensionId { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required string Sha256 { get; init; }
    public int? CrxFormatVersion { get; init; }
    public bool? IsAmoSigned { get; init; }
    public string? DefaultLocale { get; init; }
}

/// <summary>
/// 单个浏览器实例的完整审计结果。
/// </summary>
public sealed class BrowserAuditResult
{
    public required BrowserInstance Browser { get; init; }
    public List<ExtensionEntry> Entries { get; } = new();
    public List<AuditAnomaly> Anomalies { get; } = new();
    public bool HasBlockingPolicy { get; set; }
    public bool HasFirefoxRegistryOverride { get; set; }
}

/// <summary>
/// 单次写入操作的执行结果。
/// </summary>
public sealed class ProvisionOperationResult
{
    public bool Success { get; init; }
    public bool BlockedByEnvironment { get; init; }
    public string? TransactionId { get; init; }
    public string Message { get; init; } = string.Empty;
    public List<string> Warnings { get; } = new();

    public static ProvisionOperationResult Ok(string message, string? transactionId = null, IEnumerable<string>? warnings = null)
    {
        var result = new ProvisionOperationResult
        {
            Success = true,
            TransactionId = transactionId,
            Message = message
        };
        if (warnings != null)
        {
            result.Warnings.AddRange(warnings);
        }
        return result;
    }

    public static ProvisionOperationResult Fail(string message, bool blockedByEnvironment = false) =>
        new()
        {
            Success = false,
            BlockedByEnvironment = blockedByEnvironment,
            Message = message
        };
}
