# NpsVolumeControl — 音量控制

把 Windows 的总音量变成岛上一格「喇叭 + 百分比」：光标悬在岛上滚滚轮就调，左键一键静音，右键展开是一张随身的音量合成器 —— 总音量滑块与静音按钮，加上每个正在发声的应用单独的音量与静音。

适合边看视频边微调、听歌时快速切静音、游戏里给某个程序单独降音量的人：光标往屏幕顶部一放一滚就完成，不用离开当前窗口。

| 项 | 值 |
| --- | --- |
| 插件标识 | `com.nps.volumecontrol` |
| 程序集 | `NpsVolumeControl.dll` |
| 宿主要求 | NotchPeninsula **1.9.3** 及以上 |
| 目标框架 | `net10.0-windows10.0.19041.0` |

## 主要能力

- **滚轮调音量**：光标停在岛上即可，逐格步进，岛内百分比与系统音量实时同步
- **左键静音**：一键切换，图标随状态变化
- **音量合成器**：右键展开后按应用分别调音量与静音，拖动滑块即时生效
- **刷新间隔可调**：默认 1 秒采样一次，可设为 300ms ~ 10s
- **忽略自身与 Rainmeter**：宿主自己的音频会话与 Rainmeter 音频皮肤不进合成器列表（避免互相干扰）

## 安装

1. 从[插件市场](https://nps.georgewu.top/market)搜索「音量控制」安装，或下载 `NpsVolumeControl.dll`；
2. 放进 NotchPeninsula 安装目录的 `plugins\` 文件夹；
3. 重启宿主。

## 文档

- 配置教程：<https://nps-plugins.yzhdemeng.dpdns.org/guide/volume>
- 更新日志：<https://nps-plugins.yzhdemeng.dpdns.org/changelog/volume>

## 从源码构建

```powershell
dotnet build -c Release --no-dependencies
```

需要 .NET 10 SDK，且先把宿主编译到 `bin\Release`。产物在 `bin\Release\net10.0-windows10.0.19041.0\NpsVolumeControl.dll`。

工程目录名为 `NpsVolumeControl`，程序集名同为 `NpsVolumeControl`（早期版本曾放在 `NpsTaskbarIsland` 目录下，故历史文档可能仍用旧路径）。

## 目录

```
src/            插件源码（音量探针、音频会话、滚轮钩子、组件、详情页）
tests/          探针工程
```

## 说明

本插件只通过宿主公开的插件契约交互，**不修改宿主任何源码**。宿主为开源项目：[GEORGEWWWU/NotchPeninsula](https://github.com/GEORGEWWWU/NotchPeninsula)。
