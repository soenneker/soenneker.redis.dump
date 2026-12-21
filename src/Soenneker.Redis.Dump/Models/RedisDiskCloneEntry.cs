namespace Soenneker.Redis.Dump.Models;

internal sealed class RedisDiskCloneEntry<T>
{
    public T Value { get; set; } = default!;

    public long? TimeToLiveMilliseconds { get; set; }
}
