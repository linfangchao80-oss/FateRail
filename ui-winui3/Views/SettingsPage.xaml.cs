using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace GenshinMulti.App.Views;

public sealed partial class SettingsPage : Page
{

    public SettingsPage()
    {
        this.InitializeComponent();
    }

    /// <summary>fire-and-forget 兜底：未观察的 Task 异常绝不静默崩进程，落 crash.log 后吞掉。</summary>
    private static async Task GuardAsync(Task task)
    {
        try { await task; }
        catch (Exception ex) { App.CrashLog("设置页 fire-and-forget", ex); }
    }

    // ── 加载 ───────────────────────────────────────────────────────────

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        try
        {
            LoadAbout();
            LoadGamePath();
            LoadLaunchArgs();
            _ = GuardAsync(LoadLoginIntervalsAsync());


            // 程序内自测：--selftest-settings 时产出 evidence-settings.txt
            // （QQ 区拆到 QqBotPage 后，证据生成逻辑仍在 SettingsUiHelpers.WriteSelfTestEvidence，
            //   两个页面共用 TryBeginSelfTest 闸门：谁先加载谁生成，只生成一次）
            RunSelfTestIfRequested();

        }
        catch (Exception ex)
        {
            App.CrashLog("设置页加载", ex);
        }
    }


    private void GamePathEdited(object sender, TextChangedEventArgs args)
    {
        if(GamePathFeedback != null) GamePathFeedback.Text = "路径尚未保存，请点击「保存并验证」。";
    }

    private void LoadGamePath()
    {
        try {
            var game = new AccountService().LoadConfig(App.ProjectRoot).Game;
            GamePathBox.Text = game?.Exe ?? "";
            var error = GenshinPath.Error(game);
            SetFeedback(GamePathFeedback, error ?? "已找到游戏程序。", error == null);
        } catch(Exception ex) { SetFeedback(GamePathFeedback,ex.Message,false); }
    }

    private async void BrowseGame_Click(object sender, RoutedEventArgs args)
    {
        try {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.ActiveWindow!.AppWindow.Id);
            picker.FileTypeFilter.Add(".exe");
            var file = await picker.PickSingleFileAsync();
            if(file != null) GamePathBox.Text = file.Path;
        } catch(Exception ex) { SetFeedback(GamePathFeedback,$"无法打开选择器（0x{ex.HResult:X8}），请粘贴路径。",false); }
    }

    private async void DetectGame_Click(object sender, RoutedEventArgs args)
    {
        DetectGame.IsEnabled = SaveGame.IsEnabled = BrowseGame.IsEnabled = GamePathBox.IsEnabled = false;
        try {
            var path = await Task.Run(() => GenshinPath.Detect(null));
            if(path == null) { SetFeedback(GamePathFeedback,"常用目录中未找到原神，请点击「浏览…」。",false); return; }
            GamePathBox.Text = path;
            GamePathFeedback.Text = "检测到游戏程序，请确认路径后点击「保存并验证」。";
        } catch(Exception ex) { SetFeedback(GamePathFeedback,ex.Message,false); }
        finally { DetectGame.IsEnabled = SaveGame.IsEnabled = BrowseGame.IsEnabled = GamePathBox.IsEnabled = true; }
    }

    private void SaveGame_Click(object sender, RoutedEventArgs args)
    {
        try {
            using var lease = GameGate.Enter(App.ProjectRoot,false,out var error);
            if(lease == null) throw new InvalidOperationException(error);
            GamePathBox.Text = GenshinPath.Save(App.ProjectRoot,GamePathBox.Text);
            SetFeedback(GamePathFeedback,"已保存并验证原神游戏路径。",true);
        } catch(Exception ex) { SetFeedback(GamePathFeedback,ex.Message,false); }
    }

    // ── 原神启动参数 ───────────────────────────────────────────────────

    private bool _loadingLaunchArgs;
    private string _savedLaunchArgs = "";

    private void LoadLaunchArgs()
    {
        _loadingLaunchArgs = true;
        try
        {
            var settings = AppSettingsService.Load(App.ProjectRoot, out var err);
            _savedLaunchArgs = settings.GenshinLaunchArgs ?? "";
            LaunchArgsBox.Text = _savedLaunchArgs;
            if (err is not null)
            {
                SetFeedback(LaunchArgsFeedback, $"读取配置提示：{err}", false);
                return;
            }

            var (ok, parsed, parseErr) = GenshinLaunchArgs.TryParse(_savedLaunchArgs);
            if (!ok)
            {
                SetFeedback(LaunchArgsFeedback, $"当前已保存参数无效：{parseErr}", false);
            }
            else if (parsed.Length == 0)
            {
                SetFeedback(LaunchArgsFeedback, "当前未配置启动参数，将按默认方式启动。", true);
            }
            else
            {
                SetFeedback(LaunchArgsFeedback, $"已保存 {parsed.Length} 项启动参数。", true);
            }
        }
        catch (Exception ex)
        {
            SetFeedback(LaunchArgsFeedback, "读取启动参数失败：" + ex.Message, false);
        }
        finally
        {
            _loadingLaunchArgs = false;
        }
    }

    private void LaunchArgsEdited(object sender, TextChangedEventArgs args)
    {
        if (_loadingLaunchArgs || LaunchArgsFeedback == null) return;
        var raw = LaunchArgsBox.Text ?? "";
        var (ok, parsed, error) = GenshinLaunchArgs.TryParse(raw);
        if (!ok)
        {
            SetFeedback(LaunchArgsFeedback, error ?? "启动参数格式无效。", false);
            return;
        }

        if (string.Equals(raw.Trim(), _savedLaunchArgs, StringComparison.Ordinal))
        {
            SetFeedback(LaunchArgsFeedback,
                parsed.Length == 0 ? "当前未配置启动参数，将按默认方式启动。" : $"已保存 {parsed.Length} 项启动参数。",
                true);
            return;
        }

        LaunchArgsFeedback.Text = parsed.Length == 0
            ? "参数已清空但尚未保存，请点击「保存参数」。"
            : $"校验通过（共 {parsed.Length} 项），尚未保存，请点击「保存参数」。";
        LaunchArgsFeedback.Foreground = Brush("WarnBrush");
    }

    private void Preset1080p_Click(object sender, RoutedEventArgs args)
    {
        LaunchArgsBox.Text = GenshinLaunchArgs.Preset1080pBorderless;
    }

    private void ClearLaunchArgs_Click(object sender, RoutedEventArgs args)
    {
        LaunchArgsBox.Text = "";
    }

    private void SaveLaunchArgs_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var raw = (LaunchArgsBox.Text ?? "").Trim();
            var (ok, parsed, error) = GenshinLaunchArgs.TryParse(raw);
            if (!ok)
            {
                SetFeedback(LaunchArgsFeedback, error ?? "启动参数格式无效。", false);
                return;
            }

            var settings = AppSettingsService.Load(App.ProjectRoot);
            settings.GenshinLaunchArgs = raw;
            AppSettingsService.Save(App.ProjectRoot, settings);

            _savedLaunchArgs = raw;
            _loadingLaunchArgs = true;
            try { LaunchArgsBox.Text = raw; }
            finally { _loadingLaunchArgs = false; }

            if (parsed.Length == 0)
            {
                SetFeedback(LaunchArgsFeedback, "已清空并保存启动参数，后续将按默认方式启动。", true);
                App.Log.Report(new LogEvent("INFO", "已清空原神全局启动参数"));
            }
            else
            {
                SetFeedback(LaunchArgsFeedback, $"已保存 {parsed.Length} 项启动参数。", true);
                App.Log.Report(new LogEvent("INFO", $"已保存原神全局启动参数：{GenshinLaunchArgs.FormatForLog(parsed)}"));
            }
        }
        catch (Exception ex)
        {
            SetFeedback(LaunchArgsFeedback, "保存启动参数失败：" + ex.Message, false);
        }
    }

    private void LoadAbout()
    {
        TxtAboutVersion.Text = $"星缘巡航 · 原铁日常助手（GenshinMulti.App）{App.DisplayVersion}";
        TxtAboutRoot.Text = $"工程根：{App.ProjectRoot}";
        TxtAboutArch.Text =
            $"架构：{RuntimeInformation.ProcessArchitecture} · WinUI3（Windows App SDK 2.7.2）· " +
            $".NET {Environment.Version} · Windows {Environment.OSVersion.Version}";
    }


    private static void SetFeedback(TextBlock target, string text, bool ok)
    {
        target.Text = text;
        target.Foreground = Brush(ok ? "SuccessBrush" : "DangerBrush");
    }

    private static SolidColorBrush Brush(string key)
        => (SolidColorBrush)Application.Current.Resources[key];


    // ── 登录间隔 ───────────────────────────────────────────────────────


    private bool _changingInterval;
    private bool _intervalEnabled;
    private double _savedHours;

    private void SetIntervalControls(bool ready)
    {
        IntervalToggle.IsEnabled = ready;
        MinIntervalBox.IsEnabled = MinIntervalSaveButton.IsEnabled = ready && _intervalEnabled;
    }

    private void DisplayInterval(LoginHistory history)
    {
        _intervalEnabled = history.IntervalEnabled;
        _savedHours = history.MinIntervalHours;
        IntervalToggle.IsOn = _intervalEnabled;
        MinIntervalBox.Value = _savedHours;
        IntervalSwitchFeedback.Text = _intervalEnabled
            ? $"同一账号两次登录至少间隔 {_savedHours:0.#} 小时。"
            : $"已暂停检查，重新开启时沿用 {_savedHours:0.#} 小时。";
        IntervalSwitchFeedback.Foreground = Brush(_intervalEnabled ? "SuccessBrush" : "WarnBrush");
        SetFeedback(MinIntervalFeedback, $"已保存 {_savedHours:0.#} 小时，共 {history.LastLogin.Count} 条登录记录。", true);
    }

    private void IntervalToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_changingInterval && sender is ToggleSwitch { IsEnabled: true } toggle)
            _ = GuardAsync(SaveIntervalAsync(enabled: toggle.IsOn));
    }

    private async Task SaveIntervalAsync(bool? enabled = null, double? hours = null)
    {
        if (_changingInterval) return;
        _changingInterval = true;
        SetIntervalControls(false);
        MinIntervalProgress.IsActive = true;
        try
        {
            var saved = await Task.Run(() => LoginHistoryService.SetInterval(App.ProjectRoot, enabled, hours));
            DisplayInterval(saved);
            App.Log.Report(new LogEvent("INFO", $"同账号登录间隔：{(_intervalEnabled ? "开启" : "关闭")}，{_savedHours:0.#} 小时"));
        }
        catch (Exception ex)
        {
            IntervalToggle.IsOn = _intervalEnabled;
            MinIntervalBox.Value = _savedHours;
            SetFeedback(IntervalSwitchFeedback, "保存失败：" + ex.Message, false);
            SetFeedback(MinIntervalFeedback, "保存失败：" + ex.Message, false);
        }
        finally
        {
            MinIntervalProgress.IsActive = false;
            SetIntervalControls(true);
            _changingInterval = false;
        }
    }

    private async Task LoadLoginIntervalsAsync()
    {
        try
        {
            SetIntervalControls(false);
            var hist = await Task.Run(() =>
            {
                var history = LoginHistoryService.Load(App.ProjectRoot, out var error);
                if (error != null) throw new InvalidDataException(error);
                return history;
            });
            DisplayInterval(hist);
            SetIntervalControls(true);
        }
        catch (Exception ex)
        {
            SetFeedback(IntervalSwitchFeedback, "读取失败：" + ex.Message, false);
            SetFeedback(MinIntervalFeedback, "读取失败：" + ex.Message, false);
        }
        try
        {
            var gap = await Task.Run(() =>
            {
                var cfg = new AccountService().LoadConfig(App.ProjectRoot);
                return cfg.Policy;
            });

            await UiDispatch.RunAsync(DispatcherQueue, () =>
            {
                DisplayGap(gap);
            });
        }
        catch (Exception ex)
        {
            App.CrashLog("登录间隔加载", ex);
            await UiDispatch.RunAsync(DispatcherQueue, () =>
            {
                SetFeedback(GapFeedback, "读取失败：" + ex.Message, false);
            });
        }
    }

    private void MinIntervalBox_ValueChanged(object sender, NumberBoxValueChangedEventArgs e)
    {
        var v = MinIntervalBox.Value;
        if (double.IsNaN(v) || v < 1 || v > 48)
            SetFeedback(MinIntervalFeedback, "校验：最小登录间隔必须在 1–48 小时之间", false);
    }

    private void GapBox_ValueChanged(object sender, NumberBoxValueChangedEventArgs e)
    {
        var min = GapMinBox.Value;
        var max = GapMaxBox.Value;
        if (double.IsNaN(min) || double.IsNaN(max))
            SetFeedback(GapFeedback, "校验：请填写两个分钟数", false);
        else if (min > max)
            SetFeedback(GapFeedback, "校验：随机间隔下限不能大于上限", false);
    }

    private void MinIntervalSaveButton_Click(object sender, RoutedEventArgs e)
    {
        var value = MinIntervalBox.Value;
        if (!double.IsFinite(value) || value is < 1 or > 48)
        {
            SetFeedback(MinIntervalFeedback, "最小登录间隔必须在 1–48 小时之间", false);
            return;
        }
        _ = GuardAsync(SaveIntervalAsync(hours: value));
    }
    private bool _gapEnabled;

    private void SetGapControls(bool ready)
    {
        GapToggle.IsEnabled = ready;
        GapMinBox.IsEnabled = GapMaxBox.IsEnabled = GapSaveButton.IsEnabled = ready && _gapEnabled;
    }

    private void DisplayGap(PolicyConfig policy)
    {
        _gapEnabled = policy.GapEnabled;
        GapToggle.IsOn = _gapEnabled;
        GapMinBox.Value = policy.GapMinutesMin;
        GapMaxBox.Value = policy.GapMinutesMax;
        var range = $"{policy.GapMinutesMin}–{policy.GapMinutesMax} 分钟";
        SetFeedback(GapFeedback, _gapEnabled ? $"切换账号前随机等待 {range}。" : $"切换账号时不等待，已保留 {range}。", true);
        SetGapControls(true);
    }

    private void GapToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { IsEnabled: true } toggle && toggle.IsOn != _gapEnabled)
            _ = GuardAsync(SaveGapAsync(toggle.IsOn));
    }

    private void GapSaveButton_Click(object sender, RoutedEventArgs e) => _ = GuardAsync(SaveGapAsync(null));

    private async Task SaveGapAsync(bool? enabled)
    {
        var min = GapMinBox.Value;
        var max = GapMaxBox.Value;
        if (enabled == null && (!double.IsInteger(min) || !double.IsInteger(max) || min < 1 || max > 240 || min > max))
        {
            SetFeedback(GapFeedback, "请输入 1–240 之间的整数分钟，下限不能大于上限。", false);
            return;
        }
        SetGapControls(false);
        GapProgress.IsActive = true;
        try
        {
            var policy = await Task.Run(() =>
            {
                var svc = new AccountService();
                var cfg = svc.LoadConfig(App.ProjectRoot);
                if (enabled.HasValue) cfg.Policy.GapEnabled = enabled.Value;
                else
                {
                    cfg.Policy.GapMinutesMin = (int)min;
                    cfg.Policy.GapMinutesMax = (int)max;
                }
                svc.BackupAccountsFile(App.ProjectRoot);
                svc.SaveConfig(App.ProjectRoot, cfg);
                return cfg.Policy;
            });
            DisplayGap(policy);
        }
        catch (Exception ex)
        {
            GapToggle.IsOn = _gapEnabled;
            SetFeedback(GapFeedback, "保存失败：" + ex.Message, false);
        }
        finally
        {
            SetGapControls(true);
            GapProgress.IsActive = false;
        }
    }

    // ── 程序内自测（--selftest-settings） ───────────────────────────────
    // 阶段C：QQ 区拆到 QqBotPage 后，两个页面都可能被 --selftest-settings 命中；
    // 用 SettingsUiHelpers.TryBeginSelfTest 的进程级闸门保证证据只生成一次。

    private async void RunSelfTestIfRequested()
    {
        if (!App.HasArg("--selftest-settings") || !SettingsUiHelpers.TryBeginSelfTest()) return;

        try
        {
            var path = await Task.Run(() => SettingsUiHelpers.WriteSelfTestEvidence(App.ProjectRoot));
            App.Log.Report(new LogEvent("STEP", "设置页程序内自测完成，证据已写入：" + path));
        }
        catch (Exception ex)
        {
            App.CrashLog("设置页自测", ex);
        }
    }

}

