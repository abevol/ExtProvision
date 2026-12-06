using System.Runtime.InteropServices;
using ExtProvision.Core.Cli;
using ExtProvision.Core.Engines;
using ExtProvision.Core.Platform;

namespace ExtProvision.App;

/// <summary>
/// 应用程序统一入口：支持单次按需提权工作模式、CLI 模式与普通用户权限 WPF 桌面端。
/// </summary>
public static class Program
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 3 && string.Equals(args[0], "--elevated-op", StringComparison.OrdinalIgnoreCase))
        {
            return ElevatedOperationWorker.ExecuteFromFile(args[1], args[2]);
        }

        if (args.Length > 0)
        {
            AttachConsole(AttachParentProcess);
            var service = new ProvisionService();
            var runner = new CliRunner(service);
            return runner.Run(args);
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
