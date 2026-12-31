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
    // ── 表格自适应（凭证列切换 / 行高紧凑）────────────────────────────
    // 矮窗口（<720 DIP，与 ShortState 的 MinWindowHeight=720 同一阈值同一口径：
    // Window.Bounds 的 DIP 高）或窄窗口（<1000 DIP 宽）时，把「凭证」列（第 2 列）
    // 宽度与 MinWidth 一起压成 0 并 Collapsed 内容，宽度让给代号/UID/操作等关键列；
    // 矮窗口同时把行容器 Padding 从 8,9,8,9 压到 8,6,8,6，约多挤出一行可视空间。
    // 不走 VisualState Setter 的原因：数据列在 DataTemplate 里，Setter 定位不到模板实例；
    // 统一走代码后，列头与数据列由同一个开关同步切换，不会出现两边不一致。
    private const double AgeColMinWidth = 52;   // 与 XAML 里「凭证」列 MinWidth 保持一致
    private bool _ageShown = true;
    private bool _rowsCompact;

    private void PageRoot_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTableLayout();

    private void AccountList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        => ApplyRowState(args.ItemContainer, _ageShown, _rowsCompact);

    private void UpdateTableLayout()
    {
        if (PageRoot is null || HdrGrid is null || AccountList is null) return;
        var win = App.ActiveWindow;
        if (win is null) return;
        // 尺寸口径必须与 AdaptiveTrigger 一致（ShortState 的 MinWindowHeight=720 按窗口外框算）。
        // Window.Bounds 会少算隐形边框（实测 1080×720 的窗口 Bounds 只有约 1064×704，
        // 720 整会被误判成矮窗口），所以用 AppWindow.Size（外框物理像素）换算回 DIP。
        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var w = win.AppWindow.Size.Width / scale;
        var h = win.AppWindow.Size.Height / scale;
        var showAge = w >= 1000 && h >= 720;
        var compact = h < 720;
        if (showAge == _ageShown && compact == _rowsCompact) return;

        _ageShown = showAge;
        _rowsCompact = compact;

        // 列头第 3 列（凭证，新增首列批跑勾选后由 2 后移到 3）：Width 与 MinWidth 必须一起压 0
        var col = HdrGrid.ColumnDefinitions[3];
        col.Width = showAge ? new GridLength(1.0, GridUnitType.Star) : new GridLength(0);
        col.MinWidth = showAge ? AgeColMinWidth : 0;
        HdrAge.Visibility = showAge ? Visibility.Visible : Visibility.Collapsed;

        // 已生成的行容器逐个套用；滚动新生成的走 ContainerContentChanging
        foreach (var item in AccountList.Items)
            if (AccountList.ContainerFromItem(item) is SelectorItem container)
                ApplyRowState(container, showAge, compact);
    }

    /// <summary>把表格状态套到一个行容器：行 Padding + 第 3 列（凭证）宽度与内容收起。</summary>
    private static void ApplyRowState(SelectorItem container, bool showAge, bool compact)
    {
        container.Padding = compact ? new Thickness(8, 6, 8, 6) : new Thickness(8, 9, 8, 9);
        if (container.ContentTemplateRoot is not Grid rowGrid || rowGrid.ColumnDefinitions.Count < 8) return;
        var col = rowGrid.ColumnDefinitions[3];
        col.Width = showAge ? new GridLength(1.0, GridUnitType.Star) : new GridLength(0);
        col.MinWidth = showAge ? AgeColMinWidth : 0;
        foreach (var child in rowGrid.Children)
            if (child is FrameworkElement fe && Grid.GetColumn(fe) == 3)
                fe.Visibility = showAge ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── 线程调度（WinUI3 无 SynchronizationContext，await 后常在线程池） ──
    // 2026-12-09 线程修复：实现已抽到共享的 UiDispatch（语义逐条一致：
    // HasThreadAccess 快路径、TryEnqueue、TaskCompletionSource、队列已关 SetException），
    // 本页保留同名薄封装，调用点与行为完全不变。

    /// <summary>把 UI 操作调度回 DispatcherQueue 并等待完成；已在 UI 线程则直接执行。</summary>
    private Task RunOnUiAsync(Action action)
        => UiDispatch.RunAsync(DispatcherQueue, action);

    /// <summary>带返回值的 UI 操作调度（对话框 ShowAsync 这类）。</summary>
    private Task<T> RunOnUiFuncAsync<T>(Func<Task<T>> func)
        => UiDispatch.RunFuncAsync(DispatcherQueue, func);

    /// <summary>异常描述：类型名 + Message（COMException 的 Message 可能为空，2026-12-09
    /// 「[FAIL] 全部执行失败：」空消息教训）；RPC_E_WRONG_THREAD 附可读提示，并提取
    /// StackTrace 最上层的 GenshinMulti.* 业务帧追加在尾部——下次一眼看出是哪个类漏了调度。</summary>
    private static string DescribeEx(Exception ex)
    {
        var text = $"{ex.GetType().Name}: {ex.Message}";
        if (ex is System.Runtime.InteropServices.COMException com && (uint)com.HResult == 0x8001010E)
            text += "（RPC_E_WRONG_THREAD：在非 UI 线程触发了界面绑定更新，仍有线程调度遗漏点）";
        if (TopOwnFrame(ex) is { } frame)
            text += $" @ {frame}";
        return text;
    }

    /// <summary>
    /// 从异常（含 InnerException 链）的 StackTrace 里取**最上层**的 GenshinMulti.* 业务帧
    /// （跳过 ABI/WinRT 编组帧与系统帧），如
    /// GenshinMulti.App.Views.AccountsPage.AccountRowVm.OnPropertyChanged。
    /// </summary>
    private static string? TopOwnFrame(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            var st = cur.StackTrace;
            if (string.IsNullOrEmpty(st)) continue;
            foreach (var raw in st.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("at ", StringComparison.Ordinal)) continue;
                var frame = line[3..];
                var paren = frame.IndexOf('(');
                if (paren > 0) frame = frame[..paren].TrimEnd();
                if (frame.StartsWith("GenshinMulti.", StringComparison.Ordinal) &&
                    !frame.Contains("ABI.", StringComparison.Ordinal))
                    return frame;
            }
        }
        return null;
    }

    // ── ContentDialog 小工具（必须设 XamlRoot，否则崩；必须在 UI 线程） ──

    private Task<ContentDialogResult> ShowInfoAsync(string title, string content)
        => RunOnUiFuncAsync(() => ShowInfoCoreAsync(title, content));

    private async Task<ContentDialogResult> ShowInfoCoreAsync(string title, string content)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = content,
            CloseButtonText = "确定",
        };
        App.ApplyDialogTheme(dlg);
        SelfTestAutoClose(dlg, title);
        return await dlg.ShowAsync();
    }

    private Task<ContentDialogResult> ConfirmAsync(string title, string content)
        => RunOnUiFuncAsync(() => ConfirmCoreAsync(title, content));

    private async Task<ContentDialogResult> ConfirmCoreAsync(string title, string content)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = "继续",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,   // 默认按钮=否
        };
        App.ApplyDialogTheme(dlg);
        SelfTestAutoClose(dlg, title);
        var result = await dlg.ShowAsync();
        // ui-selftest 自测模式强制按「取消」处理（双重保险：即使自动关闭失灵，
        // 也绝不让确认框返回「继续」进入真实执行——自测绝不能启动游戏/自动化）。
        return App.HasArg("--ui-selftest") ? ContentDialogResult.None : result;
    }

    /// <summary>ui-selftest 自测：对话框弹出后 2 秒自动关闭（无人值守，不能卡在弹框上）。</summary>
    private void SelfTestAutoClose(ContentDialog dlg, string title)
    {
        if (!App.HasArg("--ui-selftest")) return;
        App.ReportEvent(new LogEvent("STEP", $"[ui-selftest] 对话框已弹出「{title}」，2 秒后自动关闭"));
        _ = HideAfterDelayAsync();
        async Task HideAfterDelayAsync()
        {
            await Task.Delay(2000);
            try { dlg.Hide(); }
            catch (Exception ex) { App.CrashLog("ui-selftest/关闭对话框", ex); }
        }
    }

    /// <summary>
    /// 账号行 VM：包装 core 的 AccountStatus（INPC 驱动），把 hex 字符串的 StatusBrush /
    /// LastLoginBrush 与「上次结果」在**代码侧**预计算成 Brush。
    /// （XAML 里不能实例化本工程的 IValueConverter：XamlCompiler pass2 拿不到 LocalAssembly 会 WMC9999，
    /// 2026-12-09 实测；骨架的「行 VM 预计算 Brush」是可用路径。）
    /// </summary>
    private sealed class AccountRowVm : INotifyPropertyChanged
    {
        private readonly AccountStatus _status;

        // 2026-12-09 P0 崩溃修复（0x8001010E / RPC_E_WRONG_THREAD）：core 的
        // DailyRunner.RunAllAsync / RunHost 在**后台线程**改 AccountStatus（IsRunning 等），
        // PropertyChanged 就在后台线程触发；本 VM 转发给自己的 PropertyChanged 后被
        // WinUI3 XAML 绑定（原生订阅者）接收——后台线程触发绑定更新 = 跨线程访问 UI，
        // PropertyChangedEventArgs 编组（CreateInstance）抛 COMException（用户 36 分钟
        // 批量收尾崩溃的现场栈）。修复点在 UI 层：转发统一调度回 UI 线程，core 保持 UI 无关。
        private readonly DispatcherQueue? _uiQueue;

        public AccountRowVm(AccountStatus status, DispatcherQueue? uiQueue = null)
        {
            _status = status;
            _uiQueue = uiQueue;
            _status.PropertyChanged += (_, e) => ForwardToUi(e.PropertyName ?? "");
        }

        /// <summary>
        /// 转发底层状态变化：UI 线程上直接发（行为与旧版一致）；
        /// 后台线程经 DispatcherQueue 投递回 UI 线程后再发（队列已关则丢弃，不二次抛）。
        /// </summary>
        private void ForwardToUi(string? name)
        {
            if (_uiQueue is null || _uiQueue.HasThreadAccess)
            {
                RaiseAll(name);
                return;
            }
            _uiQueue.TryEnqueue(() => RaiseAll(name));
        }

        /// <summary>与旧转发语义逐条一致：变更名 + 6 个派生展示属性各发一次。</summary>
        private void RaiseAll(string? name)
        {
            OnPropertyChanged(name ?? "");
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusBrush));
            OnPropertyChanged(nameof(LastLoginBrush));
            OnPropertyChanged(nameof(ResultBrush));
            OnPropertyChanged(nameof(LastResultText));
        }

        private bool _isPicked;
        public bool IsPicked
        {
            get => _isPicked;
            set { if (_isPicked != value) { _isPicked = value; OnPropertyChanged(nameof(IsPicked)); } }
        }

        private bool _canPick = true;
        public bool CanPick
        {
            get => _canPick;
            set { if (_canPick != value) { _canPick = value; OnPropertyChanged(nameof(CanPick)); } }
        }

        public bool Enabled { get; init; } = true;
        public string PickTooltip => Enabled ? "勾选以加入批量执行" : "该账号已禁用，无法加入批量执行";

        public AccountStatus Status => _status;
        public string Note {get;init;}="";
        public string NoteLabel => string.IsNullOrWhiteSpace(Note) ? "＋ 添加备注" : Note;
        public string NoteHint => string.IsNullOrWhiteSpace(Note) ? "添加备注" : "编辑备注 · "+Note;
        public string Id => _status.Id;
        public string Uid => _status.Uid;
        public string AgeHoursText => _status.AgeHoursText;
        public string ExpiredText => _status.ExpiredText;

        /// <summary>
        /// 「状态」列显示文案：core 的 ExpiredText（正常 / 接近过期 / 已过期 / 快照缺失）压缩成 2 至 3 字，
        /// 72px 列宽（圆点 7 + 间距 5 后剩 60px）下 12px 字号完整显示不出省略号；
        /// 着色仍由 <see cref="StatusBrush"/> 按原始 ExpiredText 计算（绿/黄/红），映射互不影响。
        /// </summary>
        public string StatusText => _status.ExpiredText switch
        {
            "快照缺失" => "缺快照",
            "接近过期" or "凭证偏旧" => "偏旧",
            "已过期" => "已过期",
            "正常" => "正常",
            null or "" => "—",
            var other => other,
        };
        public string LastLoginText => _status.LastLoginText;
        public string LastResult => _status.LastResult;

        /// <summary>
        /// 「上次结果」列显示文案：结果码（success/partial/failed/…）翻成 2 字中文，
        /// 保证 60px 列宽 + 圆点之后放得下；空 = 还没跑过显示「—」。
        /// 着色仍由 <see cref="ResultBrush"/> 按原始结果码计算，互不影响。
        /// </summary>
        public string LastResultText => _status.LastResult?.Trim().ToLowerInvariant() switch
        {
            null or "" => "—",
            "success" => "成功",
            "partial" => "部分",
            "failed" => "失败",
            "cancelled" => "取消",
            "skipped" => "跳过",
            _ => "未知",
        };
        public string StatusDisplay => _status.StatusDisplay;
        public bool CanRun => _status.CanRun;

        public SolidColorBrush StatusBrush => HexToBrushConverter.FromHex(_status.StatusBrush);
        public SolidColorBrush LastLoginBrush => HexToBrushConverter.FromHex(_status.LastLoginBrush);
        public SolidColorBrush ResultBrush => ResultToBrushConverter.FromResult(_status.LastResult);

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string name)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
