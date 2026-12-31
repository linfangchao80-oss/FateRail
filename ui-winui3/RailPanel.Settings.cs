using GenshinMulti;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace StarRailHandoff.App;

public sealed partial class RailPanel
{
    private bool _loadingStarRailExe;
    private bool _starRailSettingsBusy;
    private string? _loadedStarRailSettingsRev;
    private bool _hasDefaultM7a;

    private static void SetSettingsFeedback(TextBlock? box, string text, bool? ok)
    {
        if (box is null) return;
        box.Text = text;
        var key = ok switch
        {
            true => "SuccessBrush",
            false => "DangerBrush",
            null => "WarnBrush",
        };
        if (Application.Current.Resources.TryGetValue(key, out var val) && val is Brush brush)
            box.Foreground = brush;
    }

    private void SetStarRailSettingsBusy(bool busy)
    {
        _starRailSettingsBusy = busy;
        var allow = !busy && !_running && !_runAllActive && !_managing && !scheduleOnly;
        if (StarRailExeBox is not null) StarRailExeBox.IsEnabled = allow;
        if (BrowseStarRailExeButton is not null) BrowseStarRailExeButton.IsEnabled = allow;
        if (DetectStarRailExeButton is not null) DetectStarRailExeButton.IsEnabled = allow;
        if (SaveStarRailExeButton is not null) SaveStarRailExeButton.IsEnabled = allow;
        if (ClearStarRailExeButton is not null) ClearStarRailExeButton.IsEnabled = allow;
        if (SetDefaultM7aButton is not null) SetDefaultM7aButton.IsEnabled = allow;
        if (ClearDefaultM7aButton is not null) ClearDefaultM7aButton.IsEnabled = allow && _hasDefaultM7a;
        if (RefreshDefaultM7aButton is not null) RefreshDefaultM7aButton.IsEnabled = !busy;
    }

    private void LoadStarRailSettingsUi()
    {
        LoadStarRailExeFromDisk();
        _ = RefreshDefaultM7aAsync();
    }

    private void LoadStarRailExeFromDisk()
    {
        if (StarRailExeBox is null) return;
        _loadingStarRailExe = true;
        try
        {
            var res = AppSettingsService.LoadForRead(GenshinMulti.App.App.ProjectRoot);
            if (res.Status is ConfigLoadStatus.Corrupted or ConfigLoadStatus.Locked or ConfigLoadStatus.Error)
            {
                _loadedStarRailSettingsRev = null;
                StarRailExeBox.Text = "";
                SetSettingsFeedback(StarRailExeFeedback, "读取配置失败：" + (res.Error ?? res.Status.ToString()), false);
                return;
            }
            _loadedStarRailSettingsRev = ConfigRevision.ComputeSettings(res.Value);
            var saved = res.Value.StarRailExe ?? "";
            StarRailExeBox.Text = saved;
            if (string.IsNullOrWhiteSpace(saved))
            {
                SetSettingsFeedback(StarRailExeFeedback, "当前未指定自定义路径，将按默认规则自动解析 StarRail.exe。", true);
            }
            else
            {
                var err = StarRailPath.Error(saved, allowEmpty: false);
                SetSettingsFeedback(StarRailExeFeedback, err ?? "已验证星铁游戏路径有效。", err is null);
            }
        }
        catch (Exception ex)
        {
            _loadedStarRailSettingsRev = null;
            SetSettingsFeedback(StarRailExeFeedback, "读取星铁路径失败：" + ex.Message, false);
        }
        finally
        {
            _loadingStarRailExe = false;
            SetStarRailSettingsBusy(_starRailSettingsBusy);
        }
    }

    private void StarRailExeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingStarRailExe || StarRailExeFeedback is null) return;
        SetSettingsFeedback(StarRailExeFeedback, "路径尚未保存，请点击「保存并验证」。", null);
    }

    private async void BrowseStarRailExe_Click(object sender, RoutedEventArgs e)
    {
        if (_starRailSettingsBusy || _running || _runAllActive) return;
        try
        {
            var win = GenshinMulti.App.App.ActiveWindow;
            if (win is null) return;
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(win.AppWindow.Id);
            picker.FileTypeFilter.Add(".exe");
            var file = await picker.PickSingleFileAsync();
            if (file is not null)
                StarRailExeBox.Text = file.Path;
        }
        catch (Exception ex)
        {
            SetSettingsFeedback(StarRailExeFeedback, $"无法打开文件选择器（0x{ex.HResult:X8}），请手动粘贴路径。", false);
        }
    }

    private async void DetectStarRailExe_Click(object sender, RoutedEventArgs e)
    {
        if (_starRailSettingsBusy || _running || _runAllActive) return;
        SetStarRailSettingsBusy(true);
        try
        {
            var detected = await Task.Run(() => StarRailPath.Detect(null));
            if (string.IsNullOrEmpty(detected))
            {
                SetSettingsFeedback(StarRailExeFeedback, "常见目录和运行中进程未找到 StarRail.exe，请点击「浏览…」手动选择。", false);
                return;
            }
            StarRailExeBox.Text = detected;
            SetSettingsFeedback(StarRailExeFeedback, "已检测到星铁游戏程序，请确认路径后点击「保存并验证」。", null);
        }
        catch (Exception ex)
        {
            SetSettingsFeedback(StarRailExeFeedback, "自动检测失败：" + ex.Message, false);
        }
        finally
        {
            SetStarRailSettingsBusy(false);
        }
    }

    private void SaveStarRailExe_Click(object sender, RoutedEventArgs e)
        => SaveStarRailExeCore(StarRailExeBox.Text);

    private void ClearStarRailExe_Click(object sender, RoutedEventArgs e)
        => SaveStarRailExeCore("");

    private void SaveStarRailExeCore(string rawInput)
    {
        if (_starRailSettingsBusy || _running || _runAllActive || scheduleOnly) return;
        try
        {
            using var gate = GameGate.Enter(GenshinMulti.App.App.ProjectRoot, true, out var gateError);
            if (gate is null || RunHost.Instance.IsBusy)
            {
                SetSettingsFeedback(StarRailExeFeedback, gateError ?? "当前有任务在运行，请任务结束后再保存。", false);
                return;
            }

            var updated = StarRailPath.Save(GenshinMulti.App.App.ProjectRoot, rawInput, _loadedStarRailSettingsRev);
            _loadedStarRailSettingsRev = ConfigRevision.ComputeSettings(updated);
            _loadingStarRailExe = true;
            try
            {
                StarRailExeBox.Text = updated.StarRailExe ?? "";
            }
            finally
            {
                _loadingStarRailExe = false;
            }

            var msg = string.IsNullOrWhiteSpace(updated.StarRailExe)
                ? "已清空自定义路径，后续将使用默认解析规则。"
                : "已保存并验证星铁游戏路径。";
            SetSettingsFeedback(StarRailExeFeedback, msg, true);
            AppendLog("[星铁设置] " + msg + (string.IsNullOrWhiteSpace(updated.StarRailExe) ? "" : $" ({updated.StarRailExe})"));
        }
        catch (ConfigConflictException)
        {
            SetSettingsFeedback(StarRailExeFeedback, "配置已在其他位置（如网页端或定时设置页）更新，请刷新后再保存。", false);
        }
        catch (Exception ex)
        {
            SetSettingsFeedback(StarRailExeFeedback, ex.Message, false);
        }
    }

    private async void RefreshDefaultM7a_Click(object sender, RoutedEventArgs e)
        => await RefreshDefaultM7aAsync();

    private async Task RefreshDefaultM7aAsync()
    {
        if (DefaultM7aStatusText is null) return;
        try
        {
            var (code, stdout, stderr) = await RunPwshCaptureExAsync(new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Manage-Accounts.ps1"),
                "-Action", "ListInstances", "-Json"
            });
            if (code != 0)
            {
                var err = FirstNonEmptyLine(stderr, stdout);
                await UiDispatch.TryRunAsync(DispatcherQueue, "更新默认实例失败状态", () =>
                {
                    _hasDefaultM7a = false;
                    DefaultM7aStatusText.Text = "读取失败";
                    DefaultM7aExeText.Text = "—";
                    DefaultM7aDataText.Text = "—";
                    SetSettingsFeedback(DefaultM7aFeedback, "读取全局默认实例失败：" + err, false);
                    SetStarRailSettingsBusy(_starRailSettingsBusy);
                });
                return;
            }

            var line = ExtractJsonLine(stdout);
            string displayName = "";
            string exe = "";
            string dataDir = "";
            bool hasDefault = false;
            bool? statusOk = null;
            if (line is not null)
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("default", out var def) && def.ValueKind == JsonValueKind.Object)
                {
                    hasDefault = true;
                    displayName = GetStr(def, "displayName", "DisplayName");
                    exe = GetStr(def, "exe", "Exe");
                    dataDir = GetStr(def, "dataDir", "DataDir");
                    if (root.TryGetProperty("instances", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var it in arr.EnumerateArray())
                        {
                            var itExe = GetStr(it, "Exe", "exe");
                            if (string.Equals(itExe, exe, StringComparison.OrdinalIgnoreCase))
                            {
                                if (it.TryGetProperty("StatusOk", out var okV))
                                    statusOk = okV.ValueKind == JsonValueKind.True;
                                break;
                            }
                        }
                    }
                }
            }

            await UiDispatch.TryRunAsync(DispatcherQueue, "刷新默认三月七实例展示", () =>
            {
                _hasDefaultM7a = hasDefault;
                if (!hasDefault)
                {
                    DefaultM7aStatusText.Text = "未设置全局默认实例";
                    DefaultM7aExeText.Text = "—";
                    DefaultM7aDataText.Text = "—";
                    SetSettingsFeedback(DefaultM7aFeedback, "尚未设置全局默认三月七小助手实例；未单独绑定的账号将无法交棒。", null);
                }
                else
                {
                    var exeExists = !string.IsNullOrWhiteSpace(exe) && File.Exists(exe);
                    var statusSuffix = !exeExists ? "（程序文件不存在）"
                        : statusOk == true ? "（已连通）"
                        : statusOk == false ? "（状态检测未通过）"
                        : "";
                    DefaultM7aStatusText.Text = NonEmpty(displayName, "默认实例") + statusSuffix;
                    DefaultM7aExeText.Text = NonEmpty(exe, "—");
                    DefaultM7aDataText.Text = NonEmpty(dataDir, "—");
                    SetSettingsFeedback(DefaultM7aFeedback,
                        exeExists ? "全局默认三月七小助手实例已就绪。" : "警告：当前设置的 m7a.exe 不存在，请重新选择目录。",
                        exeExists);
                }
                SetStarRailSettingsBusy(_starRailSettingsBusy);
            });
        }
        catch (Exception ex)
        {
            await UiDispatch.TryRunAsync(DispatcherQueue, "刷新默认实例异常展示", () =>
            {
                SetSettingsFeedback(DefaultM7aFeedback, "读取全局默认实例异常：" + ex.Message, false);
            });
        }
    }

    private async void SetDefaultM7a_Click(object sender, RoutedEventArgs e)
    {
        if (_starRailSettingsBusy || _running || _runAllActive || scheduleOnly || _managing) return;
        string? folder;
        try { folder = await PickInstallFolderAsync(); }
        catch (Exception ex)
        {
            SetSettingsFeedback(DefaultM7aFeedback, $"无法打开目录选择器（0x{ex.HResult:X8} {ex.Message}）。", false);
            return;
        }
        if (string.IsNullOrEmpty(folder)) return;

        var nested = Path.Combine(folder, "March7thAssistant_full", "m7a.exe");
        var direct = Path.Combine(folder, "m7a.exe");
        string? exe = File.Exists(nested) ? nested : File.Exists(direct) ? direct : null;
        if (exe is null)
        {
            SetSettingsFeedback(DefaultM7aFeedback,
                $"所选目录未找到 m7a.exe：{folder}（期望包含 March7thAssistant_full\\m7a.exe 或 m7a.exe）。", false);
            return;
        }

        var displayName = new DirectoryInfo(folder).Name;
        using var gate = GameGate.Enter(GenshinMulti.App.App.ProjectRoot, true, out var gateError);
        if (gate is null || RunHost.Instance.IsBusy)
        {
            SetSettingsFeedback(DefaultM7aFeedback, gateError ?? "任务运行中，请等待结束后再设置默认实例。", false);
            return;
        }

        SetStarRailSettingsBusy(true);
        try
        {
            var (code, stdout, stderr) = await RunPwshCaptureExAsync(new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Manage-Accounts.ps1"),
                "-Action", "SetDefaultInstance",
                "-M7aExe", exe, "-M7aDisplayName", displayName, "-Json"
            });
            if (code != 0)
            {
                var err = FirstNonEmptyLine(stderr, stdout);
                AppendLog("[星铁设置] 设置全局默认实例失败：" + err);
                SetSettingsFeedback(DefaultM7aFeedback, "设置全局默认实例失败：" + err, false);
                return;
            }
            AppendLog($"[星铁设置] 已设置全局默认实例：{displayName} ({exe})");
            await RefreshDefaultM7aAsync();
            await LoadAccountsAsync();
            SetSettingsFeedback(DefaultM7aFeedback, $"已将全局默认三月七小助手实例设为：{displayName}。", true);
        }
        catch (Exception ex)
        {
            SetSettingsFeedback(DefaultM7aFeedback, "设置全局默认实例异常：" + ex.Message, false);
        }
        finally
        {
            SetStarRailSettingsBusy(false);
        }
    }

    private async void ClearDefaultM7a_Click(object sender, RoutedEventArgs e)
    {
        if (_starRailSettingsBusy || _running || _runAllActive || scheduleOnly || _managing || !_hasDefaultM7a) return;
        var dlg = new ContentDialog
        {
            XamlRoot = Shell.XamlRoot,
            Title = "清除全局默认实例",
            Content = "确定清除全局默认三月七小助手实例？\n\n未单独绑定实例的星铁账号将变为「未绑定」，已单独绑定的账号不受影响。",
            PrimaryButtonText = "清除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        GenshinMulti.App.App.ApplyDialogTheme(dlg);
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        using var gate = GameGate.Enter(GenshinMulti.App.App.ProjectRoot, true, out var gateError);
        if (gate is null || RunHost.Instance.IsBusy)
        {
            SetSettingsFeedback(DefaultM7aFeedback, gateError ?? "任务运行中，请等待结束后再清除。", false);
            return;
        }

        SetStarRailSettingsBusy(true);
        try
        {
            var (code, stdout, stderr) = await RunPwshCaptureExAsync(new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Manage-Accounts.ps1"),
                "-Action", "ClearDefaultInstance", "-Json"
            });
            if (code != 0)
            {
                var err = FirstNonEmptyLine(stderr, stdout);
                AppendLog("[星铁设置] 清除全局默认实例失败：" + err);
                SetSettingsFeedback(DefaultM7aFeedback, "清除全局默认实例失败：" + err, false);
                return;
            }
            AppendLog("[星铁设置] 已清除全局默认三月七小助手实例");
            await RefreshDefaultM7aAsync();
            await LoadAccountsAsync();
            SetSettingsFeedback(DefaultM7aFeedback, "已清除全局默认三月七小助手实例。", true);
        }
        catch (Exception ex)
        {
            SetSettingsFeedback(DefaultM7aFeedback, "清除全局默认实例异常：" + ex.Message, false);
        }
        finally
        {
            SetStarRailSettingsBusy(false);
        }
    }
}