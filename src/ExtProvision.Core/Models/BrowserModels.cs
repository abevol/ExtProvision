namespace ExtProvision.Core.Models;

/// <summary>
/// 支持的浏览器内核与家族分类。
/// </summary>
public enum BrowserFamily
{
    Chrome,
    Edge,
    Firefox
}

/// <summary>
/// 支持的浏览器发行通道。
/// </summary>
public enum BrowserChannel
{
    Stable,
    Beta,
    Dev,
    Canary,
    Esr,
    CustomPortable
}

/// <summary>
/// 本机识别或手动添加的浏览器实例信息。
/// </summary>
public sealed class BrowserInstance
{
    public required string Id { get; init; }
    public required BrowserFamily Family { get; init; }
    public required BrowserChannel Channel { get; init; }
    public required string DisplayName { get; init; }
    public required string ExecutablePath { get; init; }
    public required string InstallDirectory { get; init; }
    public string Version { get; set; } = string.Empty;
    public bool IsPortable { get; init; }
    public string? ProfileDataRoot { get; set; }
    public int RunningProcessCount { get; set; }
    public int BackgroundProcessCount { get; set; }

    /// <summary>
    /// 指示该实例是否处于运行状态（含后台常驻进程）。
    /// </summary>
    public bool IsRunning => RunningProcessCount > 0 || BackgroundProcessCount > 0;
}

/// <summary>
/// 当前 Windows 设备的企业托管状态。
/// </summary>
public sealed class DeviceManagementStatus
{
    public bool IsAdDomainJoined { get; init; }
    public string? DomainName { get; init; }
    public bool IsEntraIdJoined { get; init; }
    public string? TenantId { get; init; }
    public bool IsMdmEnrolled { get; init; }
    public bool HasChromeCloudManagementToken { get; init; }

    /// <summary>
    /// Chrome 是否处于允许非商店离线强制策略的托管状态。
    /// </summary>
    public bool IsManagedForChromeOffStore =>
        IsAdDomainJoined || IsEntraIdJoined || IsMdmEnrolled || HasChromeCloudManagementToken;

    /// <summary>
    /// Edge 是否处于允许非商店离线强制策略的托管状态。
    /// </summary>
    public bool IsManagedForEdgeOffStore =>
        IsAdDomainJoined || IsEntraIdJoined || IsMdmEnrolled;

    /// <summary>
    /// 通用托管判断摘要。
    /// </summary>
    public string SummaryText
    {
        get
        {
            var parts = new List<string>();
            if (IsAdDomainJoined)
            {
                parts.Add(string.IsNullOrWhiteSpace(DomainName) ? "AD 域" : $"AD 域({DomainName})");
            }
            if (IsEntraIdJoined)
            {
                parts.Add("Entra ID");
            }
            if (IsMdmEnrolled)
            {
                parts.Add("MDM");
            }
            if (HasChromeCloudManagementToken)
            {
                parts.Add("Chrome Enterprise Core");
            }
            return parts.Count == 0 ? "非托管个人设备（Off-Store 强制策略受限）" : $"已托管：{string.Join(" / ", parts)}";
        }
    }
}
