using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Threading;
using WF = System.Windows.Forms;

namespace OCSReceiver;

/// <summary>
/// oCS 接收端（o2418's Call Script）主程序：
/// 托盘常驻 + 开机自启 + 置顶弹窗 + 提示音；轮询 TinyWebDB，展示 show=0 的呼叫并回写 show=1；
/// 定期清理旧的 show=1 条目；配置通过本地网页设置页管理（http://localhost:18666/）。
/// </summary>
public partial class App
{
    private Mutex? _mutex;
    private WF.NotifyIcon? _tray;
    private Poller? _poller;
    private StatusWindow? _statusWin;
    private CallWallWindow? _callWall;
    private readonly Channel<CallItem> _calls = Channel.CreateUnbounded<CallItem>();
    private EventWaitHandle? _showStatusEvent;
    private EventWaitHandle? _openSettingsEvent;
    private bool _openSettingsOnStart;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 全局异常兜底：任何未处理异常都写入日志；UI 线程异常尽量保持程序存活（不再无声崩溃）
        DispatcherUnhandledException += (_, args) =>
        {
            Logger.Log("UI 线程未处理异常：" + args.Exception);
            try
            {
                System.Windows.MessageBox.Show(
                    "发生内部错误（已记录到日志，程序将继续运行）：\n\n" + args.Exception.Message,
                    "oCS 接收端", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { }
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Logger.Log("后台线程未处理异常（可能导致退出）：" + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Logger.Log("未观察的任务异常：" + args.Exception);
            args.SetObserved();
        };

        _openSettingsOnStart = e.Args.Contains("--settings", StringComparer.OrdinalIgnoreCase);

        // 单实例：避免两台弹窗程序同时运行互相覆盖
        bool isNew;
        try { _mutex = new Mutex(true, @"oCSReceiver_SingleInstance", out isNew); }
        catch { isNew = true; }
        if (!isNew)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(
                    _openSettingsOnStart ? "oCSReceiver_OpenSettings" : "oCSReceiver_ShowStatus");
                ev.Set(); // 让已运行的实例弹出状态窗口 / 打开设置窗口
            }
            catch { }
            if (!_openSettingsOnStart)
            {
                System.Windows.MessageBox.Show(
                    "oCS 接收端已在运行。\n\n" +
                    "① 系统托盘右下角的蓝色 “o” 图标（可能被收在 ^ 隐藏区内）：\n" +
                    "   右键 → 显示状态 / 设置 / 打开日志 / 退出。\n" +
                    "② 双击 publish 目录里的「打开设置.cmd」可直接打开设置窗口。",
                    "oCS", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown();
            return;
        }

        ConfigStore.Load();
        Logger.Configure(ConfigStore.Current.Secret, ConfigStore.Current.User);
        Logger.Log($"=== oCS 接收端启动（v1.4，已配置={ConfigStore.Current.IsConfigured}，--settings={_openSettingsOnStart}）===");

        CreateTray();
        StartIpcListener();

        // 首次启动：必须先同意免责声明才能继续操作（配置已加载、不阻塞读取；
        // 免责声明关闭前不启动轮询接收）
        if (!ConfigStore.Current.DisclaimerAccepted)
        {
            Logger.Log("显示免责声明（首次启动，DisclaimerAccepted 未置位）");
            var disc = new DisclaimerWindow();
            disc.ShowDialog();
            if (disc.Accepted)
            {
                ConfigStore.Current.DisclaimerAccepted = true;
                var (ok, err) = ConfigStore.TrySave(ConfigStore.Current);
                Logger.Log(ok ? "免责声明已同意并保存" : ("免责声明同意状态保存失败：" + err));
            }
        }

        _poller = new Poller();
        _poller.StatusChanged += s =>
        {
            if (_tray != null)
            {
                try { _tray.Text = s.Length > 60 ? s.Substring(0, 60) + "…" : s; } catch { }
            }
        };
        _poller.EntryToShow += item => Dispatcher.BeginInvoke(new Action(() => EnqueueCall(item)));
        _poller.Configure(ConfigStore.Current);

        _ = DisplayLoopAsync();

        // 首次启动（未配置）或带 --settings 参数：自动打开设置窗口
        if (!ConfigStore.Current.IsConfigured || _openSettingsOnStart)
        {
            _tray?.ShowBalloonTip(10000, "oCS 接收端",
                _openSettingsOnStart
                    ? "正在打开设置窗口…"
                    : "首次使用：正在自动打开设置窗口，请填写 TinyWebDB 连接信息。",
                WF.ToolTipIcon.Info);
            Dispatcher.BeginInvoke(new Action(OpenSettings), DispatcherPriority.Background);
        }
    }

    /* ---------- 托盘 ---------- */

    private void CreateTray()
    {
        try
        {
            _tray = new WF.NotifyIcon
            {
                Icon = LoadAppIcon(),
                Visible = true,
                Text = "oCS 接收端（o2418's Call Script）"
            };
            var menu = new WF.ContextMenuStrip();
            menu.Items.Add("显示状态", null, (_, _) => ShowStatus());
            menu.Items.Add("设置…", null, (_, _) => OpenSettings());
            menu.Items.Add("打开日志", null, (_, _) => OpenLog());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, (_, _) => ExitApp());
            _tray.ContextMenuStrip = menu;
            _tray.MouseDoubleClick += (_, _) => ShowStatus();
        }
        catch (Exception ex)
        {
            // 托盘创建失败不影响呼叫接收；降级为直接显示状态窗口
            Logger.Log("托盘图标创建失败（不影响呼叫接收）：" + ex.Message);
            _tray = null;
            Dispatcher.BeginInvoke(new Action(ShowStatus), DispatcherPriority.Background);
        }
    }

    /// <summary>运行期绘制托盘图标：蓝底白色 "o"（oCS），免外部图标文件。</summary>
    private static System.Drawing.Icon LoadAppIcon()
    {
        try { return System.Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location) ?? CreateTrayIcon(); }
        catch { return CreateTrayIcon(); }
    }

    private static System.Drawing.Icon CreateTrayIcon()
    {
        var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(37, 99, 235));
            g.FillEllipse(brush, 1, 1, 30, 30);
            using var font = new System.Drawing.Font("Segoe UI", 15, System.Drawing.FontStyle.Bold);
            using var sf = new System.Drawing.StringFormat
            {
                Alignment = System.Drawing.StringAlignment.Center,
                LineAlignment = System.Drawing.StringAlignment.Center
            };
            g.DrawString("o", font, System.Drawing.Brushes.White, new System.Drawing.RectangleF(0, -1, 32, 32), sf);
        }
        IntPtr hicon = bmp.GetHicon();
        using var tmp = System.Drawing.Icon.FromHandle(hicon);
        var icon = (System.Drawing.Icon)tmp.Clone();
        bmp.Dispose();
        return icon;
    }

    /* ---------- 进程间通信（第二个实例唤起第一个实例） ---------- */

    /// <summary>监听第二实例的 IPC 请求：显示状态窗口 / 打开设置网页。</summary>
    private void StartIpcListener()
    {
        try
        {
            _showStatusEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "oCSReceiver_ShowStatus");
            _openSettingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "oCSReceiver_OpenSettings");
            var handles = new WaitHandle[] { _showStatusEvent, _openSettingsEvent };
            var thread = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        int idx = WaitHandle.WaitAny(handles);
                        if (idx == 0) Dispatcher.BeginInvoke(new Action(ShowStatus));
                        else Dispatcher.BeginInvoke(new Action(OpenSettings));
                    }
                    catch { return; }
                }
            }) { IsBackground = true };
            thread.Start();
        }
        catch { /* 忽略 */ }
    }

    /* ---------- 轮询与展示 ---------- */

    private void EnqueueCall(CallItem item)
    {
        Logger.Log($"加入展示队列：{item.Id}「{item.Entry.Mess}」");
        _calls.Writer.TryWrite(item);
    }

    /// <summary>
    /// 展示循环：单个"呼叫墙"窗口内堆叠显示多条通知（与网页接收端呼叫墙同款样式，
    /// 一个窗口足矣）；强制显示的卡片时间到自动消失，仅展示的卡片可手动关闭。
    /// </summary>
    private async Task DisplayLoopAsync()
    {
        await foreach (var item in _calls.Reader.ReadAllAsync())
        {
            try
            {
                EnsureCallWall();
                _callWall!.AddCall(item.Entry);
                System.Media.SystemSounds.Exclamation.Play(); // 提示音
            }
            catch (Exception ex)
            {
                Logger.Log("呼叫展示失败：" + ex.Message);
                continue;
            }

            // 展示后立即回写 show=1（带重试 + 信号量串行化，防止多通知并发写覆盖）
            _ = Task.Run(() => MarkShownAsync(item.Id));
        }
    }

    private void EnsureCallWall()
    {
        if (_callWall != null)
        {
            _callWall.Activate();
            return;
        }
        var wall = new CallWallWindow();
        wall.Closed += (_, _) => { if (_callWall == wall) _callWall = null; };
        _callWall = wall;
        wall.Show();
    }

    /// <summary>
    /// 回写闸门信号量：多条通知同时到达时，多个回写任务会并发做"读-改-写"，
    /// 互用过期快照覆盖会丢 show=1。信号量把回写串行化，杜绝本机内的竞态。
    /// </summary>
    private static readonly SemaphoreSlim WriteBackGate = new(1, 1);

    /// <summary>
    /// 回写 show=1：重新读取 → 修改 → 写入 → 读回校验，最多 3 次。
    /// 即使最终失败，本会话也不会重复弹这一条（内存去重）。
    /// </summary>
    private static async Task MarkShownAsync(string id)
    {
        var cfg = ConfigStore.Current;
        if (!cfg.IsConfigured) return;
        await WriteBackGate.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            using var client = new TinyDbClient(cfg);

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    var raw = await client.GetValueAsync(cfg.Tag, cts.Token);
                    var root = TinyDbClient.ParseRoot(raw);
                    if (!root.Notice.TryGetValue(id, out var entry))
                    {
                        Logger.Log($"回写 show=1：条目 {id} 已不存在（可能已被清理），跳过");
                        return;
                    }
                    entry.Show = 1;
                    await client.StoreValueAsync(cfg.Tag, JsonSerializer.Serialize(root, TinyDbClient.JsonOpts), cts.Token);

                    var raw2 = await client.GetValueAsync(cfg.Tag, cts.Token);
                    var root2 = TinyDbClient.ParseRoot(raw2);
                    if (root2.Notice.TryGetValue(id, out var check) && check.Show == 1)
                    {
                        Logger.Log($"已回写 show=1：{id}");
                        return;
                    }
                    Logger.Log($"回写 show=1 校验未通过（第 {attempt} 次），准备重试…");
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    Logger.Log($"回写 show=1 失败（第 {attempt} 次）：{ex.Message}");
                }
                try { await Task.Delay(1200 * attempt, cts.Token); } catch { return; }
            }
            Logger.Log($"回写 show=1 最终失败：{id}（本程序本次运行不会再弹这条；若有其他接收端仍可能弹出）");
        }
        finally
        {
            WriteBackGate.Release();
        }
    }

    /* ---------- 窗口 ---------- */

    private void ShowStatus()
    {
        if (_poller == null) return;
        if (_statusWin != null)
        {
            _statusWin.Activate();
            return;
        }
        _statusWin = new StatusWindow(_poller);
        _statusWin.OpenSettingsRequested += OpenSettings;
        _statusWin.Closed += (_, _) => _statusWin = null;
        _statusWin.Show();
    }

    /// <summary>打开设置窗口（WPF）；设置了接收端密码时先验证密码。</summary>
    private void OpenSettings()
    {
        var cfg = ConfigStore.Current;
        if (!string.IsNullOrEmpty(cfg.PasswordHash))
        {
            if (!PasswordPromptWindow.Ask(_statusWin, "打开设置需要验证，请输入接收端密码：", out var pwd))
                return;
            if (AppConfig.HashPassword(pwd) != cfg.PasswordHash)
            {
                System.Windows.MessageBox.Show("密码不正确。", "oCS", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        var win = new SettingsWindow(cfg);
        win.Saved += () =>
        {
            _poller?.Configure(ConfigStore.Current);
            _tray?.ShowBalloonTip(3000, "oCS 接收端", "配置已保存，轮询已按新配置重启。", WF.ToolTipIcon.Info);
        };
        win.Show();
    }

    private void OpenLog()
    {
        try
        {
            if (File.Exists(Logger.LogPath))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{Logger.LogPath}\"");
            else
                System.Diagnostics.Process.Start("explorer.exe", $"\"{Logger.Dir}\"");
        }
        catch { /* 忽略 */ }
    }

    private void ExitApp()
    {
        Logger.Log("用户退出");
        try { _poller?.Configure(new AppConfig()); } catch { } // 停轮询
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        try { _statusWin?.Close(); } catch { }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        }
        catch { }
        base.OnExit(e);
    }
}