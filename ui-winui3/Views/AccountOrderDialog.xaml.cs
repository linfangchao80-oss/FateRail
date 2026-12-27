using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GenshinMulti.App.Views;

/// <summary>
/// 账号执行顺序对话框（ContentDialog 子类），对齐旧 WPF AccountOrderWindow：
/// 列出所有账号（初始顺序 = policy.accountOrder 里已列出的按序 + 其余按 accounts.json 顺序），
/// 支持上移/下移/置顶/置底/恢复配置顺序；顶部 ToggleSwitch 对应 policy.useAccountOrder。
/// 保存（Primary）后由调用方读 <see cref="ResultIds"/> / <see cref="ResultUseOrder"/> 落盘。
/// </summary>
public sealed partial class AccountOrderDialog : ContentDialog
{
    /// <summary>ListBox 里的一行（显示「Id (UID xxx)」）。</summary>
    public sealed class Row
    {
        public string Id { get; init; } = "";
        public string Uid { get; init; } = "";
        public string Display => string.IsNullOrWhiteSpace(Uid) ? Id : $"{Id} (UID {Uid})";
    }

    private readonly List<AccountConfig> _accounts;

    /// <summary>保存后的执行顺序（账号 id 列表，按当前列表顺序；未确认时为 null）。</summary>
    public List<string>? ResultIds { get; private set; }

    /// <summary>保存后是否启用自定义顺序。</summary>
    public bool ResultUseOrder { get; private set; }

    public AccountOrderDialog(List<AccountConfig> accounts, PolicyConfig policy)
    {
        this.InitializeComponent();
        _accounts = accounts ?? new List<AccountConfig>();
        policy ??= new PolicyConfig();

        TglEnable.IsOn = policy.UseAccountOrder;

        // 初始顺序：policy.AccountOrder 里已列出的（按列表顺序）+ 剩下的按 accounts.json 顺序
        var byId = _accounts
            .GroupBy(a => a.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var ordered = new List<Row>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in policy.AccountOrder ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (!seen.Add(id)) continue;
            if (byId.TryGetValue(id, out var acct))
                ordered.Add(MakeRow(acct));
        }
        foreach (var acct in _accounts)
        {
            if (!seen.Add(acct.Id)) continue;
            ordered.Add(MakeRow(acct));
        }

        foreach (var r in ordered) LstAccounts.Items.Add(r);
        if (LstAccounts.Items.Count > 0) LstAccounts.SelectedIndex = 0;
    }

    private static Row MakeRow(AccountConfig acct)
        => new() { Id = acct.Id, Uid = acct.Uid ?? "" };

    // ── 顺序调整（单选移动；重建后恢复选中） ────────────────────────────

    private void BtnUp_Click(object sender, RoutedEventArgs e) => Move(delta: -1);

    private void BtnDown_Click(object sender, RoutedEventArgs e) => Move(delta: +1);

    private void BtnTop_Click(object sender, RoutedEventArgs e) => MoveToEdge(toTop: true);

    private void BtnBottom_Click(object sender, RoutedEventArgs e) => MoveToEdge(toTop: false);

    private void Move(int delta)
    {
        var items = LstAccounts.Items.Cast<Row>().ToList();
        var index = LstAccounts.SelectedIndex;
        if (index < 0) return;

        var target = index + delta;
        if (target < 0 || target >= items.Count) return;   // 已到边界

        var row = items[index];
        items.RemoveAt(index);
        items.Insert(target, row);
        Rebuild(items, target);
    }

    private void MoveToEdge(bool toTop)
    {
        var items = LstAccounts.Items.Cast<Row>().ToList();
        var index = LstAccounts.SelectedIndex;
        if (index < 0) return;

        var row = items[index];
        items.RemoveAt(index);
        if (toTop) items.Insert(0, row);
        else items.Add(row);
        Rebuild(items, toTop ? 0 : items.Count - 1);
    }

    /// <summary>按 accounts.json 里的原始配置顺序重排（等价旧「恢复配置顺序」）。</summary>
    private void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<Row>();
        foreach (var a in _accounts)
        {
            if (!seen.Add(a.Id)) continue;
            items.Add(MakeRow(a));
        }
        Rebuild(items, items.Count > 0 ? 0 : -1);
    }

    /// <summary>按新顺序重填 ListView 并恢复选中。</summary>
    private void Rebuild(List<Row> items, int selectIndex)
    {
        LstAccounts.Items.Clear();
        foreach (var r in items) LstAccounts.Items.Add(r);
        LstAccounts.SelectedIndex = selectIndex;
    }

    // ── 保存校验（失败 Cancel=true 不关对话框） ─────────────────────────

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var ids = LstAccounts.Items.Cast<Row>().Select(r => r.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToList();

        if (ids.Count == 0)
        {
            args.Cancel = true;
            Fail("没有可保存的账号。");
            return;
        }
        if (TglEnable.IsOn && _accounts.Count == 0)
        {
            args.Cancel = true;
            Fail("没有配置任何账号，无法启用自定义顺序。");
            return;
        }

        ResultIds = ids;
        ResultUseOrder = TglEnable.IsOn;
    }

    private void Fail(string message)
    {
        TxtError.Text = message;
        TxtError.Visibility = Visibility.Visible;
    }
}
