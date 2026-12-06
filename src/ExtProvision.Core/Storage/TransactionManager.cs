using System.Text.Json;
using System.Text.Json.Nodes;
using ExtProvision.Core.Models;
using ExtProvision.Core.Platform;

namespace ExtProvision.Core.Storage;

/// <summary>
/// 结构化事务日志与精确逆操作（Undo Diff）回滚管理器。
/// </summary>
public sealed class TransactionManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly AppPaths _paths;

    public TransactionManager(AppPaths paths)
    {
        _paths = paths;
    }

    public ProvisionTransaction CreateTransaction(string summary, string? browserId = null, string actor = "GUI")
    {
        return new ProvisionTransaction
        {
            TransactionId = Guid.NewGuid().ToString("N")[..12],
            TimestampUtc = DateTimeOffset.UtcNow,
            Summary = summary,
            BrowserId = browserId,
            Actor = actor
        };
    }

    /// <summary>
    /// 持久化事务详情并追加不可篡改格式审计日志。
    /// </summary>
    public void Commit(ProvisionTransaction transaction)
    {
        if (transaction.Operations.Count == 0)
        {
            return;
        }

        _paths.EnsureUserDirectories();
        string txFile = GetTransactionFilePath(transaction);
        File.WriteAllText(txFile, JsonSerializer.Serialize(transaction, JsonOptions));

        AppendAuditLine(new
        {
            eventType = "commit",
            transaction.TransactionId,
            transaction.TimestampUtc,
            transaction.Actor,
            transaction.BrowserId,
            transaction.Summary,
            operationCount = transaction.Operations.Count
        });
    }

    /// <summary>
    /// 读取全部事务历史（按时间倒序）。
    /// </summary>
    public IReadOnlyList<ProvisionTransaction> ListTransactions()
    {
        if (!Directory.Exists(_paths.TransactionsDirectory))
        {
            return Array.Empty<ProvisionTransaction>();
        }

        var list = new List<ProvisionTransaction>();
        foreach (var file in Directory.GetFiles(_paths.TransactionsDirectory, "*.json"))
        {
            try
            {
                var tx = JsonSerializer.Deserialize<ProvisionTransaction>(File.ReadAllText(file), JsonOptions);
                if (tx != null)
                {
                    list.Add(tx);
                }
            }
            catch
            {
                // 跳过损坏的历史事务文件
            }
        }

        return list.OrderByDescending(t => t.TimestampUtc).ToList();
    }

    /// <summary>
    /// 按结构化 Undo Diff 逆序精准回滚指定事务。
    /// </summary>
    public ProvisionOperationResult Rollback(string transactionId, IRegistryStore registry)
    {
        var txFile = FindTransactionFile(transactionId);
        if (txFile == null)
        {
            return ProvisionOperationResult.Fail($"未找到事务记录：{transactionId}。");
        }

        var transaction = JsonSerializer.Deserialize<ProvisionTransaction>(File.ReadAllText(txFile), JsonOptions);
        if (transaction == null)
        {
            return ProvisionOperationResult.Fail($"事务文件无法解析：{transactionId}。");
        }

        if (transaction.RolledBack)
        {
            return ProvisionOperationResult.Fail($"事务 {transactionId} 此前已回滚，禁止重复还原。");
        }

        // 逆序执行每一步还原操作
        for (int i = transaction.Operations.Count - 1; i >= 0; i--)
        {
            var op = transaction.Operations[i];
            ApplyReverseOperation(op, registry);
        }

        transaction.RolledBack = true;
        transaction.RolledBackAtUtc = DateTimeOffset.UtcNow;
        File.WriteAllText(txFile, JsonSerializer.Serialize(transaction, JsonOptions));

        AppendAuditLine(new
        {
            eventType = "rollback",
            transaction.TransactionId,
            rolledBackAtUtc = transaction.RolledBackAtUtc,
            transaction.Summary
        });

        return ProvisionOperationResult.Ok($"已精准回滚事务 {transaction.TransactionId}（{transaction.Summary}）。", transaction.TransactionId);
    }

    /// <summary>
    /// 为即将覆写的目标文件生成备份并返回 FileCopyOrReplace 事务操作记录。
    /// </summary>
    public TransactionOperation CaptureFileBackupOperation(string targetFilePath)
    {
        _paths.EnsureUserDirectories();
        bool existed = File.Exists(targetFilePath);
        string? backupPath = null;
        if (existed)
        {
            backupPath = Path.Combine(
                _paths.FileBackupsDirectory,
                $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}_{Path.GetFileName(targetFilePath)}");
            File.Copy(targetFilePath, backupPath, overwrite: true);
        }

        return new TransactionOperation
        {
            OperationType = TransactionOperationType.FileCopyOrReplace,
            TargetFilePath = targetFilePath,
            FileExistedBefore = existed,
            BackupCopyPath = backupPath
        };
    }

    private static void ApplyReverseOperation(TransactionOperation op, IRegistryStore registry)
    {
        switch (op.OperationType)
        {
            case TransactionOperationType.RegistryValueChange:
                if (op.Hive == null || op.View == null || op.KeyPath == null || op.ValueName == null || op.BeforeValue == null)
                {
                    return;
                }

                if (op.BeforeValue.Exists)
                {
                    registry.SetValue(
                        op.Hive.Value,
                        op.View.Value,
                        op.KeyPath,
                        op.ValueName,
                        op.BeforeValue.Value ?? string.Empty,
                        op.BeforeValue.ValueKind);
                }
                else
                {
                    registry.DeleteValue(op.Hive.Value, op.View.Value, op.KeyPath, op.ValueName);
                }
                break;

            case TransactionOperationType.RegistryKeyChange:
                if (op.Hive == null || op.View == null || op.KeyPath == null)
                {
                    return;
                }

                if (op.KeyExistedBefore == true)
                {
                    registry.CreateKey(op.Hive.Value, op.View.Value, op.KeyPath);
                }
                else
                {
                    registry.DeleteKeyTree(op.Hive.Value, op.View.Value, op.KeyPath);
                }
                break;

            case TransactionOperationType.FirefoxPolicyEntryChange:
                RestoreFirefoxPolicyEntry(op);
                break;

            case TransactionOperationType.FileCopyOrReplace:
                if (string.IsNullOrWhiteSpace(op.TargetFilePath))
                {
                    return;
                }

                if (op.FileExistedBefore && !string.IsNullOrWhiteSpace(op.BackupCopyPath) && File.Exists(op.BackupCopyPath))
                {
                    string? parent = Path.GetDirectoryName(op.TargetFilePath);
                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    File.Copy(op.BackupCopyPath, op.TargetFilePath, overwrite: true);
                }
                else if (!op.FileExistedBefore && File.Exists(op.TargetFilePath))
                {
                    File.Delete(op.TargetFilePath);
                }
                break;
        }
    }

    private static void RestoreFirefoxPolicyEntry(TransactionOperation op)
    {
        if (string.IsNullOrWhiteSpace(op.PolicyFilePath) || string.IsNullOrWhiteSpace(op.PolicyExtensionId))
        {
            return;
        }

        if (!op.PolicyFileExistedBefore && op.BeforePolicyNodeJson == null)
        {
            // 若原文件不存在且当前仅剩被撤销的节点，按是否还剩其他策略决定清理
            if (!File.Exists(op.PolicyFilePath))
            {
                return;
            }
        }

        if (!File.Exists(op.PolicyFilePath))
        {
            if (op.BeforePolicyNodeJson == null)
            {
                return;
            }
            string? dir = Path.GetDirectoryName(op.PolicyFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(op.PolicyFilePath, """{"policies":{"ExtensionSettings":{}}}""");
        }

        var root = JsonNode.Parse(File.ReadAllText(op.PolicyFilePath)) as JsonObject ?? new JsonObject();
        var policies = root["policies"] as JsonObject ?? new JsonObject();
        root["policies"] = policies;

        var extSettings = policies["ExtensionSettings"] as JsonObject ?? new JsonObject();
        policies["ExtensionSettings"] = extSettings;

        if (op.BeforePolicyNodeJson == null)
        {
            extSettings.Remove(op.PolicyExtensionId);
            if (extSettings.Count == 0)
            {
                policies.Remove("ExtensionSettings");
            }
        }
        else
        {
            extSettings[op.PolicyExtensionId] = JsonNode.Parse(op.BeforePolicyNodeJson);
        }

        if (!op.PolicyFileExistedBefore && policies.Count == 0)
        {
            File.Delete(op.PolicyFilePath);
            return;
        }

        File.WriteAllText(op.PolicyFilePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private string GetTransactionFilePath(ProvisionTransaction tx) =>
        Path.Combine(_paths.TransactionsDirectory, $"{tx.TimestampUtc:yyyyMMddHHmmssfff}_{tx.TransactionId}.json");

    private string? FindTransactionFile(string transactionId)
    {
        if (!Directory.Exists(_paths.TransactionsDirectory))
        {
            return null;
        }

        return Directory.GetFiles(_paths.TransactionsDirectory, $"*_{transactionId}.json").FirstOrDefault();
    }

    private void AppendAuditLine(object payload)
    {
        try
        {
            string line = JsonSerializer.Serialize(payload) + Environment.NewLine;
            File.AppendAllText(_paths.AuditLogFile, line);
        }
        catch
        {
            // 审计日志追加失败不应掩盖主流程状态
        }
    }
}
