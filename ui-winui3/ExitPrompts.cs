using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GenshinMulti.App;

public sealed partial class MainWindow
{
    internal readonly ExitReminder GenshinReminder=new(), RailReminder=new();
    private bool showingReminder;
    private void StartReminders()
    {
        var timer=new DispatcherTimer { Interval=TimeSpan.FromSeconds(2) };
        timer.Tick+=CheckExit;
        Closed+=(_,_)=>timer.Stop();
        timer.Start();
    }

    private async void CheckExit(object? sender, object args)
    {
        if(showingReminder || _exitStarted) return;
        showingReminder=true;
        try
        {
            var batch=_queueCoordinator.IsRunning || _runsInFlight>0 || rail?.BatchActive==true;
            var gs=GameGate.Running("YuanShen","GenshinImpact");
            var sr=GameGate.RailOpen;
            GenshinReminder.Sample(gs,batch || RunHost.Instance.IsBusy);
            RailReminder.Sample(sr,batch || rail?.Running==true);
            if(batch || gs || sr || RunHost.Instance.IsBusy || rail?.Running==true ||
               !AppWindow.IsVisible || GlobalShell.Visibility==Visibility.Visible ||
               Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot)
                   .Any(p=>p.IsOpen)) return;
            if(GenshinReminder.Pending)
            {
                HideCenter();
                GenshinTab.IsChecked=true;
                NavigateTo("accounts");
                if(ContentFrame.Content is Views.AccountsPage page && page.CanPromptAfterExit)
                    await page.PromptAfterExitAsync(GenshinReminder.Take());
            }
            else if(RailReminder.Pending)
            {
                HideCenter();
                RailTab.IsChecked=true;
                if(rail is { RosterReady:true, IsLoaded:true })
                    await rail.PromptAfterExitAsync(RailReminder.Take());
            }
        }
        catch(Exception ex) { App.ReportEvent(new LogEvent("WARN","退出后更新提示未完成："+ex.GetType().Name)); }
        finally { showingReminder=false; }
    }
}
