# 细雨特效 · Rain

[![Build](https://img.shields.io/github/actions/workflow/status/zhao-heng-sheng/rain/build.yml?label=build)](https://github.com/zhao-heng-sheng/rain/actions/workflows/build.yml) [![Release](https://img.shields.io/github/v/release/zhao-heng-sheng/rain?color=0284c7)](https://github.com/zhao-heng-sheng/rain/releases/latest) [![License](https://img.shields.io/github/license/zhao-heng-sheng/rain?color=84cc16)](LICENSE) [![Demo](https://img.shields.io/badge/demo-online-0ea5e9)](https://zhao-heng-sheng.github.io/rain/) [![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078d4)](https://github.com/zhao-heng-sheng/rain/releases/latest)

把窗户擦在桌面上：雨丝斜着落下，水珠在"玻璃"上走走停停地蜿蜒，屏幕底部积起一潭水，雨点落下打出涟漪，偶尔一道闪电把水面照亮。

纯 Win32 分层窗口 + DirectComposition / Direct2D 渲染，无 WPF、无 WinForms、无 Electron。

![桌面实拍：默认参数下的细雨与底部积水](docs/screenshot.jpg)

> **在线演示（浏览器直接玩，无需安装）**：https://zhao-heng-sheng.github.io/rain/

## 特性

- **细雨而不是暴雨**：默认参数是给办公桌用的——雨丝细、透明度低、带一阵一阵的风偏，靠前景的更快更长
- **水面从干到满慢慢涨**：启动时底部只有一层薄水，雨让它一点点漫上来，涨到设定高度后维持；调小积水它会慢慢退回去
- **落在窗沿上会打圈**：每一滴雨打在窗口上沿，都会在那条边上溅开一个扁扁的水环，窗口顶部同时挂一层薄水膜
- **玻璃水流**：水珠在"玻璃"上挂住、聚集、偶尔下滑，滑过留下水痕
- **地面积水**：水面高光、边缘波浪，雨点落水打出扩散的涟漪环
- **闪电**：偶发闪光 + 树枝状闪电（默认关闭，办公场景用不上）
- **鼠标搅水**：光标划过水面推开波浪、泛起水花
- **托盘常驻**：右键托盘图标打开设置，参数实时生效并持久化
- **低占用**：1920×1080 默认参数下约 **15% 单核**、内存 ~63 MB，24 fps；刻意不做满帧，办公机风扇不会响

## 快速开始

1. 运行 `dist\细雨特效.exe`（需要 .NET Framework 4.8，`dist` 里已附带 SharpDX 运行库）
2. 托盘出现雨丝图标后，右键 → 设置

## 从源码构建

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

产物输出到 `dist\细雨特效.exe`，SharpDX 的 dll 从 `lib\` 复制过去。

## 参数

| 设置 | 范围 | 默认 | 说明 |
| --- | --- | --- | --- |
| 雨丝数量 | 300–4200 | 450 | 每百万平方 DIP 的雨丝数，按屏幕面积缩放 |
| 下落速度 | 1–5 | 2 | 基础下落速度 |
| 雨丝长度 | 1–6 | 2 | 每根雨丝的拖尾长度 |
| 风力 | 0–100 | 16 | 稳定侧风强度 |
| 阵风强度 | 0–100 | 18 | 周期性阵风的强弱与频率 |
| 玻璃水流 | 0–100 | 55 | 水珠挂在玻璃上并下滑的密度 |
| 地面积水 | 0–100 | 48 | 底部水面高度（慢慢涨到这个值） |
| 水滴大小 | 1–5 | 2 | 雨丝粗细与水珠半径 |
| 水面涟漪 | 开/关 | 开 | 雨点落水扩散出环形波纹 |
| 闪电 | 开/关 | 关 | 偶发闪光并把水面照亮 |
| 鼠标搅水 | 开/关 | 开 | 光标划过积水面推开波浪 |

## 技术实现

- **窗口**：`WS_EX_NOREDIRECTIONBITMAP | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW`，DirectComposition 视觉树悬挂在桌面上，鼠标穿透、不进 Alt+Tab
- **渲染**：Direct2D；雨丝是逐条线段（单笔描边 + 仅在最近层叠光晕），水珠与涟漪是小圆，水面是一条低频折线几何 + 两次描边
- **帧率**：渲染循环按 24 fps 节流，模拟仍按 1/60 s 定步长推进，观感是"慢雨"而不是掉帧
- **模拟**：CPU 定步长，雨丝/水珠/溅射全部对象池化；阵风用一维值噪声，闪电用泊松式随机触发
- **健壮性**：单实例、显示器变化重建、DWM 状态变化重建、关屏暂停

## 目录

```
src/
  Program.cs              进程装配：托盘、单实例、消息循环、每屏一个 overlay
  GpuRainOverlayWindow.cs 分层窗口 + D2D 渲染
  RainEngine.cs           雨丝、玻璃水流、积水与涟漪、闪电、鼠标搅水
  RainSettings.cs         参数模型与单位换算、配置持久化
  SettingsWindow.cs       自绘设置面板
  GpuContext.cs           D3D11 / DXGI / D2D / DirectComposition 的设备装配
  Native*.cs              Win32 P/Invoke
docs/                     演示页与截图
lib/                      SharpDX 程序集
```

## 更新日志

### v1.1.0 — 办公场景柔和版

- 默认值整体柔化：雨丝数量 1400 → 450、速度 3 → 2、长度 3 → 2、风力 32 → 16、阵风 45 → 18，闪电默认关闭
- 雨丝透明度大幅下调，只有最前一层带光晕；每条雨丝改为单笔描边
- 积水改为**渐涨**：从目标高度的 12% 开始，每秒涨约 0.4% 屏高
- 雨点落在窗口上沿改为**每滴都建涟漪环**（深蓝色、扁椭圆），并在窗口顶边挂一层水膜
- 水珠高光与水花透明度下调，去掉了刺眼的白点
- 帧率 60 → 24 fps；水面几何采样从 0.2 DIP 放宽到 8 DIP，去掉一次整屏填充
- 实测 1920×1080 默认参数：单核 **~15%**（优化前 90% 以上），内存 ~63 MB

### v1.0.0 — 首个版本

- 雨丝、玻璃水流、地面积水、涟漪、闪电、鼠标搅水、托盘设置

## License

MIT © 2026 zhao-heng-sheng

---

## 同系列

- 🍂 [落叶特效 · Leaves](https://github.com/zhao-heng-sheng/leaves) — 同一套分层窗口骨架做的秋天版：六种叶形、五套季节配色、按窗口堆出会塌陷的叶堆
