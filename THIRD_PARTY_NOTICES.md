# 第三方组件与许可声明（Third-Party Notices）

蓝牙声桥（BTAudioBridge）以 MIT 许可发布（见根目录 [LICENSE](LICENSE)）。本项目在实现与打包时使用、改编或随包分发了下列第三方作品。各作品的版权归其各自作者所有，并按其各自的 MIT 许可（或其他所列许可）使用。

> 说明：以下“复用/改编说明”只描述本项目实际做的引用方式；未列出的组件或文件未被复制。打包产物为自包含的 win-x64 发布包，因此还包含 .NET 运行时与若干依赖库，见第 4 节。

---

## 1. BTAudioSink

- **项目：** BTAudioSink — <https://github.com/lonelifox/BTAudioSink>
- **许可：** MIT License
- **版权：** Copyright (c) 2026 HB
- **随包/源码中的复用方式：**
  - `src/BTAudioBridge.Core/Devices/AudioSinkService.cs` 改编自上游 `Services/AudioSinkService.cs`：保留多设备连接、串行 `OpenAsync`、联动恢复、`_gate` 保护 `_live`、安全释放（`Dispose` 后绝不读取 `State`）等安全规则；按本项目的模型、日志与接口做了删改。
  - `src/BTAudioBridge.Core/Devices/BluetoothLink.cs` 改编自上游 `Services/BluetoothLink.cs`：蓝牙链路查询（ContainerId / MAC 回退、`IsConnected` 判定）按本项目的 `BluetoothLinkState` 与日志接口调整。
  - 开机自启（`StartupManager` / `RegistryStore`）与托盘/设置交互的组织方式参考了上游项目的实现思路；相关代码按本项目接口重写。
  - 未复制上游的界面、设备详情、电量、编码、输出设备选择、语言切换等无关功能。
- **许可文本（上游 LICENSE）：**

```text
MIT License

Copyright (c) 2026 HB

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

---

## 2. AudioPlaybackConnector2

- **项目：** AudioPlaybackConnector2 — <https://github.com/N0ahTM/AudioPlaybackConnector2>
- **许可：** MIT License
- **版权：** Copyright (c) 2026 Noah Meyer
- **引用方式：**
  - 逐设备音量所依赖的“回环音频会话 → 捕获端点 GUID → 设备拓扑 → A2DP 设备 ID”映射思路，参考了上游 `WindowsAudioStreamPlatform.cpp` 的实现。
  - 本项目**没有复制其 C++ 实现**；该映射用 C# 配合 NAudio 重新实现（`src/BTAudioBridge.Core/Audio/`：`SessionIdentifierParser`、`AudioDeviceMatcher`、`CoreAudioSessionSource`、`CoreAudioSessionBinding`、`DeviceVolumeService`）。
- **许可文本（上游 LICENSE）：**

```text
MIT License

Copyright (c) 2026 Noah Meyer

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

---

## 3. NAudio

- **项目：** NAudio — <https://github.com/naudio/NAudio>
- **许可：** MIT License
- **版权：** Copyright 2008-2026 Mark Heath（上游仓库 LICENSE 的版权行；NuGet 包元数据为 `© Mark Heath 2026`）
- **使用的包：** `NAudio.Wasapi` 3.3.0、`NAudio.Core` 3.3.0（通过 NuGet 引用；自包含发布包内含 `NAudio.Wasapi.dll`、`NAudio.Core.dll`）。
- **用途：** 访问 Windows Core Audio：枚举渲染端点与音频会话、读取会话标识、设备拓扑、`ISimpleAudioVolume` 读写回环会话音量；不修改系统总音量、不修改会话静音标志。
- **许可文本（上游 LICENSE）：**

```text
MIT License

Copyright 2008-2026 Mark Heath

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

---

## 4. 随自包含发布包分发的其他组件

发布包 `dist/BTAudioBridge-1.0.0-win-x64.zip` 是 win-x64 自包含发布：目标机器无需预装 .NET。因此包内还包含下列由 .NET SDK / NuGet 带入的组件（本项目未修改它们）：

| 组件 | 版本 | 版权 / 许可 | 说明 |
|---|---|---|---|
| .NET 运行时：`Microsoft.NETCore.App`、`Microsoft.WindowsDesktop.App`（含 WPF/WinForms 运行时） | 10.0.16（win-x64 运行时包） | © Microsoft Corporation；MIT | 自包含运行时（`coreclr.dll`、`hostfxr.dll`、`System.*.dll`、`PresentationFramework.dll` 等）。.NET 运行时以 MIT 许可发布：<https://github.com/dotnet/runtime/blob/main/LICENSE.TXT> |
| `System.Numerics.Tensors` | 9.0.0 | © Microsoft Corporation；MIT | `NAudio.Wasapi` 3.3.0 的传递依赖；包内为 `System.Numerics.Tensors.dll`。许可：<https://licenses.nuget.org/MIT> |
| `Microsoft.Windows.SDK.NET.Ref`（`Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll`） | 10.0.19041.57 | © Microsoft Corporation | WinRT 投影（`Windows.Media.Audio.AudioPlaybackConnection`、`Windows.Devices.*`）。该 NuGet 包声明按 Microsoft Windows SDK 许可条款分发：<https://aka.ms/WinSDKLicenseURL> |

上述 .NET 运行时、`System.Numerics.Tensors` 与 NAudio 同样采用 MIT 许可；其许可全文与第 3 节所附 MIT 文本一致（版权行为各自作者）。`Microsoft.Windows.SDK.NET.Ref` 的许可条款以 Microsoft 的 Windows SDK 许可为准。

---

## 5. 致谢

感谢 BTAudioSink、AudioPlaybackConnector2、NAudio 以及 .NET 团队的开源工作；本项目对 Windows A2DP 接收与逐设备回环会话音量的实现建立在这些项目的经验与基础之上。
