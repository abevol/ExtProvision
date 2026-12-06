using System.Windows;
using ExtProvision.App.ViewModels;
using ExtProvision.App.Views;

namespace ExtProvision.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var vm = new MainViewModel();
        var window = new MainWindow { DataContext = vm };
        MainWindow = window;
        window.Show();
        vm.RefreshAll();
    }
}
