# 蓝牙声桥（BTAudioBridge）实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在用户这台 Windows 11 笔记本上交付一个中文托盘小工具：自动接收已配对手机/平板的蓝牙 A2DP 音频，逐台连接/断开，并为每台设备独立调音量；支持红米 K80 Pro 与小米 13 双设备真机验证，以及重启后的开机自启验证。

**Architecture:** 单个 .NET 10 进程，WPF 设置窗口 + WinForms 托盘。Core 类库承载设备/设置/自启/回环会话映射/自动连接协调器，全部可在无手机的情况下单元测试；App 层只做 WPF/WinForms/托盘/单实例与生命周期。A2DP 接收复用 BTAudioSink 的 `AudioPlaybackConnection` 连接管理；逐设备音量用 NAudio 按 AudioPlaybackConnector2 的“会话标识 → 捕获端点 → 设备拓扑”算法映射每条 A2DP 回环会话；自动连接由 Coordinator 单一所有者负责，手动断开只在本次运行生效。

**Tech Stack:** C# / .NET 10 SDK 10.0.405、`net10.0-windows10.0.19041.0`、WPF + WinForms `NotifyIcon`、WinRT `Windows.Media.Audio.AudioPlaybackConnection`、NAudio.Wasapi/NAudio.Core 3.3.0、`Microsoft.Win32.Registry`、自写轻量测试运行器（不引入 xUnit）。

**Spec:** `docs/superpowers/specs/2026-12-15-bt-audio-bridge-design.md`

## Global Constraints

- 目标机器：Windows 11 x64（实测 26300），Intel 蓝牙；红米 K80 Pro（澎湃 OS 4）已配对，小米 13（澎湃 OS 3）为第二台验证源。产品名“蓝牙声桥”，exe `BTAudioBridge.exe`。
- 目标框架 `net10.0-windows10.0.19041.0`；构建用 `.NET 10 SDK`（本机 `.tools/dotnet/dotnet.exe` 10.0.405）；`ImplicitUsings` 必须关闭；`Nullable` 开启；WPF + WinForms 同时引用。
- 运行依赖只允许 `NAudio.Wasapi 3.3.0`（传递 `NAudio.Core 3.3.0`、`System.Numerics.Tensors 9.0.0`）与框架；测试不引入 xUnit/MSTest；其余功能用 BCL + WinRT + WinForms。
- 本机沙箱的 .NET/curl 有 Schannel TLS 问题：构建脚本必须通过祖先目录搜索（或 `BTAUDIO_TOOLS`）找到 `.tools`，使用本地 SDK、本地 NuGet 源和 `.tools` 下的 `NUGET_PACKAGES`/`APPDATA`/`LOCALAPPDATA`/`DOTNET_CLI_HOME`；普通环境回退到 PATH 上的 `dotnet` 与 nuget.org。`.tools` 不提交。
- 只读/临时探针的结果（`%b{GUID}` 映射、1.0→0.25→读回 0.25、红米设备 ID 后缀匹配）已经验证，不要重新发明算法；沿用 `SessionIdentifierParser` / `AudioDeviceMatcher` / `CoreAudioSessionSource` 的设计。
- 用户已确认的行为：自动连接默认开；手动断开只在本次运行生效，重启后恢复自动连接；每台设备独立连接/断开；逐设备音量是电脑侧每设备回环会话音量，不影响系统总音量；开机自启默认开；关闭窗口/最小化到托盘；真实重启验证已获同意；小米 13 可用于双设备真机验证。
- 设置默认：`StartWithWindows=true`、自动连接默认开（存禁用列表）、新设备音量 100%。手动断开/全部断开规则以 spec §7.5 为准。
- 自启：HKCU Run 值名 `BTAudioBridge`，命令 `"<exe>" --minimized`；`StartupApproved\Run` 首字节 `0x03` 表示被系统禁用；`0x02` 或缺失表示启用。卸载清 Run/StartupApproved，保留 `%APPDATA%` 设置。
- 安装位置 `%LOCALAPPDATA%\Programs\BTAudioBridge`；设置/日志 `%APPDATA%\BTAudioBridge\settings.json` 与 `app.log`；日志 2 MB 轮转。单实例 Mutex `Local\BTAudioBridge.SingleInstance`；事件 `Local\BTAudioBridge.ShowWindow`、`Local\BTAudioBridge.ExitRequest`；参数 `--minimized`、`--exit`；第二个 `--minimized` 实例静默退出。
- 不改 `HKLM`、不装驱动/服务、不请求管理员权限、不联网、不遥测、不记录音频内容；首版中文 UI、跟随系统明暗；不做输出设备管理/电量/编码/语言切换。
- A2DP 复用代码必须保留 BTAudioSink 的 MIT 版权/来源说明；会话映射思路致谢 AudioPlaybackConnector2；NAudio 署名；最终项目为 MIT。
- 真实手机验证`已连接但无声`时首版只用 `↻` 重新连接兜底，不做自动 mute/unmute 看门狗；手机音量键/绝对音量影响记为已知限制，不改注册表。
- 每个任务结束前：运行对应测试/验证、更新 task 复选框、提交 git；提交信息用 `feat:` / `test:` / `docs:` / `chore:`。不要在同一提交混入未验证的行为。

## Review Focus

1. **自动连接进行中的手动断开/全部断开**：`ConnectAsync` 尚未返回时用户点了全部断开，晚到的 `Opened` 不能把界面变回已连接；最终状态必须是手动断开，且之后不自动重连。→ `DeviceCoordinator` 的 per-device 串行化与 `holds` 测试（Task 8），`DisconnectAllAsync` 竞态测试。
2. **任务管理器禁用开机自启**：Run 值仍在但 `StartupApproved\Run` 为 `03...`；开关必须显示关、不能重建 Run、不能把设置又改回开。→ `StartupManagerTests`（Task 3）覆盖 `03`、`02`、缺失、外部启用、陈旧命令。
3. **默认输出切换/会话重建**：切换默认输出或手机会话消失再出现时，旧会话不能继续被调音量，也不能把别的应用会话当成 A2DP；要重新映射并重新应用该设备音量。→ `DeviceVolumeService` 的 session-key 变化测试（Task 5）+ 真机切换输出验证（Task 12）+ `AudioProbe` 对非 A2DP 会话的跳过（Task 6）。
4. **用户在 Windows 音量合成器里手动改该设备音量**：本工具不能在后台每秒覆盖；只在音量滑块变化、会话新建/恢复时重新应用。→ `DeviceVolumeServiceTests` 的 external-mixer 测试（Task 5）。
5. **畸形/非 A2DP 会话**：`%b{00000000-...}`、普通应用会话、取捕获端点失败（0x80070490）、多端点/多会话不能抛异常或误配。→ `SessionIdentifierParserTests` / `AudioDeviceMatcherTests`（Task 4）+ `AudioProbe --list` 在本机现有 6 个会话上不崩溃（Task 6）。

## File Structure

```text
bt-audio-bridge/
├─ BTAudioBridge.slnx                      # 解决方案（Task 1 建 Core+Tests；Task 9 加 App）
├─ src/BTAudioBridge.Core/
│  ├─ BTAudioBridge.Core.csproj            # net10.0-windows10.0.19041.0 + NAudio.Wasapi 3.3.0
│  ├─ Models/                              # DeviceStatus/ConnectionStateChange/BluetoothLinkState
│  ├─ Settings/                            # AppSettings、ISettingsStore、JsonSettingsStore
│  ├─ Startup/                             # IRegistryStore、RegistryStore、StartupManager
│  ├─ Audio/                               # parser/matcher、会话源、DeviceVolumeService、事件/选项
│  ├─ Devices/                             # IAudioSinkService、AudioSinkService、BluetoothLink、VM、Coordinator
│  ├─ Logging/AppLog.cs                    # 滚动日志
│  └─ Text/UiText.cs                       # 状态/按钮中文文案
├─ src/BTAudioBridge/                      # WPF + WinForms 托盘
│  ├─ BTAudioBridge.csproj
│  ├─ App.xaml / App.xaml.cs               # 单实例、启动参数、托盘、退出、启动注册
│  ├─ MainWindow.xaml / .cs                # 设置窗口、绑定、行内事件
│  ├─ Theme/                               # Light.xaml、Dark.xaml、Controls.xaml
│  ├─ Services/TrayIcon.cs、WpfDispatcher.cs、ThemeManager.cs
│  ├─ Assets/app.ico、app.manifest
├─ tests/BTAudioBridge.Tests/              # 控制台测试运行器 + 假实现 + 各模块测试
├─ tools/AudioProbe/                       # 开发用硬件探针（A2DP 枚举/打开、会话映射、音量读写）
├─ tools/make_icon.py                      # 生成多尺寸 app.ico
├─ scripts/                                # build.ps1、test.ps1、run-probe.ps1、publish.ps1、install.ps1、uninstall.ps1
├─ Install.cmd / Uninstall.cmd             # 供发布包使用
├─ docs/superpowers/specs/...              # 设计文档（已有）
├─ docs/superpowers/plans/...              # 本计划
├─ docs/superpowers/verification/...       # 最终真机验证报告
├─ README.md、LICENSE、THIRD_PARTY_NOTICES.md
```

**测试入口约定：** `tests/BTAudioBridge.Tests` 是一个普通控制台程序。`Program.Main` 聚合各 `*Tests.Register(runner)`；`TestRunner.Add(name, Func<Task>)` / `Add(name, Action)`；`Assert.True/False/Equal<T>/SequenceEqual<T>/Contains/Near/Null/NotNull/Throws<T>`；`--filter <substring>` 或位置参数过滤测试名。输出 `PASS name` / `FAIL name: reason`，最后 `N passed, M failed`；有失败或过滤没有命中任何测试时返回 1（避免拼写错误静默通过）。测试辅助：`WaitUntilAsync(Func<bool>, TimeSpan? timeout=null, string? label=null)`（默认 2 秒、10 ms 轮询）、`TestTempDir`（临时目录 + Dispose 清理）、`TestIds`（真实红米 ID 常量）。

**构建/验证命令约定：**

```powershell
pwsh -NoProfile -File scripts/build.ps1
pwsh -NoProfile -File scripts/test.ps1 -Filter settings
pwsh -NoProfile -File scripts/test.ps1
```

`scripts/build.ps1` 解析仓外 `.tools`（若存在）并设置 `DOTNET_ROOT`、`DOTNET_CLI_HOME`、`NUGET_PACKAGES`、`APPDATA`、`LOCALAPPDATA`，用 `.tools/NuGet.Config` 还原；构建解决方案。`scripts/test.ps1` 先构建，再 `dotnet run --project tests/BTAudioBridge.Tests -c Release --no-build -- [filter]`。两步脚本都传播非零退出码。

> 本机执行环境说明（2026-12-15）：无 PowerShell 7；用 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/...`（脚本保持 PS 5.1/7 兼容）。MSBuild/restore 需 `-m:1`，build 另需 `-p:UseSharedCompilation=false`；`build.ps1` 已内置。`.tools` 通过祖先目录搜索或 `BTAUDIO_TOOLS` 定位（worktree 嵌套；普通 clone 回退 PATH `dotnet`）。

---

## Task 1: 项目骨架、测试运行器与构建脚本

**Files:**
- Create: `BTAudioBridge.slnx`
- Create: `src/BTAudioBridge.Core/BTAudioBridge.Core.csproj`
- Create: `src/BTAudioBridge.Core/Models/DeviceStatus.cs`
- Create: `src/BTAudioBridge.Core/Models/ConnectionStateChange.cs`
- Create: `src/BTAudioBridge.Core/Models/BluetoothLinkState.cs`
- Create: `tests/BTAudioBridge.Tests/BTAudioBridge.Tests.csproj`
- Create: `tests/BTAudioBridge.Tests/TestRunner.cs`、`Assert.cs`、`Program.cs`、`SmokeTests.cs`
- Create: `scripts/build.ps1`、`scripts/test.ps1`

**Interfaces:**
- Produces: `BTAudioBridge.Core.Models.DeviceStatus`（`Disconnected, Connected, Connecting, ConnectFailed, Reconnecting, ReconnectFailed, BluetoothNotConnected, Removed, DisconnectFailed, Waiting, ManualDisconnected, Unsupported`）、`ConnectionStateChange(string DeviceId, bool IsConnected, DeviceStatus Status, string? Detail)`、`BluetoothLinkState { Linked, NotLinked, Unknown }`；`TestRunner` / `Assert`；构建与测试命令。

- [x] **Step 1: 创建 Core / Tests 工程与解决方案**

`BTAudioBridge.Core.csproj`：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows10.0.19041.0</TargetFramework>
    <ImplicitUsings>disable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <LangVersion>latest</LangVersion>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="NAudio.Wasapi" Version="3.3.0" />
  </ItemGroup>
</Project>
```

`BTAudioBridge.Tests.csproj` 同样目标框架 + `ImplicitUsings=disable` + `OutputType=Exe` + `ProjectReference ../src/BTAudioBridge.Core/BTAudioBridge.Core.csproj`。`BTAudioBridge.slnx` 包含这两个工程（App 工程在 Task 9 加入）。Models 三个文件按上面 Interfaces 的内容创建，全部 `namespace BTAudioBridge.Core.Models;`。

- [x] **Step 2: 写测试运行器、断言、冒烟测试**

`TestRunner.cs` 负责收集、过滤、串行运行、打印、返回退出码。`Assert.cs` 实现 `True/False/Equal<T>/SequenceEqual<T>/Contains/Near(float,float,float)/Null/NotNull/Throws<T>`；失败抛 `AssertException`，消息带期望/实际值。`Program.cs` 注册 `SmokeTests.Register(runner)` 后 `await runner.RunAsync(args.FirstOrDefault(a => !a.StartsWith("--")))`。`SmokeTests.cs`：

```csharp
public static void Register(TestRunner t)
{
    t.Add("smoke.runner", () =>
    {
        Assert.Equal(1, 1);
        Assert.Throws<AssertException>(() => Assert.Equal(1, 2));
        Assert.True(DeviceStatus.Connected != DeviceStatus.Disconnected);
        var change = new ConnectionStateChange("dev", true, DeviceStatus.Connected, null);
        Assert.Equal("dev", change.DeviceId);
    });
}
```

- [x] **Step 3: 写 build/test 脚本并跑通**

`scripts/build.ps1`、`scripts/test.ps1` 按“构建/验证命令约定”实现；`test.ps1` 支持 `-Filter`（可选）与 `-Configuration Release`（默认 Release）。两个脚本在项目目录不存在/restore 失败时必须打印清晰错误并以非零退出。

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter smoke`

Expected: 编译成功；输出 `PASS smoke.runner`、`1 passed, 0 failed`；退出码 0。

- [x] **Step 4: 提交**

```bash
git add BTAudioBridge.slnx src tests scripts
git commit -m "chore: scaffold solution, test harness and build scripts"
```

---

## Task 2: 设置与逐设备音量存储

**Files:**
- Create: `src/BTAudioBridge.Core/Settings/AppSettings.cs`、`ISettingsStore.cs`、`JsonSettingsStore.cs`
- Create: `tests/BTAudioBridge.Tests/SettingsTests.cs`、`TestTempDir.cs`
- Modify: `tests/BTAudioBridge.Tests/Program.cs`

**Interfaces:**
- Produces: `AppSettings`（`SchemaVersion=1`、`StartWithWindows=true`、`AutoConnectDisabledIds`、`Volumes`、`Normalize()`、`IsAutoConnectEnabled(string)`、`SetAutoConnectEnabled(string,bool)`、`GetVolume(string)`、`SetVolume(string,float)`）；`ISettingsStore { AppSettings Current { get; } void Save(); }`；`JsonSettingsStore(string folder, Action<string>? log = null)`（构造时读取，`FilePath` 属性，原子保存、加锁串行；加载/保存失败通过 `log` 记录但不抛出）。
- Consumes: `TestRunner`/`Assert`/`TestTempDir`。

- [x] **Step 1: 写失败测试**

```csharp
public static void Register(TestRunner t)
{
    t.Add("settings.defaults", () =>
    {
        var s = new AppSettings();
        Assert.True(s.StartWithWindows);
        Assert.True(s.IsAutoConnectEnabled("redmi"));
        Assert.Near(1f, s.GetVolume("redmi"), 0.0001f);
    });

    t.Add("settings.normalize-null-and-clamp", () =>
    {
        var s = new AppSettings { AutoConnectDisabledIds = null!, Volumes = null! };
        s.Normalize();
        Assert.NotNull(s.AutoConnectDisabledIds);
        Assert.NotNull(s.Volumes);
        s.Volumes["nan"] = float.NaN;
        s.Volumes["high"] = 2.5f;
        s.Volumes["low"] = -1f;
        s.Normalize();
        Assert.Near(1f, s.GetVolume("nan"), 0.0001f);
        Assert.Near(1f, s.GetVolume("high"), 0.0001f);
        Assert.Near(0f, s.GetVolume("low"), 0.0001f);
    });

    t.Add("settings.auto-toggle", () =>
    {
        var s = new AppSettings();
        s.SetAutoConnectEnabled("redmi", false);
        s.SetAutoConnectEnabled("redmi", false);
        Assert.SequenceEqual(new[] { "redmi" }, s.AutoConnectDisabledIds);
        Assert.False(s.IsAutoConnectEnabled("redmi"));
        s.SetAutoConnectEnabled("redmi", true);
        Assert.Equal(0, s.AutoConnectDisabledIds.Count);
    });

    t.Add("settings.store-roundtrip", () =>
    {
        using var dir = new TestTempDir();
        var store = new JsonSettingsStore(dir.Path);
        store.Current.SetAutoConnectEnabled("redmi", false);
        store.Current.SetVolume("redmi", 0.4f);
        store.Save();
        Assert.False(File.Exists(store.FilePath + ".tmp"));
        var reloaded = new JsonSettingsStore(dir.Path).Current;
        Assert.False(reloaded.IsAutoConnectEnabled("redmi"));
        Assert.Near(0.4f, reloaded.GetVolume("redmi"), 0.0001f);
    });

    t.Add("settings.store-corrupt-falls-back", () =>
    {
        using var dir = new TestTempDir();
        var store = new JsonSettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, "{ not json");
        var reloaded = new JsonSettingsStore(dir.Path);
        Assert.True(reloaded.Current.StartWithWindows);
        Assert.True(reloaded.Current.IsAutoConnectEnabled("redmi"));
    });

    t.Add("settings.store-explicit-null-normalized", () =>
    {
        using var dir = new TestTempDir();
        var store = new JsonSettingsStore(dir.Path);
        File.WriteAllText(store.FilePath,
            "{\"autoConnectDisabledIds\":null,\"volumes\":null,\"startWithWindows\":true}");
        var reloaded = new JsonSettingsStore(dir.Path).Current;
        Assert.NotNull(reloaded.AutoConnectDisabledIds);
        Assert.NotNull(reloaded.Volumes);
    });
}
```

`TestTempDir` 在系统临时目录创建唯一目录，`Dispose` 递归删除（失败不抛）；测试类静态 `Register` 由 `Program` 调用。

- [x] **Step 2: 运行确认失败**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter settings`
Expected: 编译失败于 `AppSettings`/`JsonSettingsStore` 尚不存在。

- [x] **Step 3: 实现设置模型与存储**

`AppSettings` 用 `System.Text.Json` 可序列化属性；`Normalize()` 补齐 null 集合、去重、音量 clamp 到 0..1、NaN/Infinity 归 1.0；`SetAutoConnectEnabled(false)` 只加一次，`true` 移除；`GetVolume` 缺省 1.0。`JsonSettingsStore.Save()` 先写 `settings.json.tmp` 再 `File.Move(..., overwrite:true)`；读取异常、缺文件、损坏均回退默认值并 Normalize；写入目录不存在时创建。测试不得写入真实 `%APPDATA%`。

- [x] **Step 4: 运行确认通过**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter settings`
Expected: 原有 6 个 `settings.*` + 3 个失败/并发用例（`settings.save-failure-is-swallowed-and-logged`、`settings.load-failure-is-logged`、`settings.concurrent-saves-do-not-corrupt`）共 9 个全 PASS。

- [x] **Step 5: 提交**

```bash
git add src/BTAudioBridge.Core/Settings tests/BTAudioBridge.Tests
git commit -m "feat: add persisted settings and per-device volume store"
```

---

## Task 3: 开机自启的实际状态与同步

**Files:**
- Create: `src/BTAudioBridge.Core/Startup/IRegistryStore.cs`、`RegistryStore.cs`、`StartupManager.cs`
- Create: `tests/BTAudioBridge.Tests/Fakes/FakeRegistryStore.cs`、`StartupManagerTests.cs`
- Modify: `tests/BTAudioBridge.Tests/Program.cs`

**Interfaces:**
- Produces: `IRegistryStore { object? GetValue(string subKey,string name); void SetValue(string subKey,string name,object value); void DeleteValue(string subKey,string name); }`；`RegistryStore`；`StartupManager(IRegistryStore registry, string expectedCommand)`，常量 `RunKeyPath`、`ApprovedKeyPath`、`ValueName="BTAudioBridge"`，方法 `bool IsEnabled()`、`bool Reconcile(bool desiredEnabled)`（返回实际生效状态，必要时修正 Run）、`bool SetEnabled(bool enabled)`（用户切换，写/删 Run 并清 StartupApproved）。
- Consumes: `TestRunner`/`Assert`。

- [x] **Step 1: 写失败测试与假注册表**

`FakeRegistryStore` 用 `Dictionary<(string SubKey,string Name), object>`；`GetValue` 找不到返回 null；`SetValue` 存值；`DeleteValue` 移除。测试：

```csharp
private const string Cmd = "\"C:\\Apps\\BTAudioBridge.exe\" --minimized";

t.Add("startup.first-run-enables", () =>
{
    var reg = new FakeRegistryStore();
    var m = new StartupManager(reg, Cmd);
    Assert.True(m.Reconcile(true));
    Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
});

t.Add("startup.approved-enabled-is-on", () =>
{
    var reg = new FakeRegistryStore();
    reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, Cmd);
    reg.SetValue(StartupManager.ApprovedKeyPath, StartupManager.ValueName, Bytes(0x02));
    var m = new StartupManager(reg, Cmd);
    Assert.True(m.IsEnabled());
    Assert.True(m.Reconcile(true));
});

t.Add("startup.task-manager-disabled-is-respected", () =>
{
    var reg = new FakeRegistryStore();
    reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, Cmd);
    reg.SetValue(StartupManager.ApprovedKeyPath, StartupManager.ValueName, Bytes(0x03));
    var m = new StartupManager(reg, Cmd);
    Assert.False(m.IsEnabled());
    Assert.False(m.Reconcile(true));
    Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName)); // 不删用户 Run，也不重写
    Assert.False(m.Reconcile(false));
    Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName)); // desired=false 也不清理被系统禁用的 Run
});

t.Add("startup.repairs-stale-command", () =>
{
    var reg = new FakeRegistryStore();
    reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, "\"C:\\Old\\Old.exe\" --minimized");
    var m = new StartupManager(reg, Cmd);
    Assert.True(m.Reconcile(true));
    Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
});

t.Add("startup.external-enable-is-synced-on", () =>
{
    var reg = new FakeRegistryStore();
    reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, Cmd);
    var m = new StartupManager(reg, Cmd);
    Assert.True(m.Reconcile(false)); // Run 有效且与当前 exe 一致，说明实际是开的
});

t.Add("startup.stale-run-removed-when-desired-off", () =>
{
    var reg = new FakeRegistryStore();
    reg.SetValue(StartupManager.RunKeyPath, StartupManager.ValueName, "\"C:\\Old\\Old.exe\"");
    var m = new StartupManager(reg, Cmd);
    Assert.False(m.Reconcile(false));
    Assert.Null(reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
});

t.Add("startup.set-enabled-clears-approved", () =>
{
    var reg = new FakeRegistryStore();
    reg.SetValue(StartupManager.ApprovedKeyPath, StartupManager.ValueName, Bytes(0x03));
    var m = new StartupManager(reg, Cmd);
    Assert.True(m.SetEnabled(true));
    Assert.Equal(Cmd, reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
    Assert.Null(reg.GetValue(StartupManager.ApprovedKeyPath, StartupManager.ValueName));
    Assert.False(m.SetEnabled(false));
    Assert.Null(reg.GetValue(StartupManager.RunKeyPath, StartupManager.ValueName));
});

static byte[] Bytes(byte first) => new byte[] { first, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
```

- [x] **Step 2: 运行确认失败**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter startup`
Expected: 编译失败。

- [x] **Step 3: 实现 StartupManager/RegistryStore**

`RegistryStore` 用 `Registry.CurrentUser.OpenSubKey(..., writable:true) ?? CreateSubKey(...)`；写入 `string`（Run）或 `byte[]`（StartupApproved）；删除时 `throwOnMissingValue:false`；异常吞掉并返回空/失败（不抛到 UI）。`IsEnabled` = Run 值是非空字符串且 StartupApproved 不是 `byte[]{0x03,...}`（长度≥1 且首字节 0x03）。`Reconcile` 规则：只要 StartupApproved 是禁用→返回 false，且**不碰 Run**（无论 desired 是 true/false；避免和任务管理器的禁用状态打架）；否则 desired=true→确保 Run 等于 expected，返回 true；desired=false 且 Run 等于 expected→返回 true（实际被外部启用，交调用方同步设置）；desired=false 且 Run 缺失/不是 expected→删除 Run，返回 false。`SetEnabled(true)` 删除 StartupApproved 值并写 Run；`SetEnabled(false)` 删两者。命令比较用 `StringComparison.OrdinalIgnoreCase`。

- [x] **Step 4: 运行确认通过**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter startup`
Expected: 7 个 `startup.*` 全 PASS。

- [x] **Step 5: 提交**

```bash
git add src/BTAudioBridge.Core/Startup tests/BTAudioBridge.Tests
git commit -m "feat: manage startup registration with StartupApproved awareness"
```

---

## Task 4: 回环会话标识解析与设备匹配

**Files:**
- Create: `src/BTAudioBridge.Core/Audio/SessionIdentifierParser.cs`、`AudioDeviceMatcher.cs`
- Create: `tests/BTAudioBridge.Tests/TestIds.cs`、`SessionIdentifierParserTests.cs`、`AudioDeviceMatcherTests.cs`
- Modify: `tests/BTAudioBridge.Tests/Program.cs`

**Interfaces:**
- Produces: `SessionIdentifierParser.TryGetCaptureEndpointGuid(string? sessionIdentifier, out Guid guid)`、`BuildCaptureEndpointId(Guid guid)`；`AudioDeviceMatcher.EndsWithDeviceId(string? connectedToDeviceId, string? sinkDeviceId)`。
- Consumes: 真实 ID 常量，见下。

- [x] **Step 1: 写失败测试**

`TestIds` 常量（从 2026-12-15 探针复制）：

```csharp
public const string SinkDeviceId =
    @"\\?\BTHENUM#{0000110a-0000-1000-8000-00805f9b34fb}_VID&0001038f_PID&1200#8&578398b&0&FC4345AB478F_C00000000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\SNK";
public const string ConnectedToDeviceId =
    @"{2}.\\?\bthenum#{0000110a-0000-1000-8000-00805f9b34fb}_vid&0001038f_pid&1200#8&578398b&0&fc4345ab478f_c00000000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\snk";
public const string RedmiSessionId =
    @"{0.0.0.00000000}.{d4506d77-9210-4fc4-b9b7-74b1c586991b}|\Device\HarddiskVolume7\Windows\System32\svchost.exe%b{E228A2CE-ACE3-40ED-8D95-2496C94E9B6F}";
public const string RedmiSessionGuid = "E228A2CE-ACE3-40ED-8D95-2496C94E9B6F";
public const string ZeroGuidSessionId = @"...%b{00000000-0000-0000-0000-000000000000}";
```

测试：

```csharp
t.Add("parser.real-session", () =>
{
    Assert.True(SessionIdentifierParser.TryGetCaptureEndpointGuid(TestIds.RedmiSessionId, out var guid));
    Assert.Equal(Guid.Parse(TestIds.RedmiSessionGuid), guid);
});

t.Add("parser.rejects-unsafe-and-malformed", () =>
{
    foreach (var bad in new[] { null, "", TestIds.ZeroGuidSessionId,
        @"...\steam.exe%b{00000000-0000-0000-0000-000000000000}",
        @"...%b{not-a-guid}", @"...%b{E228A2CE-ACE3-40ED-8D95-2496C94E9B6F}extra" })
        Assert.False(SessionIdentifierParser.TryGetCaptureEndpointGuid(bad, out _), bad ?? "<null>");
});

t.Add("parser.build-capture-endpoint-id", () =>
{
    var guid = Guid.Parse(TestIds.RedmiSessionGuid);
    Assert.Equal("{0.0.1.00000000}.{e228a2ce-ace3-40ed-8d95-2496c94e9b6f}",
        SessionIdentifierParser.BuildCaptureEndpointId(guid));
});
```

```csharp
t.Add("matcher.real-redmi-topology", () =>
    Assert.True(AudioDeviceMatcher.EndsWithDeviceId(TestIds.ConnectedToDeviceId, TestIds.SinkDeviceId)));

t.Add("matcher.rejects-prefix-or-other-device", () =>
{
    Assert.False(AudioDeviceMatcher.EndsWithDeviceId(null, TestIds.SinkDeviceId));
    Assert.False(AudioDeviceMatcher.EndsWithDeviceId(TestIds.ConnectedToDeviceId, null));
    Assert.False(AudioDeviceMatcher.EndsWithDeviceId(TestIds.ConnectedToDeviceId, ""));
    Assert.False(AudioDeviceMatcher.EndsWithDeviceId("{2}.\\?\\bth\\other\\SNK", TestIds.SinkDeviceId));
    Assert.False(AudioDeviceMatcher.EndsWithDeviceId("short", TestIds.SinkDeviceId));
});
```

- [x] **Step 2: 运行确认失败**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter parser && pwsh -NoProfile -File scripts/test.ps1 -Filter matcher`（或两次；脚本单次运行）

Expected: 编译失败。

- [x] **Step 3: 实现**

`SessionIdentifierParser`：找到最后一个 `"%b{"`；从该位置到字符串末尾必须恰好是 `%b{` + 36 字符 GUID + `}`；用 `Guid.TryParse`；拒绝 `Guid.Empty`；返回 guid。`BuildCaptureEndpointId` 返回 `"{0.0.1.00000000}.{" + guid.ToString("D") + "}"`（小写 D 格式）。`AudioDeviceMatcher.EndsWithDeviceId`：两者非空才比较，`connectedToDeviceId.EndsWith(sinkDeviceId, StringComparison.OrdinalIgnoreCase)`；不做 trim/模糊匹配。

- [x] **Step 4: 运行确认通过**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter parser`
Expected: 3 个 `parser.*` PASS；再跑 `-Filter matcher`，2 个 `matcher.*` PASS。

- [x] **Step 5: 提交**

```bash
git add src/BTAudioBridge.Core/Audio tests/BTAudioBridge.Tests
git commit -m "feat: parse A2DP loopback session identifiers and match devices"
```

---

## Task 5: 逐设备音量调度服务（假会话源测试）

**Files:**
- Create: `src/BTAudioBridge.Core/Audio/IAudioSessionSource.cs`、`DeviceVolumeOptions.cs`、`DeviceVolumeEvent.cs`、`DeviceVolumeService.cs`
- Create: `tests/BTAudioBridge.Tests/Fakes/FakeAudioSessionSource.cs`、`DeviceVolumeServiceTests.cs`
- Modify: `tests/BTAudioBridge.Tests/Program.cs`

**Interfaces:**
- Produces:
  - `IAudioSessionBinding : IDisposable { string DeviceId { get; } string SessionKey { get; } float Volume { get; set; } }`
  - `IAudioSessionSource : IDisposable { IReadOnlyList<IAudioSessionBinding> Bind(IReadOnlyCollection<string> deviceIds); }`
  - `VolumeMapState { Mapped, Unmapped, Warning }`；`DeviceVolumeEvent(string DeviceId, VolumeMapState State, float? AppliedVolume, string? Detail)`
  - `DeviceVolumeOptions { TimeSpan ScanInterval = 1s; TimeSpan UnmappedWarningDelay = 10s; }`
  - `IDeviceVolumeService : IDisposable { event Action<DeviceVolumeEvent>? Changed; void Start(); void SetActiveDevices(IReadOnlyDictionary<string,float> desiredVolumes); void SetDesiredVolume(string deviceId, float volume); void RemoveDevice(string deviceId); }`
  - `DeviceVolumeService(IAudioSessionSource source, DeviceVolumeOptions? options = null, Action<string>? log = null)`
- Consumes: `SessionIdentifierParser`/`AudioDeviceMatcher` 不直接依赖；真实源在 Task 6。

- [x] **Step 1: 写失败测试与假源**

`FakeAudioSessionSource` 按设备持有 `SessionKey` 与 `Volume`（共享状态）；`Bind(ids)` 为每个有会话的 id 返回 `FakeBinding`；`FakeBinding.Volume` 读写共享值、`Dispose` 计数。测试选项：`ScanInterval=20ms`、`UnmappedWarningDelay=60ms`。

```csharp
t.Add("volume.applies-desired", async () =>
{
    var src = new FakeAudioSessionSource();
    src.Add("dev", "s1", 1.0f);
    var svc = new DeviceVolumeService(src, FastOptions);
    var events = new ConcurrentQueue<DeviceVolumeEvent>();
    svc.Changed += e => events.Enqueue(e);
    svc.Start();
    svc.SetActiveDevices(new Dictionary<string, float> { ["dev"] = 0.25f });
    await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f);
    await WaitUntilAsync(() => events.Any(e => e.DeviceId == "dev" && e.State == VolumeMapState.Mapped));
    Assert.Near(0.25f, events.First(e => e.State == VolumeMapState.Mapped).AppliedVolume!.Value, 0.001f);
    svc.Dispose();
});

t.Add("volume.does-not-overwrite-external-mixer", async () =>
{
    var src = new FakeAudioSessionSource();
    src.Add("dev", "s1", 1.0f);
    var svc = new DeviceVolumeService(src, FastOptions);
    svc.Start();
    svc.SetActiveDevices(new Dictionary<string, float> { ["dev"] = 0.25f });
    await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 0.25f) < 0.001f);
    src.SetExternalVolume("dev", 0.9f);
    await Task.Delay(120);
    Assert.Near(0.9f, src.Volume("dev"), 0.001f); // 外部 mixer 调整不被持续覆盖
    svc.SetDesiredVolume("dev", 0.5f);
    await WaitUntilAsync(() => Math.Abs(src.Volume("dev") - 0.5f) < 0.001f);
    svc.Dispose();
});
```

再加测试：
- `volume.unmapped-warning-then-recovery`：先不建会话，等活动设备触发 `Unmapped` + `Warning`，再加会话，等 `Mapped` 且音量应用；之后不应再出现 `Warning`。
- `volume.session-key-change-reapplies`：映射后 `src.ReplaceSession("dev", "s2", 0.9f)`；等重新应用 0.25。模拟默认输出切换/会话重建。
- `volume.independent-devices`：`a=0.2, b=0.7` 同时应用，互不影响。
- `volume.zero-and-full-boundaries`：目标 0 时写 0 并读回 0；目标 1 时写 1 并读回 1；不触碰 mute。
- `volume.removed-device-stops`：移除后不再应用、不产生新事件；fake binding `Disposed > 0`。
- `volume.dispose-stops-worker`：`Dispose` 后 source 被释放，无异常。

- [x] **Step 2: 运行确认失败**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter volume`
Expected: 编译失败。

- [x] **Step 3: 实现 DeviceVolumeService**

专用后台线程（或长任务）执行扫描；`SetActiveDevices/SetDesiredVolume/RemoveDevice` 用锁更新状态并 `AutoResetEvent.Set()`；循环在没有活动设备时等待信号，否则最多等 `ScanInterval`。每轮：快照活动设备与目标音量 → `source.Bind(activeIds)` → 按 `DeviceId` 分组 → 对每个活动设备：
- 有 binding：若 `SessionKey` 变化或没有已应用记录或目标与已应用差 >0.001，则对**所有**匹配 binding 写 `Volume=目标`，读回第一个；记录 `_applied[id]=(combinedKey,target)`；发 `Mapped`；清除 unmapped 计时/警告。若外部已改且无需应用，则只保持记录、不发 repeat 事件（可发一次 Mapped/Unmapped 状态变化，避免刷屏）。
- 无 binding：首次进入时发 `Unmapped`，记录起始时间；超过 `UnmappedWarningDelay` 且未警告则发 `Warning`；保留计时直到恢复。
- 每轮结束 `Dispose` 所有 bindings（`try/finally`）。`RemoveDevice`/不在活动集合：清理记录与计时；不发事件。`Dispose`：停止线程、释放 source、等待线程退出，避免死锁。
- 事件在后台线程同步调用订阅者；Coordinator 负责切 UI 线程。
- 只对活动设备操作；不要把未活动设备的会话音量改掉。

- [x] **Step 4: 运行确认通过**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter volume`
Expected: 8 个 `volume.*` PASS；无 flaky（超时 2 秒，选项用 20ms/60ms）。

- [x] **Step 5: 提交**

```bash
git add src/BTAudioBridge.Core/Audio tests/BTAudioBridge.Tests
git commit -m "feat: add per-device loopback volume service with retry and warning"
```

---

## Task 6: 真实 Core Audio 会话源与硬件探针

**Files:**
- Create: `src/BTAudioBridge.Core/Audio/CoreAudioSessionSource.cs`、`CoreAudioSessionBinding.cs`
- Create: `tools/AudioProbe/AudioProbe.csproj`、`Program.cs`
- Create: `scripts/run-probe.ps1`（解析本地 SDK/NuGet 环境后 `dotnet run --project tools/AudioProbe -c Release -- @args`）
- Modify: `BTAudioBridge.slnx`（加入 AudioProbe 或不加入；建议加入以便构建）
- Create: `tests/` 不新增单元测试（COM 边界由探针验证；parser/matcher 已在 Task 4 覆盖）

**Interfaces:**
- Produces: `CoreAudioSessionSource(Action<string>? log = null) : IAudioSessionSource`；`CoreAudioSessionBinding : IAudioSessionBinding`；探针命令 `--list`、`--set-volume <设备名子串> <百分比>`（设置→读回→恢复）。
- Consumes: NAudio 3.3.0 API（`MMDeviceEnumerator`、`MMDevice.AudioSessionManager.Sessions`、`AudioSessionControl.GetSessionIdentifier`（属性）、`.SimpleAudioVolume`、`MMDevice.DeviceTopology.GetConnector(0).ConnectedToDeviceId`）；`SessionIdentifierParser`/`AudioDeviceMatcher`；WinRT `AudioPlaybackConnection.GetDeviceSelector` 枚举设备。

- [x] **Step 1: 实现 CoreAudioSessionSource**

`Bind(deviceIds)`：空集合直接返回空；`using var enumerator = new MMDeviceEnumerator()`；枚举所有活动 Render 端点；对每个端点枚举会话；对每个会话：
1. 读 `session.GetSessionIdentifier`；`SessionIdentifierParser.TryGetCaptureEndpointGuid` 失败则跳过（普通应用/服务会话）。
2. `enumerator.GetDevice(BuildCaptureEndpointId(guid))`；异常（如 0x80070490）→ 记日志并跳过。
3. 取 `cap.DeviceTopology.GetConnector(0).ConnectedToDeviceId`；用 `AudioDeviceMatcher.EndsWithDeviceId(connected, requestedId)` 找到匹配的请求设备；不匹配→跳过。
4. 取 `session.SimpleAudioVolume` 建 `CoreAudioSessionBinding(deviceId, session.GetSessionIdentifier, session, volume)`；加入结果。
5. 捕获 `CoreAudioException`/`COMException` 等 per-session 异常；不能因为一个坏会话中断整轮扫描。记录非致命日志。
6. `Bind` 返回的 binding 生命周期由调用方负责；`Dispose` 释放 `SimpleAudioVolume` 与 `AudioSessionControl`。不要释放仍在被 binding 使用的父对象。若发现 NAudio 包装器依赖父对象，则保持必要的父对象引用到 binding 释放（以真机探针为准）。

- [x] **Step 2: 写 AudioProbe 并运行真实映射**

`AudioProbe` 引用 Core；`--list` 打印 A2DP 设备（经 WinRT 枚举）、各活动 Render 端点/会话标识、解析到的捕获端点/拓扑匹配结果；`--set-volume <substr> <percent>` 找到名字含子串的 A2DP 设备，调用 `CoreAudioSessionSource.Bind(new[]{id})`，打印初始音量，设置目标百分比，等待 200ms 读回，恢复原值并读回；应用或读回失败返回非零。所有输出带设备名/会话 GUID，方便写进验证报告。

Run（红米已配对；无需打开 A2DP，当前系统可能已有回环会话）：

```powershell
pwsh -NoProfile -File scripts/build.ps1
pwsh -NoProfile -File scripts/test.ps1 -Filter parser
pwsh -NoProfile -File scripts/run-probe.ps1 --list
pwsh -NoProfile -File scripts/run-probe.ps1 --set-volume REDMI 25
```

Expected: `--list` 不崩溃，能看到 `AIN's REDMI K80 Pro` 及 6 个本机会话，其中非 A2DP 会话的取捕获端点失败被跳过；`--set-volume` 输出 `matched=1`、`1.000 -> 0.250 -> readback 0.250 -> restored 1.000`，退出码 0。

- [x] **Step 3: 提交**

```bash
git add src/BTAudioBridge.Core/Audio tools/AudioProbe BTAudioBridge.slnx
git commit -m "feat: add Core Audio loopback session source and hardware probe"
```

---

## Task 7: A2DP 接收服务移植与 `--open` 探针

**Files:**
- Create: `src/BTAudioBridge.Core/Logging/AppLog.cs`
- Create: `src/BTAudioBridge.Core/Devices/IAudioSinkService.cs`、`AudioSinkService.cs`、`BluetoothLink.cs`
- Create: `tests/BTAudioBridge.Tests/LoggingTests.cs`
- Modify: `tools/AudioProbe/Program.cs`（增加 `--open <substr> --seconds N`）、`tests/BTAudioBridge.Tests/Program.cs`

**Interfaces:**
- Produces: `AppLog.Initialize(string folder, int maxBytes = 2*1024*1024)`、`AppLog.Write(string)`、`AppLog.FilePath`；`IAudioSinkService`（`DeviceFound(string id,string name)`、`DeviceLost(string id)`、`ConnectionChanged(ConnectionStateChange)`、`EnumerationCompleted()`；`Start()`、`Refresh()`、`IsConnected(string)`、`IsOpened(string)`、`QueryLinkAsync(string)`、`ConnectAsync(string)`、`Disconnect(string, out string)`、`DisconnectAll()`）；`AudioSinkService : IAudioSinkService`；`BluetoothLink.QueryAsync`。
- Consumes: BTAudioSink 源码 `.research/BTAudioSink/BTAudioSink-main/Services/AudioSinkService.cs`、`BluetoothLink.cs`（保留 MIT 来源头）；`AudioPlaybackConnection`；`DeviceStatus`/`BluetoothLinkState`/`ConnectionStateChange`。

- [x] **Step 1: 写 AppLog 测试**

```csharp
t.Add("logging.writes-and-rotates", () =>
{
    using var dir = new TestTempDir();
    AppLog.Initialize(dir.Path, maxBytes: 256);
    AppLog.Write("hello");
    Assert.True(File.Exists(AppLog.FilePath));
    Assert.Contains("hello", File.ReadAllText(AppLog.FilePath));
    for (var i = 0; i < 20; i++) AppLog.Write("line " + i + " " + new string('x', 30));
    Assert.True(File.Exists(AppLog.FilePath + ".1"));
    Assert.True(new FileInfo(AppLog.FilePath).Length <= 512);
});
```

- [x] **Step 2: 移植并适配**

从 `.research/BTAudioSink/BTAudioSink-main/Services/` 复制 `AudioSinkService.cs`、`BluetoothLink.cs` 到 `src/BTAudioBridge.Core/Devices/`；文件头加“改编自 BTAudioSink（MIT，Copyright (c) 2026 HB）”说明。改动：
- 命名空间 `BTAudioBridge.Core.Devices`；`DeviceStatus`/`BluetoothLinkState` 用本项目 Models；删除 `Loc` 依赖，日志/失败原因改成中文直字符串，统一走 `AppLog.Write`（不记录音频内容）；移除未用的 `QueryDetailsAsync`/电量/编码/输出设备逻辑。
- `AudioSinkService` 实现 `IAudioSinkService`；事件 `ConnectionChanged` 改为 `Action<ConnectionStateChange>?`，所有触发处包装成 `new ConnectionStateChange(id, connected, status, detail)`；删除独立 `Log` 事件（内部继续 `AppLog.Write`）。
- 保持 BTAudioSink 的安全规则：不读已 Dispose 的 `State`；所有 `OpenAsync` 串行化；断开一台后联动恢复其他设备；`_gate` 保护 `_live`；安全释放。不要“简化”掉这些注释背后的行为。
- `BluetoothLink` 只保留 `QueryAsync`/`IsSameDevice`/ID 解析；移除 `Loc`、详情查询。
- `AppLog`：线程安全追加；初始化目录；`FilePath` 默认 `%APPDATA%\BTAudioBridge\app.log`；写入超 `maxBytes` 时把当前文件 `Move` 为 `.1`（覆盖旧 `.1`）再重建；异常吞掉不影响主流程。

- [x] **Step 3: 扩展 AudioProbe 并真机打开 A2DP**

`--open <substr> --seconds N`：`AppLog.Initialize` 到临时目录；创建 `AudioSinkService`；订阅事件打印；`Start()`；等 `EnumerationCompleted`（最多 5 秒）；按名字子串找设备 id；`ConnectAsync`；打印 `IsOpened`；等待 N 秒；`Disconnect`；打印结果；退出码 0/1。

Run（红米在旁；用户不必听音，只看连接状态）：

```powershell
pwsh -NoProfile -File scripts/build.ps1
pwsh -NoProfile -File scripts/run-probe.ps1 --open REDMI --seconds 5
```

Expected: 枚举到 1 台红米；`connect=True`；`IsOpened=True`；5 秒后断开成功；进程正常退出；日志无崩溃。若超时/失败：记录实际错误；不要绕过，先诊断手机解锁/蓝牙设置/适配器角色。

- [x] **Step 4: 跑测试**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter logging`
Expected: `logging.writes-and-rotates` PASS。

- [x] **Step 5: 提交**

```bash
git add src/BTAudioBridge.Core/Devices src/BTAudioBridge.Core/Logging tools/AudioProbe tests
git commit -m "feat: port multi-device A2DP sink service from BTAudioSink"
```

---

## Task 8: 设备行视图模型、自动连接协调器与测试

**Files:**
- Create: `src/BTAudioBridge.Core/Text/UiText.cs`
- Create: `src/BTAudioBridge.Core/Devices/DeviceRowViewModel.cs`、`AutoConnectOptions.cs`、`IUiDispatcher.cs`、`DeviceCoordinator.cs`
- Create: `tests/BTAudioBridge.Tests/Fakes/FakeAudioSinkService.cs`、`FakeDeviceVolumeService.cs`、`FakeSettingsStore.cs`、`DeviceCoordinatorTests.cs`、`DeviceRowViewModelTests.cs`
- Modify: `tests/BTAudioBridge.Tests/Program.cs`

**Interfaces:**
- Produces:
  - `IUiDispatcher { void Post(Action action); }`；`InlineDispatcher`（测试/无 UI 用，同步执行）。
  - `AutoConnectOptions`：`UnexpectedDisconnectDelay=2s`、`OpenedConfirmDelay=400ms`、`LinkedRetryDelays=[2s,4s,30s,60s,120s]`、`WakeRetryDelays=[15s,45s]`、`MaxWakeAttempts=3`、`NotLinkedPollInterval=10s`、`NotLinkedWakeInterval=5min`。
  - `DeviceRowViewModel : INotifyPropertyChanged`：`Id/Name/Status/Detail/AutoConnect/VolumePercent/IsVolumeWarning/StatusText/PrimaryActionText/IsConnected/IsBusy/CanReconnect/CanUsePrimaryAction`；构造 `(id, name, autoConnect, volumePercent)`；`ApplyStatus(DeviceStatus, string? detail=null)`、`SetVolumeWarning(bool)`、`SetVolumePercent(int)`（internal 或 public 均需 coordinator 可调用）、`SetAutoConnect(bool)`；无事件回调，UI 用单向绑定 + 代码后置事件调用 Coordinator。
  - `DeviceCoordinator : INotifyPropertyChanged, IDisposable`：构造 `(IAudioSinkService audio, IDeviceVolumeService volume, ISettingsStore settings, IUiDispatcher ui, AutoConnectOptions? options=null, Action<string>? log=null)`；`ObservableCollection<DeviceRowViewModel> Devices`、`bool CanDisconnectAll`、`int ConnectedCount`、`string ConnectedSummary`、`string TrayTooltip`、`bool HasDevices`；`Start()`、`RefreshDevices()`、`Task ConnectAsync(string id)`、`Task DisconnectAsync(string id)`、`Task DisconnectAllAsync()`、`Task ReconnectAsync(string id)`、`void SetAutoConnect(string id, bool enabled)`、`void SetVolume(string id, int percent)`、`Task ShutdownAsync()`。
- Consumes: `IAudioSinkService`（Task 7）、`IDeviceVolumeService`/`DeviceVolumeEvent`（Task 5）、`ISettingsStore`（Task 2）。

- [x] **Step 1: 写 ViewModel 测试**

```csharp
t.Add("viewmodel.status-and-actions", () =>
{
    var row = new DeviceRowViewModel("id", "Phone", autoConnect: true, volumePercent: 100);
    row.ApplyStatus(DeviceStatus.Connected);
    Assert.True(row.IsConnected);
    Assert.Equal("断开", row.PrimaryActionText);
    Assert.True(row.CanReconnect);
    row.ApplyStatus(DeviceStatus.Connecting);
    Assert.True(row.IsBusy);
    Assert.False(row.CanUsePrimaryAction);
    row.ApplyStatus(DeviceStatus.ManualDisconnected);
    Assert.Equal("连接", row.PrimaryActionText);
    Assert.Contains("不会自动重连", row.StatusText);
    Assert.False(row.IsConnected);
    row.SetVolumePercent(150);
    Assert.Equal(100, row.VolumePercent);
    row.SetVolumePercent(-5);
    Assert.Equal(0, row.VolumePercent);
});
```

- [x] **Step 2: 写 Coordinator 测试与假实现（先失败）**

假实现约定：`FakeAudioSinkService` 提供 `AddDevice(id,name,link)`、`CompleteEnumeration()`、`SetLink(id,state)`、`SetConnectResult(id, bool opened, bool block=false)`、`SimulateUnexpectedClose(id)`、`ConnectCalls`、`DisconnectCalls`、`IsOpened`；`FakeDeviceVolumeService` 记录 `Active`、`Desired`、可 `RaiseMapped(id, volume)`/`RaiseWarning(id)`；`FakeSettingsStore` 内存实现 + `SaveCount`。`TestHarness`（测试内部类）组装 FakeAudio/FakeVolume/FakeSettings/InlineDispatcher/Coordinator；`FastOptions` 定义毫秒级 `AutoConnectOptions`。测试选项用毫秒级（如 `LinkedRetryDelays=[20ms,20ms]`、`WakeRetryDelays=[10ms]`、`NotLinkedPollInterval=10ms`、`NotLinkedWakeInterval=50ms`、`UnexpectedDisconnectDelay=20ms`、`OpenedConfirmDelay=5ms`）。

必须覆盖：
1. `coordinator.auto-connects-on-enumeration`：自动开、枚举完成→连接；状态 Connected；`ConnectCalls=1`。
2. `coordinator.auto-off-not-connected`：settings 禁用该 id；枚举完成后等待，`ConnectCalls=0`，状态 Disconnected。
3. `coordinator.manual-disconnect-holds`：连接后 `DisconnectAsync`，状态 ManualDisconnected；等待 > 重试延迟，`ConnectCalls` 不增加；`ConnectAsync` 后 Connected，可重新自动。
4. `coordinator.unexpected-drop-reconnects`：Connected 后 `SimulateUnexpectedClose`；等待；`ConnectCalls` 增加且状态 Connected。
5. `coordinator.all-disconnect-stops-waiting-device`：auto 开、key 未链接/连接失败使设备处于等待；`DisconnectAllAsync` 后状态 ManualDisconnected、`CanDisconnectAll=false`；等待后 `ConnectCalls` 不再增加。
6. `coordinator.disconnect-all-during-inflight-auto-connect`：auto 尝试阻塞在 `ConnectAsync`；期间 `DisconnectAllAsync`；放行后自动连接完成，最终必须 ManualDisconnected 且 fake 收到断开；之后不自动重连。（Review Focus #1）
7. `coordinator.refresh-preserves-manual-hold`：手动断开后 fake `DeviceLost` 再 `DeviceFound`；行恢复为 ManualDisconnected、不自动连；音量/自动设置保留。
8. `coordinator.volume-and-warning`：`SetVolume("id", 30)` → settings 0.3、fake volume desired 0.3；连接后 fake `Active["id"]≈0.3`；`RaiseWarning` → `IsVolumeWarning=true`；`RaiseMapped` → false。
9. `coordinator.reconnect-action`：Connected 后 `ReconnectAsync`；fake 收到 Disconnect+Connect；最终 Connected；自动开关/音量不变。
10. `coordinator.auto-toggle`：auto 开、等待中 `SetAutoConnect(false)` → 取消、状态 Disconnected；`SetAutoConnect(true)` → 清 hold 并重新连接。
11. `coordinator.can-disconnect-all-rules`：空列表 false；auto 开等待中 true；全断后 false；auto 关且未连接 false；连接中（即使 auto 关）true；只有 auto 开的 Unsupported 设备时 false。
12. `coordinator.enumeration-not-complete-no-connect`：`Start` 后未 `CompleteEnumeration`，等待，`ConnectCalls=0`。
13. `coordinator.derived-summary`：无设备 `ConnectedSummary="未连接"`、`HasDevices=false`、`TrayTooltip="蓝牙声桥 · 后台运行中"`；一台连接后 `ConnectedSummary="已连接 1 台"`、`TrayTooltip="蓝牙声桥 · 已连接 1 台"`。
14. `coordinator.manual-hold-is-run-scoped`：同一 fake/settings 下新建第二个 Coordinator（模拟重启），`_manualDisconnects` 为空，自动连接恢复；验证手动断开没有被持久化。
15. `coordinator.two-devices-independent`：两台设备都自动连接；分别 `SetVolume` 后 fake volume 的活动集合/目标值各自正确；断开其中一台，另一台保持 Connected 且仍可调音量。

关键测试示例：

```csharp
t.Add("coordinator.manual-disconnect-holds", async () =>
{
    var h = TestHarness.Create(FastOptions); // 构造 fake audio/volume/settings/dispatcher/coordinator
    h.Audio.AddDevice("redmi", "Redmi", BluetoothLinkState.Linked);
    h.Coordinator.Start();
    h.Audio.CompleteEnumeration();
    await WaitUntilAsync(() => h.Coordinator.Devices.Single().Status == DeviceStatus.Connected);
    var row = h.Coordinator.Devices.Single();
    await h.Coordinator.DisconnectAsync("redmi");
    Assert.Equal(DeviceStatus.ManualDisconnected, row.Status);
    var calls = h.Audio.ConnectCalls;
    await Task.Delay(120);
    Assert.Equal(calls, h.Audio.ConnectCalls);
    await h.Coordinator.ConnectAsync("redmi");
    Assert.Equal(DeviceStatus.Connected, row.Status);
    await h.Coordinator.ShutdownAsync();
});
```

- [x] **Step 3: 运行确认失败**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter coordinator`
Expected: 编译失败。

- [x] **Step 4: 实现 ViewModel/UiText**

状态文案：Connected “已连接 · 独立音量”；Connecting “正在连接…”；Reconnecting “正在重新连接…”；BluetoothNotConnected “手机蓝牙未连接 · 正在尝试连接”；Waiting “等待手机…（后台自动重试）”；ManualDisconnected “已手动断开 · 本次运行不会自动重连”；Disconnected “未连接”；Unsupported “此设备不支持音频接收”；ConnectFailed/DisconnectFailed 使用 `Detail` 或默认“连接失败”/“断开失败”。`StatusText = Detail ?? default`。按钮：Connected/DisconnectFailed→“断开”；Connecting/Reconnecting→“连接中…”；ConnectFailed→“重试”；Unsupported→“不可用”；其余→“连接”。`IsConnected = Status is Connected or DisconnectFailed`；`IsBusy = Connecting or Reconnecting`；`CanReconnect = IsConnected`；`CanUsePrimaryAction = !IsBusy && Status != Unsupported`。`ApplyStatus` 清/设 Detail 并通知所有派生属性；`SetVolumePercent` clamp 0..100 并通知；`SetAutoConnect` 通知。所有属性变更在 UI 线程（由 Coordinator 保证）。

- [x] **Step 5: 实现 Coordinator**

必须按以下行为实现（具体锁/门用 `SemaphoreSlim` per device，避免自动流程和手动操作同时打一台设备）：
- 事件（DeviceFound/Lost/ConnectionChanged/EnumerationCompleted/Volume.Changed）全部经 `_ui.Post` 进入；命令方法在 UI 线程调用；`Start` 订阅并 `_audio.Start()`、`_volume.Start()`。
- 自动资格：`_enumerationDone && !_shuttingDown && row.AutoConnect && !_manualDisconnects.Contains(id) && !row.IsConnected`。`EnumerationCompleted` 和 `DeviceFound` 在条件满足时 `EnsureAutoLoop(row)`；每设备最多一条循环，用 CTS 取消。
- 自动循环：每轮先检查资格；`QueryLinkAsync`；NotLinked 时 `BluetoothNotConnected`，最多 `MaxWakeAttempts` 次唤醒（间隔 `WakeRetryDelays`），之后按 `NotLinkedPollInterval` 轮询，链路变 Linked 重置次数，每 `NotLinkedWakeInterval` 允许再唤醒；Linked/Unknown 时按 `LinkedRetryDelays`（取尽后重复最后一项）重试；每次 `ConnectAsync` 前设 Connecting；等待 `OpenedConfirmDelay` 后以 `IsOpened` 判定；成功设 Connected 并更新活动音量；失败设 Waiting（NotLinked 可设 BluetoothNotConnected）后按策略等待；任何时刻资格不满足立即返回。
- 手动 `ConnectAsync`：清 hold、取消该设备自动循环、经 per-device 门串行；若已连接直接返回；设 Connecting，调 `_audio.ConnectAsync`，确认 `IsOpened`；成功设 Connected；收到 `Unsupported` 事件或结果为不支持时设 Unsupported（不得再被 ConnectFailed 覆盖，也不再自动重试）；失败设 ConnectFailed，Detail 优先用 `ConnectionStateChange.Detail`（超时/被拒绝/未知错误/异常原因）；若 auto 开则重新 EnsureAutoLoop；期间若 hold 被重新设置（全部断开），完成后断开并保持 ManualDisconnected。
- `DisconnectAsync`：先加 hold、取消自动循环；经门；若连接已开，调 `_audio.Disconnect`；成功/本来未开→ManualDisconnected；失败且仍连接→DisconnectFailed + Detail；保持 hold；更新活动音量。`DisconnectAllAsync`：先对除 Unsupported 外的所有行加 hold/取消循环（Unsupported 行保持 Unsupported，不动其开关）；对已连接/连接中的行逐一走断开；对未连接行直接 ManualDisconnected；全部完成后 `CanDisconnectAll=false`。
- `ReconnectAsync`：清 hold、取消自动循环、Reconnecting；经门做 `Disconnect`（忽略结果/不存在）→ `ConnectAsync`→确认，成功 Connected，失败 ConnectFailed；auto 开则 EnsureAutoLoop；auto 开关/音量不变。
- `ConnectionChanged`：`Opened` 且存在 hold→忽略（由 Connect 流程/断开流程处理）；否则 Connected + 更新活动音量；`Status == Unsupported`→设 Unsupported、取消自动循环、更新派生属性（真机服务在 `TryCreateFromId` 返回 null 时发此事件；测试 fake 也可发）；`Closed` 仅在原状态为 Connected/DisconnectFailed 且无 hold 时视为意外掉线：设 Disconnected、更新活动音量、按 `UnexpectedDisconnectDelay` 延迟后 EnsureAutoLoop；其他状态不覆盖（Manual/Connecting/Reconnecting 由命令方法负责）。ConnectFailed 的 `Detail` 使用事件里的原因，供 UI 显示。
- `SetAutoConnect`：保存 settings；enabled=false 取消循环（连接保持；未连接则 Disconnected；hold 不清）；enabled=true 清 hold、未连接则 EnsureAutoLoop。`SetVolume`：clamp、写 settings、更新 VM、保存；若已连接则 `_volume.SetDesiredVolume(id, percent/100f)`。活动音量集：所有 `IsConnected` 行映射 `id→VolumePercent/100f`，在连接/断开/设备移除后 `SetActiveDevices`；`Volume.Changed` 的 `Warning`→VM `IsVolumeWarning=true`，`Mapped`→false 并记录日志；`Unmapped` 不置警告。
- 派生属性：订阅每行 PropertyChanged；`CanDisconnectAll` 为“任一 Connected/Connecting/Reconnecting，或任一 AutoConnect 且 Status 不是 ManualDisconnected 也不是 Unsupported”；`ConnectedCount` 统计 IsConnected；`ConnectedSummary` “已连接 N 台”/“未连接”；`TrayTooltip` “蓝牙声桥 · 已连接 N 台”/“蓝牙声桥 · 后台运行中”；`HasDevices`；全部变化时 RaisePropertyChanged。`ShutdownAsync`：置 `_shuttingDown`、取消所有循环、断开所有连接、等待循环退出（尽力）、清活动音量；`Dispose` 取消/释放 CTS 并退订；不负责释放 audio/volume（App 负责）。
- 手动断开后“重启恢复自动”由新进程/新建 Coordinator 时 `_manualDisconnects` 为空自然实现；设置里的自动禁用列表保留。

- [x] **Step 6: 运行确认通过**

Run: `pwsh -NoProfile -File scripts/test.ps1 -Filter viewmodel`；`pwsh -NoProfile -File scripts/test.ps1 -Filter coordinator`
Expected: 所有 viewmodel/coordinator 测试 PASS；重点检查竞态测试不超时/flaky。若偶发失败，修 Coordinator 而不是放宽断言。

- [x] **Step 7: 提交**

```bash
git add src/BTAudioBridge.Core/Devices src/BTAudioBridge.Core/Text tests
git commit -m "feat: add device row view model and auto-connect coordinator"
```

---

## Task 9: App 外壳、托盘、单实例、启动参数与图标

**Files:**
- Create: `src/BTAudioBridge/BTAudioBridge.csproj`、`App.xaml`、`App.xaml.cs`、`MainWindow.xaml`、`MainWindow.xaml.cs`（占位窗口）
- Create: `src/BTAudioBridge/Services/TrayIcon.cs`、`WpfDispatcher.cs`、`app.manifest`
- Create: `tools/make_icon.py`、`src/BTAudioBridge/Assets/app.ico`
- Modify: `BTAudioBridge.slnx`；`tools/AudioProbe` 不改
- Create: `scripts/smoke.ps1`（可选，但建议）用于启动/退出/单实例检查

**Interfaces:**
- Produces: `App` 启动参数 `--minimized`/`--exit`；`TrayIcon(icon, callbacks)`；`WpfDispatcher(Dispatcher)` 实现 `IUiDispatcher`；`MainWindow(DeviceCoordinator, bool startWithWindows, Action<bool> onStartupToggleRequested)`（占位窗，Task 10 替换视觉）；`App.ShowSettings()` 供托盘调用。
- Consumes: Core 全部；`StartupManager`；`JsonSettingsStore`；`DeviceCoordinator`；`AppLog`；`AudioSinkService`；`DeviceVolumeService`；`CoreAudioSessionSource`。

- [x] **Step 1: 生成图标与 App 工程**

`tools/make_icon.py`：用 Pillow 画 256×256 圆角蓝底 + 白色手机/声波图形，保存多尺寸 `Assets/app.ico`（16/20/24/32/40/48/64/128/256），同时可导出 256 PNG 供 README；使用可用 Python/Pillow（若没有 Pillow，安装/改用 System.Drawing 生成，不阻塞）。App csproj：`WinExe`、`net10.0-windows10.0.19041.0`、`UseWPF=true`、`UseWindowsForms=true`、`ImplicitUsings=disable`、`Nullable=enable`、`ApplicationIcon=Assets\app.ico`、`ApplicationManifest=app.manifest`、`Version=1.0.0`、`ProjectReference` Core、`Content Include="Assets\app.ico" CopyToOutputDirectory="PreserveNewest"`。`app.manifest` 声明 PerMonitorV2、Windows 10/11 兼容、`asInvoker`（不请求管理员）。将 App 加入 `BTAudioBridge.slnx`。

- [x] **Step 2: 托盘与单实例基础设施**

`TrayIcon` 封装 WinForms `NotifyIcon`：
- 构造：icon、回调 `onOpen`、`onDisconnectAll`、`onStartupChanged(bool)`、`onOpenLog`、`onExit`；右键菜单项“打开设置（默认）”“全部断开”“开机自启（复选）”“打开日志”“退出”；左键单击 `onOpen`；`Update(bool canDisconnectAll, bool startWithWindows, string tooltip)` 同步菜单 Enabled/Checked 与 Tooltip；`Dispose` 移除图标。
- `WpfDispatcher`：构造接收 `System.Windows.Threading.Dispatcher`；`Post(Action)` 用 `BeginInvoke`；若已 shutdown 忽略。
- 单实例：`App.OnStartup` 先处理 `--exit`（发 `Local\BTAudioBridge.ExitRequest` 事件，等 Mutex 最多 10 秒后按结果退出，不创建 UI）；再创建 Mutex `Local\BTAudioBridge.SingleInstance`；非首个实例：若参数含 `--minimized` 直接退出，否则发 `Local\BTAudioBridge.ShowWindow` 后退出。首个实例创建事件句柄，起后台线程同时等待 Show/Exit 事件；Show 到 UI 线程 `ShowSettings()`；Exit 到 UI 线程 `ExitApp()`。事件名/互斥体名集中常量。

- [x] **Step 3: App 启动/退出编排**

`App.OnStartup`：
1. 处理 `--exit`/单实例（如上）。
2. `AppLog.Initialize(%APPDATA%\BTAudioBridge)`；读 settings（`new JsonSettingsStore(%APPDATA%\BTAudioBridge, AppLog.Write)`）；创建 `StartupManager(new RegistryStore(AppLog.Write), "\"<Environment.ProcessPath>\" --minimized")`；`var effective = startup.Reconcile(settings.Current.StartWithWindows)`；若 effective != settings.Current.StartWithWindows，则写回并保存；记录实际自启状态。
3. 创建 `AudioSinkService`、`DeviceVolumeService(new CoreAudioSessionSource(AppLog.Write))`、`DeviceCoordinator(..., new WpfDispatcher(Dispatcher), log: AppLog.Write)`；创建 MainWindow（占位）并隐藏（初始不 Show）；创建 TrayIcon；订阅 coordinator.PropertyChanged 更新托盘；`coordinator.Start()`。
4. `--minimized` 不显示窗口；否则 `ShowSettings()`。窗口图标/标题；任务栏仅在显示时出现。
5. 退出：`ExitApp()` 置 `_exiting=true`，`await coordinator.ShutdownAsync()`，`tray.Dispose()`，`window.AllowClose()`/Close，`settings.Save()`，`AppLog.Write`，释放 mutex/事件，`Shutdown()`。`OnExit` 兜底释放。`--exit` 助手等待 Mutex 释放（参考 BTAudioSink 的 `RequestRunningInstanceExit`；不启用 Mica 相关逻辑）。
6. 窗口关闭/最小化：`MainWindow` 的 `Closing` 在未允许关闭时 `e.Cancel=true` 并隐藏；`StateChanged` 为 Minimized 时隐藏到托盘（`ShowInTaskbar=false`）；`ShowSettings()` 时 `ShowInTaskbar=true`、Show、WindowState=Normal、Activate。
7. 开机自启 UI：App 持有实际状态；`SetStartupEnabled(bool)` 调 `startup.SetEnabled(enabled)`，再处理返回/实际状态，保存 settings，更新托盘与窗口；若写入失败，回读 `IsEnabled` 并让 UI 显示实际值。`OpenLog()` 用默认程序打开 `AppLog.FilePath`；`OpenBluetoothSettings()` 启动 `ms-settings:bluetooth`。
8. 崩溃与关机处理：挂 `DispatcherUnhandledException` 与 `AppDomain.CurrentDomain.UnhandledException`，写 `AppLog` 并尽量弹一条最小提示/保持托盘可恢复，不让进程无声消失；订阅 `Microsoft.Win32.SystemEvents.SessionEnding`，关机/注销时走清理（至少取消自动连接、保存设置），不阻塞系统关机。无管理员权限、不写 HKLM。

- [x] **Step 4: 构建、运行与生命周期验证**

Run:
```powershell
pwsh -NoProfile -File scripts/build.ps1
# 启动到托盘（不弹窗），再检查进程、单实例与退出：
$exe = "src\BTAudioBridge\bin\Release\net10.0-windows10.0.19041.0\BTAudioBridge.exe" # 以实际输出路径为准
Start-Process $exe --minimized
# 等 2 秒；确认进程存在、托盘图标出现（目视）
Start-Process $exe --minimized   # 第二个 --minimized 应快速退出
& $exe --exit                    # 第一个实例应退出、进程消失
# 检查日志存在：%APPDATA%\BTAudioBridge\app.log
```

Expected: 启动不弹窗；第二个 `--minimized` 不弹窗且很快退出；`--exit` 后进程退出；日志写入；无未处理异常。启动/退出/单实例还可写入 `scripts/smoke.ps1` 自动化。

- [x] **Step 5: 提交**

```bash
git add src/BTAudioBridge BTAudioBridge.slnx tools/make_icon.py scripts/smoke.ps1
git commit -m "feat: add tray app shell, single instance and startup lifecycle"
```

---

## Task 10: 设置窗口 UI、主题与交互

**Files:**
- Modify: `src/BTAudioBridge/MainWindow.xaml`、`MainWindow.xaml.cs`
- Create: `src/BTAudioBridge/Theme/Light.xaml`、`Dark.xaml`、`Controls.xaml`、`Services/ThemeManager.cs`
- Modify: `src/BTAudioBridge/App.xaml`、`App.xaml.cs`（合并主题、订阅系统主题变化）
- Create: `src/BTAudioBridge/Converters/`（仅当需要 `BoolToVisibility`、状态颜色等时；可用内置转换器/DataTrigger）

**Interfaces:**
- Consumes: `DeviceCoordinator`、`DeviceRowViewModel`、`CanDisconnectAll`、`Devices`、`ConnectedSummary`、`TrayTooltip` 等绑定；App 的 `SetStartupEnabled`/`ShowSettings`。
- Produces: 设计文档 §7.3 的窗口；行内按钮/开关/滑块的事件处理调用 Coordinator；关闭/最小化到托盘；`MainWindow` 不再有占位内容。

- [x] **Step 1: 实现主题资源与切换**

`Light.xaml`/`Dark.xaml` 定义 `BackgroundBrush`、`CardBrush`、`TextBrush`、`MutedTextBrush`、`AccentBrush`、`BorderBrush`、`DangerBrush`、`SuccessBrush`、`WarningBrush`、`SliderTrackBrush` 等；`Controls.xaml` 定义 Card、PrimaryButton、SecondaryButton、IconButton、Switch（ToggleButton）、Slider、LinkButton 样式。`App.xaml` 合并 `Controls.xaml` 与当前主题字典；`ThemeManager` 读 `HKCU\...\Themes\Personalize\AppsUseLightTheme`，在 `SystemEvents.UserPreferenceChanged` 时切换字典；App 启动时初始化并在退出时退订；默认浅色。不要在 Core 中引用 WPF 类型。

- [x] **Step 2: 写 MainWindow 布局与绑定**

窗口约 600×560，标准标题栏，居中，`ResizeMode=CanMinimize`（不可调整大小但保留标题栏最小化按钮；设备多时列表内滚动）；`Icon` 用 exe 图标。结构：
- 头部：标题“蓝牙声桥”、副标题“手机声音，电脑播放”、`ConnectedSummary`、刷新按钮（`Click=OnRefreshClick`）。
- 设备列表：`ItemsControl ItemsSource="{Binding Devices}"`，`ScrollViewer`；`DataTemplate` 卡片：
  - 状态点 + 设备名（`Name`，过长省略 + Tooltip 全名）；状态文本（`StatusText`）。
  - `ToggleButton` 自动连接：`IsChecked="{Binding AutoConnect, Mode=OneWay}"`，`Click=OnAutoConnectClick`，自定义 Switch 样式；旁边小字“自动连接”。
  - `Button` 主操作：`Content="{Binding PrimaryActionText}"`、`IsEnabled="{Binding CanUsePrimaryAction}"`、`Click=OnPrimaryActionClick`。
  - `Button` 重连 `↻`：`Visibility="{Binding CanReconnect, Converter={StaticResource BoolToVisibility}}"`、Tooltip“重新连接（没声音时试试）”、`Click=OnReconnectClick`。
  - 音量行：喇叭图标（可用矢量 Path/文本符号）、`Slider Minimum=0 Maximum=100 Value="{Binding VolumePercent, Mode=OneWay}" ValueChanged=OnVolumeChanged`、百分比文本 `VolumePercent` + `%`；滑块始终可用（断线也可预设）；`TextBlock` 小字“音量暂未生效，正在重试”绑定 `IsVolumeWarning`（`BoolToVisibility`）。
  - 空状态：`Devices.Count==0` 时显示“还没有已配对的手机或平板”、说明配对提示、按钮“打开蓝牙设置”（`OnOpenBluetoothSettingsClick`）；列表用 DataTrigger/转换器切换可见性。
- 页脚：`ToggleButton` 开机自启（`Click=OnStartupClick`；`IsChecked` 由代码后置 `SetStartupState` 同步）；“全部断开”按钮 `IsEnabled="{Binding CanDisconnectAll}"`、`Click=OnDisconnectAllClick`；“打开蓝牙设置”；小字“关闭窗口后仍在托盘运行”。
- 背景/卡片/文字/按钮颜色走 DynamicResource；明暗切换即时生效。

- [x] **Step 3: 实现代码后置事件**

- `OnPrimaryActionClick`：取 `Button.DataContext as DeviceRowViewModel`；`IsConnected` → `DisconnectAsync(id)`，否则 `ConnectAsync(id)`；异步方法用 `async void` 仅限事件入口，内部 `try/catch` 写 `AppLog`，不抛到 UI。
- `OnReconnectClick` → `ReconnectAsync`；`OnAutoConnectClick`：读取当前行 `AutoConnect`，调用 `SetAutoConnect(id, !row.AutoConnect)`（不要直接依赖控件 IsChecked 的中间态）；`OnVolumeChanged`：取 slider 的 DataContext；若 `Math.Abs(slider.Value - row.VolumePercent) > 0.5` 则 `SetVolume(id, (int)Math.Round(slider.Value))`，避免绑定回写循环；`OnRefreshClick` → `RefreshDevices()`；`OnDisconnectAllClick` → `DisconnectAllAsync()`；`OnOpenBluetoothSettingsClick` → 启动 `ms-settings:bluetooth`。
- `OnStartupClick`：读取控件的新状态，调用构造传入的 `onStartupToggleRequested`；App 调用 `SetStartupState` 回写真实状态。
- `Closing`：非 `AllowClose` 时 `e.Cancel=true; HideToTray()`；`StateChanged` 最小化时 `HideToTray()`；`ShowFromTray()` 恢复 `ShowInTaskbar=true`、Show、Normal、Activate。
- `StartupToggle` 的初始状态由 App 在窗口构造后调用 `SetStartupState`；订阅 App 的启动状态变化同步。

- [x] **Step 4: 构建、截图与视觉检查**

Run: `pwsh -NoProfile -File scripts/build.ps1`；启动 App 不传 `--minimized`；确认红米自动连接后截图窗口（可用系统截图工具或 PowerShell `System.Drawing` 截屏）。检查：
- 已连接行：绿色点、设备名、状态、开关、↻、断开、音量滑块/百分比。
- 断开状态（可先关自动并断开）：按钮“连接”、状态正确、滑块可拖。
- 空状态可通过临时把设置/设备移除模拟或代码审查确认；若有困难记录未截图项。
- 关闭按钮隐藏窗口、任务栏消失；托盘左键恢复；明暗主题切换（在 Windows 设置切换浅色/深色）后窗口颜色更新。
- 键盘 Tab 顺序、滑块键盘可调、Tooltip 存在。
将截图保存到 `docs/superpowers/verification/`（或 README 引用；不要提交机器私有路径）。

- [x] **Step 5: 提交**

```bash
git add src/BTAudioBridge
git commit -m "feat: build settings window with per-device volume and auto-connect controls"
```

---

## Task 11: 打包、安装/卸载脚本与文档

**Files:**
- Create: `scripts/publish.ps1`、`scripts/install.ps1`、`scripts/uninstall.ps1`、`Install.cmd`、`Uninstall.cmd`
- Create: `README.md`、`LICENSE`、`THIRD_PARTY_NOTICES.md`
- Create: `docs/superpowers/verification/`（截图/报告目录，最终内容在 Task 12 完善）

**Interfaces:**
- `publish.ps1`：构建 Release → `dotnet publish src/BTAudioBridge -c Release -r win-x64 --self-contained true -o dist/BTAudioBridge` → 复制 `Install.cmd`/`Uninstall.cmd`/`scripts/install.ps1`/`scripts/uninstall.ps1` 到发布包根 → 生成 `dist/BTAudioBridge-1.0.0-win-x64.zip`。
- `install.ps1`：源为脚本上级的 `BTAudioBridge` 目录；先对运行中的安装发 `--exit` 并等待退出；复制到 `%LOCALAPPDATA%\Programs\BTAudioBridge`；把 `Uninstall.cmd`/卸载脚本放入安装目录（如需要）；用 `WScript.Shell` 创建开始菜单 `蓝牙声桥.lnk` 和桌面快捷方式；启动安装后的 exe（不带 `--minimized`）；不清除用户设置；失败给出明确错误并非零退出。
- `uninstall.ps1`：向安装目录 exe 发 `--exit` 并等待；删除 HKCU Run 值 `BTAudioBridge` 与 StartupApproved\Run 值；删除开始菜单/桌面快捷方式；删除 `%LOCALAPPDATA%\Programs\BTAudioBridge`；默认保留 `%APPDATA%\BTAudioBridge`（`-PurgeData` 才删）；提示结果。
- `Install.cmd`/`Uninstall.cmd`：`powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\install.ps1"`（相对路径按发布包结构；安装后的卸载脚本路径适配）。
- `README.md`：简介、系统要求、安装、使用、行为规则、设置/日志位置、已知限制（已连接但无声→↻；手机音量键/绝对音量；需先配对、手机解锁；输出跟随默认；未签名 SmartScreen；多设备真机范围）、从源码构建（.NET 10 SDK；本地 `.tools` 说明）、测试、许可/致谢。
- `LICENSE`：MIT（项目）。`THIRD_PARTY_NOTICES.md`：BTAudioSink（MIT，Copyright (c) 2026 HB）、AudioPlaybackConnector2（MIT，取其 LICENSE 版权行）、NAudio（MIT，Copyright Mark Heath）及各自许可文本；说明只复用/改编了哪些部分。

- [x] **Step 1: 写发布与安装脚本**

按接口实现；`publish.ps1` 校验自包含产物包含 `BTAudioBridge.exe`、`Assets/app.ico`、NAudio dll、运行时；生成 zip 并列出条目。安装脚本用 `-LiteralPath`/引号处理中文路径与空格。卸载脚本不删除用户设置（除非 `-PurgeData`）。

- [x] **Step 2: 写 README/许可**

README 的命令、路径与实际产物一致；不要写未验证的“已支持”声称；真机验证结果在 Task 12 完成后补入；已知限制与设计一致。THIRD_PARTY_NOTICES 完整可读。

- [x] **Step 3: 验证打包与安装/卸载**

```powershell
pwsh -NoProfile -File scripts/publish.ps1
Get-ChildItem dist
# 安装并检查：
powershell -NoProfile -ExecutionPolicy Bypass -File dist\scripts\install.ps1
# 检查：%LOCALAPPDATA%\Programs\BTAudioBridge\BTAudioBridge.exe 存在；开始菜单快捷方式；进程运行；注册表 Run 值。
# 卸载（先确保应用在跑；卸载脚本应能自行退出）：
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\BTAudioBridge\scripts\uninstall.ps1"
# 检查：进程退出；Run/StartupApproved 清除；安装目录删除；%APPDATA%\BTAudioBridge 保留。
# 重新安装用于后续真机验证：
powershell -NoProfile -ExecutionPolicy Bypass -File dist\scripts\install.ps1
```

Expected: 每一步退出码 0；zip 包含完整发布物；安装后应用运行、卸载后清理干净且设置保留；重复安装可用。真实桌面/开始菜单图标目视检查。

- [x] **Step 4: 提交**

```bash
git add scripts Install.cmd Uninstall.cmd README.md LICENSE THIRD_PARTY_NOTICES.md
git commit -m "feat: add packaging, install/uninstall scripts and project docs"
```

---

## Task 12: 真机验证、修复与验证报告

**Files:**
- Create/Modify: `docs/superpowers/verification/2026-12-15-bt-audio-bridge-verification.md`（必须）
- Modify: 产品代码/脚本（仅修复真机发现的问题时）
- Modify: `README.md`（补验证结论/已知限制）
- Save: 设置窗口截图（`docs/superpowers/verification/`）

**Interfaces:**
- Consumes: 全部产物；用户配合（让红米/小米 13 在旁、播放音频、确认听感；在 Windows 配对小米 13；重启一次 Windows）。
- Produces: 真实安装与验证记录、已知限制、最终可交付状态。

- [x] **Step 1: 双设备配对准备（需用户参与）**

确认红米仍配对；用户实际提供 **OPPO Reno3 5G（ColorOS 12.1）** 替代原计划的小米 13（20:25 在 Windows 配对成功），并在两台手机上确认允许媒体音频。

- [x] **Step 2: 红米单设备验证**

安装最新包并启动；按 spec §9.3 执行：
1. 托盘/窗口/关闭到托盘/`--minimized`/单实例。
2. 自动连接红米；让用户播放声音，确认电脑默认输出可听；记录状态和日志。
3. 滑块 30%/80%：用户确认响度变化；日志读回与预期一致；电脑总音量/其他应用不变；断开重连/重启程序音量保持。
4. 手动断开→等 30 秒不自动连回→手动连接恢复。
5. 自动连接开关关→断开→等待/重启不连→开→恢复。
6. 全部断开（含等待中的设备）→不自动连回→重启程序自动恢复。
7. 关闭窗口仍在托盘；托盘退出；重新启动；`--minimized` 不弹窗；再次启动单实例。
8. 手机音量键：按手机音量键，记录电脑总音量/该设备音量/听感变化，写入已知限制。
9. 已连接但无声：若复现，记录并验证 `↻` 能否恢复；若未复现，记录“未复现”。
10. 默认输出切换（如有耳机/扬声器）：切换后音频仍可听、音量仍可调；记录。
每项记录命令/操作、预期、实际、证据（日志片段/截图/用户确认）。

- [x] **Step 3: 双设备验证（小米 13 → 实际 OPPO Reno3 5G）**

连接红米 + OPPO Reno3 5G 两台；日志确认两条回环会话分别映射；用户确认独立音量互不影响、稳定同时播放 60 秒清晰、全部断开与重启程序后两台自动恢复。断开一台时 Windows 级联会关闭另一台（另一台手机暂停，重连后需手动续播）；按“如实记录限制”处理，并在验证报告/README 记录（见验证报告 §3.4 与已知限制 15 / 报告限制 12）。

- [x] **Step 4: 真实重启验证**

在应用运行/自动连接状态下重启 Windows（用户同意）；登录后确认：托盘自动出现、无窗口弹出、开机自启项已运行、红米/OPPO 自动连接恢复（可能需要手机解锁；记录）。验证 `Get-ItemProperty HKCU:\...\Run` 与 StartupApproved 状态。若重启后需要登录动作或手机确认，记录实际体验。

- [x] **Step 5: 问题修复与回归**

任何失败：先用 `systematic-debugging` 思路定位（日志/实际状态/最小复现），修复后重跑对应自动化测试和受影响真机项；不掩盖失败。修复需提交并记录。全量运行 `pwsh -NoProfile -File scripts/test.ps1`；重新构建/安装最终版本。

- [x] **Step 6: 写验证报告并提交**

报告包含：环境（Windows/蓝牙/手机版本）、构建/测试命令与结果、逐项验收表（pass/fail/limitation）、关键日志/截图、多设备结果、重启结果、手机音量键结果、已知限制、未验证项、最终安装路径/zip/提交号。README 补最终结论与已知限制。提交：

```bash
git add docs/superpowers/verification README.md <修复文件>
git commit -m "docs: record real-device verification and final limits"
```

---

## Execution Handoff

实施完成后应满足：`scripts/test.ps1` 全绿；`scripts/publish.ps1` 产出可运行 zip；真实安装并完成红米单设备、小米 13 双设备、真实重启验证；验证报告与 README 如实记录已知限制（无声→↻、手机音量键/绝对音量、未签名等）。

执行方式：本计划任务间接口耦合较多（Core 服务 → Coordinator → UI），建议 **Subagent-driven**：每个任务由新 subagent 实现、独立 reviewer 检查后再进入下一任务，最后做整分支 review；也可由本会话按 **Native** 方式逐任务实现。执行前需人类确认本计划与执行方式。

无论是哪种执行方式，进入 Task 12 真机验证前都必须按 `requesting-code-review` 做一次整分支 review（重点：Coordinator 竞态、COM/线程生命周期、安装/卸载与自启注册表），修复发现的问题并重跑自动化测试；真机验证的修复要单独提交。
