using System.Runtime.InteropServices;
using ExtProvision.Core.Models;

namespace ExtProvision.Core.Platform;

/// <summary>
/// Windows 设备企业托管状态探测器（AD 域、Entra ID、MDM、Chrome Enterprise Core）。
/// </summary>
public sealed class DeviceManagementDetector
{
    private readonly IRegistryStore _registry;
    private readonly Func<(bool IsDomainJoined, string? DomainName)> _adJoinProbe;

    public DeviceManagementDetector(
        IRegistryStore registry,
        Func<(bool IsDomainJoined, string? DomainName)>? adJoinProbe = null)
    {
        _registry = registry;
        _adJoinProbe = adJoinProbe ?? ProbeActiveDirectoryJoin;
    }

    /// <summary>
    /// 探测当前设备托管状态。
    /// </summary>
    public DeviceManagementStatus Detect()
    {
        var (isAdJoined, domainName) = _adJoinProbe();
        var (isEntraJoined, tenantId) = DetectEntraIdJoin();
        bool isMdmEnrolled = DetectMdmEnrollment();
        bool hasChromeToken = DetectChromeCloudToken();

        return new DeviceManagementStatus
        {
            IsAdDomainJoined = isAdJoined,
            DomainName = domainName,
            IsEntraIdJoined = isEntraJoined,
            TenantId = tenantId,
            IsMdmEnrolled = isMdmEnrolled,
            HasChromeCloudManagementToken = hasChromeToken
        };
    }

    private (bool Joined, string? TenantId) DetectEntraIdJoin()
    {
        const string joinInfoPath = @"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo";
        foreach (var subKey in _registry.GetSubKeyNames(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, joinInfoPath))
        {
            var tenantId = _registry.GetValue(
                RegistryHiveKind.LocalMachine,
                RegistryViewKind.Registry64,
                $@"{joinInfoPath}\{subKey}",
                "TenantId")?.ToString();

            if (!string.IsNullOrWhiteSpace(tenantId))
            {
                return (true, tenantId);
            }
        }
        return (false, null);
    }

    private bool DetectMdmEnrollment()
    {
        const string enrollmentsPath = @"SOFTWARE\Microsoft\Enrollments";
        foreach (var subKey in _registry.GetSubKeyNames(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, enrollmentsPath))
        {
            var fullPath = $@"{enrollmentsPath}\{subKey}";
            var providerId = _registry.GetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, fullPath, "ProviderID")?.ToString();
            var enrollmentState = _registry.GetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, fullPath, "EnrollmentState");

            // EnrollmentState == 1 通常表示当前处于已注册托管状态
            if (!string.IsNullOrWhiteSpace(providerId) &&
                (enrollmentState is int state && state == 1 ||
                 int.TryParse(enrollmentState?.ToString(), out var parsed) && parsed == 1))
            {
                return true;
            }
        }
        return false;
    }

    private bool DetectChromeCloudToken()
    {
        const string chromePolicyPath = @"SOFTWARE\Policies\Google\Chrome";
        var machineToken = _registry.GetValue(
            RegistryHiveKind.LocalMachine,
            RegistryViewKind.Registry64,
            chromePolicyPath,
            "CloudManagementEnrollmentToken")?.ToString();

        if (!string.IsNullOrWhiteSpace(machineToken))
        {
            return true;
        }

        var userToken = _registry.GetValue(
            RegistryHiveKind.CurrentUser,
            RegistryViewKind.Default,
            chromePolicyPath,
            "CloudManagementEnrollmentToken")?.ToString();

        return !string.IsNullOrWhiteSpace(userToken);
    }

    private static (bool IsDomainJoined, string? DomainName) ProbeActiveDirectoryJoin()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (false, null);
        }

        IntPtr nameBuffer = IntPtr.Zero;
        try
        {
            int status = NetGetJoinInformation(null, out nameBuffer, out var joinStatus);
            if (status == 0 && joinStatus == NetJoinStatus.NetSetupDomainName)
            {
                var name = nameBuffer != IntPtr.Zero ? Marshal.PtrToStringUni(nameBuffer) : null;
                return (true, name);
            }
        }
        catch
        {
            // 忽略 P/Invoke 异常，回退非域控
        }
        finally
        {
            if (nameBuffer != IntPtr.Zero)
            {
                NetApiBufferFree(nameBuffer);
            }
        }

        return (false, null);
    }

    private enum NetJoinStatus
    {
        NetSetupUnknownStatus = 0,
        NetSetupUnjoined,
        NetSetupWorkgroupName,
        NetSetupDomainName
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int NetGetJoinInformation(
        string? lpServer,
        out IntPtr lpNameBuffer,
        out NetJoinStatus bufferType);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
