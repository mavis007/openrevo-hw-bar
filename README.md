# 硬件监控条 (hw-bar)

> OpenRevo 插件 · 把 CPU/GPU 温度、功耗、电池剩余与网络上下行塞进 Windows 11 任务栏右侧

```
┌──────────────────────────────────────────────────────────┐
│ ↑708K/s   CPU 64°C   GPU 48°C   整机 95W                 │
│ ↓575K/s   CPU 38W    GPU 57W    电池 AC                  │
└──────────────────────────────────────────────────────────┘
                    ↑ 嵌在「显示隐藏的图标」左边
```

---

## 目录

- [特性](#特性)
- [架构](#架构)
- [数据来源](#数据来源)
- [安装](#安装)
- [配置](#配置)
- [开发](#开发)
- [排错](#排错)
- [已知限制](#已知限制)

---

## 特性

| 特性 | 说明 |
|---|---|
| **双行紧凑** | 420×46 像素，两行堆叠，塞进 48px 任务栏 |
| **任务栏嵌入** | `SetParent` 挂到 `Shell_TrayWnd`，右边缘贴 `TrayNotifyWnd` 左边界 |
| **自动对齐** | 每秒重算一次，任务栏按钮增减、分辨率切换都会自动归位 |
| **断线自愈** | `explorer.exe` 重启后自动重新挂载 |
| **内容自适应宽度** | 前端测量内容宽度上报，窗口跟着伸缩 |
| **温度变色** | 70°C 橙色，85°C 红色 |
| **网速自动进位** | `B/s` → `K/s` → `M/s` → `G/s` |
| **电池双态** | 插电显示 `AC`，离电显示剩余 `2h15m` |
| **跟随主题** | 浅色主题深字，深色主题白字（`prefers-color-scheme`） |

---

## 架构

```
┌─────────────────────────────────────────────────┐
│                  OpenRevo 宿主                    │
│  ┌───────────────────────────────────────────┐   │
│  │   WebView2 前端 (index.html)               │   │
│  │   · 订阅 telemetry 事件                     │   │
│  │   · 每秒 XHR 拉 sidecar                    │   │
│  │   · 测量内容宽度 → /api/resize             │   │
│  └───────────────┬───────────────────────────┘   │
│                  │ HTTP 127.0.0.1:18945          │
│  ┌───────────────▼───────────────────────────┐   │
│  │   netmon2.exe (sidecar, 管理员权限)         │   │
│  │   · TcpListener HTTP 服务                  │   │
│  │   · 网络吞吐采样 (1s)                       │   │
│  │   · 电池 WMI 采样 (5s)                      │   │
│  │   · 任务栏守护线程 (1s)  ← Win32 API       │   │
│  └───────────────────────────────────────────┘   │
└─────────────────────────────────────────────────┘
```

### 为什么需要 sidecar

WebView2 前端运行在浏览器沙箱中，**无法访问 Win32 API**：

| 需求 | 浏览器能否做到 | 解决方式 |
|---|---|---|
| 读网卡收发字节 | ✗ | sidecar `NetworkInterface` |
| 读电池剩余时间 | ✗ | sidecar WMI `Win32_Battery` |
| `SetParent` 嵌入任务栏 | ✗ | sidecar Win32 P/Invoke |
| `SetWindowPos` 定位 | ✗ | sidecar Win32 P/Invoke |
| 读 CPU/GPU 温度功耗 | ✓（走 telemetry） | OpenRevo 原生 |

---

## 数据来源

| 指标 | 来源 | 说明 |
|---|---|---|
| CPU 温度 | `telemetry.cpu_temp` | OpenRevo 采样 EC |
| GPU 温度 | `telemetry.gpu_temp` | 需声明 `gpu_*` 才会采样 |
| CPU 功耗 | `telemetry.cpu_power_w` | CPU 封装功耗 |
| GPU 功耗 | `telemetry.gpu_power_w` | 独显核心功耗 |
| **整机功耗（插电）** | CPU + GPU 相加 | ⚠️ 近似值，不含屏幕/内存，比实际低 10~20W |
| **整机功耗（拔电）** | `root\wmi\BatteryStatus.DischargeRate` | ✅ ACPI 实测整机功率，准确 |
| 充电功率 | 同上 `ChargeRate` | 插电充电时可见 |
| 温度阈值 | 前端 `heatClass()` | 70°C 橙 / 85°C 红 |
| 电池剩余 | sidecar `Win32_Battery.EstimatedRunTime` | 充电时 WMI 返回哨兵值 71582788，已过滤为 -1 |
| 电池电量 | sidecar `EstimatedChargeRemaining` | 百分比 |
| 网络上下行 | sidecar `NetworkInterface.GetIPv4Statistics()` | 排除回环与隧道网卡 |

### 网络速度的坑

- 累加**所有** Up 状态的物理网卡（WiFi + 有线会一起算）
- 单位是**字节/秒**，前端除以 1024 显示
- 速率低于 512 B/s 显示 `0`，避免噪音抖动

---

## 安装

### 方式一：直接复制（推荐）

把本仓库的 `hw-bar` 文件夹整个复制到：

```
%APPDATA%\OpenRevo\plugins\hw-bar\
```

确认结构：

```
plugins\hw-bar\
├── manifest.json
├── index.html
└── server\
    └── netmon2.exe
```

### 方式二：从源码构建

需要 .NET Framework 4.x（Windows 自带，无需装 SDK）。在仓库根目录执行：

```powershell
.\build.ps1
```

编译产物输出到 `hw-bar\server\netmon2.exe`，然后按方式一复制。

### 目录结构

```
%APPDATA%\OpenRevo\plugins\hw-bar\
├── manifest.json
├── index.html
└── server\
    └── netmon2.exe
```

### 2. 启用插件

托盘图标 → OpenRevo 控制中心 → 插件 → 找到「硬件监控条」→ 启用。

首次启用后，sidecar 会被宿主自动拉起（`elevated: true` 以管理员权限运行）。

### 3. 验证

```powershell
# sidecar 是否在跑
Get-Process netmon2

# 端口是否监听
Get-NetTCPConnection -LocalPort 18945 -State Listen

# 接口自检
curl http://127.0.0.1:18945/api/all
# 期望: {"up":...,"down":...,"docked":true}
```

`docked: true` 表示守护线程已成功把挂件嵌入任务栏。

---

## 配置

### manifest.json 关键字段

```json
{
  "id": "hw-bar",
  "plugin_type": "widget",
  "window": {
    "width": 420,
    "height": 46,
    "transparent": true,
    "always_on_top": true,
    "skip_taskbar": true
  },
  "telemetry": {
    "desiredIntervalMs": 1000,
    "sensors": ["cpu_temp", "gpu_temp", "cpu_power_w", "gpu_power_w",
                "battery_level", "is_charging", "is_ac_online"]
  },
  "service": {
    "executable": "server/netmon2.exe",
    "port": 18945,
    "health_url": "http://127.0.0.1:18945/ping",
    "elevated": true,
    "auto_start": true
  }
}
```

**注意**：

- `elevated: true` 是 **SetParent 跨进程操作必需的**，改成 false 会导致嵌入失败（err=183）
- `width` 是初始值，实际宽度由前端测量后通过 `/api/resize` 动态调整
- `telemetry.sensors` 里**不声明 `gpu_*` 就不会采样 GPU**，独显可以保持 D3Cold 零功耗

### 样式调整

都在 `index.html` 的 `<style>` 里：

| 想改什么 | 找哪里 |
|---|---|
| 字号 | `#bar` / `.val` / `.lbl` / `.up,.down` 的 `font-size` |
| 字体 | `#bar` 的 `font-family` |
| 颜色 | `:root` 变量 + `@media (prefers-color-scheme: dark)` |
| 温度阈值 | `heatClass()` 函数里的 `70` / `85` |
| 网络死区 | `reportWidth()` 里的 `Math.abs(w - lastWidth) < 2` |

---

## 开发

### 源码位置

```
E:\OneDrive\DSH-workspace\openrevo-plugin\
├── src\NetMon.cs          ← sidecar 源码（带 XML 注释）
├── server\netmon2.exe     ← 编译产物
└── hw-bar\
    ├── manifest.json
    └── index.html
```

### 编译 sidecar

```powershell
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /target:exe /optimize+ `
        /out:server\netmon2.exe `
        /r:System.dll /r:System.Management.dll `
        src\NetMon.cs
```

**不需要 .NET SDK**，系统自带的 `csc.exe` 就够（.NET Framework 4.x）。

### 部署

```powershell
# 需要先停掉运行中的 sidecar（管理员权限）
Get-Process netmon2 | Stop-Process -Force

Copy-Item src\NetMon.cs 的产物 -> %APPDATA%\OpenRevo\plugins\hw-bar\server\
Copy-Item hw-bar\index.html  -> %APPDATA%\OpenRevo\plugins\hw-bar\
```

改完 `index.html` 不需要重启 OpenRevo，插件重载即可。
改 `manifest.json` 或 exe 则需要重载插件。

### HTTP 接口

| 路径 | 返回 |
|---|---|
| `/ping` `/health` | `{"ok":true}` |
| `/api/net` `/api/battery` `/api/all` | 完整 JSON |
| `/api/resize?w=<px>` | 调整挂件窗口宽度，宽度范围 120~1400 |

```json
{
  "up": 70835,
  "down": 575730,
  "totalUp": 681195317,
  "totalDown": 6448843970,
  "runtimeMin": -1,
  "percent": 98,
  "docked": true
}
```

`runtimeMin: -1` 表示无法估算（充电中或读取失败）。

---

## 项目结构

```
openrevo-hw-bar\
├── README.md              本文件
├── LICENSE                MIT
├── build.ps1              编译脚本（一键构建 + 校验）
├── src\
│   └── NetMon.cs          sidecar 源码（C#，含 XML 注释）
└── hw-bar\                可直接安装的插件目录
    ├── manifest.json      插件清单
    ├── index.html         WebView2 前端
    └── server\
        └── netmon2.exe    编译产物（伴随服务）
```

## 排错

### 挂件显示 `--`

**症状**：所有指标都是 `--`。

**原因**：telemetry 没接上。

**排查**：

```javascript
// 在 WebView2 开发者工具（F12）里执行
window.addEventListener('openrevo-telemetry', e => console.log(e.detail));
```

如果事件不触发，说明 OpenRevo 没有注册消费者。检查：

- `manifest.json` 的 `telemetry.enabled` 是否为 `true`
- `sensors` 数组是否包含所需字段
- 宿主版本是否 ≥ `min_host_version` (0.9.3)

### 网络速度一直是 0

**原因**：sidecar 没跑或接口不通。

**排查**：

```powershell
Get-Process netmon2
curl http://127.0.0.1:18945/api/all
```

如果进程不在，看 `server\netmon.log`：

```
[09:11:31] boot, port=18945
[09:11:31] listening 127.0.0.1:18945
```

没有 `listening` 行 → 端口被占用（换端口改 `manifest.json` 的 `service.port` 和 `index.html` 的 `API` 常量）。

### 挂件跑到屏幕中间 / 掉出任务栏

**原因**：守护线程没生效。

**排查**：

```powershell
curl http://127.0.0.1:18945/api/all | Select-String docked
```

如果 `docked: false` → 窗口标题对不上。检查 `NetMon.cs` 的 `_widgetTitle` 是否与 Excel 实际标题匹配。

**临时修复**：重启插件，守护线程会在 1 秒内重新挂载。

### 字体模糊

WebView2 在子窗口里的渲染缺陷。

**已尝试**：`text-rendering: auto`、Segoe UI Variable、Consolas、整数像素字号。

**如果仍然模糊**：这是 WebView2 子窗口合成的固有问题，官方方案是改用 Slint 原生渲染（需要编译）。

### 整机功耗卡住不动

**症状**：插拔电源后整机功耗数值不再变化。

**根因**：sidecar 里 `ManagementScope` 路径写成了 `@"\\.\root\wmi"`，会让 WMI 查询抛异常；异常被 `catch` 吞掉后，数据永远停在最后一次成功的值。

**正确写法**：

```csharp
var scope = new ManagementScope(@"root\wmi");
scope.Connect();
```

排查时先看日志有没有 `BATTERY_POWER ERR` —— sidecar 会记录 WMI 查询失败的原因。

### 端口冲突

```powershell
Get-NetTCPConnection -LocalPort 18945
```

如果被别的程序占用，改两处：

1. `manifest.json` → `service.port` 和 `health_url`
2. `index.html` → `var API = 'http://127.0.0.1:<新端口>/api/all'`

---

## 已知限制

1. **整机功耗是近似值** —— CPU+GPU 相加，不含屏幕/内存/主板功耗，比实际低 10~20W。要精确得读电池放电功率（`Win32_Battery.DesignVoltage × DischargeRate`），后续可加。
2. **Win11 任务栏布局不协作** —— XAML 渲染的任务栏不会给子窗口腾位置，宽度超了就会盖住程序按钮。所以内容宽度必须控制在 `托盘左边界 - 最后一个程序按钮右边界` 之内。
3. **explorer 重启会短暂闪烁** —— 守护线程 1 秒后自动恢复，期间挂件可能掉出来一瞬间。
4. **双电池机型只读第一块** —— `Win32_Battery` 查询里 `break` 掉了。
5. **网速是所有网卡之和** —— WiFi 和有线同时用时会叠加。

---

## 许可

个人使用，随意修改。

---

## 变更记录

| 版本 | 日期 | 变更 |
|---|---|---|
| 1.0.0 | 2026-12-01 | 初版，单行布局，C# sidecar，手动 dock |
| 1.1.0 | 2026-12-01 | 改双行堆叠，透明底跟随主题 |
| 1.2.0 | 2026-12-01 | sidecar 加入任务栏守护线程（1s 周期） |
| 1.3.0 | 2026-12-01 | 内容自适应宽度 + `/api/resize` 接口 |
| 1.4.0 | 2026-12-01 | 拔电时改用 ACPI 电池放电功率（准确整机功耗）；修复 `ManagementScope` 路径错误导致数据卡住；修复子窗口查找导致 `docked=false` |
| 1.5.0 | 2026-12-02 | 修复 `TrayNotifyWnd` 坐标不可信导致挂件被推到屏幕外（`-6490`）的问题，加入锚点有效性校验与位置钳制 |
| 1.6.0 | 2026-12-02 | 修复网速显示卡住：日志改队列异步落盘（请求路径不再同步写文件）、HTTP 请求移入线程池、正常请求不再逐条记日志、日志 512KB 轮转；前端连续 3 次失败显示 `--` 降级，成功即恢复 |
