// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Helpers;

/// <summary>
/// Holds the newest value per key until it is taken, so a burst of updates becomes one. The first
/// <see cref="Offer"/> for a key says "schedule a dispatch"; later ones before that dispatch runs only
/// replace the value, and the dispatch <see cref="TryTake"/>s whatever is newest by then.
/// Safe to use from any thread.
/// </summary>
internal sealed class LatestOnlyQueue<T>
{
    private readonly Dictionary<string, T> _pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Stores <paramref name="value"/> as the newest for <paramref name="key"/>. True when nothing was
    /// waiting for this key - the caller should schedule one dispatch; false when one is already scheduled.</summary>
    public bool Offer(string key, T value)
    {
        lock (_pending)
        {
            bool first = !_pending.ContainsKey(key);
            _pending[key] = value;
            return first;
        }
    }

    /// <summary>Takes the newest value for <paramref name="key"/>. False when it has already been taken.</summary>
    public bool TryTake(string key, out T value)
    {
        lock (_pending)
        {
            return _pending.Remove(key, out value!);
        }
    }

    /// <summary>The value waiting for <paramref name="key"/>, without taking it.</summary>
    public bool TryPeek(string key, out T value)
    {
        lock (_pending)
        {
            return _pending.TryGetValue(key, out value!);
        }
    }
}
