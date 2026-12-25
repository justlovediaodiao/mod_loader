using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace Dnss;

internal readonly record struct QueryKey(string Name, ushort Type);

/// <summary>
/// Immutable final response template. Client-specific fields (ID, question case,
/// RD/CD flags and decremented TTLs) are written when serving a copy.
/// </summary>
internal sealed class CachedResponse
{
    private readonly byte[] _bytes;
    private readonly TtlField[] _ttlFields;
    private readonly int _questionLength;
    private readonly byte _rcode;
    private readonly uint _lifetime;
    private readonly long _storedAt;

    private CachedResponse(byte[] bytes, TtlField[] ttlFields, int questionLength, byte rcode, uint lifetime)
    {
        _bytes = bytes;
        _ttlFields = ttlFields;
        _questionLength = questionLength;
        _rcode = rcode;
        _lifetime = lifetime;
        _storedAt = Stopwatch.GetTimestamp();
    }

    public static CachedResponse FromRaw(Question question, ParsedUpstream parsed, ReadOnlySpan<byte> raw)
    {
        return new CachedResponse(
            raw.ToArray(),
            parsed.TtlFields,
            question.Wire.Length,
            parsed.RCode,
            DnsWire.ResponseTtl(question, parsed));
    }

    public static CachedResponse FromBuilt(byte[] bytes, TtlField[] ttlFields, Question question, uint chosenTtl)
    {
        return new CachedResponse(
            bytes,
            ttlFields,
            question.Wire.Length,
            DnsWire.RCodeNoError,
            DnsWire.EffectiveTtl(chosenTtl));
    }

    public int Length => _bytes.Length;
    public uint Lifetime => _lifetime;

    public uint RemainingTtl()
    {
        var elapsed = ElapsedSeconds();
        return elapsed < _lifetime ? _lifetime - (uint)elapsed : 0;
    }

    public bool IsExpired => ElapsedSeconds() >= _lifetime;

    /// <summary>Write a client-ready response into dest; returns the remaining lifetime TTL.</summary>
    public uint Write(Question question, Span<byte> dest)
    {
        if (dest.Length < _bytes.Length)
        {
            throw new ArgumentException("destination buffer too small");
        }

        if (question.Wire.Length != _questionLength)
        {
            throw new InvalidOperationException("question length changed for cached name");
        }

        _bytes.AsSpan().CopyTo(dest);
        var elapsed = ElapsedSeconds();
        BinaryPrimitives.WriteUInt16BigEndian(dest, question.Id);
        BinaryPrimitives.WriteUInt16BigEndian(dest[2..], DnsWire.ResponseFlags(question, _rcode));
        question.Wire.CopyTo(dest[12..]);

        foreach (var field in _ttlFields)
        {
            var value = field.Ttl > elapsed ? (uint)(field.Ttl - elapsed) : 0u;
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(field.Offset, 4), value);
        }

        return elapsed < _lifetime ? _lifetime - (uint)elapsed : 0;
    }

    private ulong ElapsedSeconds()
        => (ulong)Stopwatch.GetElapsedTime(_storedAt).TotalSeconds;
}

internal sealed class ResponseCache
{
    public const int MaxEntries = 4096;

    private readonly ConcurrentDictionary<QueryKey, CachedResponse> _entries = new();

    public bool TryGet(QueryKey key, out CachedResponse response, out uint remainingTtl)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            if (!entry.IsExpired)
            {
                response = entry;
                remainingTtl = entry.RemainingTtl();
                return true;
            }

            _entries.TryRemove(KeyValuePair.Create(key, entry));
        }

        response = null!;
        remainingTtl = 0;
        return false;
    }

    public void Put(QueryKey key, CachedResponse response)
    {
        if (response.Lifetime == 0)
        {
            return;
        }

        _entries[key] = response;
        while (_entries.Count > MaxEntries)
        {
            Trim(key);
        }
    }

    private void Trim(QueryKey current)
    {
        KeyValuePair<QueryKey, CachedResponse>? victim = null;
        var sampled = 0;
        foreach (var pair in _entries)
        {
            if (pair.Key.Equals(current))
            {
                continue;
            }

            if (pair.Value.IsExpired && _entries.TryRemove(pair))
            {
                return;
            }

            victim ??= pair;
            if (++sampled >= 32)
            {
                break;
            }
        }

        if (victim is { } evict)
        {
            _entries.TryRemove(evict);
        }
    }
}
