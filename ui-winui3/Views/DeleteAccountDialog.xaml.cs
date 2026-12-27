using Microsoft.UI.Xaml.Controls;

namespace GenshinMulti.App.Views;

/// <summary>
/// 删除账号确认对话框（ContentDialog 子类），对齐旧 WPF DeleteConfirmWindow：
/// 「删除账号 X (UID Y)？」+「同时删除凭证快照文件 xxx.lkcred」CheckBox（默认不勾）+
/// 后果提示（快照删除后需要重新捕获，且不可恢复）。
/// </summary>
public sealed partial class DeleteAccountDialog : ContentDialog
{
    /// <summary>是否同时删除凭证快照文件（默认 false）。</summary>
    public bool DeleteSnapshot => ChkDeleteSnapshot.IsChecked == true;

    public DeleteAccountDialog(AccountConfig acct)
    {
        this.InitializeComponent();

        TxtQuestion.Text = $"删除账号 {acct.Id} (UID {acct.Uid})？";
        ChkDeleteSnapshot.Content = $"同时删除凭证快照文件 {acct.Snapshot}.lkcred";
        TxtSnapshotFile.Text = $"对应快照文件：out\\creds\\{acct.Snapshot}.lkcred";
    }
}
