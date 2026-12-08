namespace HaloPsaMcp.Tests.TestDoubles;

internal sealed class ManualTimeProvider : TimeProvider {
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}
