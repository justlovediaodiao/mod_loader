# dnss

A Windows local DNS selector for NRPT-routed domains. Uses the system DNS
client's Name Resolution Policy Table (NRPT) to send only the configured
domains to dnss, resolves them through multiple upstream DNS servers, probes
candidate IP addresses on a per-domain TCP port, and returns the fastest
reachable address. This is intended to resolve to a correct result as far as
possible when DNS is polluted.

```mermaid
sequenceDiagram
    participant App as Application
    participant Win as Windows Resolver / NRPT
    participant Dnss as dnss
    participant Up as Upstream DNS
    participant Target as Candidate IP:port

    App->>Win: Query configured domain
    Win->>Dnss: Route via NRPT
    Dnss->>Up: Query all upstreams in parallel
    Up-->>Dnss: A/AAAA candidates
    Dnss->>Target: TCP probes in parallel
    Target-->>Dnss: Reachability and latency
    Dnss-->>Win: Fastest reachable IP
    Win-->>App: DNS response
```

## Build

Requires the .NET 10 SDK.

```powershell
dotnet publish dnss/Dnss.csproj -r win-x64 -o dist/dnss
```

`PublishAot` is enabled in `Dnss.csproj`, so the published output is a native
`dnss.exe` with no .NET runtime dependency.

## Configuration

`dnss.exe` reads `config.ini` from the directory containing `dnss.exe` by
default. Use `--config <path>` (or `-c <path>`) to select another file.
Relative `--config` paths are resolved against the current working directory.
A relative `log_file` is resolved against the directory containing the config
file, not the process working directory, so the service behaves the same
regardless of its startup directory.

Example `config.ini`:

```ini
[server]
listen=127.0.0.1:53
log_file=dnss.log
upstream_timeout_ms=500
probe_timeout_ms=500

[upstreams]
servers=223.5.5.5:53, 1.1.1.1:53

[domains]
example.com=443
api.example.com=8443
```

- `listen` must be a concrete local IPv4 or IPv6 address on port 53.
- `servers` is a comma-separated list of concrete upstream IP addresses and
  ports. Current system DNS servers are also used as upstreams (excluding the
  `listen` address).
- Domain names are exact, lowercase-normalized names without wildcards or a
  leading dot. Each value is the TCP port probed on the resolved IP addresses.
- `log_file` defaults to `dnss.log`. Both relative and absolute paths are
  supported. Startup fallback errors are written to `dnss.log` next to
  `dnss.exe`.
- `upstream_timeout_ms` defaults to 500 and `probe_timeout_ms` defaults to 500.

## Usage

Run `install`, `sync`, and `uninstall` from an elevated console (Run as
Administrator):

```powershell
dnss.exe install
dnss.exe sync
dnss.exe uninstall
```

- Run `install` the first time to register the `dnss` Windows service.
  It synchronizes NRPT rules with the config and starts the service. The
  absolute executable and config paths are stored in the service registration.
  If you move `dnss.exe` or `config.ini` to another location, run `install`
  again to update the service registration.
- `sync` updates the NRPT rules with the current config and restarts the
  service. Run `sync` after every config change.
- `uninstall` stops and removes the `dnss` service and removes NRPT rules
  created by dnss.
