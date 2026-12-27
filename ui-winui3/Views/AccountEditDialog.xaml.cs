using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GenshinMulti.App.Views;

/// <summary>
/// 新增/编辑账号对话框（ContentDialog 子类）。字段与行为对齐旧 WPF AccountEditWindow：
/// 代号（必填，编辑时同步关联记录）、UID（必填、纯数字）、快照名（新增留空自动生成：
/// 「代号_UID」合法时保持旧默认、否则 account_UID；手填/默认值都过合法性与跨账号唯一性校验；
/// 编辑时只读、原样回写不静默改名）、备注、启用、跑 BetterGI、BGI 副本路径（可选，留空用全局）、
/// 一条龙配置（AutoSuggestBox 下拉建议来自 AccountService.ListOneDragonNames，可手填，
/// 「校验」按钮调 ValidateOneDragon 显示结果）。校验失败不关对话框（PrimaryButtonClick.Cancel + 红字）。
/// </summary>
public sealed partial class AccountEditDialog : ContentDialog
{
    private readonly AccountService _accountService = new();
    private readonly bool _isNew;
    private readonly AccountConfig? _original;
    private readonly string _globalBgiRoot;
    private readonly IReadOnlyList<AccountConfig> _existingAccounts;
    private readonly string _originalSnapshot;
    private List<string> _oneDragonNames = new();

    /// <summary>保存成功后的账号配置（取消或校验失败为 null）。</summary>
    public AccountConfig? Result { get; private set; }

    public AccountEditDialog(AccountConfig? acct, bool isNew, string globalBgiRoot, IReadOnlyList<AccountConfig> existingAccounts)
    {
        this.InitializeComponent();
        _isNew = isNew;
        _original=acct;
        _globalBgiRoot = globalBgiRoot ?? "";
        _existingAccounts = existingAccounts ?? Array.Empty<AccountConfig>();
        _originalSnapshot = acct?.Snapshot ?? "";

        Title = isNew ? "新增账号" : "编辑账号";

        if (acct is not null)
        {
            TxtId.Text = acct.Id;
            TxtUid.Text = acct.Uid;
            TxtSnapshot.Text = acct.Snapshot;
            TxtNote.Text = acct.Note;
            ChkEnabled.IsChecked = acct.Enabled;
            ChkRunBetterGi.IsChecked = acct.RunBetterGi;
            TxtBgiRoot.Text = acct.Bettergi?.Root ?? "";
            CboOneDragon.Text = acct.Bettergi?.OneDragon ?? "";

            // 代号可改，快照继续使用原文件。
            // 编辑模式保守行为：快照名原样回写，不静默把已有（含留空/中文）快照重命名；
            // 存量不合法值只提示，不阻断无关字段编辑，捕获前另有前置校验拒跑。
            TxtId.IsEnabled = true;
            TxtSnapshot.IsEnabled = false;
            TxtHint.Text = "改代号会同步定时名单、执行顺序和运行记录。请保持 UID 不变，原凭证文件会继续使用。" +
                           "BGI 副本路径与一条龙名留空表示使用全局配置。";
            if (!SnapshotNameRules.IsValid(acct.Snapshot))
                TxtHint.Text += $"注意：当前快照名「{acct.Snapshot}」不合法（只允许{SnapshotNameRules.AllowedCharsHint}），" +
                                "捕获凭证会被前置拒绝；工具不会自动改名，如需修复请手动编辑 accounts.json。";
        }
        else
        {
            ChkEnabled.IsChecked = true;
            ChkRunBetterGi.IsChecked = true;
        }

        LoadOneDragonSuggestions();
    }

    // ── BGI 副本路径：浏览（Windows App SDK，选 BetterGI.exe 取其目录） ──

    private async void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = App.ActiveWindow;
            if (window is null)
            {
                Fail("拿不到主窗口句柄，请手动填写 BGI 副本路径。");
                return;
            }

            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id);
            picker.FileTypeFilter.Add(".exe");
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var dir = System.IO.Path.GetDirectoryName(file.Path);
            if (!string.IsNullOrEmpty(dir))
            {
                TxtBgiRoot.Text = dir;
                ClearError();
                LoadOneDragonSuggestions();
            }
        }
        catch (Exception ex)
        {
            Fail($"无法打开文件选择器（0x{ex.HResult:X8} {ex.Message}），请手动填写 BGI 副本路径。");
        }
    }

    // ── 一条龙配置：下拉建议 + 校验 ─────────────────────────────────────

    /// <summary>有效 BGI 副本根：账号级留空时用全局。</summary>
    private string EffectiveBgiRoot()
    {
        var root = TxtBgiRoot.Text?.Trim() ?? "";
        return root.Length > 0 ? root : _globalBgiRoot;
    }

    private void LoadOneDragonSuggestions()
    {
        try
        {
            var root = EffectiveBgiRoot();
            _oneDragonNames = root.Length > 0 ? _accountService.ListOneDragonNames(root) : new List<string>();
        }
        catch
        {
            _oneDragonNames = new List<string>();
        }
        CboOneDragon.ItemsSource = _oneDragonNames;
    }

    private void CboOneDragon_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        var text = sender.Text ?? "";
        sender.ItemsSource = _oneDragonNames
            .Where(n => n.Contains(text, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void CboOneDragon_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
        => sender.Text = args.SelectedItem as string ?? sender.Text;

    private void BtnValidate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            LoadOneDragonSuggestions();
            var root = EffectiveBgiRoot();
            var name = CboOneDragon.Text?.Trim() ?? "";
            if (root.Length == 0 || name.Length == 0)
            {
                TxtHint.Text = "请先填写（或浏览）BGI 副本路径并填一条龙配置名。";
                return;
            }

            var (ok, reason) = _accountService.ValidateOneDragon(root, name);
            TxtHint.Text = ok
                ? $"✓ 一条龙「{name}」前置检查通过（未发现启用的切号任务）。"
                : $"✗ 一条龙「{name}」前置检查失败：{reason}";
            TxtHint.Foreground = ok
                ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.ForestGreen)
                : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
        }
        catch (Exception ex)
        {
            Fail($"校验失败:{ex.Message}");
        }
    }

    // ── 校验 + 产出结果（失败 Cancel=true 不关对话框） ─────────────────────

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var id = TxtId.Text?.Trim() ?? "";
        var uid = TxtUid.Text?.Trim() ?? "";

        if (id.Length == 0)
        {
            args.Cancel = true;
            Fail("代号不能为空。");
            return;
        }
        bool changed=_isNew || id!=_original?.Id;
        if(changed && !AccountEditor.ValidId(id))
        {
            args.Cancel=true;
            Fail("代号最多 80 字，请避开文件名特殊字符、保留名称和 all。");
            return;
        }
        if(changed && !_isNew && uid!=_original?.Uid)
        {
            args.Cancel=true;
            Fail("改名时不能同时更换 UID，请保留此账号原有的 UID。");
            return;
        }
        if (changed && _existingAccounts.Any(a => a.Id!=_original?.Id && string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            args.Cancel = true;
            Fail($"代号 {id} 已存在，请换一个。");
            return;
        }
        if (uid.Length == 0)
        {
            args.Cancel = true;
            Fail("UID 不能为空。");
            return;
        }
        if (!uid.All(char.IsAsciiDigit))
        {
            args.Cancel = true;
            Fail("UID 只能是数字（Genshin UID 为 9 位数字）。");
            return;
        }

        // 快照名（第 4 项：合法性 + 跨账号唯一性）：
        // 新增：留空按「代号_UID」合法则保持旧默认、否则 account_UID；手填/默认值都提前校验；
        // 编辑：快照名只读、原样回写——不静默把已有（含留空）快照重命名，不阻断存量值。
        string snapshot;
        if (_isNew)
        {
            var typed = TxtSnapshot.Text?.Trim() ?? "";
            snapshot = typed.Length > 0 ? typed : SnapshotNameRules.DefaultFor(id, uid);

            if (!SnapshotNameRules.IsValid(snapshot))
            {
                args.Cancel = true;
                Fail(typed.Length > 0
                    ? $"快照名「{snapshot}」不合法：中文代号可保留作显示名，但内部快照名只允许" +
                      $"{SnapshotNameRules.AllowedCharsHint}（例 account_100000001）。请修改后保存。"
                    : $"留空自动生成的快照名「{snapshot}」不合法，请手填一个只含{SnapshotNameRules.AllowedCharsHint}的快照名。");
                return;
            }

            var dup = SnapshotNameRules.FindDuplicate(_existingAccounts, snapshot, excludeId: null);
            if (dup is not null)
            {
                args.Cancel = true;
                Fail($"快照名「{snapshot}」已被账号 {dup.Id} 使用（Windows 文件名不区分大小写，" +
                     "两个账号共用快照名会在续期/捕获 -Force 时互相覆盖凭证文件）。请手填一个合法且唯一的快照名。");
                return;
            }
        }
        else
        {
            snapshot = _originalSnapshot; // 只读原样回写，不静默重命名存量快照
        }

        Result = new AccountConfig
        {
            Id = id,
            Uid = uid,
            Snapshot = snapshot,
            Enabled = ChkEnabled.IsChecked == true,
            RunBetterGi = ChkRunBetterGi.IsChecked == true,
            Note = TxtNote.Text ?? "",
            Bettergi = new BettergiConfig
            {
                Root = TxtBgiRoot.Text?.Trim() ?? "",
                OneDragon = CboOneDragon.Text?.Trim() ?? "",
            },
        };
        ClearError();
    }

    private void Fail(string message)
    {
        TxtError.Text = message;
        TxtError.Visibility = Visibility.Visible;
    }

    private void ClearError() => TxtError.Visibility = Visibility.Collapsed;
}

