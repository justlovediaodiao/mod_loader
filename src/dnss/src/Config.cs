using System.Globalization;
using System.Net;

namespace Dnss;

internal sealed record DomainRule(string Name, int Port);

internal sealed class Config
{
    public const int DefaultUpstreamTimeoutMs = 500;
    public const int DefaultProbeTimeoutMs = 500;
    public const int MinTimeoutMs = 1;
    public const int MaxTimeoutMs = 60_000;

    public required IPEndPoint Listen { get; init; }
    public required IReadOnlyList<IPEndPoint> Upstreams { get; init; }
    public required IReadOnlyList<DomainRule> Domains { get; init; }
    public required string LogFile { get; init; }
    public int UpstreamTimeoutMs { get; init; } = DefaultUpstreamTimeoutMs;
    public int ProbeTimeoutMs { get; init; } = DefaultProbeTimeoutMs;

    public static Config Load(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            throw new ConfigException($"cannot read config {path}: {ex.Message}");
        }

        if (text.StartsWith('\uFEFF'))
        {
            text = text[1..];
        }

        IPEndPoint? listen = null;
        string? logFile = null;
        int? upstreamTimeoutMs = null;
        int? probeTimeoutMs = null;
        var upstreams = new List<IPEndPoint>();
        var domains = new List<DomainRule>();
        var seenDomains = new HashSet<string>(StringComparer.Ordinal);
        string? section = null;

        using var reader = new StringReader(text);
        var lineNo = 0;
        while (reader.ReadLine() is { } raw)
        {
            lineNo++;
            var line = raw.Trim();
            var cut = line.IndexOfAny([';', '#']);
            if (cut >= 0)
            {
                line = line[..cut].TrimEnd();
            }

            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var name = line[1..^1].Trim().ToLowerInvariant();
                if (name.Length == 0)
                {
                    throw new ConfigException($"line {lineNo}: empty section name");
                }

                if (name is not ("server" or "upstreams" or "domains"))
                {
                    throw new ConfigException($"line {lineNo}: unknown section [{name}]");
                }

                section = name;
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq < 0)
            {
                throw new ConfigException($"line {lineNo}: expected key=value");
            }

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (section is null)
            {
                throw new ConfigException($"line {lineNo}: key outside any section");
            }

            switch (section)
            {
                case "server":
                    switch (key.ToLowerInvariant())
                    {
                        case "listen":
                            if (listen is not null)
                            {
                                throw new ConfigException($"line {lineNo}: duplicate listen");
                            }

                            if (!TryParseEndpoint(value, out var listenEndpoint))
                            {
                                throw new ConfigException($"line {lineNo}: invalid listen address '{value}'");
                            }

                            if (listenEndpoint.Port != 53)
                            {
                                throw new ConfigException($"line {lineNo}: listen port must be 53 (NRPT is fixed to 53)");
                            }

                            if (IsUnspecified(listenEndpoint.Address))
                            {
                                throw new ConfigException($"line {lineNo}: listen must be a concrete local IP, not '{value}'");
                            }

                            listen = listenEndpoint;
                            break;
                        case "log_file":
                            if (value.Length == 0)
                            {
                                throw new ConfigException($"line {lineNo}: empty log_file");
                            }

                            logFile = value;
                            break;
                        case "upstream_timeout_ms":
                            if (upstreamTimeoutMs is not null)
                            {
                                throw new ConfigException($"line {lineNo}: duplicate upstream_timeout_ms");
                            }

                            upstreamTimeoutMs = ParseTimeout("upstream_timeout_ms", value, lineNo);
                            break;
                        case "probe_timeout_ms":
                            if (probeTimeoutMs is not null)
                            {
                                throw new ConfigException($"line {lineNo}: duplicate probe_timeout_ms");
                            }

                            probeTimeoutMs = ParseTimeout("probe_timeout_ms", value, lineNo);
                            break;
                        default:
                            throw new ConfigException($"line {lineNo}: unknown key '{key}' in [server]");
                    }
                    break;

                case "upstreams":
                    if (!key.Equals("servers", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ConfigException($"line {lineNo}: unknown key '{key}' in [upstreams]");
                    }

                    foreach (var part in value.Split(','))
                    {
                        var item = part.Trim();
                        if (item.Length == 0)
                        {
                            continue;
                        }

                        if (!TryParseEndpoint(item, out var upstream))
                        {
                            throw new ConfigException($"line {lineNo}: invalid upstream '{item}'");
                        }

                        if (upstream.Port == 0)
                        {
                            throw new ConfigException($"line {lineNo}: invalid upstream port in '{item}'");
                        }

                        if (IsUnspecified(upstream.Address))
                        {
                            throw new ConfigException($"line {lineNo}: upstream must be a concrete IP, not '{item}'");
                        }

                        upstreams.Add(upstream);
                    }
                    break;

                case "domains":
                    string name;
                    try
                    {
                        name = NormalizeDomain(key);
                    }
                    catch (FormatException ex)
                    {
                        throw new ConfigException($"line {lineNo}: invalid domain '{key}': {ex.Message}");
                    }

                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
                    {
                        throw new ConfigException($"line {lineNo}: invalid port '{value}' for {name}");
                    }

                    if (port is < 1 or > 65535)
                    {
                        throw new ConfigException($"line {lineNo}: port must be 1-65535 for {name}");
                    }

                    if (!seenDomains.Add(name))
                    {
                        throw new ConfigException($"line {lineNo}: duplicate domain '{name}'");
                    }

                    domains.Add(new DomainRule(name, port));
                    break;
            }
        }

        if (listen is null)
        {
            throw new ConfigException("missing [server] listen");
        }

        if (upstreams.Count == 0)
        {
            throw new ConfigException("no upstreams configured in [upstreams] servers");
        }

        if (domains.Count == 0)
        {
            throw new ConfigException("no domains configured in [domains]");
        }

        var fullPath = Path.GetFullPath(path);
        var baseDir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        var logPath = logFile ?? "dnss.log";
        var resolvedLog = Path.IsPathFullyQualified(logPath) ? logPath : Path.Combine(baseDir, logPath);

        return new Config
        {
            Listen = listen,
            Upstreams = upstreams,
            Domains = domains,
            LogFile = Path.GetFullPath(resolvedLog),
            UpstreamTimeoutMs = upstreamTimeoutMs ?? DefaultUpstreamTimeoutMs,
            ProbeTimeoutMs = probeTimeoutMs ?? DefaultProbeTimeoutMs,
        };
    }

    private static int ParseTimeout(string key, string value, int lineNo)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
        {
            throw new ConfigException($"line {lineNo}: invalid {key} '{value}'");
        }

        if (ms is < MinTimeoutMs or > MaxTimeoutMs)
        {
            throw new ConfigException($"line {lineNo}: {key} must be {MinTimeoutMs}-{MaxTimeoutMs}");
        }

        return ms;
    }

    public static string NormalizeDomain(string s)
    {
        var d = s.Trim().TrimEnd('.').ToLowerInvariant();
        if (d.Length == 0)
        {
            throw new FormatException("empty domain");
        }

        if (d.Length > 253)
        {
            throw new FormatException("domain too long");
        }

        if (d[0] == '.')
        {
            throw new FormatException("leading dot is not allowed (exact names only)");
        }

        foreach (var label in d.Split('.'))
        {
            if (label.Length == 0)
            {
                throw new FormatException("empty label");
            }

            if (label.Length > 63)
            {
                throw new FormatException("label too long");
            }

            foreach (var c in label)
            {
                if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
                {
                    throw new FormatException($"invalid character '{c}' (wildcards are not supported)");
                }
            }
        }

        return d;
    }

    private static bool TryParseEndpoint(string text, out IPEndPoint endpoint)
    {
        endpoint = null!;
        string ipPart;
        string portPart;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close < 2 || close + 2 > text.Length || text[close + 1] != ':')
            {
                return false;
            }

            ipPart = text[1..close];
            portPart = text[(close + 2)..];
        }
        else
        {
            var colon = text.LastIndexOf(':');
            if (colon <= 0 || text.IndexOf(':') != colon)
            {
                return false;
            }

            ipPart = text[..colon];
            portPart = text[(colon + 1)..];
        }

        if (!IPAddress.TryParse(ipPart, out var ip)
            || !ushort.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            return false;
        }

        endpoint = new IPEndPoint(ip, port);
        return true;
    }

    private static bool IsUnspecified(IPAddress address)
        => address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
}

internal sealed class ConfigException(string message) : Exception(message);
