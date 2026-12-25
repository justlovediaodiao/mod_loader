using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Dnss;

internal sealed class UpstreamReply : IDisposable
{
    public byte[]? Buffer;
    public int Length;
    public string? Error;
    public ParsedUpstream? Parsed;

    public bool IsError => Error is not null;

    public static UpstreamReply Failure(string error) => new() { Error = error };

    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref Buffer, null);
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

internal readonly record struct UpstreamResult(string Upstream, UpstreamReply? Reply, string? Error, long CompletedAt);

internal sealed class UpstreamResolver : IAsyncDisposable
{
    public const int DefaultTimeoutMs = 800;

    private readonly IPEndPoint[] _configured;
    private readonly IPAddress? _systemDnsListenAddress;
    private readonly object _refreshLock = new();
    private IPEndPoint[] _upstreams;
    private long _systemDnsFetchedAt;
    private readonly TimeSpan _timeout;
    private readonly Socket _socket4;
    private readonly Socket? _socket6;
    private readonly ConcurrentDictionary<ushort, Pending> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop4;
    private readonly Task? _loop6;

    public UpstreamResolver(IReadOnlyList<IPEndPoint> upstreams, TimeSpan? timeout = null, IPAddress? systemDnsListenAddress = null)
    {
        _configured = upstreams.ToArray();
        _systemDnsListenAddress = systemDnsListenAddress;
        if (systemDnsListenAddress is not null)
        {
            _upstreams = LoadUpstreams();
            _systemDnsFetchedAt = Stopwatch.GetTimestamp();
        }
        else
        {
            _upstreams = _configured;
        }

        _timeout = timeout ?? TimeSpan.FromMilliseconds(DefaultTimeoutMs);
        _socket4 = CreateSocket(AddressFamily.InterNetwork);
        _loop4 = ReceiveLoopAsync(_socket4, new IPEndPoint(IPAddress.Any, 0), _cts.Token);

        _socket6 = TryCreateSocket(AddressFamily.InterNetworkV6);
        _loop6 = _socket6 is null ? null : ReceiveLoopAsync(_socket6, new IPEndPoint(IPAddress.IPv6Any, 0), _cts.Token);
    }

    public IReadOnlyList<IPEndPoint> Upstreams => Volatile.Read(ref _upstreams);

    public async Task<UpstreamResult[]> QueryAllAsync(Question question, CancellationToken ct)
    {
        var upstreams = CurrentUpstreams();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        var tasks = new Task<UpstreamResult>[upstreams.Length];
        for (var i = 0; i < upstreams.Length; i++)
        {
            tasks[i] = QueryOneAsync(upstreams, i, question, timeout.Token);
        }

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private IPEndPoint[] CurrentUpstreams()
    {
        if (_systemDnsListenAddress is null
            || Stopwatch.GetElapsedTime(Volatile.Read(ref _systemDnsFetchedAt)) < SystemDns.RefreshInterval)
        {
            return Volatile.Read(ref _upstreams);
        }

        lock (_refreshLock)
        {
            if (Stopwatch.GetElapsedTime(_systemDnsFetchedAt) < SystemDns.RefreshInterval)
            {
                return _upstreams;
            }

            var refreshed = LoadUpstreams();
            Volatile.Write(ref _upstreams, refreshed);
            Volatile.Write(ref _systemDnsFetchedAt, Stopwatch.GetTimestamp());
            return refreshed;
        }
    }

    private IPEndPoint[] LoadUpstreams()
        => SystemDns.Merge(_configured, SystemDns.GetServers(), _systemDnsListenAddress!).ToArray();

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _socket4.Dispose();
        _socket6?.Dispose();
        foreach (var pair in _pending)
        {
            pair.Value.Tcs.TrySetCanceled();
        }

        try
        {
            await Task.WhenAll(_loop6 is null ? [_loop4] : new[] { _loop4, _loop6 }).ConfigureAwait(false);
        }
        catch
        {
            // Shutdown.
        }

        _cts.Dispose();
    }

    private static Socket CreateSocket(AddressFamily family)
    {
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static Socket? TryCreateSocket(AddressFamily family)
    {
        try
        {
            return CreateSocket(family);
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private async Task<UpstreamResult> QueryOneAsync(IPEndPoint[] upstreams, int index, Question question, CancellationToken ct)
    {
        var upstream = upstreams[index];
        var label = upstream.ToString();
        var socket = upstream.AddressFamily == AddressFamily.InterNetworkV6 ? _socket6 : _socket4;
        if (socket is null)
        {
            return Failure(label, "ipv6 socket unavailable");
        }

        Pending? pending = null;
        UpstreamReply? handedOff = null;
        ushort id = 0;
        try
        {
            (id, pending) = Register(upstream, question);
            var queryLength = 12 + question.Wire.Length;
            var buffer = ArrayPool<byte>.Shared.Rent(queryLength);
            try
            {
                DnsWire.BuildUpstreamQuery(buffer, question, id);
                await socket.SendToAsync(buffer.AsMemory(0, queryLength), SocketFlags.None, upstream, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            var reply = await pending.Tcs.Task.WaitAsync(ct).ConfigureAwait(false);
            if (reply.IsError)
            {
                var error = reply.Error!;
                reply.Dispose();
                return Failure(label, error);
            }

            handedOff = reply;
            return new UpstreamResult(label, reply, null, Stopwatch.GetTimestamp());
        }
        catch (OperationCanceledException)
        {
            return Failure(label, "timeout");
        }
        catch (SocketException ex)
        {
            return Failure(label, "send: " + ex.SocketErrorCode);
        }
        catch (Exception ex)
        {
            return Failure(label, ex.Message);
        }
        finally
        {
            if (pending is not null)
            {
                _pending.TryRemove(KeyValuePair.Create(id, pending));
                if (!pending.Tcs.TrySetCanceled() && pending.Tcs.Task.IsCompletedSuccessfully)
                {
                    var held = pending.Tcs.Task.Result;
                    if (!ReferenceEquals(held, handedOff))
                    {
                        held.Dispose();
                    }
                }
            }
        }

        static UpstreamResult Failure(string upstream, string error)
            => new(upstream, null, error, Stopwatch.GetTimestamp());
    }

    private (ushort Id, Pending Pending) Register(IPEndPoint upstream, Question question)
    {
        while (true)
        {
            var id = (ushort)RandomNumberGenerator.GetInt32(0, 65536);
            var pending = new Pending(upstream, question);
            if (_pending.TryAdd(id, pending))
            {
                return (id, pending);
            }
        }
    }

    private async Task ReceiveLoopAsync(Socket socket, IPEndPoint remoteTemplate, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult result;
                try
                {
                    result = await socket.ReceiveFromAsync(buffer.AsMemory(0, 4096), SocketFlags.None, remoteTemplate, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    // ICMP port-unreachable surfaces as ConnectionReset on Windows UDP sockets; keep receiving.
                    if (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                    {
                        continue;
                    }

                    continue;
                }

                var length = result.ReceivedBytes;
                if (length < 2)
                {
                    continue;
                }

                var id = BinaryPrimitives.ReadUInt16BigEndian(buffer);
                if (!_pending.TryGetValue(id, out var pending))
                {
                    continue;
                }

                if (!pending.Upstream.Equals(result.RemoteEndPoint))
                {
                    continue;
                }

                if (!DnsWire.TryParseUpstream(
                        buffer.AsSpan(0, length),
                        pending.Question,
                        id,
                        out var parsed,
                        out var mismatch,
                        out var error))
                {
                    if (mismatch)
                    {
                        continue;
                    }

                    pending.Tcs.TrySetResult(UpstreamReply.Failure(error));
                    continue;
                }

                if (parsed!.RCode is not (DnsWire.RCodeNoError or DnsWire.RCodeNxDomain))
                {
                    pending.Tcs.TrySetResult(UpstreamReply.Failure("rcode " + parsed.RCode));
                    continue;
                }

                var owned = ArrayPool<byte>.Shared.Rent(length);
                buffer.AsSpan(0, length).CopyTo(owned);
                var reply = new UpstreamReply
                {
                    Buffer = owned,
                    Length = length,
                    Parsed = parsed,
                };
                if (!pending.Tcs.TrySetResult(reply))
                {
                    reply.Dispose();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class Pending(IPEndPoint upstream, Question question)
    {
        public readonly IPEndPoint Upstream = upstream;
        public readonly Question Question = question;
        public readonly TaskCompletionSource<UpstreamReply> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
