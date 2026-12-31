using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using GenshinMulti.App.Services;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StarRailHandoff.App;

public sealed partial class RailPanel
{
    private enum Operation { Add, Capture, Update }
    private bool _managing;
    private int previewCount;
    private void SyncSnapshot()
    {
        var row=_accounts.FirstOrDefault(a=>a.Uid==UidBox.Text.Trim());
        SnapshotBox.SelectedIndex=row==null ? -1 : SnapshotBox.Items.IndexOf(row.Snapshot);
    }
    private async void AddRail_Click(object sender,RoutedEventArgs args) => await ManageRailAsync(Operation.Add);
    private async void CaptureRail_Click(object sender,RoutedEventArgs args) => await ManageRailAsync(Operation.Capture);
    private async void UpdateCredButton_Click(object sender,RoutedEventArgs args) => await ManageRailAsync(Operation.Update);

    private async void EditRail_Click(object sender,RoutedEventArgs args)
    {
        if(_running || _runAllActive || scheduleOnly || _managing) return;
        if(!RosterReady || _accounts.Count==0) { Notice("请先刷新账号清单或新增账号。",InfoBarSeverity.Warning); return; }
        _managing=true;
        try
        {
            var initial=(sender as FrameworkElement)?.DataContext as AccountRow ?? FindAccountByUid(UidBox.Text.Trim());
            var pick=new ComboBox {Header="选择账号",HorizontalAlignment=HorizontalAlignment.Stretch};
            foreach(var a in _accounts) pick.Items.Add($"{a.Name} · UID {a.Uid}");
            var name=new TextBox {Header="账号名称",MaxLength=48,PlaceholderText="请输入新名称"};
            var note=new TextBox {Header="账号备注（可选）",PlaceholderText="留空可清除"};
            var hint=new TextBlock {Text="只修改显示名称和备注。UID、凭证、小助手绑定和定时名单保持不变。",TextWrapping=TextWrapping.Wrap};
            var warning=new TextBlock {TextWrapping=TextWrapping.Wrap,Foreground=(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DangerBrush"]};
            var box=new StackPanel {Spacing=12,MinWidth=320,MaxWidth=410};
            box.Children.Add(pick);box.Children.Add(name);box.Children.Add(note);box.Children.Add(hint);box.Children.Add(warning);
            var dialog=new ContentDialog {Title="编辑账号",Content=box,XamlRoot=Shell.XamlRoot,PrimaryButtonText="保存",CloseButtonText="取消"};
            GenshinMulti.App.App.ApplyDialogTheme(dialog);
            var list=_accounts.ToArray();
            AccountRow? selected=null;
            pick.SelectionChanged+=(_,_)=>{
                if(pick.SelectedIndex<0)return;
                selected=list[pick.SelectedIndex];
                name.Text=selected.Name;
                note.MaxLength=Math.Max(selected.Note.Length,80);
                note.Text=selected.Note;
                warning.Text="";
            };
            pick.SelectedIndex=initial==null ? 0 : Array.IndexOf(list,initial);
            dialog.PrimaryButtonClick+=(_,e)=>{
                var value=name.Text.Trim();
                warning.Text=value.Length==0 || value.StartsWith('-') || value.Any(char.IsControl) ? "请输入有效账号名称，不能以短横线开头。" :
                    list.Any(a=>a!=selected && a.Name.Equals(value,StringComparison.OrdinalIgnoreCase)) && selected?.Name!=value
                    ? "该名称已被其他账号使用。" : "";
                e.Cancel=selected==null || warning.Text.Length>0;
            };
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || selected==null)return;
            if(name.Text.Trim()==selected.Name && note.Text.Trim()==selected.Note)return;
            using(var gate=GameGate.Enter(GenshinMulti.App.App.ProjectRoot,true,out var error))
            {
                if(gate==null || _running || _runAllActive || RunHost.Instance.IsBusy || RunHost.Instance.WaitCts!=null)
                {Notice("请等待任务结束后再编辑账号。",InfoBarSeverity.Warning);return;}
                GenshinMulti.AccountEditor.EditRail(_root,selected.Uid,selected.Name,selected.Note,name.Text,note.Text);
            }
            await LoadAccountsCoreAsync();
            AccountBox.SelectedIndex=FindAccountIndexByUid(selected.Uid);
            Notice("已保存账号名称和备注。",InfoBarSeverity.Success);
        }
        catch(InvalidOperationException ex){Notice(ex.Message,InfoBarSeverity.Error);}
        catch(Exception){Notice("编辑失败，请刷新账号列表并检查目录写入权限。",InfoBarSeverity.Error);}
        finally{_managing=false;}
    }

    private async void EditRailNote_Click(object sender,RoutedEventArgs args)
    {
        if(sender is not Button {DataContext:AccountRow row} || _running || _runAllActive || scheduleOnly || _managing) return;
        _managing=true;
        try
        {
            var value=await NoteDialog.EditAsync(Shell.XamlRoot,row.Uid,row.Note);
            if(value==null || value==row.Note) return;
            using(var gate=GameGate.Enter(GenshinMulti.App.App.ProjectRoot,true,out var error))
            {
                if(gate==null || _running || _runAllActive || RunHost.Instance.IsBusy)
                { Notice("请等待游戏任务结束再编辑备注。",InfoBarSeverity.Warning); return; }
                GenshinMulti.AccountNotes.Save(_root,true,row.Uid,row.Uid,row.Note,value);
            }
            await LoadAccountsCoreAsync();
        }
        catch(Exception) { Notice("备注保存失败，请刷新账号清单并检查写入权限。",InfoBarSeverity.Error); }
        finally { _managing=false; }
    }

    private void Notice(string message,InfoBarSeverity severity)
    {
        AccountFeedback.Message=message;
        AccountFeedback.Severity=severity;
        AccountFeedback.IsOpen=true;
        AppendLog("[账号管理] "+message);
    }

    internal Task PromptAfterExitAsync(string? target) => ManageRailAsync(Operation.Update,afterExit:true,target:target);

    private async Task ManageRailAsync(Operation op,bool preview=false,bool afterExit=false,string? target=null)
    {
        if(_running || _runAllActive || scheduleOnly || _managing) return;
        _managing=true;
        try
        {
            if(!RosterReady) { Notice("请先刷新账号清单。",InfoBarSeverity.Warning); return; }
            var add=op==Operation.Add;
            var update=op==Operation.Update;
            var selected=_accounts.FirstOrDefault(a=>a.Uid==(target??UidBox.Text.Trim()));
            if(afterExit && _accounts.Count==0) return;
            if(update && selected==null && !afterExit)
            {
                Notice("请先在左侧账号列表中点击选中要更新的账号。",InfoBarSeverity.Warning);
                return;
            }
            var uid=new TextBox { Header="本人游戏 UID",MaxLength=20,Text=add?"":selected?.Uid??UidBox.Text.Trim(),IsReadOnly=update };
            var name=new TextBox { Header="账号名称",MaxLength=48,PlaceholderText="例如：主账号" };
            var source=new ComboBox {Header="凭证来源",HorizontalAlignment=HorizontalAlignment.Stretch};
            source.Items.Add("捕获当前登录账号的凭证");
            foreach(var file in SnapshotBox.Items.OfType<string>()) source.Items.Add(file);
            source.SelectedIndex=0;
            var note=new TextBlock { TextWrapping=TextWrapping.Wrap };
            var warning=new TextBlock { TextWrapping=TextWrapping.Wrap,Foreground=(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DangerBrush"] };
            var form=new StackPanel { Spacing=12,MinWidth=330,MaxWidth=440 };
            var memo=new TextBox {Header="账号备注（可选）",MaxLength=80,PlaceholderText="例如 日常小号"};
            if(add) { form.Children.Add(name);form.Children.Add(memo); }
            if(afterExit)
            {
                var choices=_accounts.ToList();
                var pick=new ComboBox {Header="刚才登录的星铁账号",HorizontalAlignment=HorizontalAlignment.Stretch};
                foreach(var a in choices) pick.Items.Add($"{a.Name}  ·  UID {a.Uid}");
                pick.SelectionChanged+=(_,_)=>uid.Text=pick.SelectedIndex<0?"":choices[pick.SelectedIndex].Uid;
                uid.Text="";
                pick.SelectedIndex=choices.FindIndex(a=>a.Uid==selected?.Uid);
                form.Children.Add(pick);
            }
            else if(update) form.Children.Add(new TextBlock {Text=selected!.DisplayText, TextWrapping=TextWrapping.Wrap});
            if(!afterExit) form.Children.Add(uid);
            if(!afterExit && (add || update)) form.Children.Add(source);
            form.Children.Add(note);
            form.Children.Add(warning);
            var dlg=new ContentDialog { XamlRoot=Shell.XamlRoot,Content=form,CloseButtonText="取消",
                Title=afterExit?"更新星铁凭证？":add?"新增星铁账号":update?"更新星铁凭证":"捕获星铁凭证",
                DefaultButton=ContentDialogButton.Close };
            GenshinMulti.App.App.ApplyDialogTheme(dlg);
            void Explain()
            {
                bool existing=source.SelectedIndex>0;
                dlg.PrimaryButtonText=afterExit?"确认更新":add?(existing?"登记账号":"捕获并添加"):update?(existing?"使用所选快照":"捕获并更新"):"确认捕获";
                note.Text=afterExit?"检测到星铁已退出。如果刚才已成功登录，请核对账号并关闭三月七小助手。确认后会校验 UID 并更新本机加密快照。未登录请取消。":existing?"只关联所选本地加密快照。快照 UID 必须与目标账号一致。":
                    "请先在星铁中手动登录本人账号，进入游戏后正常退出，并关闭三月七小助手。确认后仅在本机保存加密快照，UID 不符将停止。";
                if(op==Operation.Capture) note.Text+=" 此操作仅保存快照，不修改账号清单。";
                if(update) note.Text+=" 将保留旧文件和原有的小助手绑定。";
            }
            source.SelectionChanged+=(_,_)=>Explain();
            Explain();
            dlg.PrimaryButtonClick+=(_,e)=>
            {
                var id=uid.Text.Trim();
                var label=name.Text.Trim();
                warning.Text=!Regex.IsMatch(id,@"\A[0-9]{1,20}\z")? (afterExit?"请选择刚才登录的账号。":"请输入数字 UID。"):
                    add && (label.Length==0 || label.StartsWith('-') || label.Any(char.IsControl))?"请输入有效账号名称，不能以短横线开头。":
                    add && _accounts.Any(a=>a.Uid==id)?"该 UID 已登记，请选择「更新凭证」。":"";
                e.Cancel=warning.Text.Length!=0;
            };
            if(preview)
            {
                dlg.IsPrimaryButtonEnabled=false;
                var showing=dlg.ShowAsync();
                await Task.Delay(450);
                if(dlg.IsLoaded) previewCount++;
                dlg.Hide();
                await showing;
                return;
            }
            if(await dlg.ShowAsync()!=ContentDialogResult.Primary) return;
            if(_running || _runAllActive || RunHost.Instance.IsBusy) { Notice("已有任务运行，请稍后重试。",InfoBarSeverity.Warning); return; }
            using var gate=GameGate.Enter(GenshinMulti.App.App.ProjectRoot,true,out var reason);
            if(gate==null) { Notice(reason,InfoBarSeverity.Warning); return; }
            _running=true;
            BusyRing.IsActive=true;
            SetButtonsBusy(true);
            StopButton.IsEnabled=false;
            AccountView.IsHitTestVisible=false;
            var id=uid.Text.Trim();
            var project=GenshinMulti.App.App.ProjectRoot;
            var accountKey="R:"+id;
            var fileName=source.SelectedIndex>0 ? (string?)source.SelectedItem : null;
            var store=Path.Combine(_root,"out","srcreds");
            try
            {
                if(fileName==null)
                {
                    Notice("正在检查游戏与小助手状态…",InfoBarSeverity.Informational);
                    var idle=await InvokeLocalAsync("Handoff.ps1","-AssistantIdleCheck");
                    var line=ExtractJsonLine(idle.stdout);
                    if(idle.exit==4) throw new InvalidOperationException("小助手仍在运行或实例状态异常。请关闭小助手并检查绑定后重试。");
                    if(idle.exit!=0 || line==null) throw new InvalidOperationException("无法确认小助手已退出，请检查实例后重试。");
                    using var doc=JsonDocument.Parse(line);
                    if(!doc.RootElement.GetProperty("idle").GetBoolean() || GameGate.RailOpen)
                        throw new InvalidOperationException("请正常退出星铁和所有三月七小助手实例后重试。");
                    var key="sr_"+Guid.NewGuid().ToString("N")+"_"+id;
                    fileName=key+".lkcred";
                    Notice("正在校验 UID 并保存加密快照…",InfoBarSeverity.Informational);
                    var result=await InvokeLocalAsync("Capture-Account.ps1","-ExpectedUid",id,"-Name",key);
                    if(result.exit!=0 || !File.Exists(Path.Combine(store,fileName)))
                        throw new InvalidOperationException("未完成捕获。请核对最后登录的 UID、退出状态和目录写入权限，原登记未更改。");
                    if(GenshinMulti.LoginHolds.Stage(project,accountKey,fileName,false))
                    {
                        try { GenshinMulti.LoginHolds.TrackRailCapture(project,id,fileName,false); }
                        catch(Exception){AppendLog("未清理旧候选快照，文件已保留");}
                    }
                    LoadSnapshots();
                }
                if(op==Operation.Capture)
                {
                    Notice("已保存 "+fileName+"。需要关联时请在新增或更新中选择该快照。",InfoBarSeverity.Success);
                    return;
                }
                if (GenshinMulti.LoginHolds.Load(project).GetValueOrDefault(accountKey) is {RestoredAt:null} held && held.Candidate!=fileName)
                    throw new InvalidOperationException("请先采集本次掉线后的新快照，旧快照不能解除暂停");
                var path=Path.Combine(store,fileName);
                if(!File.Exists(path)) throw new InvalidOperationException("快照已不存在，请刷新后重试。");
                var args=new List<string>{"-Action","Register","-ExpectedUid",id,"-Snapshot",path,"-Json"};
                if(add) args.AddRange(new[]{"-Name",name.Text.Trim()});
                if(add && !string.IsNullOrWhiteSpace(memo.Text)) args.AddRange(new[]{"-Note",memo.Text.Trim()});
                var registered=await InvokeLocalAsync("Manage-Accounts.ps1",args.ToArray());
                if(registered.exit!=0) throw new InvalidOperationException("登记失败。请检查快照 UID 和清单写入权限。快照仍保留，可选择已有快照重试。");
                LoadSnapshots();
                await LoadAccountsCoreAsync();
                var index=_accounts.FindIndex(a=>a.Uid==id && a.Snapshot==fileName);
                if(index<0) throw new InvalidOperationException("登记已提交，未能从清单确认结果。请刷新清单。");
                try { GenshinMulti.LoginHolds.TrackRailCapture(project,id,fileName,true); }
                catch(Exception){AppendLog("候选标记更新失败，请检查目录权限");}
                if (GenshinMulti.LoginHolds.Held(project,accountKey) &&
                    !GenshinMulti.LoginHolds.Register(project,accountKey,fileName) &&
                    GenshinMulti.LoginHolds.Load(project)[accountKey].Candidate!=fileName)
                    throw new InvalidOperationException("所选快照未在本次掉线后采集，请重新采集并登记");
                AccountBox.SelectedIndex=index;
                UidBox.Text=id;
                SyncSnapshot();
                Notice(add?"账号已添加。请绑定小助手实例，并按需勾选批量和定时任务。":"凭证已更新。已保留原有绑定和旧快照。",InfoBarSeverity.Success);
            }
            catch(InvalidOperationException ex) { Notice(ex.Message,InfoBarSeverity.Error); }
            finally
            {
                AccountView.IsHitTestVisible=true;
                _running=false;
                BusyRing.IsActive=false;
                SetButtonsBusy(false);
            }
        }
        catch(Exception ex) { Notice("账号操作未完成，请检查清单和本地组件。错误类型 "+ex.GetType().Name,InfoBarSeverity.Error); }
        finally { _managing=false; GenshinMulti.App.App.ActiveWindow?.RefreshRailStatus(this); }
    }

    private Task<(int exit,string stdout,string stderr)> InvokeLocalAsync(string script,params string[] fields)
    {
        var args=new List<string>{"-NoProfile","-NonInteractive","-File",Path.Combine(_root,"core",script)};
        args.AddRange(fields);
        return RunPwshCaptureExAsync(args.ToArray());
    }
}



