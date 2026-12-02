// ============================================================================
//  NetMon.cs —— OpenRevo「硬件监控条」伴随服务 (sidecar)
// ----------------------------------------------------------------------------
//  职责：
//    1. 采样网络吞吐量（上行 / 下行字节速率）
//    2. 采样电池剩余时间与电量百分比（WMI Win32_Battery）
//    3. 通过本地 HTTP (127.0.0.1:18945) 把数据提供给 WebView2 前端
//    4. 守护挂件窗口，把它嵌入 Windows 任务栏并保持对齐
//
//  为什么需要这个进程：
//    WebView2 前端跑在浏览器沙箱里，无法调用 Win32 API，
//    既读不到网卡计数器，也无法 SetParent / SetWindowPos。
//    这些能力只能由一个原生进程代理，即本文件。
//
//  编译（.NET Framework 4.x，无需 SDK）：
//    csc.exe /target:exe /optimize+ /out:netmon2.exe ^
//            /r:System.dll /r:System.Management.dll NetMon.cs
//
//  调用方：OpenRevo 插件 manifest 的 service 字段（elevated=true）
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Management;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
using System.Globalization;

namespace NetMon
{
    /// <summary>
    /// 伴随服务主类：网络采样 + 电池采样 + 任务栏守护 + 本地 HTTP 接口。
    /// </summary>
    class Program
    {
        // --------------------------------------------------------------------
        // 网络采样状态
        // --------------------------------------------------------------------
        /// <summary>上一轮累计接收字节数，用于计算差分速率</summary>
        static long _lastRx = 0;
        /// <summary>上一轮累计发送字节数</summary>
        static long _lastTx = 0;
        /// <summary>上一轮采样时间戳</summary>
        static DateTime _lastTime = DateTime.Now;
        /// <summary>当前下行速率（字节/秒）</summary>
        static double _rxSpeed = 0;
        /// <summary>当前上行速率（字节/秒）</summary>
        static double _txSpeed = 0;
        /// <summary>开机以来累计接收字节数</summary>
        static long _totalRx = 0;
        /// <summary>开机以来累计发送字节数</summary>
        static long _totalTx = 0;

        // --------------------------------------------------------------------
        // 电池采样状态
        // --------------------------------------------------------------------
        /// <summary>预计剩余可运行时间（分钟）。-1 表示无法估算（充电中或读取失败）</summary>
        static int _battRuntime = -1;
        /// <summary>
        /// 电池剩余电量百分比
        /// </summary>
        static int _battPercent = -1;

        // --------------------------------------------------------------------
        // 整机功耗状态（来自 root\wmi\BatteryStatus）
        // --------------------------------------------------------------------
        /// <summary>放电功率（毫瓦）。-1 表示读取失败</summary>
        static int _dischargeMw = -1;
        /// <summary>充电功率（毫瓦）</summary>
        static int _chargeMw = 0;
        /// <summary>是否接着交流电</summary>
        static bool _powerOnline = true;
        /// <summary>当前是否处于放电状态</summary>
        static bool _discharging = false;
        /// <summary>满电容量（毫瓦时），用于估算续航</summary>
        static int _fullCapacityMwh = -1;
        /// <summary>剩余容量（毫瓦时）</summary>
        static int _remainingMwh = -1;

        /// <summary>保护跨线程共享采样数据的锁</summary>
        static readonly object _lock = new object();

        // --------------------------------------------------------------------
        // Win32 P/Invoke 声明
        // --------------------------------------------------------------------
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindowW(string cls, string title);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string title);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int max);

        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr h, out RECT r);

        [DllImport("user32.dll")]
        static extern IntPtr GetParent(IntPtr h);

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetParent(IntPtr child, IntPtr parent);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        static extern int GetWindowLongW(IntPtr h, int idx);

        [DllImport("user32.dll", SetLastError = true)]
        static extern int SetWindowLongW(IntPtr h, int idx, int val);

        [DllImport("user32.dll")]
        static extern bool IsWindow(IntPtr h);

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumProc cb, IntPtr l);

        delegate bool EnumProc(IntPtr h, IntPtr l);

        /// <summary>窗口矩形（屏幕坐标）</summary>
        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        // --------------------------------------------------------------------
        // Win32 常量
        // --------------------------------------------------------------------
        /// <summary>GetWindowLong / SetWindowLong 的样式索引</summary>
        const int GWL_STYLE   = -16;
        /// <summary>WS_CHILD：子窗口样式，嵌入任务栏必需</summary>
        const int WS_CHILD    = 0x40000000;
        /// <summary>WS_POPUP：顶层弹出样式，嵌入前必须去掉</summary>
        const int WS_POPUP    = unchecked((int)0x80000000);

        const uint SWP_NOSIZE     = 0x0001;
        const uint SWP_NOMOVE     = 0x0002;
        const uint SWP_NOZORDER   = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_SHOWWINDOW = 0x0040;

        // --------------------------------------------------------------------
        // 挂件窗口定位
        // --------------------------------------------------------------------
        /// <summary>挂件窗口标题关键字（OpenRevo 自动生成为「OpenRevo - 硬件监控条」）</summary>
        static string _widgetTitle = "硬件监控条";

        /// <summary>挂件窗口句柄缓存，避免每秒全量枚举</summary>
        static IntPtr _cachedWidget = IntPtr.Zero;

        /// <summary>日志文件路径（静态，供异常处理使用）</summary>
        static string _logPath = null;

        // --------------------------------------------------------------------
        // 异步日志
        // --------------------------------------------------------------------
        // 为什么不用 File.AppendAllText 直接写：
        //   旧实现是同步写盘，且排在 HTTP 响应之前。磁盘一忙（杀毒、OneDrive
        //   同步）就会把响应拖到 2 秒超时之外，前端于是冻在上一帧 —— 这正是
        //   「网速显示卡住」的根因之一。现在改为入队 + 后台线程批量落盘，
        //   请求路径上只做一次内存操作。

        /// <summary>待写日志条目队列</summary>
        static readonly Queue<string> _logQueue = new Queue<string>();
        /// <summary>保护日志队列的锁</summary>
        static readonly object _logLock = new object();
        /// <summary>唤醒写盘线程的自动事件</summary>
        static readonly AutoResetEvent _logSignal = new AutoResetEvent(false);

        /// <summary>累计处理的 HTTP 请求数</summary>
        static long _reqCount = 0;
        /// <summary>累计错误数</summary>
        static long _errCount = 0;

        /// <summary>日志文件超过该大小后轮转，防止无限增长</summary>
        const long LOG_MAX_BYTES = 512 * 1024;

        /// <summary>
        /// 追加一条日志（仅入队，不碰磁盘）。正常请求不再逐条记录，
        /// 只记启动、错误与每分钟心跳，避免日志噪音与写盘压力。
        /// </summary>
        static void LogLine(string msg)
        {
            lock (_logLock)
            {
                // 队列失控保护：极端情况下宁可丢弃最旧的
                if (_logQueue.Count > 2000) _logQueue.Dequeue();
                _logQueue.Enqueue("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg);
            }
            _logSignal.Set();
        }

        /// <summary>
        /// 日志写盘线程：积攒的条目批量落盘，按大小轮转。
        /// </summary>
        static void LogWriterLoop()
        {
            var sb = new StringBuilder();
            while (true)
            {
                try
                {
                    _logSignal.WaitOne(1000);

                    string batch = null;
                    lock (_logLock)
                    {
                        if (_logQueue.Count > 0)
                        {
                            sb.Length = 0;
                            while (_logQueue.Count > 0)
                                sb.Append(_logQueue.Dequeue()).Append(Environment.NewLine);
                            batch = sb.ToString();
                        }
                    }

                    if (batch != null && _logPath != null)
                        File.AppendAllText(_logPath, batch);

                    // --- 轮转 ---
                    if (_logPath != null)
                    {
                        var fi = new FileInfo(_logPath);
                        if (fi.Exists && fi.Length > LOG_MAX_BYTES)
                        {
                            string bak = _logPath + ".old";
                            try { if (File.Exists(bak)) File.Delete(bak); } catch { }
                            try { File.Move(_logPath, bak); } catch { }
                            File.WriteAllText(_logPath,
                                "[" + DateTime.Now.ToString("HH:mm:ss") + "] rotated" + Environment.NewLine);
                        }
                    }
                }
                catch { /* 日志线程自身绝不允许崩溃 */ }
            }
        }

        // ====================================================================
        //  网络采样
        // ====================================================================

        /// <summary>
        /// 采样一次网络吞吐量。
        /// 遍历所有已启用的物理网卡（排除回环与隧道），累加收发字节数，
        /// 与上一轮做差分并除以时间间隔，得到字节/秒速率。
        /// </summary>
        /// <summary>上一次记录网卡采样异常的时间，用于限频</summary>
        static DateTime _lastNetErrLog = DateTime.MinValue;

        static void SampleNet()
        {
            try
            {
                long rx = 0, tx = 0;
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;

                    var t = ni.NetworkInterfaceType;
                    // Loopback 与 Tunnel 不参与统计，否则会污染结果
                    if (t == NetworkInterfaceType.Loopback || t == NetworkInterfaceType.Tunnel) continue;

                    try
                    {
                        var s = ni.GetIPv4Statistics();
                        rx += s.BytesReceived;
                        tx += s.BytesSent;
                    }
                    catch { }
                }

                var now = DateTime.Now;
                double dt = (now - _lastTime).TotalSeconds;

                lock (_lock)
                {
                    // dt > 0.2 防止首帧或异常调用导致除零 / 爆值
                    // _lastRx > 0 表示已有基准值，首轮只记录不计算
                    if (dt > 0.2 && _lastRx > 0)
                    {
                        _rxSpeed = (rx - _lastRx) / dt;
                        _txSpeed = (tx - _lastTx) / dt;
                        // 网卡重置或计数器回绕时可能出现负值，钳到 0
                        if (_rxSpeed < 0) _rxSpeed = 0;
                        if (_txSpeed < 0) _txSpeed = 0;
                    }

                    _lastRx = rx; _lastTx = tx;
                    _totalRx = rx; _totalTx = tx;
                    _lastTime = now;
                }
            }
            catch (Exception ex)
            {
                // 不再静默：限频记录，30 秒内最多一条，避免日志刷屏
                Interlocked.Increment(ref _errCount);
                var now = DateTime.Now;
                if ((now - _lastNetErrLog).TotalSeconds >= 30)
                {
                    _lastNetErrLog = now;
                    LogLine("NET ERR " + ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        // ====================================================================
        //  电池采样
        // ====================================================================

        /// <summary>
        /// 通过 WMI 读取电池剩余时间与电量。
        /// 注意：Win32_Battery.EstimatedRunTime 在充电状态下会返回 71582788 (0x04444444)
        /// 这类哨兵值，必须过滤为 -1，否则前端会显示「136 年」。
        /// </summary>
        static void SampleBattery()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT EstimatedRunTime, EstimatedChargeRemaining FROM Win32_Battery"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        object rt  = mo["EstimatedRunTime"];
                        object pct = mo["EstimatedChargeRemaining"];

                        if (rt != null)
                        {
                            int v = Convert.ToInt32(rt);
                            // 超过 10000 分钟（约 7 天）视为无效哨兵值
                            _battRuntime = (v > 10000 || v <= 0) ? -1 : v;
                        }
                        if (pct != null) _battPercent = Convert.ToInt32(pct);
                        break; // 双电池机型也只取第一块
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 采样整机功耗（来自 ACPI 电池接口 root\wmi\BatteryStatus）。
        ///
        /// 为什么不用 Win32_Battery：那上面 DischargeRate / CurrentVoltage
        /// 在本机全是 null，读不到。而 root\wmi\BatteryStatus 由 ACPI 驱动
        /// 直接提供，数值单位是毫瓦（mW），精度远高于 CPU+GPU 相加的估算。
        ///
        /// 注意：插着电源且充满时 DischargeRate = 0，这是正常的；
        /// 只有真正靠电池运行时这个值才有意义。
        /// </summary>
        static void SampleBatteryPower()
        {
            try
            {
                // 注意：路径必须写成 "root\wmi"，不能写成 "\\.\root\wmi"
                // 后者在部分系统上会让 ManagementObjectSearcher 直接抛异常，
                // 异常被吞掉后就表现为「数据永远停在旧值」。
                var scope = new ManagementScope(@"root\wmi");
                scope.Connect();

                using (var searcher = new ManagementObjectSearcher(
                    scope,
                    new ObjectQuery("SELECT DischargeRate,ChargeRate,PowerOnline,Discharging,Charging,RemainingCapacity,Voltage FROM BatteryStatus")))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        int dRate = 0, cRate = 0;
                        bool online = true, discharging = false;

                        if (mo["DischargeRate"] != null) dRate = Convert.ToInt32(mo["DischargeRate"]);
                        if (mo["ChargeRate"]    != null) cRate = Convert.ToInt32(mo["ChargeRate"]);
                        if (mo["PowerOnline"]   != null) online = Convert.ToBoolean(mo["PowerOnline"]);
                        if (mo["Discharging"]   != null) discharging = Convert.ToBoolean(mo["Discharging"]);
                        if (mo["RemainingCapacity"] != null) _remainingMwh = Convert.ToInt32(mo["RemainingCapacity"]);

                        _dischargeMw = dRate;
                        _chargeMw    = cRate;
                        _powerOnline = online;

                        // 以 PowerOnline 为权威判断：
                        // 接交流电时即使 Discharging 报 true 也不采信（真机上出现过这种矛盾数据）
                        _discharging = (!online) && discharging;

                        break; // 双电池只取第一块
                    }
                }

                // 满电容量要单独查，BatteryStatus 里没有这个字段
                using (var s2 = new ManagementObjectSearcher(
                    scope,
                    new ObjectQuery("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity")))
                {
                    foreach (ManagementObject mo in s2.Get())
                    {
                        if (mo["FullChargedCapacity"] != null)
                            _fullCapacityMwh = Convert.ToInt32(mo["FullChargedCapacity"]);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                // 查询失败必须留痕，否则只会表现为「数字卡住不动」
                LogLine("BATTERY_POWER ERR: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ====================================================================
        //  任务栏守护
        // ====================================================================

        /// <summary>
        /// 查找挂件窗口句柄。
        ///
        /// 关键点：挂件一旦被 SetParent 到任务栏，就变成 **子窗口**，
        /// 而 EnumWindows 只枚举顶层窗口，此时会「看不见」它。
        /// 所以查找分三级：
        ///   1. 缓存命中 —— 句柄有效且仍是窗口，直接复用
        ///   2. 顶层枚举 —— 窗口尚未嵌入时走这条
        ///   3. 任务栏子窗口遍历 —— 窗口已嵌入时的兜底
        /// </summary>
        static IntPtr FindWidget()
        {
            // --- 1. 缓存校验 ---
            if (_cachedWidget != IntPtr.Zero && IsWindow(_cachedWidget))
            {
                // 已经是子窗口（嵌入状态），无需再校验标题
                if (GetParent(_cachedWidget) != IntPtr.Zero) return _cachedWidget;

                // 顶层窗口，校验标题防止句柄被复用后指向错误窗口
                var sb0 = new StringBuilder(256);
                GetWindowTextW(_cachedWidget, sb0, 256);
                if (sb0.ToString().Contains(_widgetTitle)) return _cachedWidget;
            }

            _cachedWidget = IntPtr.Zero;

            // --- 2. 顶层窗口枚举 ---
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                var sb = new StringBuilder(256);
                GetWindowTextW(h, sb, 256);
                if (sb.ToString().Contains(_widgetTitle))
                {
                    _cachedWidget = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            if (_cachedWidget != IntPtr.Zero) return _cachedWidget;

            // --- 3. 任务栏子窗口遍历（已嵌入状态）---
            IntPtr tray = FindWindowW("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero)
            {
                IntPtr child = FindWindowExW(tray, IntPtr.Zero, null, null);
                int guard = 0;
                while (child != IntPtr.Zero && guard++ < 200)
                {
                    // 跨进程子窗口的 GetWindowTextW 可能拿不到标题，
                    // 所以额外用尺寸做辅助判断（挂件宽 200~800，高 30~60）
                    var sb2 = new StringBuilder(256);
                    GetWindowTextW(child, sb2, 256);
                    bool titleHit = sb2.ToString().Contains(_widgetTitle);

                    bool sizeHit = false;
                    if (!titleHit)
                    {
                        RECT cr;
                        if (GetWindowRect(child, out cr))
                        {
                            int cw = cr.Right - cr.Left;
                            int ch = cr.Bottom - cr.Top;
                            sizeHit = (cw >= 200 && cw <= 800 && ch >= 30 && ch <= 60);
                        }
                    }

                    if (titleHit || sizeHit)
                    {
                        _cachedWidget = child;
                        return _cachedWidget;
                    }
                    child = FindWindowExW(tray, child, null, null);
                }
            }

            return _cachedWidget;
        }

        /// <summary>
        /// 执行一次任务栏对齐操作（TrafficMonitor 采用的同款策略）。
        ///
        /// 对齐基准是 TrayNotifyWnd（托盘区容器）的左边缘，
        /// 而不是硬编码坐标 —— 这样托盘图标增减、分辨率变化都能自适应。
        ///
        /// 两个动作：
        ///   1. 父窗口不是任务栏 → 改 WS_CHILD 样式并 SetParent 重新挂载
        ///   2. 位置偏离目标超过 2px → SetWindowPos 拉回
        /// </summary>
        static void DockOnce()
        {
            try
            {
                IntPtr tray = FindWindowW("Shell_TrayWnd", null);
                if (tray == IntPtr.Zero) return;

                IntPtr widget = FindWidget();
                if (widget == IntPtr.Zero) return;

                RECT wr;
                if (!GetWindowRect(widget, out wr)) return;

                int wW = wr.Right - wr.Left;
                int wH = wr.Bottom - wr.Top;
                if (wW <= 0 || wH <= 0) return;

                // --- 计算锚点 ---
                //
                // 注意：Windows 11 的任务栏是 XAML 渲染的，TrayNotifyWnd 只是个桩窗口，
                // 它的 GetWindowRect 在系统重启/explorer 重启后可能返回垃圾值
                // （实测出现过 Left = -6229 这种屏幕外的值），
                // 直接拿去算会让挂件被推到屏幕外。所以必须做有效性校验。
                RECT tr;
                GetWindowRect(tray, out tr);
                int taskW = tr.Right - tr.Left;
                int taskH = tr.Bottom - tr.Top;
                if (taskW <= 0 || taskH <= 0) return;

                IntPtr notify = FindWindowExW(tray, IntPtr.Zero, "TrayNotifyWnd", null);
                int anchorLeft = -1;
                int anchorH = taskH;

                if (notify != IntPtr.Zero)
                {
                    RECT nr;
                    if (GetWindowRect(notify, out nr))
                    {
                        // 只接受「落在任务栏范围内」且高度合理的值
                        if (nr.Left >= 0 && nr.Left <= taskW && (nr.Bottom - nr.Top) > 20)
                        {
                            anchorLeft = nr.Left;
                            anchorH = nr.Bottom - nr.Top;
                        }
                    }
                }

                // 校验失败时回退到「任务栏右边缘 - 300px」的经验值
                if (anchorLeft < 0) anchorLeft = taskW - 300;

                int targetX = anchorLeft - wW;          // 右边缘贴紧托盘左边界
                int targetY = (anchorH - wH) / 2;       // 任务栏内垂直居中

                // 最终钳制：绝不允许窗口跑到任务栏可视范围之外
                if (targetX < 0) targetX = 0;
                if (targetX + wW > taskW) targetX = taskW - wW;
                if (targetX < 0) targetX = 0;
                if (targetY < 0) targetY = 0;

                // --- 动作 1：父窗口校正 ---
                // Windows 11 任务栏重建（explorer 重启）后挂件会脱离，这里自动重挂
                if (GetParent(widget) != tray)
                {
                    int style = GetWindowLongW(widget, GWL_STYLE);
                    int newStyle = (style & ~WS_POPUP) | WS_CHILD;
                    SetWindowLongW(widget, GWL_STYLE, newStyle);
                    SetParent(widget, tray);
                }

                // --- 动作 2：位置校正 ---
                // 死区 2px，避免每帧抖动
                if (Math.Abs(wr.Left - targetX) > 2 || Math.Abs(wr.Top - targetY) > 2)
                {
                    SetWindowPos(widget, IntPtr.Zero, targetX, targetY, wW, wH,
                        SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                }
            }
            catch { }
        }

        /// <summary>
        /// 守护线程主循环：每 1000ms 执行一次对齐检查。
        /// </summary>
        static void DockLoop()
        {
            while (true)
            {
                try { DockOnce(); } catch { }
                Thread.Sleep(1000);
            }
        }

        // ====================================================================
        //  HTTP 响应
        // ====================================================================

        /// <summary>
        /// 生成当前数据的 JSON 快照。
        /// docked 字段仅用于前端 / 排错时确认挂件是否已嵌入任务栏。
        /// </summary>
        static string Json()
        {
            lock (_lock)
            {
                // powerW：整机真实功耗。只有真正脱离交流电、且放电速率有效时才给值
                // 判断依据用 _powerOnline（接电与否）而不是 _discharging，
                // 因为后者在部分机型上会给出矛盾数据
                double powerW = ((!_powerOnline) && _dischargeMw > 0) ? (_dischargeMw / 1000.0) : -1;
                double chargeW = (_chargeMw > 0) ? (_chargeMw / 1000.0) : 0;

                return string.Format(CultureInfo.InvariantCulture,
                    "{{\"up\":{0:F0},\"down\":{1:F0},\"totalUp\":{2},\"totalDown\":{3},"
                    + "\"runtimeMin\":{4},\"percent\":{5},\"docked\":{6},"
                    + "\"powerW\":{7:F1},\"chargeW\":{8:F1},\"onBattery\":{9},"
                    + "\"remainingMwh\":{10},\"fullMwh\":{11}}}",
                    _txSpeed, _rxSpeed, _totalTx, _totalRx,
                    _battRuntime, _battPercent,
                    (_cachedWidget != IntPtr.Zero && IsWindow(_cachedWidget)) ? "true" : "false",
                    powerW, chargeW,
                    ((!_powerOnline) && _dischargeMw > 0) ? "true" : "false",
                    _remainingMwh, _fullCapacityMwh);
            }
        }

        // ====================================================================
        //  入口
        // ====================================================================

        /// <summary>
        /// 程序入口。
        /// 参数：args[0] = HTTP 监听端口（默认 18945）
        /// </summary>
        static void Main(string[] args)
        {
            int port = 18945;
            if (args.Length > 0) int.TryParse(args[0], out port);

            string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "netmon.log");

            _logPath = logPath;
            try
            {
                File.WriteAllText(logPath,
                    "[" + DateTime.Now.ToString("HH:mm:ss") + "] boot, port=" + port + Environment.NewLine);
            }
            catch { }

            // 日志写盘线程（1 秒批量 flush 一次，请求路径上不再碰磁盘）
            var logTh = new Thread(new ThreadStart(LogWriterLoop));
            logTh.IsBackground = true;
            logTh.Start();

            // 建立初始基准
            SampleNet();
            SampleBattery();
            SampleBatteryPower();

            // 采样定时器：
            //   网络     1s —— 速率需要较密的采样才平滑
            //   电池 WMI 5s —— 查询较重，且变化慢
            //   电池功率 2s —— 功耗波动较快，太稀会漏掉峰值
            new Timer(_ => SampleNet(),          null, 1000, 1000);
            new Timer(_ => SampleBattery(),      null, 5000, 5000);
            new Timer(_ => SampleBatteryPower(), null, 2000, 2000);

            // 心跳：每分钟记一次健康状态，出问题时能从日志判断
            // 是采样停了、请求没进来，还是守护线程挂了。
            new Timer(_ =>
            {
                try
                {
                    LogLine(string.Format(
                        "HB rx={0:F0} tx={1:F0} reqs={2} errs={3} docked={4}",
                        _rxSpeed, _txSpeed,
                        Interlocked.Read(ref _reqCount),
                        Interlocked.Read(ref _errCount),
                        _cachedWidget != IntPtr.Zero ? "Y" : "N"));
                }
                catch { }
            }, null, 60000, 60000);

            // 任务栏守护线程（后台线程，随主线程退出）
            var th = new Thread(new ThreadStart(DockLoop));
            th.IsBackground = true;
            th.Start();

            // --- 启动 HTTP 服务 ---
            // 使用 TcpListener 而非 HttpListener：
            // HttpListener 绑定 127.0.0.1 需要 URL ACL 权限，非管理员会挂起；
            // TcpListener 只占用端口，不受此限制。
            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                try
                {
                    File.AppendAllText(logPath,
                        "[" + DateTime.Now.ToString("HH:mm:ss") + "] listening 127.0.0.1:" + port + Environment.NewLine);
                }
                catch { }
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(logPath, "LISTEN FAIL: " + ex.Message + Environment.NewLine); } catch { }
                Environment.Exit(1);
                return;
            }

            // --- 请求处理循环 ---
            // 每个连接交给线程池，而不是在当前线程串行处理。
            // 旧实现是 Accept → 读 → 写 → 关 一气呵成，任何一个慢请求
            // （磁盘忙、GC、WMI 抖动）都会把后续请求全堵在 backlog 里，
            // 前端 XHR 一旦超过 2 秒就冻在上一帧 —— 这就是「网速卡住」。
            while (true)
            {
                TcpClient client = null;
                try
                {
                    client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _errCount);
                    LogLine("ACCEPT ERR: " + ex.GetType().Name + ": " + ex.Message);
                    try { if (client != null) client.Close(); } catch { }
                    Thread.Sleep(100);
                }
            }
        }

        /// <summary>
        /// 处理一个 HTTP 连接（在线程池线程中执行）。
        /// 正常请求不写日志，只有错误才记一条，避免每秒写盘。
        /// </summary>
        static void HandleClient(object state)
        {
            var client = (TcpClient)state;
            try
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout   = 3000;
                var stream = client.GetStream();

                // 极简 HTTP：只解析请求行的方法与路径
                var buf = new byte[4096];
                int n = stream.Read(buf, 0, buf.Length);
                string path = "/";
                if (n > 0)
                {
                    var req = Encoding.ASCII.GetString(buf, 0, n);
                    int nl = req.IndexOf('\n');
                    var firstLine = nl > 0 ? req.Substring(0, nl) : req;
                    var parts = firstLine.Split(' ');
                    if (parts.Length >= 2) path = parts[1].ToLowerInvariant();
                }

                Interlocked.Increment(ref _reqCount);

                // --- 路由 ---
                string body;
                if (path == "/ping" || path == "/health")
                {
                    body = "{\"ok\":true}";
                }
                else if (path.StartsWith("/api/resize"))
                {
                    // 前端测量内容宽度后上报，这里直接改窗口宽度。
                    // 守护线程会在下一轮把新宽度的窗口重新贴回托盘左边。
                    int newW = 0;
                    int qi = path.IndexOf('?');
                    if (qi > 0)
                    {
                        foreach (var kv in path.Substring(qi + 1).Split('&'))
                        {
                            var p = kv.Split('=');
                            if (p.Length == 2 && p[0] == "w") int.TryParse(p[1], out newW);
                        }
                    }

                    if (newW >= 120 && newW <= 1400)
                    {
                        IntPtr wg = FindWidget();
                        if (wg != IntPtr.Zero)
                        {
                            RECT wr2;
                            GetWindowRect(wg, out wr2);
                            int hh2 = wr2.Bottom - wr2.Top;
                            SetWindowPos(wg, IntPtr.Zero, 0, 0, newW, hh2,
                                SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
                        }
                    }
                    body = "{\"ok\":true,\"w\":" + newW + "}";
                }
                else if (path.StartsWith("/api/"))
                {
                    body = Json();
                }
                else
                {
                    body = "{\"error\":\"not found\"}";
                }

                // --- 写响应 ---
                var bodyBytes = Encoding.UTF8.GetBytes(body);
                var header = "HTTP/1.1 200 OK\r\n"
                    + "Content-Type: application/json; charset=utf-8\r\n"
                    + "Content-Length: " + bodyBytes.Length + "\r\n"
                    + "Access-Control-Allow-Origin: *\r\n"
                    + "Cache-Control: no-store\r\n"
                    + "Connection: close\r\n\r\n";
                var headerBytes = Encoding.ASCII.GetBytes(header);
                stream.Write(headerBytes, 0, headerBytes.Length);
                stream.Write(bodyBytes, 0, bodyBytes.Length);
                stream.Flush();
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _errCount);
                LogLine("REQ ERR: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { client.Close(); } catch { }
            }
        }
    }
}
