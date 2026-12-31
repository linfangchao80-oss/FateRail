using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GenshinMulti.App.Services;

internal static class NoteDialog
{
    internal static async Task<string?> EditAsync(XamlRoot root,string uid,string original)
    {
        var input=new TextBox { Header="账号备注", Text=original, MinWidth=310,
            MaxLength=Math.Max(80,original.Length),PlaceholderText="例如 主号、日常小号，留空可清除",IsSpellCheckEnabled=false };
        var form=new StackPanel { Spacing=12 };
        form.Children.Add(input);
        form.Children.Add(new TextBlock {TextWrapping=TextWrapping.Wrap, MaxWidth=340,
            Text="请勿填写密码等敏感信息。群提醒是否显示备注可在全局设置的 QQ 机器人页面调整。"});
        var dialog=new ContentDialog { XamlRoot=root,Title="编辑备注 · UID "+uid,Content=form,
            PrimaryButtonText="保存",CloseButtonText="取消", DefaultButton=ContentDialogButton.Primary };
        App.ApplyDialogTheme(dialog);
        return await dialog.ShowAsync()==ContentDialogResult.Primary ? input.Text.Trim() : null;
    }
}
