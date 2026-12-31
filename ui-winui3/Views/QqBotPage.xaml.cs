using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace GenshinMulti.App.Views;

/// <summary>
/// QQ 机器人页（阶段C 从设置页拆出，阶段D 的 SecretStore 集成完整保留）：
/// 用户自助完成「填 AppId/AppSecret/群 OpenId → 测试连接 → 保存」闭环。
/// 关键语义（一个都不能少）：
/// ① 加载回填 `SecretStore.LoadQqSecret ?? q.ClientSecret`；
/// ② 测试前 `SecretStore.Resolve` 补全（框被清空也能用安全存储里的密钥）；
/// ③ 保存走 `SecretStore.MigrateFromPlaintext`（写入→回读校验，失败不落盘、不丢数据）；
/// ④ 清除二次确认（ContentDialog，默认取消）后 `DeleteQqSecret`；
/// ⑤ 状态判定 `ComputeQqStatus(q, SecretStore.HasQqSecret)`。
/// 安全红线：ClientSecret 明文绝不进日志 / 测试结果文本 / 证据文件，只以掩码出现。
/// </summary>
public sealed partial class QqBotPage : Page
{
    private AppSettings _settings = new();
    private bool _loading;
    private bool _busy;
    private string _loadedSettingsRev = "";
    private string? _loadedDraft;
    private bool _staleFromWeb;

    public QqBotPage()
    {
        this.InitializeComponent();
    }

    /// <summary>fire-and-forget 兜底：未观察的 Task 异常绝不静默崩进程，落 crash.log 后吞掉。</summary>
    private static async Task GuardAsync(Task task)
    {
        try { await task; }
        catch (Exception ex) { App.CrashLog("QQ 机器人页 fire-and-forget", ex); }
    }

    // ── 加载 ───────────────────────────────────────────────────────────

    internal bool NotificationsReady => NotificationSettings.Children.Count>=4;
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        try
        {
            LoadSettingsIntoUi();

            // 截图/演示脚本：--demo qq-error / --shot settings-qq 填假数据并离线展示
            // 错误面板（绝不发真实请求、绝不写配置）。演示入口随 QQ 区从设置页迁到本页；
            // App.DemoQqError 覆盖两种来源（本进程命令行 / 单实例转发）；
            // 注意 --shot qqbot 是「真实配置截图」入口，不进演示模式。
            if (App.DemoQqError ||
                string.Equals(App.ShotPage, "settings-qq", StringComparison.OrdinalIgnoreCase))
            {
                ApplyDemoQqError();
            }

            // 程序内自测：--selftest-settings 时产出 evidence-settings.txt（证据生成逻辑在
            // SettingsUiHelpers.WriteSelfTestEvidence，仍走 SecretStore，不打印明文）。
            RunSelfTestIfRequested();
            if(!App.DemoQqError && !string.Equals(App.ShotPage,"settings-qq",StringComparison.OrdinalIgnoreCase))
                App.ActiveWindow?.MessagesPage(NotificationSettings);
        }
        catch (Exception ex)
        {
            App.CrashLog("QQ 机器人页加载", ex);
        }
    }

    private void LoadSettingsIntoUi()
    {
        _settings = AppSettingsService.Load(App.ProjectRoot, out var err);
        var q = _settings.QqNotify;

        _loading = true;
        QqEnabledToggle.IsOn = q.Enabled;
        QqShowAccountNotes.IsChecked = q.ShowAccountNotes;
        QqAppIdBox.Text = q.AppId;
        // 阶段D：Secret 优先从安全存储（DPAPI）解密填入，只进内存/控件、绝不落盘明文；
        // 老版本 app-settings.json 里的明文仅作兜底显示（点「保存」时会迁入安全存储并从 json 去掉）。
        QqSecretBox.Password = SecretStore.LoadQqSecret(App.ProjectRoot) ?? q.ClientSecret;
        QqGroupOpenIdBox.Text = q.GroupOpenId;
        SelectBaseUrl(q.BaseUrl);
        ApplyCategoriesToUi(q.Categories);
        QqCategorySaveFeedback.Visibility = Visibility.Collapsed;
        _loading = false;
        _loadedSettingsRev = ConfigRevision.ComputeSettings(_settings);
        _loadedDraft = CurrentDraft();
        _staleFromWeb = false;
        UpdateQqStatus();
        UpdateCategoryControlsState();

        // 安全存储状态行（只说有无，绝不显示内容）
        var stored = SecretStore.HasQqSecret(App.ProjectRoot);
        QqSecretStoreText.Text = stored
            ? "安全存储状态：有密钥（out\\secrets\\qq-clientsecret.bin，DPAPI 当前用户加密）。"
            : "安全存储状态：无密钥文件（未保存过，或已被清除）。";

        if (err is not null)
        {
            App.Log.Report(new LogEvent("WARN", "QQ 机器人页加载：" + err));
            ShowQqResult(false, "配置读取异常（已暂用默认值，禁止保存覆写）", err);
        }
    }

    private string CurrentDraft()
    {
        var secret = (QqSecretBox.Password ?? "").Trim();
        var secretHash = secret.Length == 0
            ? ""
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        return JsonSerializer.Serialize(new
        {
            Enabled = QqEnabledToggle.IsOn,
            ShowAccountNotes = QqShowAccountNotes.IsChecked == true,
            AppId = QqAppIdBox.Text?.Trim() ?? "",
            SecretLen = secret.Length,
            SecretHash = secretHash,
            GroupOpenId = QqGroupOpenIdBox.Text?.Trim() ?? "",
            BaseUrl = SelectedBaseUrl(),
            Categories = ReadCategoriesFromUi(),
        });
    }

    internal void RefreshFromDiskIfIdle()
    {
        if (_busy || _loading) return;
        if (_loadedDraft == null || _loadedDraft == CurrentDraft())
        {
            LoadSettingsIntoUi();
            return;
        }

        const string message = "网页或其他位置已更新设置，请核对后刷新再保存";
        try
        {
            var diskRes = AppSettingsService.LoadForRead(App.ProjectRoot);
            if (diskRes.Status is ConfigLoadStatus.Corrupted or ConfigLoadStatus.Locked or ConfigLoadStatus.Error ||
                !string.Equals(ConfigRevision.ComputeSettings(diskRes.Value), _loadedSettingsRev, StringComparison.Ordinal) ||
                _staleFromWeb)
            {
                _staleFromWeb = true;
                ShowCategoryFeedback(message, "DangerBrush");
                ShowQqResult(false, "设置已在外部更新", message);
            }
        }
        catch (Exception)
        {
            _staleFromWeb = true;
            ShowCategoryFeedback(message, "DangerBrush");
            ShowQqResult(false, "设置已在外部更新", message);
        }
    }

    internal void WebNoticesSaved()
    {
        if (_busy || _loading)
        {
            _staleFromWeb = true;
            return;
        }

        if (_loadedDraft == null || _loadedDraft == CurrentDraft())
        {
            LoadSettingsIntoUi();
            ShowCategoryFeedback("已同步网页保存的通知设置", "SuccessBrush");
            return;
        }

        _staleFromWeb = true;
        const string message = "网页已更新通知设置。此处保留了未保存的编辑，请核对后刷新再保存。";
        ShowCategoryFeedback(message, "DangerBrush");
        ShowQqResult(false, "通知设置冲突", message);
    }

    // ── 状态胶囊 / 即时校验 ────────────────────────────────────────────

    private QqNotifySettings BuildQqFromUi()
    {
        var q = (_settings.QqNotify ?? new QqNotifySettings()).Clone();
        q.Enabled = QqEnabledToggle.IsOn;
        q.ShowAccountNotes = QqShowAccountNotes.IsChecked==true;
        q.AppId = QqAppIdBox.Text?.Trim() ?? "";
        q.ClientSecret = QqSecretBox.Password?.Trim() ?? "";
        q.GroupOpenId = QqGroupOpenIdBox.Text?.Trim() ?? "";
        q.BaseUrl = SelectedBaseUrl();
        q.Categories = ReadCategoriesFromUi();
        return q;
    }

    private void ApplyCategoriesToUi(QqNotifyCategorySettings? categories)
    {
        var c = categories ?? new QqNotifyCategorySettings();
        CatQueueStartToggle.IsOn = c.QueueStart;
        CatSingleSuccessToggle.IsOn = c.SingleAccountSuccess;
        CatFailureAlertToggle.IsOn = c.FailureAlert;
        CatPerGameReportToggle.IsOn = c.PerGameReport;
        CatDualSummaryToggle.IsOn = c.DualQueueSummary;
        CatManualStopSkipToggle.IsOn = c.ManualStopAndSkip;
    }

    private QqNotifyCategorySettings ReadCategoriesFromUi() => new()
    {
        QueueStart = CatQueueStartToggle.IsOn,
        SingleAccountSuccess = CatSingleSuccessToggle.IsOn,
        FailureAlert = CatFailureAlertToggle.IsOn,
        PerGameReport = CatPerGameReportToggle.IsOn,
        DualQueueSummary = CatDualSummaryToggle.IsOn,
        ManualStopAndSkip = CatManualStopSkipToggle.IsOn,
    };

    private void UpdateCategoryControlsState()
    {
        var masterOn = QqEnabledToggle.IsOn;
        var interactive = masterOn && !_busy;
        CatQueueStartToggle.IsEnabled = interactive;
        CatSingleSuccessToggle.IsEnabled = interactive;
        CatFailureAlertToggle.IsEnabled = interactive;
        CatPerGameReportToggle.IsEnabled = interactive;
        CatDualSummaryToggle.IsEnabled = interactive;
        CatManualStopSkipToggle.IsEnabled = interactive;
        QqPresetAllButton.IsEnabled = interactive;
        QqPresetAlertSummaryButton.IsEnabled = interactive;
        QqCategoryListPanel.Opacity = masterOn ? 1.0 : 0.55;
        QqCategoryDisabledBanner.Visibility = masterOn ? Visibility.Collapsed : Visibility.Visible;

        if (!masterOn)
        {
            QqCategorySummaryText.Text = "总开关已关闭";
            QqCategorySummaryText.Foreground = Brush("TextTertiaryBrush");
        }
        else
        {
            var count = ReadCategoriesFromUi().EnabledCount();
            QqCategorySummaryText.Text = $"已启用 {count}/{QqNotifyCategorySettings.TotalCount}";
            QqCategorySummaryText.Foreground = Brush(count > 0 ? "SuccessBrush" : "WarnBrush");
        }
    }

    private void ShowCategoryFeedback(string text, string brushKey)
    {
        QqCategorySaveFeedback.Text = text;
        QqCategorySaveFeedback.Foreground = Brush(brushKey);
        QqCategorySaveFeedback.Visibility = Visibility.Visible;
    }

    private string SelectedBaseUrl()
        => ((QqApiBaseBox.SelectedItem as ComboBoxItem)?.Content as string)?.Trim()
           ?? "https://api.bot.qq.com";

    private void SelectBaseUrl(string? url)
    {
        var want = string.IsNullOrWhiteSpace(url) ? "https://api.bot.qq.com" : url.Trim();
        foreach (var obj in QqApiBaseBox.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Content as string, want, StringComparison.OrdinalIgnoreCase))
            {
                QqApiBaseBox.SelectedItem = item;
                return;
            }
        }
        // 自定义域名：补一项再选中
        var extra = new ComboBoxItem { Content = want };
        QqApiBaseBox.Items.Add(extra);
        QqApiBaseBox.SelectedItem = extra;
    }

    private static SolidColorBrush Brush(string key)
        => (SolidColorBrush)Application.Current.Resources[key];

    private void UpdateQqStatus()
    {
        var q = BuildQqFromUi();
        // 阶段D：Secret 可能只在安全存储里（框被清空/未回填）——也算「已填」，绝不误显示「未配置」
        var secretInStore = string.IsNullOrWhiteSpace(q.ClientSecret) && SecretStore.HasQqSecret(App.ProjectRoot);
        var (text, brushKey) = SettingsUiHelpers.ComputeQqStatus(q, secretInStore);
        QqStatusText.Text = text;
        QqStatusText.Foreground = Brush(brushKey);

        var anyField = !string.IsNullOrWhiteSpace(q.AppId)
                       || !string.IsNullOrWhiteSpace(q.ClientSecret)
                       || secretInStore
                       || !string.IsNullOrWhiteSpace(q.GroupOpenId);
        if (anyField)
        {
            // 校验用「安全存储补全后」的副本：Secret 只在存储里时不再误报「缺少 ClientSecret」
            var effective = secretInStore ? SecretStore.Resolve(App.ProjectRoot, q) : q;
            var (ok, error) = effective.Validate();
            if (ok)
            {
                QqValidateHint.Visibility = Visibility.Collapsed;
            }
            else
            {
                QqValidateHint.Text = "配置校验：" + error;
                QqValidateHint.Visibility = Visibility.Visible;
            }
        }
        else
        {
            QqValidateHint.Visibility = Visibility.Collapsed;
        }
    }

    private void QqEnabledToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_loading)
        {
            UpdateQqStatus();
            UpdateCategoryControlsState();
        }
    }

    private void QqCategoryToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_loading)
        {
            UpdateCategoryControlsState();
            QqCategorySaveFeedback.Visibility = Visibility.Collapsed;
        }
    }

    private void QqPresetAll_Click(object sender, RoutedEventArgs e)
    {
        var preset = new QqNotifyCategorySettings();
        preset.SetAll(true);
        _loading = true;
        ApplyCategoriesToUi(preset);
        _loading = false;
        UpdateCategoryControlsState();
        ShowCategoryFeedback("已应用预设「全选」（点「保存分类开关」生效）", "TextSecondaryBrush");
    }

    private void QqPresetAlertSummary_Click(object sender, RoutedEventArgs e)
    {
        var preset = new QqNotifyCategorySettings();
        preset.ApplyAlertsAndSummaryOnly();
        _loading = true;
        ApplyCategoriesToUi(preset);
        _loading = false;
        UpdateCategoryControlsState();
        ShowCategoryFeedback("已应用预设「仅异常与汇总」（点「保存分类开关」生效）", "TextSecondaryBrush");
    }

    private async void QqSaveCategoriesButton_Click(object sender, RoutedEventArgs e)
    {
        SetQqBusy(true);
        try
        {
            var expectedRev = _loadedSettingsRev;
            var enabled = QqEnabledToggle.IsOn;
            var cats = ReadCategoriesFromUi();
            AppSettings? saved = null;
            var newRev = await Task.Run(() => ConfigStore.UpdateSettingsChecked(App.ProjectRoot, expectedRev, s =>
            {
                s.QqNotify.Enabled = enabled;
                s.QqNotify.Categories = cats;
                saved = s.Clone();
            }));

            var count = saved!.QqNotify.Categories.EnabledCount();
            App.Log.Report(new LogEvent("STEP",
                $"QQ 通知分类开关已保存：总开关={(saved.QqNotify.Enabled ? "开" : "关")}，已启用 {count}/{QqNotifyCategorySettings.TotalCount} 个分类"));

            await UiDispatch.RunAsync(DispatcherQueue, () =>
            {
                _settings = saved!;
                _loadedSettingsRev = newRev;
                _staleFromWeb = false;
                UpdateQqStatus();
                UpdateCategoryControlsState();
                _loadedDraft = CurrentDraft();
                ShowCategoryFeedback(
                    saved.QqNotify.Enabled
                        ? $"分类开关已保存（已启用 {count}/{QqNotifyCategorySettings.TotalCount}）"
                        : "已保存（当前总开关为关闭状态）",
                    "SuccessBrush");
            });
        }
        catch (ConfigConflictException ex)
        {
            UiDispatch.TryPost(DispatcherQueue, "QQ 分类开关保存", () =>
                ShowCategoryFeedback(ex.Message, "DangerBrush"));
        }
        catch (Exception ex)
        {
            App.CrashLog("QQ 分类开关保存", ex);
            UiDispatch.TryPost(DispatcherQueue, "QQ 分类开关保存", () =>
                ShowCategoryFeedback("保存失败：" + ex.Message, "DangerBrush"));
        }
        finally
        {
            UiDispatch.TryPost(DispatcherQueue, "QQ 分类开关保存", () => SetQqBusy(false));
        }
    }

    private void QqField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loading) UpdateQqStatus();
    }

    private void QqSecretBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_loading) UpdateQqStatus();
    }

    private void QqApiBaseBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateQqStatus();
    }

    private void QqSecretReveal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (QqSecretBox.PasswordRevealMode == PasswordRevealMode.Visible)
            {
                QqSecretBox.PasswordRevealMode = PasswordRevealMode.Hidden;
                QqSecretRevealButton.Content = "显示";
            }
            else
            {
                QqSecretBox.PasswordRevealMode = PasswordRevealMode.Visible;
                QqSecretRevealButton.Content = "隐藏";
            }
        }
        catch (Exception ex)
        {
            App.CrashLog("Secret 显示切换", ex);
        }
    }

    // ── 测试 / 保存 / 清除 ─────────────────────────────────────────────

    internal bool IsSavingBot=>QqProgress.IsActive;
    private void SetQqBusy(bool busy)
    {
        _busy = busy;
        QqTestButton.IsEnabled = !busy;
        QqSaveButton.IsEnabled = !busy;
        QqClearButton.IsEnabled = !busy;
        QqSaveCategoriesButton.IsEnabled = !busy;
        QqProgress.IsActive = busy;
        UpdateCategoryControlsState();
    }

    /// <summary>统一的结果面板：成功=绿卡，失败=红卡 + 可折叠排查建议。</summary>
    private void ShowQqResult(bool ok, string title, string message, string? trouble = null, string? note = null)
    {
        QqResultCard.Visibility = Visibility.Visible;
        QqResultCard.Background = (SolidColorBrush)Resources[ok ? "OkCardBrush" : "BadCardBrush"];
        QqResultCard.BorderBrush = (SolidColorBrush)Resources[ok ? "OkCardBorderBrush" : "BadCardBorderBrush"];
        QqResultTitle.Text = title;
        QqResultTitle.Foreground = Brush(ok ? "SuccessBrush" : "DangerBrush");
        QqResultMessage.Text = message;

        if (string.IsNullOrWhiteSpace(note))
        {
            QqResultNote.Visibility = Visibility.Collapsed;
        }
        else
        {
            QqResultNote.Text = note;
            QqResultNote.Visibility = Visibility.Visible;
        }

        if (string.IsNullOrWhiteSpace(trouble))
        {
            QqTroubleExpander.Visibility = Visibility.Collapsed;
        }
        else
        {
            QqTroubleExpander.Visibility = Visibility.Visible;
            QqTroubleText.Text = trouble;
            QqTroubleExpander.IsExpanded = !ok;
        }
    }

    private async void QqTestButton_Click(object sender, RoutedEventArgs e)
    {
        SetQqBusy(true);
        try
        {
            var q = BuildQqFromUi();
            // 阶段D：Secret 可能只在安全存储里（框被清空）——先 Resolve 补全再校验/测试
            var resolved = SecretStore.Resolve(App.ProjectRoot, q);
            var notEnabledNote = resolved.Enabled
                ? null
                : "提示：当前未启用「跑完推送」，测试仅验证配置，不会写入配置、不影响推送开关。";

            // 1) 本地校验先行：不合法绝不发请求
            var (valid, error) = resolved.Validate();
            if (!valid)
            {
                ShowQqResult(false, "连接测试未通过（本地校验）", error ?? "配置不完整",
                    SettingsUiHelpers.Troubleshoot(null, error ?? ""), notEnabledNote);
                App.Log.Report(new LogEvent("WARN", "QQ 连接测试：本地校验未通过——" + error));
                return;
            }

            // 2) 真实链路：换 token + 发一条测试消息（消息内容固定，不含任何凭证）
            var secretForGuard = resolved.ClientSecret;
            var (ok, msg, code) = await QqNotifyService.TestConnectionAsync(resolved, m =>
            {
                // 双保险：服务端万一回显 Secret，也不进日志
                if (!string.IsNullOrEmpty(secretForGuard) && m.Contains(secretForGuard, StringComparison.Ordinal))
                    m = "（内容含 Secret，已拦截不记录）";
                App.Log.Report(new LogEvent("INFO", "QQ 连接测试：" + m));
            });

            if (ok)
            {
                await UiDispatch.RunAsync(DispatcherQueue, () =>
                    ShowQqResult(true, "连接测试成功", "已成功发送测试消息到你指定的群，请到群里确认。", null, notEnabledNote));
                App.Log.Report(new LogEvent("OK",
                    $"QQ 连接测试成功：AppId={SettingsUiHelpers.MaskId(resolved.AppId)}，GroupOpenId={SettingsUiHelpers.MaskId(resolved.GroupOpenId)}"));
            }
            else
            {
                await UiDispatch.RunAsync(DispatcherQueue, () =>
                    ShowQqResult(false, "连接测试失败", msg,
                        SettingsUiHelpers.Troubleshoot(code, msg), notEnabledNote));
            }
        }
        catch (Exception ex)
        {
            App.CrashLog("QQ 测试连接", ex);
            await UiDispatch.RunAsync(DispatcherQueue, () =>
                ShowQqResult(false, "连接测试异常", ex.Message, SettingsUiHelpers.Troubleshoot(null, ex.Message)));
        }
        finally
        {
            await UiDispatch.RunAsync(DispatcherQueue, () => SetQqBusy(false));
        }
    }

    private async void QqSaveButton_Click(object sender, RoutedEventArgs e)
    {
        SetQqBusy(true);
        try
        {
            var expectedRev = _loadedSettingsRev;
            var q = BuildQqFromUi();
            // 严格读取并核对版本；损坏、被占用或外部更新时，禁止先迁移或删除安全存储密钥。
            await Task.Run(() =>
            {
                var latest = AppSettingsService.LoadStrict(App.ProjectRoot);
                if (!string.Equals(ConfigRevision.ComputeSettings(latest), expectedRev, StringComparison.Ordinal))
                    throw new ConfigConflictException("桌面设置已在其他位置（如网页端）更新，请刷新后再保存。");
            });

            // 阶段D：Secret 绝不写明文进 app-settings.json——
            // 有值 → DPAPI 加密写入 out\secrets（MigrateFromPlaintext 含「写入→回读校验」，
            // 校验通过才把内存字段清空再落盘 json）；无值 → 删安全存储文件（用户清空）。
            var secretMask = SettingsUiHelpers.MaskSecret(q.ClientSecret);
            var secretLen = q.ClientSecret?.Trim().Length ?? 0;
            if (!string.IsNullOrWhiteSpace(q.ClientSecret))
            {
                var (migOk, migErr) = await Task.Run(() => SecretStore.MigrateFromPlaintext(App.ProjectRoot, q));
                if (!migOk)
                {
                    // 绝不丢数据：明文保留在内存/输入框，本次不写任何盘（含 json），可重试
                    App.Log.Report(new LogEvent("FAIL", "QQ Secret 写入安全存储失败：" + migErr));
                    await UiDispatch.RunAsync(DispatcherQueue, () =>
                        ShowQqResult(false, "保存失败（安全存储）", migErr ?? "写入安全存储失败",
                            "密钥未写入磁盘、输入框未清空、原配置未改动，请重试或检查磁盘后再次保存。"));
                    return;
                }
            }
            else
            {
                await Task.Run(() => SecretStore.DeleteQqSecret(App.ProjectRoot)); // 用户清空 Secret：删安全存储文件
            }

            AppSettings? saved = null;
            var newRev = await Task.Run(() => ConfigStore.UpdateSettingsChecked(App.ProjectRoot, expectedRev, s =>
            {
                s.QqNotify = q;
                saved = s.Clone();
            }));

            // 迁移后 q.ClientSecret 已清空：校验走「安全存储补全后」的副本，避免误报「缺少 ClientSecret」
            var (ok, error) = SecretStore.Resolve(App.ProjectRoot, q).Validate();
            App.Log.Report(new LogEvent("STEP",
                $"QQ 机器人配置已保存：AppId={SettingsUiHelpers.MaskId(q.AppId)}，" +
                $"GroupOpenId={SettingsUiHelpers.MaskId(q.GroupOpenId)}，" +
                $"Secret={secretMask}（长度 {secretLen}，明文不记录，已加密存入 out\\secrets）"));

            await UiDispatch.RunAsync(DispatcherQueue, () =>
            {
                _settings = saved!;
                _loadedSettingsRev = newRev;
                _staleFromWeb = false;
                UpdateQqStatus();
                UpdateCategoryControlsState();
                _loadedDraft = CurrentDraft();
                QqSecretStoreText.Text = SecretStore.HasQqSecret(App.ProjectRoot)
                    ? "安全存储状态：有密钥（out\\secrets\\qq-clientsecret.bin，DPAPI 当前用户加密）。"
                    : "安全存储状态：无密钥文件（Secret 输入框为空，已删除安全存储）。";
                ShowQqResult(true, "已保存",
                    ok ? "配置已保存到 app-settings.json。建议点「测试连接」验证一次。"
                       : "配置已保存（草稿）：" + error + "。补齐后再测试连接。",
                    null, "Secret 已用 DPAPI(当前用户) 加密存入 out\\secrets\\qq-clientsecret.bin；app-settings.json 与日志均不含明文。");
            });
        }
        catch (ConfigConflictException ex)
        {
            UiDispatch.TryPost(DispatcherQueue, "QQ 配置保存", () =>
                ShowQqResult(false, "保存冲突（未覆盖）", ex.Message,
                    "请重新切换到本页或重新打开全局设置以刷新最新配置，核对后再保存。"));
        }
        catch (Exception ex)
        {
            App.CrashLog("QQ 配置保存", ex);
            UiDispatch.TryPost(DispatcherQueue, "QQ 配置保存", () =>
                ShowQqResult(false, "保存失败", ex.Message, SettingsUiHelpers.Troubleshoot(null, ex.Message)));
        }
        finally
        {
            UiDispatch.TryPost(DispatcherQueue, "QQ 配置保存", () => SetQqBusy(false));
        }
    }

    private async void QqClearButton_Click(object sender, RoutedEventArgs e)
    {
        var expectedRev = _loadedSettingsRev;
        // 阶段D：二次确认——清除会同时删除安全存储里的密钥文件，不可撤销。
        // ContentDialog 必须设 XamlRoot 且在 UI 线程；默认按钮=取消（防误触）。
        var root = XamlRoot ?? (App.ActiveWindow?.Content as FrameworkElement)?.XamlRoot;
        if (root is null)
        {
            // 确认框弹不出来时宁可不动作，也不做不可撤销的清除
            App.Log.Report(new LogEvent("WARN", "QQ 配置清除取消：确认框无法弹出（XamlRoot 未就绪），未做任何改动"));
            await UiDispatch.RunAsync(DispatcherQueue, () =>
                ShowQqResult(false, "未执行清除", "确认框无法弹出（窗口未就绪），为防误删已取消操作，请重试。"));
            return;
        }

        var dlg = new ContentDialog
        {
            XamlRoot = root,
            Title = "确认清除 QQ 机器人配置？",
            Content = "将清空 AppId / AppSecret / 群 OpenId 等全部 QQ 机器人配置，" +
                      "并删除安全存储（out\\secrets）中的密钥文件。此操作不可撤销。",
            PrimaryButtonText = "确认清除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close, // 默认按钮=取消
        };
        App.ApplyDialogTheme(dlg);
        var answer = await dlg.ShowAsync();
        if (answer != ContentDialogResult.Primary)
        {
            App.Log.Report(new LogEvent("STEP", "QQ 配置清除已取消（用户选择取消，未做任何改动）"));
            return;
        }

        SetQqBusy(true);
        try
        {
            // 严格读取并核对版本；损坏、被占用或外部更新时，禁止删除安全存储密钥。
            await Task.Run(() =>
            {
                var latest = AppSettingsService.LoadStrict(App.ProjectRoot);
                if (!string.Equals(ConfigRevision.ComputeSettings(latest), expectedRev, StringComparison.Ordinal))
                    throw new ConfigConflictException("桌面设置已在其他位置（如网页端）更新，请刷新后再清除。");
            });
            await Task.Run(() => SecretStore.DeleteQqSecret(App.ProjectRoot)); // 删安全存储密钥文件（幂等）
            AppSettings? saved = null;
            var newRev = await Task.Run(() => ConfigStore.UpdateSettingsChecked(App.ProjectRoot, expectedRev, s =>
            {
                s.QqNotify = new QqNotifySettings();
                saved = s.Clone();
            })); // 全部清空（Enabled=false）

            await UiDispatch.RunAsync(DispatcherQueue, () =>
            {
                _loading = true;
                QqEnabledToggle.IsOn = false;
                QqShowAccountNotes.IsChecked = false;
                QqAppIdBox.Text = "";
                QqSecretBox.Password = "";
                QqGroupOpenIdBox.Text = "";
                SelectBaseUrl("https://api.bot.qq.com");
                ApplyCategoriesToUi(new QqNotifyCategorySettings());
                QqCategorySaveFeedback.Visibility = Visibility.Collapsed;
                _loading = false;
                _settings = saved!;
                _loadedSettingsRev = newRev;
                _staleFromWeb = false;
                UpdateQqStatus();
                UpdateCategoryControlsState();
                _loadedDraft = CurrentDraft();
                QqSecretStoreText.Text = "安全存储状态：无密钥文件（已删除）。";
            });

            App.Log.Report(new LogEvent("STEP", "QQ 机器人配置已清除（app-settings.json 的 QqNotify 段已清空，安全存储密钥文件已删除）"));
            await UiDispatch.RunAsync(DispatcherQueue, () =>
                ShowQqResult(true, "配置已清除", "QqNotify 段已清空并写入 app-settings.json，安全存储中的密钥文件已删除。"));
        }
        catch (ConfigConflictException ex)
        {
            UiDispatch.TryPost(DispatcherQueue, "QQ 配置清除", () =>
                ShowQqResult(false, "清除冲突（未覆盖）", ex.Message, "请刷新页面核对最新设置后再决定是否清除。"));
        }
        catch (Exception ex)
        {
            App.CrashLog("QQ 配置清除", ex);
            UiDispatch.TryPost(DispatcherQueue, "QQ 配置清除", () =>
                ShowQqResult(false, "清除失败", ex.Message, SettingsUiHelpers.Troubleshoot(null, ex.Message)));
        }
        finally
        {
            UiDispatch.TryPost(DispatcherQueue, "QQ 配置清除", () => SetQqBusy(false));
        }
    }

    /// <summary>演示模式（--demo qq-error / --shot settings-qq / --shot qqbot）：假数据 + 离线错误展示，不发请求、不写配置。</summary>
    private void ApplyDemoQqError()
    {
        QqDemoBanner.Visibility = Visibility.Visible;

        _loading = true;
        QqEnabledToggle.IsOn = true;
        QqAppIdBox.Text = "1000000001";
        QqSecretBox.Password = "fake-secret-for-demo-only";
        QqGroupOpenIdBox.Text = "123456789"; // 故意填「群号」样式，触发中文校验提示
        SelectBaseUrl("https://api.bot.qq.com");
        ApplyCategoriesToUi(new QqNotifyCategorySettings());
        _loading = false;
        UpdateQqStatus();
        UpdateCategoryControlsState();

        var q = BuildQqFromUi();
        var (_, error) = q.Validate();
        ShowQqResult(false, "连接测试失败（演示 · 离线）", error ?? "",
            SettingsUiHelpers.Troubleshoot(null, error ?? ""),
            "演示模式：这是假数据触发的离线校验提示，没有发送任何网络请求，也没有写入配置。");

        QqHelpExpander.IsExpanded = true;
        QqTroubleExpander.IsExpanded = true;
        App.Log.Report(new LogEvent("STEP", "QQ 机器人页演示模式：--demo qq-error（离线假数据，未发真实请求）"));
    }

    // ── 程序内自测（--selftest-settings，证据链复核） ────────────────────
    // 证据生成在 SettingsUiHelpers.WriteSelfTestEvidence（阶段D 版本，走 SecretStore、不打印明文）。
    // QQ 区拆出后由本页触发（截图/自测脚本 --shot settings-qq 会导航到本页）；
    // 与 SettingsPage 共用 SettingsUiHelpers.TryBeginSelfTest 闸门，证据只生成一次。

    private async void RunSelfTestIfRequested()
    {
        if (!App.HasArg("--selftest-settings") || !SettingsUiHelpers.TryBeginSelfTest()) return;

        try
        {
            var path = await Task.Run(() => SettingsUiHelpers.WriteSelfTestEvidence(App.ProjectRoot));
            App.Log.Report(new LogEvent("STEP", "程序内自测完成，证据已写入：" + path));
        }
        catch (Exception ex)
        {
            App.CrashLog("程序内自测", ex);
        }
    }
}
