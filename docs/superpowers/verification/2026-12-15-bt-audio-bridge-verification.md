# 蓝牙声桥（BTAudioBridge）验证报告

- 日期：2026-12-15
- 状态：**进行中**（自动化和红米真机状态机已验证；播放听感、正常完整性安装/开机自启/真实重启、托盘视觉、小米 13 多设备、手机音量键等仍待用户验收）
- 代码 HEAD：`4b1a837`（feature/bt-audio-bridge；final-review 修复后）
- 发布包：`dist/BTAudioBridge-1.0.0-win-x64.zip`（284 个条目 / 75,182,639 字节；`dist/BTAudioBridge` 284 个文件 / 约 181.3 MB）
- 设计：`docs/superpowers/specs/2026-12-15-bt-audio-bridge-design.md`
- 计划：`docs/superpowers/plans/2026-12-15-bt-audio-bridge.md`

## 1. 环境与验证边界

- 电脑：Windows 11 家庭版 26300 x64，Intel Wireless Bluetooth；当前默认输出 Realtek 扬声器。
- 手机：红米 K80 Pro（澎湃 OS 4）已配对；小米 13（澎湃 OS 3）**尚未在 Windows 配对**（本报告完成时）。
- 构建：.NET SDK 10.0.405（本地 `.tools/dotnet`）、Windows PowerShell 5.1（无 `pwsh`）、自包含 win-x64 发布（runtime packs 10.0.16 在本地 NuGet 源）。
- **低完整性沙箱**：当前会话的子进程不能写 `%LOCALAPPDATA%`、`%APPDATA%`、HKCU，也不能创建快捷方式/正常安装；因此默认安装、HKCU 开机自启、`%APPDATA%` 持久化、托盘视觉/登录自启、真实重启必须由用户在正常桌面会话中完成。沙箱内可完成且已完成的验证见下。
- 红米真机验证期间手机蓝牙链路在 18:59 后已建立；验证结束时未做真实重启/小米 13 配对/听感确认。

## 2. 自动化与打包证据

| 项目 | 命令 | 结果 |
|---|---|---|
| 全量自动化测试 | `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/test.ps1` | **67 通过 / 0 失败**，0 警告 / 0 错误（含 30 coordinator、4 viewmodel、33 其他）；final-review 修复后验证 |
| A2DP 探针 happy path | `scripts/run-probe.ps1 --open REDMI --seconds 3` | exit 0；`connect=True`、`IsOpened=True`、`disconnect=True`、`IsOpenedAfterDisconnect=False`、`result=OK`（`evidence-task12-probe-open.log`） |
| 生命周期 smoke | `scripts/smoke.ps1`（最终代码重跑） | 4 次重跑均 23 通过 / 0 失败 / 2 跳过（低完整性无法检查 `%APPDATA%` 与 HKCU）；另一次运行在红米链路状态切换瞬间出现 `--exit` 10 秒超时，随后清除旧进程后重跑通过，见“已知限制”第 9 条 |
| UI 自动化（Task 10） | UIA 脚本 | 31 通过 / 0 失败；最小化 17 通过 / 0 失败（`CanMinimize=True`、真实最小化按钮隐藏到托盘、二次启动恢复 Normal） |
| 发布 | `scripts/publish.ps1` | exit 0；284 个条目；zip 75,182,639 字节；包含 exe/Assets/NAudio/运行时/`LICENSE`/`THIRD_PARTY_NOTICES.md`/`README.md`；zip 条目与源文件哈希核对 |
| 安装/卸载（沙箱） | `install.ps1 -InstallDir ... -NoShortcuts -NoStartup` 等 | 复制/启动/重复安装/停止/卸载/保留数据/`-PurgeData`/安全拒绝路径均通过；默认路径与快捷方式/HKCU 未在沙箱验证 |

Task 11 的完整安装/卸载安全验证记录在 `task-11-report.md`；final-review 的修复证据在 `final-review-fixes-report.md`。所有报告/证据位于 `.superpowers/sdd/2026-12-15-bt-audio-bridge/`（本地工作区，不随发布包分发）。

## 3. 真机验证（红米 K80 Pro）

使用真实程序 + UIA 真实点击/键盘操作 + AudioProbe 只读读回；脚本在 `.tools/task12-*.ps1`，日志在 `.superpowers/sdd/2026-12-15-bt-audio-bridge/evidence-task12-*.log`。

### 3.1 已验证（真实红米）

| 项目 | 实际结果 | 证据 |
|---|---|---|
| 程序自动连接红米 | 启动后自动连接成功；窗口显示 `已连接 1 台`、设备行 `已连接 · 独立音量`、绿色状态点、`↻` 与 `断开` | `evidence-task12-ui.log` 19:39:11；截图 `task12-settings-window-connected.png` |
| 逐设备音量映射（30%/80%） | UIA 滑块设 30% → AudioProbe 读回红米回环会话 `0.300`；设 80% → `0.800` | `evidence-task12-ui.log` 19:39:13/16；探针 `volume=` 读回 |
| 手动断开 30 秒不被自动连回 | 点击 `断开` 后 3 秒、35 秒均为 `已手动断开 · 本次运行不会自动重连`；点击 `连接` 恢复 `已连接` | `evidence-task12-hold30.log` 19:40:56/19:41:28 |
| 自动连接开关 | 键盘真实切换关闭 → 断开 → 4 秒保持手动断开；重新打开 → 自动连接恢复 | `evidence-task12-ui.log` 19:39:25–19:39:33（另一次 `task12-toggle-test` 通过） |
| 全部断开 30 秒 | 点击 `全部断开` 后 3 秒、35 秒均保持 `已手动断开`；点击 `连接` 恢复 | `evidence-task12-hold30.log` 19:41:34/19:42:06 |
| `↻` 重新连接 | 已连接时点击 `重新连接`，5 秒内恢复 `已连接 · 独立音量` | `evidence-task12-ui.log` 19:39:41–19:39:45 |
| 关闭到托盘 + 第二次启动 | 关闭窗口后窗口消失、进程存活；第二次正常启动后窗口恢复（`Ctrl` 置前由 UIA 观察到窗口）；之后可正常退出 | `evidence-task12-ui.log` 19:39:47–19:39:50 |
| `--exit` 退出 + 重启程序自动重连 | helper 后进程消失；重新启动后自动连接红米 | `evidence-task12-ui.log` 19:39:55–19:40:01 |
| A2DP 连接/断开探针 | 最终代码 `--open REDMI --seconds 3`：`connect=True`、`IsOpened=True`、正常断开、`result=OK` | `evidence-task12-probe-open.log` |

### 3.2 待用户验收（尚未验证）

| 项目 | 现状 | 需要用户做什么 |
|---|---|---|
| 播放可听、滑块听感 | 会话映射/读回已证明滑块写入 0.300/0.800；**未确认实际听到声音** | 安装后播放手机音乐，确认电脑能听到；把滑块 30%/80% 时确认响度变化 |
| 正常完整性安装/卸载 | 沙箱为 Low Mandatory Level，不能写 `%LOCALAPPDATA%`/HKCU/快捷方式 | 双击 `dist\BTAudioBridge\Install.cmd`（或工作区根目录 `安装蓝牙声桥.cmd`，正常桌面会话），确认安装、快捷方式、托盘、设置窗口；之后可运行卸载脚本验证卸载 |
| 开机自启/登录静默启动/真实重启 | 沙箱不能写 HKCU；尚未重启 | 安装后确认 Run 项；按计划重启一次 Windows，登录后确认托盘自动出现、无窗口、红米自动连接恢复 |
| 托盘图标/右键菜单/`ms-settings:bluetooth` | 关闭到托盘/重启程序已验证；托盘图标、菜单目视、协议启动未验证 | 目视托盘图标，测试左键打开、右键菜单（打开设置/全部断开/开机自启/打开日志/退出）、打开蓝牙设置 |
| 多设备（红米 + 小米 13） | 小米 13 尚未配对；双设备逻辑仅单元测试（含级联恢复） | 在 Windows 蓝牙设置配对小米 13；同时连接两台，分别调滑块确认互不影响；断开一台另一台继续；全部断开；重启恢复 |
| 手机音量键/绝对音量 | 未验证 | 播放时按手机音量键，观察电脑主音量/该设备音量/听感，记录为已知限制 |
| 已连接但无声 / `↻` | 未复现（未做真实播放听感）；`↻` 按钮可点并恢复连接 | 若遇到连接但无声，点 `↻` 并反馈是否恢复 |
| 默认输出切换 | 未验证 | 如有耳机/另一输出，切换 Windows 默认输出后确认仍可听、滑块仍生效 |
| 真实卸载、`Uninstall.cmd` 新窗口交互 | 沙箱仅测 `scripts\uninstall.ps1` 同步路径；安装目录里的 `Uninstall.cmd` 新窗口/暂停未目视 | 正常安装后可测试卸载（注意其返回 0 仅表示已启动新窗口；自动化用 `scripts\uninstall.ps1`） |

## 4. 已知限制（当前）

1. **已连接但无声**：Windows 偶发 A2DP 已连接无输出；首版不自动 mute/unmute，不自动重连；提供行内 `↻` 重新连接兜底。真机是否复现/`↻` 是否恢复仍待用户验证。
2. **手机音量键 / 绝对音量**：首版不锁定、不改注册表；手机音量键可能影响 Windows 系统主音量；每设备滑块仍独立作用于该设备回环会话。影响程度待用户验证。
3. **输出跟随默认输出**：不切换默认输出；切换输出后音量服务会重新映射/重应用，真机表现待验证。
4. **多设备真机**：小米 13 未配对；双设备/级联恢复仅单元测试与假模型；真实硬件表现待验证。
5. **低完整性沙箱**：正常安装、HKCU 自启、`%APPDATA%` 持久化、托盘视觉/登录自启/重启、`ms-settings:bluetooth` 需正常桌面会话验证；调试日志/设置写入在沙箱中不存在。
6. **未签名 exe**：首次运行可能出现 SmartScreen“更多信息 → 仍要运行”；不签名是已接受范围。
7. **固定窗口高度**：当前 600×560；设备多时列表内滚动（未实现随设备数增高）。
8. **`Uninstall.cmd` 异步**：安装目录里的包装器在新窗口运行并立即返回 0；自动化请用 `scripts\uninstall.ps1`。
9. **一次 `--exit` 慢退出的观察**：在真机验证期间的一次 smoke 运行中（19:43 左右，红米 A2DP 链路状态可能正在切换），`--exit` helper 等待 10 秒超时返回 2，主进程稍后才退出；随后连续重跑 4 次 smoke 均通过（23/0/2），单独对启动中/已连接状态做 7 次退出计时也均在约 0.4–2.4 秒内退出。安装/卸载脚本在 helper 返回后仍继续轮询进程（最多约 15 秒），不会把超时误判为已完成。该偶发现象未复现，记录待观察；若正常安装后再次出现，将作为退出路径问题排查。

## 5. 待办（Task 12 剩余）

1. 用户正常桌面会话双击 `dist\BTAudioBridge\Install.cmd`（或 `安装蓝牙声桥.cmd`）安装并确认托盘/快捷方式/设置窗口/自启 Run 项。
2. 用户播放红米音频，确认可听；滑块 30%/80% 确认响度变化；按手机音量键记录影响。
3. 用户配对小米 13，验证双设备独立音量、断开一台另一台继续、全部断开、重启恢复。
4. 用户重启 Windows，验证登录后静默自启/自动连接。
5. 托盘图标/菜单目视、`ms-settings:bluetooth`、默认输出切换、已连接但无声时 `↻`（如复现）。
6. 以上完成后更新本报告与 README 的最终结论，并重新打包/保存最终 zip 与提交号。

> 本报告只记录已实际执行的验证；未执行项明确标为待用户验收，未伪造“已连接/已听感”结果。
