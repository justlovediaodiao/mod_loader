using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace Dnss;

internal sealed class DnsStartupException(string message) : Exception(message);

internal sealed class DnsServer
{
    private readonly Config _config;
    private readonly IPEndPoint? _listenOverride;
    private readonly Dictionary<string, int> _rules;
    private readonly ResponseCache _cache = new();
    private readonly ConcurrentDictionary<QueryKey, Flight> _flights = new();
    private readonly Prober _prober;
    private readonly bool _includeSystemDns;
    private readonly TaskCompletionSource<IPEndPoint> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DnsServer(Config config, IPEndPoint? listenOverride = null, bool includeSystemDns = true)
    {
        _config = config;
        _listenOverride = listenOverride;
        _includeSystemDns = includeSystemDns;
        _rules = new Dictionary<string, int>(config.Domains.Count, StringComparer.Ordinal);
        foreach (var rule in config.Domains)
        {
            _rules[rule.Name] = rule.Port;
        }

        _prober = new Prober(TimeSpan.FromMilliseconds(config.ProbeTimeoutMs));
    }

    public Task<IPEndPoint> WaitStartedAsync(CancellationToken ct = default)
        => _started.Task.WaitAsync(ct);

    public async Task RunAsync(CancellationToken ct)
    {
        var listen = _listenOverride ?? _config.Listen;
        try
        {
            using var logger = new Logger(_config.LogFile);
            using var socket = new Socket(listen.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(listen);
            }
            catch (Exception ex)
            {
                var message = $"cannot bind {listen}: {ex.Message}";
                logger.Write($"event=error msg={LogText.Quote(message)}");
                throw new DnsStartupException(message);
            }

            var bound = (IPEndPoint)socket.LocalEndPoint!;
            var domainList = string.Join(",", _config.Domains.Select(d => $"{d.Name}:{d.Port.ToString(CultureInfo.InvariantCulture)}"));
            await using var resolver = new UpstreamResolver(
                _config.Upstreams,
                TimeSpan.FromMilliseconds(_config.UpstreamTimeoutMs),
                _includeSystemDns ? listen.Address : null);
            var upstreamList = string.Join(",", resolver.Upstreams.Select(u => u.ToString()));
            logger.Write($"event=start listen={bound} upstreams=[{upstreamList}] domains=[{domainList}]");
            _started.TrySetResult(bound);

            var channel = Channel.CreateBounded<QueryJob>(new BoundedChannelOptions(256)
            {
                SingleReader = false,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
            var workerCount = Math.Clamp(Environment.ProcessorCount * 4, 8, 64);
            var workers = new Task[workerCount];
            for (var i = 0; i < workers.Length; i++)
            {
                workers[i] = WorkerAsync(channel.Reader, socket, logger, resolver, ct);
            }

            try
            {
                await ReceiveLoopAsync(socket, channel.Writer, logger, ct).ConfigureAwait(false);
            }
            finally
            {
                channel.Writer.TryComplete();
                try
                {
                    await Task.WhenAll(workers).ConfigureAwait(false);
                }
                catch
                {
                    // Shutdown.
                }

                logger.Write("event=stop");
            }
        }
        catch (Exception ex)
        {
            _started.TrySetException(ex);
            throw;
        }
    }

    private async Task ReceiveLoopAsync(
        Socket socket,
        ChannelWriter<QueryJob> writer,
        Logger logger,
        CancellationToken ct)
    {
        var listen = (IPEndPoint)socket.LocalEndPoint!;
        var template = new IPEndPoint(listen.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult result;
                try
                {
                    result = await socket.ReceiveFromAsync(buffer.AsMemory(0, 4096), SocketFlags.None, template, ct)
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

                    if (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                    {
                        continue;
                    }

                    logger.Write($"event=recv_error err={LogText.Quote(ex.Message)}");
                    try
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }

                var started = Stopwatch.GetTimestamp();
                if (result.RemoteEndPoint is not IPEndPoint client)
                {
                    continue;
                }

                if (!DnsWire.TryParseQuery(buffer.AsSpan(0, result.ReceivedBytes), out var question, out var error))
                {
                    logger.Write(
                        $"client={client} action=drop reason=invalid_query err={LogText.Quote(error)} total_ms={Ms(started)}");
                    continue;
                }

                if (!_rules.TryGetValue(question!.Name, out var port))
                {
                    logger.Write(
                        $"client={client} qname={LogText.Quote(question.Name)} qtype={DnsWire.QTypeName(question.Type)} action=drop reason=not_in_rules total_ms={Ms(started)}");
                    continue;
                }

                try
                {
                    await writer.WriteAsync(new QueryJob(question, client, port, started), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task WorkerAsync(
        ChannelReader<QueryJob> reader,
        Socket socket,
        Logger logger,
        UpstreamResolver resolver,
        CancellationToken ct)
    {
        try
        {
            await foreach (var job in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await ProcessAsync(job, socket, logger, resolver, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.Write($"event=error msg={LogText.Quote("query: " + ex.Message)}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown.
        }
    }

    private async Task ProcessAsync(
        QueryJob job,
        Socket socket,
        Logger logger,
        UpstreamResolver resolver,
        CancellationToken ct)
    {
        var question = job.Question;
        var client = job.Client;
        var key = new QueryKey(question.Name, question.Type);

        if (_cache.TryGet(key, out var cached, out var cacheTtl))
        {
            await SendTemplateAsync(cached, question, client, socket, ct).ConfigureAwait(false);
            LogQuery(logger, client, question, $"action=cache ttl={cacheTtl} total_ms={Ms(job.StartedAt)}");
            return;
        }

        Flight? flight = null;
        var leader = false;
        while (true)
        {
            if (_flights.TryGetValue(key, out var existing))
            {
                flight = existing;
                break;
            }

            var candidate = new Flight();
            if (_flights.TryAdd(key, candidate))
            {
                flight = candidate;
                leader = true;
                break;
            }
        }

        if (!leader)
        {
            CachedResponse? shared;
            try
            {
                shared = await flight.Tcs.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }

            if (shared is not null)
            {
                var remaining = await SendTemplateAsync(shared, question, client, socket, ct).ConfigureAwait(false);
                LogQuery(logger, client, question,
                    $"action=cache reason=coalesced ttl={remaining} total_ms={Ms(job.StartedAt)}");
            }
            else
            {
                await SendServfailAsync(question, client, socket, ct).ConfigureAwait(false);
                LogQuery(logger, client, question,
                    $"action=servfail reason=shared_failure total_ms={Ms(job.StartedAt)}");
            }
            return;
        }

        CachedResponse? response = null;
        string detail;
        var canceled = false;
        try
        {
            var isAddress = question.Type is DnsWire.TypeA or DnsWire.TypeAaaa;
            var computed = await ComputeAsync(question, job.ProbePort, isAddress, logger, resolver, ct).ConfigureAwait(false);
            response = computed.Response;
            detail = computed.Detail;
            if (response is { Lifetime: > 0 })
            {
                _cache.Put(key, response);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            response = null;
            detail = "reason=cancelled";
            canceled = true;
        }
        catch (Exception ex)
        {
            response = null;
            detail = $"reason=internal_error err={LogText.Quote(ex.Message)}";
            logger.Write($"event=error msg={LogText.Quote("query: " + ex.Message)}");
        }
        finally
        {
            flight.Tcs.TrySetResult(response);
            _flights.TryRemove(KeyValuePair.Create(key, flight));
        }

        if (canceled)
        {
            return;
        }

        if (response is not null)
        {
            await SendTemplateAsync(response, question, client, socket, ct).ConfigureAwait(false);
            LogQuery(logger, client, question, $"{detail} total_ms={Ms(job.StartedAt)}");
        }
        else
        {
            await SendServfailAsync(question, client, socket, ct).ConfigureAwait(false);
            LogQuery(logger, client, question, $"action=servfail {detail} total_ms={Ms(job.StartedAt)}");
        }
    }

    private async Task<Computed> ComputeAsync(
        Question question,
        int probePort,
        bool isAddress,
        Logger logger,
        UpstreamResolver resolver,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var upstreamStarted = Stopwatch.GetTimestamp();

        var results = await resolver.QueryAllAsync(question, ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var replies = new List<UpstreamResult>(results.Length);
            var errors = new List<(string Upstream, string Error)>();
            foreach (var result in results)
            {
                if (result.Reply is not null)
                {
                    replies.Add(result);
                }
                else
                {
                    errors.Add((result.Upstream, result.Error ?? "unknown"));
                }
            }

            LogUpstreamErrors(logger, question, errors);
            var upstreamMs = Ms(upstreamStarted);
            if (replies.Count == 0)
            {
                ct.ThrowIfCancellationRequested();
                return new Computed(null, $"reason=no_upstream upstream_ms={upstreamMs}");
            }

            replies.Sort(static (a, b) => a.CompletedAt.CompareTo(b.CompletedAt));
            if (!isAddress)
            {
                foreach (var result in replies)
                {
                    var reply = result.Reply!;
                    var parsed = reply.Parsed!;
                    if (parsed.RCode != DnsWire.RCodeNoError || parsed.Answers.Length == 0)
                    {
                        continue;
                    }

                    var template = CachedResponse.FromRaw(question, parsed, reply.Buffer.AsSpan(0, reply.Length));
                    return new Computed(template,
                        $"action=pass upstream={result.Upstream} rcode={parsed.RCode} ttl={template.Lifetime} upstream_ms={upstreamMs}");
                }

                var fastest = replies[0];
                var fastestReply = fastest.Reply!;
                var fastestParsed = fastestReply.Parsed!;
                var fastestTemplate = CachedResponse.FromRaw(question, fastestParsed, fastestReply.Buffer.AsSpan(0, fastestReply.Length));
                return new Computed(fastestTemplate,
                    $"action=negative rcode={fastestParsed.RCode} ttl={fastestTemplate.Lifetime} upstream={fastest.Upstream} upstream_ms={upstreamMs}");
            }

            var candidates = new List<Candidate>();
            var seen = new HashSet<IPAddress>();
            foreach (var result in replies)
            {
                var parsed = result.Reply!.Parsed!;
                if (parsed.RCode != DnsWire.RCodeNoError)
                {
                    continue;
                }

                var answers = parsed.Answers;
                for (var i = 0; i < answers.Length; i++)
                {
                    var record = answers[i];
                    if (record.Type != question.Type
                        || record.Class != DnsWire.ClassIn
                        || record.Address is null
                        || !IsOwnerReachable(question.Name, record.Owner, answers))
                    {
                        continue;
                    }

                    if (seen.Add(record.Address))
                    {
                        candidates.Add(new Candidate(record.Address, result, i));
                    }
                }
            }

            if (candidates.Count == 0)
            {
                ct.ThrowIfCancellationRequested();
                var first = replies[0];
                var firstReply = first.Reply!;
                var firstParsed = firstReply.Parsed!;
                var template = CachedResponse.FromRaw(question, firstParsed, firstReply.Buffer.AsSpan(0, firstReply.Length));
                return new Computed(template,
                    $"action=negative rcode={firstParsed.RCode} ttl={template.Lifetime} upstream={first.Upstream} upstream_ms={upstreamMs}");
            }

            var ips = new IPAddress[candidates.Count];
            for (var i = 0; i < candidates.Count; i++)
            {
                ips[i] = candidates[i].Address;
            }

            var probeStarted = Stopwatch.GetTimestamp();
            var probeResults = await _prober.ProbeAllAsync(ips, probePort, ct).ConfigureAwait(false);
            var probeMs = Ms(probeStarted);
            ct.ThrowIfCancellationRequested();

            var best = -1;
            var bestMs = double.MaxValue;
            for (var i = 0; i < probeResults.Length; i++)
            {
                if (probeResults[i].Success && probeResults[i].Milliseconds < bestMs)
                {
                    best = i;
                    bestMs = probeResults[i].Milliseconds;
                }
            }

            var candidatesText = string.Join(",", ips.Select(ip => ip.ToString()));
            var probesText = FormatProbes(ips, probePort, probeResults);
            if (best < 0)
            {
                return new Computed(null,
                    $"reason=all_probes_failed port={probePort} cands=[{candidatesText}] probes=[{probesText}] upstream_ms={upstreamMs} probe_ms={probeMs}");
            }

            var chosen = candidates[best];
            var chosenReply = chosen.Result.Reply!;
            var chosenParsed = chosenReply.Parsed!;
            if (!DnsWire.TryBuildProbeResponse(
                    question,
                    chosenParsed,
                    chosenReply.Buffer.AsSpan(0, chosenReply.Length),
                    chosen.AnswerIndex,
                    out var bytes,
                    out var ttlFields,
                    out var buildError))
            {
                return new Computed(null, $"reason=build_failed err={LogText.Quote(buildError)}");
            }

            var chosenTtl = chosenParsed.Answers[chosen.AnswerIndex].Ttl;
            var built = CachedResponse.FromBuilt(bytes, ttlFields, question, chosenTtl);
            return new Computed(built,
                $"action=serve port={probePort} upstream={chosen.Result.Upstream} cands=[{candidatesText}] probes=[{probesText}] pick={chosen.Address} ttl={built.Lifetime} upstream_ms={upstreamMs} probe_ms={probeMs}");
        }
        finally
        {
            foreach (var result in results)
            {
                result.Reply?.Dispose();
            }
        }
    }

    private static bool IsOwnerReachable(string qname, string owner, DnsRecord[] answers)
    {
        var current = qname;
        for (var hops = 0; ; hops++)
        {
            if (current.Equals(owner, StringComparison.Ordinal))
            {
                return true;
            }

            if (hops >= DnsWire.MaxCnameHops
                || !DnsWire.TryFindCname(answers, current, out var cname))
            {
                return false;
            }

            current = cname.CnameTarget!;
        }
    }

    private static string FormatProbes(IPAddress[] ips, int port, ProbeResult[] results)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < ips.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(ips[i]).Append(':').Append(port.ToString(CultureInfo.InvariantCulture)).Append('=');
            var result = results[i];
            if (result.Success)
            {
                sb.Append("ok/").Append(result.Milliseconds.ToString("0.0", CultureInfo.InvariantCulture)).Append("ms");
            }
            else
            {
                sb.Append("fail(").Append(LogText.Inline(result.Error)).Append(')');
            }
        }

        return sb.ToString();
    }

    private static void LogUpstreamErrors(
        Logger logger,
        Question question,
        List<(string Upstream, string Error)> errors)
    {
        foreach (var (upstream, error) in errors)
        {
            logger.Write(
                $"event=upstream_error upstream={upstream} qname={LogText.Quote(question.Name)} qtype={DnsWire.QTypeName(question.Type)} err={LogText.Quote(error)}");
        }
    }

    private static void LogQuery(Logger logger, IPEndPoint client, Question question, string fields)
        => logger.Write(
            $"client={client} qname={LogText.Quote(question.Name)} qtype={DnsWire.QTypeName(question.Type)} {fields}");

    private static string Ms(long started)
        => Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture);

    private static async Task<uint> SendTemplateAsync(
        CachedResponse response,
        Question question,
        IPEndPoint client,
        Socket socket,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(response.Length, 512));
        try
        {
            var remaining = response.Write(question, buffer);
            await socket.SendToAsync(buffer.AsMemory(0, response.Length), SocketFlags.None, client, ct).ConfigureAwait(false);
            return remaining;
        }
        catch (SocketException)
        {
            return 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task SendServfailAsync(Question question, IPEndPoint client, Socket socket, CancellationToken ct)
    {
        var length = 12 + question.Wire.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(length, 512));
        try
        {
            var written = DnsWire.BuildServfail(buffer, question);
            await socket.SendToAsync(buffer.AsMemory(0, written), SocketFlags.None, client, ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            // Client gone.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private readonly record struct QueryJob(Question Question, IPEndPoint Client, int ProbePort, long StartedAt);

    private readonly record struct Computed(CachedResponse? Response, string Detail);

    private readonly record struct Candidate(IPAddress Address, UpstreamResult Result, int AnswerIndex);

    private sealed class Flight
    {
        public readonly TaskCompletionSource<CachedResponse?> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
