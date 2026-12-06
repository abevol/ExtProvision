using System.Security;
using System.Text;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;

namespace ExtProvision.Core.Storage;

/// <summary>
/// 离线扩展包统一托管与 Chromium updates.xml 清单生成结果。
/// </summary>
public sealed class HostedPackageResult
{
    public required string HostedPackagePath { get; init; }
    public required string PackageFileName { get; init; }
    public required string Sha256 { get; init; }
    public required string InstallOrUpdateUrl { get; init; }
    public string? UpdatesXmlPath { get; init; }
}

/// <summary>
/// 离线 .crx / .xpi 包统一托管目录与 updates.xml 生成器。
/// </summary>
public sealed class PackageHostManager
{
    private readonly AppPaths _paths;
    private readonly TransactionManager _transactions;

    public PackageHostManager(AppPaths paths, TransactionManager transactions)
    {
        _paths = paths;
        _transactions = transactions;
    }

    /// <summary>
    /// 将本地离线包复制至受管目录并生成对应安装 URL（Chromium 额外生成 updates.xml）。
    /// </summary>
    public HostedPackageResult HostPackage(
        BrowserFamily family,
        ParsedPackage parsed,
        ProvisionTransaction transaction)
    {
        _paths.EnsureManagedPackagesDirectory();

        string safeId = SanitizeFileName(parsed.ExtensionId);
        string ext = parsed.PackageKind == "xpi" ? ".xpi" : ".crx";
        string packageFileName = $"{safeId}{ext}";
        string targetPkgPath = Path.Combine(_paths.ManagedPackagesRoot, packageFileName);

        if (!string.Equals(Path.GetFullPath(parsed.FilePath), Path.GetFullPath(targetPkgPath), StringComparison.OrdinalIgnoreCase))
        {
            transaction.Operations.Add(_transactions.CaptureFileBackupOperation(targetPkgPath));
            File.Copy(parsed.FilePath, targetPkgPath, overwrite: true);
        }

        if (family == BrowserFamily.Firefox)
        {
            string fileUri = new Uri(targetPkgPath).AbsoluteUri;
            return new HostedPackageResult
            {
                HostedPackagePath = targetPkgPath,
                PackageFileName = packageFileName,
                Sha256 = parsed.Sha256,
                InstallOrUpdateUrl = fileUri
            };
        }

        string xmlPath = Path.Combine(_paths.ManagedPackagesRoot, $"{safeId}.updates.xml");
        transaction.Operations.Add(_transactions.CaptureFileBackupOperation(xmlPath));

        string codebaseUri = new Uri(targetPkgPath).AbsoluteUri;
        string version = string.IsNullOrWhiteSpace(parsed.Version) ? "1.0.0" : parsed.Version;
        string xmlContent =
            $"<?xml version='1.0' encoding='UTF-8'?>\n" +
            $"<gupdate xmlns='http://www.google.com/update2/response' protocol='2.0'>\n" +
            $"  <app appid='{SecurityElement.Escape(parsed.ExtensionId)}'>\n" +
            $"    <updatecheck codebase='{SecurityElement.Escape(codebaseUri)}' version='{SecurityElement.Escape(version)}' />\n" +
            $"  </app>\n" +
            $"</gupdate>\n";

        File.WriteAllText(xmlPath, xmlContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return new HostedPackageResult
        {
            HostedPackagePath = targetPkgPath,
            PackageFileName = packageFileName,
            Sha256 = parsed.Sha256,
            UpdatesXmlPath = xmlPath,
            InstallOrUpdateUrl = new Uri(xmlPath).AbsoluteUri
        };
    }

    public string? FindManagedPackagePath(string packageFileName)
    {
        string candidate = Path.Combine(_paths.ManagedPackagesRoot, Path.GetFileName(packageFileName));
        return File.Exists(candidate) ? candidate : null;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        return sb.ToString();
    }
}
