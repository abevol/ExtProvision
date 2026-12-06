using System.Windows;
using ExtProvision.App.ViewModels;

namespace ExtProvision.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void OpenAddExtension_Click(object sender, RoutedEventArgs e)
    {
        OpenAddDialog(localPackagePath: null);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DragOverlay.Visibility = Visibility.Visible;
            e.Handled = true;
        }
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        DragOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        DragOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            string file = files[0];
            if (file.EndsWith(".crx", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".xpi", StringComparison.OrdinalIgnoreCase))
            {
                OpenAddDialog(file);
            }
        }
    }

    private void OpenAddDialog(string? localPackagePath)
    {
        if (DataContext is not MainViewModel vm || vm.SelectedBrowser == null)
        {
            MessageBox.Show("请先在左侧选择一个目标浏览器通道。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new AddExtensionDialog(
            vm.SelectedBrowser.Browser,
            vm.Provision,
            vm.UrlParser,
            vm.ElevationPolicy,
            localPackagePath)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && dlg.OperationResult != null)
        {
            vm.HandleExtensionApplied(dlg.OperationResult);
        }
    }
}
