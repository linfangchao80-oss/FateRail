using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace GenshinMulti.App.Views;

public sealed partial class AccountsPage
{
    // ── 账号管理：新增/编辑/删除/启用禁用/捕获凭证/账号顺序（对齐旧 WPF 6 个入口） ──
    // 旧版入口：MainWindow.xaml 的 BtnAddAccount / BtnEditAccount / BtnDeleteAccount /
    // BtnToggleAccount / BtnCaptureCred / BtnAccountOrder，实现在 MainWindow.xaml.cs
    // 1678 / 1712 / 1755 / 1804 / 1833 / 2361 行；落盘统一走 AccountMgmt
    // （BackupAccountsFile → SaveConfig），失败弹窗 + 写日志，成功刷新列表 + 写 App.Log。

    /// <summary>当前选中的账号行（未选中为 null）。</summary>
    private AccountRowVm? SelectedRow => AccountList?.SelectedItem as AccountRowVm;

    /// <summary>选中行变化：刷新账号管理按钮使能与选中提示。</summary>
    private void AccountList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => SetButtonsEnabled(BtnRefresh?.IsEnabled ?? false);

    private async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_config is null)
            {
                await ShowInfoAsync("提示", "配置未加载，请先刷新。");
                return;
            }

            var global = _config.Bettergi;
            var dlg = new AccountEditDialog(null, isNew: true, global?.Root ?? "",
                _config.Accounts.ToList())
            { XamlRoot = XamlRoot };
            App.ApplyDialogTheme(dlg);
            var ok = await dlg.ShowAsync();
            var acct = dlg.Result;
            if (ok != ContentDialogResult.Primary || acct is null) return;

            var root = App.ProjectRoot;
            var backup = await Task.Run(() => AccountMgmt.AddAccount(_accountService, root, _config, acct));
            if (acct.Enabled && _picks is not null)
            {
                _picks.Add(acct.Id);
                try { GenshinPickStore.SaveAtomic(root, _picks); } catch { /* 忽略勾选写入非致命异常 */ }
            }
            App.ReportEvent(new LogEvent("OK",
                $"已新增账号 {acct.Id} (UID {acct.Uid})，备份 {Path.GetFileName(backup)}"));
            await RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            App.CrashLog("新增账号", ex);
            App.ReportEvent(new LogEvent("FAIL", $"新增账号失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("保存失败", DescribeEx(ex));
        }
    }

    private async void EditNote_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button {DataContext:AccountRowVm row} || _executing || _refreshing || RunHost.Instance.IsBusy) return;
        try
        {
            var value=await NoteDialog.EditAsync(XamlRoot,row.Uid,row.Note);
            if(value==null || value==row.Note) return;
            using(var gate=GameGate.Enter(App.ProjectRoot,false,out var error))
            {
                if(gate==null || _executing || RunHost.Instance.IsBusy) { await ShowInfoAsync("暂时无法修改","请等待游戏任务结束再编辑备注。"); return; }
                AccountNotes.Save(App.ProjectRoot,false,row.Id,row.Uid,row.Note,value);
            }
            await RefreshAsync(force:true);
        }
        catch(Exception) { await ShowInfoAsync("备注保存失败","请刷新账号列表，检查清单是否被修改或目录是否可写。"); }
    }

    private async void EditAccount_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_config is null)
            {
                await ShowInfoAsync("提示", "配置未加载，请先刷新。");
                return;
            }
            var sel = SelectedRow;
            if (sel is null)
            {
                await ShowInfoAsync("提示", "请先在列表中选中一个账号。");
                return;
            }
            var acct = _config.Accounts.FirstOrDefault(a => a.Id == sel.Id);
            if (acct is null)
            {
                await ShowInfoAsync("错误", $"找不到账号 {sel.Id}。");
                return;
            }

            var global = _config.Bettergi;
            var dlg = new AccountEditDialog(acct, isNew: false, global?.Root ?? "",
                _config.Accounts.ToList())
            { XamlRoot = XamlRoot };
            App.ApplyDialogTheme(dlg);
            var ok = await dlg.ShowAsync();
            var edited = dlg.Result;
            if (ok != ContentDialogResult.Primary || edited is null) return;

            var root = App.ProjectRoot;
            if (_executing || _refreshing || RunHost.Instance.IsBusy || RunHost.Instance.WaitCts!=null)
                throw new InvalidOperationException("请在任务结束后编辑账号。");
            var old=acct.Id;
            string backup;
            using (var gate=GameGate.Enter(root,false,out var gateError))
            {
                if(gate==null) throw new InvalidOperationException(gateError);
                if(old==edited.Id)
                    backup=await Task.Run(()=>AccountMgmt.UpdateAccount(_accountService,root,_config,edited));
                else
                {
                    backup=await Task.Run(()=>AccountEditor.RenameGenshin(root,AppPaths.BaseDirectory,acct,edited));
                    try { GenshinPickStore.MigrateRenamedId(root, old, edited.Id); } catch { /* 忽略勾选迁移非致命异常 */ }
                    if (_picks is not null && _picks.Remove(old)) _picks.Add(edited.Id);
                    var cache=RunHost.Instance.LastResults;
                    lock(cache) if(cache.Remove(old,out var last)) cache[edited.Id]=last;
                    if(_lastResultsLocal.Remove(old,out var local)) _lastResultsLocal[edited.Id]=local;
                    App.ReportEvent(new LogEvent("OK","已同步账号代号、执行顺序、定时名单和历史记录。"));
                }
            }
            App.ReportEvent(new LogEvent("OK",
                $"已编辑账号 {acct.Id}，备份 {Path.GetFileName(backup)}"));
            await RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            App.CrashLog("编辑账号", ex);
            App.ReportEvent(new LogEvent("FAIL", $"编辑账号失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("保存失败", DescribeEx(ex));
        }
    }

    /// <summary>工具栏「删除」：作用于选中行（行为不变，未选中仍提示先选中）。</summary>
    private async void DeleteAccount_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_config is null)
            {
                await ShowInfoAsync("提示", "配置未加载，请先刷新。");
                return;
            }
            var sel = SelectedRow;
            if (sel is null)
            {
                await ShowInfoAsync("提示", "请先在列表中选中一个账号。");
                return;
            }
            var acct = _config.Accounts.FirstOrDefault(a => a.Id == sel.Id);
            if (acct is null) return;

            await DeleteAccountCoreAsync(acct);
        }
        catch (Exception ex)
        {
            App.CrashLog("删除账号", ex);
            App.ReportEvent(new LogEvent("FAIL", $"删除账号失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("删除失败", DescribeEx(ex));
        }
    }

    /// <summary>
    /// 删除账号统一流程（工具栏「删除」、行内「删除」按钮、右键菜单「删除」共用）：
    /// DeleteAccountDialog 确认（内容不变，「同时删除凭证快照文件」默认不勾）→
    /// AccountMgmt.DeleteAccount（自动备份 accounts.json → 可选删快照 → 从配置移除
    /// → 保存）→ RefreshAsync(force: true) 刷新列表 → 快照删除警告提示（不阻断）。
    /// </summary>
    private async Task DeleteAccountCoreAsync(AccountConfig acct)
    {
        try
        {
            // 任务运行中不允许删账号：原工具栏按钮执行期间本就禁用；行内按钮/右键菜单
            // 是新入口，补同一守卫（避免运行中从配置移除账号与后台任务互踩）。
            if (_executing || RunHost.Instance.IsBusy)
            {
                await ShowInfoAsync("提示", "任务运行中，不能删除账号。");
                return;
            }

            // 局部快照 + 空检查（调用方已各自检查过；这里再兜一次并满足可空分析）
            var cfg = _config;
            if (cfg is null)
            {
                await ShowInfoAsync("提示", "配置未加载，请先刷新。");
                return;
            }

            // 确认框（对齐旧 DeleteConfirmWindow）：「同时删除凭证快照文件」默认不勾
            var dlg = new DeleteAccountDialog(acct) { XamlRoot = XamlRoot };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

            var root = App.ProjectRoot;
            var deleteSnapshot = dlg.DeleteSnapshot;
            var result = await Task.Run(() =>
                AccountMgmt.DeleteAccount(_accountService, root, cfg, acct.Id, deleteSnapshot));
            if (_picks is not null && _picks.Remove(acct.Id))
            {
                try { GenshinPickStore.SaveAtomic(root, _picks); } catch { /* 忽略勾选清理非致命异常 */ }
            }

            App.ReportEvent(new LogEvent("OK",
                $"已删除账号 {acct.Id} (UID {acct.Uid})" +
                (result.SnapshotDeleted ? $"，并删除凭证快照 {acct.Snapshot}.lkcred" : "（保留凭证快照）") +
                $"，备份 {Path.GetFileName(result.BackupPath)}"));
            if (result.SnapshotWarning is not null)
                App.ReportEvent(new LogEvent("WARN", result.SnapshotWarning));

            await RefreshAsync(force: true);

            // 快照删除失败（或不存在）要提示但不阻断（账号已照常删除）
            if (result.SnapshotWarning is not null)
                await ShowInfoAsync("提示", result.SnapshotWarning);
        }
        catch (Exception ex)
        {
            App.CrashLog("删除账号", ex);
            App.ReportEvent(new LogEvent("FAIL", $"删除账号失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("删除失败", DescribeEx(ex));
        }
    }

    // ── 行内「删除」按钮 + 行右键菜单（编辑/删除/启用禁用）─────────────────────
    // 行内按钮的 DataContext 就是该行的 AccountRowVm（行模板绑定），取 Id 后到
    // _config.Accounts 按代号找 AccountConfig——行 VM 只带 Id/Uid/展示属性，
    // 这个做法与 EditAccount_Click 里既有解析方式一致。

    /// <summary>行内「删除」按钮：对被点击的那一行直接发起删除流程（不要求先选中）。</summary>
    private async void RowDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRowVm row) return;
        await DeleteRowSafeAsync(row);
    }

    /// <summary>对指定行发起删除：解析账号 → 进入共用删除流程（含确认框）。</summary>
    private async Task DeleteRowSafeAsync(AccountRowVm row)
    {
        try
        {
            if (_config is null)
            {
                await ShowInfoAsync("提示", "配置未加载，请先刷新。");
                return;
            }
            var acct = _config.Accounts.FirstOrDefault(a => a.Id == row.Id);
            if (acct is null)
            {
                await ShowInfoAsync("错误", $"找不到账号 {row.Id}。");
                return;
            }
            await DeleteAccountCoreAsync(acct);
        }
        catch (Exception ex)
        {
            App.CrashLog("删除账号", ex);
            App.ReportEvent(new LogEvent("FAIL", $"删除账号失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("删除失败", DescribeEx(ex));
        }
    }

    /// <summary>
    /// 行右键菜单（MenuFlyout，RightTapped 弹出）：编辑 / 删除 / 启用禁用。
    /// 右键时先选中该行，「编辑」「启用禁用」直接复用基于 SelectedRow 的现有处理
    /// 函数 EditAccount_Click / ToggleAccount_Click；「删除」走共用删除流程
    /// （DeleteAccountCoreAsync）。菜单在代码里按行构建：「启用禁用」文案要按该
    /// 账号当前 Enabled 显示「禁用账号」或「启用账号」（xaml 静态菜单做不到动态文案）。
    /// </summary>
    private void RowGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_config is null) return;
        if (sender is not FrameworkElement fe || fe.DataContext is not AccountRowVm row) return;

        // 右键先选中该行：EditAccount_Click / ToggleAccount_Click 均基于 SelectedRow
        AccountList.SelectedItem = row;

        var acct = _config.Accounts.FirstOrDefault(a => a.Id == row.Id);
        var flyout = new MenuFlyout();

        var miEdit = new MenuFlyoutItem { Text = "编辑" };
        miEdit.Click += RowMenuEdit_Click;
        flyout.Items.Add(miEdit);

        var miDelete = new MenuFlyoutItem { Text = "删除" };
        miDelete.Click += RowMenuDelete_Click;
        flyout.Items.Add(miDelete);

        var miToggle = new MenuFlyoutItem
        {
            Text = (acct?.Enabled ?? true) ? "禁用账号" : "启用账号",
        };
        miToggle.Click += RowMenuToggle_Click;
        flyout.Items.Add(miToggle);

        flyout.ShowAt(fe, e.GetPosition(fe));
    }

    /// <summary>右键菜单「编辑」：作用于右键的那行（RightTapped 已先选中）。</summary>
    private async void RowMenuEdit_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!await EnsureAccountEditableAsync()) return;
            EditAccount_Click(sender, e);
        }
        catch (Exception ex)
        {
            App.CrashLog("右键菜单编辑账号", ex);
        }
    }

    /// <summary>右键菜单「启用/禁用」：作用于右键的那行（RightTapped 已先选中）。</summary>
    private async void RowMenuToggle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!await EnsureAccountEditableAsync()) return;
            ToggleAccount_Click(sender, e);
        }
        catch (Exception ex)
        {
            App.CrashLog("右键菜单启用禁用账号", ex);
        }
    }

    /// <summary>右键菜单「删除」：走与行内按钮相同的删除流程（作用于右键的那行）。</summary>
    private async void RowMenuDelete_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row is null) return;
        await DeleteRowSafeAsync(row);
    }

    /// <summary>
    /// 账号修改类操作（编辑/删除/启用禁用）的入口守卫：配置未加载或任务运行中
    /// 拦截（工具栏按钮执行期间本就禁用；行内/右键新入口补同一规则）。
    /// </summary>
    private async Task<bool> EnsureAccountEditableAsync()
    {
        if (_config is null)
        {
            await ShowInfoAsync("提示", "配置未加载，请先刷新。");
            return false;
        }
        if (_executing || RunHost.Instance.IsBusy)
        {
            await ShowInfoAsync("提示", "任务运行中，不能修改账号。");
            return false;
        }
        return true;
    }

    private async void ToggleAccount_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_config is null)
            {
                await ShowInfoAsync("提示", "配置未加载，请先刷新。");
                return;
            }
            var sel = SelectedRow;
            if (sel is null)
            {
                await ShowInfoAsync("提示", "请先在列表中选中一个账号。");
                return;
            }

            var root = App.ProjectRoot;
            var (backup, enabled) = await Task.Run(() =>
                AccountMgmt.ToggleAccount(_accountService, root, _config, sel.Id));
            App.ReportEvent(new LogEvent("OK",
                $"账号 {sel.Id} 已{(enabled ? "启用" : "禁用")}，备份 {Path.GetFileName(backup)}"));
            await RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            App.CrashLog("启用禁用账号", ex);
            App.ReportEvent(new LogEvent("FAIL", $"启用/禁用失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("保存失败", DescribeEx(ex));
        }
    }

    private async void AccountOrder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_config is null)
            {
                await ShowInfoAsync("提示", "配置未加载，请先刷新。");
                return;
            }
            if (_executing || RunHost.Instance.IsBusy)
            {
                await ShowInfoAsync("提示", "任务运行中，不能修改顺序。");
                return;
            }

            var dlg = new AccountOrderDialog(_config.Accounts, _config.Policy) { XamlRoot = XamlRoot };
            App.ApplyDialogTheme(dlg);
            var ok = await dlg.ShowAsync();
            var ids = dlg.ResultIds;
            if (ok != ContentDialogResult.Primary || ids is null) return;

            var root = App.ProjectRoot;
            var useOrder = dlg.ResultUseOrder;
            var backup = await Task.Run(() =>
                AccountMgmt.SaveOrder(_accountService, root, _config, ids, useOrder));
            App.ReportEvent(new LogEvent("OK",
                (useOrder ? "已启用自定义账号顺序" : "已关闭自定义账号顺序") +
                $"（{ids.Count} 个账号：{string.Join(" → ", ids.Take(6))}{(ids.Count > 6 ? " → …" : "")}），" +
                $"备份 {Path.GetFileName(backup)}"));
            await RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            App.CrashLog("账号顺序", ex);
            App.ReportEvent(new LogEvent("FAIL", $"保存账号顺序失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("保存失败", DescribeEx(ex));
        }
    }

    // ── 捕获凭证：工具栏「捕获凭证」与行内「凭证」统一入口（对齐旧 BtnCaptureCred_Click） ──

    /// <summary>工具栏「捕获凭证」：作用于选中行。</summary>
    private async void CaptureCred_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var sel = SelectedRow;
            if (sel is null)
            {
                await ShowInfoAsync("提示", "请先在列表中选中一个账号。");
                return;
            }
            await CaptureCredentialGuardedAsync(sel.Id);
        }
        catch (Exception ex)
        {
            App.CrashLog("捕获凭证", ex);
            await ShowInfoAsync("捕获凭证失败", DescribeEx(ex));
        }
    }

    /// <summary>行内「凭证」按钮：作用于该行；与工具栏共用同一套流程（避免两套逻辑）。</summary>
    private async void RowCred_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not AccountRowVm row) return;
        try
        {
            await CaptureCredentialGuardedAsync(row.Status.Id);
        }
        catch (Exception ex)
        {
            App.CrashLog("捕获凭证", ex);
            await ShowInfoAsync("捕获凭证失败", DescribeEx(ex));
        }
    }

    /// <summary>捕获凭证入口守卫（互斥检查 + 账号解析），随后进入统一流程。</summary>
    internal bool CanPromptAfterExit => IsLoaded && !_executing && !_refreshing;
    internal async Task PromptAfterExitAsync(string? target)
    {
        if(_config is null || _config.Accounts.Count==0) return;
        var choices=_config.Accounts.ToList();
        var pick=new ComboBox { Header="刚才登录的原神账号", HorizontalAlignment=HorizontalAlignment.Stretch };
        foreach(var a in choices) pick.Items.Add($"{a.Id}  ·  UID {a.Uid}");
        pick.SelectedIndex=choices.FindIndex(a=>a.Uid==(target??SelectedRow?.Status.Uid));
        var form=new StackPanel { Spacing=12, MaxWidth=420 };
        form.Children.Add(new TextBlock { Text="检测到原神已退出。如果刚才已成功登录，请核对账号。确认后会校验 UID 并更新本机凭证快照。未登录请取消。",TextWrapping=TextWrapping.Wrap });
        form.Children.Add(pick);
        var dlg=new ContentDialog { XamlRoot=XamlRoot, Title="更新原神凭证？", Content=form,
            PrimaryButtonText="确认更新", CloseButtonText="取消", DefaultButton=ContentDialogButton.Close,
            IsPrimaryButtonEnabled=pick.SelectedIndex>=0 };
        App.ApplyDialogTheme(dlg);
        pick.SelectionChanged+=(_,_)=>dlg.IsPrimaryButtonEnabled=pick.SelectedIndex>=0;
        if(await dlg.ShowAsync()!=ContentDialogResult.Primary || pick.SelectedIndex<0) return;
        var chosen=choices[pick.SelectedIndex];
        using var gate=GameGate.Enter(App.ProjectRoot,false,out var reason);
        if(gate==null || !CanPromptAfterExit || RunHost.Instance.IsBusy)
        {
            await ShowInfoAsync("未更新",gate==null?reason:"已有任务运行，请稍后重试。");
            return;
        }
        var current=_accountService.LoadConfig(App.ProjectRoot).Accounts.FirstOrDefault(a=>
            a.Id==chosen.Id && a.Uid==chosen.Uid && a.Snapshot==chosen.Snapshot);
        if(current==null) { await ShowInfoAsync("未更新","账号配置已变更，请刷新后重试。"); return; }
        await RunCaptureFlowAsync(current,interactive:true,dryRun:false,countdownSeconds:0,confirmedAfterExit:true);
    }
    private async Task CaptureCredentialGuardedAsync(string accountId)
    {
        if (_executing || RunHost.Instance.IsBusy)
        {
            await ShowInfoAsync("提示", "已有任务在运行中。");
            return;
        }
        if (_config is null)
        {
            await ShowInfoAsync("提示", "配置未加载，请先刷新。");
            return;
        }
        var acct = _config.Accounts.FirstOrDefault(a => a.Id == accountId);
        if (acct is null) return;

        await RunCaptureFlowAsync(acct, interactive: true, dryRun: false);
    }

    /// <summary>
    /// 捕获凭证统一流程（旧 BtnCaptureCred_Click 四步 + 需求补充的显式引导确认）：
    /// 0 引导提示（请在游戏中手动登录该账号并正常退出保存登录记录，然后点继续）→
    /// 1 游戏运行检查 → 2 登录态 UID 校验 → 3 倒计时 → 4 PS 捕获
    /// （New-GenshinCredSnapshot）→ UID 校验 → 刷新列表 → 结果反馈。
    /// interactive=false（自测）：不开任何对话框、不动执行互斥标志；
    /// dryRun=true：只走到调用入口即返回（隔离环境绝不真捕获）。trace 逐行回传人读证据。
    /// </summary>
    private async Task<bool> RunCaptureFlowAsync(AccountConfig acct, bool interactive, bool dryRun,
        int countdownSeconds = 12, Action<string>? trace = null, bool confirmedAfterExit = false)
    {
        void Trace(string m)
        {
            trace?.Invoke(m);
            App.ReportEvent(new LogEvent("INFO", $"捕获凭证：{m}"));
        }

        var root = App.ProjectRoot;
        var credDir = Path.Combine(root, "out", "creds");

        if (interactive)
        {
            await RunOnUiAsync(() =>
            {
                _executing = true;
                SetButtonsEnabled(false);
            });
        }

        try
        {
            // 前置）快照名合法性校验（第 4 项）：存量手工配置可能带不合法快照名（中文等），
            // 不先拒绝会在 New-GenshinCredSnapshot 的 ValidatePattern('^[A-Za-z0-9_.-]+$')
            // 上炸成难诊断的参数绑定异常。只做前置拒绝 + 提示，不改任何存量配置/快照文件。
            if (!SnapshotNameRules.IsValid(acct.Snapshot))
            {
                var why = acct.Snapshot.Length == 0
                    ? "快照名为空"
                    : $"快照名「{acct.Snapshot}」不合法";
                Trace($"前置校验：{why}（内部快照名只允许{SnapshotNameRules.AllowedCharsHint}），拒绝捕获，不改存量配置");
                if (interactive)
                    await ShowInfoAsync("快照名不合法",
                        $"{why}：中文代号可保留作显示名，但内部快照名只允许{SnapshotNameRules.AllowedCharsHint}" +
                        "（例 account_100000001）。\n工具不会自动改名，请手动把 accounts.json 里该账号的 " +
                        "snapshot 改成合法名称后再捕获。");
                return false;
            }
            Trace($"前置校验：快照名「{acct.Snapshot}」合法（契约 lib/GenshinCred.psm1 ^[A-Za-z0-9_.-]+$）");

            // 0) 引导提示（需求要求的显式确认）
            Trace($"步骤 1/4 引导提示点已到达：请在游戏中手动登录账号 {acct.Id} 并正常退出（保存登录记录），然后点「继续」");
            var expectedUid=acct.Uid;
            var holdKey="G:"+(string.IsNullOrWhiteSpace(expectedUid)?acct.Id:expectedUid);
            if (!dryRun && string.IsNullOrWhiteSpace(expectedUid))
            {
                var known=await Task.Run(()=>new AccountService().LoadSnapshots(root));
                if(!known.TryGetValue(acct.Snapshot,out var old) || string.IsNullOrWhiteSpace(old.Uid))
                    throw new InvalidOperationException("原快照缺少 UID，请在账号管理中补录");
                expectedUid=old.Uid;
            }
            if (interactive && !confirmedAfterExit)
            {
                var go = await ConfirmAsync("捕获凭证",
                    $"请在游戏中手动登录账号 {acct.Id} (UID {acct.Uid}) 并正常退出游戏（保存登录记录），然后点「继续」。\n\n" +
                    "程序会校验当前登录态 UID，然后倒计时捕获凭证快照。");
                if (go != ContentDialogResult.Primary) return false;
            }

            // 1) 游戏在运行 → 引导先退出
            var running = await Task.Run(RunHost.IsGameRunning);
            Trace($"步骤 2/4 游戏运行检查：Running={running}");
            if (running)
            {
                if (interactive)
                    await ShowInfoAsync("游戏运行中",
                        "请先在游戏里登录目标账号，然后完全退出游戏，再点「捕获凭证」。");
                return false;
            }

            // 2) 校验当前登录态 UID == 账号 UID
            string? liveUid = null;
            try
            {
                RunHost.EnsureModules();
                liveUid = await Task.Run(() => _ps.Invoke<string>("Get-GenshinLiveUid"));
            }
            catch (Exception ex)
            {
                Trace($"步骤 3/4 读取当前登录态 UID 失败：{DescribeEx(ex)}");
                if (!dryRun)
                {
                    if (interactive)
                        await ShowInfoAsync("错误", $"读取当前登录态 UID 失败：{DescribeEx(ex)}");
                    return false;
                }
            }
            Trace($"步骤 3/4 当前登录态 UID={liveUid ?? "(空)"}，目标账号 UID={acct.Uid}");
            if (!dryRun && liveUid != expectedUid)
            {
                if (interactive)
                    await ShowInfoAsync("UID 不符",
                        $"当前登录态是 UID {liveUid}，与账号 {acct.Id} (UID {acct.Uid}) 不符，无法捕获。");
                return false;
            }

            // 3) 倒计时 → 捕获
            for (var i = countdownSeconds; i >= 1; i--)
            {
                var sec = i;
                if (interactive)
                    await RunOnUiAsync(() => TxtCurrentAccount.Text = $"捕获凭证 {acct.Id}：{sec} 秒后开始…");
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
            Trace($"步骤 4/4 倒计时 {countdownSeconds} 秒完成，进入捕获");
            if (interactive)
                await RunOnUiAsync(() => TxtCurrentAccount.Text = $"正在捕获凭证 {acct.Id}…");

            var existing = dryRun ? null : LoginHolds.Load(root).GetValueOrDefault(holdKey);
            var recovering = existing is {RestoredAt:null};
            var snapName = recovering ? "relogin_"+Guid.NewGuid().ToString("N") : acct.Snapshot;
            var escName = snapName.Replace("'", "''");
            var escDir = credDir.Replace("'", "''");
            var escUid = expectedUid.Replace("'", "''");
            var script =
                "$r = New-GenshinCredSnapshot -Name '" + escName + "' -Scope Identity -OutDir '" + escDir + "'" +
                " -ExpectedUid '" + escUid + "' -Force; " +
                "'{0}|{1}' -f [string]$r.Uid, [int]$r.ValueCount";

            if (dryRun)
            {
                Trace("已到达捕获调用入口（隔离自测未真捕获）：" +
                      $"New-GenshinCredSnapshot -Name '{snapName}' -Scope Identity -OutDir 'out\\creds' -ExpectedUid '{acct.Uid}' -Force");
                return true;
            }

            var raw = await Task.Run(() => _ps.Invoke<string>(script));
            var parts = (raw ?? "").Split('|');
            var capturedUid = parts.Length > 0 ? parts[0] : "";

            // 4) 校验返回 Uid 一致 → 刷新列表 → 成功弹框
            if (capturedUid != expectedUid)
            {
                Trace($"捕获返回 UID {capturedUid} 与账号 UID 不一致");
                if (interactive)
                    await ShowInfoAsync("捕获异常",
                        $"捕获返回 UID {capturedUid} 与账号 {acct.Id} (UID {acct.Uid}) 不一致，请检查。");
                return false;
            }

            if (recovering && !LoginHolds.Stage(root,holdKey,snapName,true))
                throw new InvalidOperationException("候选快照已保存，账号状态已变化，请刷新");
            if(recovering && existing?.Candidate is string oldName)
            {
                try { LoginHolds.ArchiveCandidate(credDir,oldName,acct.Snapshot); }
                catch(Exception){ Trace("旧候选快照归档失败，已保留"); }
            }
            if (interactive) await RefreshAsync(force: true);
            Trace($"捕获成功：快照 {snapName}");
            if (interactive)
                await ShowInfoAsync("捕获成功",
                    recovering ? "新凭证已单独保存，旧快照未覆盖。请到掉线账号页验证。" : $"账号 {acct.Id} (UID {acct.Uid}) 凭证捕获成功（快照 {snapName}）。");
            return true;
        }
        catch (Exception ex)
        {
            App.CrashLog("捕获凭证", ex);
            App.ReportEvent(new LogEvent("FAIL", $"捕获凭证失败：{DescribeEx(ex)}"));
            Trace($"捕获凭证失败：{DescribeEx(ex)}");
            if (interactive)
                await ShowInfoAsync("捕获凭证失败", DescribeEx(ex));
            return false;
        }
        finally
        {
            if (interactive)
            {
                await RunOnUiAsync(() =>
                {
                    TxtCurrentAccount.Text = "空闲";
                    _executing = false;
                    // 兜底复位：任何路径（含各前置检查的提前 return）都必须恢复按钮
                    if (!_refreshing && !RunHost.Instance.IsBusy) SetButtonsEnabled(true);
                });
            }
        }
    }

}
