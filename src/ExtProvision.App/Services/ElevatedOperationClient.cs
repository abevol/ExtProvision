using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using ExtProvision.Core.Platform;

namespace ExtProvision.App.Services;

/// <summary>
/// 按需单次提权客户端：主窗口保持标准用户权限运行，仅在具体写操作需要管理员权限时以 runas 触发隐式单次工作进程。
/// </summary>
public static class ElevatedOperationClient
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<ElevatedOperationResponse> ExecuteAsync(ElevatedOperationRequest request)
    {
        string exePath = Environment.ProcessPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return new ElevatedOperationResponse
            {
                Success = false,
                Message = "无法定位当前可执行文件路径，无法拉起按需提权工作进程。"
            };
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "ExtProvision_UAC");
        Directory.CreateDirectory(tempDir);

        string token = Guid.NewGuid().ToString("N");
        string reqPath = Path.Combine(tempDir, $"req_{token}.json");
        string resPath = Path.Combine(tempDir, $"res_{token}.json");

        try
        {
            await File.WriteAllTextAsync(reqPath, JsonSerializer.Serialize(request, JsonOptions)).ConfigureAwait(false);

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--elevated-op \"{reqPath}\" \"{resPath}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true
            };

            using var process = Process.Start(startInfo);
            if (process == null)
            {
                return new ElevatedOperationResponse
                {
                    Success = false,
                    Message = "未能启动管理员工作进程。"
                };
            }

            await process.WaitForExitAsync().ConfigureAwait(false);

            if (!File.Exists(resPath))
            {
                return new ElevatedOperationResponse
                {
                    Success = false,
                    Message = $"提权工作进程已退出（退出码 {process.ExitCode}），未返回执行结果。"
                };
            }

            string json = await File.ReadAllTextAsync(resPath).ConfigureAwait(false);
            return JsonSerializer.Deserialize<ElevatedOperationResponse>(json, JsonOptions)
                ?? new ElevatedOperationResponse
                {
                    Success = false,
                    Message = "无法解析提权工作进程返回的结果。"
                };
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: 用户点击了 UAC 取消按钮
            return new ElevatedOperationResponse
            {
                Success = false,
                Message = "已取消管理员授权，未修改系统配置。"
            };
        }
        catch (Exception ex)
        {
            return new ElevatedOperationResponse
            {
                Success = false,
                Message = $"按需提权执行失败：{ex.Message}"
            };
        }
        finally
        {
            TryDeleteFile(reqPath);
            TryDeleteFile(resPath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 忽略临时文件清理异常
        }
    }
}
