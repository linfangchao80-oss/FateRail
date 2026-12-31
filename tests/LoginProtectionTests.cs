using StarRailHandoff.App;
using Xunit;

namespace GenshinMulti.Tests;

public class LoginProtectionTests
{
    [Fact]
    public void RegistryOnlyIsNotVerification()
    {
        const string uid="123456789";
        Assert.Equal(LiveUidProbe.Verdict.RegistryOnlyUnconfirmed, LiveUidProbe.Evaluate(uid,null,false,null,uid).Verdict);
        Assert.Equal(LiveUidProbe.Verdict.IndependentVerified, LiveUidProbe.Evaluate(uid,uid,false,null,uid).Verdict);
        Assert.Equal(LiveUidProbe.Verdict.Mismatch, LiveUidProbe.Evaluate(uid,"987654321",false,null,uid).Verdict);
    }

    const string Toast = """[2026-12-31 06:48:11.092] into OnShowUI,  params is: {"event_name":"Common.Toast","element_data":[{"id":"Common.Toast.Notice","text":"登录状态失效，请重新登录"}]}""";
    [Fact]
    public void OnlyFreshExplicitToast()
    {
        var start = new DateTime(2026,12,31,6,48,10);
        Assert.True(LoginSignals.Toast(Toast,start,start.AddMinutes(1)));
        Assert.False(LoginSignals.Toast(Toast,start.AddSeconds(2)));
        Assert.False(LoginSignals.Toast(Toast.Replace("登录状态失效","网络连接超时"),start));
        Assert.False(LoginSignals.Toast(Toast.Replace("Common.Toast.Notice","other"),start));
        Assert.False(LoginSignals.Toast(Toast[..^1],start));
    }

    [Theory]
    [InlineData("reason        : account_login_expired",true)]
    [InlineData("error : 账号登录过期，请重新登录或保存账号密码",true)]
    [InlineData("reason : network_timeout",false)]
    [InlineData("登录页面",false)]
    [InlineData("reason : account_login_expired_test",false)]
    public void RailSignalIsScoped(string line,bool expired)
    {
        var state = RunAllLogParser.ParseLines(new[]{
            "######## [1/2] 一号（UID=123456789）实例=a ########",
            "[2026-12-31 06:48:11]   [交棒] " + line,
            "######## [2/2] 二号（UID=123456780）实例=b ########",
            "② 进游戏结束 exit=7"});
        Assert.Equal(expired,state.Accounts[0].LoginExpired);
        Assert.False(state.Accounts[1].LoginExpired);
    }

    [Fact]
    public void DedupAcrossRestartsAndSeparateGames()
    {
        using var sb = new TestSandbox("Login", "Persistence");
        Assert.True(LoginHolds.MarkExpired(sb.Root,"G:1"));
        Assert.False(LoginHolds.MarkExpired(sb.Root,"G:1"));
        Assert.False(LoginHolds.Held(sb.Root,"R:1"));
        Assert.True(LoginHolds.Held(sb.Root,"G:1"));
        var name="relogin_"+Guid.NewGuid().ToString("N");
        Assert.True(LoginHolds.Stage(sb.Root,"G:1",name,true));
        Assert.True(LoginHolds.Held(sb.Root,"G:1"));
        Assert.True(LoginHolds.Verified(sb.Root,"G:1",name));
        Assert.False(LoginHolds.Held(sb.Root,"G:1"));
        Assert.True(LoginHolds.MarkExpired(sb.Root,"G:1"));
    }

    [Fact]
    public void HeartbeatCannotResetIdleClock()
    {
        var tracker = new ActivityWatch();
        var limit = TimeSpan.FromMinutes(10);
        Assert.False(tracker.Stalled(TimeSpan.Zero,"A",limit));
        Assert.False(tracker.Stalled(TimeSpan.FromMinutes(9),"B",limit));
        Assert.False(tracker.Stalled(TimeSpan.FromMinutes(18),"B",limit));
        Assert.True(tracker.Stalled(TimeSpan.FromMinutes(19),"B",limit));
    }
}
