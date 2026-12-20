# 蓝牙声桥（BTAudioBridge）

把 Windows 电脑变成蓝牙音频接收端（A2DP Sink）：让已配对的手机/平板把媒体声音放到电脑上播放，并从 Windows 当前默认输出设备出声。后台托盘常驻、默认自动连接、支持多台设备同时连接，每台设备有独立的音量滑块。

- 版本：**1.1.0**（win-x64，自包含发布，目标机器无需安装 .NET；新增逐设备手动 dB 增益）
- 平台：Windows 10 2004（build 19041）及以上 / Windows 11，x64
- 许可：MIT（见 [LICENSE](LICENSE) 与 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)）
- 仓库：<https://github.com/luciferwrite/bt-audio-bridge>

![设置窗口（浅色主题，真实红米已自动连接；1.1.0 新增增益 dB 输入）](docs/superpowers/verification/gain-settings-window-gain-8-5.png)

> 截图说明：上图为 1.1.0 设置窗口（浅色主题）：红米 K80 Pro 已自动连接，音量滑块下方新增「增益」手动输入框（示例 8.5 dB；范围 0–24 dB、0.5 dB 步进）。截图来自低完整性测试构建，不能写 HKCU，所以“开机自启”显示为关；真实安装/重启/听感/增益已由用户验证。另见 [1.0.0 连接截图](docs/superpowers/verification/task12-settings-window-connected.png)、[未连接截图](docs/superpowers/verification/task10-settings-window-light.png) 与 [深色/空状态模拟截图](docs/superpowers/verification/task10-settings-window-dark-simulated.png)。

---

## 当前验证状态（请先读这一节）

本项目的自动化、沙箱验证、红米真机的连接/状态机验证、用户正常完整性安装（含安装器窗口关闭后托盘驻留）与播放听感、红米+OPPO 双设备、真实重启开机自启、托盘菜单/蓝牙设置、手机音量键与默认输出切换、**1.1.0 红米逐设备 dB 增益**均已完成验证（OPPO 增益真机待后续复测）。**仅正常完整性的默认卸载未由用户实测（可选）**；多设备“断开一台另一台不中断”受 Windows 级联限制（见已知限制 15）；增益上限 +24 dB，系统主音量仍会线性影响最终响度。本 README 不会把未验证项写成“已支持”。

| 项目 | 状态 | 说明 |
|---|---|---|
| 解决方案构建 | ✅ 已验证 | Release 构建 0 警告 / 0 错误（.NET SDK 10.0.405，Windows PowerShell 5.1） |
| 自动化单元测试 | ✅ 已验证 | `scripts\test.ps1`：**99 通过 / 0 失败**（设置与增益归一化、会话标识解析、设备匹配、逐设备音量、端点增益写入/读回/重试/去重警告、自动连接协调、级联恢复/手动断开、启动注册、日志等；不依赖手机） |
| 生命周期 smoke | ⚠️ 沙箱部分验证 | 低完整性沙箱中 **23 通过 / 0 失败 / 2 跳过**：`--minimized`、单实例、显示/隐藏窗口、`--exit`（含 10 秒超时返回 2）、正常启动、进程退出均通过；跳过的 2 项是无法写 `%APPDATA%` 与 HKCU 的 `app.log`/`settings.json` 与开机自启检查。正常完整性终端下应重跑以覆盖这两项 |
| 发布包 | ✅ 已验证 | `scripts\publish.ps1` 生成自包含 win-x64 包：284 个文件、约 181 MB；zip 约 72 MB，包含 `LICENSE`、`THIRD_PARTY_NOTICES.md`、`README.md`；exe 可启动并显示设置窗口 |
| 安装/卸载脚本 | ⚠️ 沙箱部分验证 | 沙箱用 `-InstallDir` + `-NoLaunch -NoShortcuts -NoStartup` 验证了：复制（含随包文档）、运行中实例先 `--exit` 停旧实例、卸载删除安装目录、保留/`-PurgeData` 删除数据目录、目标/数据守卫（外来非空目录/文件/源码目录/发布包/包根自身/非安装目录/非应用数据目录）、`Install.cmd`/`Uninstall.cmd` 包装。**ShellExecute 启动无法在低完整性沙箱运行**；默认安装（`%LOCALAPPDATA%`、快捷方式、HKCU Run）、安装器窗口关闭后应用驻留已由用户 20:22 重装确认；默认卸载未由用户实测（可选） |
| UI 截图 | ✅ 已提交 | `docs/superpowers/verification/task10-*.png`（浅色、手动断开、音量 tooltip、未连接为真实运行截图；深色/空状态为临时构建的模拟截图，见“截图”） |
| 真机自动连接、断开/重连、自动开关、全部断开 30 秒、关闭到托盘、重启程序自动连接 | ✅ 已真机验证 | 红米 K80 Pro 真机（19:39–19:42）：自动连接成功；`断开` 后 35 秒保持手动断开，`连接` 恢复；关自动开关后不自动连、再开自动开关自动连；`全部断开` 后 35 秒不自动连回；`重新连接` 成功；关窗到托盘、第二次启动恢复窗口；`--exit` 退出后重启程序自动重连。证据见验证报告与 `evidence-task12-*.log` |
| 真机音量：滑块 → 回环会话映射/读回 | ✅ 已真机验证 | UIA 将滑块设为 30% → AudioProbe 读回该设备回环会话 `0.300`；设为 80% → 读回 `0.800`（只影响该设备会话） |
| 真机播放听感、滑块听感变化 | ✅ 用户确认 | 用户 20:08 反馈：能听到红米声音，滑块改变响度；系统主音量 40% 时最大仍偏小，系统/手机/滑块均 100% 时“刚刚好”。最大音量限制与后续增益方案见“已知限制”第 14 条 |
| 1.1.0 逐设备增益（手动输入 dB） | ✅ 真机通过（红米） | 用户通过设置窗口手动输入 12.0/24.0 dB 并改回 12.0；系统主音量 40%、滑块 100% 时，用户确认 **8.0 或 12.0 dB 明显变响、够用、无破音，滑块仍可调**；app.log 读回目标/实际 12 dB，端点实际 12.00 dB；`settings.json` 的 `gains=12`；托盘退出并重启程序后自动重连仍应用 12 dB；手机音量键仍只改系统主音量。OPPO 增益真机未重测（见验证报告 5） |
| 增益输入校验/持久化/警告 | ✅ 已验证 | 非干扰 UIA **80/0**：默认 0.0；Enter 提交 8/8.5/9/8,5/7/+8/7.3/24.5/-1；非法 abc/NaN/Infinity/1e999/空回退；Esc 回退；Tab/LostFocus 提交；断线编辑 6.5 → 重连应用；恢复 0.0；强制警告显示 `音量/增益暂未生效，正在重试`；单元测试覆盖写入失败去重警告/重试/恢复 |
| 正常完整性安装、安装器窗口关闭后应用驻留 | ✅ 用户确认 | 用户 20:08 完成正常安装（安装目录、开始菜单/桌面快捷方式、HKCU Run、`settings.json`/`app.log`）；20:22 用修复后的包覆盖重装成功，确认**关闭安装器窗口后托盘仍在、能打开设置窗口**。安装器已改为 `Start-Process`（ShellExecute）分离启动。20:18 曾因手工改注释丢失 `install.ps1` 的 UTF-8 BOM 导致安装解析失败，已恢复 BOM 并在 `publish.ps1` 加发布前强制校验；最终包发布后沙箱以 `-NoLaunch` 复测安装/卸载/守卫通过（ShellExecute 启动本身仍只能由正常会话验证） |
| 开机自启（HKCU Run/StartupApproved）、登录后静默启动、真实重启恢复 | ✅ 用户确认 | 2026-12-15 20:43 真实重启；20:45:33 自动启动 `--minimized=是`、无设置窗口（用户确认托盘自动出现）；红米 20:45:36 自动连接；OPPO 在用户解锁/手动操作后 20:46:27 连接成功（之前两次 0x8007001F 自动重试）；两条会话 20:46:28 映射。Run 命令正确、`StartupApproved=02 00…`（未禁用） |
| 托盘图标/菜单目视、单实例窗口置前（真实桌面） | ✅ 用户确认 | 重启后托盘图标自动出现；右键菜单可用；从托盘打开设置正常；“打开蓝牙设置”正常打开 Windows 蓝牙设置页；关闭到托盘、第二次启动恢复窗口并聚焦已在真机程序上验证 |
| 多设备（红米 K80 Pro + OPPO Reno3 5G，用户用 OPPO 替代小米 13） | ⚠️ 部分通过，有平台限制 | 两台已配对并同时连接；两条 A2DP SNK/回环会话分别映射（日志）；用户确认独立音量只影响对应设备；同时播放 60 秒两边清晰（期间无联动/重连事件）；全部断开、托盘退出后重启程序，两台自动重连并恢复播放。**限制**：断开一台时 Windows 级联会关闭另一台连接，两台手机会暂停，重连后需手动继续播放；连接/重连切换瞬间可能短暂只听到一台或断续。想只停一台而不影响另一台，可把该设备滑块拉到 0% 而不是断开 |
| 手机音量键/绝对音量、已连接但无声、默认输出切换 | ✅ 用户确认（细节未量化） | 用户实测手机音量键与默认输出切换“全部正常”；20:08 单设备、双设备播放与重启后均未报告“已连接但无声”；见已知限制 1/2/3 |

> 当前验证记录见 `docs/superpowers/verification/2026-12-15-bt-audio-bridge-verification.md`（v1.0.0）与 `docs/superpowers/verification/2026-12-15-bt-audio-bridge-gain-verification.md`（v1.1.0 增益）。除“正常完整性默认卸载”和“OPPO 增益真机”外，计划内验收项均已完成。

---

## 功能

- **收声**：电脑作为 A2DP Sink，接收已配对手机/平板的媒体音频，从 Windows 当前默认输出播放。
- **逐设备连接/断开**：设置窗口列出 Windows 已配对的 A2DP 源设备，每台可独立连接、断开、重试；支持多台同时连接。
- **逐设备音量**：每台设备一个 0–100% 滑块，只作用于该设备对应的回环音频会话；不影响其他设备，也不改电脑总音量。
- **逐设备增益（1.1.0 新增）**：每台设备可手动输入 **0–24 dB** 增益（0.5 dB 步进，默认 0 dB），直接设置该设备 A2DP 接收端点音量；只放大该设备音频，不改系统主音量/其他应用；断线/重启后保留，重连自动应用。
- **自动连接（默认）**：启动后自动连接已开启自动连接的设备；意外掉线后自动恢复；手机蓝牙未连接时按退避节奏等待/唤醒。
- **手动断开本次运行有效**：点“断开”或“全部断开”后，本次运行不会自动连回；点“连接”、重开自动连接、重启程序或电脑后恢复自动连接。
- **重新连接（↻）**：已连接但没声音时手动“断开 → 立即重连”，用于兜底 Windows 偶发的 A2DP 已连接但无声问题。
- **后台静默**：登录时用 `--minimized` 只显示托盘；关闭/最小化设置窗口只是隐藏到托盘；托盘菜单“退出”才真正退出。
- **记住设置**：开机自启、每台设备的自动连接开关、每台设备的音量与增益；设置与日志放在 `%APPDATA%\BTAudioBridge`，卸载默认保留。
- **轻量**：WPF + WinForms 托盘，无第三方 UI 框架；不装驱动、不写 `HKLM`、不需要管理员权限、不联网、不收集遥测。

## 系统要求

- **操作系统**：Windows 10 2004（build 19041）或更高版本，或 Windows 11；**x64**。
- **蓝牙**：蓝牙适配器/驱动支持 **A2DP Sink**（电脑作为音频接收端）。仅支持 A2DP Source（发送）的适配器无法使用；本项目不安装驱动、不实现蓝牙协议栈。系统里需要能枚举到已配对设备的 A2DP SNK 接口。
- **手机/平板**：已在 Windows 蓝牙设置中与电脑配对，并能作为 A2DP 音频源播放媒体音频。本工具不负责配对/取消配对；配对与首次连接确认仍走 Windows 设置。
- **音频输出**：Windows 当前默认输出设备（扬声器/耳机等）可正常播放声音；本工具不切换默认输出。
- **运行时**：不需要单独安装 .NET（发布包自包含 .NET 10 运行时）。
- **权限**：普通用户即可；安装到 `%LOCALAPPDATA%`，只写 HKCU 与用户目录；不请求管理员权限。
- **仅支持 A2DP 媒体音频**：不含麦克风、免提/通话（HFP）、电量显示、编码切换、输出设备选择。**拨号/微信语音等通话音频不走本工具**（见已知限制 16）。

## 安装

发布包：`dist/BTAudioBridge-1.1.0-win-x64.zip`（约 72 MB；解压后约 181 MB）。zip 内顶层目录为 `BTAudioBridge-1.1.0-win-x64\`；包内含 `LICENSE`、`THIRD_PARTY_NOTICES.md`、`README.md`。

1. 把 zip 解压到任意位置（例如下载目录），进入 `BTAudioBridge-1.1.0-win-x64` 文件夹。
2. 双击 **`Install.cmd`**。
   - 安装包未签名，首次运行可能被 SmartScreen 拦截：点“更多信息” → “仍要运行”。
   - `Install.cmd` 用 `powershell.exe -NoProfile -ExecutionPolicy Bypass` 调用 `scripts\install.ps1`；不修改系统执行策略。
3. 安装脚本会依次：
   - 若已有 `BTAudioBridge` 在运行，先发送 `--exit` 并**等待进程真正退出**（不会强杀进程）；
   - 检查安装目录：只接受**不存在**、**空目录**，或**旧的 BTAudioBridge 安装目录**（同时含 `BTAudioBridge.exe` 与 `Uninstall.cmd`，且不含 `Install.cmd`/`scripts\install.ps1`）。如果目录已存在且不是空目录/旧安装目录（例如含无关文件的目录）、路径是一个文件、是源码仓库/发布包，或安装源与安装目录相同（把解压目录本身当安装目录），脚本会在做任何改动前拒绝并说明原因；**不会接管含无关文件的目录**（否则以后卸载会误删它们）。发布包必须放在安装目录之外；
   - 把发布包内容复制到 `%LOCALAPPDATA%\Programs\BTAudioBridge`（`Install.cmd`、`scripts\install.ps1` 这两个安装器专用文件不会复制进安装目录；`Uninstall.cmd`、`scripts\uninstall.ps1` 供安装后自行卸载，随包文档 `LICENSE`、`THIRD_PARTY_NOTICES.md`、`README.md` 也会复制）；
   - 在保存的设置允许、且系统“启动应用”没有禁用该启动项时，预写 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\BTAudioBridge` 为 `"<安装目录>\BTAudioBridge.exe" --minimized`（已有设置关闭自启或系统已禁用时不覆盖，交由应用启动时同步）；
   - 创建开始菜单快捷方式 `蓝牙声桥.lnk` 和桌面快捷方式 `蓝牙声桥.lnk`；
   - 以**分离方式**启动安装后的 `BTAudioBridge.exe`（**不带** `--minimized`，所以首次会显示设置窗口）：脚本用 `Start-Process`（ShellExecute）而不是普通子进程，应用不附着安装器控制台；**关闭 `Install.cmd` 的窗口后应用会继续在托盘运行**。脚本仍等待约 2.5 秒确认进程没有立即退出、输出 PID，启动失败会报错并非零退出。低完整性/受限环境（如沙箱）中 ShellExecute 可能挂起，此时用 `-NoLaunch` 只安装不启动，稍后从开始菜单/桌面快捷方式启动。
4. 首次启动后，程序按保存的设置同步开机自启项（默认开），之后登录 Windows 只出现托盘图标，不弹窗口。
5. 安装脚本**不会清除** `%APPDATA%\BTAudioBridge` 下的设置和日志；重新安装/覆盖安装会保留设置，重新启动后生效。

> 正常完整性下“安装完成并关闭安装器窗口后，应用仍在托盘运行”已于 20:22 由用户重装后确认（关闭安装器窗口后托盘仍在、可打开设置窗口）。首轮 20:08 测试无法从低完整性沙箱确认正常完整性进程是否存活（沙箱进程列表看不到它；app.log 在安装器窗口关闭后仍有连接/音量记录）；由于普通子进程启动存在继承安装器句柄/控制台/作业对象上下文的风险（旧版是否被终止证据未确认），已改为 ShellExecute 分离启动并由用户重装确认。

**安装位置**

| 内容 | 位置 |
|---|---|
| 程序与运行时 | `%LOCALAPPDATA%\Programs\BTAudioBridge\` |
| 随包文档 | `<安装目录>\LICENSE`、`<安装目录>\THIRD_PARTY_NOTICES.md`、`<安装目录>\README.md`（与发布包一致；MIT 许可与第三方声明） |
| 开始菜单快捷方式 | `%APPDATA%\Microsoft\Windows\Start Menu\Programs\蓝牙声桥.lnk` |
| 桌面快捷方式 |  `%USERPROFILE%\Desktop\蓝牙声桥.lnk`（桌面被 OneDrive 等重定向时实际在系统桌面目录） |
| 开机自启 | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，值名 `BTAudioBridge`，数据 `"<安装目录>\BTAudioBridge.exe" --minimized` |
| 设置 | `%APPDATA%\BTAudioBridge\settings.json` |
| 日志 | `%APPDATA%\BTAudioBridge\app.log`（超过 2 MB 轮转为 `app.log.1`） |

> 不要手动移动安装目录：开机自启项指向安装目录里的 exe。卸载后重新安装、或运行新位置的 exe 时程序会把 Run 修正到当前 exe；移动目录后旧自启项会失效，推荐重新运行 `Install.cmd`。

**卸载**

- 安装目录内：运行 `%LOCALAPPDATA%\Programs\BTAudioBridge\Uninstall.cmd`。
  - 因为卸载会删除这个 `Uninstall.cmd` 自身，它会在**新窗口**中执行卸载，原窗口**立即返回 0**（仅表示已启动新窗口，不代表卸载成功/失败）；它**不能**用退出码报告结果（失败会显示在新窗口）。新窗口结束前按 Enter 关闭。原窗口会提示 `Uninstall continues in a new window...`。
- 发布包内：运行解压目录的 `Uninstall.cmd`（卸载默认安装目录，在当前窗口同步执行，返回 `scripts\uninstall.ps1` 的退出码：0 = 成功，非 0 = 有步骤失败）。
- 或直接调用脚本（自动化/排错推荐）：
  ```powershell
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\BTAudioBridge\scripts\uninstall.ps1"
  ```
- 卸载会：用 `--exit` 停掉运行中的实例并等待进程消失 → 删除开始菜单/桌面快捷方式 → 删除 HKCU `Run` 与 `StartupApproved\Run` 中的 `BTAudioBridge` 值 → 删除安装目录 → **保留** `%APPDATA%\BTAudioBridge` 的设置和日志，并提示保留位置。
- 如需连设置和日志一起删除：加 `-PurgeData`（例如 `Uninstall.cmd -PurgeData`，或直接 `scripts\uninstall.ps1 -PurgeData`）。也可手动删除 `%APPDATA%\BTAudioBridge`。
- 卸载脚本有安全保护：只删除看起来是安装目录的目录（含 `BTAudioBridge.exe`/`Uninstall.cmd` 等，且不是含 `Install.cmd`/`scripts\install.ps1` 的发布包或源码仓库）；目标路径存在但不是文件夹时直接拒绝（不改快捷方式/注册表/数据）；拒绝驱动器根目录、Windows/用户目录等；`-PurgeData` 只删除默认 `%APPDATA%\BTAudioBridge`，或显式 `-DataDir` 中**同时**含 `settings.json` 与 `app.log`（或 `app.log.1`）的目录（或目录名为 `BTAudioBridge` 且至少含其中一个）。
- 直接调用 `scripts\uninstall.ps1` 时，卸载失败（进程无法退出、目录被占用、注册表被策略拒绝、目录不安全等）会明确报错并**以非零退出**；安装目录里的 `Uninstall.cmd` 在成功启动新窗口后返回 0（结果看新窗口），发布包里的 `Uninstall.cmd` 同步执行并返回脚本退出码。

**命令行选项**

- `BTAudioBridge.exe`：无参数 = 启动并显示设置窗口；`--minimized` = 只建托盘不显示窗口（开机自启用）；`--exit` = 让运行中的实例退出并等待（不是正常实例；退出码 0 = 已停止/未运行，2 = 等待超时）。
- 安装/卸载脚本的测试用开关见下文[“脚本测试开关”](#脚本测试开关)。

## 使用

1. 先在 Windows 蓝牙设置里把手机/平板与电脑配对，并确认手机允许媒体音频。
2. 启动蓝牙声桥（首次安装后会自动打开设置窗口；之后从开始菜单/桌面快捷方式或托盘打开）。
3. 设置窗口列出已配对的 A2DP 源设备。默认每台设备“自动连接”为开，程序会尝试连接；手机需解锁/允许，必要时在手机蓝牙设置里点一下电脑。
4. 连接成功后，在手机上播放音频，电脑当前默认输出设备就会出声。
5. 用每台设备卡片上的滑块调整该设备的音量（0–100%）。断开时也能预先调好，连上后生效。
6. 关闭窗口或最小化：藏到托盘继续运行；托盘左键打开设置，右键菜单见下。
7. 退出：托盘右键 → “退出”。（仅关闭窗口不会退出。）

**托盘菜单**

- 左键单击：打开/聚焦设置窗口；若已有实例，再次双击开始菜单/桌面图标也会让已有窗口显示到前台（不会出现第二个托盘图标）。
- 右键：`打开设置`、`全部断开`、`开机自启`（复选）、`打开日志`、`退出`。
- Tooltip：`蓝牙声桥 · 后台运行中` / `蓝牙声桥 · 已连接 N 台`。
- 不弹气泡通知、不播放提示音、不抢焦点（除非用户主动打开设置）。

**设置窗口元素**

- 顶部：标题/副标题、连接摘要（`未连接` / `已连接 N 台`）、“刷新”按钮（重新枚举设备，不改变已有连接）。
- 设备卡片：状态点（绿=已连接；琥珀=连接中/等待/重连/蓝牙未连接；红=失败；灰=其他）、设备名（过长省略，悬停看全名）、`自动连接` 开关、`↻` 重新连接（仅已连接时显示）、主按钮（`连接` / `断开` / `连接中…` / `重试`）、状态文案、音量滑块与百分比、**`增益` dB 手动输入框（0–24 dB，0.5 dB 步进，Enter/失焦提交、Esc 回退）**、`音量/增益暂未生效，正在重试` 提示（仅映射/应用失败时）。
- 空状态：没有已配对 A2DP 源设备时提示“还没有已配对的手机或平板”，并提供“打开蓝牙设置”。
- 页脚：`开机自启` 开关、`全部断开`、`打开蓝牙设置`、提示“关闭窗口后仍在托盘运行”。
- 明暗主题跟随 Windows 应用模式实时切换；窗口固定 600×560、不可调整大小，保留最小化/关闭按钮（最小化/关闭都隐藏到托盘）。

**截图**（`docs/superpowers/verification/`，Task 10 截图，未在 Task 11 改动）

| 文件 | 内容 |
|---|---|
| `task10-settings-window-light.png` | 浅色主题；红米设备行显示 `正在连接…`（沙箱中链路未连接）；开机自启为关 |
| `task10-settings-window-tooltip.png` | 音量滑块 tooltip：“此设备的回环音量（0–100%）”；状态 `手机蓝牙未连接 · 正在尝试连接` |
| `task10-settings-window-disconnected.png` | 关闭自动连接后的 `未连接` 状态与 `连接` 按钮（音量 65%） |
| `task10-settings-window-manual-disconnect.png` | 手动断开状态：`已手动断开 · 本次运行不会自动重连`，`全部断开` 禁用（音量 65%） |
| `task10-settings-window-dark-simulated.png` | **模拟**深色主题（临时强制切换，用于验证深色资源加载；沙箱无法改系统主题） |
| `task10-settings-window-empty-simulated.png` | **模拟**空状态（临时强制隐藏设备行；沙箱中红米仍在枚举结果里） |

真机连接成功后的设置窗口截图已补充：[task12-settings-window-connected.png](docs/superpowers/verification/task12-settings-window-connected.png)（真实运行，红米自动连接；非模拟）。

1.1.0 增益界面截图：

| 文件 | 内容 |
|---|---|
| `gain-settings-window-light.png` | 浅色主题，红米已连接，增益默认 `0.0`（真实运行） |
| `gain-settings-window-gain-8-5.png` | 手动输入 `8.5`，聚焦/规范化显示（真实运行） |
| `gain-settings-window-clamped-24.png` | 输入 `24.5` → 钳制显示 `24.0`（真实运行） |
| `gain-warning-simulated.png` | **模拟**警告：`音量/增益暂未生效，正在重试` |
| `gain-settings-window-dark-simulated.png` | **模拟**深色主题（临时强制切换，用于验证深色资源） |

## 行为规则

### 自动连接

- 设备枚举完成后，对所有“自动连接 = 开”、未处于手动断开、未连接的设备启动自动连接；每台设备独立循环，但真正的 `OpenAsync` 由连接服务串行化（同一时刻只打开一台）。
- 默认每台设备自动连接为开；新配对设备默认也是开。设备“自动连接”开关状态保存在 `settings.json` 的 `autoConnectDisabledIds`（存关闭自动连接的设备 ID 列表）。
- 蓝牙链路已建立（或查询结果未知）：立即尝试；失败后按 **2 秒、4 秒、30 秒、60 秒、120 秒** 退避重试（之后维持 120 秒），直到成功、被手动断开、自动关闭或程序退出。
- 蓝牙链路未建立：先尝试唤醒（最多 3 次，间隔 **15 秒、45 秒**）；之后每 **10 秒** 查询一次链路，链路建立就重新连接；同时每 **5 分钟** 允许再尝试一次唤醒。
- 意外掉线（蓝牙掉线、手机走远等）：如果自动连接开且未被手动按住，约 **2 秒** 后重新进入自动连接流程。
- 手动断开、自动关闭、退出会立即取消正在等待的定时器和重试；不会出现“断开后又自己连上”。
- 自动重试失败时界面给出状态与原因（超时/被系统拒绝/未知失败等中文原因）；手机未解锁、未确认配对时不会强行成功，解锁/在蓝牙设置点一下电脑后可自动恢复或手动点“连接”。
- 重启程序或电脑：手动断开标记清空，自动开关与音量保留，自动连接重新开始。

### 手动断开（仅本次运行）

- 点“断开”或“全部断开”：先取消该设备的自动流程，再设置本次运行的手动断开标记，再断开连接。
- 手动断开标记**只保存在内存**：本次运行期间自动流程不碰它；重启程序/电脑后清空。
- “全部断开”对当前列表中所有设备生效：已连接的断开、连接中/等待的取消、未连接的也进入本次运行的手动断开状态（避免它们稍后在后台自动连回来）。
- “全部断开”可用条件：有任一设备已连接/连接中/断开失败，或有任一设备自动连接开且未被手动按住（包括等待中的设备）；否则禁用。
- 手动断开失败且连接仍存在：界面保持已连接并显示失败原因，手动断开标记保留，阻止后续自动重连。
- 重新点“连接”或把自动开关关→开：清除该设备的手动断开标记，恢复自动连接资格。

### 自动连接开关

- 关闭：取消该设备的自动流程；**不主动断开**已连接设备；不设置手动断开标记。之后掉线不会自动重连，但仍可手动连接。
- 打开：清除手动断开标记；若当前未连接，立即启动自动连接。
- 手动连接成功会清除该设备的手动断开标记；自动开关保持用户设定。手动连接失败不设置手动断开标记；如果自动开，仍由自动流程在后台重试。

### 重新连接（↻）

- 仅已连接时显示。点击后视为用户主动重建音频：清除手动断开标记 → 断开当前连接 → 立即重连；自动开关与音量不变。
- 用于“显示已连接但没声音”的手动恢复；不改系统静音标志，也不改系统总音量。

### 逐设备音量

- 范围 0–100%（内部 0.0–1.0），每台设备独立保存，默认 100%。拖动时即时更新界面并保存（可能做约 100–200 ms 防抖），同时应用到该设备对应的回环音频会话。
- 连接成功后、或连接后首次发现会话时应用保存的音量；会话消失后重新出现（切换输出、手机重新播放等）时重新应用。不持续每秒强制覆盖，避免和 Windows 音量合成器打架。
- 0% 时把回环会话音量设为 0；不修改会话静音标志，也不改系统主音量、其他应用音量或手机媒体音量。
- 如果暂时映射不到会话：音频仍按 Windows 默认会话音量播放；连接 **10 秒** 后界面显示 `音量/增益暂未生效，正在重试`，后台继续重试并记录日志；映射成功或状态变化后提示消失。
- 映射缓存失效条件：设备断开、会话消失、输出端点变化、会话标识变化；每次重新扫描所有活动渲染端点，不假设一定在默认端点上。
- 关闭窗口/切到后台不影响音量应用；音量服务独立于窗口存活。

### 逐设备增益（1.1.0）

- 每台设备可手动输入 **0.0–24.0 dB** 增益（默认 0.0，按 0.5 dB 步进），在设备卡片音量行下方的 `增益` 输入框中输入，按 Enter 或移出焦点提交；Esc 恢复当前值；空/非法输入恢复当前值；越界值钳制（如 24.5→24.0、-1→0.0）；`8,5`、`+8` 等写法可接受。
- 增益直接写入该设备 A2DP 接收端点的 `MasterVolumeLevel`（dB），只放大该设备音频；**不修改 Windows 系统主音量、其他应用或手机媒体音量**。
- 最终响度 = 端点增益（dB）+ 回环会话音量（0–100%）+ Windows 系统主音量；默认 `0 dB` + 滑块 100% 与原版一致。断开时仍可编辑并保存，下次连接/会话映射时应用。
- 手机音量键/绝对音量仍只影响 Windows 系统主音量，不会改端点增益（实测：手机键后端点保持 +12 dB、系统主音量 0.981→0.400）；因此手动增益在手机调音量后仍保持。
- 写入失败：增益与会话音量分别尝试应用；若至少一项未成功，记录日志、每轮重试，并显示 `音量/增益暂未生效，正在重试`，不会假装成功；恢复后提示消失。
- 端点增益在断开/退出后可能保留在 Windows 端点；下次连接/映射时按保存值重设。本程序不把增益归零（避免退出清理路径新增 COM 等待），仅在接收 A2DP 时生效。

### 电脑默认输出

- 手机声音从 Windows **当前默认输出**播放；工具不切换默认输出，也不支持每台设备选不同输出。
- 如果中途切换默认输出（扬声器 ↔ 耳机），Windows 可能重建会话；音量服务会重新映射并应用保存的每设备音量。

### 开机自启与启动

- 默认开启。实际状态以 Windows 为准：`HKCU\...\Run\BTAudioBridge` 存在且未被 `HKCU\...\Explorer\StartupApproved\Run\BTAudioBridge` 禁用（首字节 `0x03` 表示在“启动应用”中被禁用）。
- 启动时对账：设置想开、未被系统禁用、但 Run 缺失/指向旧路径 → 修正为当前 exe + `--minimized`；被系统禁用 → 尊重系统状态，界面开关显示为关，并把设置同步为关。
- 在界面/托盘里打开自启：写 Run（当前 exe + `--minimized`）并清除 `StartupApproved\Run` 的禁用值；关闭自启：删除 Run 与 `StartupApproved\Run` 值。若注册表写被策略/安全软件拦截，开关会回到实际状态并写日志，不会假装成功。
- 登录时以 `--minimized` 启动：只显示托盘，不弹窗口；手动双击/开始菜单启动：显示设置窗口。
- 单实例：`Local\BTAudioBridge.SingleInstance` 互斥量；第二次 `--minimized` 启动静默退出；第二次普通启动会让已有实例显示窗口后退出，不弹“已运行”对话框。
- 退出：托盘“退出”或 `--exit` → 取消自动流程、断开所有连接、释放音量服务、移除托盘图标、保存设置、写日志并正常退出（退出码 0）。
- 设置/日志立即保存，不依赖退出时保存；`SystemEvents.SessionEnding` 时也会尝试保存并清理。

## 设置与日志

- 设置：`%APPDATA%\BTAudioBridge\settings.json`
  ```json
  {
    "schemaVersion": 1,
    "startWithWindows": true,
    "autoConnectDisabledIds": [],
    "volumes": {
      "<设备 ID>": 0.65
    },
    "gains": {
      "<设备 ID>": 12.0
    }
  }
  ```
  - `startWithWindows`：默认 `true`；但界面显示以 Windows 实际状态为准（见“开机自启”）。
  - `autoConnectDisabledIds`：关闭了自动连接的设备 ID 列表；不在列表内的设备默认自动连接。
  - `volumes`：设备 ID → 0.0–1.0，缺省 1.0，读取时 clamp。
  - `gains`：设备 ID → 0.0–24.0 dB，缺省 0.0，写入/读取时 clamp 到 0–24 并按 0.5 dB 四舍五入；缺 `gains` 的旧版设置按 0 dB 加载。
  - 设置文件原子写入（临时文件 + 替换）；损坏/缺字段/显式 null 回退默认值，不影响启动；设备暂时消失不会清理其设置。保存失败只写日志，不阻断界面/退出。
- 日志：`%APPDATA%\BTAudioBridge\app.log`；单文件超过 **2 MB** 轮转为 `app.log.1`。记录启动/退出、设备发现/移除、连接/断开结果与失败原因（含自动重试的失败原因）、音量/增益映射（设备名、捕获端点 GUID、会话标识、目标/读回音量与 dB）、增益设置、启动项同步、设置/日志保存失败等。手动断开/自动开关等状态以界面与 `settings.json` 为准（不逐条写入日志）。**不记录音频内容**，不记录手机媒体信息。
- 托盘“打开日志”用系统默认编辑器打开日志文件（文件不存在时会先创建）。
- 卸载默认**保留**设置与日志；重装并首次启动后按保存的设置重建 Run（除非系统“启动应用”里仍禁用，或设置里开机自启为关）。

## 已知限制

1. **已连接但无声**：Windows 偶发“A2DP 已连接、手机在播放，但电脑没有输出”。首版不自动 mute/unmute 看门狗，也不自动重连；请在已连接状态下点行内 `↻`（重新连接）作为兜底。20:08 单设备、双设备及重启后均未复现；若后续复现，`↻` 能否恢复仍需记录。
2. **手机音量键 / 绝对音量**：不锁定、不改注册表；按手机音量键可能触发绝对音量，从而影响电脑系统主音量。用户实测“全部正常”；增益 spike 实测手机键后端点增益保持 +12 dB、系统主音量从 0.981 变到 0.400。其他手机/系统版本仍可能有绝对音量行为。本工具自己的每设备滑块/增益仍只作用于该设备（不改变手机媒体音量）。
3. **需先配对、手机可能需解锁/确认**：本工具不做配对/取消配对/设备搜索；配对与首次连接确认走 Windows 蓝牙设置。手机锁屏、未确认配对或未允许媒体音频时可能连不上；自动流程会退避重试，界面给出状态与原因，解锁手机/在蓝牙设置点一下电脑后可自动恢复或手动点“连接”。
4. **输出跟随默认输出**：手机声音只从 Windows 当前默认输出播放；工具不切换默认输出，也不支持每设备不同输出。切换默认输出/输出设备可能重建回环会话，音量/增益服务会重新映射并应用每设备音量与增益。用户实测默认输出切换“全部正常”（未记录具体设备/数值）；其他输出设备/驱动仍可能有差异。
5. **逐设备音量/增益依赖 Windows 回环会话映射**：通过“会话标识里的捕获端点 GUID → 设备拓扑 → A2DP 设备 ID”匹配。早期只读探针在红米上观察到该映射成立（会话显示名 `麦克风 (AIN's REDMI K80 Pro A2DP SNK)`）；用户已确认红米/双设备播放听感与滑块变化、1.1.0 增益真机通过，重启后两条会话均映射成功。其他设备/驱动与长期稳定性仍待观察。如果映射失败，界面会显示 `音量/增益暂未生效，正在重试`，不会假装成功；此时声音按 Windows 默认会话音量播放。
6. **未签名**：发布包 exe 未做代码签名，SmartScreen 可能提示未知发布者；首次运行需“更多信息 → 仍要运行”。不做自动更新。
7. **多设备真机范围**：设计时计划用小米 13 作第二台设备；用户实际提供 **OPPO Reno3 5G（ColorOS 12.1）** 替代。两台同时连接、各自独立音量、稳定同时播放、全部断开与重启程序后恢复均已真机验证。**Windows 级联限制**：断开/重连一台时系统会把另一台 A2DP 连接一起关闭（另一台手机会暂停媒体，需手动继续播放）；连接/重连切换瞬间可能出现短暂只有一台可听或断续。应用会按 BTAudioSink 的做法自动恢复被牵连的连接，但无法阻止手机端暂停或系统级联；若只想停一台而不影响另一台，把该设备滑块拉到 0%（会话静音）而不是点“断开”。**增益**：双设备独立增益的目标/调度由单元测试覆盖（使用两个独立假设备/端点，不是真实 OPPO 端点），但 1.1.0 的 OPPO 增益真机未重测（OPPO 在 21:00 已移除；用户本轮仅测红米）。详见验证报告与已知限制 15。
8. **仅 A2DP 媒体音频**：不含麦克风/免提/通话（HFP）、电量、编码显示、输出设备管理、均衡器；不做通用混音器；不调节其他应用/系统音量；不做多语言/主题自定义；不做账号/云同步/遥测/网络访问。
9. **平台限制**：Windows 10 2004+ / Windows 11 x64；需要支持 A2DP Sink 的蓝牙适配器；不支持仅 A2DP Source 的适配器。Unsupported 设备会显示“此设备不支持音频接收”。Windows 10 2004 以下不支持。
10. **低完整性/受控环境**：沙箱或安全策略禁止写 `%APPDATA%`、HKCU 或快捷方式时，应用仍能运行并按实际状态显示（开机自启显示关、设置/日志无法持久化）；此时无法验证开机自启、设置/日志持久化与快捷方式。请在普通桌面会话（正常完整性）使用/验证。
11. **`Uninstall.cmd` 的退出码与窗口**：安装目录里的 `Uninstall.cmd` 会在**新窗口**执行卸载并**立即返回 0**（仅表示已启动新窗口）；它**无法**用退出码报告成功/失败（失败显示在新窗口，新窗口默认等待 Enter 关闭）。发布包里的 `Uninstall.cmd` 在当前窗口同步执行并返回脚本退出码。自动化/脚本请直接调用 `scripts\uninstall.ps1`（同步执行并返回真实退出码：0 成功、非 0 失败）。`BTAUDIO_NO_PAUSE=1` 可跳过交互等待。`Uninstall.cmd` 新窗口的暂停/Enter 交互与默认卸载未由用户实测（可选未验证项）。
12. **安装器启动方式与自动化**：安装脚本通过 `Start-Process`（ShellExecute）分离启动应用，避免普通子进程继承安装器句柄/控制台/作业对象上下文；用户 20:22 重装后已确认关闭安装器窗口后托盘仍在、设置窗口可恢复。低完整性/受限环境（沙箱）中 ShellExecute 可能挂起，沙箱/自动化安装请加 `-NoLaunch` 后单独启动（`-NoLaunch` 只跳过启动，复制/快捷方式/自启项不变）。发布脚本会拒绝缺少 UTF-8 BOM 的 `install.ps1`/`uninstall.ps1`（Windows PowerShell 5.1 读取无 BOM 中文脚本会解析失败）；若手工编辑脚本请保留 BOM。
13. **未验证/未复现清单**：正常安装的默认卸载未由用户实测（可选；沙箱对自定义目录已验证卸载/数据保留/守卫）；OPPO 1.1.0 增益真机未重测；tooltip hover/实时主题切换/两设备同屏可见布局/自然映射失败警告仍建议目视复核（G3 非干扰 UIA 已覆盖主要输入路径，用户实际键入 12/24 dB 间接确认物理键盘）；手机音量键与默认输出切换用户报告“全部正常”但未量化；已连接但无声未复现；多设备断开/重连级联限制见第 15 条。其余红米单设备、正常安装/重装与托盘驻留、播放听感、双设备独立音量/稳定同时播放/全部断开/重启程序恢复、真实重启自启、托盘菜单与蓝牙设置启动、1.1.0 增益听感/手动输入/重启持久化均已真机/用户验证。详见“当前验证状态”与验证报告。
14. **增益上限/系统主音量/端点持久化**：增益 0–24 dB，直接设置 A2DP 接收端点（硬件支持到 +30 dB，本版按用户确认限制 24 dB）；**+24 dB 可能削波/失真**，建议从低到高试，无自动限幅。Windows 系统主音量与手机媒体音量仍线性影响最终响度；用户实测系统主音量 40% + 增益 12 dB 达到可用响度。增益写入端点在断开/退出后可能保留，本程序下次连接按保存值重设；不提供负增益（衰减用 0–100% 滑块），不改系统主音量。**使用建议：系统主音量可保持较低（如 40%），用每设备增益补足；若听到破音请降低该设备增益。**
15. **多设备断开/重连的 Windows 级联限制**：断开或重连一台 A2DP 设备时，Windows 会把同一适配器上的另一台连接一起关闭（日志出现 `Closed（系统联动）`）；本程序会自动恢复另一台连接，但手机端媒体通常已暂停，需要手动继续播放。稳定连接状态下两台可同时清晰播放（用户实测 60 秒），切换连接期间可能短暂只听到一台或断续。该行为来自 Windows A2DP Sink 的级联机制（BTAudioSink 也做同样的恢复），不属于逐设备音量计算错误；若只想停一台而不影响另一台，把该设备滑块拉到 0% 而不是点“断开”。
16. **拨号 / 微信语音通话的声音从手机发出（设计边界，不是增益/音量故障）**：本工具只接收 **A2DP 媒体音频**，不实现 HFP/SCO、麦克风或双向语音。通话时 Android 会走手机听筒/HFP，Windows 会关闭 A2DP（2026-12-20 日志：11:56:22 红米 A2DP 被系统 Closed，重连尝试返回 0x8007001F，通话结束后的 12:04:49 自动恢复并重新映射增益），因此通话声音不会通过本工具从电脑出来。可用方案：① **蜂窝电话**在电脑上接打请用 Windows「手机连接」（Phone Link；用户实测可接打蜂窝电话）；② **微信语音/视频**请在电脑上登录微信 Windows 版接打（本机已安装 `D:\Program Files\Weixin\Weixin.exe`，v4.2.2.7），Phone Link 不能转接微信通话；③ 蓝牙耳机通话由手机/耳机 HFP 负责，与本工具无关。详见 `docs/superpowers/verification/2026-12-20-call-audio-note.md`。

## 从源码构建

需要 **Windows 10 2004+ x64**、**.NET 10 SDK**（本次使用 10.0.405）与 **Windows PowerShell 5.1 或 PowerShell 7**。不需要 Visual Studio、Node.js 或 Python（生成图标才需要 Pillow，图标已提交）。

### 本地 `.tools`（可选，不提交）

仓库的构建脚本会从仓库根目录向上逐级查找 `.tools` 目录（也可用环境变量 `BTAUDIO_TOOLS` 指定）；找到本地 SDK 后自动设置 `DOTNET_ROOT`、`NUGET_PACKAGES`、`APPDATA`、`LOCALAPPDATA` 等进程内环境变量（不修改系统环境）。本次开发机的布局：

```text
<ancestor>\.tools\
  dotnet\dotnet.exe                    # .NET SDK 10.0.405（解压版）
  NuGet.Config                         # 只指向本地 nuget-feed 的离线源
  nuget-feed\                          # NAudio 3.3.0、Microsoft.Windows.SDK.NET.Ref 10.0.19041.57、
                                       # System.Numerics.Tensors 9.0.0，以及 win-x64 运行时包
                                       # （Microsoft.NETCore.App.Runtime.win-x64 10.0.16、
                                       #   Microsoft.WindowsDesktop.App.Runtime.win-x64 10.0.16、
                                       #   Microsoft.AspNetCore.App.Runtime.win-x64 10.0.16）
  nuget\、dotnet-home\、appdata\       # 构建缓存（自动创建）
```

- 没有本地 `.tools` 时，脚本回退到 `PATH` 上的 `dotnet` 与默认 NuGet 配置（nuget.org）；联网环境下可直接还原/发布。
- 离线环境：把所需包（含 win-x64 运行时包）放进 `.tools\nuget-feed`，并提供 `.tools\NuGet.Config` 指向它；自包含发布需要对应版本的 win-x64 运行时包（本项目用 10.0.16）。
- 沙箱/受限环境：脚本已带 `-m:1`、`-p:UseSharedCompilation=false` 以避开命名管道限制；普通环境同样可用。

### 常用命令

以下命令在仓库根目录执行（脚本兼容 Windows PowerShell 5.1 与 PowerShell 7；本次只在 Windows PowerShell 5.1 实测；若用 PowerShell 7，把 `powershell.exe` 换成 `pwsh` 并去掉 `-ExecutionPolicy Bypass` 即可）：

```powershell
# 还原 + 构建 Release（0 警告 / 0 错误）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1

# 构建 + 运行全部单元测试（不依赖手机；本次 99 通过 / 0 失败）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1

# 构建 + 生命周期 smoke（需要交互式桌面；低完整性沙箱会跳过 2 项写入检查）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\smoke.ps1

# 构建 + 自包含 win-x64 发布 + 复制安装/卸载脚本与随包文档 + 校验 + 生成 zip
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1
```

- `scripts\test.ps1 -Filter <名称>` 可只跑部分测试。
- `scripts\smoke.ps1` 可用 `-SkipBuild`、`-SkipExitTimeout`、`-ScreenshotDir <目录>`；它会先 `--exit` 掉已有实例，结束时再确保没有遗留进程（不强杀）。在正常完整性终端运行可覆盖 `app.log`/`settings.json` 与 HKCU Run 两项检查。
- `scripts\publish.ps1` 可加 `-SkipZip` 只生成 `dist\BTAudioBridge` 文件夹；可用 `-Configuration` 覆盖配置（默认 `Release`）。发布时会以 `-p:SatelliteResourceLanguages=zh-Hans` 只保留中文卫星资源（减小体积；其他语言运行时消息回退英文，不影响功能）。
- 构建产物：`src\BTAudioBridge\bin\Release\net10.0-windows10.0.19041.0\BTAudioBridge.exe`；发布产物：`dist\BTAudioBridge\` 与 `dist\BTAudioBridge-1.1.0-win-x64.zip`（`dist/` 已在 `.gitignore` 中，不提交）。
- 开发时直接运行构建产物会以该 exe 为准同步 HKCU Run（正常完整性会话下），这是预期的开发行为；正式安装/修复自启请运行发布包的 `Install.cmd`（或重新运行安装后的 exe）。

### 发布校验（`publish.ps1` 自动执行）

- 检查 `BTAudioBridge.exe`、`BTAudioBridge.dll`、`BTAudioBridge.Core.dll`、`BTAudioBridge.runtimeconfig.json`、`BTAudioBridge.deps.json`、`Assets\app.ico`、`NAudio.Wasapi.dll`、`NAudio.Core.dll`、`coreclr.dll`、`hostfxr.dll`、`hostpolicy.dll`、`System.Private.CoreLib.dll`，`Install.cmd`/`Uninstall.cmd`/`scripts\install.ps1`/`scripts\uninstall.ps1`，以及随包文档 `LICENSE`/`THIRD_PARTY_NOTICES.md`/`README.md`；
- 校验 `Assets\app.ico` 与源码图标 SHA-256 一致、随包文档与仓库同名文件 SHA-256 一致（MIT 合规：NAudio 与 .NET 运行时随包分发，`LICENSE`/`THIRD_PARTY_NOTICES.md` 必须随包且不漂移）、runtimeconfig 含 `includedFrameworks`（自包含）、deps 含 NAudio；
- 创建 zip（顶层目录 `BTAudioBridge-1.1.0-win-x64/`），再次打开 zip 校验关键条目（含 `LICENSE`、`THIRD_PARTY_NOTICES.md`、`README.md`）、条目数与发布文件数一致，并把完整条目清单写到 `dist\BTAudioBridge-1.1.0-win-x64.zip.contents.txt`。

本次构建结果：发布目录 **284 个文件 / 约 181.3 MB**；zip **284 个条目 / 约 71.7 MB**（压缩后）；目录结构为 264 个根文件（含 `LICENSE`、`THIRD_PARTY_NOTICES.md`、`README.md`、`Install.cmd`、`Uninstall.cmd` 等）+ `Assets/`（`app.ico`）+ `scripts/`（`install.ps1`、`uninstall.ps1`）+ `zh-Hans/`（中文卫星资源 17 个文件）。解压后运行 `Install.cmd`；安装后随包文档会随程序复制到安装目录。

### 项目结构

```text
src/BTAudioBridge/            # WPF 设置窗口 + 托盘/单实例/启动参数（exe）
src/BTAudioBridge.Core/       # 设备协调、A2DP 连接、逐设备音量、设置、启动注册、日志（无 UI 依赖，可单测）
tests/BTAudioBridge.Tests/    # 自研测试运行器与 99 个测试
tools/AudioProbe/             # 开发用只读/探测工具（--list / --open / --set-volume；不随发布包）
scripts/                      # build/test/smoke/publish/install/uninstall 脚本（Windows PowerShell 5.1）
Install.cmd / Uninstall.cmd   # 发布包入口（复制到发布包根）
.gitattributes                # *.cmd 强制以 CRLF 检出（cmd.exe 换行要求）
docs/superpowers/             # 设计文档、实施计划、验证截图/报告目录
dist/                         # 发布输出（.gitignore，不提交）
```

## 测试与验证

- **单元测试**（`scripts\test.ps1`）：99 个测试，覆盖设置读写/损坏回退/原子写、增益归一化与旧版设置兼容、会话标识解析与设备匹配、逐设备音量与端点增益服务（含映射失败/重试/写入失败去重警告/读回/独立应用）、自动连接协调器（自动开关、手动断开、全部断开、失败退避、设备移除、退出取消、延迟事件/级联恢复、每设备增益发布与持久化等，用可控时钟/假连接/延迟调度器）、启动注册对账、日志轮转等；不依赖真实手机。
- **生命周期 smoke**（`scripts\smoke.ps1`）：`--minimized` 无窗口常驻、第二次 `--minimized` 静默退出、第二次普通启动显示已有窗口、关闭窗口隐藏到托盘并可重新打开、`--exit` 返回 0 且进程退出、`--exit` 在互斥量被占用时约 10 秒后返回 2；并在可写用户目录时检查 `app.log` 内容、`settings.json` 有效性、HKCU Run 与启动状态同步。低完整性沙箱中后两项自动 SKIP。
- **安装/卸载（沙箱验证）**：见下文“脚本测试开关”；默认安装/驻留/开机自启/重启已由用户 20:08–20:45 在正常会话验证，默认卸载为可选未测项。
- **真机验证**（计划内验收项已完成，默认卸载/OPPO 增益可选未测）：已用真实红米验证自动连接、断开/重连、自动开关、手动断开 30 秒、全部断开 30 秒、关闭到托盘/第二次启动恢复、重启程序自动连接，以及滑块 30%/80% → 回环会话读回 0.300/0.800；用户已验证正常完整性安装/覆盖重装、安装器窗口关闭后托盘驻留、播放听感与滑块听感；红米 + OPPO Reno3 5G（替代小米 13）双设备已验证独立音量、稳定同时播放、全部断开与重启程序后恢复；真实重启（20:43）验证托盘自动启动无窗口、红米自动连接、OPPO 解锁后重试连接成功；用户确认托盘菜单/蓝牙设置、手机音量键与默认输出切换正常。**1.1.0 增益**：用户手动输入 12.0/24.0 dB 并改回 12.0；系统主音量 40% 下 8–12 dB 明显变响、够用、无破音，滑块仍可调；托盘退出重启后 12 dB 保留并自动应用；端点读回 12.00 dB。多设备“断开一台另一台不中断”受 Windows 级联限制（见已知限制 15）。证据与结论见 `docs/superpowers/verification/2026-12-15-bt-audio-bridge-verification.md` 与 `docs/superpowers/verification/2026-12-15-bt-audio-bridge-gain-verification.md`。

## 脚本测试开关

仅用于开发/沙箱/自动化验证，普通用户不需要：

| 脚本 | 开关 | 作用 |
|---|---|---|
| `install.ps1` | `-InstallDir <目录>` | 安装到指定目录，代替 `%LOCALAPPDATA%\Programs\BTAudioBridge`（只接受不存在、空目录或旧安装目录；拒绝含无关文件的目录、文件、驱动器根/系统目录、源码仓库、发布包、发布包根自身） |
| `install.ps1` | `-NoShortcuts` | 不创建开始菜单/桌面快捷方式 |
| `install.ps1` | `-NoStartup` | 安装脚本不预写 HKCU Run（应用启动后仍会按自身设置与系统实际状态同步自启项） |
| `install.ps1` | `-NoLaunch` | 只复制/建快捷方式/写自启项，不启动应用（沙箱/自动化：ShellExecute 在低完整性环境可能挂起；正常安装不要加） |
| `uninstall.ps1` | `-InstallDir <目录>` | 卸载指定目录（默认：由 `Uninstall.cmd` 传入、或从安装目录脚本位置推断、或 `%LOCALAPPDATA%\Programs\BTAudioBridge`）；目标为文件、受保护目录、发布包/源码或非安装目录时拒绝且不做任何改动 |
| `uninstall.ps1` | `-NoShortcuts` / `-NoStartup` | 跳过快捷方式 / HKCU 自启项清理 |
| `uninstall.ps1` | `-DataDir <目录>` | 用另一个数据目录验证“保留 / `-PurgeData`”逻辑（默认 `%APPDATA%\BTAudioBridge`；仅测试用）；与 `-PurgeData` 同用时要求目录同时含 `settings.json` 与 `app.log`/`app.log.1`，或目录名为 `BTAudioBridge` 且至少含其中一个 |
| `uninstall.ps1` | `-PurgeData` | 同时删除数据目录（设置与日志）；默认保留。只删除默认数据目录，或满足上述“明确是应用数据”条件的 `-DataDir`；受保护目录/与安装目录相同/非文件夹路径拒绝 |
| 两者（环境变量） | `BTAUDIO_NO_PAUSE=1` | 跳过 `Uninstall.cmd` 的暂停、安装失败暂停，以及 `Uninstall.cmd` 新窗口中卸载脚本的“按 Enter 关闭”等待 |
| `Uninstall.cmd`（内部） | `BTAUDIO_UNINSTALL_DIR` | 安装目录版 `Uninstall.cmd` 传给 `uninstall.ps1` 的目标目录（可被显式 `-InstallDir` 覆盖）；`-File` 直接调用脚本时不需要 |

- 安装目录内的 `Uninstall.cmd` 会切换到 `%TEMP%` 并在**新窗口**运行卸载（因为卸载会删除它自身），外层**立即返回 0 且不代表卸载结果**；发布包内的 `Uninstall.cmd` 同步执行并返回脚本退出码。自动化请直接调用 `scripts\uninstall.ps1`（同步、返回实际退出码；失败非零），例如：
  ```powershell
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "E:\path\to\BTAudioBridge\scripts\uninstall.ps1" -InstallDir "E:\path\to\install" -NoShortcuts -NoStartup
  ```
- 沙箱（低完整性）中不能写 `%LOCALAPPDATA%`、`%APPDATA%`、HKCU 或快捷方式，因此默认安装/卸载、快捷方式、HKCU Run、真实数据目录的验证在用户正常完整性会话完成（20:08 安装、20:22 重装、20:43 重启）。沙箱中在 `.tools\install-probe` 与 `.tools\install-probe-data` 上用 `-NoLaunch` 验证了安装/停旧实例/卸载/数据保留与清理路径；ShellExecute 分离启动与安装器窗口关闭后的驻留由用户重装确认，无法在沙箱验证。

## 许可与致谢

- 本项目以 **MIT** 许可发布，见 [LICENSE](LICENSE)。发布包与安装目录内均含 `LICENSE`、`THIRD_PARTY_NOTICES.md` 与 `README.md`（`publish.ps1` 复制并校验，`install.ps1` 随程序复制）。
- 第三方组件、版权与许可全文见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)：
  - [BTAudioSink](https://github.com/lonelifox/BTAudioSink)（MIT，Copyright (c) 2026 HB）：A2DP 连接管理（`AudioSinkService`）与蓝牙链路查询（`BluetoothLink`）改编来源；开机自启/托盘/设置的组织方式参考。
  - [AudioPlaybackConnector2](https://github.com/N0ahTM/AudioPlaybackConnector2)（MIT，Copyright (c) 2026 Noah Meyer）：逐设备回环会话映射思路参考；本项目用 C# + NAudio 重新实现，不复制其 C++ 代码。
  - [NAudio](https://github.com/naudio/NAudio)（MIT，Copyright 2008-2026 Mark Heath）：Core Audio 会话/端点/拓扑/音量访问（`NAudio.Wasapi` 3.3.0、`NAudio.Core` 3.3.0）。
  - 自包含发布包还包含 .NET 10 运行时（MIT）、`System.Numerics.Tensors` 9.0.0（MIT）与 `Microsoft.Windows.SDK.NET.Ref` 投影（Windows SDK 许可条款），详见 `THIRD_PARTY_NOTICES.md` 第 4 节。

感谢上述开源项目与 .NET 团队的工作。
