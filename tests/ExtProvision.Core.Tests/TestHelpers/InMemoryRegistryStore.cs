using ExtProvision.Core.Platform;

namespace ExtProvision.Core.Tests.TestHelpers;

/// <summary>
/// 全内存注册表替身（按 Hive + View 严格隔离，用于验证 32/64 位视图正确性且绝不污染宿主系统）。
/// </summary>
public sealed class InMemoryRegistryStore : IRegistryStore
{
    private sealed class KeyNode
    {
        public Dictionary<string, (object Value, RegistryValueKindKind Kind)> Values { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<(RegistryHiveKind Hive, RegistryViewKind View, string KeyPath), KeyNode> _keys = new();

    private static string NormalizePath(string path) =>
        path.Trim('\\').ToUpperInvariant();

    public bool KeyExists(RegistryHiveKind hive, RegistryViewKind view, string keyPath) =>
        _keys.ContainsKey((hive, view, NormalizePath(keyPath)));

    public IReadOnlyList<string> GetSubKeyNames(RegistryHiveKind hive, RegistryViewKind view, string keyPath)
    {
        string prefix = NormalizePath(keyPath);
        string prefixWithSlash = string.IsNullOrEmpty(prefix) ? string.Empty : prefix + "\\";
        var subKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var k in _keys.Keys)
        {
            if (k.Hive != hive || k.View != view) continue;
            if (!k.KeyPath.StartsWith(prefixWithSlash, StringComparison.OrdinalIgnoreCase)) continue;

            string remainder = k.KeyPath[prefixWithSlash.Length..];
            if (string.IsNullOrEmpty(remainder)) continue;
            int slash = remainder.IndexOf('\\');
            subKeys.Add(slash < 0 ? remainder : remainder[..slash]);
        }

        return subKeys.ToList();
    }

    public IReadOnlyList<string> GetValueNames(RegistryHiveKind hive, RegistryViewKind view, string keyPath)
    {
        if (!_keys.TryGetValue((hive, view, NormalizePath(keyPath)), out var node))
        {
            return Array.Empty<string>();
        }
        return node.Values.Keys.ToList();
    }

    public object? GetValue(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName)
    {
        if (_keys.TryGetValue((hive, view, NormalizePath(keyPath)), out var node) &&
            node.Values.TryGetValue(valueName, out var entry))
        {
            return entry.Value;
        }
        return null;
    }

    public RegistryValueKindKind? GetValueKind(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName)
    {
        if (_keys.TryGetValue((hive, view, NormalizePath(keyPath)), out var node) &&
            node.Values.TryGetValue(valueName, out var entry))
        {
            return entry.Kind;
        }
        return null;
    }

    public void CreateKey(RegistryHiveKind hive, RegistryViewKind view, string keyPath)
    {
        var norm = NormalizePath(keyPath);
        var parts = norm.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string current = string.Empty;
        foreach (var part in parts)
        {
            current = string.IsNullOrEmpty(current) ? part : $"{current}\\{part}";
            var tuple = (hive, view, current);
            if (!_keys.ContainsKey(tuple))
            {
                _keys[tuple] = new KeyNode();
            }
        }
    }

    public void SetValue(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName, object value, RegistryValueKindKind kind = RegistryValueKindKind.String)
    {
        CreateKey(hive, view, keyPath);
        _keys[(hive, view, NormalizePath(keyPath))].Values[valueName] = (value, kind);
    }

    public void DeleteValue(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName)
    {
        if (_keys.TryGetValue((hive, view, NormalizePath(keyPath)), out var node))
        {
            node.Values.Remove(valueName);
        }
    }

    public void DeleteKeyTree(RegistryHiveKind hive, RegistryViewKind view, string keyPath)
    {
        string norm = NormalizePath(keyPath);
        string prefix = norm + "\\";
        var toRemove = _keys.Keys
            .Where(k => k.Hive == hive && k.View == view &&
                        (k.KeyPath.Equals(norm, StringComparison.OrdinalIgnoreCase) ||
                         k.KeyPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var k in toRemove)
        {
            _keys.Remove(k);
        }
    }
}
