using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using ExtProvision.App.Services;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Platform;
using ExtProvision.Core.Snapshots;
using Microsoft.Win32;

namespace ExtProvision.App.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly ProvisionService _provision;
    private readonly SnapshotService _snapshots;
    private readonly BrowserProcessManager _processManager;
    private readonly StoreUrlParser _urlParser;
    private readonly ElevationPolicy _elevationPolicy;

    private readonly List<ExtensionCardViewModel> _allExtensionCards = new();

    private BrowserCardViewModel? _selectedBrowser;
    private DeviceManagementStatus _deviceStatus = new();
    private string _statusMessage = "就绪";
    private string _browserAlertText = string.Empty;
    private bool _hasBrowserAlert;
    private bool _isAdministrator;
    private bool _isBusy;
    private string _busyMessage = "正在执行操作...";
    private bool _restartPromptPending;
    private string _searchFilter = string.Empty;
    private int _activeTabIndex;
    private SnapshotApplyMode _selectedApplyMode = SnapshotApplyMode.Merge;
    private ProvisionSnapshot? _loadedSnapshot;
    private string? _loadedExtractedPackagesDir;
    private string _loadedSnapshotPath = string.Empty;
    private bool _applySnapshotRequiresUac;

    public ObservableCollection<BrowserCardViewModel> Browsers { get; } = new();
    public ObservableCollection<ExtensionCardViewModel> Extensions { get; } = new();
    public ObservableCollection<AnomalyCardItem> GlobalAnomalies { get; } = new();
    public ObservableCollection<TransactionCardViewModel> Transactions { get; } = new();
    public ObservableCollection<SnapshotDiffCardViewModel> SnapshotPreviewItems { get; } = new();

    public ProvisionService Provision => _provision;
    public StoreUrlParser UrlParser => _urlParser;
    public ElevationPolicy ElevationPolicy => _elevationPolicy;

    public BrowserCardViewModel? SelectedBrowser
    {
        get => _selectedBrowser;
        set
        {
            if (SetProperty(ref _selectedBrowser, value))
            {
                AuditSelectedBrowser();
            }
        }
    }

    public DeviceManagementStatus DeviceStatus
    {
        get => _deviceStatus;
        private set
        {
            if (SetProperty(ref _deviceStatus, value))
            {
                OnPropertyChanged(nameof(DeviceStatusSummary));
            }
        }
    }

    public string DeviceStatusSummary => DeviceStatus.SummaryText;

    public bool IsAdministrator
    {
        get => _isAdministrator;
        private set
        {
            if (SetProperty(ref _isAdministrator, value))
            {
                OnPropertyChanged(nameof(PrivilegeBadgeText));
            }
        }
    }

    public string PrivilegeBadgeText => IsAdministrator ? "管理员会话" : "标准用户 · 按需提权";

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public string BusyMessage
    {
        get => _busyMessage;
        private set => SetProperty(ref _busyMessage, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public bool HasBrowserAlert
    {
        get => _hasBrowserAlert;
        set => SetProperty(ref _hasBrowserAlert, value);
    }

    public string BrowserAlertText
    {
        get => _browserAlertText;
        set => SetProperty(ref _browserAlertText, value);
    }

    public bool HasGlobalAnomalies => GlobalAnomalies.Count > 0;
    public bool ShowEmptyExtensionsHint => SelectedBrowser != null && Extensions.Count == 0;
    public bool ShowEmptyTransactionsHint => Transactions.Count == 0;
    public bool ShowEmptySnapshotHint => SnapshotPreviewItems.Count == 0;

    public string SearchFilter
    {
        get => _searchFilter;
        set
        {
            if (SetProperty(ref _searchFilter, value))
            {
                ApplySearchFilter();
            }
        }
    }

    public int ActiveTabIndex
    {
        get => _activeTabIndex;
        set
        {
            if (SetProperty(ref _activeTabIndex, value))
            {
                OnPropertyChanged(nameof(IsExtensionsTabActive));
                OnPropertyChanged(nameof(IsSnapshotTabActive));
                OnPropertyChanged(nameof(IsTransactionsTabActive));
            }
        }
    }

    public bool IsExtensionsTabActive
    {
        get => ActiveTabIndex == 0;
        set { if (value) ActiveTabIndex = 0; }
    }

    public bool IsSnapshotTabActive
    {
        get => ActiveTabIndex == 1;
        set { if (value) ActiveTabIndex = 1; }
    }

    public bool IsTransactionsTabActive
    {
        get => ActiveTabIndex == 2;
        set { if (value) ActiveTabIndex = 2; }
    }

    public string ExtensionsTabHeader => $"扩展与策略 ({_allExtensionCards.Count})";
    public string TransactionsTabHeader => $"事务与回滚 ({Transactions.Count})";

    public SnapshotApplyMode SelectedApplyMode
    {
        get => _selectedApplyMode;
        set
        {
            if (SetProperty(ref _selectedApplyMode, value))
            {
                UpdateApplySnapshotElevationFlag();
            }
        }
    }

    public IReadOnlyList<SnapshotApplyMode> AvailableApplyModes { get; } =
        new[] { SnapshotApplyMode.Merge, SnapshotApplyMode.Overwrite };

    public string LoadedSnapshotPath
    {
        get => _loadedSnapshotPath;
        set => SetProperty(ref _loadedSnapshotPath, value);
    }

    public bool ApplySnapshotRequiresUac
    {
        get => _applySnapshotRequiresUac;
        private set => SetProperty(ref _applySnapshotRequiresUac, value);
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand AddPortableBrowserCommand { get; }
    public RelayCommand CopyExtensionIdCommand { get; }
    public RelayCommand SwitchModeCardCommand { get; }
    public RelayCommand ToggleEnableCardCommand { get; }
    public RelayCommand DeleteExtensionCardCommand { get; }
    public RelayCommand SafeRestartBrowserCommand { get; }
    public RelayCommand ExportSnapshotCommand { get; }
    public RelayCommand LoadSnapshotPreviewCommand { get; }
    public RelayCommand ApplySnapshotCommand { get; }
    public RelayCommand RollbackCardCommand { get; }

    public MainViewModel()
    {
        _provision = new ProvisionService();
        _snapshots = new SnapshotService(_provision);
        _processManager = new BrowserProcessManager();
        _urlParser = new StoreUrlParser();
        _elevationPolicy = new ElevationPolicy();

        RefreshCommand = new RelayCommand(_ => RefreshAll());
        AddPortableBrowserCommand = new RelayCommand(_ => AddPortableBrowser());
        CopyExtensionIdCommand = new RelayCommand(p => CopyExtensionId(p as ExtensionCardViewModel));
        SwitchModeCardCommand = new RelayCommand(async p => await SwitchModeAsync(p as ExtensionCardViewModel));
        ToggleEnableCardCommand = new RelayCommand(async p => await ToggleEnableAsync(p as ExtensionCardViewModel));
        DeleteExtensionCardCommand = new RelayCommand(async p => await DeleteExtensionAsync(p as ExtensionCardViewModel));
        SafeRestartBrowserCommand = new RelayCommand(async _ => await SafeRestartSelectedBrowserAsync(), _ => SelectedBrowser != null);
        ExportSnapshotCommand = new RelayCommand(_ => ExportSnapshot());
        LoadSnapshotPreviewCommand = new RelayCommand(_ => LoadAndPreviewSnapshot());
        ApplySnapshotCommand = new RelayCommand(async _ => await ApplyLoadedSnapshotAsync(), _ => _loadedSnapshot != null);
        RollbackCardCommand = new RelayCommand(async p => await RollbackTransactionAsync(p as TransactionCardViewModel));
    }

    public void RefreshAll()
    {
        IsAdministrator = PrivilegeHelper.IsAdministrator();
        DeviceStatus = _provision.DetectDeviceStatus();

        string? previousSelectedId = SelectedBrowser?.Browser.Id;
        Browsers.Clear();
        foreach (var b in _provision.BrowserDetector.DetectAll())
        {
            Browsers.Add(new BrowserCardViewModel(b));
        }

        SelectedBrowser = Browsers.FirstOrDefault(b => b.Browser.Id == previousSelectedId) ?? Browsers.FirstOrDefault();
        RefreshTransactions();
        UpdateApplySnapshotElevationFlag();
        StatusMessage = $"已探测到 {Browsers.Count} 个浏览器通道。";
    }

    public void AuditSelectedBrowser()
    {
        _allExtensionCards.Clear();
        Extensions.Clear();
        GlobalAnomalies.Clear();

        if (SelectedBrowser == null)
        {
            HasBrowserAlert = false;
            OnPropertyChanged(nameof(HasGlobalAnomalies));
            OnPropertyChanged(nameof(ShowEmptyExtensionsHint));
            OnPropertyChanged(nameof(ExtensionsTabHeader));
            return;
        }

        var browser = SelectedBrowser.Browser;
        _processManager.InspectProcesses(browser);
        UpdateBrowserRunningBanner();

        var audit = _provision.AuditBrowser(browser);
        foreach (var entry in audit.Entries)
        {
            _allExtensionCards.Add(new ExtensionCardViewModel(browser, entry, _elevationPolicy, IsAdministrator));
        }

        // 仅将非单扩展归属的全局策略异常展示在顶部横幅，扩展级错误直接内联在对应扩展卡片内
        foreach (var anomaly in audit.Anomalies.Where(a => string.IsNullOrWhiteSpace(a.ExtensionId)))
        {
            GlobalAnomalies.Add(new AnomalyCardItem(anomaly));
        }

        ApplySearchFilter();
        OnPropertyChanged(nameof(HasGlobalAnomalies));
        OnPropertyChanged(nameof(ExtensionsTabHeader));
    }

    public void RefreshTransactions()
    {
        Transactions.Clear();
        foreach (var tx in _provision.Transactions.ListTransactions())
        {
            Transactions.Add(new TransactionCardViewModel(tx, _elevationPolicy, IsAdministrator));
        }
        OnPropertyChanged(nameof(TransactionsTabHeader));
        OnPropertyChanged(nameof(ShowEmptyTransactionsHint));
    }

    public void HandleExtensionApplied(ProvisionOperationResult result)
    {
        if (!result.Success)
        {
            MessageBox.Show(result.Message, "操作未完成", MessageBoxButton.OK,
                result.BlockedByEnvironment ? MessageBoxImage.Warning : MessageBoxImage.Error);
            return;
        }

        _restartPromptPending = true;
        AuditSelectedBrowser();
        RefreshTransactions();
        StatusMessage = result.Message;

        if (result.Warnings.Count > 0)
        {
            MessageBox.Show(string.Join(Environment.NewLine, result.Warnings), "策略提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ApplySearchFilter()
    {
        Extensions.Clear();
        string query = SearchFilter.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? _allExtensionCards
            : _allExtensionCards.Where(c =>
                c.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.ExtensionId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.ModeLabel.Contains(query, StringComparison.OrdinalIgnoreCase));

        foreach (var card in filtered)
        {
            Extensions.Add(card);
        }

        OnPropertyChanged(nameof(ShowEmptyExtensionsHint));
    }

    private void UpdateBrowserRunningBanner()
    {
        if (SelectedBrowser == null || !SelectedBrowser.Browser.IsRunning)
        {
            HasBrowserAlert = false;
            BrowserAlertText = string.Empty;
            return;
        }

        var b = SelectedBrowser.Browser;
        HasBrowserAlert = true;
        BrowserAlertText = _restartPromptPending
            ? $"配置已写入，{b.DisplayName} 正在运行（窗口进程 {b.RunningProcessCount} / 后台进程 {b.BackgroundProcessCount}），请重启浏览器后生效。"
            : $"{b.DisplayName} 正在运行（窗口进程 {b.RunningProcessCount} / 后台常驻进程 {b.BackgroundProcessCount}），策略变更需重启生效。";
    }

    private void CopyExtensionId(ExtensionCardViewModel? card)
    {
        if (card == null) return;
        Clipboard.SetText(card.ExtensionId);
        StatusMessage = $"已复制扩展 ID：{card.ExtensionId}";
    }

    private async Task<ProvisionOperationResult> ExecuteWithOptionalUacAsync(
        bool needsUac,
        string busyText,
        Func<ProvisionOperationResult> localAction,
        Func<ElevatedOperationRequest> buildRequest)
    {
        if (!needsUac || IsAdministrator)
        {
            return localAction();
        }

        IsBusy = true;
        BusyMessage = busyText;
        try
        {
            var resp = await ElevatedOperationClient.ExecuteAsync(buildRequest());
            return resp.ToOperationResult();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SwitchModeAsync(ExtensionCardViewModel? card)
    {
        if (card == null || SelectedBrowser == null) return;

        var targetMode = card.Entry.Mode == ProvisionMode.ForceInstalled
            ? ProvisionMode.Recommended
            : ProvisionMode.ForceInstalled;

        string targetLabel = targetMode == ProvisionMode.ForceInstalled ? "强制静默" : "推荐预装";
        if (MessageBox.Show($"确认将 {card.Title} 切换为“{targetLabel}”模式？",
                "确认变更", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var browser = SelectedBrowser.Browser;
        var result = await ExecuteWithOptionalUacAsync(
            card.SwitchModeRequiresUac,
            "正在请求管理员权限切换策略模式...",
            () => _provision.SwitchMode(browser, card.Entry, targetMode),
            () => new ElevatedOperationRequest
            {
                OperationKind = ElevatedOperationKind.SwitchMode,
                CallerUserDataRoot = _provision.Paths.UserDataRoot,
                ManagedPackagesRoot = _provision.Paths.ManagedPackagesRoot,
                Browser = browser,
                Entry = card.Entry,
                Mode = targetMode
            });

        HandleExtensionApplied(result);
    }

    private async Task ToggleEnableAsync(ExtensionCardViewModel? card)
    {
        if (card == null || SelectedBrowser == null) return;

        bool isDisabling = card.IsEnabled;
        string actionName = isDisabling ? "停用（暂存原配置并移出生效策略）" : "重新启用";
        if (MessageBox.Show($"确认要{actionName} {card.Title}？",
                "确认变更", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var browser = SelectedBrowser.Browser;
        var result = await ExecuteWithOptionalUacAsync(
            card.ToggleEnableRequiresUac,
            "正在请求管理员权限更新扩展状态...",
            () => isDisabling
                ? _provision.DisableExtension(browser, card.Entry)
                : _provision.EnableExtension(browser, card.ExtensionId),
            () => new ElevatedOperationRequest
            {
                OperationKind = isDisabling ? ElevatedOperationKind.Disable : ElevatedOperationKind.Enable,
                CallerUserDataRoot = _provision.Paths.UserDataRoot,
                ManagedPackagesRoot = _provision.Paths.ManagedPackagesRoot,
                Browser = browser,
                Entry = isDisabling ? card.Entry : null,
                ExtensionId = isDisabling ? null : card.ExtensionId
            });

        HandleExtensionApplied(result);
    }

    private async Task DeleteExtensionAsync(ExtensionCardViewModel? card)
    {
        if (card == null || SelectedBrowser == null) return;

        if (MessageBox.Show($"确认彻底删除 {card.Title}？若属于 Forcelist 策略，将自动重排剩余连续索引。",
                "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var browser = SelectedBrowser.Browser;
        var result = await ExecuteWithOptionalUacAsync(
            card.DeleteRequiresUac,
            "正在请求管理员权限删除扩展策略...",
            () => _provision.DeleteExtension(browser, card.Entry),
            () => new ElevatedOperationRequest
            {
                OperationKind = ElevatedOperationKind.Delete,
                CallerUserDataRoot = _provision.Paths.UserDataRoot,
                ManagedPackagesRoot = _provision.Paths.ManagedPackagesRoot,
                Browser = browser,
                Entry = card.Entry
            });

        HandleExtensionApplied(result);
    }

    private async Task SafeRestartSelectedBrowserAsync()
    {
        if (SelectedBrowser == null) return;
        var browser = SelectedBrowser.Browser;

        StatusMessage = $"正在尝试优雅关闭 {browser.DisplayName}...";
        var res = await _processManager.TryGracefulRestartAsync(browser);
        if (res.RequiresForceKillConfirmation)
        {
            var confirm = MessageBox.Show(
                $"{res.Message}\n\n是否立即强制结束残留后台进程并重新启动？",
                "存在后台常驻进程",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm == MessageBoxResult.Yes)
            {
                res = await _processManager.ForceKillAndRestartAsync(browser);
            }
        }

        _restartPromptPending = false;
        AuditSelectedBrowser();
        StatusMessage = res.Message;
    }

    private void AddPortableBrowser()
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择便携版或自定义路径浏览器可执行文件",
            Filter = "浏览器可执行文件 (*.exe)|*.exe"
        };

        if (dlg.ShowDialog() != true) return;

        string fileName = Path.GetFileName(dlg.FileName).ToLowerInvariant();
        var family = fileName.Contains("firefox")
            ? BrowserFamily.Firefox
            : fileName.Contains("msedge") || fileName.Contains("edge")
                ? BrowserFamily.Edge
                : BrowserFamily.Chrome;

        try
        {
            var added = _provision.BrowserDetector.AddCustomBrowser(family, dlg.FileName);
            RefreshAll();
            SelectedBrowser = Browsers.FirstOrDefault(b => b.Browser.Id == added.Id);
            StatusMessage = $"已添加自定义浏览器：{added.DisplayName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"添加失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportSnapshot()
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出配置快照",
            Filter = "ExtProvision 配置快照 (*.extprovision.json)|*.extprovision.json|ExtProvision 离线包归档 (*.extprovision.zip)|*.extprovision.zip",
            FileName = $"ExtProvision_{DateTime.Now:yyyyMMdd}.extprovision.json"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            _snapshots.Export(Browsers.Select(b => b.Browser), dlg.FileName);
            StatusMessage = $"快照已导出至：{dlg.FileName}";
            MessageBox.Show($"配置快照导出成功：\n{dlg.FileName}", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadAndPreviewSnapshot()
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择配置快照文件",
            Filter = "ExtProvision 快照 (*.extprovision.json;*.extprovision.zip)|*.extprovision.json;*.extprovision.zip"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var (snapshot, extractedDir) = _snapshots.Load(dlg.FileName);
            _loadedSnapshot = snapshot;
            _loadedExtractedPackagesDir = extractedDir;
            LoadedSnapshotPath = dlg.FileName;

            var allBrowsers = Browsers.Select(b => b.Browser).ToList();
            SnapshotPreviewItems.Clear();
            foreach (var diff in _snapshots.Preview(snapshot, allBrowsers, extractedDir))
            {
                SnapshotPreviewItems.Add(new SnapshotDiffCardViewModel(diff));
            }

            UpdateApplySnapshotElevationFlag();
            OnPropertyChanged(nameof(ShowEmptySnapshotHint));
            StatusMessage = $"已加载快照预览，共 {SnapshotPreviewItems.Count} 项。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"快照加载失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateApplySnapshotElevationFlag()
    {
        if (_loadedSnapshot == null || IsAdministrator)
        {
            ApplySnapshotRequiresUac = false;
            return;
        }

        var allBrowsers = Browsers.Select(b => b.Browser).ToList();
        ApplySnapshotRequiresUac = _elevationPolicy.RequiresElevationForSnapshot(
            _loadedSnapshot, allBrowsers, _provision.Paths, SelectedApplyMode);
    }

    private async Task ApplyLoadedSnapshotAsync()
    {
        if (_loadedSnapshot == null) return;

        if (MessageBox.Show($"确认以 {SelectedApplyMode} 模式应用快照（共 {SnapshotPreviewItems.Count} 项）？",
                "确认应用快照", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var allBrowsers = Browsers.Select(b => b.Browser).ToList();
        if (!ApplySnapshotRequiresUac || IsAdministrator)
        {
            var res = _snapshots.Apply(_loadedSnapshot, allBrowsers, SelectedApplyMode, _loadedExtractedPackagesDir);
            _restartPromptPending = res.AppliedCount > 0;
            AuditSelectedBrowser();
            RefreshTransactions();
            StatusMessage = $"快照应用完成：成功 {res.AppliedCount}，跳过 {res.SkippedCount}，失败 {res.FailedCount}。";
            if (res.Messages.Count > 0)
            {
                MessageBox.Show(string.Join(Environment.NewLine, res.Messages), "快照应用详情", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }

        IsBusy = true;
        BusyMessage = "正在请求管理员权限应用配置快照...";
        try
        {
            var resp = await ElevatedOperationClient.ExecuteAsync(new ElevatedOperationRequest
            {
                OperationKind = ElevatedOperationKind.ApplySnapshot,
                CallerUserDataRoot = _provision.Paths.UserDataRoot,
                ManagedPackagesRoot = _provision.Paths.ManagedPackagesRoot,
                AllBrowsers = allBrowsers,
                Snapshot = _loadedSnapshot,
                SnapshotApplyMode = SelectedApplyMode,
                ExtractedPackagesDir = _loadedExtractedPackagesDir
            });

            if (!resp.Success && resp.AppliedCount == 0)
            {
                MessageBox.Show(resp.Message, "快照应用未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _restartPromptPending = resp.AppliedCount > 0;
            AuditSelectedBrowser();
            RefreshTransactions();
            StatusMessage = resp.Message;
            if (resp.Warnings.Count > 0)
            {
                MessageBox.Show(string.Join(Environment.NewLine, resp.Warnings), "快照应用详情", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RollbackTransactionAsync(TransactionCardViewModel? card)
    {
        if (card == null || !card.CanRollback) return;

        if (MessageBox.Show($"确认将事务 {card.TransactionId}（{card.Summary}）回滚至修改前状态？",
                "确认回滚", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var result = await ExecuteWithOptionalUacAsync(
            card.RollbackRequiresUac,
            "正在请求管理员权限执行精确回滚...",
            () => _provision.RollbackTransaction(card.TransactionId),
            () => new ElevatedOperationRequest
            {
                OperationKind = ElevatedOperationKind.RollbackTransaction,
                CallerUserDataRoot = _provision.Paths.UserDataRoot,
                ManagedPackagesRoot = _provision.Paths.ManagedPackagesRoot,
                TransactionId = card.TransactionId
            });

        AuditSelectedBrowser();
        RefreshTransactions();
        StatusMessage = result.Message;
        MessageBox.Show(result.Message, result.Success ? "回滚成功" : "回滚失败", MessageBoxButton.OK,
            result.Success ? MessageBoxImage.Information : MessageBoxImage.Error);
    }
}
