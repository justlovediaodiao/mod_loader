using System.Diagnostics;
using System.Text;

namespace Dnss;

internal static class Cli
{
    private const string ServiceName = "dnss";

    public static int Run(string[] args)
    {
        string? command = null;
        string? configArg = null;
        string? exeArg = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h" or "--help":
                    PrintUsage();
                    return 0;
                case "-c" or "--config":
                    if (++i >= args.Length)
                    {
                        return UsageError($"{arg} requires a path");
                    }

                    configArg = args[i];
                    break;
                case "-e" or "--exe":
                    if (++i >= args.Length)
                    {
                        return UsageError($"{arg} requires a path");
                    }

                    exeArg = args[i];
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        return UsageError($"unknown option '{arg}'");
                    }

                    if (command is not null)
                    {
                        return UsageError($"unexpected argument '{arg}'");
                    }

                    command = arg.ToLowerInvariant();
                    break;
            }
        }

        if (command is null or "help")
        {
            PrintUsage();
            return 0;
        }

        try
        {
            var configPath = Path.GetFullPath(
                configArg ?? Path.Combine(AppContext.BaseDirectory, "config.ini"));
            if (command is "install" or "sync" or "uninstall" && !IsAdmin())
            {
                throw new Exception("This command must be run from an elevated console (Run as Administrator).");
            }

            switch (command)
            {
                case "install":
                    Install(configPath, exeArg);
                    return 0;
                case "sync":
                    SyncNrpt(Config.Load(configPath));
                    StartOrRestartService(configPath);
                    return 0;
                case "uninstall":
                    Uninstall();
                    return 0;
                default:
                    return UsageError($"unknown command '{command}'");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("dnss: " + ex.Message);
            return 1;
        }
    }

    private static int UsageError(string message)
    {
        Console.Error.WriteLine("dnss: " + message);
        PrintUsage(Console.Error);
        return 1;
    }

    private static void PrintUsage(TextWriter? output = null)
    {
        var w = output ?? Console.Out;
        w.WriteLine("Usage: dnss <command> [options]");
        w.WriteLine();
        w.WriteLine("  install      install the service if missing, sync NRPT, then start/restart it");
        w.WriteLine("  sync         sync NRPT rules with the config and restart the service");
        w.WriteLine("  uninstall    stop/remove the Windows service, remove owned NRPT rules");
        w.WriteLine("  help         show this help");
        w.WriteLine();
        w.WriteLine("Options: --config <path>  --exe <path>  -h/--help");
    }

    private static bool IsAdmin()
        => Ps("if ((New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { '1' } else { '0' }").Trim() == "1";

    private static void Install(string configPath, string? exeArg)
    {
        var exe = Path.GetFullPath(exeArg ?? Environment.ProcessPath!);
        var config = Config.Load(configPath);

        var binPath = $"\"{exe}\" --service --config \"{configPath}\"";
        if (ServiceExists())
        {
            StopService();
            Ps("""
                $svc = Get-CimInstance Win32_Service -Filter "Name='dnss'"
                if ($null -eq $svc) { throw "Service 'dnss' not found" }
                $r = Invoke-CimMethod -InputObject $svc -MethodName Change -Arguments @{ PathName = $env:BIN }
                if ($r.ReturnValue -ne 0) { throw "failed to update service path ($($r.ReturnValue))" }
                """, ("BIN", binPath));
            Console.WriteLine($"Service '{ServiceName}' registration updated.");
            Console.WriteLine($"  binPath: {binPath}");
        }
        else
        {
            Ps("New-Service -Name dnss -BinaryPathName $env:BIN -DisplayName 'dnss (local DNS selector)' -StartupType Automatic | Out-Null",
                ("BIN", binPath));
            Console.WriteLine($"Service '{ServiceName}' registered.");
            Console.WriteLine($"  binPath: {binPath}");
        }

        SyncNrpt(config);
        StartOrRestartService(configPath);
        Console.WriteLine($"Service '{ServiceName}' is running.");
    }

    private static void Uninstall()
    {
        if (ServiceExists())
        {
            Console.WriteLine($"Stopping service '{ServiceName}'...");
            StopService();
            DeleteService();
            WaitServiceDeleted();
        }
        else
        {
            Console.WriteLine($"Service '{ServiceName}' is not installed.");
        }

        var count = 0;
        foreach (var (name, display, ns, _) in GetOwnedRules())
        {
            Ps("Remove-DnsClientNrptRule -Name $env:RULE -Force", ("RULE", name));
            Console.WriteLine($"NRPT remove: {display} (namespace={ns})");
            count++;
        }

        Console.WriteLine($"Removed {count} NRPT rule(s) owned by dnss.");
    }

    private static void SyncNrpt(Config config)
    {
        var ip = config.Listen.Address.ToString();
        var domains = config.Domains.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var keep = new HashSet<string>(StringComparer.Ordinal);
        int added = 0, removed = 0;

        foreach (var (name, display, nsCsv, srvCsv) in GetOwnedRules())
        {
            var domain = display.StartsWith("dnss:", StringComparison.OrdinalIgnoreCase)
                ? display[5..].TrimEnd('.').ToLowerInvariant()
                : "";
            var namespaces = nsCsv
                .Split(',', StringSplitOptions.TrimEntries)
                .Select(s => s.TrimEnd('.').ToLowerInvariant())
                .ToArray();
            var servers = srvCsv.Split(',', StringSplitOptions.TrimEntries);
            var sameNamespace = namespaces.Length == 1 && namespaces[0] == domain;
            var sameIp = servers.Length == 1
                && servers[0].Equals(ip, StringComparison.OrdinalIgnoreCase);
            var isCurrent = domains.Contains(domain)
                && sameNamespace
                && sameIp
                && keep.Add(domain);
            if (!isCurrent)
            {
                Ps("Remove-DnsClientNrptRule -Name $env:RULE -Force", ("RULE", name));
                Console.WriteLine($"NRPT remove: {display} (namespace={nsCsv}, servers={srvCsv})");
                removed++;
            }
        }

        foreach (var rule in config.Domains)
        {
            if (keep.Contains(rule.Name))
            {
                continue;
            }

            Ps("Add-DnsClientNrptRule -Namespace $env:D -NameServers $env:IP -DisplayName ('dnss:' + $env:D) -Comment 'dnss'",
                ("D", rule.Name), ("IP", ip));
            Console.WriteLine($"NRPT add: {rule.Name} -> {ip}");
            added++;
        }

        Console.WriteLine($"NRPT sync done: added={added} removed={removed} unchanged={keep.Count} (server={ip})");
    }

    private static List<(string Name, string Display, string Namespace, string Servers)> GetOwnedRules()
    {
        var output = Ps("""
            Get-DnsClientNrptRule | Where-Object {
                ([string]$_.DisplayName) -like 'dnss:*' -and ([string]$_.Comment) -eq 'dnss'
            } | ForEach-Object {
                $ns = (@($_.Namespace) | ForEach-Object { [string]$_ }) -join ','
                $srv = (@($_.NameServers) | ForEach-Object { [string]$_ }) -join ','
                '{0}|{1}|{2}|{3}' -f [string]$_.Name, [string]$_.DisplayName, $ns, $srv
            }
            """);
        var rules = new List<(string, string, string, string)>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('|');
            if (parts.Length == 4)
            {
                rules.Add((parts[0], parts[1], parts[2], parts[3]));
            }
        }

        return rules;
    }

    private static bool ServiceExists()
        => Ps("if (Get-Service -Name dnss -ErrorAction SilentlyContinue) { '1' } else { '0' }").Trim() == "1";

    private static void StopService()
        => Ps("""
            $s = Get-Service -Name dnss -ErrorAction SilentlyContinue
            if ($null -ne $s -and $s.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
                Stop-Service -Name dnss -Force -ErrorAction SilentlyContinue
                $s.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(10))
            }
            """);

    private static void DeleteService()
        => Ps("""
            & sc.exe delete dnss
            if ($LASTEXITCODE -ne 0) { throw "sc.exe delete 'dnss' failed ($LASTEXITCODE)" }
            """);

    private static void WaitServiceDeleted()
        => Ps("""
            for ($i = 0; $i -lt 50; $i++) {
                if ($null -eq (Get-Service -Name dnss -ErrorAction SilentlyContinue)) { exit 0 }
                Start-Sleep -Milliseconds 200
            }
            throw "Service 'dnss' still exists after delete"
            """);

    private static void StartOrRestartService(string configPath)
        => Ps("""
            try {
                $s = Get-Service -Name dnss -ErrorAction Stop
                if ($s.Status -eq [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
                    Start-Service -Name dnss -ErrorAction Stop
                } else {
                    Restart-Service -Name dnss -Force -ErrorAction Stop
                }
                Start-Sleep -Milliseconds 500
                $s = Get-Service -Name dnss -ErrorAction Stop
                if ($s.Status -ne 'Running') { throw 'service is not running' }
            } catch {
                throw "Service 'dnss' did not stay running; check log_file from $env:DNSS_CONFIG (or dnss.log next to dnss.exe). ($($_.Exception.Message))"
            }
            """, ("DNSS_CONFIG", configPath));

    private static string Ps(string body, params (string Key, string Value)[] env)
    {
        var script =
            "$ErrorActionPreference = 'Stop'\n" +
            "$ProgressPreference = 'SilentlyContinue'\n" +
            "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n" +
            "try {\n" + body + "\n} catch {\n[Console]::Error.WriteLine($_.Exception.Message)\nexit 1\n}";
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
                 {
                     "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
                 })
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in env)
        {
            psi.Environment[key] = value;
        }

        using var process = Process.Start(psi) ?? throw new Exception("failed to start powershell.exe");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
            throw new Exception(string.IsNullOrEmpty(detail) ? $"powershell exited {process.ExitCode}" : detail);
        }

        return stdout;
    }
}
