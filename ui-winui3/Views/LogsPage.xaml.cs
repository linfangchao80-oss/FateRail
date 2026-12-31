using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using GenshinMulti.App.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

using Microsoft.Windows.Storage.Pickers;
using Windows.UI.Text;

namespace GenshinMulti.App.Views;

/// <summary>
/// 日志页：真实日志（App.Log.History 回放 + Subscribe 实时追加）+ 级别着色
/// （INFO 灰 / WARN 黄 / FAIL·ERROR 红 / OK 绿 / STEP 蓝加粗 / BGI 紫）+
/// 自动滚动（用户上滚暂停、回底恢复）+ 关键字/级别过滤 + 复制全部 + 导出文件 + 5000 行限流。
/// </summary>
public sealed partial class LogsPage : Page
{
    private const int MaxRows = 5000;

    /// <summary>全量（保留的最新 MaxRows 条；过滤器变化按它重建视图）。</summary>
    private readonly List<LogRowVm> _allRows = new();

    /// <summary>当前过滤条件下的视图。</summary>
    private readonly ObservableCollection<LogRowVm> _rows = new();

    private IDisposable? _subscription;
    private ScrollViewer? _scrollViewer;
    private bool _autoScroll = true;
    private int _omitted;
    private bool _loaded;
    private bool _ready;

    public LogsPage()
    {
        App.ReportEvent(new LogEvent("STEP", "LogsPage ctor 开始"));
        this.InitializeComponent();
        App.ReportEvent(new LogEvent("STEP", "LogsPage InitializeComponent 完成"));
        LogList.ItemsSource = _rows;
        LogList.Loaded += (_, _) =>
        {
            _loaded = true;
            AttachScrollWatcher();
            ScrollToBottom();
            App.ReportEvent(new LogEvent("STEP", "LogsPage Loaded 完成"));
        };
        _ready = true;
        App.ReportEvent(new LogEvent("STEP", "LogsPage ctor 结束"));
    }

    // ── 生命周期：回放 + 订阅 ───────────────────────────────────────

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        // 先取快照再订阅再回放：不会重复、只可能漏掉两步之间的一条（窗口极小）
        var history = App.Log.History;
        App.ReportEvent(new LogEvent("STEP", $"LogsPage OnNavigatedTo：历史 {history.Count} 条"));
        _subscription = App.Log.Subscribe(DispatcherQueue, AppendEvent);
        foreach (var evt in history)
            AppendEvent(evt);
        App.ReportEvent(new LogEvent("STEP", "LogsPage 回放完成"));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _subscription?.Dispose();
        _subscription = null;
    }

    private void AppendEvent(LogEvent e)
        => AddRow(e.Time.ToString("HH:mm:ss"), e.Level, e.Message);

    // ── 行管理 + 限流 ───────────────────────────────────────────────

    private void AddRow(string time, string level, string message)
    {
        // 线程护栏：WinUI3 无 SynchronizationContext，await 后续体可能落线程池，
        // 行管理（_rows/_allRows）与控件更新（ScrollIntoView/UpdateCount）必须在 UI 线程——
        // 0x8001010E / RPC_E_WRONG_THREAD 教训。已在 UI 线程则保持原同步语义。
        if (!DispatcherQueue.HasThreadAccess)
        {
            UiDispatch.Post(DispatcherQueue, () => AddRow(time, level, message));
            return;
        }

        var row = new LogRowVm
        {
            Time = time,
            Level = level,
            Message = message,
            LevelBrush = BrushFor(level),
            Weight = level.Equals("STEP", StringComparison.OrdinalIgnoreCase)
                ? FontWeights.SemiBold
                : FontWeights.Normal,
        };

        _allRows.Add(row);
        if (_allRows.Count > MaxRows)
        {
            var remove = _allRows.Count - MaxRows;
            _allRows.RemoveRange(0, remove);   // 裁掉最旧的
            _omitted += remove;
        }

        if (Matches(row))
        {
            _rows.Add(row);
            // ScrollIntoView 只在 Loaded 之后调用：未加载就滚会崩 XAML（2026-12-09 E_POINTER 实测）
            if (_loaded && _autoScroll && _rows.Count > 0)
                LogList.ScrollIntoView(_rows[^1]);
        }
        UpdateCount();
    }

    private void UpdateCount()
    {
        // 线程护栏（同 AddRow）：计数 TextBlock 只能在 UI 线程改；
        // 队列已关时 UiDispatch.Post 返回 false、不抛（页面销毁窗口期安全）。
        if (!DispatcherQueue.HasThreadAccess)
        {
            UiDispatch.Post(DispatcherQueue, UpdateCount);
            return;
        }

        // XAML 解析期（InitializeComponent 里 SelectedIndex 触发 SelectionChanged）控件可能还没创建：
        // 一律空安全（2026-12-09 NRE 崩溃教训，事件在解析期触发时 TxtHint 尚未赋值）。
        if (TxtLogCount is null || TxtHint is null) return;
        TxtLogCount.Text = $"{_rows.Count} 条";
        TxtHint.Text = _omitted > 0 ? $"已省略 {_omitted} 条（超出 {MaxRows} 行上限）" : "";
    }

    /// <summary>级别着色：INFO 灰 / WARN 黄 / FAIL·ERROR 红 / OK 绿 / STEP 蓝 / BGI 紫。</summary>
    private static SolidColorBrush BrushFor(string level)
    {
        var key = level.ToUpperInvariant() switch
        {
            "WARN" => "WarnBrush",
            "FAIL" or "ERROR" => "DangerBrush",
            "OK" => "SuccessBrush",
            "STEP" => "InfoBrush",
            "BGI" => "StepBrush",
            _ => "TextSecondaryBrush",
        };
        return Application.Current.Resources[key] as SolidColorBrush
            ?? new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    // ── 过滤 ───────────────────────────────────────────────────────

    private void FilterText_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;   // XAML 解析期触发，忽略
        RebuildView();
    }

    private void FilterLevel_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;   // XAML 解析期触发，忽略
        RebuildView();
    }

    private string CurrentKeyword => (TxtFilter.Text ?? "").Trim();

    private string CurrentLevel
        => (CmbLevel.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    private bool Matches(LogRowVm row)
    {
        var level = CurrentLevel;
        if (level.Length > 0)
        {
            // FAIL 过滤同时收 ERROR
            var ok = level.Equals("FAIL", StringComparison.OrdinalIgnoreCase)
                ? row.Level.Equals("FAIL", StringComparison.OrdinalIgnoreCase) ||
                  row.Level.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
                : row.Level.Equals(level, StringComparison.OrdinalIgnoreCase);
            if (!ok) return false;
        }

        var kw = CurrentKeyword;
        if (kw.Length == 0) return true;
        return row.Message.Contains(kw, StringComparison.OrdinalIgnoreCase)
            || row.Level.Contains(kw, StringComparison.OrdinalIgnoreCase)
            || row.Time.Contains(kw, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>过滤器变化：按过滤条件从「内部全量列表」重建视图。</summary>
    private void RebuildView()
    {
        _rows.Clear();
        foreach (var r in _allRows)
        {
            if (Matches(r)) _rows.Add(r);
        }
        UpdateCount();
        _autoScroll = true;
        ScrollToBottom();
    }

    // ── 自动滚动 / 用户上滚暂停 ─────────────────────────────────────

    private void AttachScrollWatcher()
    {
        if (_scrollViewer is not null) return;
        _scrollViewer = FindScrollViewer(LogList);
        if (_scrollViewer is null) return;

        _scrollViewer.ViewChanged += (_, _) =>
        {
            // 距底部约 40px 以内视为“贴底”，恢复自动滚动；上滚则暂停
            _autoScroll = _scrollViewer.VerticalOffset >= _scrollViewer.ScrollableHeight - 40;
        };
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            var found = FindScrollViewer(child);
            if (found is not null) return found;
        }
        return null;
    }

    private void ScrollToBottom()
    {
        if (_rows.Count > 0) LogList.ScrollIntoView(_rows[^1]);
    }

    // ── 工具栏：清空 / 复制全部 / 导出 ────────────────────────────────

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        // 只清视图（内存），不清日志文件
        _rows.Clear();
        _allRows.Clear();
        _omitted = 0;
        UpdateCount();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = BuildText(_rows);
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            AddRow(DateTime.Now.ToString("HH:mm:ss"), "INFO", $"已复制 {_rows.Count} 条日志到剪贴板");
        }
        catch (Exception ex)
        {
            App.CrashLog("日志复制", ex);
            AddRow(DateTime.Now.ToString("HH:mm:ss"), "WARN", $"复制失败：{ex.Message}");
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = App.ActiveWindow;
            if (window is null)
            {
                AddRow(DateTime.Now.ToString("HH:mm:ss"), "WARN", "导出失败：主窗口不可用");
                return;
            }

            var picker = new FileSavePicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"genshin-multi-log-{DateTime.Now:yyyyMMdd-HHmmss}",
            };
            picker.FileTypeChoices.Add("文本文件", new List<string> { ".txt" });

            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            // await 后续体落线程池（WinUI3 无 SynchronizationContext）：
            // 读 _rows 视图必须回 UI 线程（RunFuncAsync），避免与订阅线程的追加竞争
            var text = await UiDispatch.RunFuncAsync(DispatcherQueue, () => Task.FromResult(BuildText(_rows)));
            await System.IO.File.WriteAllTextAsync(file.Path, text);
            UiDispatch.TryPost(DispatcherQueue, "日志导出成功提示",
                () => AddRow(DateTime.Now.ToString("HH:mm:ss"), "OK",
                    $"已导出 {_rows.Count} 条日志到 {file.Path}"));
        }
        catch (Exception ex)
        {
            App.CrashLog("日志导出", ex);
            UiDispatch.TryPost(DispatcherQueue, "日志导出失败提示",
                () => AddRow(DateTime.Now.ToString("HH:mm:ss"), "WARN", $"导出失败：{ex.Message}"));
        }
    }

    private static string BuildText(IEnumerable<LogRowVm> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows)
            sb.AppendLine($"[{r.Time}] [{r.Level}] {r.Message}");
        return sb.ToString();
    }

    /// <summary>日志行 VM（着色/加粗在构造时定好，避免 XAML 里写转换器）。</summary>
    private sealed class LogRowVm
    {
        public string Time { get; init; } = "";
        public string Level { get; init; } = "";
        public string Message { get; init; } = "";
        public SolidColorBrush LevelBrush { get; init; } = new(Microsoft.UI.Colors.Gray);
        public FontWeight Weight { get; init; }
    }
}
