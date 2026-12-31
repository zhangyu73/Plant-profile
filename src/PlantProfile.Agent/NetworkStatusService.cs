using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using PlantProfile.Contracts;
using PlantProfile.Infrastructure;

namespace PlantProfile.Agent;

public sealed partial class NetworkStatusService
{
    private static readonly string[] LsofPaths = { "/usr/sbin/lsof", "/usr/bin/lsof", "lsof" };
    private static readonly string[] RoutePaths = { "/sbin/route", "/usr/sbin/route", "route" };
    private static readonly string[] NetstatPaths = { "/usr/sbin/netstat", "/usr/bin/netstat", "/bin/netstat", "netstat" };
    private static readonly string[] ArpPaths = { "/usr/sbin/arp", "/usr/bin/arp", "/sbin/arp", "arp" };
    private static readonly string[] ScutilPaths = { "/usr/sbin/scutil", "scutil" };

    private sealed class CounterSnapshot
    {
        public long RxBytes { get; init; }
        public long TxBytes { get; init; }
        public DateTime AtUtc { get; init; }
    }

    private sealed class TcpRecord
    {
        public string Process { get; init; } = "-";
        public int Pid { get; init; }
        public string Local { get; init; } = "";
        public string Remote { get; init; } = "";
        public string State { get; init; } = "UNKNOWN";
    }

    private sealed record InterfaceProbe(
        string Name, string Description, string Type, string Status, string Mac,
        string[] Ipv4, string[] Ipv6, int PrefixLength, string SubnetMask, int Mtu,
        long RxBytes, long TxBytes, long RxPackets, long TxPackets, long RxErrors, long TxErrors,
        long RxRateBps, long TxRateBps, double SpeedMbps);

    private sealed record NeighborEntry(string Ip, string Mac, string Interface, bool IsGateway);

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, string? Error);

    private readonly object _gate = new();
    private readonly Dictionary<string, CounterSnapshot> _counterSnapshots = new(StringComparer.Ordinal);
    private readonly HuaweiRouterClient _router;
    private readonly SqliteStore _store;

    public NetworkStatusService(HuaweiRouterClient router, SqliteStore store)
    {
        _router = router;
        _store = store;
    }

    public object Collect()
    {
        return CollectAsync().GetAwaiter().GetResult();
    }

    public async Task<object> CollectAsync(CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        RouterFetchResult routerResult;
        try
        {
            routerResult = await _router.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            routerResult = RouterFetchResult.Failed(_router.Configured, _router.BaseUrl, "路由器采集异常：" + ex.GetType().Name);
        }

        if (!routerResult.Configured)
        {
            warnings.Add("未配置华为路由器只读凭据（请在「凭证与授权」配置，或设置环境变量 PLANTPROFILE_ROUTER_PASSWORD），当前仅展示 ARP 拓扑。");
        }
        else if (!routerResult.Connected)
        {
            warnings.Add("华为路由器只读采集不可用：" + (string.IsNullOrWhiteSpace(routerResult.Warning) ? "未知原因" : routerResult.Warning) + "，当前仅展示 ARP 拓扑。");
        }

        try
        {
            return CollectCore(warnings, routerResult);
        }
        catch (Exception ex)
        {
            warnings.Insert(0, "采集异常：" + ex.GetType().Name + ": " + ex.Message);
            return new
            {
                host = new { hostname = SafeHostName(), os = RuntimeInformation.OSDescription, collectedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), loopbackExcluded = true },
                interfaces = Array.Empty<object>(),
                gateway = new { ip = "", @interface = "", mac = "" },
                dns = Array.Empty<string>(),
                connections = new { established = 0, listen = 0, timeWait = 0, other = 0, total = 0, topProcesses = Array.Empty<object>(), establishedDetails = Array.Empty<object>() },
                listening = Array.Empty<object>(),
                neighbors = Array.Empty<object>(),
                summary = new { interfaceUp = 0, hostIpv4 = "", activeConnections = 0, established = 0, listeningPorts = 0, neighborCount = 0, rxRateBps = 0L, txRateBps = 0L, totalRxBytes = 0L, totalTxBytes = 0L },
                topology = new { nodes = Array.Empty<object>(), links = Array.Empty<object>() },
                router = BuildRouterDto(routerResult),
                warnings = warnings.Distinct().ToList()
            };
        }
    }

    private object CollectCore(List<string> warnings, RouterFetchResult routerResult)
    {
        var now = DateTime.UtcNow;
        var hostname = SafeHostName();
        var os = RuntimeInformation.OSDescription;
        var interfaces = ProbeInterfaces(now, warnings);
        var isUnix = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        var localIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in interfaces)
        {
            foreach (var ip in it.Ipv4) localIps.Add(ip);
            foreach (var ip in it.Ipv6) localIps.Add(ip);
        }

        string gatewayIp;
        string gatewayIface;
        if (isUnix)
        {
            (gatewayIp, gatewayIface) = ProbeGateway(warnings);
        }
        else
        {
            gatewayIp = "";
            gatewayIface = "";
            warnings.Add("当前平台非 Unix，默认网关仅保留空值（.NET 无跨平台默认路由 API）。");
        }

        var neighborEntries = new List<NeighborEntry>();
        if (isUnix)
        {
            var arp = RunProcess("arp", ArpPaths, new[] { "-an" }, 3000, warnings);
            var parsed = ParseArp(arp.StdOut, localIps);
            neighborEntries = parsed
                .Select(x => new NeighborEntry(x.Ip, x.Mac, x.Interface, string.Equals(x.Ip, gatewayIp, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(x => IpSortKey(x.Ip))
                .ToList();
            if (arp.Error is not null && arp.StdOut.Length == 0)
            {
                warnings.Add("ARP 邻居读取失败，neighbors 返回空集合：" + arp.Error);
            }
        }

        var gatewayMac = neighborEntries.FirstOrDefault(x => x.IsGateway)?.Mac ?? "";

        var dns = ProbeDns(isUnix, interfaces, warnings);

        var records = new List<TcpRecord>();
        if (isUnix)
        {
            var lsof = RunProcess("lsof", LsofPaths, new[] { "-nP", "-iTCP", "-FpcPnT" }, 8000, warnings);
            records = ParseLsof(lsof.StdOut);
            if (records.Count == 0 && (lsof.TimedOut || lsof.Error is not null || lsof.ExitCode != 0))
            {
                warnings.Add("lsof 未返回可用 TCP 连接，已降级使用 netstat 解析。");
                var netArgs = OperatingSystem.IsMacOS() ? new[] { "-an", "-p", "tcp" } : new[] { "-an", "-t" };
                var netstat = RunProcess("netstat", NetstatPaths, netArgs, 4000, warnings);
                records = ParseNetstat(netstat.StdOut);
            }
        }

        // 同一 socket 可能被多个 fd 重复列出，按 pid/进程/本地/远端/状态去重。
        var seenRecords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueRecords = new List<TcpRecord>();
        foreach (var r in records)
        {
            var key = r.Pid + "|" + r.Process + "|" + r.Local + "|" + r.Remote + "|" + r.State;
            if (seenRecords.Add(key)) uniqueRecords.Add(r);
        }
        records = uniqueRecords;

        var established = records.Count(r => string.Equals(r.State, "ESTABLISHED", StringComparison.OrdinalIgnoreCase));
        var listenCount = records.Count(r => string.Equals(r.State, "LISTEN", StringComparison.OrdinalIgnoreCase));
        var timeWait = records.Count(r => string.Equals(r.State, "TIME_WAIT", StringComparison.OrdinalIgnoreCase));
        var total = records.Count;
        var other = total - established - listenCount - timeWait;
        var activeConnections = records.Count(r => !string.Equals(r.State, "LISTEN", StringComparison.OrdinalIgnoreCase) && !string.Equals(r.State, "TIME_WAIT", StringComparison.OrdinalIgnoreCase));

        var topProcesses = records
            .GroupBy(r => new { r.Process, r.Pid })
            .Select(g => new
            {
                process = g.Key.Process,
                pid = g.Key.Pid,
                count = g.Count(),
                remote = g.Select(x => x.Remote).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? ""
            })
            .OrderByDescending(x => x.count)
            .ThenBy(x => x.process, StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .ToList();

        var establishedDetails = records
            .Where(r => string.Equals(r.State, "ESTABLISHED", StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.Process, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Pid)
            .Take(20)
            .Select(r => new { process = r.Process, pid = r.Pid, local = r.Local, remote = r.Remote, state = r.State })
            .ToList();

        var listeningSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var listeningRaw = new List<(string Process, int Pid, string Address, int Port)>();
        foreach (var r in records.Where(r => string.Equals(r.State, "LISTEN", StringComparison.OrdinalIgnoreCase)))
        {
            var (address, port) = SplitEndpoint(r.Local);
            if (port <= 0) continue;
            var key = r.Pid + "|" + r.Process + "|" + address + "|" + port;
            if (!listeningSeen.Add(key)) continue;
            listeningRaw.Add((r.Process, r.Pid, address, port));
        }
        var listening = listeningRaw
            .OrderBy(x => x.Port)
            .ThenBy(x => x.Address, StringComparer.Ordinal)
            .ThenBy(x => x.Process, StringComparer.OrdinalIgnoreCase)
            .Select(x => new { process = x.Process, pid = x.Pid, address = x.Address, port = x.Port })
            .ToList();

        var primaryIf = !string.IsNullOrWhiteSpace(gatewayIface)
            ? interfaces.FirstOrDefault(i => string.Equals(i.Name, gatewayIface, StringComparison.OrdinalIgnoreCase))
            : null;
        primaryIf ??= interfaces.FirstOrDefault(i => i.Status == "Up" && i.Ipv4.Length > 0) ?? interfaces.FirstOrDefault(i => i.Ipv4.Length > 0);
        var hostIpv4 = primaryIf?.Ipv4.FirstOrDefault() ?? "";
        var primaryMac = primaryIf?.Mac ?? "";
        var primaryIface = primaryIf?.Name ?? gatewayIface;
        var interfaceUp = interfaces.Count(i => i.Status == "Up");
        var sumRxRate = interfaces.Sum(i => i.RxRateBps);
        var sumTxRate = interfaces.Sum(i => i.TxRateBps);
        var sumRxBytes = interfaces.Sum(i => i.RxBytes);
        var sumTxBytes = interfaces.Sum(i => i.TxBytes);

        var nodes = new List<Dictionary<string, object?>>();
        var gatewayNode = new Dictionary<string, object?>
        {
            ["id"] = "gateway",
            ["label"] = string.IsNullOrWhiteSpace(gatewayIp) ? "网关（未发现）" : "网关 " + gatewayIp,
            ["type"] = "gateway",
            ["deviceKey"] = DeviceKeyFor("gateway", gatewayMac),
            ["ip"] = gatewayIp,
            ["mac"] = gatewayMac,
            ["interface"] = gatewayIface,
            ["detail"] = string.IsNullOrWhiteSpace(gatewayIp) ? "未发现默认路由" : (string.IsNullOrWhiteSpace(gatewayIface) ? "默认路由网关" : "默认路由网关 · 接口 " + gatewayIface),
            ["extra"] = new Dictionary<string, object?> { ["interface"] = gatewayIface, ["isGateway"] = true }
        };
        var hostNode = new Dictionary<string, object?>
        {
            ["id"] = "host",
            ["label"] = "本机 " + hostname,
            ["type"] = "host",
            ["deviceKey"] = DeviceKeyFor("host", primaryMac),
            ["ip"] = hostIpv4,
            ["mac"] = primaryMac,
            ["interface"] = primaryIface,
            ["detail"] = os,
            ["extra"] = new Dictionary<string, object?>
            {
                ["interface"] = primaryIface,
                ["hostname"] = hostname,
                ["os"] = os,
                ["interfaceUp"] = interfaceUp,
                ["rxRateBps"] = sumRxRate,
                ["txRateBps"] = sumTxRate,
                ["totalRxBytes"] = sumRxBytes,
                ["totalTxBytes"] = sumTxBytes,
                ["activeConnections"] = activeConnections,
                ["established"] = established,
                ["listeningPorts"] = listening.Count
            }
        };
        nodes.Add(new Dictionary<string, object?>
        {
            ["id"] = "internet",
            ["label"] = "互联网",
            ["type"] = "internet",
            ["deviceKey"] = DeviceKeyFor("internet", ""),
            ["ip"] = "",
            ["mac"] = "",
            ["interface"] = "",
            ["detail"] = "公网出口（WAN）",
            ["extra"] = new Dictionary<string, object?> { ["kind"] = "external" }
        });
        nodes.Add(gatewayNode);
        nodes.Add(hostNode);
        var deviceLinks = new List<(string Id, string Iface)>();
        foreach (var neighbor in neighborEntries.Where(x => !x.IsGateway))
        {
            var id = "device-" + neighbor.Ip;
            deviceLinks.Add((id, neighbor.Interface));
            nodes.Add(new Dictionary<string, object?>
            {
                ["id"] = id,
                ["label"] = "设备 " + neighbor.Ip,
                ["type"] = "device",
                ["deviceKey"] = DeviceKeyFor(id, neighbor.Mac),
                ["ip"] = neighbor.Ip,
                ["mac"] = neighbor.Mac,
                ["interface"] = neighbor.Interface,
                ["detail"] = "ARP 邻居 · 接口 " + neighbor.Interface,
                ["extra"] = new Dictionary<string, object?> { ["interface"] = neighbor.Interface, ["isGateway"] = false }
            });
        }

        var routerLinks = new List<(string Id, string Label)>();
        var snapshot = routerResult.Connected ? routerResult.Snapshot : null;
        if (snapshot is not null)
        {
            var routerModel = string.IsNullOrWhiteSpace(snapshot.Model) ? "华为路由器" : snapshot.Model;
            gatewayNode["routerName"] = routerModel;
            gatewayNode["online"] = true;
            gatewayNode["connectionType"] = "路由器";
            gatewayNode["source"] = "router";
            gatewayNode["model"] = snapshot.Model;
            gatewayNode["firmware"] = snapshot.Firmware;
            gatewayNode["hardwareVersion"] = snapshot.HardwareVersion;
            gatewayNode["wanConnectionType"] = snapshot.WanConnectionType;
            if (gatewayNode["extra"] is Dictionary<string, object?> gatewayExtra)
            {
                gatewayExtra["model"] = snapshot.Model;
                gatewayExtra["firmware"] = snapshot.Firmware;
                gatewayExtra["hardwareVersion"] = snapshot.HardwareVersion;
                gatewayExtra["wanConnectionType"] = snapshot.WanConnectionType;
                gatewayExtra["routerOnlineCount"] = snapshot.OnlineDevices.Count;
                gatewayExtra["routerOfflineCount"] = snapshot.OfflineCount;
            }

            var nodesByMac = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
            var nodesByIp = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in nodes)
            {
                var mac = NormalizeMac((Convert.ToString(node.TryGetValue("mac", out var mv) ? mv : null) ?? "").Trim()) ?? "";
                if (mac.Length > 0 && !nodesByMac.ContainsKey(mac)) nodesByMac[mac] = node;
                var ip = (Convert.ToString(node.TryGetValue("ip", out var iv) ? iv : null) ?? "").Trim();
                if (ip.Length > 0 && !nodesByIp.ContainsKey(ip)) nodesByIp[ip] = node;
            }

            var seenRouterMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var device in snapshot.OnlineDevices)
            {
                var mac = NormalizeMac(device.Mac) ?? "";
                if (mac.Length > 0 && !seenRouterMacs.Add(mac)) continue;
                Dictionary<string, object?>? target = null;
                if (mac.Length > 0) nodesByMac.TryGetValue(mac, out target);
                if (target is null && device.Ip.Length > 0) nodesByIp.TryGetValue(device.Ip, out target);
                if (target is not null)
                {
                    var targetType = Convert.ToString(target.TryGetValue("type", out var tv) ? tv : null) ?? "";
                    if (!string.Equals(targetType, "gateway", StringComparison.OrdinalIgnoreCase))
                    {
                        ApplyRouterDevice(target, device);
                    }
                    continue;
                }

                var id = "device-" + (device.Ip.Length > 0 ? device.Ip : "mac-" + (mac.Length > 0 ? mac.Replace(':', '-') : Guid.NewGuid().ToString("N")[..8]));
                if (nodes.Any(n => string.Equals(Convert.ToString(n.TryGetValue("id", out var existingId) ? existingId : null), id, StringComparison.OrdinalIgnoreCase))) continue;
                var newNode = new Dictionary<string, object?>
                {
                    ["id"] = id,
                    ["label"] = device.Name.Length > 0 ? device.Name : ("设备 " + device.Ip),
                    ["type"] = "device",
                    ["deviceKey"] = DeviceKeyFor(id, mac.Length > 0 ? mac : device.Mac),
                    ["ip"] = device.Ip,
                    ["mac"] = mac.Length > 0 ? mac : device.Mac,
                    ["interface"] = "",
                    ["detail"] = "路由器在线",
                    ["extra"] = new Dictionary<string, object?> { ["isGateway"] = false, ["source"] = "router" }
                };
                ApplyRouterDevice(newNode, device);
                nodes.Add(newNode);
                if (mac.Length > 0) nodesByMac[mac] = newNode;
                if (device.Ip.Length > 0) nodesByIp[device.Ip] = newNode;
                routerLinks.Add((id, device.ConnectionType.Length > 0 ? device.ConnectionType : "LAN"));
            }
        }

        var links = new List<object>
        {
            new { source = "internet", target = "gateway", label = "WAN" }
        };
        var hostLinkLabel = string.IsNullOrWhiteSpace(gatewayIface)
            ? (string.IsNullOrWhiteSpace(hostIpv4) ? "LAN" : hostIpv4)
            : (string.IsNullOrWhiteSpace(hostIpv4) ? gatewayIface : gatewayIface + " · " + hostIpv4);
        links.Add(new { source = "gateway", target = "host", label = hostLinkLabel });
        foreach (var device in deviceLinks)
        {
            links.Add(new { source = "gateway", target = device.Id, label = string.IsNullOrWhiteSpace(device.Iface) ? "LAN" : device.Iface });
        }
        foreach (var device in routerLinks)
        {
            links.Add(new { source = "gateway", target = device.Id, label = string.IsNullOrWhiteSpace(device.Label) ? "LAN" : device.Label });
        }

        if (string.IsNullOrWhiteSpace(gatewayIp)) warnings.Add("未能解析默认网关。");
        if (isUnix && neighborEntries.Count == 0) warnings.Add("ARP 邻居结果为空。");

        return new
        {
            host = new { hostname, os, collectedAtUtc = now.ToString("o", CultureInfo.InvariantCulture), loopbackExcluded = true },
            interfaces = interfaces.Select(i => new
            {
                name = i.Name,
                description = i.Description,
                type = i.Type,
                status = i.Status,
                mac = i.Mac,
                ipv4 = i.Ipv4,
                ipv6 = i.Ipv6,
                prefixLength = i.PrefixLength,
                subnetMask = i.SubnetMask,
                mtu = i.Mtu,
                rxBytes = i.RxBytes,
                txBytes = i.TxBytes,
                rxPackets = i.RxPackets,
                txPackets = i.TxPackets,
                rxErrors = i.RxErrors,
                txErrors = i.TxErrors,
                rxRateBps = i.RxRateBps,
                txRateBps = i.TxRateBps,
                speedMbps = i.SpeedMbps
            }).ToList(),
            gateway = new { ip = gatewayIp, @interface = gatewayIface, mac = gatewayMac },
            dns,
            connections = new { established, listen = listenCount, timeWait, other, total, topProcesses, establishedDetails },
            listening,
            neighbors = neighborEntries.Select(n => new { ip = n.Ip, mac = n.Mac, @interface = n.Interface, isGateway = n.IsGateway }).ToList(),
            summary = new
            {
                interfaceUp,
                hostIpv4,
                activeConnections,
                established,
                listeningPorts = listening.Count,
                neighborCount = neighborEntries.Count,
                rxRateBps = sumRxRate,
                txRateBps = sumTxRate,
                totalRxBytes = sumRxBytes,
                totalTxBytes = sumTxBytes
            },
            topology = new { nodes, links },
            router = BuildRouterDto(routerResult),
            warnings = warnings.Distinct().ToList()
        };
    }

    private static void ApplyRouterDevice(Dictionary<string, object?> node, RouterDevice device)
    {
        var nodeType = Convert.ToString(node.TryGetValue("type", out var typeValue) ? typeValue : null) ?? "";
        var isHost = string.Equals(nodeType, "host", StringComparison.OrdinalIgnoreCase);
        var connectionType = device.ConnectionType.Length > 0 ? device.ConnectionType : "未知";
        var previousDetail = Convert.ToString(node.TryGetValue("detail", out var detailValue) ? detailValue : null) ?? "";
        var isArpNode = previousDetail.StartsWith("ARP", StringComparison.OrdinalIgnoreCase);

        node["routerName"] = device.Name;
        node["online"] = device.Online;
        node["connectionType"] = connectionType;
        node["band"] = device.Band;
        node["layer2Interface"] = device.Layer2Interface;
        node["upRate"] = device.UpRate;
        node["downRate"] = device.DownRate;
        node["rate"] = device.LinkRate;
        node["rssi"] = device.Rssi;
        node["brands"] = device.Brands;
        node["vendor"] = device.Vendor;
        node["source"] = isHost ? "router+host" : (isArpNode ? "router+arp" : "router");
        if (device.Mac.Length > 0) node["mac"] = device.Mac;

        if (isHost)
        {
            node["routerIsSelf"] = true;
            node["routerDeviceName"] = device.Name;
            node["detail"] = "本机（路由器识别：" + (device.Name.Length > 0 ? device.Name : "本机") + " · " + connectionType + " 在线）";
        }
        else if (string.Equals(nodeType, "device", StringComparison.OrdinalIgnoreCase))
        {
            if (device.Name.Length > 0) node["label"] = device.Name;
            var hasInterface = !string.IsNullOrWhiteSpace(Convert.ToString(node.TryGetValue("interface", out var ifaceValue) ? ifaceValue : null));
            node["detail"] = "路由器在线 · " + connectionType + (isArpNode || hasInterface ? " · ARP 邻居" : "");
        }

        if (node.TryGetValue("extra", out var extraValue) && extraValue is Dictionary<string, object?> extra)
        {
            extra["routerName"] = device.Name;
            extra["online"] = device.Online;
            extra["connectionType"] = connectionType;
            extra["upRate"] = device.UpRate;
            extra["downRate"] = device.DownRate;
            extra["rate"] = device.LinkRate;
            extra["rssi"] = device.Rssi;
        }
    }

    private static object BuildRouterDto(RouterFetchResult result)
    {
        var snapshot = result.Connected ? result.Snapshot : null;
        var devices = new List<object>();
        if (snapshot is not null)
        {
            foreach (var d in snapshot.OnlineDevices)
            {
                devices.Add(new
                {
                    name = d.Name,
                    hostName = d.HostName,
                    ip = d.Ip,
                    mac = d.Mac,
                    online = d.Online,
                    connectionType = d.ConnectionType,
                    band = d.Band,
                    layer2Interface = d.Layer2Interface,
                    upRate = d.UpRate,
                    downRate = d.DownRate,
                    rate = d.LinkRate,
                    rssi = d.Rssi,
                    brands = d.Brands,
                    vendor = d.Vendor,
                    feature = d.Feature,
                    source = "router"
                });
            }
        }
        return new
        {
            configured = result.Configured,
            connected = result.Connected && snapshot is not null,
            model = snapshot?.Model ?? "",
            friendlyName = snapshot?.FriendlyName ?? "",
            firmware = snapshot?.Firmware ?? "",
            hardwareVersion = snapshot?.HardwareVersion ?? "",
            baseUrl = result.BaseUrl ?? "",
            wanConnectionType = snapshot?.WanConnectionType ?? "",
            wanAccessType = snapshot?.WanAccessType ?? "",
            onlineCount = snapshot?.OnlineDevices.Count ?? 0,
            offlineCount = snapshot?.OfflineCount ?? 0,
            totalCount = snapshot?.TotalCount ?? 0,
            collectedAtUtc = snapshot is not null ? snapshot.FetchedAtUtc.ToString("o", CultureInfo.InvariantCulture) : "",
            devices,
            warning = result.Warning ?? ""
        };
    }

    private List<InterfaceProbe> ProbeInterfaces(DateTime now, List<string> warnings)
    {
        var result = new List<InterfaceProbe>();
        NetworkInterface[] nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception ex)
        {
            warnings.Add("枚举网络接口失败：" + ex.Message);
            return result;
        }

        lock (_gate)
        {
            var nextSnapshots = new Dictionary<string, CounterSnapshot>(StringComparer.Ordinal);
            foreach (var ni in nics)
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    var props = ni.GetIPProperties();
                    var ipv4 = new List<string>();
                    var ipv6 = new List<string>();
                    var prefixLength = 0;
                    var subnetMask = "";
                    foreach (var unicast in props.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            ipv4.Add(unicast.Address.ToString());
                            if (prefixLength == 0)
                            {
                                prefixLength = unicast.PrefixLength;
                                subnetMask = PrefixToMask(unicast.PrefixLength);
                            }
                        }
                        else if (unicast.Address.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            ipv6.Add(unicast.Address.ToString());
                        }
                    }

                    var mtu = 0;
                    try { mtu = props.GetIPv4Properties()?.Mtu ?? 0; } catch { }

                    long rxBytes = 0, txBytes = 0, rxPackets = 0, txPackets = 0, rxErrors = 0, txErrors = 0;
                    try
                    {
                        var stats = ni.GetIPv4Statistics();
                        rxBytes = stats.BytesReceived;
                        txBytes = stats.BytesSent;
                        rxPackets = stats.UnicastPacketsReceived + stats.NonUnicastPacketsReceived;
                        txPackets = stats.UnicastPacketsSent + stats.NonUnicastPacketsSent;
                        rxErrors = stats.IncomingPacketsWithErrors;
                        txErrors = stats.OutgoingPacketsWithErrors;
                    }
                    catch { }

                    long rxRateBps = 0;
                    long txRateBps = 0;
                    var key = ni.Name + "|" + ni.Id;
                    if (_counterSnapshots.TryGetValue(key, out var prev))
                    {
                        var seconds = (now - prev.AtUtc).TotalSeconds;
                        if (seconds > 0.05)
                        {
                            if (rxBytes >= prev.RxBytes) rxRateBps = (long)Math.Round((rxBytes - prev.RxBytes) * 8d / seconds);
                            if (txBytes >= prev.TxBytes) txRateBps = (long)Math.Round((txBytes - prev.TxBytes) * 8d / seconds);
                        }
                    }
                    nextSnapshots[key] = new CounterSnapshot { RxBytes = rxBytes, TxBytes = txBytes, AtUtc = now };

                    var status = ni.OperationalStatus == OperationalStatus.Up ? "Up" : "Down";
                    var speedMbps = ni.Speed > 0 ? Math.Round(ni.Speed / 1_000_000d, 1) : 0;
                    result.Add(new InterfaceProbe(
                        ni.Name, ni.Description ?? "", ni.NetworkInterfaceType.ToString(), status, FormatMac(ni.GetPhysicalAddress()),
                        ipv4.ToArray(), ipv6.ToArray(), prefixLength, subnetMask, mtu,
                        rxBytes, txBytes, rxPackets, txPackets, rxErrors, txErrors,
                        Math.Max(0, rxRateBps), Math.Max(0, txRateBps), speedMbps));
                }
                catch (Exception ex)
                {
                    warnings.Add("接口 " + ni.Name + " 采集失败：" + ex.Message);
                }
            }

            _counterSnapshots.Clear();
            foreach (var pair in nextSnapshots) _counterSnapshots[pair.Key] = pair.Value;
        }

        return result;
    }

    private static (string Ip, string Interface) ProbeGateway(List<string> warnings)
    {
        var route = RunProcess("route", RoutePaths, new[] { "-n", "get", "default" }, 3000, warnings);
        if (route.StdOut.Length > 0)
        {
            var gw = Regex.Match(route.StdOut, @"^\s*gateway:\s*(\S+)", RegexOptions.Multiline);
            var iface = Regex.Match(route.StdOut, @"^\s*interface:\s*(\S+)", RegexOptions.Multiline);
            if (gw.Success)
            {
                var ip = gw.Groups[1].Value.Trim();
                if (IPAddress.TryParse(ip, out _))
                {
                    return (ip, iface.Success ? iface.Groups[1].Value.Trim() : "");
                }
            }
        }

        var netstat = RunProcess("netstat", NetstatPaths, new[] { "-rn", "-f", "inet" }, 3000, warnings);
        if (netstat.StdOut.Length > 0)
        {
            foreach (var raw in netstat.StdOut.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("default", StringComparison.Ordinal) && !line.StartsWith("0.0.0.0", StringComparison.Ordinal)) continue;
                var parts = Regex.Split(line, @"\s+");
                if (parts.Length < 2) continue;
                var candidate = parts[1];
                if (!IPAddress.TryParse(candidate, out _)) continue;
                var ifName = parts.Length > 3 ? parts[^1] : "";
                if (!Regex.IsMatch(ifName, @"^[A-Za-z0-9_.:-]+$")) ifName = "";
                return (candidate, ifName);
            }
        }
        return ("", "");
    }

    private static List<string> ProbeDns(bool isUnix, List<InterfaceProbe> interfaces, List<string> warnings)
    {
        var dns = new List<string>();
        void Add(string value)
        {
            value = value.Trim();
            if (value.Length == 0) return;
            if (!dns.Contains(value, StringComparer.OrdinalIgnoreCase)) dns.Add(value);
        }

        if (isUnix)
        {
            var scutil = RunProcess("scutil", ScutilPaths, new[] { "--dns" }, 3000, warnings);
            foreach (Match match in Regex.Matches(scutil.StdOut, @"nameserver\[\d+\]\s*:\s*(\S+)"))
            {
                Add(match.Groups[1].Value);
            }
        }
        if (dns.Count == 0)
        {
            try
            {
                if (File.Exists("/etc/resolv.conf"))
                {
                    foreach (var line in File.ReadAllLines("/etc/resolv.conf"))
                    {
                        var match = Regex.Match(line, @"^\s*nameserver\s+(\S+)");
                        if (match.Success) Add(match.Groups[1].Value);
                    }
                }
            }
            catch { }
        }
        if (dns.Count == 0)
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    try
                    {
                        foreach (var address in ni.GetIPProperties().DnsAddresses) Add(address.ToString());
                    }
                    catch { }
                }
            }
            catch { }
        }
        return dns;
    }

    private static List<TcpRecord> ParseLsof(string output)
    {
        var list = new List<TcpRecord>();
        if (string.IsNullOrWhiteSpace(output)) return list;

        var pid = 0;
        var process = "-";
        var name = "";
        var state = "";

        void Flush()
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                name = "";
                state = "";
                return;
            }
            var arrow = name.IndexOf("->", StringComparison.Ordinal);
            var local = name;
            var remote = "";
            if (arrow >= 0)
            {
                local = name[..arrow];
                remote = name[(arrow + 2)..];
            }
            var resolvedState = string.IsNullOrWhiteSpace(state) ? (remote.Length == 0 ? "LISTEN" : "UNKNOWN") : state.ToUpperInvariant();
            list.Add(new TcpRecord { Process = process, Pid = pid, Local = local.Trim(), Remote = remote.Trim(), State = resolvedState });
            name = "";
            state = "";
        }

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var tag = line[0];
            var value = line.Length > 1 ? line[1..] : "";
            switch (tag)
            {
                case 'p':
                    Flush();
                    pid = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPid) ? parsedPid : 0;
                    process = "-";
                    break;
                case 'c':
                    process = string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();
                    break;
                case 'f':
                    Flush();
                    break;
                case 'n':
                    name = value.Trim();
                    break;
                case 'T':
                    if (value.StartsWith("ST=", StringComparison.Ordinal)) state = value[3..].Trim();
                    break;
            }
        }
        Flush();
        return list;
    }

    private static List<TcpRecord> ParseNetstat(string output)
    {
        var list = new List<TcpRecord>();
        if (string.IsNullOrWhiteSpace(output)) return list;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("tcp4", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("tcp6", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = Regex.Split(line, @"\s+");
            if (parts.Length < 5) continue;
            var local = NormalizeNetstatEndpoint(parts[3]);
            var remote = NormalizeNetstatEndpoint(parts[4]);
            var state = parts.Length > 5 ? parts[5].ToUpperInvariant() : (remote.EndsWith(":*", StringComparison.Ordinal) ? "LISTEN" : "UNKNOWN");
            list.Add(new TcpRecord { Process = "-", Pid = 0, Local = local, Remote = remote, State = state });
        }
        return list;
    }

    private static string NormalizeNetstatEndpoint(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return "";
        if (token == "*.*" || token == "*") return "*:*";
        var idx = token.LastIndexOf('.');
        if (idx > 0 && idx < token.Length - 1 && int.TryParse(token[(idx + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
        {
            return token[..idx] + ":" + port.ToString(CultureInfo.InvariantCulture);
        }
        return token;
    }

    private static (string Address, int Port) SplitEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return ("", 0);
        var idx = endpoint.LastIndexOf(':');
        if (idx <= 0 || idx >= endpoint.Length - 1) return ("", 0);
        if (!int.TryParse(endpoint[(idx + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port <= 0 || port > 65535) return ("", 0);
        var address = endpoint[..idx];
        if (address.StartsWith("[", StringComparison.Ordinal) && address.EndsWith("]", StringComparison.Ordinal)) address = address[1..^1];
        if (address.Length == 0) address = "*";
        return (address, port);
    }

    private static List<(string Ip, string Mac, string Interface)> ParseArp(string output, HashSet<string> localIps)
    {
        var list = new List<(string Ip, string Mac, string Interface)>();
        if (string.IsNullOrWhiteSpace(output)) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var regex = new Regex(@"\(([^)]+)\)\s+at\s+([^\s]+)\s+on\s+(\S+)", RegexOptions.Compiled);
        foreach (Match match in regex.Matches(output))
        {
            var ipText = match.Groups[1].Value.Trim();
            var macText = match.Groups[2].Value.Trim();
            var iface = match.Groups[3].Value.Trim();
            if (!IPAddress.TryParse(ipText, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) continue;
            if (localIps.Contains(ipText)) continue;
            if (ipText.StartsWith("224.", StringComparison.Ordinal) || ipText.StartsWith("239.", StringComparison.Ordinal) || ipText == "255.255.255.255") continue;
            if (macText.StartsWith("(", StringComparison.Ordinal) || macText.Contains("incomplete", StringComparison.OrdinalIgnoreCase)) continue;
            var mac = NormalizeMac(macText);
            if (mac is null) continue;
            if (mac == "ff:ff:ff:ff:ff:ff" || mac == "00:00:00:00:00:00") continue;
            if ((Convert.ToInt32(mac[..2], 16) & 1) == 1) continue;
            if (!seen.Add(ipText)) continue;
            list.Add((ipText, mac, iface));
        }
        return list;
    }

    private static string DeviceKeyFor(string nodeId, string? mac)
    {
        var normalized = (mac ?? "").Trim().ToLowerInvariant();
        return Regex.IsMatch(normalized, "^[0-9a-f]{2}(:[0-9a-f]{2}){5}$") ? "mac:" + normalized : "node:" + nodeId;
    }

    private static string? NormalizeMac(string value)
    {
        var parts = value.Split(new[] { ':', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6) return null;
        var bytes = new string[6];
        for (var i = 0; i < 6; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0 || part.Length > 2) return null;
            if (!byte.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)) return null;
            bytes[i] = b.ToString("x2", CultureInfo.InvariantCulture);
        }
        return string.Join(":", bytes);
    }

    private static string FormatMac(PhysicalAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (bytes is null || bytes.Length == 0) return "";
        return string.Join(":", bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
    }

    private static string PrefixToMask(int prefix)
    {
        if (prefix <= 0) return "";
        if (prefix > 32) prefix = 32;
        var mask = prefix >= 32 ? uint.MaxValue : ~(uint.MaxValue >> prefix);
        var bytes = BitConverter.GetBytes(mask);
        if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
        return string.Join(".", bytes);
    }

    private static long IpSortKey(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address)) return long.MaxValue;
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4) return long.MaxValue;
        return ((long)bytes[0] << 24) | ((long)bytes[1] << 16) | ((long)bytes[2] << 8) | bytes[3];
    }

    private static string SafeHostName()
    {
        try
        {
            var name = Dns.GetHostName();
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        catch { }
        return Environment.MachineName;
    }

    private static ProcessResult RunProcess(string label, string[] candidatePaths, string[] args, int timeoutMs, List<string> warnings)
    {
        var file = candidatePaths.FirstOrDefault(c => c.Contains('/') ? File.Exists(c) : true);
        if (file is null)
        {
            var message = label + " not found";
            warnings.Add(message);
            return new ProcessResult(-1, "", "", false, message);
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                var message = label + " start failed";
                warnings.Add(message);
                return new ProcessResult(-1, "", "", false, message);
            }

            var outTask = process.StandardOutput.ReadToEndAsync();
            var errTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                var message = label + " timed out after " + timeoutMs + "ms";
                warnings.Add(message);
                return new ProcessResult(-1, "", "", true, message);
            }
            process.WaitForExit();
            Task.WaitAll(new Task[] { outTask, errTask }, 2000);
            var stdout = outTask.IsCompletedSuccessfully ? outTask.Result : "";
            var stderr = errTask.IsCompletedSuccessfully ? errTask.Result : "";
            return new ProcessResult(process.ExitCode, stdout, stderr, false, null);
        }
        catch (Exception ex)
        {
            var message = label + ": " + ex.GetType().Name + ": " + ex.Message;
            warnings.Add(message);
            return new ProcessResult(-1, "", "", false, message);
        }
    }
}
