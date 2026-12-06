using System.Diagnostics;
using System.Security.Principal;

namespace ExtProvision.Core.Platform;

/// <summary>
/// Windows UAC 权限检测与按需提权重启工具。
/// </summary>
public static class PrivilegeHelper
{
    /// <summary>
    /// 判断当前进程是否以管理员权限运行。
    /// </summary>
    public static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// 触发 UAC 提权并重新启动当前应用程序。
    /// </summary>
    public static bool RestartElevated(string[]? args = null)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
            Verb = "runas",
            Arguments = args is { Length: > 0 }
                ? string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))
                : string.Empty
        };

        try
        {
            Process.Start(startInfo);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
