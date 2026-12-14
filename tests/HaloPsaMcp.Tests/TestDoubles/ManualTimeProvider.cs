namespace HaloPsaMcp.Tests.TestDoubles;

internal sealed class ManualTimeProvider(DateTimeOffset? initial = null) : TimeProvider {
    private DateTimeOffset _now = initial ?? DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}
