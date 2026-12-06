using Microsoft.Win32;

namespace ExtProvision.Core.Platform;

/// <summary>
/// 注册表根键抽象。
/// </summary>
public enum RegistryHiveKind
{
    CurrentUser,
    LocalMachine
}

/// <summary>
/// 32/64 位注册表视图抽象。
/// </summary>
public enum RegistryViewKind
{
    Default,
    Registry32,
    Registry64
}

/// <summary>
/// 注册表值类型抽象。
/// </summary>
public enum RegistryValueKindKind
{
    String,
    DWord,
    ExpandString,
    MultiString
}

/// <summary>
/// 可测试的 Windows 注册表读写抽象接口。
/// </summary>
public interface IRegistryStore
{
    bool KeyExists(RegistryHiveKind hive, RegistryViewKind view, string keyPath);
    IReadOnlyList<string> GetSubKeyNames(RegistryHiveKind hive, RegistryViewKind view, string keyPath);
    IReadOnlyList<string> GetValueNames(RegistryHiveKind hive, RegistryViewKind view, string keyPath);
    object? GetValue(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName);
    RegistryValueKindKind? GetValueKind(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName);
    void CreateKey(RegistryHiveKind hive, RegistryViewKind view, string keyPath);
    void SetValue(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName, object value, RegistryValueKindKind kind = RegistryValueKindKind.String);
    void DeleteValue(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName);
    void DeleteKeyTree(RegistryHiveKind hive, RegistryViewKind view, string keyPath);
}

/// <summary>
/// 基于 Microsoft.Win32.Registry 的真实 Windows 注册表访问实现。
/// </summary>
public sealed class WindowsRegistryStore : IRegistryStore
{
    private static RegistryHive ToWinHive(RegistryHiveKind hive) => hive switch
    {
        RegistryHiveKind.CurrentUser => RegistryHive.CurrentUser,
        RegistryHiveKind.LocalMachine => RegistryHive.LocalMachine,
        _ => throw new ArgumentOutOfRangeException(nameof(hive))
    };

    private static RegistryView ToWinView(RegistryViewKind view) => view switch
    {
        RegistryViewKind.Default => RegistryView.Default,
        RegistryViewKind.Registry32 => RegistryView.Registry32,
        RegistryViewKind.Registry64 => RegistryView.Registry64,
        _ => throw new ArgumentOutOfRangeException(nameof(view))
    };

    private static RegistryValueKind ToWinValueKind(RegistryValueKindKind kind) => kind switch
    {
        RegistryValueKindKind.String => RegistryValueKind.String,
        RegistryValueKindKind.DWord => RegistryValueKind.DWord,
        RegistryValueKindKind.ExpandString => RegistryValueKind.ExpandString,
        RegistryValueKindKind.MultiString => RegistryValueKind.MultiString,
        _ => RegistryValueKind.String
    };

    private static RegistryValueKindKind FromWinValueKind(RegistryValueKind kind) => kind switch
    {
        RegistryValueKind.DWord => RegistryValueKindKind.DWord,
        RegistryValueKind.ExpandString => RegistryValueKindKind.ExpandString,
        RegistryValueKind.MultiString => RegistryValueKindKind.MultiString,
        _ => RegistryValueKindKind.String
    };

    public bool KeyExists(RegistryHiveKind hive, RegistryViewKind view, string keyPath)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(ToWinHive(hive), ToWinView(view));
            using var subKey = baseKey.OpenSubKey(keyPath, writable: false);
            return subKey != null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public IReadOnlyList<string> GetSubKeyNames(RegistryHiveKind hive, RegistryViewKind view, string keyPath)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(ToWinHive(hive), ToWinView(view));
            using var subKey = baseKey.OpenSubKey(keyPath, writable: false);
            return subKey?.GetSubKeyNames() ?? Array.Empty<string>();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Array.Empty<string>();
        }
    }

    public IReadOnlyList<string> GetValueNames(RegistryHiveKind hive, RegistryViewKind view, string keyPath)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(ToWinHive(hive), ToWinView(view));
            using var subKey = baseKey.OpenSubKey(keyPath, writable: false);
            return subKey?.GetValueNames() ?? Array.Empty<string>();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Array.Empty<string>();
        }
    }

    public object? GetValue(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(ToWinHive(hive), ToWinView(view));
            using var subKey = baseKey.OpenSubKey(keyPath, writable: false);
            return subKey?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public RegistryValueKindKind? GetValueKind(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(ToWinHive(hive), ToWinView(view));
            using var subKey = baseKey.OpenSubKey(keyPath, writable: false);
            if (subKey == null || !subKey.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
            {
                return null;
            }
            return FromWinValueKind(subKey.GetValueKind(valueName));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public void CreateKey(RegistryHiveKind hive, RegistryViewKind view, string keyPath)
    {
        using var baseKey = RegistryKey.OpenBaseKey(ToWinHive(hive), ToWinView(view));
        using var subKey = baseKey.CreateSubKey(keyPath, writable: true);
        if (subKey == null)
        {
            throw new IOException($"无法创建注册表项：{hive}\\{keyPath}");
        }
    }

    public void SetValue(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName, object value, RegistryValueKindKind kind = RegistryValueKindKind.String)
    {
        using var baseKey = RegistryKey.OpenBaseKey(ToWinHive(hive), ToWinView(view));
        using var subKey = baseKey.CreateSubKey(keyPath, writable: true)
            ?? throw new IOException($"无法打开或创建注册表项：{hive}\\{keyPath}");
        object normalized = kind == RegistryValueKindKind.DWord && value is string s && int.TryParse(s, out var parsed)
            ? parsed
            : value;
        subKey.SetValue(valueName, normalized, ToWinValueKind(kind));
    }

    public void DeleteValue(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName)
    {
        using var baseKey = RegistryKey.OpenBaseKey(ToWinHive(hive), ToWinView(view));
        using var subKey = baseKey.OpenSubKey(keyPath, writable: true);
        subKey?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    public void DeleteKeyTree(RegistryHiveKind hive, RegistryViewKind view, string keyPath)
    {
        using var baseKey = RegistryKey.OpenBaseKey(ToWinHive(hive), ToWinView(view));
        baseKey.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
    }
}
