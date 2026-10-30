namespace LauncherLess.Desktop.Services.Authentication;

public sealed class StoreAuthorizationCaptureGate
{
    private int _claimed;

    public bool IsClaimed => Volatile.Read(ref _claimed) != 0;

    public bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;

    public void Reset() => Volatile.Write(ref _claimed, 0);
}
