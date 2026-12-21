using System;
using System.Collections.Generic;

namespace Soenneker.Redis.Dump.Models;

internal sealed class RedisDiskClone<T>
{
    public int Version { get; set; }

    public Dictionary<string, RedisDiskCloneEntry<T>> KeyValues { get; set; } = new(StringComparer.Ordinal);
}
