using System.Text.Json;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Platform;
using ExtProvision.Core.Storage;
using ExtProvision.Core.Tests.TestHelpers;
using Xunit;

namespace ExtProvision.Core.Tests;

public sealed class ElevationAndWorkerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ExtProvUac_{Guid.NewGuid():N}");

    [Fact]
    public void ElevationPolicy_AccuratelyDistinguishesUserSystemPortableAndTransactionScopes()
    {
        var policy = new ElevationPolicy(path =>
            path.StartsWith(@"C:\Program Files", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"C:\ProgramData", StringComparison.OrdinalIgnoreCase));

        var chrome = new BrowserInstance
        {
            Id = "chrome-stable",
            Family = BrowserFamily.Chrome,
            Channel = BrowserChannel.Stable,
            DisplayName = "Chrome",
            ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            InstallDirectory = @"C:\Program Files\Google\Chrome\Application"
        };

        var portableFirefox = new BrowserInstance
        {
            Id = "custom-ff",
            Family = BrowserFamily.Firefox,
            Channel = BrowserChannel.CustomPortable,
            DisplayName = "Firefox Portable",
            ExecutablePath = @"D:\Apps\FirefoxPortable\firefox.exe",
            InstallDirectory = @"D:\Apps\FirefoxPortable",
            IsPortable = true
        };

        var programFilesFirefox = new BrowserInstance
        {
            Id = "ff-release",
            Family = BrowserFamily.Firefox,
            Channel = BrowserChannel.Stable,
            DisplayName = "Firefox",
            ExecutablePath = @"C:\Program Files\Mozilla Firefox\firefox.exe",
            InstallDirectory = @"C:\Program Files\Mozilla Firefox"
        };

        // 1. 在线写入判定
        Assert.False(policy.RequiresElevationForOnlineWrite(chrome, ProvisionMode.Recommended, useMachineScope: false));
        Assert.True(policy.RequiresElevationForOnlineWrite(chrome, ProvisionMode.Recommended, useMachineScope: true));
        Assert.True(policy.RequiresElevationForOnlineWrite(chrome, ProvisionMode.ForceInstalled, useMachineScope: false));
        Assert.False(policy.RequiresElevationForOnlineWrite(portableFirefox, ProvisionMode.ForceInstalled, useMachineScope: false));
        Assert.True(policy.RequiresElevationForOnlineWrite(programFilesFirefox, ProvisionMode.Recommended, useMachineScope: false));

        // 2. 卡片条目操作判定
        var hkcuEntry = new ExtensionEntry
        {
            BrowserId = chrome.Id,
            BrowserFamily = BrowserFamily.Chrome,
            ExtensionId = new string('a', 32),
            Mode = ProvisionMode.Recommended,
            Source = ProvisionSource.UserRegistry,
            IsEnabled = true
        };
        Assert.False(policy.RequiresElevationForEntryAction(chrome, hkcuEntry, "Disable"));
        Assert.False(policy.RequiresElevationForEntryAction(chrome, hkcuEntry, "Delete"));
        Assert.True(policy.RequiresElevationForEntryAction(chrome, hkcuEntry, "SwitchMode"));

        var disabledForceEntry = new ExtensionEntry
        {
            BrowserId = chrome.Id,
            BrowserFamily = BrowserFamily.Chrome,
            ExtensionId = new string('b', 32),
            Mode = ProvisionMode.ForceInstalled,
            Source = ProvisionSource.DisabledLocalStore,
            IsEnabled = false
        };
        Assert.False(policy.RequiresElevationForEntryAction(chrome, disabledForceEntry, "Delete"));
        Assert.True(policy.RequiresElevationForEntryAction(chrome, disabledForceEntry, "Enable"));

        // 3. 事务回滚判定（HKCU 事务免提权，HKLM 事务需提权）
        var hkcuTx = new ProvisionTransaction
        {
            TransactionId = "tx1",
            TimestampUtc = DateTimeOffset.UtcNow,
            Summary = "HKCU add"
        };
        hkcuTx.Operations.Add(new TransactionOperation
        {
            OperationType = TransactionOperationType.RegistryValueChange,
            Hive = RegistryHiveKind.CurrentUser,
            View = RegistryViewKind.Default,
            KeyPath = @"Software\Google\Chrome\Extensions\aaaa",
            ValueName = "update_url"
        });
        Assert.False(policy.RequiresElevationForTransaction(hkcuTx));

        var hklmTx = new ProvisionTransaction
        {
            TransactionId = "tx2",
            TimestampUtc = DateTimeOffset.UtcNow,
            Summary = "HKLM add"
        };
        hklmTx.Operations.Add(new TransactionOperation
        {
            OperationType = TransactionOperationType.RegistryValueChange,
            Hive = RegistryHiveKind.LocalMachine,
            View = RegistryViewKind.Registry64,
            KeyPath = @"SOFTWARE\Policies\Google\Chrome\ExtensionInstallForcelist",
            ValueName = "1"
        });
        Assert.True(policy.RequiresElevationForTransaction(hklmTx));
    }

    [Fact]
    public void ElevatedOperationWorker_ExecutesInCallerUserDataRootAndSupportsFullLifecycle()
    {
        Directory.CreateDirectory(_tempRoot);
        string callerUserRoot = Path.Combine(_tempRoot, "CallerUserData");
        string managedPkgRoot = Path.Combine(_tempRoot, "ManagedPackages");
        var reg = new InMemoryRegistryStore();

        var chrome = new BrowserInstance
        {
            Id = "chrome-stable",
            Family = BrowserFamily.Chrome,
            Channel = BrowserChannel.Stable,
            DisplayName = "Google Chrome",
            ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            InstallDirectory = @"C:\Program Files\Google\Chrome\Application"
        };

        string extId = new string('c', 32);
        string reqPath = Path.Combine(_tempRoot, "req.json");
        string resPath = Path.Combine(_tempRoot, "res.json");

        // 1. 通过 Worker 写入 ForceInstalled 扩展，验证未提权被拒 (InsufficientPrivileges = 2)
        File.WriteAllText(reqPath, JsonSerializer.Serialize(new ElevatedOperationRequest
        {
            OperationKind = ElevatedOperationKind.AddOnline,
            CallerUserDataRoot = callerUserRoot,
            ManagedPackagesRoot = managedPkgRoot,
            Browser = chrome,
            ExtensionId = extId,
            UpdateOrInstallUrl = StoreUrlParser.ChromeWebStoreUpdateUrl,
            Mode = ProvisionMode.ForceInstalled
        }));

        int deniedExit = ElevatedOperationWorker.ExecuteFromFile(reqPath, resPath, reg, isElevatedOverride: () => false);
        Assert.Equal((int)CliExitCode.InsufficientPrivileges, deniedExit);

        // 2. 模拟已提权执行 AddOnline，验证事务写入 callerUserRoot（而非管理员账户目录）
        int okExit = ElevatedOperationWorker.ExecuteFromFile(reqPath, resPath, reg, isElevatedOverride: () => true);
        Assert.Equal((int)CliExitCode.Success, okExit);

        var addResp = JsonSerializer.Deserialize<ElevatedOperationResponse>(File.ReadAllText(resPath))!;
        Assert.True(addResp.Success);
        Assert.False(string.IsNullOrWhiteSpace(addResp.TransactionId));
        Assert.True(Directory.Exists(Path.Combine(callerUserRoot, "transactions")));

        // 3. 验证调用方视角审计可见，且可通过 Worker 执行 Disable -> RollbackTransaction
        var callerService = new ProvisionService(reg, new AppPaths(callerUserRoot, managedPkgRoot), () => (false, null));
        var activeEntry = callerService.AuditBrowser(chrome).Entries.Single(e => e.ExtensionId == extId);
        Assert.Equal(ProvisionMode.ForceInstalled, activeEntry.Mode);

        File.WriteAllText(reqPath, JsonSerializer.Serialize(new ElevatedOperationRequest
        {
            OperationKind = ElevatedOperationKind.Disable,
            CallerUserDataRoot = callerUserRoot,
            ManagedPackagesRoot = managedPkgRoot,
            Browser = chrome,
            Entry = activeEntry
        }));
        Assert.Equal((int)CliExitCode.Success, ElevatedOperationWorker.ExecuteFromFile(reqPath, resPath, reg, isElevatedOverride: () => true));
        Assert.False(callerService.AuditBrowser(chrome).Entries.Single(e => e.ExtensionId == extId).IsEnabled);

        // 4. 通过 Worker 回滚首次 AddOnline 事务（先恢复停用状态，再回滚）
        File.WriteAllText(reqPath, JsonSerializer.Serialize(new ElevatedOperationRequest
        {
            OperationKind = ElevatedOperationKind.Enable,
            CallerUserDataRoot = callerUserRoot,
            ManagedPackagesRoot = managedPkgRoot,
            Browser = chrome,
            ExtensionId = extId
        }));
        Assert.Equal((int)CliExitCode.Success, ElevatedOperationWorker.ExecuteFromFile(reqPath, resPath, reg, isElevatedOverride: () => true));

        File.WriteAllText(reqPath, JsonSerializer.Serialize(new ElevatedOperationRequest
        {
            OperationKind = ElevatedOperationKind.RollbackTransaction,
            CallerUserDataRoot = callerUserRoot,
            ManagedPackagesRoot = managedPkgRoot,
            TransactionId = addResp.TransactionId
        }));
        Assert.Equal((int)CliExitCode.Success, ElevatedOperationWorker.ExecuteFromFile(reqPath, resPath, reg, isElevatedOverride: () => true));
        Assert.Empty(callerService.AuditBrowser(chrome).Entries);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
