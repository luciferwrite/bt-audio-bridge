# 蓝牙声桥逐设备增益（dB）设计

- 日期：2026-12-15
- 状态：已与用户确认范围（0–+24 dB、手动输入、保留现有 0–100% 滑块）
- 版本目标：v1.1.0
- 相关：`2026-12-15-bt-audio-bridge-design.md`（v1.0.0 基线）

## 1. 背景与目标

v1.0.0 的每设备滑块只调 Windows 回环会话音量（0–100%，最高 0 dB），系统主音量 40% 时即使滑块 100% 仍偏小。用户希望在不改系统主音量、不影响其他应用的前提下，给每台手机单独加增益，并能**手动输入 dB**。

已验证的硬件事实（红米 K80 Pro，2026-12-15）：

- A2DP 接收端点（`麦克风 (AIN's REDMI K80 Pro A2DP SNK)`，`{0.0.1...}`）可用 `MMDevice.AudioEndpointVolume` 直接设置 dB；硬件范围 `-96..+30 dB`，当前默认 `0 dB`。
- 设置 `+12 dB` 后用户确认“明显变响、无破音”；设置任意 0.5/0.1 dB 步进均能精确读回（如 7.3 dB）。
- 手机音量键改变 **Windows 系统主音量**（实测 0.981 → 0.400），不改端点增益（仍为 +12 dB）；因此端点增益与手机绝对音量互不冲突，用户的手动增益稳定。
- 端点增益是每设备独立的；不影响系统主音量或其他应用。

**目标**

1. 每台 A2DP 设备一个独立增益，范围 **0.0–+24.0 dB**，默认 `0.0 dB`，按 0.5 dB 步进取整。
2. 设置窗口在现有 0–100% 音量滑块旁增加**可手动输入 dB 的数值框**；按 Enter 或失焦提交；非法/越界输入回退或钳制为合法值。
3. 增益直接写入该设备 A2DP 接收端点的 `MasterVolumeLevel`（dB），真正只放大该设备音频。
4. 每设备增益持久化到 `settings.json`；断开时仍可编辑；下次映射/重连自动应用。
5. 现有 0–100% 滑块保留，语义不变（对回环会话做衰减）；最终响度 = 端点增益 + 会话滑块衰减 + 系统主音量。默认 `0 dB` 且滑块 100% 与原版一致。
6. 映射失败时原有警告同时覆盖音量和增益（`音量/增益暂未生效，正在重试`），不假装成功；成功后写日志（目标/读回 dB）。

**非目标**

- 不改 Windows 系统主音量，不改其他应用、不改手机媒体音量；不锁定/关闭绝对音量。
- 不做超过 +24 dB 的增益、负增益/衰减（用 0–100% 滑块）、动态压缩/限幅/均衡器、每设备不同输出设备。
- 不重写音频回环通路；仍使用 Windows A2DP 回环会话 + 端点增益。
- 不改自动连接、断开、级联恢复、托盘、开机自启逻辑。

**反目标**

- 不得用系统主音量补偿来伪装“每设备增益”。
- 不得在增益写入失败时让 UI 显示成功；必须记录并重试/警告。
- 不得破坏旧 `settings.json`（无 `gains` 字段）加载。
- 不得因读取/设置端点增益而导致 A2DP 连接崩溃或退出卡死；所有 COM 访问按现有模式做失败隔离与释放。

## 2. 设置模型

`settings.json` 新增可选字段：

```json
"gains": {
  "<设备 ID>": 8.0
}
```

- 缺省/缺失设备 = `0.0 dB`；`schemaVersion` 仍为 `1`（新增可选字段，向后兼容，不做强制迁移）。
- 归一化：`NaN`/无穷 → `0`；有限值 clamp 到 `0..24`；四舍五入到最近 `0.5`（`MidpointRounding.AwayFromZero`）。
- `AppSettings.GetGain(deviceId)` / `SetGain(deviceId, double)`；`Normalize()` 同步清洗 `Gains`。
- 设备 ID 为完整 A2DP 设备 ID（与 `volumes`、`autoConnectDisabledIds` 相同键）。

## 3. 音频层

### 3.1 绑定

`IAudioSessionBinding` 增加：

```csharp
string CaptureEndpointId { get; }
float GainDb { get; set; } // A2DP 接收端点 MasterVolumeLevel (dB)
```

`CoreAudioSessionBinding` 额外拥有 capture endpoint 的 `MMDevice`（以及按需打开的 `AudioEndpointVolume`）：

- 构造参数增加 `captureEndpointId` 与 `MMDevice captureEndpoint`；绑定接管其所有权。
- `GainDb` getter/setter 访问 `captureEndpoint.AudioEndpointVolume.MasterVolumeLevel`；不做范围钳制（调用方负责 0..24）。
- `Dispose` 顺序：端点音量包装（若已创建）→ capture endpoint → session volume → session；幂等；任一释放失败不阻断其余释放。
- 已实测 `AudioEndpointVolume` 绑定在 `MMDevice` 释放后会失效，所以绑定必须保留 `MMDevice`，直到自身释放。

`CoreAudioSessionSource` 在匹配成功并创建绑定时，把 `captureEndpoint` 所有权移交给绑定（成功路径不再提前 Dispose）；失败路径维持原释放逻辑，避免泄漏。现有只读探针/`AudioProbe` 的映射行为不变。

### 3.2 调度服务

- 引入不可变目标记录（名字由实现定，例如 `DeviceAudioTarget(float Volume, float GainDb)`）。
- `IDeviceVolumeService`：
  - `SetActiveDevices(IReadOnlyDictionary<string, DeviceAudioTarget> targets)`（替换原 volume-only 版本）。
  - `SetDesiredVolume` 保留；新增 `SetDesiredGain(string deviceId, float gainDb)`。
  - `RemoveDevice` 保留语义。
- `DeviceVolumeEvent` 增加 `float? AppliedGainDb`（Mapped 时为读回 dB；Unmapped/Warning 为 null）。`AppliedVolume`、`Detail` 语义不变。
- 工作线程：
  - 目标 = 会话音量 + 端点增益；只有会话集合或任一目标变化时才写（保留“手动 Volume Mixer 修改不被覆盖”的规则）。
  - 对一个设备的每个绑定：先写 `GainDb`，再写 `Volume`；任一失败则该绑定视为拒绝；至少一个绑定两者都成功才记录 Mapped。
  - 读回首个成功绑定的 `Volume` 与 `GainDb`；读回失败时回退目标并记录日志（沿用现有策略）。
  - 映射失败/警告逻辑不变；`Warning` 的 C# Detail 说明音量/增益均未生效。
  - 断开/退出**不强制把端点增益归零**：端点增益仅在 A2DP 音频被本程序接收时生效，下次映射会按保存值重设；这样避免在断开清理路径增加新的 COM 访问与超时风险。README 说明此行为。
- 测试用 `FakeAudioSessionSource`/fake binding 增加 `GainDb` 与断言（写增益、读回、目标不变不重写、增益变化触发重写、增益写失败重试、会话重建后重设、移除/释放）。

## 4. 协调器与视图模型

- `DeviceRowViewModel` 增加 `GainDb`（double，0..24，0.5 步进）与 `SetGainDb(double)`（clamp/round）；构造参数增加 gain（默认 0 以保留旧测试）。
- `DeviceCoordinator`：
  - 启动/设备发现时从设置读取 gain，构造行；`PublishActiveVolumesLocked` 改为发布 `(volume, gain)` 目标（可保留方法名）。
  - 新命令 `SetGain(string id, double gainDb)`：归一化（clamp 0..24、round 0.5）→ `settings.SetGain` → `row.SetGainDb` → 若行已连接 `_volume.SetDesiredGain` → 更新活跃目标/保存设置/写日志。断线时只保存与更新行；重连后生效。
  - Mapped 事件更新警告、日志（读回 gain）；警告文本与 `UiText` 更新为 `音量/增益暂未生效，正在重试`；所有现有警告测试同步更新。
  - 不改变手动断开、自动连接、全部断开、级联恢复与退出的语义；活跃目标集合只包含已连接行，与音量一致。
- UI 代码后置沿用现有模式：OneWay 绑定 + 事件入口调用协调器；`async void` 仅事件入口；异常写 `AppLog`。

## 5. 设置窗口 UI

- 在每个设备卡片的音量行下方增加增益行：
  - 标签 `增益`；数值输入框（手动输入，宽度约 56–64，右对齐）；后缀 `dB`。
  - 默认显示 `0.0`；范围 `0.0–24.0`，0.5 步进；断线时也可编辑（保存待连接生效）。
  - Enter 或失焦提交；Esc 恢复当前值；非法输入（空、非数字、NaN/无穷）恢复当前值；越界钳制到 0 或 24；小数按 0.5 四舍五入；逗号小数点可接受；提交后显示规范化值。
  - 提示/Tooltip：`每台设备独立增益（0–24 dB）；不改系统主音量，最大仍受系统音量影响`。
  - `AutomationProperties.Name="增益"`；Tab 顺序合理；键盘可操作；不改变固定窗口尺寸与列表滚动。
- 视觉：沿用现主题资源（Light/Dark/Controls），不新增硬编码颜色；长设备名省略不受影响；警告文本位置/可见性沿用 `IsVolumeWarning`。
- 兼容现有最小化/关闭/托盘/自启动/刷新/开机自启/全部断开/打开蓝牙设置行为与 Task 9/10 handoff 成员。

## 6. 验证

- 自动化：`scripts/test.ps1` 全绿；新增设置/服务/协调器/VM 测试；`scripts/smoke.ps1` 保持通过；UIA 验证手动输入、Enter/失焦、非法/越界、Tab、两设备、重连/重启保留。
- 真实设备：红米 + OPPO（如可用）；系统主音量 40% 下输入增益（如 8.0/12.0 dB）确认明显变响、无破音；滑块仍能衰减；两台不同增益互不影响；断开/重连、退出重启程序后保留；手机音量键仍只改系统主音量、不改端点增益；增益 0 dB 恢复原行为。
- 文档：README（功能、UI、设置字段、已知限制）、验证报告（增益部分 + 截图）、版本 1.1.0、发布包 `BTAudioBridge-1.1.0-win-x64.zip`、GitHub tag `v1.1.0`。

## 7. 已知限制（本功能）

- 增益上限 +24 dB；+24 dB 可能削波/失真，建议按需从低到高试；不提供自动限幅。
- 系统主音量仍线性影响最终响度；最大增益不能突破系统主音量的全局缩放（但 +24 dB 足以把 40% 补到接近/超过原 100% 的听感）。
- 端点增益在断开/退出后可能保留在 Windows 端点；下次连接按保存值重设；仅在本程序接收 A2DP 时生效。
- 手机绝对音量仍可能改变系统主音量；不锁定、不改注册表；端点增益不受手机音量键影响（已实测）。
- 不提供负增益（衰减用 0–100% 滑块）；不做每设备不同输出。
