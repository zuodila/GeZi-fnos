// Transmission RPC 客户端 —— 磁力/BT 下载后端
//
// 为什么磁力不能复用网盘那套 HTTP 直链引擎：磁力链接里没有文件地址，只有 info-hash。
// 必须先靠 DHT + tracker 找到持有分块的 peer，协商出种子文件列表与 piece 布局，
// 再按块向多个 peer 取数据 —— 这是完整的 P2P 协议栈，不是「拿到一条 URL 然后分段拉」能替代的。
//
// 为什么用 Transmission 而不是 aria2：aria2 的 BT 实现不支持 MSE/PE 协议加密，
// 而现在绝大多数客户端只接受加密连接，实测表现为「能连上 peer，握手后立刻全部断开、
// 元数据永远拿不到」。Transmission 的 libtransmission 对加密协商、DHT、PEX 支持完整，
// 同一磁力 18 秒拿到元数据并稳定下载。两者都是独立进程、独立任务队列，
// 与 qBittorrent 互不相干（不读也不写 qBittorrent 的任何配置或目录）。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GeZi.Web;

public sealed class TransmissionClient
{
    // 只取界面用得上的字段，避免把 peers 明细（可能上千条）拉回来
    static readonly string[] Fields =
    {
        "id", "hashString", "name", "status", "percentDone", "rateDownload",
        "sizeWhenDone", "leftUntilDone", "peersConnected", "peersSendingToUs",
        "metadataPercentComplete", "errorString", "error", "downloadDir", "trackerStats", "isFinished",
    };

    readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    readonly string _endpoint;
    string _sessionId;

    public TransmissionClient(string endpoint)
    {
        _endpoint = endpoint;
    }

    /// <summary>探活：返回 Transmission 版本号，RPC 不通时抛异常。</summary>
    public async Task<string> VersionAsync(CancellationToken ct = default)
    {
        var r = await CallAsync("session-get", null, ct);
        return r.TryGetProperty("version", out var v) ? v.GetString() : "unknown";
    }

    /// <summary>提交磁力任务，返回 info-hash（作为任务稳定标识）。</summary>
    public async Task<string> AddMagnetAsync(string magnet, string dir, CancellationToken ct = default)
    {
        var args = new Dictionary<string, object>
        {
            ["filename"] = magnet,
            ["downloadDir"] = dir,
            ["paused"] = false,
        };
        var r = await CallAsync("torrent-add", args, ct);
        if (r.TryGetProperty("torrent-added", out var added)) return Hash(added);
        // 同一个磁力重复提交时走 duplicate，同样要返回 hash，否则前端拿不到任务号
        if (r.TryGetProperty("torrent-duplicate", out var dup)) return Hash(dup);
        return "";
    }

    static string Hash(JsonElement e)
        => e.TryGetProperty("hashString", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : "";

    /// <summary>拉取全部任务，用于把 Transmission 的状态同步进 GeZi 的任务列表。</summary>
    public async Task<List<BtTask>> ListAsync(CancellationToken ct = default)
    {
        var r = await CallAsync("torrent-get", new Dictionary<string, object> { ["fields"] = Fields }, ct);
        var list = new List<BtTask>();
        if (r.TryGetProperty("torrents", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var e in arr.EnumerateArray()) list.Add(BtTask.Parse(e));
        return list;
    }

    public Task StartAsync(string hash, CancellationToken ct = default)
        => CallAsync("torrent-start", new Dictionary<string, object> { ["ids"] = new[] { hash } }, ct);

    public Task StopAsync(string hash, CancellationToken ct = default)
        => CallAsync("torrent-stop", new Dictionary<string, object> { ["ids"] = new[] { hash } }, ct);

    /// <summary>停止并移除任务（保留已下载的文件，对应界面的「取消 / 删除」）。</summary>
    public async Task RemoveAsync(string hash, CancellationToken ct = default)
    {
        try
        {
            await CallAsync("torrent-remove", new Dictionary<string, object>
            {
                ["ids"] = new[] { hash },
                ["delete-local-data"] = false,
            }, ct);
        }
        catch { }
    }

    async Task<JsonElement> CallAsync(string method, Dictionary<string, object> args, CancellationToken ct)
    {
        string payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["method"] = method,
            ["arguments"] = args ?? new Dictionary<string, object>(),
        });

        // Transmission 要求先拿 X-Transmission-Session-Id（首次请求必然 409），
        // 服务重启后这个 id 会变，所以每次 409 都重新取一次并重试。
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            if (!string.IsNullOrEmpty(_sessionId))
                req.Headers.TryAddWithoutValidation("X-Transmission-Session-Id", _sessionId);

            using var resp = await _http.SendAsync(req, ct);
            if ((int)resp.StatusCode == 409)
            {
                if (resp.Headers.TryGetValues("X-Transmission-Session-Id", out var vals))
                    _sessionId = vals.FirstOrDefault();
                continue;
            }

            string body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.String
                && res.GetString() != "success")
                throw new InvalidOperationException(res.GetString() ?? "Transmission 调用失败");
            return root.TryGetProperty("arguments", out var a) ? a.Clone() : default;
        }
        throw new InvalidOperationException("Transmission RPC 会话握手失败");
    }
}

/// <summary>Transmission 单个任务的状态快照。</summary>
public sealed class BtTask
{
    public string Hash { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>0 停止 / 1 等待校验 / 2 校验中 / 3 等待下载 / 4 下载中 / 5 等待做种 / 6 做种</summary>
    public int Status { get; set; }
    public double PercentDone { get; set; }
    public long RateDownload { get; set; }
    public long SizeWhenDone { get; set; }
    public long LeftUntilDone { get; set; }
    public int PeersConnected { get; set; }
    public int PeersSendingToUs { get; set; }
    public int Seeders { get; set; }
    public double MetadataPercent { get; set; } = 1.0;
    public string ErrorString { get; set; } = "";
    public string Dir { get; set; } = "";
    /// <summary>是否已下完（用于区分「下完后停止做种」和「用户手动暂停」）。</summary>
    public bool IsFinished { get; set; }

    public static BtTask Parse(JsonElement e)
    {
        var t = new BtTask
        {
            Hash = Str(e, "hashString"),
            Name = Str(e, "name"),
            Status = (int)Num(e, "status"),
            PercentDone = NumD(e, "percentDone"),
            RateDownload = Num(e, "rateDownload"),
            SizeWhenDone = Num(e, "sizeWhenDone"),
            LeftUntilDone = Num(e, "leftUntilDone"),
            PeersConnected = (int)Num(e, "peersConnected"),
            PeersSendingToUs = (int)Num(e, "peersSendingToUs"),
            MetadataPercent = NumD(e, "metadataPercentComplete", 1.0),
            ErrorString = Str(e, "errorString"),
            Dir = Str(e, "downloadDir"),
            IsFinished = e.TryGetProperty("isFinished", out var fin) && fin.ValueKind == JsonValueKind.True,
        };

        // 做种者数取各 tracker 上报的最大值：同一个 swarm 每个 tracker 都知道一部分，
        // 累加会重复计数，最大值更接近真实规模。
        if (e.TryGetProperty("trackerStats", out var stats) && stats.ValueKind == JsonValueKind.Array)
        {
            int best = 0;
            foreach (var s in stats.EnumerateArray())
            {
                int n = (int)Num(s, "seederCount");
                if (n > best) best = n;
            }
            t.Seeders = best;
        }
        return t;
    }

    static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";

    static long Num(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n : 0;

    static double NumD(JsonElement e, string name, double fallback = 0)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
}
