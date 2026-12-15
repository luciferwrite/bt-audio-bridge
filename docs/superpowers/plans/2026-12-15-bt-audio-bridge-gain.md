# 蓝牙声桥逐设备增益（dB）Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use subagent-driven-development (recommended) or executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 给每台 A2DP 设备增加 0–24 dB 的手动增益（直接设置 A2DP 接收端点 dB），保留现有 0–100% 回环音量滑块，并持久化、在真机验证。

**Architecture:** 复用现有每设备回环绑定：`CoreAudioSessionBinding` 额外持有该设备的 A2DP 捕获端点 `MMDevice`，通过 `AudioEndpointVolume.MasterVolumeLevel` 写入增益 dB；`DeviceVolumeService` 在同一轮扫描中同时应用会话音量与端点增益；协调器/视图模型/设置窗口增加每设备 `GainDb` 与手动输入。默认 0 dB 时行为与原版一致，不改系统主音量。

**Tech Stack:** .NET 10 / C# / WPF / NAudio 3.3.0（Core Audio API）/ 自研测试运行器（无 xUnit）/ PowerShell 5.1 脚本 / UIA。

**Spec:** `docs/superpowers/specs/2026-12-15-bt-audio-bridge-gain-design.md`

## Global Constraints

- 增益范围 **0.0–24.0 dB**，默认 **0.0**，按 **0.5 dB** 步进取整；保留现有 0–100% 音量滑块，语义不变。
- 不改 Windows 系统主音量、其他应用或手机媒体音量；不改绝对音量/注册表；不新增 NuGet 包。
- 不破坏旧 `settings.json`（无 `gains` 时按 0 dB）；`schemaVersion` 保持 1。
- `Core` 不引用 WPF；UI 代码后置沿用 OneWay 绑定 + 调用协调器；异常写 `AppLog`；仅事件入口可 `async void`。
- 构建/测试：`powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/build.ps1` / `scripts/test.ps1 [-Filter x]`；现有 **67 测试全绿**为回归基线；smoke 保持 **23/0/2**。
- 提交：每个任务一个 `feat:`/`fix:` 提交；只改本任务范围；不提交 `dist/`、`.tools/`、`.superpowers/`。
- 版本目标 **1.1.0**；最终发布包 `BTAudioBridge-1.1.0-win-x64.zip`，GitHub main + tag `v1.1.0`。
- 不伪造真机结果；增益听感/无破音必须由用户确认；自动化只证明状态/读回。

## Review Focus

1. 输入 `7.3`、`+8`、`8,5`、`24.5`、`-1`、空、`abc`、`NaN` 时：必须得到规范化值（0.5 步进、0–24）或回退当前值，且不会抛异常、不会写入非法 dB。
2. 两台设备（红米/OPPO）同时连接、增益不同：每台端点增益独立；改一台不得改另一台；断开/重连后各自恢复；全部断开/退出不得让另一台增益被覆盖。
3. 映射失败/端点暂不可用：增益与音量都不应假装生效；警告文本出现；端点恢复后自动重试并应用；写失败不得崩溃/卡死。
4. 端点增益写入后手机音量键/绝对音量变化：端点增益保持不变（实测），系统主音量可变；增益不应被音量服务轮询覆盖或反复写入。
5. 升级/旧设置/默认 0 dB：旧 `settings.json`（无 gains）加载成功；0 dB + 滑块 100% 的听感/读回与原版一致；手动输入 0 能恢复；重启程序后保存的增益重新应用。

---

### Task G1: 增益范围/设置 + 音频端点增益路径（Core）

**Files:**
- Create: `src/BTAudioBridge.Core/Audio/AudioGain.cs`
- Modify: `src/BTAudioBridge.Core/Settings/AppSettings.cs`（`Gains`、`GetGain`/`SetGain`、`Normalize`）
- Modify: `src/BTAudioBridge.Core/Audio/IAudioSessionSource.cs`（`IAudioSessionBinding.CaptureEndpointId` / `GainDb`；若需要 `IAudioSessionBinding` 构造/所有权注释）
- Modify: `src/BTAudioBridge.Core/Audio/CoreAudioSessionBinding.cs`（拥有 capture endpoint + `GainDb`）
- Modify: `src/BTAudioBridge.Core/Audio/CoreAudioSessionSource.cs`（创建绑定时移交 capture endpoint 所有权）
- Modify: `src/BTAudioBridge.Core/Audio/DeviceVolumeEvent.cs`（`AppliedGainDb`）
- Modify: `src/BTAudioBridge.Core/Audio/DeviceVolumeService.cs`（active targets = volume + gain；`SetDesiredGain`；应用/读回/跳过条件；警告 Detail）
- Modify: `tests/BTAudioBridge.Tests/SettingsTests.cs`、`DeviceVolumeServiceTests.cs`、`tests/BTAudioBridge.Tests/Fakes/FakeAudioSessionSource.cs`（或对应 fake 文件）
- Test: `tests/BTAudioBridge.Tests/SettingsTests.cs`、`DeviceVolumeServiceTests.cs`（新增用例）

**Interfaces:**
- `AudioGain`: `public const double MinDb = 0; public const double MaxDb = 24; public const double StepDb = 0.5; public static double Normalize(double db)`（NaN/Inf→0；clamp；round 0.5 away-from-zero；返回 0..24）；`public static string Format(double db)`（`"0.0"`，InvariantCulture）。
- `AppSettings`: `Dictionary<string, double> Gains { get; set; } = new();`；`double GetGain(string deviceId)`（缺失 0）；`void SetGain(string deviceId, double gainDb)`（`AudioGain.Normalize`）；`Normalize()` 清洗 gains。
- `IAudioSessionBinding`: `string CaptureEndpointId { get; }`；`float GainDb { get; set; }`。
- `CoreAudioSessionBinding` 构造：`(string deviceId, string sessionKey, string captureEndpointId, MMDevice captureEndpoint, AudioSessionControl session, SimpleAudioVolume volume)`；`Dispose` 释放 endpoint volume（若创建）、capture endpoint、volume、session；幂等。
- `DeviceVolumeEvent(string DeviceId, VolumeMapState State, float? AppliedVolume, string? Detail, float? AppliedGainDb = null)`。
- `DeviceAudioTarget`（新 record）：`public sealed record DeviceAudioTarget(float Volume, float GainDb);`（放 Audio 命名空间；`GainDb` 为归一化 dB）。
- `IDeviceVolumeService`: `void SetActiveDevices(IReadOnlyDictionary<string, DeviceAudioTarget> targets);`（替换原 volume-only；`SetDesiredVolume` 保留，新增 `SetDesiredGain(string deviceId, float gainDb)`）。
- 真实/假绑定均实现 `GainDb`；`CoreAudioSessionSource` 映射成功时把 capture endpoint 交给绑定。

**Steps:**
- [x] **Step 1:** 写失败测试：`SettingsTests` 覆盖 `GetGain` 默认 0、`SetGain(8.3)`→8.5、`24.7`→24、`-1`→0、`NaN`→0、空 gains/旧 JSON 加载、`Normalize` 清洗；`AudioGain.Normalize` 边界；`DeviceVolumeServiceTests` 覆盖：应用音量+增益、读回 `AppliedGainDb`、只改增益触发重写、只改音量触发重写、目标不变不重写、增益写失败重试、会话重建重设、RemoveDevice 不再写；`Scripts/test.ps1 -Filter` 先失败。
- [x] **Step 2:** 实现 `AudioGain`、`AppSettings.Gains` 与归一化；测试通过。
- [x] **Step 3:** 实现 `DeviceAudioTarget`、`IAudioSessionBinding`/`CoreAudioSessionBinding`/`CoreAudioSessionSource` 端点增益；保留 `AudioProbe --list` 行为；用真实红米运行探针/或临时工具确认 `GainDb` 读回（+12 dB 已知可行），并确认绑定释放后无崩溃（可加 `--gain` 到 AudioProbe 或临时探针）。
- [x] **Step 4:** 实现 `DeviceVolumeService` 双目标应用、事件 `AppliedGainDb`、警告 Detail（`no matching loopback session yet; retrying` 语义不变）；更新 fakes；`DeviceVolumeServiceTests` 通过。
- [x] **Step 5:** 全量 `scripts/test.ps1`；提交 `feat: add per-device A2DP endpoint gain path`。

**Owner notes:** 不要改协调器/UI/文档（后续任务）；不要改变 `DeviceVolumeService` “手动 Volume Mixer 修改不被覆盖”的既有规则；端点音量写失败时要记录并让下一轮重试，不要标记 Mapped。

---

### Task G2: 协调器/视图模型增益与警告（Core）

**Files:**
- Modify: `src/BTAudioBridge.Core/Devices/DeviceRowViewModel.cs`（`GainDb`、构造参数、`SetGainDb`）
- Modify: `src/BTAudioBridge.Core/Devices/DeviceCoordinator.cs`（行构造、`SetGain`、`PublishActiveVolumesLocked` 双目标、`SetDesiredGain`、启动/保存、警告日志）
- Modify: `src/BTAudioBridge.Core/Text/UiText.cs`（警告文本 `音量/增益暂未生效，正在重试`）
- Modify: `tests/BTAudioBridge.Tests/DeviceRowViewModelTests.cs`、`DeviceCoordinatorTests.cs`、`tests/BTAudioBridge.Tests/Fakes/FakeDeviceVolumeService.cs`（active targets/gains）
- Test: 同上

**Interfaces:**
- `DeviceRowViewModel`: `double GainDb { get; }`；构造函数 `(string id, string name, bool autoConnect, int volumePercent, double gainDb = 0)`；`void SetGainDb(double gainDb)`（`AudioGain.Normalize`；变化才通知）。
- `DeviceCoordinator`: `public void SetGain(string id, double gainDb)`；归一化→`settings.SetGain`→`row.SetGainDb`→若已连接 `_volume.SetDesiredGain(id, (float)gain)`→发布活跃目标→`SaveSettings()`→日志。
- `PublishActiveVolumesLocked` 发布 `Dictionary<string, DeviceAudioTarget>`（仅 `IsConnected` 行；volume + row.GainDb）；保持方法名或同步更新所有调用/测试。
- `HandleVolumeChangedLocked`：Mapped 时记录 applied gain；警告文本取自 `UiText`；`UiText.VolumeWarning`（或现有常量名）改为 `音量/增益暂未生效，正在重试`。
- `FakeDeviceVolumeService`: `Active` 保留 volume 映射；增加 `ActiveGains`（或 `ActiveTargets`）；实现 `SetDesiredGain`；测试断言音量/增益活跃集与已连接行一致。

**Steps:**
- [x] **Step 1:** 写失败测试：`DeviceRowViewModel` 构造/`SetGainDb` clamp/round/通知；`SetGain` 断线保存、连接时立即 `SetDesiredGain`、越界/NaN 处理、保存 JSON 含 gains；启动加载旧/新 settings；活跃目标包含每行增益且只含已连接行；Mapped 日志/读回；警告文本与 `IsVolumeWarning`；重连后 gain 仍应用；全量既有测试更新。
- [x] **Step 2:** 改 Row/Coordinator/UiText/Fake；`-Filter coordinator`、`-Filter viewmodel`、全量测试通过。
- [x] **Step 3:** 提交 `feat: add per-device gain controls to coordinator and view model`。

**Owner notes:** 不改变手动断开/自动连接/全部断开/级联恢复/退出语义；不要重置端点增益（按设计）；`SetGain` 在 UI 线程调用，遵循现有 `_sync` 锁与日志模式。

---

### Task G3: 设置窗口手动输入 dB（App/Presentation）

**Files:**
- Modify: `src/BTAudioBridge/MainWindow.xaml`（增益行）
- Modify: `src/BTAudioBridge/MainWindow.xaml.cs`（`OnGain...` 事件：Enter/LostFocus/Esc、解析/归一化/回退、调用 `SetGain`、异常日志）
- Modify: `tests/BTAudioBridge.Tests/SmokeTests.cs`?（不涉及；UIA 脚本在 `.scratch`）
- Test: UIA 脚本（手动输入 8.5、+8、8,5、24.5、-1、abc、空；Enter/失焦/Esc；Tab；两设备不同增益；断线编辑；重连保留；截图）；`scripts/smoke.ps1` 保持。
- 可能 Modify: `docs/superpowers/verification/` 截图（Task G4/验证）。

**Interfaces:**
- XAML：每设备卡片音量行下方新增加增益行：标签 `增益`、`TextBox`（`AutomationProperties.Name="增益"`，`Text="{Binding GainDb, Mode=OneWay, StringFormat=0.0}"`，宽度约 56，右对齐）、后缀 `dB`、`ToolTip="每台设备独立增益（0–24 dB）；不改系统主音量，最大仍受系统音量影响"`。不新增硬编码颜色。
- 代码后置：`OnGainTextKeyDown`（Enter 提交；Esc 恢复）、`OnGainTextLostFocus`（提交）；解析（接受 `.`/`,`、可选 `+`、`double.TryParse` invariant + current culture）、`AudioGain.Normalize`、调用 `_coordinator.SetGain(row.Id, value)`；非法/空恢复当前 `row.GainDb` 文本；异常写 `AppLog`；避免 `SetGain → 绑定回写 → 事件` 循环（比较文本/当前值）。
- 不改变 Task 9/10 handoff 构造/成员与窗口行为。

**Steps:**
- [x] **Step 1:** 用 UIA 写失败检查（或先在现有构建上验证找不到增益输入），确认失败。
- [x] **Step 2:** 实现 XAML 与代码后置；构建 0 警告；`scripts/test.ps1` 全绿。
- [x] **Step 3:** 用低完整性构建运行 UIA：启动/两设备（若可用）/输入/提交/非法/边界/Tab/截图；`scripts/smoke.ps1` 通过；截图保存到 `docs/superpowers/verification/gain-*.png`。
- [x] **Step 4:** 提交 `feat: add manual dB gain input to settings window`。

**Owner notes:** 手动输入是必须项；不要用仅滑块替代。保持 600×560 与列表滚动；注意行高/长设备名；自动化找不到第二台设备时至少覆盖一台输入的边界与回退。

---

### Task G4: 文档、版本 1.1.0、真实设备验证、打包与发布

**Files:**
- Modify: `README.md`（功能、增益 UI/设置字段、已知限制、验证状态、截图、版本 1.1.0）
- Modify: `src/BTAudioBridge/BTAudioBridge.csproj`（版本 1.1.0）
- Create/Modify: `docs/superpowers/verification/2026-12-15-bt-audio-bridge-gain-verification.md`（或追加到现有报告，需明确）
- Modify: `docs/superpowers/plans/2026-12-15-bt-audio-bridge-gain.md`（勾选）
- Save: `docs/superpowers/verification/gain-*.png`
- Publish: `dist/BTAudioBridge-1.1.0-win-x64.zip`、root copy、GitHub main + tag `v1.1.0`

**Steps:**
- [x] **Step 1:** 真实设备验证（与用户）：安装/运行 1.1.0；系统主音量 40% 时输入 8.0/12.0 dB，确认明显变响且无破音；滑块仍可衰减；红米增益在托盘退出/重启程序后保留并自动应用（日志读回 12 dB）；手机音量键只改系统主音量（spike）；0 dB 恢复原行为。**OPPO 1.1.0 增益真机未重测**（OPPO 在 21:00 已移除，用户本轮仅测红米）；双设备独立增益由单元测试覆盖；映射失败警告由强制构建与单测覆盖（自然失败未复现）。
- [x] **Step 2:** 更新 README/验证报告/计划；版本 1.1.0；`scripts/test.ps1` 全绿；`scripts/publish.ps1` 生成 1.1.0 包；安装/重启托盘驻留回归。
- [x] **Step 3:** 全分支 review（`final-review-gain`: Yes，无 Critical/Important）；合并 main（`6ffa0ee`）；推送 main + tag `v1.1.0`；发布 zip（用户网页 Release 上传 `BTAudioBridge-1.1.0-win-x64.zip`）。
- [x] **Step 4:** 标记目标完成，最终交付（`BTAudioBridge-1.1.0-win-x64.zip` 已复制到工作区根目录与 main 的 `dist`）。

**Owner notes:** 真实听感必须用户确认；不伪造；已知限制按设计文档第 7 节；旧 v1.0.0 设置文件升级路径必须真实验证（至少启动加载）。
