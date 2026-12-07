namespace EkkoBatchVideo.AuthServer;

// Public health responses never contain connection strings, passwords or account data.
internal sealed class DatabaseAvailability(bool persistent)
{
    public readonly SemaphoreSlim Gate = new(1, 1);
    public bool Persistent { get; } = persistent;
    public volatile bool Ready = !persistent;
    private long _lastConnectedTicks;
    public DateTimeOffset? LastConnectedAt { get { var ticks = Interlocked.Read(ref _lastConnectedTicks); return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero); } }
    public void Connected() { Interlocked.Exchange(ref _lastConnectedTicks, DateTimeOffset.UtcNow.Ticks); Ready = true; }
    public void Disconnected() => Ready = false;
    public object Health() => new {
        status = Ready ? "ok" : "database_unavailable",
        databaseReady = Ready,
        persistentStorage = Persistent,
        lastConnectedAt = LastConnectedAt,
        version = typeof(DatabaseAvailability).Assembly.GetName().Version?.ToString(),
        registrationTrialMinutes = 60,
        message = Ready ? "Máy chủ sẵn sàng." : "Máy chủ đang kết nối lại cơ sở dữ liệu. Vui lòng chờ và thử lại."
    };
}
