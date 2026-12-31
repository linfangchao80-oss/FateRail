using System;
using Microsoft.UI.Xaml.Controls;

namespace GenshinMulti.App.Views;

/// <summary>
/// 删除账号确认对话框（ContentDialog 子类），支持原神与星铁复用：
/// 「删除账号 X (UID Y)？」+「同时删除凭证快照文件 …」CheckBox（默认不勾）+
/// 后果提示（快照删除后需要重新捕获，且不可恢复）。
/// </summary>
public sealed partial class DeleteAccountDialog : ContentDialog
{
    /// <summary>是否同时删除凭证快照文件（默认 false）。</summary>
    public bool DeleteSnapshot => ChkDeleteSnapshot.IsEnabled && ChkDeleteSnapshot.IsChecked == true;

    public DeleteAccountDialog(AccountConfig acct)
    {
        this.InitializeComponent();
        App.ApplyDialogTheme(this);

        TxtQuestion.Text = $"删除账号 {acct.Id} (UID {acct.Uid})？";
        ChkDeleteSnapshot.Content = $"同时删除凭证快照文件 {acct.Snapshot}.lkcred";
        TxtSnapshotFile.Text = $"对应快照文件：out\\creds\\{acct.Snapshot}.lkcred";
    }

    public DeleteAccountDialog(string displayName, string uid, string snapshotFileName, bool isStarRail)
    {
        this.InitializeComponent();
        App.ApplyDialogTheme(this);

        var label = string.IsNullOrWhiteSpace(displayName) ? uid : displayName.Trim();
        TxtQuestion.Text = isStarRail
            ? $"删除星铁账号 {label} (UID {uid})？"
            : $"删除账号 {label} (UID {uid})？";

        var snap = (snapshotFileName ?? "").Trim();
        if (snap.Length > 0)
        {
            var fileText = isStarRail || snap.EndsWith(".lkcred", StringComparison.OrdinalIgnoreCase)
                ? snap
                : snap + ".lkcred";
            ChkDeleteSnapshot.Content = $"同时删除凭证快照文件 {fileText}";
            TxtSnapshotFile.Text = isStarRail
                ? $"对应快照文件：StarRail\\out\\srcreds\\{fileText}"
                : $"对应快照文件：out\\creds\\{fileText}";
        }
        else
        {
            ChkDeleteSnapshot.IsChecked = false;
            ChkDeleteSnapshot.IsEnabled = false;
            ChkDeleteSnapshot.Content = "同时删除凭证快照文件（当前未登记快照）";
            TxtSnapshotFile.Text = "对应快照文件：无";
        }

        if (isStarRail)
            TxtNote.Text = "账号删除后不可恢复；保存前会自动备份 StarRail\\accounts.json。";
    }
}