using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ArknightsAutoMute")]
[assembly: AssemblyDescription("明日方舟 PC 端后台自动静音工具（支持渐入渐出与随游戏自动启停）")]
[assembly: AssemblyProduct("ArknightsAutoMute")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace ArknightsAutoMute
{
    static class Program
    {
        private const string MutexName = "Global\\ArknightsAutoMute_SingleInstance_Mutex";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            bool silentDuplicate = args != null && args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
            bool autoExit = args != null && args.Any(a => a.Equals("--auto-exit", StringComparison.OrdinalIgnoreCase));

            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    if (!silentDuplicate)
                    {
                        MessageBox.Show("明日方舟后台静音工具已经在运行中，请查看右下角系统托盘图标。",
                            "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return;
                }

                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                using (var app = new TrayAppContext(autoExit))
                {
                    Application.Run(app);
                }
            }
        }
    }

    internal class ProcessAudioState
    {
        public float SavedVolume = 1.0f;
        public float CurrentVolume = 1.0f;
        public float StartVolume = 1.0f;
        public float TargetVolume = 1.0f;
        public long FadeStartTicks = 0;
        public long LastFadeEndTicks = 0;
        public int FadeDurationMs = 400;
        public bool IsFading = false;
        public bool DesiredMuted = false;
        public bool HasAppliedInitialState = false;
    }

    internal class TrayAppContext : ApplicationContext
    {
        private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RegValueName = "ArknightsAutoMute";

        private readonly NotifyIcon _trayIcon;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _enableItem;
        private readonly ToolStripMenuItem _fadeSpeedItem;
        private readonly ToolStripMenuItem _targetsItem;
        private readonly ToolStripMenuItem _autostartItem;
        private readonly System.Windows.Forms.Timer _pollTimer;
        private readonly System.Windows.Forms.Timer _fadeTimer;

        private readonly Icon _iconActive;
        private readonly Icon _iconMuted;
        private readonly Icon _iconPaused;

        private readonly string _configPath;
        private readonly HashSet<string> _targetProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<uint, ProcessAudioState> _states = new Dictionary<uint, ProcessAudioState>();

        private bool _enabled = true;
        private readonly bool _autoExitWhenGameCloses;
        private readonly DateTime _launchTimeUtc = DateTime.UtcNow;
        private bool _hasSeenGameRunning = false;
        private int _fadeDurationMs = 400; // 默认 400ms 渐入渐出
        private float _defaultRestoreVolume = 1.0f; // 持久化的目标正常音量，防止被残留低音量污染
        private IntPtr _hookForeground = IntPtr.Zero;
        private IntPtr _hookMinStart = IntPtr.Zero;
        private IntPtr _hookMinEnd = IntPtr.Zero;
        private NativeMethods.WinEventDelegate _winEventProc;

        public TrayAppContext(bool autoExitWhenGameCloses)
        {
            _autoExitWhenGameCloses = autoExitWhenGameCloses;
            _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.txt");
            LoadConfig();

            _iconActive = CreateSpeakerIcon(Color.FromArgb(46, 160, 255), false, false);
            _iconMuted = CreateSpeakerIcon(Color.FromArgb(140, 145, 155), true, false);
            _iconPaused = CreateSpeakerIcon(Color.FromArgb(130, 130, 130), false, true);

            _menu = new ContextMenuStrip();
            _menu.Opening += (s, e) =>
            {
                RefreshTargetsSubmenu();
                RefreshFadeSpeedSubmenu();
                _autostartItem.Checked = IsAutoStartEnabled();
            };

            _statusItem = new ToolStripMenuItem("状态: 初始化中...") { Enabled = false };
            _enableItem = new ToolStripMenuItem("启用后台自动静音") { Checked = _enabled, CheckOnClick = true };
            _enableItem.Click += (s, e) => ToggleEnabled(_enableItem.Checked);

            _fadeSpeedItem = new ToolStripMenuItem("渐入渐出速度");
            _targetsItem = new ToolStripMenuItem("监控目标进程");

            _autostartItem = new ToolStripMenuItem("开机自动启动 (打开游戏自动生效)") { Checked = IsAutoStartEnabled(), CheckOnClick = true };
            _autostartItem.Click += (s, e) => SetAutoStart(_autostartItem.Checked);

            var unmuteAllItem = new ToolStripMenuItem("立即恢复为 100% 音量");
            unmuteAllItem.Click += (s, e) => RestoreAllAudio(true);

            var exitItem = new ToolStripMenuItem("退出");
            exitItem.Click += (s, e) => ExitApplication();

            _menu.Items.Add(_statusItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_enableItem);
            _menu.Items.Add(_fadeSpeedItem);
            _menu.Items.Add(_targetsItem);
            _menu.Items.Add(_autostartItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(unmuteAllItem);
            _menu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon
            {
                Icon = _iconActive,
                Text = "明日方舟后台静音 - 运行中",
                ContextMenuStrip = _menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (s, e) =>
            {
                _enableItem.Checked = !_enableItem.Checked;
                ToggleEnabled(_enableItem.Checked);
            };

            // 监听窗口焦点变化与最小化事件，切出/切回即时触发渐入渐出
            _winEventProc = new NativeMethods.WinEventDelegate(OnWinEvent);
            _hookForeground = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _winEventProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);
            _hookMinStart = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_MINIMIZESTART, NativeMethods.EVENT_SYSTEM_MINIMIZESTART,
                IntPtr.Zero, _winEventProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);
            _hookMinEnd = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_MINIMIZEEND, NativeMethods.EVENT_SYSTEM_MINIMIZEEND,
                IntPtr.Zero, _winEventProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);

            // 高频渐变定时器：仅在有进程正在渐入/渐出时运行，平时完全停止，0 CPU 占用
            _fadeTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _fadeTimer.Tick += (s, e) => StepFadeAnimations();

            // 兜底轮询：检测游戏新启动、音频会话延迟建立、插拔耳机等情况
            _pollTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _pollTimer.Tick += (s, e) => EvaluateAudioState();
            _pollTimer.Start();

            EvaluateAudioState();
        }

        private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            EvaluateAudioState();
        }

        private void ToggleEnabled(bool enable)
        {
            _enabled = enable;
            if (!_enabled)
            {
                _fadeTimer.Stop();
                RestoreAllAudio();
                _trayIcon.Icon = _iconPaused;
                UpdateStatusText("已暂停");
            }
            else
            {
                EvaluateAudioState();
            }
        }

        private void EvaluateAudioState()
        {
            if (!_enabled) return;

            try
            {
                // 获取当前前台窗口对应的进程 ID（最小化则视为不在前台）
                uint fgPid = 0;
                IntPtr fgHwnd = NativeMethods.GetForegroundWindow();
                if (fgHwnd != IntPtr.Zero && !NativeMethods.IsIconic(fgHwnd))
                {
                    NativeMethods.GetWindowThreadProcessId(fgHwnd, out fgPid);
                }

                // 查找所有正在运行的目标进程
                var runningTargets = new Dictionary<uint, string>();
                foreach (var procName in _targetProcesses)
                {
                    try
                    {
                        foreach (var p in Process.GetProcessesByName(procName))
                        {
                            try
                            {
                                runningTargets[(uint)p.Id] = p.ProcessName;
                            }
                            finally
                            {
                                p.Dispose();
                            }
                        }
                    }
                    catch { }
                }

                // 清理已经退出的 PID 状态
                var deadPids = _states.Keys.Where(pid => !runningTargets.ContainsKey(pid)).ToList();
                foreach (var pid in deadPids)
                {
                    _states.Remove(pid);
                }

                if (runningTargets.Count == 0)
                {
                    if (_fadeTimer.Enabled) _fadeTimer.Stop();

                    // 随游戏自动启停模式：一旦游戏退出（或启动超 15 秒未检测到游戏），自动彻底关闭
                    if (_autoExitWhenGameCloses &&
                        (_hasSeenGameRunning || (DateTime.UtcNow - _launchTimeUtc).TotalSeconds > 15))
                    {
                        ExitApplication();
                        return;
                    }

                    _trayIcon.Icon = _iconActive;
                    string primary = _targetProcesses.FirstOrDefault() ?? "未设置";
                    UpdateStatusText("等待 " + primary + " 启动...");
                    return;
                }

                _hasSeenGameRunning = true;

                bool anyMuted = false;
                bool anyForeground = false;
                bool anyFading = false;

                foreach (var kv in runningTargets)
                {
                    uint pid = kv.Key;
                    bool isForeground = (pid == fgPid);
                    bool wantMute = !isForeground;

                    ProcessAudioState state;
                    if (!_states.TryGetValue(pid, out state))
                    {
                        state = new ProcessAudioState
                        {
                            SavedVolume = _defaultRestoreVolume
                        };
                        _states[pid] = state;
                    }

                    // 尝试读取当前音频会话
                    float currentVol;
                    bool currentMuted;
                    bool hasAudio = AudioController.GetProcessAudioState(pid, out currentVol, out currentMuted);

                    if (!hasAudio)
                    {
                        // 游戏刚启动，音频会话尚未建立，等下次轮询再处理
                        if (isForeground) anyForeground = true;
                        continue;
                    }

                    long nowTicks = Stopwatch.GetTimestamp();
                    double sinceLastFadeMs = state.LastFadeEndTicks > 0
                        ? (nowTicks - state.LastFadeEndTicks) / (Stopwatch.Frequency / 1000.0)
                        : 99999.0;

                    // 首次接管该进程时：若发现 Windows 音量合成器残留了极低音量（如之前异常退出导致的 <20%），自动修复为正常音量
                    if (!state.HasAppliedInitialState)
                    {
                        if (!currentMuted && currentVol >= 0.2f)
                        {
                            state.SavedVolume = currentVol;
                        }
                        else
                        {
                            state.SavedVolume = _defaultRestoreVolume > 0.2f ? _defaultRestoreVolume : 1.0f;
                        }
                    }
                    // 仅当前台稳定播放超过 1.5 秒后，才同步用户在系统音量合成器里手动调整的新音量
                    else if (!state.IsFading && !state.DesiredMuted && !currentMuted && sinceLastFadeMs > 1500.0 && currentVol > 0.05f)
                    {
                        if (Math.Abs(state.SavedVolume - currentVol) > 0.02f)
                        {
                            state.SavedVolume = currentVol;
                            _defaultRestoreVolume = currentVol;
                            SaveConfig();
                        }
                        state.CurrentVolume = currentVol;
                    }

                    // 检查是否需要切换静音/恢复状态
                    if (!state.HasAppliedInitialState || state.DesiredMuted != wantMute)
                    {
                        state.DesiredMuted = wantMute;
                        state.HasAppliedInitialState = true;

                        if (wantMute)
                        {
                            // 切到后台 -> 渐出静音
                            if (_fadeDurationMs <= 0)
                            {
                                state.IsFading = false;
                                AudioController.SetProcessMute(pid, true);
                                // 静音状态下把滑块保持在 SavedVolume，防止游戏关闭后 Windows 记住 0% 音量
                                AudioController.SetProcessVolume(pid, state.SavedVolume);
                            }
                            else
                            {
                                float startVol = currentMuted ? 0f : currentVol;
                                if (startVol <= 0.01f)
                                {
                                    // 本来就已经没声了，直接静音并归位滑块
                                    state.IsFading = false;
                                    AudioController.SetProcessMute(pid, true);
                                    AudioController.SetProcessVolume(pid, state.SavedVolume);
                                }
                                else
                                {
                                    state.StartVolume = startVol;
                                    state.CurrentVolume = startVol;
                                    state.TargetVolume = 0f;
                                    state.FadeDurationMs = _fadeDurationMs;
                                    state.FadeStartTicks = nowTicks;
                                    state.IsFading = true;
                                }
                            }
                        }
                        else
                        {
                            // 切回前台 -> 渐入恢复
                            if (state.SavedVolume <= 0.05f) state.SavedVolume = 1.0f;

                            if (_fadeDurationMs <= 0)
                            {
                                state.IsFading = false;
                                AudioController.SetProcessVolume(pid, state.SavedVolume);
                                AudioController.SetProcessMute(pid, false);
                            }
                            else
                            {
                                // 如果之前已静音，先在静音状态下悄悄把滑块拉到 0 再取消静音，彻底杜绝爆音
                                float startVol;
                                if (currentMuted)
                                {
                                    startVol = 0f;
                                    AudioController.SetProcessVolume(pid, 0f);
                                    AudioController.SetProcessMute(pid, false);
                                }
                                else
                                {
                                    startVol = currentVol;
                                }

                                if (Math.Abs(state.SavedVolume - startVol) < 0.02f)
                                {
                                    // 已经在目标音量了，直接确保音量准确
                                    state.IsFading = false;
                                    AudioController.SetProcessVolume(pid, state.SavedVolume);
                                    AudioController.SetProcessMute(pid, false);
                                }
                                else
                                {
                                    state.StartVolume = startVol;
                                    state.CurrentVolume = startVol;
                                    state.TargetVolume = state.SavedVolume;
                                    state.FadeDurationMs = _fadeDurationMs;
                                    state.FadeStartTicks = nowTicks;
                                    state.IsFading = true;
                                }
                            }
                        }
                    }
                    else if (!state.IsFading)
                    {
                        // 兜底保证：如果用户在游戏后台时插拔了耳机导致新设备上的会话未静音，补设一次
                        if (state.DesiredMuted && !currentMuted)
                        {
                            AudioController.SetProcessMute(pid, true);
                            AudioController.SetProcessVolume(pid, state.SavedVolume);
                        }
                        else if (!state.DesiredMuted && (currentMuted || currentVol < 0.05f))
                        {
                            AudioController.SetProcessVolume(pid, state.SavedVolume);
                            AudioController.SetProcessMute(pid, false);
                        }
                    }

                    if (isForeground) anyForeground = true;
                    if (state.DesiredMuted) anyMuted = true;
                    if (state.IsFading) anyFading = true;
                }

                if (anyFading && !_fadeTimer.Enabled)
                {
                    _fadeTimer.Start();
                }

                if (anyForeground)
                {
                    _trayIcon.Icon = _iconActive;
                    UpdateStatusText("前台运行中 (已恢复声音)");
                }
                else if (anyMuted)
                {
                    _trayIcon.Icon = _iconMuted;
                    UpdateStatusText("后台运行中 (已自动静音)");
                }
                else
                {
                    _trayIcon.Icon = _iconActive;
                    UpdateStatusText("运行中 (暂无音频输出)");
                }
            }
            catch
            {
                // 忽略瞬时音频设备切换或进程退出异常
            }
        }

        private void StepFadeAnimations()
        {
            if (!_enabled)
            {
                _fadeTimer.Stop();
                return;
            }

            bool anyStillFading = false;
            long nowTicks = Stopwatch.GetTimestamp();
            double ticksPerMs = Stopwatch.Frequency / 1000.0;

            foreach (var kv in _states.ToList())
            {
                uint pid = kv.Key;
                ProcessAudioState state = kv.Value;
                if (!state.IsFading) continue;

                double elapsedMs = (nowTicks - state.FadeStartTicks) / ticksPerMs;
                double progress = state.FadeDurationMs > 0 ? elapsedMs / state.FadeDurationMs : 1.0;

                if (progress >= 1.0)
                {
                    state.CurrentVolume = state.TargetVolume;
                    state.IsFading = false;
                    state.LastFadeEndTicks = nowTicks;

                    if (state.DesiredMuted)
                    {
                        // 先彻底静音，再立刻把音量滑块归位到 SavedVolume（静音状态下无声，
                        // 但能防止游戏在后台退出/崩溃时 Windows 永久记住 0% 音量！）
                        AudioController.SetProcessMute(pid, true);
                        AudioController.SetProcessVolume(pid, state.SavedVolume > 0.05f ? state.SavedVolume : 1.0f);
                    }
                    else
                    {
                        AudioController.SetProcessVolume(pid, state.TargetVolume);
                        AudioController.SetProcessMute(pid, false);
                    }
                }
                else
                {
                    // 平滑缓动曲线 (EaseOutQuad)，听感更自然
                    double eased = 1.0 - (1.0 - progress) * (1.0 - progress);
                    float nextVol = (float)(state.StartVolume + (state.TargetVolume - state.StartVolume) * eased);
                    nextVol = Math.Max(0f, Math.Min(1f, nextVol));

                    state.CurrentVolume = nextVol;
                    AudioController.SetProcessVolume(pid, nextVol);
                    anyStillFading = true;
                }
            }

            if (!anyStillFading)
            {
                _fadeTimer.Stop();
            }
        }

        private void RestoreAllAudio(bool forceFullVolume = false)
        {
            _fadeTimer.Stop();

            if (forceFullVolume)
            {
                _defaultRestoreVolume = 1.0f;
                SaveConfig();
            }

            foreach (var kv in _states.ToList())
            {
                uint pid = kv.Key;
                ProcessAudioState state = kv.Value;
                state.IsFading = false;
                state.DesiredMuted = false;
                state.HasAppliedInitialState = false;
                try
                {
                    float vol = forceFullVolume ? 1.0f : (state.SavedVolume > 0.05f ? state.SavedVolume : 1.0f);
                    AudioController.SetProcessVolume(pid, vol);
                    AudioController.SetProcessMute(pid, false);
                }
                catch { }
            }
            _states.Clear();

            // 额外兜底：确保所有目标进程均已取消静音并恢复正常音量
            foreach (var procName in _targetProcesses)
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        try
                        {
                            float curVol;
                            bool curMuted;
                            if (AudioController.GetProcessAudioState((uint)p.Id, out curVol, out curMuted))
                            {
                                if (forceFullVolume || curVol <= 0.05f)
                                    AudioController.SetProcessVolume((uint)p.Id, forceFullVolume ? 1.0f : _defaultRestoreVolume);
                                if (curMuted)
                                    AudioController.SetProcessMute((uint)p.Id, false);
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }
            }
        }

        private void RefreshFadeSpeedSubmenu()
        {
            _fadeSpeedItem.DropDownItems.Clear();
            var options = new[]
            {
                Tuple.Create("快速 (200ms)", 200),
                Tuple.Create("标准 (400ms)", 400),
                Tuple.Create("柔和 (700ms)", 700),
                Tuple.Create("极慢 (1000ms)", 1000),
                Tuple.Create("关闭渐变 (瞬切)", 0)
            };

            foreach (var opt in options)
            {
                int ms = opt.Item2;
                var item = new ToolStripMenuItem(opt.Item1)
                {
                    Checked = (_fadeDurationMs == ms)
                };
                item.Click += (s, e) =>
                {
                    _fadeDurationMs = ms;
                    SaveConfig();
                };
                _fadeSpeedItem.DropDownItems.Add(item);
            }
        }

        private void RefreshTargetsSubmenu()
        {
            _targetsItem.DropDownItems.Clear();

            var candidateNames = new HashSet<string>(_targetProcesses, StringComparer.OrdinalIgnoreCase);
            var audioPids = AudioController.GetActiveAudioProcessIds();

            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (audioPids.Contains((uint)p.Id) || p.MainWindowHandle != IntPtr.Zero)
                    {
                        if (!string.IsNullOrEmpty(p.ProcessName) &&
                            !p.ProcessName.Equals("Idle", StringComparison.OrdinalIgnoreCase) &&
                            !p.ProcessName.Equals("System", StringComparison.OrdinalIgnoreCase))
                        {
                            candidateNames.Add(p.ProcessName);
                        }
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }

            var sorted = candidateNames
                .OrderByDescending(n => _targetProcesses.Contains(n))
                .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var name in sorted)
            {
                string procName = name;
                bool isChecked = _targetProcesses.Contains(procName);
                var item = new ToolStripMenuItem(procName + ".exe")
                {
                    Checked = isChecked,
                    CheckOnClick = true
                };
                item.Click += (s, e) =>
                {
                    if (item.Checked)
                    {
                        _targetProcesses.Add(procName);
                    }
                    else
                    {
                        _targetProcesses.Remove(procName);
                        try
                        {
                            foreach (var p in Process.GetProcessesByName(procName))
                            {
                                uint pid = (uint)p.Id;
                                try
                                {
                                    ProcessAudioState st;
                                    if (_states.TryGetValue(pid, out st))
                                    {
                                        st.IsFading = false;
                                        AudioController.SetProcessVolume(pid, st.SavedVolume > 0.01f ? st.SavedVolume : 1.0f);
                                        _states.Remove(pid);
                                    }
                                    AudioController.SetProcessMute(pid, false);
                                }
                                catch { }
                                finally { p.Dispose(); }
                            }
                        }
                        catch { }
                    }
                    SaveConfig();
                    EvaluateAudioState();
                };
                _targetsItem.DropDownItems.Add(item);
            }
        }

        private void UpdateStatusText(string status)
        {
            _statusItem.Text = "状态: " + status;
            string tip = "明日方舟后台静音 - " + status;
            _trayIcon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        private void LoadConfig()
        {
            _targetProcesses.Clear();
            _fadeDurationMs = 400;
            _defaultRestoreVolume = 1.0f;

            if (File.Exists(_configPath))
            {
                try
                {
                    foreach (var line in File.ReadAllLines(_configPath, Encoding.UTF8))
                    {
                        var trimmed = line.Trim();
                        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("#")) continue;

                        if (trimmed.StartsWith("FadeMs=", StringComparison.OrdinalIgnoreCase))
                        {
                            int ms;
                            if (int.TryParse(trimmed.Substring("FadeMs=".Length).Trim(), out ms) && ms >= 0 && ms <= 5000)
                            {
                                _fadeDurationMs = ms;
                            }
                            continue;
                        }

                        if (trimmed.StartsWith("TargetVolume=", StringComparison.OrdinalIgnoreCase))
                        {
                            float vol;
                            if (float.TryParse(trimmed.Substring("TargetVolume=".Length).Trim(),
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out vol) && vol >= 0.2f && vol <= 1.0f)
                            {
                                _defaultRestoreVolume = vol;
                            }
                            continue;
                        }

                        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            trimmed = trimmed.Substring(0, trimmed.Length - 4);
                        _targetProcesses.Add(trimmed);
                    }
                }
                catch { }
            }

            if (_targetProcesses.Count == 0)
            {
                _targetProcesses.Add("Arknights");
                SaveConfig();
            }
        }

        private void SaveConfig()
        {
            try
            {
                var lines = new List<string>
                {
                    "# 明日方舟后台静音配置文件",
                    "# FadeMs=渐入渐出耗时(毫秒)，设为 0 表示瞬切",
                    "FadeMs=" + _fadeDurationMs,
                    "# TargetVolume=前台正常音量(0.2~1.0)，默认 1.0 表示 100%",
                    "TargetVolume=" + _defaultRestoreVolume.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                    "# 以下每行一个监控目标进程名（不含 .exe）"
                };
                lines.AddRange(_targetProcesses.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                File.WriteAllLines(_configPath, lines, Encoding.UTF8);
            }
            catch { }
        }

        private bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, false))
                {
                    if (key == null) return false;
                    var val = key.GetValue(RegValueName) as string;
                    return !string.IsNullOrEmpty(val);
                }
            }
            catch { return false; }
        }

        private void SetAutoStart(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, true))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        key.SetValue(RegValueName, "\"" + Application.ExecutablePath + "\" --silent");
                    }
                    else
                    {
                        key.DeleteValue(RegValueName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("设置开机自启失败: " + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                _autostartItem.Checked = IsAutoStartEnabled();
            }
        }

        private void ExitApplication()
        {
            _pollTimer.Stop();
            _fadeTimer.Stop();
            RestoreAllAudio();
            _trayIcon.Visible = false;
            Application.Exit();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_hookForeground != IntPtr.Zero) NativeMethods.UnhookWinEvent(_hookForeground);
                if (_hookMinStart != IntPtr.Zero) NativeMethods.UnhookWinEvent(_hookMinStart);
                if (_hookMinEnd != IntPtr.Zero) NativeMethods.UnhookWinEvent(_hookMinEnd);
                if (_pollTimer != null) _pollTimer.Dispose();
                if (_fadeTimer != null) _fadeTimer.Dispose();
                if (_trayIcon != null) _trayIcon.Dispose();
                if (_menu != null) _menu.Dispose();
                if (_iconActive != null) _iconActive.Dispose();
                if (_iconMuted != null) _iconMuted.Dispose();
                if (_iconPaused != null) _iconPaused.Dispose();
            }
            base.Dispose(disposing);
        }

        private static Icon CreateSpeakerIcon(Color mainColor, bool muted, bool paused)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (var brush = new SolidBrush(mainColor))
                {
                    Point[] speaker = new[]
                    {
                        new Point(4, 11),
                        new Point(10, 11),
                        new Point(17, 5),
                        new Point(17, 27),
                        new Point(10, 21),
                        new Point(4, 21)
                    };
                    g.FillPolygon(brush, speaker);
                }

                if (muted)
                {
                    using (var pen = new Pen(Color.FromArgb(235, 75, 75), 3f))
                    {
                        pen.StartCap = LineCap.Round;
                        pen.EndCap = LineCap.Round;
                        g.DrawLine(pen, 20, 11, 29, 21);
                        g.DrawLine(pen, 29, 11, 20, 21);
                    }
                }
                else if (paused)
                {
                    using (var pen = new Pen(Color.FromArgb(200, 200, 200), 2.5f))
                    {
                        g.DrawLine(pen, 22, 10, 22, 22);
                        g.DrawLine(pen, 27, 10, 27, 22);
                    }
                }
                else
                {
                    using (var pen = new Pen(mainColor, 2.5f))
                    {
                        pen.StartCap = LineCap.Round;
                        pen.EndCap = LineCap.Round;
                        g.DrawArc(pen, 15, 10, 8, 12, -55, 110);
                        g.DrawArc(pen, 17, 6, 12, 20, -55, 110);
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (var temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally
                {
                    NativeMethods.DestroyIcon(hIcon);
                }
            }
        }
    }

    internal static class NativeMethods
    {
        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
        public const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;

        public delegate void WinEventDelegate(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(
            uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);
    }

    internal static class AudioController
    {
        private const int eRender = 0;
        private const int DEVICE_STATE_ACTIVE = 0x00000001;
        private const int CLSCTX_ALL = 23;
        private static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

        public static bool GetProcessAudioState(uint targetPid, out float volume, out bool muted)
        {
            float maxVol = 0f;
            bool allMuted = true;
            bool found = false;

            ForEachProcessSession(targetPid, vol =>
            {
                float v;
                bool m;
                vol.GetMasterVolume(out v);
                vol.GetMute(out m);
                if (!found || v > maxVol) maxVol = v;
                if (!m) allMuted = false;
                found = true;
            });

            volume = found ? maxVol : 1.0f;
            muted = found && allMuted;
            return found;
        }

        public static bool SetProcessVolume(uint targetPid, float volume)
        {
            volume = Math.Max(0f, Math.Min(1f, volume));
            bool found = false;
            Guid ctx = Guid.Empty;

            ForEachProcessSession(targetPid, vol =>
            {
                vol.SetMasterVolume(volume, ref ctx);
                found = true;
            });

            return found;
        }

        public static bool SetProcessMute(uint targetPid, bool mute)
        {
            bool found = false;
            Guid ctx = Guid.Empty;

            ForEachProcessSession(targetPid, vol =>
            {
                bool currentMute;
                vol.GetMute(out currentMute);
                if (currentMute != mute)
                {
                    vol.SetMute(mute, ref ctx);
                }
                found = true;
            });

            return found;
        }

        private static void ForEachProcessSession(uint targetPid, Action<ISimpleAudioVolume> action)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDeviceCollection devices = null;

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out devices);
                if (devices == null) return;

                int deviceCount;
                devices.GetCount(out deviceCount);

                for (int d = 0; d < deviceCount; d++)
                {
                    IMMDevice device = null;
                    object mgrObj = null;
                    IAudioSessionEnumerator sessionEnum = null;

                    try
                    {
                        devices.Item(d, out device);
                        if (device == null) continue;

                        Guid iid = IID_IAudioSessionManager2;
                        device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out mgrObj);
                        var mgr = mgrObj as IAudioSessionManager2;
                        if (mgr == null) continue;

                        mgr.GetSessionEnumerator(out sessionEnum);
                        if (sessionEnum == null) continue;

                        int sessionCount;
                        sessionEnum.GetCount(out sessionCount);

                        for (int i = 0; i < sessionCount; i++)
                        {
                            IAudioSessionControl ctl = null;
                            try
                            {
                                sessionEnum.GetSession(i, out ctl);
                                var ctl2 = ctl as IAudioSessionControl2;
                                if (ctl2 == null) continue;

                                uint pid;
                                ctl2.GetProcessId(out pid);
                                if (pid == targetPid)
                                {
                                    var vol = ctl as ISimpleAudioVolume;
                                    if (vol != null)
                                    {
                                        action(vol);
                                    }
                                }
                            }
                            catch { }
                            finally
                            {
                                if (ctl != null) Marshal.ReleaseComObject(ctl);
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        if (sessionEnum != null) Marshal.ReleaseComObject(sessionEnum);
                        if (mgrObj != null) Marshal.ReleaseComObject(mgrObj);
                        if (device != null) Marshal.ReleaseComObject(device);
                    }
                }
            }
            catch { }
            finally
            {
                if (devices != null) Marshal.ReleaseComObject(devices);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }

        public static HashSet<uint> GetActiveAudioProcessIds()
        {
            var pids = new HashSet<uint>();
            IMMDeviceEnumerator enumerator = null;
            IMMDeviceCollection devices = null;

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out devices);
                if (devices == null) return pids;

                int deviceCount;
                devices.GetCount(out deviceCount);

                for (int d = 0; d < deviceCount; d++)
                {
                    IMMDevice device = null;
                    object mgrObj = null;
                    IAudioSessionEnumerator sessionEnum = null;

                    try
                    {
                        devices.Item(d, out device);
                        if (device == null) continue;

                        Guid iid = IID_IAudioSessionManager2;
                        device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out mgrObj);
                        var mgr = mgrObj as IAudioSessionManager2;
                        if (mgr == null) continue;

                        mgr.GetSessionEnumerator(out sessionEnum);
                        if (sessionEnum == null) continue;

                        int sessionCount;
                        sessionEnum.GetCount(out sessionCount);

                        for (int i = 0; i < sessionCount; i++)
                        {
                            IAudioSessionControl ctl = null;
                            try
                            {
                                sessionEnum.GetSession(i, out ctl);
                                var ctl2 = ctl as IAudioSessionControl2;
                                if (ctl2 == null) continue;

                                uint pid;
                                ctl2.GetProcessId(out pid);
                                if (pid != 0) pids.Add(pid);
                            }
                            catch { }
                            finally
                            {
                                if (ctl != null) Marshal.ReleaseComObject(ctl);
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        if (sessionEnum != null) Marshal.ReleaseComObject(sessionEnum);
                        if (mgrObj != null) Marshal.ReleaseComObject(mgrObj);
                        if (device != null) Marshal.ReleaseComObject(device);
                    }
                }
            }
            catch { }
            finally
            {
                if (devices != null) Marshal.ReleaseComObject(devices);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }

            return pids;
        }

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out int pcDevices);

            [PreserveSig]
            int Item(int nDevice, out IMMDevice ppDevice);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams,
                [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig]
            int GetAudioSessionControl(IntPtr AudioSessionGuid, int StreamFlags, out IntPtr SessionControl);

            [PreserveSig]
            int GetSimpleAudioVolume(IntPtr AudioSessionGuid, int StreamFlags, out ISimpleAudioVolume AudioVolume);

            [PreserveSig]
            int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
        }

        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig]
            int GetCount(out int SessionCount);

            [PreserveSig]
            int GetSession(int SessionCount, out IAudioSessionControl Session);
        }

        [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            [PreserveSig] int GetState(out int pRetVal);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            [PreserveSig] int GetGroupingParam(out Guid pRetVal);
            [PreserveSig] int SetGroupingParam(ref Guid Override, ref Guid EventContext);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr NewNotifications);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr NewNotifications);
        }

        [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            [PreserveSig] int NotImpl1();
            [PreserveSig] int NotImpl2();
            [PreserveSig] int NotImpl3();
            [PreserveSig] int NotImpl4();
            [PreserveSig] int NotImpl5();
            [PreserveSig] int NotImpl6();
            [PreserveSig] int NotImpl7();
            [PreserveSig] int NotImpl8();
            [PreserveSig] int NotImpl9();

            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int GetProcessId(out uint pRetVal);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference(bool optOut);
        }

        [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig]
            int SetMasterVolume(float fLevel, ref Guid EventContext);

            [PreserveSig]
            int GetMasterVolume(out float pfLevel);

            [PreserveSig]
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid EventContext);

            [PreserveSig]
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }
    }
}
