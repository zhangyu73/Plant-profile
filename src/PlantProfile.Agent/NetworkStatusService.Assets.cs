using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using PlantProfile.Contracts;

namespace PlantProfile.Agent;

public sealed partial class NetworkStatusService
{
    private sealed class AssetEntry
    {
        public string AssetKey { get; init; } = "";
        public string Label { get; set; } = "";
        public string RouterName { get; set; } = "";
        public string Ip { get; set; } = "";
        public string Mac { get; set; } = "";
        public string Interface { get; set; } = "";
        public string Vendor { get; set; } = "";
        public string ConnectionType { get; set; } = "unknown";
        public string Band { get; set; } = "";
        public bool? Online { get; set; }
        public bool IsGateway { get; set; }
        public bool IsSelf { get; set; }
        public bool FromRouter { get; set; }
        public bool FromArp { get; set; }
        public bool FromLocal { get; set; }
        public long? UpRate { get; set; }
        public long? DownRate { get; set; }
        public long? LinkRate { get; set; }
        public int? Rssi { get; set; }
        public string LastSeen { get; set; } = "";
        public string OfflineAt { get; set; } = "";
        public string OnlineDuration { get; set; } = "";
        public string Model { get; set; } = "";
        public List<string> Sources { get; } = new();
    }

    private sealed record AssetLocalInterface(string Name, string Mac, string Ipv4, bool Up, string Type);

    public async Task<object> CollectAssetsAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var warnings = new List<string>();
        try
        {
            return await CollectAssetsCoreAsync(warnings, stopwatch, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            warnings.Insert(0, "资产采集异常：" + ex.GetType().Name + ": " + ex.Message);
            return BuildAssetsFallback(warnings, stopwatch);
        }
    }

    private async Task<object> CollectAssetsCoreAsync(List<string> warnings, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var hostname = SafeHostName();
        var isUnix = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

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
            warnings.Add("未配置华为路由器只读凭据，当前资产台账仅包含本机 ARP、本机与网关信息。");
        }
        else if (!routerResult.Connected)
        {
            warnings.Add("华为路由器只读采集不可用：" + (string.IsNullOrWhiteSpace(routerResult.Warning) ? "未知原因" : routerResult.Warning) + "，当前资产台账仅包含本机 ARP、本机与网关信息。");
        }
        var snapshot = routerResult.Connected ? routerResult.Snapshot : null;

        // 本机网络接口（轻量读取，不参与 metrics 计数）
        var localIfaces = ProbeAssetLocalInterfaces();
        var localIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        localIps.Add(ua.Address.ToString());
                    }
                }
                catch { }
            }
        }
        catch { }

        string gatewayIp = "";
        string gatewayIface = "";
        if (isUnix)
        {
            var gwWarnings = new List<string>();
            (gatewayIp, gatewayIface) = ProbeGateway(gwWarnings);
        }
        else
        {
            warnings.Add("当前平台非 Unix，默认网关与 ARP 采集跳过。");
        }
        if (string.IsNullOrWhiteSpace(gatewayIp)) warnings.Add("未能解析默认网关。");

        var primaryIf = localIfaces.FirstOrDefault(i => !string.IsNullOrWhiteSpace(gatewayIface) && string.Equals(i.Name, gatewayIface, StringComparison.OrdinalIgnoreCase) && i.Ipv4.Length > 0)
            ?? localIfaces.FirstOrDefault(i => i.Up && i.Ipv4.Length > 0)
            ?? localIfaces.FirstOrDefault();
        var hostIpv4 = primaryIf?.Ipv4 ?? "";
        var hostMac = NormalizeMac(primaryIf?.Mac ?? "") ?? "";
        var hostIface = primaryIf?.Name ?? gatewayIface;

        // ARP 邻居
        var neighborEntries = new List<(string Ip, string Mac, string Interface, bool IsGateway)>();
        if (isUnix)
        {
            var arpWarnings = new List<string>();
            var arp = RunProcess("arp", ArpPaths, new[] { "-an" }, 3000, arpWarnings);
            var parsed = ParseArp(arp.StdOut, localIps);
            neighborEntries = parsed
                .Select(x => (x.Ip, x.Mac, x.Interface, string.Equals(x.Ip, gatewayIp, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(x => IpSortKey(x.Ip))
                .ToList();
            if (arp.Error is not null && arp.StdOut.Length == 0)
            {
                warnings.Add("ARP 邻居读取失败，资产台账缺少 ARP 来源：" + arp.Error);
            }
        }
        var gatewayMac = neighborEntries.FirstOrDefault(x => x.IsGateway).Mac ?? "";

        var assets = new Dictionary<string, AssetEntry>(StringComparer.OrdinalIgnoreCase);
        AssetEntry GetOrAdd(string key, string label)
        {
            if (!assets.TryGetValue(key, out var entry))
            {
                entry = new AssetEntry { AssetKey = key, Label = label };
                assets[key] = entry;
            }
            else if (string.IsNullOrWhiteSpace(entry.Label) && !string.IsNullOrWhiteSpace(label))
            {
                entry.Label = label;
            }
            return entry;
        }
        void AddSource(AssetEntry entry, string source)
        {
            if (!entry.Sources.Any(s => string.Equals(s, source, StringComparison.OrdinalIgnoreCase))) entry.Sources.Add(source);
        }

        // 3) 网关节点
        var gatewayKey = DeviceKeyFor("gateway", gatewayMac);
        var gatewayEntry = GetOrAdd(gatewayKey, string.IsNullOrWhiteSpace(gatewayIp) ? "网关（未发现）" : "网关 " + gatewayIp);
        gatewayEntry.IsGateway = true;
        gatewayEntry.Ip = string.IsNullOrWhiteSpace(gatewayIp) ? gatewayEntry.Ip : gatewayIp;
        gatewayEntry.Mac = string.IsNullOrWhiteSpace(gatewayMac) ? gatewayEntry.Mac : gatewayMac;
        gatewayEntry.Interface = gatewayIface;
        gatewayEntry.ConnectionType = "wired";
        gatewayEntry.Band = "";
        if (snapshot is not null)
        {
            gatewayEntry.Online = true;
            gatewayEntry.FromRouter = true;
            AddSource(gatewayEntry, "router");
            gatewayEntry.RouterName = string.IsNullOrWhiteSpace(snapshot.Model) ? "华为路由器" : snapshot.Model;
            gatewayEntry.Model = snapshot.Model;
            if (gatewayEntry.RouterName.Contains("华为", StringComparison.Ordinal)) gatewayEntry.Vendor = "华为";
        }
        else if (gatewayEntry.Online is null && !string.IsNullOrWhiteSpace(gatewayIp))
        {
            gatewayEntry.Online = null;
        }

        // 4) 本机节点
        var hostKey = DeviceKeyFor("host", hostMac);
        var hostEntry = GetOrAdd(hostKey, "本机 " + hostname);
        hostEntry.IsSelf = true;
        hostEntry.FromLocal = true;
        AddSource(hostEntry, "local");
        if (hostIpv4.Length > 0) hostEntry.Ip = hostIpv4;
        if (hostMac.Length > 0) hostEntry.Mac = hostMac;
        hostEntry.Interface = hostIface;
        hostEntry.Online = true;

        // 2) ARP 邻居
        foreach (var n in neighborEntries)
        {
            var mac = NormalizeMac(n.Mac) ?? "";
            string key;
            if (n.IsGateway) key = gatewayKey;
            else if (mac.Length > 0) key = "mac:" + mac;
            else key = "node:device-" + n.Ip;
            var entry = GetOrAdd(key, "设备 " + n.Ip);
            entry.FromArp = true;
            AddSource(entry, "arp");
            if (string.IsNullOrWhiteSpace(entry.Ip)) entry.Ip = n.Ip;
            if (string.IsNullOrWhiteSpace(entry.Mac) && mac.Length > 0) entry.Mac = mac;
            if (string.IsNullOrWhiteSpace(entry.Interface)) entry.Interface = n.Interface;
        }

        // 1) 路由器 HostInfo（在线 + 离线）
        if (snapshot is not null)
        {
            var allRouterDevices = new List<RouterDevice>();
            allRouterDevices.AddRange(snapshot.OnlineDevices);
            allRouterDevices.AddRange(snapshot.OfflineDevices);
            var seenRouterKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fallbackIndex = 0;
            foreach (var device in allRouterDevices)
            {
                var mac = NormalizeMac(device.Mac) ?? "";
                var ip = (device.Ip ?? "").Trim();
                string key;
                if (mac.Length > 0) key = "mac:" + mac;
                else if (ip.Length > 0) key = "node:device-" + ip;
                else key = "node:device-unknown-" + (++fallbackIndex).ToString(CultureInfo.InvariantCulture);
                if (!seenRouterKeys.Add(key)) continue;

                if (string.Equals(key, gatewayKey, StringComparison.OrdinalIgnoreCase))
                {
                    var gw = GetOrAdd(key, "网关");
                    gw.IsGateway = true;
                    gw.FromRouter = true;
                    AddSource(gw, "router");
                    if (device.Online) gw.Online = true;
                    continue;
                }

                var label = string.IsNullOrWhiteSpace(device.Name) ? (ip.Length > 0 ? "设备 " + ip : key) : device.Name;
                var entry = GetOrAdd(key, label);
                entry.FromRouter = true;
                AddSource(entry, "router");
                if (!string.IsNullOrWhiteSpace(device.Name)) entry.RouterName = device.Name;
                if (!string.IsNullOrWhiteSpace(device.Name) && string.IsNullOrWhiteSpace(entry.Label)) entry.Label = device.Name;
                if (ip.Length > 0 && string.IsNullOrWhiteSpace(entry.Ip)) entry.Ip = ip;
                if (mac.Length > 0 && string.IsNullOrWhiteSpace(entry.Mac)) entry.Mac = mac;
                if (string.IsNullOrWhiteSpace(entry.Label)) entry.Label = label;
                if (device.Online) entry.Online = true;
                else if (entry.Online is null && !entry.IsSelf) entry.Online = false;

                var (connType, band) = MapRouterConnection(device);
                if (connType != "unknown" || entry.ConnectionType == "unknown")
                {
                    entry.ConnectionType = connType;
                    entry.Band = band;
                }
                if (entry.Vendor.Length == 0)
                {
                    var vendor = !string.IsNullOrWhiteSpace(device.Brands) ? device.Brands.Trim() : (device.Vendor ?? "").Trim();
                    if (vendor.Length > 0) entry.Vendor = vendor;
                }
                entry.UpRate = device.UpRate;
                entry.DownRate = device.DownRate;
                entry.LinkRate = device.LinkRate;
                entry.Rssi = device.Rssi > 0 ? device.Rssi : null;
                if (!string.IsNullOrWhiteSpace(device.LastSeen)) entry.LastSeen = device.LastSeen;
                if (!string.IsNullOrWhiteSpace(device.OfflineAt)) entry.OfflineAt = device.OfflineAt;
                if (!string.IsNullOrWhiteSpace(device.OnlineDuration)) entry.OnlineDuration = device.OnlineDuration;
            }
        }

        // 设备标注
        IReadOnlyList<DeviceAnnotation> annotations;
        try
        {
            annotations = await _store.ListDeviceAnnotationsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            annotations = Array.Empty<DeviceAnnotation>();
            warnings.Add("设备标注读取失败：" + ex.GetType().Name + "，已忽略手工标注。");
        }
        var annotationByKey = new Dictionary<string, DeviceAnnotation>(StringComparer.OrdinalIgnoreCase);
        foreach (var ann in annotations)
        {
            var key = (ann.DeviceKey ?? "").Trim();
            if (key.Length == 0) continue;
            if (!string.IsNullOrWhiteSpace(ann.DisplayName) || !string.IsNullOrWhiteSpace(ann.Category) || !string.IsNullOrWhiteSpace(ann.Note))
            {
                annotationByKey[key] = ann;
            }
        }

        // 凭证授权绑定
        IReadOnlyList<ManagedCredential> credentials;
        IReadOnlyList<AssetCredentialBinding> bindings;
        try
        {
            credentials = await _store.ListManagedCredentialsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            credentials = Array.Empty<ManagedCredential>();
            warnings.Add("凭证中心读取失败：" + ex.GetType().Name + "，授权状态暂不可用。");
        }
        try
        {
            bindings = await _store.ListAssetCredentialBindingsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bindings = Array.Empty<AssetCredentialBinding>();
            warnings.Add("资产授权绑定读取失败：" + ex.GetType().Name + "，授权状态暂不可用。");
        }
        var credentialById = new Dictionary<string, ManagedCredential>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in credentials) credentialById[c.Id] = c;
        var bindingsByAsset = new Dictionary<string, List<AssetCredentialBinding>>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in bindings)
        {
            var key = (b.AssetKey ?? "").Trim();
            if (key.Length == 0) continue;
            if (!bindingsByAsset.TryGetValue(key, out var list))
            {
                list = new List<AssetCredentialBinding>();
                bindingsByAsset[key] = list;
            }
            list.Add(b);
        }

        var items = new List<object>();
        var stats = new AssetStatsAccumulator();
        foreach (var entry in assets.Values)
        {
            var annotation = annotationByKey.TryGetValue(entry.AssetKey, out var ann) ? ann : null;
            var annotated = annotation is not null;
            if (annotated) AddSource(entry, "manual");

            var displayName = annotation?.DisplayName?.Trim() ?? "";
            var rawName = !string.IsNullOrWhiteSpace(entry.RouterName) ? entry.RouterName : entry.Label;
            var name = !string.IsNullOrWhiteSpace(displayName)
                ? displayName
                : (!string.IsNullOrWhiteSpace(entry.RouterName) ? entry.RouterName : entry.Label);
            if (string.IsNullOrWhiteSpace(name)) name = entry.AssetKey;

            var category = annotation?.Category?.Trim() ?? "";
            var note = annotation?.Note?.Trim() ?? "";

            bindingsByAsset.TryGetValue(entry.AssetKey, out var assetBindings);
            ManagedCredential? chosenCred = null;
            AssetCredentialBinding? chosenBinding = null;
            if (assetBindings is { Count: > 0 })
            {
                var ordered = assetBindings
                    .OrderByDescending(b => string.Equals(b.Capability, "router-admin", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenBy(b => b.Capability, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                chosenBinding = ordered[0];
                foreach (var b in ordered)
                {
                    if (credentialById.TryGetValue(b.CredentialId, out var c))
                    {
                        if (string.Equals(c.Status, "authorized", StringComparison.OrdinalIgnoreCase) && c.Enabled)
                        {
                            chosenBinding = b;
                            chosenCred = c;
                            break;
                        }
                        if (chosenCred is null)
                        {
                            chosenBinding = b;
                            chosenCred = c;
                        }
                    }
                }
            }
            var bound = chosenBinding is not null;
            var credStatus = !bound ? "unbound" : (chosenCred is null ? "missing" : (!chosenCred.Enabled ? "disabled" : (string.IsNullOrWhiteSpace(chosenCred.Status) ? "unverified" : chosenCred.Status)));
            var readOnly = chosenCred is not null && string.Equals(chosenCred.SecretSource, "environment", StringComparison.OrdinalIgnoreCase);
            var canTest = chosenCred is not null && chosenCred.Enabled;

            var online = entry.Online;
            var lastSeen = entry.LastSeen;
            if (string.IsNullOrWhiteSpace(lastSeen) && online == true && snapshot is not null)
            {
                lastSeen = snapshot.FetchedAtUtc.ToString("o", CultureInfo.InvariantCulture);
            }

            stats.Add(entry, online, annotated, bound, credStatus);

            items.Add(new
            {
                assetKey = entry.AssetKey,
                name,
                rawName,
                displayName,
                ip = entry.Ip,
                mac = entry.Mac,
                category,
                note,
                online,
                connectionType = entry.ConnectionType,
                band = entry.Band,
                sources = entry.Sources.ToList(),
                isGateway = entry.IsGateway,
                isSelf = entry.IsSelf,
                vendor = string.IsNullOrWhiteSpace(entry.Vendor) ? null : entry.Vendor,
                routerName = string.IsNullOrWhiteSpace(entry.RouterName) ? null : entry.RouterName,
                model = entry.IsGateway && !string.IsNullOrWhiteSpace(entry.Model) ? entry.Model : null,
                vendorModel = entry.IsGateway && !string.IsNullOrWhiteSpace(entry.Model) ? entry.Model : null,
                upRate = entry.UpRate,
                downRate = entry.DownRate,
                linkRate = entry.LinkRate,
                rssi = entry.Rssi,
                lastSeen = string.IsNullOrWhiteSpace(lastSeen) ? null : lastSeen,
                offlineAt = string.IsNullOrWhiteSpace(entry.OfflineAt) ? null : entry.OfflineAt,
                onlineDuration = string.IsNullOrWhiteSpace(entry.OnlineDuration) ? null : entry.OnlineDuration,
                annotated,
                authorization = new
                {
                    bound,
                    credentialId = chosenCred?.Id ?? chosenBinding?.CredentialId ?? "",
                    credentialName = chosenCred?.Name ?? "",
                    capability = chosenBinding?.Capability ?? "",
                    status = credStatus,
                    lastVerifiedAtUtc = chosenCred?.LastVerifiedAtUtc,
                    readOnly,
                    canTest
                }
            });
        }

        var itemByKey = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var assetList = assets.Values.ToList();
        for (var i = 0; i < assetList.Count; i++)
        {
            itemByKey[assetList[i].AssetKey] = items[i];
        }
        var orderedItems = assets.Values
            .OrderByDescending(e => e.IsGateway)
            .ThenByDescending(e => e.IsSelf)
            .ThenBy(e => e.Online == true ? 0 : (e.Online is null ? 1 : 2))
            .ThenBy(e => IpSortKey(e.Ip))
            .ThenBy(e => e.AssetKey, StringComparer.OrdinalIgnoreCase)
            .Select(e => itemByKey[e.AssetKey])
            .ToList();

        if (snapshot is not null && snapshot.OfflineCount > 0 && snapshot.OfflineDevices.Count == 0)
        {
            warnings.Add("路由器报告离线设备 " + snapshot.OfflineCount.ToString(CultureInfo.InvariantCulture) + " 台，但 HostInfo 未返回离线设备明细。");
        }
        if (isUnix && neighborEntries.Count == 0) warnings.Add("ARP 邻居结果为空，资产台账仅包含路由器与本机数据。");

        var routerSourceStatus = snapshot is not null ? "connected" : (routerResult.Configured ? "unavailable" : "unconfigured");
        var routerSourceDetail = snapshot is not null
            ? (string.IsNullOrWhiteSpace(snapshot.Model) ? "华为路由器" : snapshot.Model) + " · 在线 " + snapshot.OnlineDevices.Count.ToString(CultureInfo.InvariantCulture) + " · 离线 " + snapshot.OfflineDevices.Count.ToString(CultureInfo.InvariantCulture) + " · 共 " + snapshot.TotalCount.ToString(CultureInfo.InvariantCulture)
            : (string.IsNullOrWhiteSpace(routerResult.Warning) ? "未连接" : routerResult.Warning);

        stopwatch.Stop();
        return new
        {
            generatedAtUtc = now.ToString("o", CultureInfo.InvariantCulture),
            durationMs = stopwatch.ElapsedMilliseconds,
            sources = new object[]
            {
                new { key = "router", label = "华为路由器", status = routerSourceStatus, configured = routerResult.Configured, connected = snapshot is not null, count = snapshot is null ? 0 : snapshot.OnlineDevices.Count + snapshot.OfflineDevices.Count, detail = routerSourceDetail },
                new { key = "arp", label = "本机 ARP", status = isUnix ? "ok" : "unavailable", count = neighborEntries.Count, detail = "arp -an · 邻居 " + neighborEntries.Count.ToString(CultureInfo.InvariantCulture) + " 条" },
                new { key = "local", label = "本机", status = "ok", count = 1, detail = hostname + (hostIpv4.Length > 0 ? " · " + hostIpv4 : "") },
                new { key = "manual", label = "手工标注", status = "ok", count = annotationByKey.Count, detail = "设备名称 / 类型 / 备注标注" }
            },
            stats = new
            {
                total = stats.Total,
                online = stats.Online,
                offline = stats.Offline,
                unknown = stats.Unknown,
                wired = stats.Wired,
                wifi24 = stats.Wifi24,
                wifi5 = stats.Wifi5,
                gateway = stats.Gateway,
                self = stats.Self,
                annotated = stats.Annotated,
                authorized = stats.Authorized,
                bound = stats.Bound,
                unbound = stats.Unbound,
                failed = stats.Failed,
                routerConfigured = routerResult.Configured,
                routerConnected = snapshot is not null,
                routerOnline = snapshot?.OnlineDevices.Count ?? 0,
                routerOffline = snapshot?.OfflineDevices.Count ?? snapshot?.OfflineCount ?? 0,
                routerTotal = snapshot?.TotalCount ?? 0,
                arpNeighbors = neighborEntries.Count
            },
            warnings = warnings.Distinct(StringComparer.Ordinal).ToList(),
            items = orderedItems
        };
    }

    private sealed class AssetStatsAccumulator
    {
        public int Total;
        public int Online;
        public int Offline;
        public int Unknown;
        public int Wired;
        public int Wifi24;
        public int Wifi5;
        public int Gateway;
        public int Self;
        public int Annotated;
        public int Authorized;
        public int Bound;
        public int Failed;
        public int Unbound => Total - Bound;

        public void Add(AssetEntry entry, bool? online, bool annotated, bool bound, string credStatus)
        {
            Total++;
            if (online == true) Online++;
            else if (online == false) Offline++;
            else Unknown++;
            if (string.Equals(entry.ConnectionType, "wired", StringComparison.OrdinalIgnoreCase)) Wired++;
            else if (string.Equals(entry.ConnectionType, "wifi", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(entry.Band, "2.4G", StringComparison.OrdinalIgnoreCase)) Wifi24++;
                else if (string.Equals(entry.Band, "5G", StringComparison.OrdinalIgnoreCase)) Wifi5++;
            }
            if (entry.IsGateway) Gateway++;
            if (entry.IsSelf) Self++;
            if (annotated) Annotated++;
            if (bound)
            {
                Bound++;
                if (string.Equals(credStatus, "failed", StringComparison.OrdinalIgnoreCase)) Failed++;
                if (string.Equals(credStatus, "authorized", StringComparison.OrdinalIgnoreCase) || string.Equals(credStatus, "reachable", StringComparison.OrdinalIgnoreCase)) Authorized++;
            }
        }
    }

    private static (string ConnectionType, string Band) MapRouterConnection(RouterDevice device)
    {
        var combined = ((device.ConnectionType ?? "") + " " + (device.Band ?? "") + " " + (device.Layer2Interface ?? "")).ToLowerInvariant();
        if (combined.Contains("5g", StringComparison.Ordinal)) return ("wifi", "5G");
        if (combined.Contains("2.4", StringComparison.Ordinal) || combined.Contains("2g", StringComparison.Ordinal)) return ("wifi", "2.4G");
        if (combined.Contains("有线", StringComparison.Ordinal) || combined.Contains("wired", StringComparison.Ordinal) || combined.Contains("lan", StringComparison.Ordinal) || combined.Contains("eth", StringComparison.Ordinal)) return ("wired", "");
        return ("unknown", "");
    }

    private static List<AssetLocalInterface> ProbeAssetLocalInterfaces()
    {
        var result = new List<AssetLocalInterface>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    var ipv4 = "";
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            ipv4 = ua.Address.ToString();
                            break;
                        }
                    }
                    var mac = FormatMac(ni.GetPhysicalAddress());
                    result.Add(new AssetLocalInterface(
                        ni.Name,
                        mac,
                        ipv4,
                        ni.OperationalStatus == OperationalStatus.Up,
                        ni.NetworkInterfaceType.ToString()));
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    private object BuildAssetsFallback(List<string> warnings, Stopwatch stopwatch)
    {
        stopwatch.Stop();
        return new
        {
            generatedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            durationMs = stopwatch.ElapsedMilliseconds,
            sources = new object[]
            {
                new { key = "router", label = "华为路由器", status = "unavailable", configured = _router.Configured, connected = false, count = 0, detail = "采集异常" },
                new { key = "arp", label = "本机 ARP", status = "unavailable", count = 0, detail = "采集异常" },
                new { key = "local", label = "本机", status = "unavailable", count = 0, detail = "采集异常" },
                new { key = "manual", label = "手工标注", status = "unavailable", count = 0, detail = "采集异常" }
            },
            stats = new
            {
                total = 0, online = 0, offline = 0, unknown = 0, wired = 0, wifi24 = 0, wifi5 = 0,
                gateway = 0, self = 0, annotated = 0, authorized = 0, bound = 0, unbound = 0, failed = 0,
                routerConfigured = _router.Configured, routerConnected = false, routerOnline = 0, routerOffline = 0, routerTotal = 0, arpNeighbors = 0
            },
            warnings = warnings.Distinct(StringComparer.Ordinal).ToList(),
            items = Array.Empty<object>()
        };
    }
}
