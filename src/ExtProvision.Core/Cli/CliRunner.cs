using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Platform;
using ExtProvision.Core.Snapshots;

namespace ExtProvision.Core.Cli;

/// <summary>
/// 无 GUI 命令行静默执行引擎（严格遵守退出码契约与静默无弹窗权限约束）。
/// </summary>
public sealed class CliRunner
{
    private readonly ProvisionService _provision;
    private readonly SnapshotService _snapshots;
    private readonly ElevationPolicy _elevationPolicy;
    private readonly Func<bool> _isElevated;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;

    public CliRunner(
        ProvisionService provision,
        Func<bool>? isElevated = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        ElevationPolicy? elevationPolicy = null)
    {
        _provision = provision;
        _snapshots = new SnapshotService(provision);
        _elevationPolicy = elevationPolicy ?? new ElevationPolicy();
        _isElevated = isElevated ?? PrivilegeHelper.IsAdministrator;
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
    }

    public int Run(string[] args, IReadOnlyList<BrowserInstance>? overrideBrowsers = null)
    {
        try
        {
            if (args.Length == 0 || args.Any(a => a is "--help" or "-h" or "/?"))
            {
                PrintHelp();
                return (int)CliExitCode.Success;
            }

            string? applyPath = null;
            string? exportPath = null;
            var mode = SnapshotApplyMode.Merge;
            bool dryRun = false;
            bool silent = false;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--apply":
                        if (i + 1 >= args.Length) return FailArgs("--apply 缺少文件路径参数。");
                        applyPath = args[++i];
                        break;

                    case "--export":
                        if (i + 1 >= args.Length) return FailArgs("--export 缺少输出文件路径参数。");
                        exportPath = args[++i];
                        break;

                    case "--mode":
                        if (i + 1 >= args.Length) return FailArgs("--mode 缺少参数值（merge 或 overwrite）。");
                        string rawMode = args[++i].ToLowerInvariant();
                        mode = rawMode switch
                        {
                            "merge" => SnapshotApplyMode.Merge,
                            "overwrite" => SnapshotApplyMode.Overwrite,
                            _ => throw new ArgumentException($"无效的 --mode 参数：{rawMode}")
                        };
                        break;

                    case "--dry-run":
                        dryRun = true;
                        break;

                    case "--silent":
                        silent = true;
                        break;

                    default:
                        return FailArgs($"未知参数：{args[i]}");
                }
            }

            if (string.IsNullOrWhiteSpace(applyPath) && string.IsNullOrWhiteSpace(exportPath))
            {
                return FailArgs("必须指定 --apply 或 --export。");
            }

            var browsers = overrideBrowsers ?? _provision.BrowserDetector.DetectAll();

            if (!string.IsNullOrWhiteSpace(exportPath))
            {
                _snapshots.Export(browsers, exportPath);
                if (!silent)
                {
                    _stdout.WriteLine($"已导出 {browsers.Count} 个浏览器实例的快照至：{exportPath}");
                }
                return (int)CliExitCode.Success;
            }

            // --apply 流程
            var (snapshot, extractedDir) = _snapshots.Load(applyPath!);
            var previews = _snapshots.Preview(snapshot, browsers, extractedDir);

            if (dryRun)
            {
                if (!silent)
                {
                    foreach (var p in previews)
                    {
                        _stdout.WriteLine($"[{p.DiffKind}] {p.Item.BrowserFamily} | {p.Item.ExtensionId} -> {p.Reason}");
                    }
                }
                bool anyBlocked = previews.All(p => p.DiffKind is SnapshotDiffKind.UnsupportedInEnvironment or SnapshotDiffKind.MissingOfflinePackage) && previews.Count > 0;
                return (int)(anyBlocked ? CliExitCode.EnvironmentBlocked : CliExitCode.Success);
            }

            if (_elevationPolicy.RequiresElevationForSnapshot(snapshot, browsers, _provision.Paths, mode) && !_isElevated())
            {
                _stderr.WriteLine("权限不足：应用包含 HKLM / Policies / ProgramData / Program Files 写入项，请在已提权的管理员会话中运行 CLI。");
                return (int)CliExitCode.InsufficientPrivileges;
            }

            var result = _snapshots.Apply(snapshot, browsers, mode, extractedDir, actor: "CLI");
            if (!silent)
            {
                _stdout.WriteLine($"应用完成：成功 {result.AppliedCount}，跳过 {result.SkippedCount}，失败 {result.FailedCount}。");
                foreach (var msg in result.Messages)
                {
                    _stdout.WriteLine("  - " + msg);
                }
            }

            if (result.FailedCount > 0)
            {
                return (int)CliExitCode.PartialFailure;
            }

            if (result.AppliedCount == 0 && result.PreviewItems.Any(p => p.DiffKind == SnapshotDiffKind.UnsupportedInEnvironment))
            {
                return (int)CliExitCode.EnvironmentBlocked;
            }

            return (int)CliExitCode.Success;
        }
        catch (ArgumentException ex)
        {
            _stderr.WriteLine(ex.Message);
            return (int)CliExitCode.InvalidArguments;
        }
        catch (UnauthorizedAccessException ex)
        {
            _stderr.WriteLine($"权限不足：{ex.Message}");
            return (int)CliExitCode.InsufficientPrivileges;
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"执行失败：{ex.Message}");
            return (int)CliExitCode.UnexpectedError;
        }
    }

    private int FailArgs(string message)
    {
        _stderr.WriteLine(message);
        PrintHelp();
        return (int)CliExitCode.InvalidArguments;
    }

    private void PrintHelp()
    {
        _stdout.WriteLine("""
ExtProvision CLI — Windows 浏览器预装扩展管理器

用法:
  ExtProvision.exe --apply <快照路径> [--mode merge|overwrite] [--dry-run] [--silent]
  ExtProvision.exe --export <输出路径> [--silent]
  ExtProvision.exe --help

参数:
  --apply <路径>     应用 *.extprovision.json 或 *.extprovision.zip 配置快照
  --export <路径>    导出当前系统检测到的多浏览器扩展配置快照
  --mode <模式>      merge（默认，合并增量）或 overwrite（覆盖目标浏览器受管条目）
  --dry-run          仅预检环境约束并打印变更计划，不写入系统
  --silent           静默模式（不弹出 UAC 对话框，减少标准输出）

退出码:
  0  成功
  1  参数错误
  2  权限不足（需在已提权管理员会话运行）
  3  环境策略或签名不满足前置条件
  4  部分条目应用失败
  5  未预期异常
""");
    }
}
