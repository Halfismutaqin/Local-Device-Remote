using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Validation;

namespace RemoteDesk.Network.Discovery;

/// <summary>
/// Fast, 100% offline LAN IPv4 subnet scanner (similar to Advanced IP Scanner / CEK IP).
/// Uses parallel ICMP Ping + Windows Layer-2 SendARP (finds PCs even when ICMP is blocked by Firewall)
/// + TCP LDR port probe + Reverse DNS hostname resolution.
/// </summary>
public sealed class LanSubnetScanner : ILanSubnetScanner
{
    public const int MaxHostsPerScan = 1024;
    private const int MaxConcurrency = 64;
    private const int PingTimeoutMs = 450;
    private const int TcpProbeTimeoutMs = 350;
    private const int ReverseDnsTimeoutMs = 500;

    private readonly INetworkInterfaceService _networkService;
    private readonly ILogger<LanSubnetScanner> _logger;

    public LanSubnetScanner(
        INetworkInterfaceService networkService,
        ILogger<LanSubnetScanner> logger)
    {
        _networkService = networkService;
        _logger = logger;
    }

    public (string StartIp, string EndIp) GetDefaultRangeForAdapter(string localIp, string subnetMask)
    {
        if (!IPAddress.TryParse(localIp, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return ("192.168.1.1", "192.168.1.254");
        }

        uint ipVal = ToUInt32(ip);
        uint maskVal = 0xFFFFFF00u; // Default /24
        if (IPAddress.TryParse(subnetMask, out var mask) && mask.AddressFamily == AddressFamily.InterNetwork)
        {
            maskVal = ToUInt32(mask);
        }

        uint network = ipVal & maskVal;
        uint broadcast = network | ~maskVal;

        // If the subnet is larger than /24 (e.g. /16 corporate LAN), default to the local /24 block for fast 2-3s scans
        ulong hostSpan = broadcast > network ? (ulong)(broadcast - network) : 0;
        if (hostSpan > 256)
        {
            network = ipVal & 0xFFFFFF00u;
            broadcast = network | 0x000000FFu;
        }

        uint start = broadcast - network >= 2 ? network + 1 : network;
        uint end = broadcast - network >= 2 ? broadcast - 1 : broadcast;

        return (FromUInt32(start).ToString(), FromUInt32(end).ToString());
    }

    public static IReadOnlyList<IPAddress> EnumerateRange(string startIp, string endIp)
    {
        var startVal = IpAddressValidator.ParseAndValidate(startIp);
        if (!startVal.IsValid || !startVal.IsPrivateOrLoopbackLan || !IPAddress.TryParse(startVal.NormalizedIp, out var startAddr))
        {
            throw new ArgumentException($"IP Awal '{startIp}' bukan alamat IPv4 jaringan lokal (LAN) yang valid.");
        }

        var endVal = IpAddressValidator.ParseAndValidate(endIp);
        if (!endVal.IsValid || !endVal.IsPrivateOrLoopbackLan || !IPAddress.TryParse(endVal.NormalizedIp, out var endAddr))
        {
            throw new ArgumentException($"IP Akhir '{endIp}' bukan alamat IPv4 jaringan lokal (LAN) yang valid.");
        }

        uint s = ToUInt32(startAddr);
        uint e = ToUInt32(endAddr);
        if (e < s)
        {
            throw new ArgumentException("IP Akhir tidak boleh lebih kecil dari IP Awal.");
        }

        long count = (long)e - s + 1;
        if (count > MaxHostsPerScan)
        {
            throw new ArgumentException($"Rentang pemindaian maksimal {MaxHostsPerScan} alamat IP sekaligus (terpilih: {count} IP).");
        }

        var list = new List<IPAddress>((int)count);
        for (uint cur = s; cur <= e; cur++)
        {
            list.Add(FromUInt32(cur));
            if (cur == uint.MaxValue)
            {
                break;
            }
        }

        return list;
    }

    public async Task<IReadOnlyList<LanScanHostResult>> ScanRangeAsync(
        string startIp,
        string endIp,
        int ldrTcpPort,
        IProgress<LanScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var targets = EnumerateRange(startIp, endIp);
        var localIps = _networkService.GetActiveLanAdapters()
            .Select(a => a.IpAddress)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var discovered = new ConcurrentBag<LanScanHostResult>();
        int scanned = 0;
        int found = 0;
        int total = targets.Count;

        _logger.LogInformation("Starting LAN IP subnet scan: {StartIp} -> {EndIp} ({Count} IPs, LDR TCP port {Port})",
            startIp, endIp, total, ldrTcpPort);

        using var gate = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var tasks = new List<Task>(total);

        try
        {
            foreach (var target in targets)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var host = await ProbeHostAsync(target, ldrTcpPort, localIps, cancellationToken).ConfigureAwait(false);
                        var currentScanned = Interlocked.Increment(ref scanned);

                        if (host is not null)
                        {
                            discovered.Add(host);
                            var currentFound = Interlocked.Increment(ref found);
                            progress?.Report(new LanScanProgress(currentScanned, total, currentFound, host));
                        }
                        else if (currentScanned % 8 == 0 || currentScanned == total)
                        {
                            progress?.Report(new LanScanProgress(currentScanned, total, Volatile.Read(ref found), null));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancelled by user
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Transient probe error for {Ip}", target);
                    }
                    finally
                    {
                        try
                        {
                            gate.Release();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Gate already disposed on cancellation
                        }
                    }
                }));
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled before queueing remaining targets
        }
        finally
        {
            // Always wait for already-started tasks to settle before disposing the SemaphoreSlim gate
            if (tasks.Count > 0)
            {
                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch
                {
                    // Partial results still returned cleanly if cancelled
                }
            }
        }

        var sorted = discovered
            .OrderBy(h => IPAddress.TryParse(h.IpAddress, out var parsed) ? ToUInt32(parsed) : uint.MaxValue)
            .ToList();

        _logger.LogInformation("LAN IP subnet scan finished: {Found} active hosts found out of {Scanned}/{Total} scanned.",
            sorted.Count, scanned, total);

        return sorted;
    }

    private async Task<LanScanHostResult?> ProbeHostAsync(
        IPAddress target,
        int ldrTcpPort,
        HashSet<string> localIps,
        CancellationToken cancellationToken)
    {
        var ipStr = target.ToString();
        bool isLocal = localIps.Contains(ipStr);

        if (isLocal)
        {
            bool ldrOpen = await ProbeTcpPortAsync(target, ldrTcpPort, cancellationToken).ConfigureAwait(false);
            return new LanScanHostResult(
                ipStr,
                Environment.MachineName,
                GetLocalMacForIp(ipStr),
                0,
                ldrOpen,
                ldrTcpPort,
                IsLocalMachine: true);
        }

        int? pingRtt = await ProbePingAsync(target, cancellationToken).ConfigureAwait(false);
        string mac = TryResolveArpMac(target);
        bool reachableViaPingOrArp = pingRtt.HasValue || !string.IsNullOrEmpty(mac);

        // Even if Ping & ARP miss (e.g. routed VLAN with ICMP blocked), check LDR TCP port directly
        bool ldrPortOpen = await ProbeTcpPortAsync(target, ldrTcpPort, cancellationToken).ConfigureAwait(false);

        if (!reachableViaPingOrArp && !ldrPortOpen)
        {
            return null;
        }

        // If ping succeeded and ARP wasn't cached yet, try reading ARP once more now that ICMP populated the ARP table
        if (string.IsNullOrEmpty(mac))
        {
            mac = TryResolveArpMac(target);
        }

        var hostName = await TryResolveHostNameAsync(target, cancellationToken).ConfigureAwait(false);

        return new LanScanHostResult(
            ipStr,
            hostName,
            mac,
            pingRtt,
            ldrPortOpen,
            ldrTcpPort,
            IsLocalMachine: false);
    }

    private static async Task<int?> ProbePingAsync(IPAddress target, CancellationToken cancellationToken)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(PingTimeoutMs), null, null, cancellationToken)
                .ConfigureAwait(false);
            if (reply.Status == IPStatus.Success)
            {
                return (int)Math.Clamp(reply.RoundtripTime, 0, int.MaxValue);
            }
        }
        catch
        {
            // ICMP may be blocked or timed out
        }

        return null;
    }

    private static async Task<bool> ProbeTcpPortAsync(IPAddress target, int port, CancellationToken cancellationToken)
    {
        if (port is < 1 or > 65535)
        {
            return false;
        }

        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TcpProbeTimeoutMs);
            await client.ConnectAsync(target, port, timeoutCts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> TryResolveHostNameAsync(IPAddress target, CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ReverseDnsTimeoutMs);
            var dnsTask = Dns.GetHostEntryAsync(target);
            _ = dnsTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            var entry = await dnsTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(entry.HostName) && !string.Equals(entry.HostName, target.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                // Strip local DNS suffix for concise display (e.g. "PC-01.corp.local" -> "PC-01")
                var name = entry.HostName.Trim();
                int dot = name.IndexOf('.');
                return dot > 0 ? name[..dot] : name;
            }
        }
        catch
        {
            // Reverse DNS unavailable on simple LANs
        }

        return string.Empty;
    }

    private static string TryResolveArpMac(IPAddress target)
    {
        if (!OperatingSystem.IsWindows() || IPAddress.IsLoopback(target))
        {
            return string.Empty;
        }

        try
        {
            var bytes = target.GetAddressBytes();
            if (bytes.Length != 4)
            {
                return string.Empty;
            }

            uint destIp = BitConverter.ToUInt32(bytes, 0);
            var macAddr = new byte[6];
            uint macLen = (uint)macAddr.Length;
            int result = SendARP(destIp, 0, macAddr, ref macLen);
            if (result == 0 && macLen == 6)
            {
                return string.Join(":", macAddr.Select(b => b.ToString("X2")));
            }
        }
        catch
        {
            // Ignore non-local / routed ARP failure
        }

        return string.Empty;
    }

    private static string GetLocalMacForIp(string localIp)
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var props = nic.GetIPProperties();
                if (props.UnicastAddresses.Any(a => string.Equals(a.Address.ToString(), localIp, StringComparison.OrdinalIgnoreCase)))
                {
                    var macBytes = nic.GetPhysicalAddress().GetAddressBytes();
                    if (macBytes.Length == 6)
                    {
                        return string.Join(":", macBytes.Select(b => b.ToString("X2")));
                    }
                }
            }
        }
        catch
        {
            // Ignore
        }

        return string.Empty;
    }

    private static uint ToUInt32(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return ((uint)bytes[0] << 24)
            | ((uint)bytes[1] << 16)
            | ((uint)bytes[2] << 8)
            | bytes[3];
    }

    private static IPAddress FromUInt32(uint value)
    {
        return new IPAddress(new[]
        {
            (byte)((value >> 24) & 0xFF),
            (byte)((value >> 16) & 0xFF),
            (byte)((value >> 8) & 0xFF),
            (byte)(value & 0xFF)
        });
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, [Out] byte[] macAddr, ref uint physicalAddrLen);
}
