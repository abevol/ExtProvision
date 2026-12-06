using System.Text.Json;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Snapshots;
using ExtProvision.Core.Storage;

namespace ExtProvision.Core.Platform;

/// <summary>
/// 按需单次提权工作进程执行器：读取请求 JSON，在管理员上下文执行单次写入并将结果写回响应 JSON。
/// </summary>
public static class ElevatedOperationWorker
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static int ExecuteFromFile(
        string requestFilePath,
        string responseFilePath,
        IRegistryStore? registryOverride = null,
        Func<bool>? isElevatedOverride = null,
        Func<(bool IsDomainJoined, string? DomainName)>? adJoinProbeOverride = null)
    {
        ElevatedOperationResponse response;
        try
        {
            bool elevated = isElevatedOverride?.Invoke() ?? PrivilegeHelper.IsAdministrator();
            if (!elevated)
            {
                response = new ElevatedOperationResponse
                {
                    Success = false,
                    Message = "提权工作进程未能获得管理员权限。"
                };
                WriteResponse(responseFilePath, response);
                return (int)CliExitCode.InsufficientPrivileges;
            }

            if (!File.Exists(requestFilePath))
            {
                response = new ElevatedOperationResponse
                {
                    Success = false,
                    Message = $"找不到提权请求文件：{requestFilePath}"
                };
                WriteResponse(responseFilePath, response);
                return (int)CliExitCode.InvalidArguments;
            }

            var request = JsonSerializer.Deserialize<ElevatedOperationRequest>(File.ReadAllText(requestFilePath), JsonOptions);
            if (request == null)
            {
                response = new ElevatedOperationResponse
                {
                    Success = false,
                    Message = "无法反序列化提权请求文件。"
                };
                WriteResponse(responseFilePath, response);
                return (int)CliExitCode.InvalidArguments;
            }

            // 关键：使用调用方传入的 CallerUserDataRoot，防止跨账户 OTS 提权写入管理员账户自己的 LocalAppData
            var paths = new AppPaths(request.CallerUserDataRoot, request.ManagedPackagesRoot);
            var service = new ProvisionService(registryOverride, paths, adJoinProbeOverride);
            response = ExecuteRequest(service, request);
        }
        catch (Exception ex)
        {
            response = new ElevatedOperationResponse
            {
                Success = false,
                Message = $"提权执行异常：{ex.Message}"
            };
        }

        WriteResponse(responseFilePath, response);
        return response.Success ? (int)CliExitCode.Success : (int)CliExitCode.UnexpectedError;
    }

    public static ElevatedOperationResponse ExecuteRequest(ProvisionService service, ElevatedOperationRequest request)
    {
        ProvisionOperationResult opResult;
        switch (request.OperationKind)
        {
            case ElevatedOperationKind.AddOnline:
                if (request.Browser == null || string.IsNullOrWhiteSpace(request.ExtensionId) ||
                    string.IsNullOrWhiteSpace(request.UpdateOrInstallUrl) || request.Mode == null)
                {
                    return Fail("AddOnline 请求参数不完整。");
                }
                opResult = service.AddOrUpdateOnlineExtension(
                    request.Browser,
                    request.ExtensionId,
                    request.UpdateOrInstallUrl,
                    request.Mode.Value,
                    request.UseMachineScopeForRecommended,
                    request.Actor);
                return FromOp(opResult);

            case ElevatedOperationKind.DeployOffline:
                if (request.Browser == null || string.IsNullOrWhiteSpace(request.LocalPackagePath))
                {
                    return Fail("DeployOffline 请求参数不完整。");
                }
                var parsed = PackageParser.Parse(request.LocalPackagePath);
                opResult = service.DeployOfflinePackage(request.Browser, parsed, request.ForceInstalledForFirefox, request.Actor);
                return FromOp(opResult);

            case ElevatedOperationKind.SwitchMode:
                if (request.Browser == null || request.Entry == null || request.Mode == null)
                {
                    return Fail("SwitchMode 请求参数不完整。");
                }
                opResult = service.SwitchMode(request.Browser, request.Entry, request.Mode.Value, request.Actor);
                return FromOp(opResult);

            case ElevatedOperationKind.Disable:
                if (request.Browser == null || request.Entry == null)
                {
                    return Fail("Disable 请求参数不完整。");
                }
                opResult = service.DisableExtension(request.Browser, request.Entry, request.Actor);
                return FromOp(opResult);

            case ElevatedOperationKind.Enable:
                if (request.Browser == null || string.IsNullOrWhiteSpace(request.ExtensionId))
                {
                    return Fail("Enable 请求参数不完整。");
                }
                opResult = service.EnableExtension(request.Browser, request.ExtensionId, request.Actor);
                return FromOp(opResult);

            case ElevatedOperationKind.Delete:
                if (request.Browser == null || request.Entry == null)
                {
                    return Fail("Delete 请求参数不完整。");
                }
                opResult = service.DeleteExtension(request.Browser, request.Entry, request.Actor);
                return FromOp(opResult);

            case ElevatedOperationKind.RollbackTransaction:
                if (string.IsNullOrWhiteSpace(request.TransactionId))
                {
                    return Fail("RollbackTransaction 请求缺少 TransactionId。");
                }
                opResult = service.RollbackTransaction(request.TransactionId);
                return FromOp(opResult);

            case ElevatedOperationKind.ApplySnapshot:
                if (request.Snapshot == null || request.AllBrowsers == null || request.SnapshotApplyMode == null)
                {
                    return Fail("ApplySnapshot 请求参数不完整。");
                }
                var snapshotService = new SnapshotService(service);
                var applyRes = snapshotService.Apply(
                    request.Snapshot,
                    request.AllBrowsers,
                    request.SnapshotApplyMode.Value,
                    request.ExtractedPackagesDir,
                    request.Actor);
                return new ElevatedOperationResponse
                {
                    Success = applyRes.Success,
                    Message = $"快照应用完成：成功 {applyRes.AppliedCount}，跳过 {applyRes.SkippedCount}，失败 {applyRes.FailedCount}。",
                    TransactionId = applyRes.TransactionId,
                    AppliedCount = applyRes.AppliedCount,
                    SkippedCount = applyRes.SkippedCount,
                    FailedCount = applyRes.FailedCount,
                    Warnings = applyRes.Messages
                };

            default:
                return Fail($"不支持的提权操作：{request.OperationKind}");
        }
    }

    private static ElevatedOperationResponse FromOp(ProvisionOperationResult op) =>
        new()
        {
            Success = op.Success,
            BlockedByEnvironment = op.BlockedByEnvironment,
            Message = op.Message,
            TransactionId = op.TransactionId,
            Warnings = op.Warnings.ToList()
        };

    private static ElevatedOperationResponse Fail(string message) =>
        new() { Success = false, Message = message };

    private static void WriteResponse(string path, ElevatedOperationResponse response)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(path, JsonSerializer.Serialize(response, JsonOptions));
    }
}
