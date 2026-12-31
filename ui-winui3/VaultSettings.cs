using Dual.Vault;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Threading.Tasks;

namespace GenshinMulti.App;

public sealed partial class MainWindow
{
    private void ShowVault()
    {
        SetGlobalNavSelected(GlobalVaultItem);
        GlobalFrame.Visibility=BotFrame.Visibility=Visibility.Collapsed;
        WebViewHost.Visibility=Visibility.Visible;
        WebBody.Children.Clear();
        bool exists=File.Exists(GameVault.Location(Root));
        var status=Txt(exists?"已找到凭证库。可直接检查本机授权。":"尚未配置。首次使用前请设置独立密码。");
        var old=new PasswordBox{Header="当前独立密码",MaxLength=128,PasswordRevealMode=PasswordRevealMode.Hidden};
        var pass=new PasswordBox{Header=exists?"新独立密码（9 至 128 个字符，仅修改密码时填写）":"独立密码（9 至 128 个字符）",MaxLength=128,PasswordRevealMode=PasswordRevealMode.Hidden};
        var confirm=new PasswordBox{Header="再次输入独立密码",MaxLength=128,PasswordRevealMode=PasswordRevealMode.Hidden};
        var apply=new Button{Content=exists?"修改独立密码":"创建凭证库并授权本机",Style=(Style)Application.Current.Resources["AppPrimaryButtonStyle"]};
        var recover=new Button{Content="用当前独立密码重新授权本机",Style=(Style)Application.Current.Resources["AppSecondaryButtonStyle"]};
        var check=new Button{Content="检查自动解锁",Style=(Style)Application.Current.Resources["AppSecondaryButtonStyle"]};
        AddCard(WebBody,"原神与星铁 · 凭证库",status,Txt("两款游戏共用一个独立密码。请保存在密码管理器中，勿与 Windows 密码相同。已授权的本机可通过 TPM 自动解锁，请保护好 Windows 账户和管理员权限。"));
        if(exists) AddCard(WebBody,"本机授权",old,Row(check,recover),
            Txt("检查无需密码。仅在换机、重装系统或 TPM 重置后，才需用独立密码重新授权。"));
        AddCard(WebBody,exists?"修改密码":"首次设置",pass,confirm,apply);
        AddCard(WebBody,"备份与恢复",Txt("一起备份 out\\game-vault\\vault.json、两款游戏的快照和账号清单。还原到其他电脑后，输入原独立密码重新授权。修改密码后请更新备份。"),
            Txt("仅保护新保存的游戏凭证。旧版可读凭证在下次成功保存时升级。无法读取的旧凭证需重新登录再保存。Web 和 QQ 密码不在此库中。"),
            Txt("定时执行需要原 Windows 账户已登录桌面。首次设置或重新授权时请停止游戏任务。"));
        async Task Run(string kind)
        {
            string before=old.Password, next=pass.Password;
            if(kind=="save" && (next.Length<GameVault.MinPasswordLength || string.IsNullOrWhiteSpace(next) || next!=confirm.Password)){
                status.Text="请填写至少 9 个字符的独立密码，两次输入需一致。";return;
            }
            if(exists && kind!="check" && before.Length==0){status.Text="请填写当前独立密码。";return;}
            old.Password=pass.Password=confirm.Password="";
            apply.IsEnabled=recover.IsEnabled=check.IsEnabled=false;
            status.Text="正在检查凭证库和本机授权…";
            try {
                await Task.Run(()=>{
                    if(kind=="check"){GameVault.CheckDevice(Root);return;}
                    using var gate=Services.GameGate.Enter(Root,true,out var error);
                    if(gate==null || Services.GameGate.RailOpen)
                        throw new InvalidOperationException(gate==null?error:"请先退出星铁。");
                    if(kind=="recover") GameVault.Reauthorize(Root,before);
                    else if(exists) GameVault.ChangePassword(Root,before,next);
                    else GameVault.Initialize(Root,next);
                });
                if(!exists && ReferenceEquals(GlobalNav.SelectedItem, GlobalVaultItem) && WebBody.Children.Count>0){
                    ShowVault(); return;
                }
                status.Text=kind=="save"?"独立密码已更新，请重新备份 vault.json。":"本机自动解锁正常，定时任务无需输入独立密码。";
            }
            catch(System.Security.Cryptography.AuthenticationTagMismatchException){status.Text="独立密码不正确或备份损坏，未应用。";}
            catch(InvalidOperationException e){status.Text=e.Message;}
            catch(Exception){status.Text="无法完成操作，请核对独立密码、凭证库文件权限、TPM 状态及管理员权限。";}
            finally {apply.IsEnabled=recover.IsEnabled=check.IsEnabled=true;}
        }
        apply.Click+=async (_,_)=>await Run("save");
        recover.Click+=async (_,_)=>await Run("recover");
        check.Click+=async (_,_)=>await Run("check");
    }
}
