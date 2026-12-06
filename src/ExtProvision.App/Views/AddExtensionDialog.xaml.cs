using System.IO;
using System.Windows;
using System.Windows.Controls;
using ExtProvision.App.Services;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Models;
using ExtProvision.Core.Parsers;
using ExtProvision.Core.Platform;
using Microsoft.Win32;

namespace ExtProvision.App.Views;

public partial class AddExtensionDialog : Window
{
    private readonly BrowserInstance _browser;
    private readonly ProvisionService _provision;
    private readonly StoreUrlParser _urlParser;
    private readonly ElevationPolicy _elevationPolicy;

    private StoreResolutionResult? _resolvedOnline;
    private ParsedPackage? _parsedPackage;

    public ProvisionOperationResult? OperationResult { get; private set; }

    public AddExtensionDialog(
        BrowserInstance browser,
        ProvisionService provision,
        StoreUrlParser urlParser,
        ElevationPolicy elevationPolicy,
        string? initialLocalPackagePath = null)
    {
        InitializeComponent();
        _browser = browser;
        _provision = provision;
        _urlParser = urlParser;
        _elevationPolicy = elevationPolicy;

        TargetBrowserLabel.Text = $"目标浏览器：{_browser.DisplayName} ({_browser.Version})";
        UpdateScopeAndUacState();

        if (!string.IsNullOrWhiteSpace(initialLocalPackagePath))
        {
            LoadLocalPackage(initialLocalPackagePath);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            LoadLocalPackage(files[0]);
        }
    }

    private void BrowsePackageButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择本地扩展安装包",
            Filter = "扩展安装包 (*.crx;*.xpi)|*.crx;*.xpi"
        };

        if (dlg.ShowDialog() == true)
        {
            LoadLocalPackage(dlg.FileName);
        }
    }

    private async void ParseStoreButton_Click(object sender, RoutedEventArgs e)
    {
        _parsedPackage = null;
        ManualGeckoPanel.Visibility = Visibility.Collapsed;
        ParseHintText.Text = string.Empty;

        string input = SourceInputBox.Text.Trim();
        var res = await _urlParser.ResolveAsync(_browser.Family, input);
        _resolvedOnline = res;

        if (!res.Success)
        {
            if (res.RequiresManualGeckoId)
            {
                ManualGeckoPanel.Visibility = Visibility.Visible;
            }
            ParseSummaryText.Text = res.ErrorMessage ?? "解析失败。";
            return;
        }

        ParseSummaryText.Text =
            $"解析成功：\n" +
            $"• 扩展 ID：{res.ExtensionId}\n" +
            $"• 名称：{(string.IsNullOrWhiteSpace(res.Name) ? "（安装后由浏览器拉取）" : res.Name)}\n" +
            $"• 更新/安装地址：{res.UpdateOrInstallUrl}";
    }

    private void LoadLocalPackage(string filePath)
    {
        try
        {
            _resolvedOnline = null;
            ManualGeckoPanel.Visibility = Visibility.Collapsed;
            SourceInputBox.Text = filePath;

            var parsed = PackageParser.Parse(filePath);
            _parsedPackage = parsed;

            ModeComboBox.SelectedIndex = 2;

            string extra = parsed.PackageKind == "crx"
                ? $"CRX v{parsed.CrxFormatVersion} 公钥推导 ID"
                : (parsed.IsAmoSigned == true ? "已包含 AMO 签名 (META-INF/mozilla.rsa)" : "未签名 .xpi（仅 ESR/Developer 版且关闭签名验证可用）");

            ParseSummaryText.Text =
                $"本地安装包解析成功：\n" +
                $"• 扩展 ID：{parsed.ExtensionId}\n" +
                $"• 名称：{parsed.Name}\n" +
                $"• 版本：{parsed.Version}\n" +
                $"• SHA-256：{parsed.Sha256[..16]}...\n" +
                $"• 格式校验：{extra}";

            UpdateScopeAndUacState();
        }
        catch (Exception ex)
        {
            _parsedPackage = null;
            ParseSummaryText.Text = $"安装包解析失败：{ex.Message}";
        }
    }

    private void ModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateScopeAndUacState();

    private void SystemScopeCheckBox_Changed(object sender, RoutedEventArgs e) =>
        UpdateScopeAndUacState();

    private bool ComputeCurrentOperationNeedsUac()
    {
        if (PrivilegeHelper.IsAdministrator() || ModeComboBox?.SelectedItem is not ComboBoxItem item)
        {
            return false;
        }

        var mode = Enum.Parse<ProvisionMode>(item.Tag!.ToString()!);
        if (mode == ProvisionMode.OfflinePackage)
        {
            return _elevationPolicy.RequiresElevationForOfflineDeploy(_browser, _provision.Paths);
        }

        bool useMachineScope = SystemScopeCheckBox?.IsChecked == true;
        return _elevationPolicy.RequiresElevationForOnlineWrite(_browser, mode, useMachineScope);
    }

    private void UpdateScopeAndUacState()
    {
        if (SystemScopeCheckBox == null || ModeComboBox?.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        string tag = item.Tag?.ToString() ?? "Recommended";
        SystemScopeCheckBox.Visibility = (_browser.Family != BrowserFamily.Firefox && tag == "Recommended")
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (ConfirmUacShield != null)
        {
            ConfirmUacShield.Visibility = ComputeCurrentOperationNeedsUac()
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        UpdateEnvironmentHint(tag);
    }

    private void UpdateEnvironmentHint(string tag)
    {
        if (ParseHintText == null)
        {
            return;
        }

        var status = _provision.DetectDeviceStatus();

        if (tag == "OfflinePackage" && _browser.Family is BrowserFamily.Chrome or BrowserFamily.Edge)
        {
            bool managed = _browser.Family == BrowserFamily.Chrome
                ? status.IsManagedForChromeOffStore
                : status.IsManagedForEdgeOffStore;
            ParseHintText.Text = managed
                ? "当前设备处于企业托管状态，允许注入本地离线 .crx 策略。"
                : "注意：当前是非托管个人设备，Chromium 浏览器禁止强制加载非官方商店本地 .crx。";
            return;
        }

        if (_browser.Family == BrowserFamily.Firefox && _provision.FirefoxEngine.HasRegistryPolicyOverride())
        {
            ParseHintText.Text = "警告：检测到 HKLM\\SOFTWARE\\Policies\\Mozilla\\Firefox 注册表项存在，Firefox 将忽略 policies.json。";
            return;
        }

        ParseHintText.Text = string.Empty;
    }

    private async void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        if (ModeComboBox.SelectedItem is not ComboBoxItem selectedItem)
        {
            return;
        }

        var mode = Enum.Parse<ProvisionMode>(selectedItem.Tag!.ToString()!);
        bool useMachineScope = SystemScopeCheckBox.IsChecked == true;
        bool needsUac = ComputeCurrentOperationNeedsUac();

        if (mode == ProvisionMode.OfflinePackage)
        {
            if (_parsedPackage == null && File.Exists(SourceInputBox.Text.Trim()))
            {
                LoadLocalPackage(SourceInputBox.Text.Trim());
            }

            if (_parsedPackage == null)
            {
                MessageBox.Show("请先选择或拖入有效的 .crx / .xpi 安装包。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (MessageBox.Show($"确认将本地离线包 {_parsedPackage.Name} ({_parsedPackage.ExtensionId}) 部署至 {_browser.DisplayName}？",
                    "确认写入配置", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            if (!needsUac)
            {
                OperationResult = _provision.DeployOfflinePackage(_browser, _parsedPackage);
                DialogResult = true;
                return;
            }

            OperationResult = await RunElevatedAsync(new ElevatedOperationRequest
            {
                OperationKind = ElevatedOperationKind.DeployOffline,
                CallerUserDataRoot = _provision.Paths.UserDataRoot,
                ManagedPackagesRoot = _provision.Paths.ManagedPackagesRoot,
                Browser = _browser,
                LocalPackagePath = _parsedPackage.FilePath
            });
            DialogResult = true;
            return;
        }

        // 在线商店模式
        if (_resolvedOnline == null)
        {
            _resolvedOnline = await _urlParser.ResolveAsync(_browser.Family, SourceInputBox.Text.Trim());
        }

        string extId = _resolvedOnline.Success
            ? _resolvedOnline.ExtensionId
            : ManualGeckoBox.Text.Trim();
        string url = _resolvedOnline.UpdateOrInstallUrl
            ?? (_browser.Family == BrowserFamily.Firefox && !string.IsNullOrWhiteSpace(extId)
                ? $"https://addons.mozilla.org/firefox/downloads/latest/{Uri.EscapeDataString(extId)}/latest.xpi"
                : string.Empty);

        if (string.IsNullOrWhiteSpace(extId) || string.IsNullOrWhiteSpace(url))
        {
            MessageBox.Show(_resolvedOnline.ErrorMessage ?? "请先成功解析商店 URL 或填写有效扩展 ID。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show($"确认将扩展 {extId} 以 {mode} 模式写入 {_browser.DisplayName}？",
                "确认写入配置", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        if (!needsUac)
        {
            OperationResult = _provision.AddOrUpdateOnlineExtension(_browser, extId, url, mode, useMachineScope);
            DialogResult = true;
            return;
        }

        OperationResult = await RunElevatedAsync(new ElevatedOperationRequest
        {
            OperationKind = ElevatedOperationKind.AddOnline,
            CallerUserDataRoot = _provision.Paths.UserDataRoot,
            ManagedPackagesRoot = _provision.Paths.ManagedPackagesRoot,
            Browser = _browser,
            ExtensionId = extId,
            UpdateOrInstallUrl = url,
            Mode = mode,
            UseMachineScopeForRecommended = useMachineScope
        });
        DialogResult = true;
    }

    private async Task<ProvisionOperationResult> RunElevatedAsync(ElevatedOperationRequest request)
    {
        ConfirmButton.IsEnabled = false;
        ConfirmButtonLabel.Text = "正在等待管理员授权...";
        try
        {
            var resp = await ElevatedOperationClient.ExecuteAsync(request);
            return resp.ToOperationResult();
        }
        finally
        {
            ConfirmButton.IsEnabled = true;
            ConfirmButtonLabel.Text = "确认并写入配置";
        }
    }
}
