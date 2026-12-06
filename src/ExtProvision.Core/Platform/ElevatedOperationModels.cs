using ExtProvision.Core.Models;

namespace ExtProvision.Core.Platform;

/// <summary>
/// 按需单次提权工作进程支持的操作类型。
/// </summary>
public enum ElevatedOperationKind
{
    AddOnline,
    DeployOffline,
    SwitchMode,
    Disable,
    Enable,
    Delete,
    ApplySnapshot,
    RollbackTransaction
}

/// <summary>
/// 传递给按需提权工作进程的 JSON 请求载荷（显式传递调用方用户数据目录以兼容跨账户 UAC）。
/// </summary>
public sealed class ElevatedOperationRequest
{
    public required ElevatedOperationKind OperationKind { get; set; }
    public required string CallerUserDataRoot { get; set; }
    public required string ManagedPackagesRoot { get; set; }
    public string Actor { get; set; } = "GUI(UAC)";

    public BrowserInstance? Browser { get; set; }
    public List<BrowserInstance>? AllBrowsers { get; set; }
    public string? ExtensionId { get; set; }
    public string? UpdateOrInstallUrl { get; set; }
    public ProvisionMode? Mode { get; set; }
    public bool UseMachineScopeForRecommended { get; set; }
    public string? LocalPackagePath { get; set; }
    public bool ForceInstalledForFirefox { get; set; } = true;
    public ExtensionEntry? Entry { get; set; }
    public ProvisionSnapshot? Snapshot { get; set; }
    public SnapshotApplyMode? SnapshotApplyMode { get; set; }
    public string? ExtractedPackagesDir { get; set; }
    public string? TransactionId { get; set; }
}

/// <summary>
/// 按需提权工作进程执行后写回的 JSON 响应载荷。
/// </summary>
public sealed class ElevatedOperationResponse
{
    public bool Success { get; set; }
    public bool BlockedByEnvironment { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? TransactionId { get; set; }
    public List<string> Warnings { get; set; } = new();
    public int AppliedCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }

    public ProvisionOperationResult ToOperationResult()
    {
        var res = Success
            ? ProvisionOperationResult.Ok(Message, TransactionId, Warnings)
            : ProvisionOperationResult.Fail(Message, BlockedByEnvironment);
        return res;
    }
}
