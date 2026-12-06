using System.Diagnostics;
using System.Text.Json;
using ExtProvision.Core.Models;
using ExtProvision.Core.Storage;

namespace ExtProvision.Core.Platform;

/// <summary>
/// 自动识别本机 Chrome / Edge / Firefox 多通道实例、自定义便携版路径及本地 Profile 扩展元数据。
/// </summary>
public sealed class BrowserDetector
{
    private readonly IRegistryStore _registry;
    private readonly AppPaths _paths;
    private readonly BrowserProcessManager _processManager;

    private sealed record BrowserProbeSpec(
        string Id,
        BrowserFamily Family,
        BrowserChannel Channel,
        string DisplayName,
        string ExeName,
        string[] CandidatePaths,
        string? ProfileRootRelativeToLocalAppData,
        string? ProfileRootRelativeToRoamingAppData);

    private static readonly BrowserProbeSpec[] KnownSpecs =
    {
        new("chrome-stable", BrowserFamily.Chrome, BrowserChannel.Stable, "Google Chrome (Stable)", "chrome.exe",
            new[]
            {
                @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
                @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
                @"%LocalAppData%\Google\Chrome\Application\chrome.exe"
            },
            @"Google\Chrome\User Data", null),
        new("chrome-beta", BrowserFamily.Chrome, BrowserChannel.Beta, "Google Chrome (Beta)", "chrome.exe",
            new[]
            {
                @"%ProgramFiles%\Google\Chrome Beta\Application\chrome.exe",
                @"%ProgramFiles(x86)%\Google\Chrome Beta\Application\chrome.exe",
                @"%LocalAppData%\Google\Chrome Beta\Application\chrome.exe"
            },
            @"Google\Chrome Beta\User Data", null),
        new("chrome-dev", BrowserFamily.Chrome, BrowserChannel.Dev, "Google Chrome (Dev)", "chrome.exe",
            new[]
            {
                @"%ProgramFiles%\Google\Chrome Dev\Application\chrome.exe",
                @"%ProgramFiles(x86)%\Google\Chrome Dev\Application\chrome.exe",
                @"%LocalAppData%\Google\Chrome Dev\Application\chrome.exe"
            },
            @"Google\Chrome Dev\User Data", null),
        new("chrome-canary", BrowserFamily.Chrome, BrowserChannel.Canary, "Google Chrome (Canary)", "chrome.exe",
            new[]
            {
                @"%LocalAppData%\Google\Chrome SxS\Application\chrome.exe"
            },
            @"Google\Chrome SxS\User Data", null),

        new("edge-stable", BrowserFamily.Edge, BrowserChannel.Stable, "Microsoft Edge (Stable)", "msedge.exe",
            new[]
            {
                @"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe",
                @"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe",
                @"%LocalAppData%\Microsoft\Edge\Application\msedge.exe"
            },
            @"Microsoft\Edge\User Data", null),
        new("edge-beta", BrowserFamily.Edge, BrowserChannel.Beta, "Microsoft Edge (Beta)", "msedge.exe",
            new[]
            {
                @"%ProgramFiles(x86)%\Microsoft\Edge Beta\Application\msedge.exe",
                @"%ProgramFiles%\Microsoft\Edge Beta\Application\msedge.exe",
                @"%LocalAppData%\Microsoft\Edge Beta\Application\msedge.exe"
            },
            @"Microsoft\Edge Beta\User Data", null),
        new("edge-dev", BrowserFamily.Edge, BrowserChannel.Dev, "Microsoft Edge (Dev)", "msedge.exe",
            new[]
            {
                @"%ProgramFiles(x86)%\Microsoft\Edge Dev\Application\msedge.exe",
                @"%ProgramFiles%\Microsoft\Edge Dev\Application\msedge.exe",
                @"%LocalAppData%\Microsoft\Edge Dev\Application\msedge.exe"
            },
            @"Microsoft\Edge Dev\User Data", null),
        new("edge-canary", BrowserFamily.Edge, BrowserChannel.Canary, "Microsoft Edge (Canary)", "msedge.exe",
            new[]
            {
                @"%LocalAppData%\Microsoft\Edge SxS\Application\msedge.exe"
            },
            @"Microsoft\Edge SxS\User Data", null),

        new("firefox-release", BrowserFamily.Firefox, BrowserChannel.Stable, "Mozilla Firefox (Release)", "firefox.exe",
            new[]
            {
                @"%ProgramFiles%\Mozilla Firefox\firefox.exe",
                @"%ProgramFiles(x86)%\Mozilla Firefox\firefox.exe",
                @"%LocalAppData%\Mozilla Firefox\firefox.exe"
            },
            null, @"Mozilla\Firefox\Profiles"),
        new("firefox-esr", BrowserFamily.Firefox, BrowserChannel.Esr, "Mozilla Firefox (ESR)", "firefox.exe",
            new[]
            {
                @"%ProgramFiles%\Mozilla Firefox ESR\firefox.exe",
                @"%ProgramFiles(x86)%\Mozilla Firefox ESR\firefox.exe"
            },
            null, @"Mozilla\Firefox\Profiles")
    };

    public BrowserDetector(IRegistryStore registry, AppPaths paths, BrowserProcessManager? processManager = null)
    {
        _registry = registry;
        _paths = paths;
        _processManager = processManager ?? new BrowserProcessManager();
    }

    /// <summary>
    /// 扫描本机已安装的浏览器及已保存的自定义便携版实例。
    /// </summary>
    public IReadOnlyList<BrowserInstance> DetectAll()
    {
        var results = new List<BrowserInstance>();
        var seenInstallDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in KnownSpecs)
        {
            string? exePath = FindExecutableForSpec(spec);
            if (exePath == null)
            {
                continue;
            }

            string installDir = Path.GetDirectoryName(exePath) ?? string.Empty;
            if (!seenInstallDirs.Add(installDir))
            {
                continue;
            }

            var instance = new BrowserInstance
            {
                Id = spec.Id,
                Family = spec.Family,
                Channel = spec.Channel,
                DisplayName = spec.DisplayName,
                ExecutablePath = exePath,
                InstallDirectory = installDir,
                Version = ReadFileVersion(exePath),
                IsPortable = false,
                ProfileDataRoot = ResolveProfileRoot(spec)
            };

            _processManager.InspectProcesses(instance);
            results.Add(instance);
        }

        // 加载用户手动添加的便携版 / 自定义路径浏览器
        foreach (var custom in LoadCustomBrowsers())
        {
            if (!File.Exists(custom.ExecutablePath))
            {
                continue;
            }

            string installDir = Path.GetDirectoryName(custom.ExecutablePath) ?? custom.InstallDirectory;
            if (!seenInstallDirs.Add(installDir))
            {
                continue;
            }

            custom.Version = ReadFileVersion(custom.ExecutablePath);
            _processManager.InspectProcesses(custom);
            results.Add(custom);
        }

        return results;
    }

    /// <summary>
    /// 添加便携版或自定义安装路径浏览器并持久化。
    /// </summary>
    public BrowserInstance AddCustomBrowser(BrowserFamily family, string executablePath, string? displayName = null)
    {
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException("找不到指定的浏览器可执行文件。", executablePath);
        }

        string fullPath = Path.GetFullPath(executablePath);
        string installDir = Path.GetDirectoryName(fullPath) ?? string.Empty;
        string name = string.IsNullOrWhiteSpace(displayName)
            ? $"{family} Portable ({Path.GetFileName(installDir)})"
            : displayName.Trim();

        var instance = new BrowserInstance
        {
            Id = $"custom-{family.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
            Family = family,
            Channel = BrowserChannel.CustomPortable,
            DisplayName = name,
            ExecutablePath = fullPath,
            InstallDirectory = installDir,
            Version = ReadFileVersion(fullPath),
            IsPortable = true
        };

        var existing = LoadCustomBrowsers().ToList();
        existing.RemoveAll(b => string.Equals(b.ExecutablePath, fullPath, StringComparison.OrdinalIgnoreCase));
        existing.Add(instance);
        SaveCustomBrowsers(existing);

        _processManager.InspectProcesses(instance);
        return instance;
    }

    /// <summary>
    /// 读取本机浏览器 Profile 中缓存的扩展名称与版本元数据，避免离线时仅能看到 ID。
    /// </summary>
    public Dictionary<string, (string Name, string Version)> ReadLocalProfileMetadata(BrowserInstance browser)
    {
        var map = new Dictionary<string, (string Name, string Version)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(browser.ProfileDataRoot) || !Directory.Exists(browser.ProfileDataRoot))
        {
            return map;
        }

        try
        {
            if (browser.Family is BrowserFamily.Chrome or BrowserFamily.Edge)
            {
                ReadChromiumProfileMetadata(browser.ProfileDataRoot, map);
            }
            else if (browser.Family == BrowserFamily.Firefox)
            {
                ReadFirefoxProfileMetadata(browser.ProfileDataRoot, map);
            }
        }
        catch
        {
            // 本地缓存读取失败不影响主审计流程
        }

        return map;
    }

    private string? FindExecutableForSpec(BrowserProbeSpec spec)
    {
        foreach (var raw in spec.CandidatePaths)
        {
            var expanded = Environment.ExpandEnvironmentVariables(raw);
            if (File.Exists(expanded))
            {
                return Path.GetFullPath(expanded);
            }
        }

        // 回退检查 App Paths（仅针对 Stable 通道标准 exe 名）
        if (spec.Channel == BrowserChannel.Stable)
        {
            string appPathKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{spec.ExeName}";
            foreach (var hive in new[] { RegistryHiveKind.LocalMachine, RegistryHiveKind.CurrentUser })
            {
                var pathVal = _registry.GetValue(hive, RegistryViewKind.Default, appPathKey, string.Empty)?.ToString();
                if (!string.IsNullOrWhiteSpace(pathVal))
                {
                    var cleaned = pathVal.Trim('"');
                    if (File.Exists(cleaned))
                    {
                        return Path.GetFullPath(cleaned);
                    }
                }
            }
        }

        return null;
    }

    private static string? ResolveProfileRoot(BrowserProbeSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(spec.ProfileRootRelativeToLocalAppData))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                spec.ProfileRootRelativeToLocalAppData);
        }

        if (!string.IsNullOrWhiteSpace(spec.ProfileRootRelativeToRoamingAppData))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                spec.ProfileRootRelativeToRoamingAppData);
        }

        return null;
    }

    private static string ReadFileVersion(string executablePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executablePath);
            return info.ProductVersion ?? info.FileVersion ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void ReadChromiumProfileMetadata(
        string userDataRoot,
        Dictionary<string, (string Name, string Version)> map)
    {
        var profileDirs = Directory.GetDirectories(userDataRoot)
            .Where(d =>
            {
                var name = Path.GetFileName(d);
                return string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase) ||
                       name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase);
            });

        foreach (var profileDir in profileDirs)
        {
            var extRoot = Path.Combine(profileDir, "Extensions");
            if (!Directory.Exists(extRoot))
            {
                continue;
            }

            foreach (var extDir in Directory.GetDirectories(extRoot))
            {
                string extId = Path.GetFileName(extDir);
                if (map.ContainsKey(extId))
                {
                    continue;
                }

                var versionDir = Directory.GetDirectories(extDir).OrderByDescending(x => x).FirstOrDefault();
                if (versionDir == null)
                {
                    continue;
                }

                var manifestPath = Path.Combine(versionDir, "manifest.json");
                if (!File.Exists(manifestPath))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var root = doc.RootElement;
                string name = root.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                string ver = root.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? string.Empty : string.Empty;
                string? defaultLocale = root.TryGetProperty("default_locale", out var lEl) ? lEl.GetString() : null;

                if (name.StartsWith("__MSG_", StringComparison.Ordinal) && name.EndsWith("__", StringComparison.Ordinal))
                {
                    name = ResolveLocaleMessageFromDirectory(versionDir, defaultLocale, name) ?? name;
                }

                if (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(ver))
                {
                    map[extId] = (name, ver);
                }
            }
        }
    }

    private static string? ResolveLocaleMessageFromDirectory(string extVersionDir, string? defaultLocale, string rawToken)
    {
        string key = rawToken[6..^2];
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(defaultLocale))
        {
            candidates.Add(defaultLocale);
        }
        candidates.Add("zh_CN");
        candidates.Add("en");

        foreach (var locale in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var msgPath = Path.Combine(extVersionDir, "_locales", locale, "messages.json");
            if (!File.Exists(msgPath))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(msgPath));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.TryGetProperty("message", out var msgEl))
                {
                    return msgEl.GetString();
                }
            }
        }

        return null;
    }

    private static void ReadFirefoxProfileMetadata(
        string profilesRoot,
        Dictionary<string, (string Name, string Version)> map)
    {
        foreach (var profileDir in Directory.GetDirectories(profilesRoot))
        {
            var extJson = Path.Combine(profileDir, "extensions.json");
            if (!File.Exists(extJson))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(extJson));
            if (!doc.RootElement.TryGetProperty("addons", out var addonsEl) || addonsEl.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var addon in addonsEl.EnumerateArray())
            {
                string? id = addon.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || map.ContainsKey(id))
                {
                    continue;
                }

                string version = addon.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? string.Empty : string.Empty;
                string name = string.Empty;
                if (addon.TryGetProperty("defaultLocale", out var locEl) &&
                    locEl.ValueKind == JsonValueKind.Object &&
                    locEl.TryGetProperty("name", out var nameEl))
                {
                    name = nameEl.GetString() ?? string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(version))
                {
                    map[id] = (name, version);
                }
            }
        }
    }

    private IReadOnlyList<BrowserInstance> LoadCustomBrowsers()
    {
        if (!File.Exists(_paths.CustomBrowsersFile))
        {
            return Array.Empty<BrowserInstance>();
        }

        try
        {
            var json = File.ReadAllText(_paths.CustomBrowsersFile);
            return JsonSerializer.Deserialize<List<BrowserInstance>>(json) ?? new List<BrowserInstance>();
        }
        catch
        {
            return Array.Empty<BrowserInstance>();
        }
    }

    private void SaveCustomBrowsers(List<BrowserInstance> browsers)
    {
        _paths.EnsureUserDirectories();
        var json = JsonSerializer.Serialize(browsers, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_paths.CustomBrowsersFile, json);
    }
}
