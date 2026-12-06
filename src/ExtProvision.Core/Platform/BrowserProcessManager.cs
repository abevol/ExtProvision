using System.Diagnostics;
using ExtProvision.Core.Models;

namespace ExtProvision.Core.Platform;

/// <summary>
/// 浏览器全量进程树探测与受控冷重启结果。
/// </summary>
public sealed class BrowserRestartResult
{
    public bool Success { get; init; }
    public bool RequiresForceKillConfirmation { get; init; }
    public int RemainingProcessCount { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 浏览器进程检测与受控冷重启管理器（覆盖 Edge Startup Boost 与 Chrome 后台应用常驻进程）。
/// </summary>
public sealed class BrowserProcessManager
{
    /// <summary>
    /// 统计目标浏览器实例当前正在运行的可见窗口进程与后台常驻进程数量。
    /// </summary>
    public (int VisibleWindowProcesses, int BackgroundProcesses) InspectProcesses(BrowserInstance browser)
    {
        var matches = FindMatchingProcesses(browser);
        int visible = 0;
        int background = 0;

        foreach (var proc in matches)
        {
            try
            {
                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    visible++;
                }
                else
                {
                    background++;
                }
            }
            catch
            {
                background++;
            }
            finally
            {
                proc.Dispose();
            }
        }

        browser.RunningProcessCount = visible;
        browser.BackgroundProcessCount = background;
        return (visible, background);
    }

    /// <summary>
    /// 尝试优雅关闭目标浏览器全部窗口并等待全量进程退出，超时返回残留进程需确认强杀。
    /// </summary>
    public async Task<BrowserRestartResult> TryGracefulRestartAsync(BrowserInstance browser, int gracefulTimeoutMs = 5000)
    {
        var initialProcesses = FindMatchingProcesses(browser);
        if (initialProcesses.Count == 0)
        {
            LaunchBrowser(browser);
            return new BrowserRestartResult
            {
                Success = true,
                Message = $"已冷启动 {browser.DisplayName}。"
            };
        }

        foreach (var proc in initialProcesses)
        {
            try
            {
                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    proc.CloseMainWindow();
                }
            }
            catch
            {
                // 忽略已退出或无权限关闭的进程句柄
            }
            finally
            {
                proc.Dispose();
            }
        }

        var deadline = DateTime.UtcNow.AddMilliseconds(gracefulTimeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var remaining = FindMatchingProcesses(browser);
            int count = remaining.Count;
            foreach (var p in remaining) p.Dispose();

            if (count == 0)
            {
                LaunchBrowser(browser);
                return new BrowserRestartResult
                {
                    Success = true,
                    Message = $"已安全关闭所有进程并重启 {browser.DisplayName}。"
                };
            }

            await Task.Delay(250).ConfigureAwait(false);
        }

        var leftover = FindMatchingProcesses(browser);
        int leftoverCount = leftover.Count;
        foreach (var p in leftover) p.Dispose();

        return new BrowserRestartResult
        {
            Success = false,
            RequiresForceKillConfirmation = leftoverCount > 0,
            RemainingProcessCount = leftoverCount,
            Message = $"检测到仍有 {leftoverCount} 个后台常驻进程（如启动增强或后台应用）未退出，需确认后再结束残留进程。"
        };
    }

    /// <summary>
    /// 经用户显式确认后，结束全部残留进程并冷启动浏览器。
    /// </summary>
    public async Task<BrowserRestartResult> ForceKillAndRestartAsync(BrowserInstance browser)
    {
        var matches = FindMatchingProcesses(browser);
        foreach (var proc in matches)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // 忽略已退出的进程
            }
            finally
            {
                proc.Dispose();
            }
        }

        await Task.Delay(400).ConfigureAwait(false);
        LaunchBrowser(browser);

        return new BrowserRestartResult
        {
            Success = true,
            Message = $"已终止残留进程并冷启动 {browser.DisplayName}。"
        };
    }

    private static void LaunchBrowser(BrowserInstance browser)
    {
        if (File.Exists(browser.ExecutablePath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = browser.ExecutablePath,
                UseShellExecute = true
            });
        }
    }

    private static List<Process> FindMatchingProcesses(BrowserInstance browser)
    {
        var expectedName = Path.GetFileNameWithoutExtension(browser.ExecutablePath);
        if (string.IsNullOrWhiteSpace(expectedName))
        {
            expectedName = browser.Family switch
            {
                BrowserFamily.Chrome => "chrome",
                BrowserFamily.Edge => "msedge",
                BrowserFamily.Firefox => "firefox",
                _ => string.Empty
            };
        }

        var result = new List<Process>();
        if (string.IsNullOrWhiteSpace(expectedName))
        {
            return result;
        }

        foreach (var proc in Process.GetProcessesByName(expectedName))
        {
            try
            {
                string? exePath = proc.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(exePath) &&
                    File.Exists(browser.ExecutablePath) &&
                    !string.Equals(Path.GetFullPath(exePath), Path.GetFullPath(browser.ExecutablePath), StringComparison.OrdinalIgnoreCase))
                {
                    proc.Dispose();
                    continue;
                }

                result.Add(proc);
            }
            catch
            {
                // 当无权读取 MainModule（如系统或不同完整性级别进程）时，对于非便携版同通道按进程名保守计入
                if (!browser.IsPortable)
                {
                    result.Add(proc);
                }
                else
                {
                    proc.Dispose();
                }
            }
        }

        return result;
    }
}
