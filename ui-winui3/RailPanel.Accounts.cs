using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace StarRailHandoff.App;

public sealed partial class RailPanel
{
    // ── E：账号清单（accounts.json 元数据；只读展示，不做自动登录）──────────

    private async void AccountsRefreshButton_Click(object sender, RoutedEventArgs e)
        => await LoadAccountsAsync();

    /// <summary>跑 core\Manage-Accounts.ps1 -Action List -Json，把 accounts.json 元数据（含 M7a* 实例绑定）
    /// 填进账号列表；结束后自动重拉任务列表（「账号清单刷新 → 任务列表刷新」约定）。</summary>
    private async Task LoadAccountsAsync()
    {
        try
        {
            await LoadAccountsCoreAsync();
        }
        catch (Exception ex)
        {
            UiDispatch.TryPost(DispatcherQueue, "星铁账号清单加载异常提示", () =>
            {
                RosterReady = false;
                Updated.Text = "读取失败，请查看日志";
            });
            AppendLog("[账号清单] " + ex.Message);
        }

    }

    private int rosterGeneration;
    private async Task LoadAccountsCoreAsync()
    {
        var request = System.Threading.Interlocked.Increment(ref rosterGeneration);
        var (code, stdout) = await RunPwshCaptureAsync(new[]
        {
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(_root, "core", "Manage-Accounts.ps1"), "-Action", "List", "-Json"
        });
        if (request != System.Threading.Volatile.Read(ref rosterGeneration)) return;
        if (code != 0)
        {
            UiDispatch.TryPost(DispatcherQueue, "星铁账号清单读取失败提示", () =>
            {
                if (request != System.Threading.Volatile.Read(ref rosterGeneration)) return;
                RosterReady = false;
                Updated.Text = "读取失败，请查看日志";
            });
            AppendLog($"[账号清单] 读取失败 exit={code}");
            return;
        }
        var line = ExtractJsonLine(stdout);
        if (line is null)
        {
            UiDispatch.TryPost(DispatcherQueue, "星铁账号清单无输出提示", () =>
            {
                if (request != System.Threading.Volatile.Read(ref rosterGeneration)) return;
                RosterReady = false;
                Updated.Text = "读取失败，请查看日志";
            });
            AppendLog("[账号清单] 无 JSON 输出");
            return;
        }

        var rows = new List<AccountRow>();
        var notes = GenshinMulti.AccountNotes.Read(_root, true);
        using (var doc = JsonDocument.Parse(line))
        {
            foreach (var a in doc.RootElement.EnumerateArray())
            {
                string S(string name) => a.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
                    ? v.ToString() : "";
                var age = a.TryGetProperty("AgeHours", out var ageV) && ageV.ValueKind != JsonValueKind.Null
                    ? ageV.GetDouble().ToString("0.0") : "?";
                var stale = a.TryGetProperty("ExceedsThreshold", out var sV) && sV.ValueKind == JsonValueKind.True;
                var exists = !a.TryGetProperty("SnapshotExists", out var eV) || eV.ValueKind != JsonValueKind.False;
                var binding = S("M7aBinding");
                var dispName = S("M7aDisplayName");
                var exe = S("M7aExe");
                var issue = S("M7aIssue");
                var uid = S("Uid");
                var name = S("Name");
                var enabled = (!a.TryGetProperty("Enabled", out var enV) || enV.ValueKind != JsonValueKind.False) &&
                              (!a.TryGetProperty("enabled", out var enLow) || enLow.ValueKind != JsonValueKind.False);
                rows.Add(new AccountRow
                {
                    Uid = uid,
                    Name = name,
                    Enabled = enabled,
                    Note = notes.GetValueOrDefault(uid, ""),
                    Snapshot = S("Snapshot"),
                    CapturedAtUtc = S("CapturedAtUtc"),
                    AgeText = age,
                    StaleText = stale ? "是" : "否",
                    FileText = exists ? "存在" : "缺失",
                    Status = S("Status"),
                    M7aBinding = binding,
                    M7aDisplayName = dispName,
                    M7aExe = exe,
                    M7aInstallDir = S("M7aInstallDir"),
                    M7aDataDir = S("M7aDataDir"),
                    M7aIssue = issue,
                    M7aText = BuildM7aText(binding, dispName, exe, issue),
                    DisplayText = BuildAccountDisplayText(uid, name, binding, dispName),
                });
            }
        }

        var srcredsDir = Path.Combine(_root, "out", "srcreds");
        var snapshotDirExists = Directory.Exists(srcredsDir);
        var snapshots = snapshotDirExists
            ? Directory.EnumerateFiles(srcredsDir, "*.lkcred")
                .Select(Path.GetFileName)
                .Where(n => n is not null && !n.StartsWith("_pre-restore", StringComparison.OrdinalIgnoreCase))
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : new List<string>();

        var isLatest = false;
        var applied = await UiDispatch.TryRunAsync(DispatcherQueue, "刷新星铁账号与快照清单", () =>
        {
            if (request != System.Threading.Volatile.Read(ref rosterGeneration)) return;
            _suppressAccountEvents = true;
            try
            {
                _accounts.Clear();
                _accounts.AddRange(rows);
                AccountBox.Items.Clear();
                foreach (var r in rows) AccountBox.Items.Add(r.DisplayText);
                // 尽量保持当前选中（按 UidBox 当前 UID 匹配）
                AccountBox.SelectedIndex = FindAccountIndexByUid(UidBox.Text?.Trim());
            }
            finally { _suppressAccountEvents = false; }

            SnapshotBox.Items.Clear();
            if (snapshotDirExists)
            {
                foreach (var f in snapshots) SnapshotBox.Items.Add(f);
            }
            SyncSnapshot();
            RestorePicks(rows); RosterReady = true;
            Updated.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
            UpdateSummary();
            UpdateInstanceTextForCurrentUid();
            isLatest = true;
        });

        if (!applied || !isLatest || request != System.Threading.Volatile.Read(ref rosterGeneration)) return;
        _ = SyncCatalogsAsync();
        var staleCount = rows.Count(r => r.StaleText == "是" || r.FileText == "缺失");
        AppendLog($"[账号清单] 已加载 {rows.Count} 个账号，其中 {staleCount} 个建议重抓/快照缺失（来自 accounts.json，只读快照元数据）");
    }

    // ── 账号 ↔ 实例联动（左表点击 / 下拉选中 / 手填 UID 双向同步）────────

    /// <summary>左表选中行变化：同步到右侧单号控制区（AccountBox / UidBox / Snapshot / 任务）。</summary>
    private void AccountsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressAccountEvents) return;
        if (AccountsList?.SelectedItem is not AccountRow row)
        {
            UpdateSelectedAccountSummary();
            return;
        }
        SelectAccountRow(row, logInstance: true);
    }

    /// <summary>将指定账号行设为当前活动账号（联动左表选中、下拉框、UID、快照与右侧控制区）。</summary>
    private void SelectAccountRow(AccountRow row, bool logInstance = false)
    {
        var idx = FindAccountIndexByUid(row.Uid);
        _suppressAccountEvents = true;
        try
        {
            if (AccountsList != null && !ReferenceEquals(AccountsList.SelectedItem, row))
                AccountsList.SelectedItem = row;
            if (idx >= 0) AccountBox.SelectedIndex = idx;
            UidBox.Text = row.Uid;
            SyncSnapshot();
        }
        finally { _suppressAccountEvents = false; }
        UpdateInstanceTextForCurrentUid();
        if (logInstance)
            AppendLog($"[实例] {NonEmpty(row.Name, row.Uid)} → {DescribeInstanceForLog(row)}（{NonEmpty(row.M7aExe, "无")}）");
        ShowAccountTasks();
    }

    /// <summary>行内「切号」快捷按钮：直接锁定该行并触发切号进游戏。</summary>
    private async void RowSwitchEnter_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRow row) return;
        if (_running || _runAllActive) return;
        SelectAccountRow(row);
        await RunPipelineAsync(switchFirst: true);
    }

    /// <summary>行内「小助手」快捷按钮：直接锁定该行并触发运行小助手。</summary>
    private void RowHandoff_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRow row) return;
        if (_running || _runAllActive) return;
        SelectAccountRow(row);
        if (GetSelectedTaskId() == null)
        {
            Notice($"账号 {NonEmpty(row.Name, row.Uid)} 任务列表尚未就绪，请先在右侧「小助手任务」选择或等待同步完成。", InfoBarSeverity.Warning);
            return;
        }
        HandoffButton_Click(sender, e);
    }

    /// <summary>行内「凭证」快捷按钮：直接锁定该行并打开更新凭证对话框。</summary>
    private async void RowCred_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRow row) return;
        if (_running || _runAllActive || scheduleOnly || _managing) return;
        SelectAccountRow(row);
        await ManageRailAsync(Operation.Update);
    }

    /// <summary>行右键菜单（与原神行右键菜单对称）：切号 / 小助手 / 编辑 / 更新凭证 / 绑定实例 / 解绑实例。</summary>
    private void RailRow_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not AccountRow row) return;
        SelectAccountRow(row);

        var busy = _running || _runAllActive || scheduleOnly || _managing;
        var flyout = new MenuFlyout();

        var miSwitch = new MenuFlyoutItem { Text = "切号进游戏", IsEnabled = !busy };
        miSwitch.Click += async (_, _) => await RunPipelineAsync(switchFirst: true);
        flyout.Items.Add(miSwitch);

        var miHandoff = new MenuFlyoutItem { Text = "运行小助手", IsEnabled = !busy && GetSelectedTaskId() != null };
        miHandoff.Click += (s, args) => HandoffButton_Click(s, args);
        flyout.Items.Add(miHandoff);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var miEdit = new MenuFlyoutItem { Text = "编辑账号", IsEnabled = !busy };
        miEdit.Click += (s, args) => EditRail_Click(fe, args);
        flyout.Items.Add(miEdit);

        var miCred = new MenuFlyoutItem { Text = "更新凭证", IsEnabled = !busy };
        miCred.Click += async (_, _) => await ManageRailAsync(Operation.Update);
        flyout.Items.Add(miCred);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var miBind = new MenuFlyoutItem { Text = "绑定实例…", IsEnabled = !_running && !_runAllActive };
        miBind.Click += (s, args) => BindInstanceButton_Click(s, args);
        flyout.Items.Add(miBind);

        var miUnbind = new MenuFlyoutItem { Text = "解绑实例", IsEnabled = !_running && !_runAllActive };
        miUnbind.Click += (s, args) => UnbindInstanceButton_Click(s, args);
        flyout.Items.Add(miUnbind);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var miToggle = new MenuFlyoutItem
        {
            Text = row.Enabled ? "禁用账号" : "启用账号",
            IsEnabled = !busy,
        };
        miToggle.Click += async (_, _) => await ToggleRailAccountCoreAsync(row);
        flyout.Items.Add(miToggle);

        var miDelete = new MenuFlyoutItem { Text = "删除账号", IsEnabled = !busy };
        miDelete.Click += async (_, _) => await DeleteRailAccountCoreAsync(row);
        flyout.Items.Add(miDelete);

        flyout.ShowAt(fe, e.GetPosition(fe));
    }

    private async void DeleteRailAccount_Click(object sender, RoutedEventArgs e)
    {
        var row = AccountsList?.SelectedItem as AccountRow ?? FindAccountByUid(UidBox.Text?.Trim());
        if (row is null)
        {
            Notice("请先在列表中点击选中要删除的星铁账号。", InfoBarSeverity.Warning);
            return;
        }
        await DeleteRailAccountCoreAsync(row);
    }

    private async void RowDeleteRail_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRow row) return;
        SelectAccountRow(row);
        await DeleteRailAccountCoreAsync(row);
    }

    private async Task DeleteRailAccountCoreAsync(AccountRow row)
    {
        if (_running || _runAllActive || scheduleOnly || _managing || RunHost.Instance.IsBusy)
        {
            Notice("任务运行中，请等待结束后再删除账号。", InfoBarSeverity.Warning);
            return;
        }
        _managing = true;
        SetButtonsBusy(runningHandoff: false);
        try
        {
            var dlg = new GenshinMulti.App.Views.DeleteAccountDialog(row.Name, row.Uid, row.Snapshot, isStarRail: true)
            {
                XamlRoot = Shell.XamlRoot,
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

            var deleteSnapshot = dlg.DeleteSnapshot;
            using var gate = GameGate.Enter(GenshinMulti.App.App.ProjectRoot, true, out var gateError);
            if (gate == null || _running || _runAllActive || RunHost.Instance.IsBusy || RunHost.Instance.WaitCts != null)
            {
                Notice(gateError ?? "任务运行中，无法删除账号。", InfoBarSeverity.Warning);
                return;
            }

            var args = new List<string>
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Manage-Accounts.ps1"),
                "-Action", "Delete", "-TargetUid", row.Uid, "-Json"
            };
            if (deleteSnapshot) args.Add("-DeleteSnapshot");

            var (code, stdout, stderr) = await RunPwshCaptureExAsync(args.ToArray());
            if (code != 0)
            {
                var err = FirstNonEmptyLine(stderr, stdout);
                AppendLog($"[删除账号] 失败 uid={row.Uid} exit={code}：{err}");
                Notice("删除账号失败：" + err, InfoBarSeverity.Error);
                return;
            }

            var backupName = "";
            var snapDeleted = false;
            var snapWarn = "";
            var line = ExtractJsonLine(stdout);
            if (line is not null)
            {
                using var doc = JsonDocument.Parse(line);
                var el = doc.RootElement;
                var bp = GetStr(el, "backupPath", "BackupPath");
                if (!string.IsNullOrEmpty(bp)) backupName = Path.GetFileName(bp);
                snapDeleted = el.TryGetProperty("snapshotDeleted", out var sd) && sd.ValueKind == JsonValueKind.True;
                snapWarn = GetStr(el, "snapshotWarning", "SnapshotWarning");
            }

            if (_picks != null && _picks.Remove(row.Uid))
                SavePicksQuietly();

            if (string.Equals(UidBox.Text?.Trim(), row.Uid, StringComparison.Ordinal))
                UidBox.Text = "";

            var logMsg = $"已删除星铁账号 {NonEmpty(row.Name, row.Uid)} (UID {row.Uid})" +
                (snapDeleted ? $"，并删除凭证快照 {row.Snapshot}" : "（保留凭证快照）") +
                (string.IsNullOrEmpty(backupName) ? "" : $"，备份 {backupName}");
            AppendLog("[删除账号] " + logMsg);
            GenshinMulti.App.App.ReportEvent(new GenshinMulti.LogEvent("OK", logMsg));
            if (!string.IsNullOrEmpty(snapWarn))
            {
                AppendLog("[删除账号][WARN] " + snapWarn);
                GenshinMulti.App.App.ReportEvent(new GenshinMulti.LogEvent("WARN", snapWarn));
            }

            await LoadAccountsCoreAsync();
            Notice(string.IsNullOrEmpty(snapWarn) ? logMsg : $"{logMsg}；提示：{snapWarn}",
                string.IsNullOrEmpty(snapWarn) ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            AppendLog("[删除账号][异常] " + ex.Message);
            Notice("删除账号失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _managing = false;
            SetButtonsBusy(runningHandoff: false);
        }
    }

    private async void ToggleRailAccount_Click(object sender, RoutedEventArgs e)
    {
        var row = AccountsList?.SelectedItem as AccountRow ?? FindAccountByUid(UidBox.Text?.Trim());
        if (row is null)
        {
            Notice("请先在列表中点击选中要启用/禁用的星铁账号。", InfoBarSeverity.Warning);
            return;
        }
        await ToggleRailAccountCoreAsync(row);
    }

    private async void RowToggleEnabled_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRow row) return;
        SelectAccountRow(row);
        await ToggleRailAccountCoreAsync(row);
    }

    private async Task ToggleRailAccountCoreAsync(AccountRow row)
    {
        if (_running || _runAllActive || scheduleOnly || _managing || RunHost.Instance.IsBusy)
        {
            Notice("任务运行中，请等待结束后再修改账号状态。", InfoBarSeverity.Warning);
            return;
        }
        var targetEnabled = !row.Enabled;
        _managing = true;
        SetButtonsBusy(runningHandoff: false);
        try
        {
            using var gate = GameGate.Enter(GenshinMulti.App.App.ProjectRoot, true, out var gateError);
            if (gate == null || _running || _runAllActive || RunHost.Instance.IsBusy || RunHost.Instance.WaitCts != null)
            {
                Notice(gateError ?? "任务运行中，无法修改账号状态。", InfoBarSeverity.Warning);
                return;
            }

            var (code, stdout, stderr) = await RunPwshCaptureExAsync(new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Manage-Accounts.ps1"),
                "-Action", "SetEnabled", "-TargetUid", row.Uid,
                "-Enabled", targetEnabled ? "true" : "false", "-Json"
            });
            if (code != 0)
            {
                var err = FirstNonEmptyLine(stderr, stdout);
                AppendLog($"[启停账号] 失败 uid={row.Uid} exit={code}：{err}");
                Notice("更新账号状态失败：" + err, InfoBarSeverity.Error);
                return;
            }

            var backupName = "";
            var line = ExtractJsonLine(stdout);
            if (line is not null)
            {
                using var doc = JsonDocument.Parse(line);
                var bp = GetStr(doc.RootElement, "backupPath", "BackupPath");
                if (!string.IsNullOrEmpty(bp)) backupName = Path.GetFileName(bp);
            }

            if (!targetEnabled && _picks != null && _picks.Remove(row.Uid))
                SavePicksQuietly();

            var actionText = targetEnabled ? "启用" : "禁用";
            var msg = $"星铁账号 {NonEmpty(row.Name, row.Uid)} (UID {row.Uid}) 已{actionText}" +
                (string.IsNullOrEmpty(backupName) ? "" : $"，备份 {backupName}");
            AppendLog("[启停账号] " + msg);
            GenshinMulti.App.App.ReportEvent(new GenshinMulti.LogEvent("OK", msg));

            await LoadAccountsCoreAsync();
            var idx = FindAccountIndexByUid(row.Uid);
            if (idx >= 0) SelectAccountRow(_accounts[idx]);
            Notice(msg, InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            AppendLog("[启停账号][异常] " + ex.Message);
            Notice("更新账号状态失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _managing = false;
            SetButtonsBusy(runningHandoff: false);
        }
    }

    /// <summary>账号下拉选中：联动左表高亮 / UidBox / 实例状态文本 / 任务列表，并打一行 [实例] 日志。</summary>
    private void AccountBox_SelectionChanged(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressAccountEvents) return;
        var idx = AccountBox.SelectedIndex;
        if (idx < 0 || idx >= _accounts.Count) return;
        SelectAccountRow(_accounts[idx], logInstance: true);
    }

    /// <summary>手填 UID 同步选中账号（能匹配到已登记账号才同步；匹配不到保留手填值）。</summary>
    private void UidBox_TextChanged(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
    {
        if (_suppressAccountEvents) return;
        var idx = FindAccountIndexByUid(UidBox.Text?.Trim());
        if (idx >= 0 && idx != AccountBox.SelectedIndex)
        {
            AccountBox.SelectedIndex = idx; // 触发 SelectionChanged → 联动左表 + 实例文本 + 任务列表
            return;
        }
        if (idx < 0)
        {
            _suppressAccountEvents = true;
            try
            {
                AccountBox.SelectedIndex = -1;
                SnapshotBox.SelectedIndex = -1;
                if (AccountsList != null) AccountsList.SelectedItem = null;
            }
            finally { _suppressAccountEvents = false; }
            UpdateInstanceTextForCurrentUid();
        }
        ShowAccountTasks();
    }

    /// <summary>按当前 UidBox 刷新 InstanceText 与右侧选中账号标题（未匹配到账号时给出手填提示）。</summary>
    private void UpdateInstanceTextForCurrentUid()
    {
        var a = FindAccountByUid(UidBox.Text?.Trim());
        InstanceText.Text = a is not null
            ? BuildInstanceStatusText(a)
            : string.IsNullOrWhiteSpace(UidBox.Text)
                ? "小助手实例：—"
                : "小助手实例：—（手填 UID，未匹配到已登记账号）";
        UpdateSelectedAccountSummary(a);
    }

    private void UpdateSelectedAccountSummary(AccountRow? matched = null)
    {
        if (TxtSelectedRailAccount == null) return;
        var uidText = UidBox?.Text?.Trim() ?? "";
        var a = matched ?? FindAccountByUid(uidText);
        if (a != null)
        {
            var note = string.IsNullOrWhiteSpace(a.Note) ? "" : $" · {a.Note}";
            TxtSelectedRailAccount.Text = $"{NonEmpty(a.Name, "未命名")}{note}（{a.Uid}）";
        }
        else if (!string.IsNullOrWhiteSpace(uidText))
        {
            TxtSelectedRailAccount.Text = $"手填 UID：{uidText}";
        }
        else
        {
            TxtSelectedRailAccount.Text = "未选中（点击左侧账号行）";
        }
        if (TxtRailSelectionHint != null)
            TxtRailSelectionHint.Visibility = a == null && string.IsNullOrWhiteSpace(uidText)
                ? Visibility.Visible : Visibility.Collapsed;
        var canManageSel = !_running && !_runAllActive && !scheduleOnly && !_managing && a != null;
        if (DeleteRailAccount != null) DeleteRailAccount.IsEnabled = canManageSel;
        if (ToggleRailAccount != null)
        {
            ToggleRailAccount.IsEnabled = canManageSel;
            ToggleRailAccount.Content = a == null ? "启用/禁用" : (a.Enabled ? "禁用账号" : "启用账号");
        }
    }

    private int FindAccountIndexByUid(string? uid)
    {
        if (string.IsNullOrEmpty(uid)) return -1;
        for (var i = 0; i < _accounts.Count; i++)
            if (_accounts[i].Uid == uid) return i;
        return -1;
    }

    private AccountRow? FindAccountByUid(string? uid)
    {
        var idx = FindAccountIndexByUid(uid);
        return idx >= 0 ? _accounts[idx] : null;
    }

    /// <summary>账号清单「小助手实例」列文本：显示名 + 状态。</summary>
    private static string BuildM7aText(string binding, string dispName, string exe, string issue)
    {
        var name = NonEmpty(dispName, NonEmpty(exe, "实例"));
        return binding switch
        {
            "已绑定" => $"{name} · 已绑定",
            "全局默认" => $"{name} · 全局默认",
            "无效" => "无效：" + Truncate(issue, 24),
            "" => "—",
            _ => "未绑定",
        };
    }

    /// <summary>账号下拉显示文本：名称（UID）· 实例名（无实例显示「未绑定实例」）。</summary>
    private static string BuildAccountDisplayText(string uid, string name, string binding, string dispName)
    {
        var who = NonEmpty(name, "（未命名）");
        var inst = binding switch
        {
            "已绑定" => NonEmpty(dispName, "已绑定实例"),
            "全局默认" => ("全局默认 " + NonEmpty(dispName, "")).TrimEnd(),
            "无效" => "无效实例",
            _ => "未绑定实例",
        };
        return $"{who}（{uid}）· {inst}";
    }

    /// <summary>InstanceText 内容：实例名与状态（未绑定 / 全局默认 / 无效各有明确提示）。</summary>
    private static string BuildInstanceStatusText(AccountRow a) => a.M7aBinding switch
    {
        "已绑定" => $"小助手实例：{NonEmpty(a.M7aDisplayName, NonEmpty(a.M7aExe, "已绑定实例"))}",
        "全局默认" => $"未绑定实例 — 交棒将使用全局默认实例：{NonEmpty(a.M7aDisplayName, "（未命名）")}",
        "无效" => $"实例无效：{NonEmpty(a.M7aIssue, "（原因未知）")}",
        "" => "小助手实例：—（后端未返回实例字段）",
        _ => "未绑定实例 — 交棒前请先绑定",
    };

    /// <summary>日志用的实例描述（[实例] / 交棒触发行的「实例=」）。</summary>
    private static string DescribeInstanceForLog(AccountRow a) => a.M7aBinding switch
    {
        "已绑定" => NonEmpty(a.M7aDisplayName, NonEmpty(a.M7aExe, "已绑定实例")),
        "全局默认" => ("全局默认 " + NonEmpty(a.M7aDisplayName, NonEmpty(a.M7aExe, ""))).TrimEnd(),
        "无效" => "无效实例：" + NonEmpty(a.M7aIssue, "原因未知"),
        "" => "后端未返回实例字段",
        _ => "未绑定实例",
    };

    // ── 实例绑定 / 解绑 / 实例总览（全部走 core\Manage-Accounts.ps1；UI 不直接读写 accounts.json）──

    /// <summary>绑定实例到所选账号：文件夹选择器选安装根目录 → 找 m7a.exe → -Action BindInstance。</summary>
    private async void BindInstanceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _runAllActive) return;
        var uid = UidBox.Text?.Trim();
        if (string.IsNullOrEmpty(uid) || !Regex.IsMatch(uid, @"^\d+$"))
        {
            AppendLog("[绑定实例] 当前没有选中账号（目标 UID 不是纯数字）——请先在「账号」下拉选择账号，或在 UID 框输入已登记账号的 UID");
            return;
        }
        string? folder;
        try { folder = await PickInstallFolderAsync(); }
        catch (Exception ex)
        {
            AppendLog($"[绑定实例] 无法打开文件夹选择器（0x{ex.HResult:X8} {ex.Message}），未执行绑定");
            return;
        }
        if (string.IsNullOrEmpty(folder))
        {
            AppendLog("[绑定实例] 已取消选择目录，未执行绑定");
            return;
        }
        var nested = Path.Combine(folder, "March7thAssistant_full", "m7a.exe");
        var direct = Path.Combine(folder, "m7a.exe");
        string? exe = File.Exists(nested) ? nested : File.Exists(direct) ? direct : null;
        if (exe is null)
        {
            AppendLog($"[绑定实例] 所选目录里没有找到 m7a.exe：{folder}");
            AppendLog(@"[绑定实例] 期望结构：<所选目录>\March7thAssistant_full\m7a.exe 或 <所选目录>\m7a.exe；未执行绑定");
            return;
        }
        var displayName = new DirectoryInfo(folder).Name;
        AppendLog($"[绑定实例] 目标 uid={uid} m7a.exe={exe} 显示名={displayName}");
        using var gate = GameGate.Enter(GenshinMulti.App.App.ProjectRoot,true,out var gateError);
        if (gate == null) { FailText.Text = gateError; AppendLog(gateError); return; }
        _running = true;
        BusyRing.IsActive = true;
        SetButtonsBusy(runningHandoff: true);
        try
        {
            var code = await RunPwshAsync(new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Manage-Accounts.ps1"),
                "-Action", "BindInstance", "-TargetUid", uid,
                "-M7aExe", exe, "-M7aDisplayName", displayName, "-Json"
            }, "绑定实例");
            AppendLog($"[绑定实例] 结束 exit={code}" + (code == 0 ? "，刷新账号清单 / 实例状态 / 任务列表" : "（失败原因见上方输出）"));
            if (code == 0) await LoadAccountsAsync(); // 联动刷新实例状态文本与任务列表
        }
        catch (Exception ex)
        {
            AppendLog("[绑定实例] " + ex.Message);
        }
        finally
        {
            _running = false;
            BusyRing.IsActive = false;
            SetButtonsBusy(runningHandoff: false);
        }
    }

    /// <summary>解绑所选账号的实例：-Action UnbindInstance -TargetUid。</summary>
    private async void UnbindInstanceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _runAllActive) return;
        var uid = UidBox.Text?.Trim();
        if (string.IsNullOrEmpty(uid) || !Regex.IsMatch(uid, @"^\d+$"))
        {
            AppendLog("[解绑实例] 当前没有选中账号（目标 UID 不是纯数字）——请先在「账号」下拉选择账号");
            return;
        }
        AppendLog($"[解绑实例] 目标 uid={uid}");
        using var gate = GameGate.Enter(GenshinMulti.App.App.ProjectRoot,true,out var gateError);
        if (gate == null) { FailText.Text = gateError; AppendLog(gateError); return; }
        _running = true;
        BusyRing.IsActive = true;
        SetButtonsBusy(runningHandoff: true);
        try
        {
            var code = await RunPwshAsync(new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Manage-Accounts.ps1"),
                "-Action", "UnbindInstance", "-TargetUid", uid, "-Json"
            }, "解绑实例");
            AppendLog($"[解绑实例] 结束 exit={code}" + (code == 0 ? "，刷新账号清单 / 实例状态 / 任务列表" : "（失败原因见上方输出）"));
            if (code == 0) await LoadAccountsAsync();
        }
        catch (Exception ex)
        {
            AppendLog("[解绑实例] " + ex.Message);
        }
        finally
        {
            _running = false;
            BusyRing.IsActive = false;
            SetButtonsBusy(runningHandoff: false);
        }
    }

    /// <summary>实例总览：-Action ListInstances -Json，逐行输出每个实例的状态（不新增列表控件，日志输出即可）。</summary>
    private async void RefreshInstancesButton_Click(object sender, RoutedEventArgs e)
        => await LoadInstancesAsync();

    private async Task LoadInstancesAsync()
    {
        try
        {
            var (code, stdout, stderr) = await RunPwshCaptureExAsync(new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Manage-Accounts.ps1"), "-Action", "ListInstances", "-Json"
            });
            if (code != 0)
            {
                AppendLog($"[实例总览] 读取失败 exit={code}；原因：{FirstNonEmptyLine(stderr, stdout)}");
                return;
            }
            var line = ExtractJsonLine(stdout);
            if (line is null)
            {
                AppendLog("[实例总览] 无 JSON 输出");
                return;
            }
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            // 全局默认（契约：default 为 null 或 {exe,installDir,dataDir,displayName}）
            if (root.TryGetProperty("default", out var def) && def.ValueKind == JsonValueKind.Object)
                AppendLog($"[实例总览] 全局默认实例：{GetStr(def, "displayName", "DisplayName")}（{GetStr(def, "exe", "Exe")}）");
            else
                AppendLog("[实例总览] 全局默认实例：（未设置）");
            if (root.TryGetProperty("instances", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var n = 0;
                foreach (var it in arr.EnumerateArray())
                {
                    n++;
                    var uids = it.TryGetProperty("Uids", out var u) && u.ValueKind == JsonValueKind.Array
                        ? string.Join("、", u.EnumerateArray().Select(x => x.ToString()))
                        : "（无）";
                    var ok = it.TryGetProperty("StatusOk", out var okV) && okV.ValueKind == JsonValueKind.True;
                    AppendLog($"[实例总览] {n}. {GetStr(it, "DisplayName", "displayName")}（{GetStr(it, "Exe", "exe")}）" +
                              $"：绑定 UID={uids}；可连通={(ok ? "是" : "否")}" +
                              $"；first_run_completed={GetRaw(it, "FirstRunCompleted", "firstRunCompleted")}" +
                              $"；gui_running={GetRaw(it, "GuiRunning", "guiRunning")}" +
                              $"；active_run={GetRaw(it, "ActiveRun", "activeRun")}" +
                              $"；错误={GetStr(it, "Error", "error")}");
                }
                AppendLog($"[实例总览] 共 {n} 个实例");
            }
            else
            {
                AppendLog("[实例总览] 输出里没有 instances 数组");
            }
        }
        catch (Exception ex)
        {
            AppendLog("[实例总览] " + ex.Message);
        }
    }

    /// <summary>文件夹选择器选安装根目录（Windows App SDK；由用户点击触发，不抢焦点）。</summary>
    private async Task<string?> PickInstallFolderAsync()
    {
        var owner = GenshinMulti.App.App.ActiveWindow ?? throw new InvalidOperationException("主窗口不可用");
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(owner.AppWindow.Id);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    // ── m7a 任务列表（--list --json 动态取）/ 小助手空闲检查 ──────────────

    private sealed record Entry(string Id, string Name);
    private readonly Dictionary<string,List<Entry>> _catalogs = new();
    private readonly List<string> _taskIds = new();
    private int _generation;
    private bool _syncing = true;
    private string? _catalogUid;
    private string? GetSelectedTaskId() => TaskBox.SelectedIndex is int i && i >= 0 && i < _taskIds.Count ? _taskIds[i] : null;

    private void TaskBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var id = GetSelectedTaskId();
        HandoffButton.IsEnabled = !_running && !_runAllActive && id != null;
        if (id != null) { _singleChoice = id; AppendLog($"[任务选择] {id}"); }
    }

    private static void FillTasks(ComboBox box, List<string> ids, IEnumerable<Entry> entries, string? previous)
    {
        box.Items.Clear();
        ids.Clear();
        foreach (var item in entries.OrderBy(t => t.Id == "main" ? 0 : 1))
        {
            ids.Add(item.Id);
            box.Items.Add(item.Id == "main" ? "完整运行" : item.Name);
        }
        // 单项消失时要求重新选择，避免意外执行完整运行。
        box.SelectedIndex = ids.IndexOf(previous ?? "main");
    }

    private void ShowAccountTasks()
    {
        var uid = UidBox.Text.Trim();
        if (_catalogUid == uid && _taskIds.Count > 0) return;
        _catalogUid = uid;
        if (_catalogs.TryGetValue(uid, out var entries))
            FillTasks(TaskBox, _taskIds, entries, _singleChoice);
        else
        {
            TaskBox.Items.Clear();
            _taskIds.Clear();
            TaskBox.PlaceholderText = FindAccountIndexByUid(uid) < 0 ? "请先选择账号" :
                _syncing ? "正在同步任务…" : "同步失败，请刷新清单";
        }
        HandoffButton.IsEnabled = !_running && !_runAllActive && GetSelectedTaskId() != null;
    }

    private string? _singleChoice;

    private async Task<List<Entry>> ReadCatalogAsync(string uid)
    {
        var (code, stdout, stderr) = await RunPwshCaptureExAsync(new[] {
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(_root, "core", "Handoff.ps1"), "-ListTasks", "-TargetUid", uid });
        if (code != 0) throw new InvalidOperationException(FirstNonEmptyLine(stderr, stdout));
        using var doc = JsonDocument.Parse(ExtractJsonLine(stdout) ?? throw new InvalidDataException("任务清单为空"));
        var entries = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in doc.RootElement.GetProperty("tasks").EnumerateArray())
        {
            var id = t.GetProperty("id").GetString() ?? "";
            if (!Regex.IsMatch(id, @"^[a-zA-Z0-9_][a-zA-Z0-9_.-]*$") || !seen.Add(id)) continue;
            entries.Add(new Entry(id, NonEmpty(t.GetProperty("name").GetString() ?? "", id)));
        }
        if (entries.Count == 0) throw new InvalidDataException("没有可用任务");
        return entries;
    }

    // 串行查询绑定实例，列表刷新后忽略上一轮尚未返回的结果。
    private async Task SyncCatalogsAsync()
    {
        int version = 0;
        bool hasVersion = false;
        try
        {
            AccountRow[] rows = Array.Empty<AccountRow>();
            var ok = await UiDispatch.TryRunAsync(DispatcherQueue, "任务同步初始化", () =>
            {
                version = System.Threading.Interlocked.Increment(ref _generation);
                hasVersion = true;
                var currentUid = UidBox.Text.Trim();
                rows = _accounts.Where(a => !scheduleOnly || _picks?.Contains(a.Uid) == true)
                    .OrderByDescending(a => a.Uid == currentUid).ToArray();
                _syncing = true;
                RunAllTaskBox.IsEnabled = RunAllButton.IsEnabled = false;
                _catalogs.Clear();
                _catalogUid = null;
                ShowAccountTasks();
                UpdateBatchControls();
            });
            if (!ok)
            {
                _syncing = false;
                return;
            }
            int failed = 0;
            for (int i = 0; i < rows.Length; ++i)
            {
                var row = rows[i];
                var stale = false;
                ok = await UiDispatch.TryRunAsync(DispatcherQueue, "任务同步进度更新", () =>
                {
                    if (version != System.Threading.Volatile.Read(ref _generation)) { stale = true; return; }
                    BatchLabel.Text = $"同步单项任务  {i + 1} / {rows.Length}";
                });
                if (!ok)
                {
                    _syncing = false;
                    return;
                }
                if (stale) return;
                try
                {
                    var tasks = await ReadCatalogAsync(row.Uid);
                    stale = false;
                    ok = await UiDispatch.TryRunAsync(DispatcherQueue, "任务同步回填", () =>
                    {
                        if (version != System.Threading.Volatile.Read(ref _generation)) { stale = true; return; }
                        _catalogs[row.Uid] = tasks;
                        if (UidBox.Text.Trim() == row.Uid) ShowAccountTasks();
                    });
                    if (!ok)
                    {
                        _syncing = false;
                        return;
                    }
                    if (stale) return;
                }
                catch (Exception ex)
                {
                    if (version != System.Threading.Volatile.Read(ref _generation)) return;
                    failed++;
                    AppendLog($"[任务同步] {row.Name}：{ex.Message}");
                }
            }
            var finishStale = false;
            var commonCount = 0;
            ok = await UiDispatch.TryRunAsync(DispatcherQueue, "任务同步收尾", () =>
            {
                if (version != System.Threading.Volatile.Read(ref _generation)) { finishStale = true; return; }
                _syncing = false;
                ShowAccountTasks();
                RefreshBatchTasks();
                commonCount = _runAllTaskIds.Count;
            });
            if (!ok)
            {
                _syncing = false;
                return;
            }
            if (finishStale) return;
            AppendLog($"[任务同步] {rows.Length} 个账号，{failed} 个读取失败，所选账号共同任务 {commonCount} 项");
        }
        catch (Exception ex)
        {
            if (hasVersion && version == System.Threading.Volatile.Read(ref _generation))
                _syncing = false;
            AppendLog("[任务同步][异常] " + ex.Message);
        }
    }

    private bool _assistantIdle;
    private bool _assistantIdleChecked;

    private async Task RefreshAssistantIdleAsync()
    {
        try
        {
            var (code, stdout) = await RunPwshCaptureAsync(new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Handoff.ps1"), "-AssistantIdleCheck"
            });
            var line = stdout.Split('\n').Select(l => l.Trim())
                .LastOrDefault(l => l.StartsWith("{") && l.EndsWith("}"));
            _assistantIdle = false;
            if (line is not null)
            {
                using var doc = JsonDocument.Parse(line);
                _assistantIdle = doc.RootElement.GetProperty("idle").GetBoolean();
            }
            _assistantIdleChecked = true;
            UiDispatch.TryPost(DispatcherQueue, "刷新小助手空闲状态", () =>
            {
                UpdateIdlePill();
                if (!_running) SetButtonsBusy(runningHandoff: false);
            });
            AppendLog($"[小助手状态] 完全退出={_assistantIdle}（exit={code}）");
        }
        catch (Exception ex)
        {
            AppendLog("[小助手状态] " + ex.Message);
        }
    }

}
