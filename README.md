# Snap.Hutao.Extended.Plugins

## PackageInspector

`src/Snap.Hutao.Extended.Plugins.PackageInspector` 是只读的 .hutao 预检工具，适合插件作者和 CI 在导入胡桃前检查 SDK 2 包。它核对：

- ZIP 路径、重复条目、清单与文件数量；
- schemaVersion 2、x64 winrt-native 入口、API 1.0、三段的 minHostVersion、UI 模式与 capabilities；
- game-libraries / gameLibraries 成对声明及 inject/*.dll 布局；
- 每个文件的 SHA-256 和大小上限；
- 管理入口与每个注入库都是原生 x64 PE DLL，且没有 CLR 头。

```powershell
dotnet run --project .\src\Snap.Hutao.Extended.Plugins.PackageInspector\ -c Release -- C:\path\to\plugin.hutao
```

通过时退出码为 0；包损坏、清单不符合契约或哈希不符时退出码为 1。这是作者侧静态预检，不代替正式宿主的完整性校验、信任确认和游戏内动态测试。

正式宿主契约以 [Snap.Hutao.Extended.Plugin.SDK](https://github.com/SnapHutaoExtended/Snap.Hutao.Extended/tree/main/src/Snap.Hutao.Extended.Plugin.SDK) 的源码和文档为准。
