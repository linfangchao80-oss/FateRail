namespace GenshinMulti.App.Services;

// Only observe game lifetime. Closing a game does not establish a successful login.
internal sealed class ExitReminder
{
    private bool observed;
    internal bool Pending { get; private set; }
    internal string? Target { get; private set; }
    internal void Arm(string uid) { observed=true; Target=uid; Pending=false; }
    internal void Sample(bool open, bool automated)
    {
        if(automated) { observed=false; Pending=false; Target=null; return; }
        if(open)
        {
            if(Pending) Target=null;
            observed=true;
            Pending=false;
        }
        else if(observed) { observed=false; Pending=true; }
    }
    internal string? Take()
    {
        var uid=Target;
        Target=null;
        Pending=false;
        return uid;
    }
}
