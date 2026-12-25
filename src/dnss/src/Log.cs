using System.Globalization;
using System.Text;

namespace Dnss;

/// <summary>Append-only key=value log.</summary>
internal sealed class Logger : IDisposable
{
    private readonly string _path;
    private readonly Lock _lock = new();
    private StreamWriter? _writer;

    public Logger(string path)
    {
        _path = path;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            _writer = Open(path);
        }
        catch (Exception ex)
        {
            throw new ConfigException($"cannot open log file {path}: {ex.Message}");
        }
    }

    public void Write(string fields)
    {
        var line = "ts=" + Timestamp() + " " + fields + "\n";
        lock (_lock)
        {
            if (_writer is null)
            {
                Reopen();
            }

            if (_writer is null)
            {
                return;
            }

            try
            {
                _writer.Write(line);
                _writer.Flush();
            }
            catch (Exception)
            {
                // Logging must never take the DNS server down.
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try
            {
                _writer?.Dispose();
            }
            catch (Exception)
            {
                // Best effort.
            }

            _writer = null;
        }
    }

    internal static string Timestamp()
        => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Best-effort log before a config/log path is known (startup errors).</summary>
    public static void Fallback(string message)
    {
        var line = $"ts={Timestamp()} event=error msg={LogText.Quote(message)}";
        Console.Error.WriteLine(line);
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "dnss.log");
            File.AppendAllText(path, line + "\n", new UTF8Encoding(false));
        }
        catch
        {
            // ignore
        }
    }

    private StreamWriter Open(string path)
    {
        var stream = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        return new StreamWriter(stream, new UTF8Encoding(false))
        {
            AutoFlush = false,
            NewLine = "\n",
        };
    }

    private void Reopen()
    {
        try
        {
            _writer = Open(_path);
        }
        catch (Exception)
        {
            _writer = null;
        }
    }
}

internal static class LogText
{
    /// <summary>Quote and escape an untrusted value so it cannot inject log lines or fields.</summary>
    public static string Quote(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20 || c == 0x7f)
                    {
                        sb.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    public static string Inline(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            sb.Append(c < 0x20 || c == 0x7f || c == '"' || c == '\\' ? ' ' : c);
        }
        return sb.ToString();
    }
}
