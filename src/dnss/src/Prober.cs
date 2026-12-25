using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Dnss;

internal readonly record struct ProbeResult(bool Success, double Milliseconds, string Error)
{
    public static ProbeResult Ok(double ms) => new(true, ms, "");
    public static ProbeResult Fail(string error) => new(false, 0, error);
}

internal sealed class Prober
{
    public const int MaxConcurrency = 64;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(MaxConcurrency, MaxConcurrency);

    public Prober(TimeSpan timeout)
    {
        _timeout = timeout;
    }

    public async Task<ProbeResult[]> ProbeAllAsync(IReadOnlyList<IPAddress> addresses, int port, CancellationToken ct)
    {
        var results = new ProbeResult[addresses.Count];
        if (addresses.Count == 0)
        {
            return results;
        }

        // At most MaxConcurrency worker tasks, regardless of candidate count.
        var workerCount = Math.Min(addresses.Count, MaxConcurrency);
        var state = new ProbeState(addresses, port, results);
        var workers = new Task[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            workers[i] = WorkerAsync(state, ct);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return results;
    }

    private async Task WorkerAsync(ProbeState state, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var index = Interlocked.Increment(ref state.Next);
            if (index >= state.Addresses.Count)
            {
                return;
            }

            state.Results[index] = await ProbeOneAsync(state.Addresses[index], state.Port, ct).ConfigureAwait(false);
        }
    }

    private sealed class ProbeState(IReadOnlyList<IPAddress> addresses, int port, ProbeResult[] results)
    {
        public readonly IReadOnlyList<IPAddress> Addresses = addresses;
        public readonly int Port = port;
        public readonly ProbeResult[] Results = results;
        public int Next = -1;
    }

    private async Task<ProbeResult> ProbeOneAsync(IPAddress address, int port, CancellationToken ct)
    {
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_timeout);
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token).ConfigureAwait(false);
                    var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    return ProbeResult.Ok(ms);
                }
                catch (OperationCanceledException)
                {
                    return ProbeResult.Fail(ct.IsCancellationRequested ? "cancelled" : "timeout");
                }
                catch (SocketException ex)
                {
                    return ProbeResult.Fail(ex.SocketErrorCode.ToString());
                }
                catch (Exception ex)
                {
                    return ProbeResult.Fail(ex.Message);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return ProbeResult.Fail("cancelled");
        }
    }
}
