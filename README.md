# ExtProvision

Windows 10 / Windows 11 轻量级浏览器预装扩展管理器，基于 C# / .NET 8 与 WPF 构建，为 Google Chrome、Microsoft Edge 与 Mozilla Firefox 提供统一的扩展预置、策略审计、合规离线包部署、事务回滚与配置快照迁移能力。

## 界面预览

![ExtProvision 主界面](main.png)

## 核心特性

* **多浏览器与多通道探测**：自动识别 Chrome、Edge 的 Stable / Beta / Dev / Canary 通道与 Firefox 的 Release / ESR 通道，支持手动添加便携版路径，并实时探测运行中窗口进程与后台常驻进程。
* **设备托管状态感知**：探测本机 AD 域、Microsoft Entra ID、MDM 与 Chrome Enterprise Core 注册状态，明确展示非托管个人主机与企业托管主机的策略边界。
* **现代卡片式审计与内联纠错**：区分用户级 `HKCU`、系统级 `WOW6432Node` / 64 位视图、策略强制项 `ExtensionInstallForcelist`、只读 `ExtensionSettings`、阻断策略以及 Firefox `policies.json` 与 `HKLM` 注册表覆盖冲突，并将单扩展异常直接关联内联展示在对应扩展卡片内。
* **按需单次 UAC 提权**：桌面端默认以标准用户权限运行，保留资源管理器文件拖放与上下文完整；仅在具体写操作涉及受保护位置时以隐藏工作进程单次按需提权。
* **商店与离线安装包解析**：支持 Chrome / Edge 商店 URL 与 Firefox AMO API v5 解析，支持本地 `.crx`（CRX2 公钥 SHA-256 与 CRX3 Protobuf `crx_id`）及 `.xpi`（Gecko ID 与 `META-INF/mozilla.rsa` 签名校验）托管与 `updates.xml` 生成。
* **结构化事务回滚与本地停用库**：所有写入操作均记录可逆 Undo Diff 事务日志并支持一键精准还原；停用扩展保留原配置于本地状态库，可随时恢复启用。
* **跨机快照迁移与静默 CLI**：支持 `*.extprovision.json` 与随附离线包的 `*.extprovision.zip` 导出、差异预览及应用，并提供无 GUI 命令行接口。

## 构建与测试

```powershell
dotnet build ExtProvision.sln -c Release
dotnet test ExtProvision.sln -c Release --no-build --verbosity normal
```

发布单文件自包含可执行程序：

```powershell
dotnet publish src\ExtProvision.App\ExtProvision.App.csproj -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true -o publish\win-x64
```

## 命令行用法

```powershell
ExtProvision.exe --apply "preset.extprovision.json" --mode merge --silent
ExtProvision.exe --apply "bundle.extprovision.zip" --dry-run
ExtProvision.exe --export "backup.extprovision.json" --silent
ExtProvision.exe --help
```

## 相关文档

* [产品需求文档](docs/产品需求文档.md)
