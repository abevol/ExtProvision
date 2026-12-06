namespace ExtProvision.Core.Storage;

/// <summary>
/// ExtProvision 运行时数据目录与受管离线包路径管理（支持测试注入隔离根目录）。
/// </summary>
public sealed class AppPaths
{
    public string UserDataRoot { get; }
    public string ManagedPackagesRoot { get; }
    public string TransactionsDirectory => Path.Combine(UserDataRoot, "transactions");
    public string AuditLogFile => Path.Combine(UserDataRoot, "audit.jsonl");
    public string DisabledStateFile => Path.Combine(UserDataRoot, "disabled-entries.json");
    public string CustomBrowsersFile => Path.Combine(UserDataRoot, "custom-browsers.json");
    public string FileBackupsDirectory => Path.Combine(UserDataRoot, "file-backups");

    public AppPaths(string? userDataRoot = null, string? managedPackagesRoot = null)
    {
        UserDataRoot = userDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExtProvision");

        ManagedPackagesRoot = managedPackagesRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ExtProvision",
            "packages");
    }

    public void EnsureUserDirectories()
    {
        Directory.CreateDirectory(UserDataRoot);
        Directory.CreateDirectory(TransactionsDirectory);
        Directory.CreateDirectory(FileBackupsDirectory);
    }

    public void EnsureManagedPackagesDirectory()
    {
        Directory.CreateDirectory(ManagedPackagesRoot);
    }
}
