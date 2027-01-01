namespace RdpManager;

internal sealed partial class MainForm
{
    // While moving a tab, transient focus changes must not redirect clipboard synchronization.
    private bool _keepTabPlacement;

    private void KeepTabPlacement(Action change) => KeepTabPlacement(() =>
    {
        change();
        return true;
    });

    private bool KeepTabPlacement(Func<bool> change)
    {
        bool previous = _keepTabPlacement;
        _keepTabPlacement = true;
        try { return change(); }
        finally { _keepTabPlacement = previous; }
    }
}
