// GeZi 飞牛版 Web 服务 —— ASP.NET Core Minimal API
// 功能：凭证配置 → 分享链接解析 → 列文件 → 提交下载 → 实时进度 → 任务管理
// 基于已在 Linux/.NET 8 验证通过的 Core + Providers + DownloadEngine 三层。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using GeZi.Core.Api;
using GeZi.Core.Support;
using GeZi.DownloadEngine;
using GeZi.DownloadEngine.Storage;
using GeZi.Providers;
using GeZi.Providers.Qr;
using GeZi.Providers.Shared;
using GeZi.Web;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// ---- 站点加密（HTTP Basic Auth）----
// 前端所有请求都走同源 fetch，浏览器拿到 401 挑战会弹登录框，认证一次后自动带上。
// 配置：GEZI_AUTH="用户名:密码"，或分别给 GEZI_AUTH_USER / GEZI_AUTH_PASS。
// 置空即关闭加密（局域网调试方便）。密码按 UTF-8 解码，支持中文。
string authSpec = Environment.GetEnvironmentVariable("GEZI_AUTH") ?? "";
int authColon = authSpec.IndexOf(':');
string authUser = authColon > 0 ? authSpec.Substring(0, authColon) : (Environment.GetEnvironmentVariable("GEZI_AUTH_USER") ?? "");
string authPass = authColon > 0 ? authSpec.Substring(authColon + 1) : (Environment.GetEnvironmentVariable("GEZI_AUTH_PASS") ?? "");
bool authOn = authUser.Length > 0 && authPass.Length > 0;
if (authOn)
{
    // 定长比较，避免按字符提前返回泄漏前缀。
    static bool SecretEquals(string a, string b)
        => System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
               Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    app.Use(async (ctx, next) =>
    {
        string header = ctx.Request.Headers["Authorization"].ToString();
        if (header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            string decoded = "";
            try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header.Substring(6).Trim())); }
            catch { decoded = ""; }
            int idx = decoded.IndexOf(':');
            if (idx > 0)
            {
                string u = decoded.Substring(0, idx);
                string p = decoded.Substring(idx + 1);
                // 两项都算完再判断（短路会泄漏「用户名对不对」）。
                bool okUser = SecretEquals(u, authUser);
                bool okPass = SecretEquals(p, authPass);
                if (okUser & okPass) { await next(); return; }
            }
        }

        ctx.Response.StatusCode = 401;
        // charset=UTF-8：不加这句，Chrome 对非 ASCII 密码会用 Latin-1 编码，中文密码永远对不上。
        ctx.Response.Headers["WWW-Authenticate"] = "Basic realm=\"GeZi\", charset=\"UTF-8\"";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync("需要登录：请输入站点用户名和密码");
    });
}

// ---- 路径配置（环境变量可覆盖，便于容器挂载）----
string dataDir = Environment.GetEnvironmentVariable("GEZI_DATA") ?? AppContext.BaseDirectory;
string downloadDir = Environment.GetEnvironmentVariable("GEZI_DOWNLOADS") ?? Path.Combine(dataDir, "downloads");
string credFile = Path.Combine(dataDir, "creds.json");
string settingsFile = Path.Combine(dataDir, "settings.json");
string logFile = Path.Combine(dataDir, "web.log");
Directory.CreateDirectory(downloadDir);
Directory.CreateDirectory(dataDir);

// ---- 保存位置（下载根目录下的子目录，可自定义）----
string downloadRoot = Path.GetFullPath(downloadDir);
// NAS 上的真实路径（仅用于界面展示 / 允许用户直接粘贴宿主路径）
string hostRoot = (Environment.GetEnvironmentVariable("GEZI_DOWNLOADS_HOST") ?? "").TrimEnd('/');
object setLock = new object();
AppSettings LoadSettings()
{
    lock (setLock)
    {
        try
        {
            if (!File.Exists(settingsFile)) return new AppSettings();
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsFile)) ?? new AppSettings();
        }
        catch { return new AppSettings(); }
    }
}
void SaveSettings(AppSettings s)
{
    lock (setLock)
    {
        File.WriteAllText(settingsFile, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
    }
}
// 把用户输入的子目录解析成绝对路径，并确保**不跳出下载根目录**（防 ../ 越界）
string ResolveDir(string subdir)
{
    if (string.IsNullOrWhiteSpace(subdir)) return downloadRoot;
    string clean = subdir.Replace('\\', '/').Trim();
    if (hostRoot.Length > 0 && clean.StartsWith(hostRoot, StringComparison.Ordinal))
        clean = clean.Substring(hostRoot.Length);
    clean = clean.Trim('/');
    var segs = clean.Split('/', StringSplitOptions.RemoveEmptyEntries)
                     .Where(x => x != "." && x != "..").ToArray();
    string dir = Path.GetFullPath(Path.Combine(downloadRoot, Path.Combine(segs)));
    if (!dir.Equals(downloadRoot, StringComparison.Ordinal) && !dir.StartsWith(downloadRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        throw new InvalidOperationException("保存位置必须位于下载根目录内");
    return dir;
}
// 同名文件不覆盖，自动加 (1)(2) 后缀
string UniquePath(string dir, string fileName)
{
    string p = Path.Combine(dir, fileName);
    if (!File.Exists(p)) return p;
    string stem = Path.GetFileNameWithoutExtension(fileName);
    string ext = Path.GetExtension(fileName);
    for (int i = 1; i < 1000; i++)
    {
        p = Path.Combine(dir, stem + " (" + i + ")" + ext);
        if (!File.Exists(p)) return p;
    }
    return Path.Combine(dir, Guid.NewGuid().ToString("N")[..6] + "_" + fileName);
}

// ---- 日志：有界队列 + 单个后台写手 ----
//
// 🚨 2026-12-06 事故：下载被「写日志」拖死。
//   老实现每写一行都做三件重活：
//     ① new FileInfo(logFile)  → 一次 stat
//     ② File.AppendAllText     → 打开/定位/追加/关闭，**每行开关一次文件**
//     ③ 超过 2MB 就把整个文件 ReadAllLines + WriteAllLines 重写一遍
//   512 条连接每秒几千行时，磁盘和 btrfs 的 inode 锁被这些操作占满，
//   而且这个函数**没有锁**：多线程同时轮转就是互相踩。
//   实测表现：任务只剩 1~2 条连接在动（0.4 MB/s），新提交的任务
//   停在「开始下载」之后一动不动（0 连接、0 字节），因为 worker 全卡在写日志上。
//   另外 Console.WriteLine 在 docker 日志驱动跟不上时会阻塞管道 —— 再挂一层。
//
//   现在：Log() 只往有界队列里塞一个字符串（纳秒级），真正的落盘由一个后台写手
//   批量顺序做；队列满了丢最旧的（日志不能反过来影响被观测的下载）。
var logQueue = System.Threading.Channels.Channel.CreateBounded<(DateTime At, string Msg)>(
    new System.Threading.Channels.BoundedChannelOptions(8192)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
    });
long logDropped = 0;

void Log(string msg)
{
    if (!logQueue.Writer.TryWrite((DateTime.Now, msg ?? "")))
    {
        System.Threading.Interlocked.Increment(ref logDropped);
    }
}

async Task LogWriterAsync()
{
    var buf = new StringBuilder(1 << 16);
    bool echo = Environment.GetEnvironmentVariable("GEZI_CONSOLE") == "1";
    FileStream fs = null;
    long written = 0;
    try
    {
        while (true)
        {
            var item = await logQueue.Reader.ReadAsync().ConfigureAwait(false);
            do
            {
                buf.Append(item.At.ToString("HH:mm:ss ")).Append(item.Msg).Append('\n');
                // 只把「非逐分片调试」回显到 stdout：分片级日志量太大，
                // docker 日志驱动跟不上时 Console 会反压，把下载线程一起拖住。
                if (echo && !item.Msg.StartsWith("[调试]", StringComparison.Ordinal))
                {
                    Console.WriteLine(item.Msg);
                }
            }
            while (buf.Length < 32768 && logQueue.Reader.TryRead(out item));

            try
            {
                if (fs == null)
                {
                    fs = new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 16384);
                    written = fs.Length;
                }
                byte[] bytes = Encoding.UTF8.GetBytes(buf.ToString());
                await fs.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                await fs.FlushAsync().ConfigureAwait(false);
                written += bytes.Length;
                buf.Clear();

                long dropped = System.Threading.Interlocked.Exchange(ref logDropped, 0);
                if (dropped > 0)
                {
                    byte[] note = Encoding.UTF8.GetBytes(
                        DateTime.Now.ToString("HH:mm:ss ") + "（队列满，丢弃 " + dropped + " 行日志）\n");
                    await fs.WriteAsync(note, 0, note.Length).ConfigureAwait(false);
                    await fs.FlushAsync().ConfigureAwait(false);
                    written += note.Length;
                }

                // 轮转：换新文件再改名，绝不在原地重写（原地重写会把写入者与读者一起卡住）
                if (written > 8L * 1024 * 1024)
                {
                    try
                    {
                        await fs.DisposeAsync().ConfigureAwait(false);
                        fs = null;
                        File.Move(logFile, logFile + ".1", true);
                        written = 0;
                    }
                    catch { if (fs == null) { } }
                }
            }
            catch
            {
                // 落盘失败（磁盘满/只读）就别再抛：日志不能杀进程
                buf.Clear();
                try { if (fs != null) { await fs.DisposeAsync().ConfigureAwait(false); } } catch { }
                fs = null;
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
    }
    catch { /* 写手退出即静默：下载不受影响 */ }
}

_ = Task.Run(LogWriterAsync);

// 把二维码内容渲染成 SVG（服务端生成，前端直接插入，省一个二维码库）
string QrSvg(string text)
{
    bool[,] m = QrEncoder.Encode(text);
    int n = m.GetLength(0);
    const int quiet = 3;
    int side = n + quiet * 2;
    var sb = new StringBuilder(4096);
    sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 ").Append(side).Append(' ').Append(side)
      .Append("\" width=\"100%\" height=\"100%\" shape-rendering=\"crispEdges\" role=\"img\" aria-label=\"登录二维码\">")
      .Append("<rect width=\"100%\" height=\"100%\" fill=\"#FFFFFF\"/>")
      .Append("<path fill=\"#111111\" d=\"");
    for (int r = 0; r < n; r++)
        for (int c = 0; c < n; c++)
            if (m[r, c]) sb.Append('M').Append(c + quiet).Append(' ').Append(r + quiet).Append("h1v1h-1z");
    sb.Append("\"/></svg>");
    return sb.ToString();
}

object credLock = new object();
CredStore LoadCreds()
{
    lock (credLock)
    {
        if (!File.Exists(credFile)) return new CredStore();
        try
        {
            var c = JsonSerializer.Deserialize<CredStore>(File.ReadAllText(credFile)) ?? new CredStore();
            c.QuarkCookie = Unprotect(c.QuarkCookie);
            c.UcCookie = Unprotect(c.UcCookie);
            c.RefreshToken = Unprotect(c.RefreshToken);
            c.AccessToken = Unprotect(c.AccessToken);
            c.AliyunDevicePrivateKey = Unprotect(c.AliyunDevicePrivateKey);
            c.PanToken = Unprotect(c.PanToken);
            return c;
        }
        catch (Exception e) { Log("读取凭证失败: " + e.Message); return new CredStore(); }
    }
}
string Unprotect(string v)
{
    try { return string.IsNullOrEmpty(v) ? "" : (SecretProtector.IsProtected(v) ? SecretProtector.UnprotectField(v) : v); }
    catch { return v; }
}
void SaveCreds(CredStore c)
{
    lock (credLock)
    {
        var enc = new CredStore
        {
            QuarkCookie = Protect(c.QuarkCookie),
            UcCookie = Protect(c.UcCookie),
            RefreshToken = Protect(c.RefreshToken),
            AccessToken = Protect(c.AccessToken),
            AliyunDeviceId = c.AliyunDeviceId,
            AliyunDevicePrivateKey = Protect(c.AliyunDevicePrivateKey),
            PanToken = Protect(c.PanToken),
            CaptchaToken = c.CaptchaToken,
            DeviceId = c.DeviceId,
        };
        File.WriteAllText(credFile, JsonSerializer.Serialize(enc, new JsonSerializerOptions { WriteIndented = true }));
        try { File.SetUnixFileMode(credFile, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
    }
}
string Protect(string v)
{
    try { return string.IsNullOrEmpty(v) ? "" : SecretProtector.ProtectField(v); }
    catch { return v; }
}
PanCredential ToPanCred(CredStore c) => new PanCredential
{
    QuarkCookie = c.QuarkCookie, UcCookie = c.UcCookie,
    RefreshToken = c.RefreshToken, AccessToken = c.AccessToken,
    AliyunDeviceId = c.AliyunDeviceId, AliyunDevicePrivateKey = c.AliyunDevicePrivateKey,
    PanToken = c.PanToken, CaptchaToken = c.CaptchaToken, DeviceId = c.DeviceId,
};

var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
var tasks = new ConcurrentDictionary<string, TaskInfo>();

// ---- 任务快照：升级镜像重建容器时，不该把正在下的一批任务从列表里抹掉 ----
// 只存「重启后还能救回来」的字段（分享位置 + 目标路径 + 线程数）：Dest 不变才能命中
// 磁盘上的 .geziresume / .geziparts。恢复出来的任务统一标 failed（界面上就是个红行 + ▶），
// 点 ▶ 走既有的 restart 流程重新取链，从断点续传，一个字节都不重下。
string tasksFile = Path.Combine(dataDir, "tasks.json");
void PersistTasks()
{
    try
    {
        var rows = tasks.Values
            .Where(t => t.Status != "done" && t.Status != "canceled")
            .OrderByDescending(t => t.Created)
            .Take(50)
            .Select(t => new TaskSnapshot
            {
                Id = t.Id, Name = t.Name, Url = t.Url, Dest = t.Dest,
                ShareUrl = t.ShareUrl, Fid = t.Fid, ParentFid = t.ParentFid,
                Subdir = t.Subdir, Threads = t.Threads, Cookie = t.Cookie, Referer = t.Referer,
                Kind = t.Kind.ToString(), Percent = t.Percent, Done = t.Done, Total = t.Total,
                Created = t.Created.ToString("o")
            }).ToArray();
        string tmp = tasksFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(rows, jsonOpts));
        File.Move(tmp, tasksFile, true);
    }
    catch (Exception e) { Log("任务快照写入失败：" + e.Message); }
}
_ = Task.Run(async () =>
{
    while (true)
    {
        try { await Task.Delay(5000).ConfigureAwait(false); } catch { break; }
        if (!tasks.IsEmpty) PersistTasks();
    }
});
try
{
    if (File.Exists(tasksFile))
    {
        var saved = JsonSerializer.Deserialize<List<TaskSnapshot>>(File.ReadAllText(tasksFile), jsonOpts);
        int restored = 0;
        foreach (var s in saved ?? new List<TaskSnapshot>())
        {
            if (s == null || string.IsNullOrEmpty(s.Id) || string.IsNullOrEmpty(s.Name)) continue;
            PanKind k = PanKind.Quark;
            try { if (!string.IsNullOrEmpty(s.Kind)) k = (PanKind)Enum.Parse(typeof(PanKind), s.Kind); } catch { }
            var ti = new TaskInfo
            {
                Id = s.Id, Name = s.Name, Url = s.Url ?? "", Dest = s.Dest ?? "",
                ShareUrl = s.ShareUrl ?? "", Fid = s.Fid ?? "", ParentFid = s.ParentFid ?? "",
                Subdir = s.Subdir ?? "", Cookie = s.Cookie ?? "", Referer = s.Referer ?? "",
                Kind = k, Threads = s.Threads > 0 ? s.Threads : 512,
                WantThreads = s.Threads > 0 ? s.Threads : 512,
                Cts = new CancellationTokenSource(),
                Status = "failed",
                Message = "服务重启（升级镜像）中断了这次下载，点 ▶ 从断点继续",
                Done = s.Done, Total = s.Total, Percent = s.Percent,
                Created = DateTime.TryParse(s.Created, out var ct) ? ct : DateTime.Now
            };
            ti.DropSlot();   // 恢复出来的任务不持有名额（幂等，本来也是 false）
            tasks[ti.Id] = ti;
            restored++;
        }
        if (restored > 0) Log("已恢复 " + restored + " 个任务快照（续传点都在磁盘上，点 ▶ 即可继续）");
    }
}
catch (Exception e) { Log("任务快照恢复失败：" + e.Message); }

// ---- 全任务共享的总并发（按网盘账号结算）----
//
// 🚨 为什么必须在这里夹一道：引擎里的 DownloadScheduler（PanConnBudget / 全局租约 /
//   softCap）在 Web 端**完全没被接进来** —— 每个任务直接调 FusionDownloader，
//   threads 填多少就真开多少。用户把 7 个分卷一起下（各 512）就是 3584 条并发请求，
//   夸克 CDN 直接不回包：日志里 1200+ 次「分片 N 下载出错，The operation has timed out」，
//   界面上就是「0 连接 / 0.0 MB/s」，新提交的任务连一个连接都拿不到。
//
//   现在由引擎里的 GlobalConnGate 统一收口（见 GlobalConnGate.cs），
//   这里只把上限透出给界面显示，不再自己算份额。
// 分片级调试日志开关（默认关，见 RunDownload 里的注释）
bool verboseEngineLog = Environment.GetEnvironmentVariable("GEZI_DEBUG") == "1";

// 所有任务共享的连接总数（由 GEZI_TOTAL_CONNS 决定硬上限；实际生效值会随失败率自适应升降）。
// 注意不能在这里存成局部变量：governor 每 2 秒可能改它，必须是每次请求现读。
GeZi.DownloadEngine.Transport.GlobalConnGate.LogSink = m => Log("[并发] " + m);

// 注意：这里**不再**按任务数静态分摊。静态分摊必须事先知道会有几个任务，
// 一批 6 个同时提交时算出来的份额会互相叠加（256 的预算被摊成 626 条实际连接，
// 512 的预算被摊成 1253 条，后者直接把服务端打成不回包）。
// 真正的上限现在由引擎里的 GlobalConnGate 动态控制：谁先拿许可谁先建连，
// 任务多了自然互相让位，总连接数恒 = GEZI_TOTAL_CONNS。

// ---- 同时在跑的任务数（任务级排队）----
//
// 🚨🚨 2026-12-07 01:10 用户实测「一口气勾 7 个分卷 → 全部 0~1.4%，一条连接都建不起来」：
//   7 个任务 × 512 worker = 3584 个分片同时抢 96~600 个许可，冷却日志连打四发
//   （20/40/80/160 秒）—— 服务端看到的是「同一账号在瞬间发起几千条建连」，
//   直接进入惩罚窗口，于是**所有任务一起趴窝**。
//
//   这不是「多任务不能下」，而是「多任务必须排队下」。网盘按账号结算并发，
//   同时开工的任务越多，每个任务分到的连接越少（吞吐 ≈ 连接数 × 单连接配额），
//   最后是每个文件都慢、而且更容易触发限流。
//
//   现在：真正在下的任务最多 GEZI_MAX_JOBS 个（默认 2），其余状态挂着 queued（界面显示「排队中」），
//   前面一完成立刻自动接上，续传点原样保留。想全速冲一个文件就把它设成 1。
int maxJobs = 1;
{
    string envJobs = Environment.GetEnvironmentVariable("GEZI_MAX_JOBS");
    int jv;
    if (int.TryParse(envJobs, out jv) && jv >= 1 && jv <= 16) maxJobs = jv;
}
var jobGate = new SemaphoreSlim(maxJobs, maxJobs);

// ---- 磁力下载（内置 Transmission，与 qBittorrent 完全独立）----
// 磁力链接里没有文件地址，只有一个 info-hash：必须先靠 DHT/tracker 找到持有分块的 peer，
// 协商出种子文件列表与 piece 布局，再按块向多个 peer 取数据 —— 这是完整的 P2P 协议栈，
// 不是「拿到一条 URL 然后分段拉」能替代的。所以内置一个 transmission-daemon 负责 BT，
// GeZi 只做任务编排、进度汇总和界面，两者通过本机 RPC（127.0.0.1:9091）沟通。
var bt = new TransmissionClient(
    Environment.GetEnvironmentVariable("BT_RPC") ?? "http://127.0.0.1:9091/transmission/rpc");
bool btReady = false;

// 磁力任务统一落在下载根目录下的「磁力」子目录：与网盘下载分开摆放，
// 但仍在同一个挂载卷里，文件页能直接看到、直接下载。
const string torrentSubdir = "磁力";

string NormalizeMagnet(string raw)
{
    if (string.IsNullOrWhiteSpace(raw)) return null;
    string s = raw.Trim().Trim('"', '\'', ' ');
    int idx = s.IndexOf("magnet:?", StringComparison.OrdinalIgnoreCase);
    if (idx > 0) s = s.Substring(idx);
    if (s.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) return s;
    // 也接受裸 info-hash（40 位十六进制 / 32 位 base32）
    if (System.Text.RegularExpressions.Regex.IsMatch(s, "^[0-9a-zA-Z]{32}$|^[0-9a-fA-F]{40}$"))
        return "magnet:?xt=urn:btih:" + s;
    return null;
}
string MagnetHash(string magnet)
{
    var m = System.Text.RegularExpressions.Regex.Match(magnet, "urn:btih:([0-9a-zA-Z]+)");
    if (!m.Success) return magnet.Length > 12 ? magnet.Substring(0, 12) : magnet;
    string h = m.Groups[1].Value;
    return h.Length > 12 ? h.Substring(0, 12) : h;
}

void ApplyTorrent(BtTask a, TaskInfo ti)
{
    if (!string.IsNullOrEmpty(a.Name) && !ti.NameFixed) ti.Name = a.Name;
    ti.Total = a.SizeWhenDone;
    ti.Done = Math.Max(0, a.SizeWhenDone - a.LeftUntilDone);
    ti.Conns = a.PeersConnected;
    ti.Seeders = a.Seeders;
    // BT 速度普遍低于 1 MB/s，统一用「xx KB/s / x.x MB/s」带单位，避免一片 0.0
    ti.Speed = a.RateDownload >= 1048576
        ? (a.RateDownload / 1048576.0).ToString("0.0") + " MB/s"
        : (a.RateDownload / 1024.0).ToString("0") + " KB/s";
    if (a.Dir.Length > 0)
        ti.Subdir = Path.GetRelativePath(downloadRoot, a.Dir).Replace('\\', '/').Trim('.').Trim('/');

    // 元数据还没到：sizeWhenDone 为 0，进度按「种子元数据完成度」显示
    if (a.SizeWhenDone == 0)
    {
        ti.Percent = Math.Round(a.MetadataPercent * 100, 1);
        if (a.Status == 0) { ti.Status = "running"; ti.Pause.Pause(); ti.Phase = "已暂停"; }
        else { ti.Status = "running"; ti.Pause.Resume(); ti.Phase = "获取种子元数据"; }
        if (!string.IsNullOrEmpty(a.ErrorString)) { ti.Status = "failed"; ti.Message = a.ErrorString; ti.Phase = "失败"; }
        return;
    }

    ti.Percent = Math.Round(a.PercentDone * 100, 2);
    switch (a.Status)
    {
        case 0: // 已停止：可能是用户暂停，也可能是下完就停止做种（ratio-limit=0）
            if (a.IsFinished || a.PercentDone >= 1.0)
            {
                ti.Status = "done"; ti.Percent = 100; ti.Done = ti.Total;
                ti.Phase = "已完成"; ti.Speed = "";
            }
            else
            {
                ti.Status = "running"; ti.Pause.Pause(); ti.Phase = "已暂停";
            }
            break;
        case 1:
        case 2:
            ti.Status = "running"; ti.Pause.Resume(); ti.Phase = "校验文件"; break;
        case 3:
            ti.Status = "queued"; ti.Phase = "排队中"; break;
        case 4:
            ti.Status = "running"; ti.Pause.Resume();
            ti.Phase = a.RateDownload > 0 ? "下载中" : "等待做种者"; break;
        case 5:
            ti.Status = "running"; ti.Phase = "等待做种"; break;
        case 6:
            ti.Status = "done"; ti.Percent = 100; ti.Done = ti.Total; ti.Phase = "已完成"; ti.Speed = "";
            break;
    }
    if (!string.IsNullOrEmpty(a.ErrorString))
    {
        ti.Status = "failed"; ti.Message = a.ErrorString; ti.Phase = "失败";
    }
}

void SyncTorrents(List<BtTask> list)
{
    foreach (var a in list)
    {
        TaskInfo ti = null;
        foreach (var t in tasks.Values)
        {
            if (!t.IsTorrent) continue;
            if (t.Gid == a.Hash || t.Id == a.Hash) { ti = t; break; }
        }
        if (ti == null)
        {
            // 容器重启后 Transmission 会恢复未完成任务，GeZi 这边补建条目
            ti = new TaskInfo
            {
                Id = a.Hash, Gid = a.Hash, IsTorrent = true, Status = "running",
                Url = "", Dest = a.Dir, Cts = new CancellationTokenSource(),
                Name = string.IsNullOrEmpty(a.Name)
                    ? "磁力任务 " + (a.Hash.Length > 8 ? a.Hash.Substring(0, 8) : a.Hash)
                    : a.Name,
            };
            tasks[a.Hash] = ti;
            Log("磁力任务已在引擎中，补建条目 " + a.Hash);
        }
        ApplyTorrent(a, ti);
    }
}

async Task PollBtAsync()
{
    for (int i = 0; i < 60 && !btReady; i++)
    {
        try
        {
            string v = await bt.VersionAsync();
            btReady = true;
            Log("磁力引擎就绪：Transmission " + v);
        }
        catch { await Task.Delay(500); }
    }
    if (!btReady)
    {
        Log("磁力引擎不可用：Transmission RPC 无响应，磁力下载已禁用（网盘下载不受影响）");
        return;
    }
    while (true)
    {
        try { SyncTorrents(await bt.ListAsync()); }
        catch (Exception e) { Log("磁力状态同步失败: " + e.Message); }
        await Task.Delay(1500);
    }
}

// 把网盘层的诊断输出接到本服务日志：4xx/5xx 的原始响应体、限流与退避都会落到 web.log，
// 出现「登录态已失效(401)」这类结论时能直接看到服务端到底回了什么。
GeZi.Providers.Quark.QuarkClient.Diag = m => Log("diag " + m);
GeZi.Providers.Quark.QuarkSession.DiagSink = m => Log("diag " + m);

// ---- API ----

// 凭证体检：对已配置的网盘各做一次轻量校验，明确告知"掉线"而不是等下载时才发现
app.MapGet("/api/creds/check", async (HttpContext ctx) =>
{
    var store = LoadCreds();
    var cred = ToPanCred(store);
    var items = new List<object>();
    foreach (var kind in new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei })
    {
        bool configured = kind switch
        {
            PanKind.Quark => !string.IsNullOrEmpty(store.QuarkCookie),
            PanKind.Uc => !string.IsNullOrEmpty(store.UcCookie),
            PanKind.Aliyun => !string.IsNullOrEmpty(store.RefreshToken) || !string.IsNullOrEmpty(store.AccessToken),
            PanKind.Xunlei => !string.IsNullOrEmpty(store.PanToken),
            _ => false,
        };
        if (!configured) continue;

        bool ok = false; string nick = ""; string err = "";
        try
        {
            using var p = PanProviderRegistry.Create(kind, cred);
            if (p == null) err = "无法创建客户端（凭证格式不完整）";
            else
            {
                var (o, n) = await p.ValidateAsync(ctx.RequestAborted);
                ok = o; nick = n ?? "";
                if (!ok) err = string.IsNullOrEmpty(p.LastError) ? "登录态无效" : p.LastError;
            }
        }
        catch (Exception e) { err = e.Message; }
        items.Add(new { kind = kind.ToString().ToLowerInvariant(), ok, nick, error = err });
    }
    return Results.Ok(new { items });
});

app.MapGet("/api/creds", () =>
{
    var c = LoadCreds();
    return Results.Json(new
    {
        quark = !string.IsNullOrEmpty(c.QuarkCookie),
        uc = !string.IsNullOrEmpty(c.UcCookie),
        aliyun = !string.IsNullOrEmpty(c.RefreshToken) || !string.IsNullOrEmpty(c.AccessToken),
        xunlei = !string.IsNullOrEmpty(c.PanToken),
    });
});

app.MapPost("/api/creds", async (HttpContext ctx) =>
{
    var body = await JsonSerializer.DeserializeAsync<CredStore>(ctx.Request.Body, jsonOpts) ?? new CredStore();
    var old = LoadCreds();
    if (body.QuarkCookie == "__KEEP__") body.QuarkCookie = old.QuarkCookie;
    if (body.UcCookie == "__KEEP__") body.UcCookie = old.UcCookie;
    if (body.RefreshToken == "__KEEP__") body.RefreshToken = old.RefreshToken;
    if (body.AccessToken == "__KEEP__") body.AccessToken = old.AccessToken;
    if (body.AliyunDevicePrivateKey == "__KEEP__") body.AliyunDevicePrivateKey = old.AliyunDevicePrivateKey;
    if (body.AliyunDeviceId == "__KEEP__") body.AliyunDeviceId = old.AliyunDeviceId;
    if (body.DeviceId == "__KEEP__") body.DeviceId = old.DeviceId;
    if (body.CaptchaToken == "__KEEP__") body.CaptchaToken = old.CaptchaToken;
    if (body.PanToken == "__KEEP__") body.PanToken = old.PanToken;
    SaveCreds(body);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/parse", async (HttpContext ctx) =>
{
    try
    {
        var req = await JsonSerializer.DeserializeAsync<ParseReq>(ctx.Request.Body, jsonOpts);
        if (req == null || string.IsNullOrWhiteSpace(req.Url)) return Results.BadRequest(new { error = "链接为空" });
        var shareRef = PanUrlParser.Parse(req.Url);
        if (shareRef == null) return Results.BadRequest(new { error = "无法识别的网盘链接（支持夸克/UC/阿里/迅雷）" });

        var cred = ToPanCred(LoadCreds());
        using var provider = PanProviderRegistry.Create(shareRef.Kind, cred);
        if (provider == null) return Results.BadRequest(new { error = "无法创建网盘客户端" });

        string parentFid = string.IsNullOrEmpty(req.ParentFid) ? (shareRef.StartFid ?? "0") : req.ParentFid;
        var files = await provider.ListShareAsync(shareRef, parentFid, ctx.RequestAborted);
        var list = files.Select(f => new
        {
            fid = f.Fid, name = f.Name, size = f.Size, isDir = f.IsDir,
            token = f.Token, md5 = f.Md5, sha256 = f.Sha256,
        }).ToList();
        return Results.Ok(new
        {
            kind = shareRef.Kind.ToString(),
            kindName = PanUrlParser.DisplayNameOf(shareRef.Kind),
            shareId = shareRef.ShareId,
            passcode = shareRef.Passcode,
            startFid = shareRef.StartFid,
            files = list,
        });
    }
    catch (Exception e)
    {
        Log("parse 异常: " + e);
        return Results.Ok(new { error = e.Message, files = new object[0] });
    }
});

// 展开文件夹：递归列出其下所有文件（含子目录），供"勾选整个文件夹"使用
app.MapPost("/api/expand", async (HttpContext ctx) =>
{
    try
    {
        var req = await JsonSerializer.DeserializeAsync<ParseReq>(ctx.Request.Body, jsonOpts);
        if (req == null || string.IsNullOrWhiteSpace(req.Url)) return Results.BadRequest(new { error = "链接为空" });
        var shareRef = PanUrlParser.Parse(req.Url);
        if (shareRef == null) return Results.BadRequest(new { error = "无法识别的网盘链接（支持夸克/UC/阿里/迅雷）" });
        string dirFid = string.IsNullOrEmpty(req.ParentFid) ? (shareRef.StartFid ?? "0") : req.ParentFid;

        var cred = ToPanCred(LoadCreds());
        using var provider = PanProviderRegistry.Create(shareRef.Kind, cred);
        if (provider == null) return Results.BadRequest(new { error = "无法创建网盘客户端" });

        var (files, truncated) = await ShareTree.ExpandAsync(provider, shareRef, dirFid, ctx.RequestAborted);
        return Results.Ok(new
        {
            files = files.Select(f => new { fid = f.Fid, name = f.Name, size = f.Size, dirFid = f.DirFid }).ToList(),
            count = files.Count,
            truncated,
        });
    }
    catch (Exception e)
    {
        Log("expand 异常: " + e);
        return Results.BadRequest(new { error = e.Message });
    }
});

app.MapPost("/api/download", async (HttpContext ctx) =>
{
    try
    {
        var req = await JsonSerializer.DeserializeAsync<DownloadReq>(ctx.Request.Body, jsonOpts);
        if (req == null) return Results.BadRequest(new { error = "请求为空" });

        string url = req.Url ?? "";
        PanKind kind = req.Kind;
        // 换链回调：直链 TTL 只有 300 秒，4.2GB 的文件按 2MB/s 要下 35 分钟，
        // 中途必然过期；而且夸克给新链会重开「突发窗口」，掉速时换链是唯一有效的提速手段。
        // 引擎侧（FusionDownloader）早就写好了 401/412 自愈、降速自愈、链龄预检三条路径，
        // 但它们全部依赖 job.LinkRefresher —— 之前这里没接，所以那些机制从来没生效过。
        Func<CancellationToken, Task<string>> linkRefresher = null;
        string referer = req.Referer ?? "";
        string cookie = req.Cookie ?? "";
        var storedIds = new List<string>();

        if (!string.IsNullOrEmpty(req.ShareUrl) && !string.IsNullOrEmpty(req.Fid))
        {
            var shareRef = PanUrlParser.Parse(req.ShareUrl);
            if (shareRef == null) return Results.BadRequest(new { error = "无法识别分享链接" });
            kind = shareRef.Kind;
            var cred = ToPanCred(LoadCreds());
            using var provider = PanProviderRegistry.Create(shareRef.Kind, cred);
            if (provider == null) return Results.BadRequest(new { error = "无法创建网盘客户端" });
            // 关键修复：按「当前目录」列，而不是永远列分享根目录。
            // 之前一律用 StartFid，用户进入子文件夹后再下载就会「找不到选中文件」。
            string lookFid = string.IsNullOrEmpty(req.ParentFid)
                ? (shareRef.StartFid ?? "0")
                : req.ParentFid;
            var files = await provider.ListShareAsync(shareRef, lookFid, ctx.RequestAborted);
            var picked = files.FirstOrDefault(f => f.Fid == req.Fid);
            if (picked == null)
                picked = await ShareTree.FindAsync(provider, shareRef, lookFid, req.Fid, ctx.RequestAborted);
            if (picked == null) return Results.BadRequest(new { error = "找不到选中文件（可能已移动或删除）" });
            var links = await provider.GetShareDownloadLinksAsync(shareRef, new[] { picked }, ctx.RequestAborted);
            var link = links.FirstOrDefault();
            if (link == null) return Results.BadRequest(new { error = "取直链失败: " + (provider.LastError ?? "") });
            url = link.DownloadUrl;
            // 2026-12-06：夸克/UC 的分享直链**绑定登录态**，CDN 在没有任何 Cookie 时
            // 一律回 412 Precondition Failed（Tengine 反盗链），与 UA/Referer 无关。
            // 所以下载请求必须带上账号 Cookie；Referer 交给引擎的夸克默认值。
            if (kind == PanKind.Quark) { cookie = LoadCreds().QuarkCookie ?? ""; referer = ""; }
            else if (kind == PanKind.Uc) { cookie = LoadCreds().UcCookie ?? ""; referer = ""; }
            else try { referer = "https://" + new Uri(url).Host + "/"; } catch { }
            if (!string.IsNullOrEmpty(link.StoredId)) storedIds = new List<string> { link.StoredId };
            {
                // 用「新建 provider」的方式取新链：请求作用域里的 provider 会被 using 释放，
                // 而换链发生在几分钟之后，必须自己开一个。
                var shareRefKeep = shareRef;
                var pickedKeep = picked;
                PanKind kindKeep = kind;
                linkRefresher = async (ct) =>
                {
                    var cred2 = ToPanCred(LoadCreds());
                    using var p2 = PanProviderRegistry.Create(kindKeep, cred2);
                    if (p2 == null) return null;
                    var ls2 = await p2.GetShareDownloadLinksAsync(shareRefKeep, new[] { pickedKeep }, ct);
                    var l2 = ls2 == null ? null : ls2.FirstOrDefault();
                    if (l2 == null || string.IsNullOrEmpty(l2.DownloadUrl))
                    {
                        Log("换链失败 " + pickedKeep.Name + "：" + (p2.LastError ?? "没有返回直链"));
                        return null;
                    }
                    Log("换链成功 " + pickedKeep.Name + " -> " + l2.DownloadUrl.Substring(0, Math.Min(60, l2.DownloadUrl.Length)));
                    return l2.DownloadUrl;
                };
            }
            Log("取链成功 " + picked.Name + " -> " + url.Substring(0, Math.Min(80, url.Length)));
        }

        if (string.IsNullOrEmpty(url)) return Results.BadRequest(new { error = "下载地址为空" });

        string id = Guid.NewGuid().ToString("N")[..12];
        string fileName = WebAssets.Sanitize(string.IsNullOrEmpty(req.Name) ? WebAssets.UrlFileName(url) : req.Name);
        // 保存位置已锁定：根目录固定为挂载的下载目录，subdir 只用于「文件夹下载时保留子目录」
        string subdir = req.Subdir ?? "";
        string destDir;
        try { destDir = ResolveDir(subdir); }
        catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        Directory.CreateDirectory(destDir);
        // 🚨🚨 2026-12-07 01:05 修「失败后重提同一文件会从头下、还多出一个副本」：
        //
        //   原来这里无条件 UniquePath：只要目标文件存在就改名成「名称 (1).扩展名」。
        //   而失败/暂停的任务会把半成品留在原地 —— 实测 4.28GB 的分卷下到 1.7GB 时失败，
        //   文件 `xxx` 和续传快照 `xxx.geziresume`、分片目录 `xxx.geziparts` 都还在。
        //   用户重新提交时 dest 变成 `xxx (1)`：
        //     · 续传快照是按**目标路径**定位的，路径一变就永远接不上 → 从 0 开始下；
        //     · 旧的 1.7GB 半成品留在原地，变成谁也认不出的垃圾。
        //
        //   现在：只要同名 `.geziresume` 在，就说明「这是下了一半的同一个文件」，
        //   直接沿用原路径续传，不新建副本。（真想重下一份，先删文件或续传快照即可。）
        //   同时必须排除「同一路径已经被另一个 running/queued 任务占着」的情况 ——
        //   两个任务共用一个 dest 会互相踩写指针，那比重新下更糟。
        string baseDest = Path.Combine(destDir, fileName);
        bool destBusy = false;
        foreach (var kv in tasks)
        {
            string st0 = kv.Value.Status;
            if ((st0 == "running" || st0 == "queued")
                && string.Equals(kv.Value.Dest, baseDest, StringComparison.OrdinalIgnoreCase))
            {
                destBusy = true;
                break;
            }
        }
        string dest;
        if (!destBusy && File.Exists(baseDest) && File.Exists(baseDest + ".geziresume"))
        {
            dest = baseDest;
            Log("续传：" + fileName + " 命中未完成的下载（有 .geziresume），沿用原路径，不新建副本");
        }
        else
        {
            dest = UniquePath(destDir, fileName);
        }
        fileName = Path.GetFileName(dest);
        // 默认 512 条线路（与原版一致）；设置页可调 1–512。
        // 再按「总并发 ÷ 同时下载任务数」夹一道，避免多任务一起打满把 CDN 打死（见 EffectiveThreads）。
        int threads = req.Threads > 0 ? Math.Min(req.Threads, 512) : 512;
        int wantedThreads = threads;

        var ti = new TaskInfo
        {
            Id = id, Name = fileName, Url = url, Dest = dest, Status = "queued",
            Cts = new CancellationTokenSource(), StoredIds = storedIds, Kind = kind,
            Threads = threads, WantThreads = wantedThreads,
            // 记住「从哪来」：失败后点「重新开始」要靠它回到分享重新取链，
            // 并沿用同一个 Dest 命中续传点。
            ShareUrl = req.ShareUrl ?? "", Fid = req.Fid ?? "", ParentFid = req.ParentFid ?? "",
            Cookie = cookie, Referer = referer,
            Subdir = Path.GetRelativePath(downloadRoot, destDir).Replace('\\','/').Trim('.'),
        };
        tasks[id] = ti;
        PersistTasks();
        _ = Task.Run(() => RunJob(ti, url, dest, threads, cookie, referer, kind, linkRefresher));
        return Results.Ok(new { id, name = fileName });
    }
    catch (Exception e)
    {
        Log("download 提交异常: " + e);
        return Results.BadRequest(new { error = e.Message });
    }
});

/// <summary>
/// 任务级排队：拿到「同时下载名额」才真正开始，否则一直挂着 queued。
/// 名额释放（任务完成/失败/取消/**暂停**）后，排在最前面的任务自动接上。
/// </summary>
async Task RunJob(TaskInfo ti, string url, string dest, int threads, string cookie, string referer, PanKind kind,
    Func<CancellationToken, Task<string>> linkRefresher)
{
    // 记住这一轮的参数：暂停后要能原样重起一轮（续传），不用回分享重新取链。
    ti.RunUrl = url; ti.RunThreads = threads; ti.RunCookie = cookie; ti.RunReferer = referer;
    ti.RunKind = kind; ti.RunRefresher = linkRefresher;

    if (jobGate.CurrentCount == 0)
    {
        ti.Status = "queued";
        ti.Message = "排队中：同时最多 " + maxJobs + " 个任务，前面的完成后自动开始（续传点已保留）";
        Log("任务排队 " + ti.Name + "（名额已满，" + maxJobs + "/" + maxJobs + "）");
    }

    // 🚨🚨 2026-12-07 01:25 修「取消后名额不归还，后面所有任务永久卡在『排队中』」：
    //   原来只在 RunDownload 返回后的 finally 里 Release。但引擎的取消收尾不是瞬时的
    //   （512 条连接要逐条退出，还可能卡在重试/等待里），这段窗口内名额一直被占着，
    //   后面排队的任务一个都进不来。实测：取消 part2 后 part1 等了 40 秒仍是 queued。
    //   现在：① 取消令牌一响就释放名额（幂等）；② RunDownload 正常返回时再兜一次底。
    //
    // 🚨🚨 2026-12-07 01:40 用户新反馈「暂停后排队任务不会自动开始」：
    //   暂停既不属于「完成」也不属于「取消」，任务照样占着名额（引擎只是卡在暂停点），
    //   于是队列整条停摆。暂停本质就是「我不下了」—— 名额必须立刻让出去。
    //   现在 ReleaseSlot / AcquireSlot 挂到 TaskInfo 上，/pause、/resume 直接调用：
    //     · 暂停 → 归还名额 → 排队的任务立刻开始（同时 ChunkDownloader 主动断连接、
    //       把 GlobalConnGate 的许可也还掉，否则新任务拿不到连接，等于假开始）；
    //     · 继续 → 名额还在就原地恢复；名额已被别人拿走就先排队，抢到再自动继续。
    void ReleaseSlot()
    {
        if (!ti.DropSlot()) return;              // 幂等：同一时刻只还一次
        try { jobGate.Release(); } catch (SemaphoreFullException) { }
        Log("[排队] 名额归还（" + ti.Name + "），剩余空位 " + jobGate.CurrentCount);
        // 名额一空出来，把还在排队的任务往前挪一格（界面文案跟着更新）
        foreach (var kv in tasks)
        {
            if (kv.Value.Status == "queued")
            {
                kv.Value.Message = "排队中：同时最多 " + maxJobs + " 个任务，前面的完成后自动开始（续传点已保留）";
                break;
            }
        }
    }

    async Task<bool> AcquireSlotAsync(CancellationToken ct)
    {
        await jobGate.WaitAsync(ct).ConfigureAwait(false);
        if (ti.ClaimSlot()) return true;
        // 已经持有时又抢了一个（不该发生）：把多出来的还回去，别把名额吞掉
        try { jobGate.Release(); } catch (SemaphoreFullException) { }
        return true;
    }

    ti.SlotRelease = ReleaseSlot;
    ti.SlotAcquire = AcquireSlotAsync;

    using var cancelReg = ti.Cts.Token.Register(ReleaseSlot);
    try
    {
        await AcquireSlotAsync(ti.Cts.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        // 排队期间被暂停：保持「暂停」而不是报「已取消」，恢复时重新排队即可。
        if (ti.UserPaused)
        {
            ti.Status = "queued";
            ti.Message = "已暂停（排队中，点继续后重新排队）";
        }
        else
        {
            ti.Status = "canceled";
            ti.Message = "已取消（排队中，未开始下载）";
        }
        return;
    }

    try
    {
        ti.Message = "";
        await RunDownload(ti, url, dest, threads, cookie, referer, kind, linkRefresher).ConfigureAwait(false);
    }
    finally
    {
        ReleaseSlot();
        // 引擎已经不在了：暂停状态不该继续冻结全局自适应（governor 会永远跳过判定）。
        ti.SetPauseHold(false);
        ti.SlotRelease = null;
        ti.SlotAcquire = null;
        // 暂停期间用户点了「继续」：本轮已经收尾，自动重起一轮，从断点续传。
        if (ti.PendingResume)
        {
            ti.PendingResume = false;
            if (!ti.UserPaused) StartRun(ti);
        }
    }
}

async Task RunDownload(TaskInfo ti, string url, string dest, int threads, string cookie, string referer, PanKind kind,
    Func<CancellationToken, Task<string>> linkRefresher = null)
{
    ti.Status = "running";
    Log("开始下载 " + ti.Name + " 线程=" + threads);
    try
    {
        var job = new DownloadJob
        {
            Id = ti.Id, Name = ti.Name, Url = url, Dest = dest,
            Threads = threads, MaxParallelCount = threads,
            Cookie = cookie, Referer = referer,
            PartsRoot = Path.Combine(Path.GetDirectoryName(dest) ?? downloadDir, ".gezi-parts-" + ti.Id),
            PanKind = (int)kind,
            UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) GeZi/2.4.5",
            // 链龄从这里起算：到期前引擎会先换新链再续传，不会等到 401/412 才发现
            UrlIssuedUtc = DateTime.UtcNow,
            LinkRefresher = linkRefresher,
        };
        var progress = new Progress<DownloadProgress>(p =>
        {
            ti.Percent = p.Percent; ti.Done = p.Done; ti.Total = p.Total;
            // DisplaySpeed 是**字节/秒**，界面按 MB/s 显示，这里必须换算
            // （不换算会显示成 466575.5 MB/s 这种天文数字）
            ti.Speed = (p.DisplaySpeed / 1048576.0).ToString("0.0"); ti.Phase = p.Phase ?? "";
            ti.Links = p.LinkCount; ti.Conns = p.ActiveChunks;
        });
        var result = await FusionDownloader.DownloadAsync(
            job, threads, progress, ti.Cts.Token, ti.Pause,
            StorageMode.Sequential, log: m =>
            {
                // 分片级调试日志（每条连接/每片都写）默认丢弃：
                // 512 条连接每秒几千行，日志 I/O 会反过来把下载拖到 0.4 MB/s。
                // 要排查时设 GEZI_DEBUG=1。
                if (!verboseEngineLog && m.Length > 5 && m.StartsWith("[调试]", StringComparison.Ordinal)) return;
                Log("[" + ti.Id + "] " + m);
            });

        // 🚨🚨 2026-12-07 02:20：暂停也会让本轮「不成功」地结束（用的是取消令牌），
        //   但它的语义是「停了，等着继续」而不是「失败/已取消」：
        //   状态必须保持 running（前端据此显示「已暂停」），消息清空，
        //   更不能去清理转存 —— 否则恢复时新直链取不到（StoredId 已被删）。
        bool pausedStop = ti.UserPaused && ti.Cts.IsCancellationRequested;
        ti.Status = result.Ok ? "done"
            : (pausedStop ? "running" : (ti.Cts.IsCancellationRequested ? "canceled" : "failed"));
        ti.Message = pausedStop ? "" : (result.Message ?? "");
        ti.Percent = result.Ok ? 100 : ti.Percent;
        // 🚨🚨 2026-12-07 00:45 用户截图：任务已「失败」，但行里还写着 `264/512 连接`、速度 2.3。
        //   原因有两个：① 进度回调停了，Conns/Speed 停在最后一帧；② 更严重的是引擎失败时
        //   并没有停掉还在跑的 worker —— 那 264 条连接继续占着全局闸门的名额，
        //   让别的任务拿不到许可（也无谓地消耗账号配额）。
        //   这里在失败/取消后主动 cancel 一次收尾，并把界面上的在飞数、速度清零。
        if (!result.Ok && !ti.Cts.IsCancellationRequested)
        {
            try { ti.Cts.Cancel(); } catch { }
        }
        ti.Conns = 0;
        ti.Speed = "";
        Log("下载结束 " + ti.Name + " " + ti.Status + " " + ti.Message);

        if (!pausedStop && ti.StoredIds.Count > 0)
        {
            try
            {
                using var provider = PanProviderRegistry.Create(kind, ToPanCred(LoadCreds()));
                if (provider != null) await provider.CleanupStoredAsync(ti.StoredIds, CancellationToken.None);
            }
            catch (Exception ex) { Log("清理转存失败: " + ex.Message); }
        }
    }
    catch (Exception e)
    {
        // 用户主动取消会让引擎抛 OperationCanceledException，别把它记成「失败」；
        // 暂停走的是同一条取消路径，同样不能记成「失败/已取消」。
        bool pausedStop = ti.UserPaused && ti.Cts.IsCancellationRequested;
        bool canceled = ti.Cts.IsCancellationRequested && !pausedStop;
        ti.Status = pausedStop ? "running" : (canceled ? "canceled" : "failed");
        ti.Message = pausedStop ? "" : (canceled ? "已取消" : e.Message);
        // 异常/取消后同样要收尾：不然引擎里还在跑的 worker 会继续占着全局许可
        if (!canceled) { try { ti.Cts.Cancel(); } catch { } }
        ti.Conns = 0;
        ti.Speed = "";
        Log((canceled ? "下载已取消 " : "下载异常 ") + ti.Name + ": " + e.Message);
    }
}

// ---- 磁力下载提交 ----
// 和网盘下载不是一条路：这里不解析目录、不取直链，直接把 magnet 交给 Transmission，
// 由它靠 DHT/tracker 找 peer、拿元数据、按块下载。任务进度由轮询线程同步回来。
app.MapPost("/api/magnet", async (HttpContext ctx) =>
{
    try
    {
        var req = await JsonSerializer.DeserializeAsync<MagnetReq>(ctx.Request.Body, jsonOpts);
        if (req == null) return Results.BadRequest(new { error = "请求为空" });
        if (!btReady) return Results.BadRequest(new { error = "磁力引擎未就绪（Transmission 未启动），请稍后重试或查看容器日志" });

        string magnet = NormalizeMagnet(req.Magnet);
        if (magnet == null)
            return Results.BadRequest(new { error = "无法识别磁力链接：需要 magnet:?xt=urn:btih:… 或 40 位 info-hash" });

        string dir;
        try { dir = ResolveDir(string.IsNullOrWhiteSpace(req.Subdir) ? torrentSubdir : req.Subdir); }
        catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        Directory.CreateDirectory(dir);

        string gid;
        try { gid = await bt.AddMagnetAsync(magnet, dir, ctx.RequestAborted); }
        catch (Exception e) { return Results.BadRequest(new { error = "提交磁力失败：" + e.Message }); }
        if (string.IsNullOrEmpty(gid))
            return Results.BadRequest(new { error = "提交磁力失败：引擎未返回任务号" });

        string name = string.IsNullOrWhiteSpace(req.Name)
            ? "磁力任务 " + MagnetHash(magnet)
            : WebAssets.Sanitize(req.Name);

        var ti = new TaskInfo
        {
            Id = gid, Gid = gid, IsTorrent = true, Name = name, Url = magnet, Dest = dir,
            NameFixed = !string.IsNullOrWhiteSpace(req.Name),
            Status = "running", Phase = "获取种子元数据", Threads = 0,
            Subdir = Path.GetRelativePath(downloadRoot, dir).Replace('\\', '/').Trim('.').Trim('/'),
            Cts = new CancellationTokenSource(),
        };
        tasks[gid] = ti;
        Log("提交磁力 " + name + " hash=" + gid + " -> " + ti.Subdir);
        return Results.Ok(new { id = gid, name });
    }
    catch (Exception e)
    {
        Log("magnet 提交异常: " + e);
        return Results.BadRequest(new { error = e.Message });
    }
});

app.MapGet("/api/tasks", () => Results.Json(tasks.Values.OrderByDescending(t => t.Created).Select(t => new
{
    id = t.Id, name = t.Name, status = t.Status, percent = Math.Round(t.Percent, 1),
    done = t.Done, total = t.Total, speed = t.Speed, message = t.Message,
    phase = t.Phase, created = t.Created.ToString("MM-dd HH:mm"),
    kind = t.Kind.ToString(), threads = t.Threads, wantThreads = t.WantThreads,
    links = t.Links, conns = t.Conns,
    totalConns = GeZi.DownloadEngine.Transport.GlobalConnGate.Limit,
    connCap = GeZi.DownloadEngine.Transport.GlobalConnGate.HardMax,
    // 服务端拒连时的整队冷却剩余秒数（0 = 没有冷却）。界面靠它告诉用户「在等，不是卡死」。
    cooling = GeZi.DownloadEngine.Transport.GlobalConnGate.CooldownLeftSec,
    paused = t.Pause.IsPaused, subdir = t.Subdir,
    seeders = t.Seeders, torrent = t.IsTorrent,
})));

// 任务队列诊断：名额有没有泄漏、谁在跑谁在等（排查「排队中一直不动」最快的一眼）
app.MapGet("/api/diag/queue", () => Results.Json(new
{
    maxJobs,
    freeSlots = jobGate.CurrentCount,
    running = tasks.Values.Count(t => t.Status == "running"),
    queued = tasks.Values.Count(t => t.Status == "queued"),
    tasks = tasks.Values.OrderByDescending(t => t.Created)
        .Select(t => new { t.Id, t.Name, t.Status, t.Percent, t.UserPaused, slotHeld = t.SlotHeld }).ToArray(),
}));

// 🚨🚨 2026-12-07 02:20 暂停模型（用户诉求：暂停后排队任务要自动开始，继续要能接着下）：
//
//   旧做法是「挂着引擎内部阻塞」，实测问题一串：
//     · 任务级名额不还 → 后续任务永远 queued（用户截图就是这个）；
//     · 512 条连接继续占着 GlobalConnGate → 就算放出名额，新任务也建不出连接；
//     · 与引擎的降速自愈/重建本轮/写盘背压互相等死（暂停恰好落在自愈窗口里，
//       任务既不下也不结束，实测停 1.5 分钟仍 running）。
//
//   新做法把「暂停」定义成**让本轮下载干净结束**：
//     · 取消本轮令牌 → 引擎走成熟的取消路径（归还连接、保存续传快照、
//       主动断开被背压卡住的写入者 —— 见 IChunkStorage.WriteAsync 的 cancel 参数）；
//     · 名额立刻还给排队任务，它这一秒就开始；
//     · 状态保持 running + 暂停标志（界面「已暂停」），不做转存清理；
//     · 继续时用新令牌**重起一轮**，从 .geziresume 续传（TrimToDisk 保证不超前磁盘）。
//   「继续」时如果旧一轮还没收尾完（极少见），先记 PendingResume，收尾后自动重起。
void SetPause(TaskInfo t, bool paused)
{
    bool wasPaused = t.UserPaused;

    if (paused)
    {
        if (wasPaused) return;              // 重复点击：幂等
        t.UserPaused = true;
        // 告诉全局闸门「在飞数掉下来是暂停造成的」，别当成服务端拒连去降档/冷却。
        t.SetPauseHold(true);
        t.Pause.Pause();
        t.Conns = 0;
        t.Speed = "";
        t.Phase = "已暂停";
        // 本轮干净结束：连接、许可、名额全部立刻释放（排队任务马上能上）。
        try { t.Cts?.Cancel(); } catch { }
        return;
    }

    if (!wasPaused) return;                 // 本来就没暂停
    t.UserPaused = false;
    t.SetPauseHold(false);
    t.Pause = new PauseToken();             // 新令牌：旧标志已置位，复用会让新引擎一启动就卡住

    if (t.SlotAcquire != null && t.Cts != null && !t.Cts.IsCancellationRequested)
    {
        // 极短窗口内点了暂停又点继续，引擎还没真正停下：直接放行即可。
        return;
    }

    // 本轮已经结束（或被暂停取消掉了）→ 重新起一轮，从断点续传。
    if (t.SlotAcquire != null)
    {
        // 旧一轮还在收尾：等它的 finally 自动重起（见 RunJob）
        t.PendingResume = true;
        Log("[暂停] 本轮收尾中，稍后自动续传 " + t.Name);
        return;
    }
    StartRun(t);
}

// 用保存下来的参数重起一轮（暂停继续 / 收尾后自动续传都走这里）。
// 不重新取链：直链一般还在有效期内，过期了引擎会用 RunRefresher 就地换链。
void StartRun(TaskInfo t)
{
    if (t.RunThreads <= 0) return;
    t.Cts = new CancellationTokenSource();
    t.Pause = t.Pause ?? new PauseToken();
    t.Status = "queued";
    t.Message = "";
    Log("[暂停] 从断点续传，重新排队 " + t.Name + "（" + t.Dest + "）");
    _ = Task.Run(() => RunJob(t, t.RunUrl, t.Dest, t.RunThreads, t.RunCookie, t.RunReferer, t.RunKind, t.RunRefresher));
}

app.MapPost("/api/task/{id}/pause", async (string id, HttpContext ctx) =>
{
    if (!tasks.TryGetValue(id, out var t)) return Results.NotFound();
    var req = await JsonSerializer.DeserializeAsync<PauseReq>(ctx.Request.Body, jsonOpts);
    bool paused = req?.Paused ?? !t.Pause.IsPaused;
    if (t.IsTorrent)
    {
        // 磁力任务的暂停要落到引擎，只改本地标志位不会真的停掉传输
        try
        {
            if (paused) await bt.StopAsync(t.Gid); else await bt.StartAsync(t.Gid);
        }
        catch (Exception e) { return Results.BadRequest(new { error = "磁力任务暂停失败：" + e.Message }); }
        SetPause(t, paused);
        return Results.Ok(new { ok = true, paused });
    }
    SetPause(t, paused);
    return Results.Ok(new { ok = true, paused });
});

app.MapPost("/api/tasks/pause", async (HttpContext ctx) =>
{
    var req = await JsonSerializer.DeserializeAsync<PauseReq>(ctx.Request.Body, jsonOpts);
    bool paused = req?.Paused ?? true;
    int n = 0;
    foreach (var t in tasks.Values)
    {
        if (t.Status != "running") continue;
        if (t.IsTorrent)
        {
            string gid = t.Gid;
            _ = Task.Run(async () =>
            {
                try { if (paused) await bt.StopAsync(gid); else await bt.StartAsync(gid); } catch { }
            });
        }
        SetPause(t, paused);
        n++;
    }
    return Results.Ok(new { ok = true, paused, count = n });
});

// 取直链（不下载）：把选中文件解析成可直接喂给 aria2/IDM 的 http 直链
// ---- 临时诊断：直链并发能力实测（用来区分「客户端问题」和「服务端配额」）----
// 取一条新直链，分别用 k 个并发各拉 1MB，报告每个 k 的合计速度与失败率。
// 结论口径：k 增大而合计速度不涨 = 服务端按账号/IP 限总带宽，加连接无收益。
app.MapPost("/api/diag/linkprobe", async (HttpContext ctx) =>
{
    var req = await JsonSerializer.DeserializeAsync<ParseReq>(ctx.Request.Body, jsonOpts);
    if (req == null || string.IsNullOrEmpty(req.Url)) return Results.BadRequest(new { error = "url 必填" });
    var shareRef = PanUrlParser.Parse(req.Url);
    if (shareRef == null) return Results.BadRequest(new { error = "无法识别分享链接" });

    PanFileEntry picked = null;
    string cookie = "";
    {
        var cred = ToPanCred(LoadCreds());
        using var provider = PanProviderRegistry.Create(shareRef.Kind, cred);
        if (provider == null) return Results.BadRequest(new { error = "无法创建网盘客户端" });
        string lookFid = string.IsNullOrEmpty(req.ParentFid) ? (shareRef.StartFid ?? "0") : req.ParentFid;
        var files = await provider.ListShareAsync(shareRef, lookFid, ctx.RequestAborted);
        picked = files.FirstOrDefault(f => f.Size > 0) ?? files.FirstOrDefault(f => !f.IsDir);
        if (picked == null) return Results.BadRequest(new { error = "分享里没有可选文件" });
        cookie = shareRef.Kind == PanKind.Quark ? (LoadCreds().QuarkCookie ?? "") : (LoadCreds().UcCookie ?? "");
    }

    var rows = new List<object>();
    foreach (int k in new[] { 1, 8, 32 })
    {
        string link;
        {
            var cred = ToPanCred(LoadCreds());
            using var provider = PanProviderRegistry.Create(shareRef.Kind, cred);
            var ls = await provider.GetShareDownloadLinksAsync(shareRef, new[] { picked }, ctx.RequestAborted);
            link = ls?.FirstOrDefault()?.DownloadUrl;
        }
        if (string.IsNullOrEmpty(link)) { rows.Add(new { k, error = "取链失败" }); continue; }

        int ok = 0, fail = 0, errSeen = 0;
        var errs = new List<string>();
        long bytes = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tasks2 = new List<Task>();
        for (int i = 0; i < k; i++)
        {
            long from = (long)i * 1048576;
            tasks2.Add(Task.Run(async () =>
            {
                try
                {
                    var hc = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.None });
                    hc.Timeout = TimeSpan.FromSeconds(20);
                    hc.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) GeZi/2.4.5");
                    if (!string.IsNullOrEmpty(cookie)) hc.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", cookie);
                    var m = new HttpRequestMessage(HttpMethod.Get, link);
                    m.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, from + 1048575);
                    using var resp = await hc.SendAsync(m, HttpCompletionOption.ResponseHeadersRead);
                    if (!resp.IsSuccessStatusCode) { System.Threading.Interlocked.Increment(ref fail); return; }
                    using var st = await resp.Content.ReadAsStreamAsync();
                    var buf = new byte[65536];
                    int n;
                    while ((n = await st.ReadAsync(buf, 0, buf.Length)) > 0)
                    {
                        System.Threading.Interlocked.Add(ref bytes, n);
                    }
                    System.Threading.Interlocked.Increment(ref ok);
                }
                catch (Exception ex)
                {
                    System.Threading.Interlocked.Increment(ref fail);
                    System.Threading.Interlocked.Increment(ref errSeen);
                    lock (errs)
                    {
                        string m = ex.GetType().Name + ": " + ex.Message;
                        if (ex.InnerException != null) m += " <- " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message;
                        if (!errs.Contains(m) && errs.Count < 3) errs.Add(m);
                    }
                }
            }));
        }
        await Task.WhenAll(tasks2);
        sw.Stop();
        double mbps = bytes / 1048576.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds);
        rows.Add(new { k, ok, fail, mbps = Math.Round(mbps, 2), seconds = Math.Round(sw.Elapsed.TotalSeconds, 1), errors = errs.ToArray() });
    }
    return Results.Ok(new { file = picked.Name, size = picked.Size, results = rows });
});

app.MapPost("/api/links", async (HttpContext ctx) =>
{
    try
    {
        var req = await JsonSerializer.DeserializeAsync<LinksReq>(ctx.Request.Body, jsonOpts);
        if (req == null || string.IsNullOrWhiteSpace(req.ShareUrl)) return Results.BadRequest(new { error = "分享链接为空" });
        var shareRef = PanUrlParser.Parse(req.ShareUrl);
        if (shareRef == null) return Results.BadRequest(new { error = "无法识别分享链接" });

        using var provider = PanProviderRegistry.Create(shareRef.Kind, ToPanCred(LoadCreds()));
        if (provider == null) return Results.BadRequest(new { error = "无法创建网盘客户端" });
        string parentFid = string.IsNullOrEmpty(req.ParentFid) ? (shareRef.StartFid ?? "0") : req.ParentFid;
        var files = await provider.ListShareAsync(shareRef, parentFid, ctx.RequestAborted);
        var wanted = (req.Fids == null || req.Fids.Length == 0)
            ? files.Where(f => !f.IsDir).ToList()
            : files.Where(f => !f.IsDir && req.Fids.Contains(f.Fid)).ToList();
        if (wanted.Count == 0) return Results.Ok(new { links = Array.Empty<object>() });

        var links = await provider.GetShareDownloadLinksAsync(shareRef, wanted, ctx.RequestAborted);
        var result = links.Select(l => new { name = l.Name, url = l.DownloadUrl, size = l.Size }).ToList();
        return Results.Ok(new { links = result, error = result.Count == 0 ? (provider.LastError ?? "取链失败") : null });
    }
    catch (Exception e)
    {
        Log("links 异常: " + e);
        return Results.BadRequest(new { error = e.Message });
    }
});

// ---- 扫码登录（夸克）----
// 取码 → 轮询（单次短轮询，前端循环）→ 换 service_ticket → 换 Cookie → 校验 → 加密落盘
app.MapPost("/api/qr/quark/new", async () =>
{
    try
    {
        using var svc = new LoginQrService();
        var (ok, token, qrUrl, error) = await svc.GetQrCodeAsync();
        if (!ok || string.IsNullOrEmpty(token)) return Results.Ok(new { error = string.IsNullOrEmpty(error) ? "取码失败" : error });
        Log("扫码取码成功 token=" + token);
        return Results.Ok(new { token, qrUrl, svg = QrSvg(qrUrl) });
    }
    catch (Exception e)
    {
        Log("qr/new 异常: " + e);
        return Results.Ok(new { error = e.Message });
    }
});

app.MapPost("/api/qr/quark/poll", async (HttpContext ctx) =>
{
    QrPollReq req;
    try { req = await JsonSerializer.DeserializeAsync<QrPollReq>(ctx.Request.Body, jsonOpts); }
    catch { req = null; }
    if (req == null || string.IsNullOrWhiteSpace(req.Token)) return Results.BadRequest(new { error = "token 为空" });

    try
    {
        using var svc = new LoginQrService();
        var last = new SyncProgress<QrPollResult>();
        // 3 秒窗口 = 2 秒一轮 + 一次请求，足够拿到一次状态；
        // 真正的"过期"由状态码判定，窗口超时不算过期。
        var res = await svc.PollForTicketWithStatusAsync(req.Token, 2, last, ctx.RequestAborted);

        if (res.Stage == QrLoginStage.GotTicket)
        {
            var (ok, cookie, err) = await svc.ExchangeTicketAsync(res.Ticket);
            if (!ok) return Results.Ok(new { stage = "error", message = err });
            if (!cookie.Contains("__puus"))
                return Results.Ok(new { stage = "error", message = "换票成功但未拿到 __puus，Cookie 不完整" });

            var store = LoadCreds();
            store.QuarkCookie = cookie;
            SaveCreds(store);

            string nick = "";
            try
            {
                using var provider = PanProviderRegistry.Create(PanKind.Quark, ToPanCred(LoadCreds()));
                if (provider != null)
                {
                    var (vok, n) = await provider.ValidateAsync();
                    if (!vok) return Results.Ok(new { stage = "error", message = "登录态校验失败：" + (provider.LastError ?? "未知原因") });
                    nick = n ?? "";
                }
            }
            catch (Exception ex) { Log("扫码后校验异常: " + ex.Message); }

            Log("扫码登录成功" + (nick == "" ? "" : " 昵称=" + nick));
            return Results.Ok(new { stage = "done", nick, message = nick == "" ? "登录成功" : "登录成功：" + nick });
        }

        if (res.Stage == QrLoginStage.Expired && res.Status > 0)
            return Results.Ok(new { stage = "expired", message = string.IsNullOrEmpty(res.Message) ? "二维码已过期" : res.Message });

        var s = last.Value.Stage;
        if (s == QrLoginStage.ScannedWaitConfirm)
            return Results.Ok(new { stage = "scanned", message = "已扫码，请在手机上点「确认登录」" });
        if (s == QrLoginStage.Expired && last.Value.Status > 0)
            return Results.Ok(new { stage = "expired", message = "二维码已过期" });
        return Results.Ok(new { stage = "waiting", message = "等待扫码…" });
    }
    catch (OperationCanceledException) { return Results.Ok(new { stage = "waiting", message = "等待扫码…" }); }
    catch (Exception e)
    {
        Log("qr/poll 异常: " + e);
        return Results.Ok(new { stage = "error", message = e.Message });
    }
});

app.MapPost("/api/task/{id}/cancel", async (string id) =>
{
    if (!tasks.TryGetValue(id, out var t)) return Results.NotFound();
    if (t.IsTorrent)
    {
        // 磁力任务：让引擎停掉并从队列清除，否则它只是个「界面消失、后台继续下」的假取消
        try { await bt.RemoveAsync(t.Gid); } catch { }
        tasks.TryRemove(id, out _);
        Log("磁力任务已取消 gid=" + t.Gid + " " + t.Name);
        return Results.Ok(new { ok = true });
    }
    t.Cts.Cancel();
    return Results.Ok(new { ok = true });
});

app.MapDelete("/api/task/{id}", async (string id) =>
{
    if (!tasks.TryRemove(id, out var t)) return Results.NotFound();
    if (t.IsTorrent)
    {
        try { await bt.RemoveAsync(t.Gid); } catch { }
    }
    else
    {
        try { t.Cts.Cancel(); } catch { }
    }
    // 立刻刷快照：否则「删任务 → 马上重建容器」这 5 秒窗口里，快照还是旧的，
    // 重启会把刚删掉的任务原样复活（实测过一次）。
    PersistTasks();
    return Results.Ok(new { ok = true });
});

// ---- 重新开始（失败 / 已取消）：回分享重新取链，沿用原 Dest 断点续传 ----
//
// 为什么不能简单「再用一次 ti.Url」：夸克直链 TTL 只有 300 秒，失败往往就是
// 链过期 / 被风控之后的事，拿旧链重试 100% 是 412。所以必须回去重新取一条。
// 也**不能**重新走 /api/download：那会生成新 id + 新 Dest（再把半成品改名成「(1)」），
// 续传点当场失效。这里只有一件事：同一个 Dest、新的链、新的 CancellationTokenSource。
app.MapPost("/api/task/{id}/restart", async (string id, HttpContext ctx) =>
{
    if (!tasks.TryGetValue(id, out var ti)) return Results.NotFound(new { error = "任务不存在" });
    if (ti.Status != "failed" && ti.Status != "canceled")
        return Results.BadRequest(new { error = "只有「失败」或「已取消」的任务可以重新开始" });

    // ---- 磁力任务：交给 Transmission 重新添加同一个 magnet（同一 hash 会复用已有数据）----
    if (ti.IsTorrent)
    {
        if (string.IsNullOrWhiteSpace(ti.Url))
            return Results.BadRequest(new { error = "磁力链接已丢失，请重新提交" });
        try
        {
            string dir = ResolveDir(ti.Subdir);
            string gid = await bt.AddMagnetAsync(ti.Url, dir, ctx.RequestAborted);
            if (string.IsNullOrEmpty(gid))
                return Results.BadRequest(new { error = "重新添加种子失败" });
            ti.Gid = gid;
            ti.Status = "queued";
            ti.Message = "";
            ti.Conns = 0; ti.Speed = "";
            Log("重新开始（磁力）" + ti.Name + " hash=" + gid);
            return Results.Ok(new { ok = true });
        }
        catch (Exception e)
        {
            return Results.BadRequest(new { error = "重新添加种子失败：" + e.Message });
        }
    }

    // ---- 网盘任务：重新取链 ----
    string url = "";
    string cookie = ti.Cookie, referer = ti.Referer;
    Func<CancellationToken, Task<string>> refresher = null;
    PanKind kind = ti.Kind;

    if (!string.IsNullOrEmpty(ti.ShareUrl) && !string.IsNullOrEmpty(ti.Fid))
    {
        var shareRef = PanUrlParser.Parse(ti.ShareUrl);
        if (shareRef == null) return Results.BadRequest(new { error = "分享链接已无法识别，请重新提交" });
        kind = shareRef.Kind;
        PanFileEntry picked;
        string freshUrl;
        try
        {
            using var provider = PanProviderRegistry.Create(shareRef.Kind, ToPanCred(LoadCreds()));
            if (provider == null) return Results.BadRequest(new { error = "无法创建网盘客户端（登录态可能已失效）" });
            string lookFid = string.IsNullOrEmpty(ti.ParentFid)
                ? (shareRef.StartFid ?? "0")
                : ti.ParentFid;
            picked = await ShareTree.FindAsync(provider, shareRef, lookFid, ti.Fid, ctx.RequestAborted);
            if (picked == null) return Results.BadRequest(new { error = "文件在分享里已找不到（可能已失效或被移动）" });
            var links = await provider.GetShareDownloadLinksAsync(shareRef, new[] { picked }, ctx.RequestAborted);
            var l = links == null ? null : links.FirstOrDefault();
            if (l == null || string.IsNullOrEmpty(l.DownloadUrl))
                return Results.BadRequest(new { error = "重新取链失败：" + (provider.LastError ?? "网络或登录态问题") });
            freshUrl = l.DownloadUrl;
            if (kind == PanKind.Quark) { cookie = LoadCreds().QuarkCookie ?? ""; referer = ""; }
            else if (kind == PanKind.Uc) { cookie = LoadCreds().UcCookie ?? ""; referer = ""; }
            else try { referer = "https://" + new Uri(freshUrl).Host + "/"; } catch { }
        }
        catch (OperationCanceledException) { return Results.BadRequest(new { error = "已中断" }); }
        catch (Exception e) { return Results.BadRequest(new { error = "重新取链失败：" + e.Message }); }

        url = freshUrl;
        ti.Url = freshUrl;
        // 换链回调：restart 后的任务同样要能自愈（链还会再过期）
        var srKeep = shareRef;
        var pkKeep = picked;
        PanKind kindKeep = kind;
        refresher = async (ct) =>
        {
            using var p2 = PanProviderRegistry.Create(kindKeep, ToPanCred(LoadCreds()));
            if (p2 == null) return null;
            var ls2 = await p2.GetShareDownloadLinksAsync(srKeep, new[] { pkKeep }, ct);
            var l2 = ls2 == null ? null : ls2.FirstOrDefault();
            if (l2 == null || string.IsNullOrEmpty(l2.DownloadUrl)) return null;
            return l2.DownloadUrl;
        };
        Log("重新开始：重新取链成功 " + ti.Name);
    }
    else
    {
        // 直链任务（用户直接粘贴的 URL）：没有分享可回，只能沿用旧链
        url = ti.Url;
    }

    if (string.IsNullOrEmpty(url)) return Results.BadRequest(new { error = "没有可用的下载地址" });

    try { ti.Cts.Cancel(); } catch { }          // 旧的一轮彻底收尾（幂等）
    ti.Cts = new CancellationTokenSource();
    ti.Pause = new PauseToken();                // 之前是暂停态的话一并复位
    // 暂停状态与闸门计数一起复位：不然重启一个「暂停中的失败任务」会让全局自适应永久停摆
    if (ti.UserPaused) { ti.UserPaused = false; ti.SetPauseHold(false); }
    ti.PendingResume = false;
    ti.Status = "queued";
    ti.Message = "";
    ti.Conns = 0;
    ti.Speed = "";
    // 注意：Percent / Done 不清零 —— 磁盘上的续传点还在，引擎一启动就会报到真实进度，
    // 先清零反而会让用户以为要从 0 重下。
    Log("重新开始 " + ti.Name + "（沿用 " + ti.Dest + "，断点续传）");
    _ = Task.Run(() => RunJob(ti, url, ti.Dest, ti.Threads, cookie, referer, kind, refresher));
    return Results.Ok(new { ok = true });
});
app.MapGet("/api/settings", () =>
{
    var s = LoadSettings();
    string resolved = downloadRoot;
    var dirs = new List<string>();
    try
    {
        foreach (var d in Directory.GetDirectories(downloadRoot, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(downloadRoot, d).Replace('\\', '/');
            if (rel.StartsWith(".") || rel.Contains("/.")) continue;
            dirs.Add(rel);
            if (dirs.Count > 200) break;
        }
    }
    catch { }
    dirs.Sort(StringComparer.OrdinalIgnoreCase);
    return Results.Json(new
    {
        locked = true,
        saveSubdir = "",
        root = downloadRoot,
        displayRoot = hostRoot.Length > 0 ? hostRoot : downloadRoot,
        resolved,
        dirs,
    });
});

app.MapPost("/api/settings", async (HttpContext ctx) =>
{
    // 保存位置已锁定，不再接受自定义；接口保留只为兼容旧页面（返回锁定信息，不做任何改动）
    var body = await JsonSerializer.DeserializeAsync<SettingsReq>(ctx.Request.Body, jsonOpts) ?? new SettingsReq();
    return Results.Ok(new
    {
        ok = true,
        locked = true,
        saveSubdir = "",
        resolved = hostRoot.Length > 0 ? hostRoot : downloadRoot,
        message = "保存位置已锁定，不可修改",
    });
});

app.MapPost("/api/mkdir", async (HttpContext ctx) =>
{
    var body = await JsonSerializer.DeserializeAsync<SettingsReq>(ctx.Request.Body, jsonOpts) ?? new SettingsReq();
    string dir;
    try { dir = ResolveDir(body.SaveSubdir); }
    catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
    try { Directory.CreateDirectory(dir); }
    catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
    return Results.Ok(new { ok = true, dir = Path.GetRelativePath(downloadRoot, dir).Replace('\\','/') });
});

app.MapGet("/api/files", () =>
{
    var list = new List<object>();
    try
    {
        foreach (var f in Directory.GetFiles(downloadRoot, "*", SearchOption.AllDirectories)
                                   .OrderByDescending(x => new FileInfo(x).LastWriteTime))
        {
            var fi = new FileInfo(f);
            var rel = Path.GetRelativePath(downloadRoot, f).Replace('\\', '/');
            if (rel.StartsWith(".") || rel.Contains("/.")) continue;
            list.Add(new { name = fi.Name, path = rel, size = fi.Length, mtime = fi.LastWriteTime.ToString("MM-dd HH:mm") });
        }
    }
    catch { }
    return Results.Json(list);
});

app.MapGet("/api/file/{**rel}", (string rel) =>
{
    string path;
    try { path = Path.GetFullPath(Path.Combine(downloadRoot, rel)); }
    catch { return Results.NotFound(); }
    if (!path.StartsWith(downloadRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(path))
        return Results.NotFound();
    var fi = new FileInfo(path);
    return Results.File(path, "application/octet-stream", fi.Name, enableRangeProcessing: true);
});

app.MapGet("/api/log", () =>
{
    try { return Results.Text(File.Exists(logFile) ? File.ReadAllText(logFile) : ""); }
    catch { return Results.Text(""); }
});

app.MapGet("/logo.png", () =>
{
    var p = Path.Combine(AppContext.BaseDirectory, "logo.png");
    if (!File.Exists(p)) p = Path.Combine(Directory.GetCurrentDirectory(), "GeZi.Web", "logo.png");
    return File.Exists(p) ? Results.File(p, "image/png") : Results.NotFound();
});

// 首页：禁止任何缓存（旧页面被浏览器启发式缓存过，会导致"刷新还是老界面"）
app.MapGet("/", (HttpContext ctx) =>
{
    ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate, max-age=0";
    ctx.Response.Headers.Pragma = "no-cache";
    ctx.Response.Headers.Expires = "0";
    var htmlPath = Path.Combine(AppContext.BaseDirectory, "index.html");
    if (!File.Exists(htmlPath)) htmlPath = Path.Combine(Directory.GetCurrentDirectory(), "GeZi.Web", "index.html");
    return File.Exists(htmlPath)
        ? Results.File(htmlPath, "text/html; charset=utf-8")
        : Results.Content("<h1>GeZi Web</h1><p>index.html not found</p>", "text/html; charset=utf-8");
});

Log("GeZi Web 启动，下载目录=" + downloadDir + " 数据目录=" + dataDir
    + " 密钥=" + SecretProtector.EntropyFilePath
    + (File.Exists(SecretProtector.EntropyFilePath) ? "(已存在)" : "(首次将新建)")
    + " 站点加密=" + (authOn ? "开（用户 " + authUser + "）" : "关"));

// 磁力引擎探活 + 状态同步：后台跑，引擎没起来也不阻塞网盘功能
_ = Task.Run(PollBtAsync);

app.Run();

// ---- 类型定义（顶层语句之后）----
class CredStore
{
    public string QuarkCookie { get; set; } = "";
    public string UcCookie { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string AliyunDeviceId { get; set; } = "";
    public string AliyunDevicePrivateKey { get; set; } = "";
    public string PanToken { get; set; } = "";
    public string CaptchaToken { get; set; } = "";
    public string DeviceId { get; set; } = "";
}


/// <summary>分享树的查找与展开（子目录里的文件也能下载/批量选中）。</summary>
static class ShareTree
{
    /// <summary>在 dirFid 之下递归找目标文件；深度上限 10 层。</summary>
    public static async Task<PanFileEntry> FindAsync(
        IPanProvider p, PanShareRef sr, string dirFid, string wantFid, CancellationToken ct, int depth = 0)
    {
        if (p == null || depth > 10) return null;
        IReadOnlyList<PanFileEntry> items;
        try { items = await p.ListShareAsync(sr, dirFid, ct); } catch { return null; }
        var hit = items.FirstOrDefault(x => x.Fid == wantFid);
        if (hit != null) return hit;
        foreach (var d in items.Where(x => x.IsDir))
        {
            var r = await FindAsync(p, sr, d.Fid, wantFid, ct, depth + 1);
            if (r != null) return r;
        }
        return null;
    }

    /// <summary>递归展开目录，返回 (fid, 相对路径名, 大小)；上限 max 个文件。</summary>
    public static async Task<(List<(string Fid, string Name, long Size, string DirFid)> Files, bool Truncated)> ExpandAsync(
        IPanProvider p, PanShareRef sr, string dirFid, CancellationToken ct, int max = 3000)
    {
        var result = new List<(string, string, long, string)>();
        bool truncated = false;
        var queue = new Queue<(string Fid, string Prefix, int Depth)>();
        queue.Enqueue((dirFid, "", 0));
        while (queue.Count > 0)
        {
            var (fid, prefix, depth) = queue.Dequeue();
            if (depth > 10) continue;
            IReadOnlyList<PanFileEntry> items;
            try { items = await p.ListShareAsync(sr, fid, ct); } catch { continue; }
            foreach (var it in items)
            {
                if (result.Count >= max) { truncated = true; break; }
                if (it.IsDir) queue.Enqueue((it.Fid, prefix + it.Name + "/", depth + 1));
                else result.Add((it.Fid, prefix + it.Name, it.Size, fid));
            }
            if (truncated) break;
        }
        return (result, truncated);
    }
}

class TaskInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Dest { get; set; } = "";
    public string Status { get; set; } = "queued";
    public double Percent { get; set; }
    public long Done { get; set; }
    public long Total { get; set; }
    public string Speed { get; set; } = "";
    public string Message { get; set; } = "";
    public string Phase { get; set; } = "";
    public int Threads { get; set; }
    // 用户请求的并发（512）；Threads 是「总并发按任务数分摊后本任务实得」
    public int WantThreads { get; set; }
    public int Links { get; set; }
    // 真实在飞连接数（界面「x/512 连接」用）
    public int Conns { get; set; }
    // 磁力任务：当前已连上的做种者数量
    public int Seeders { get; set; }
    // 磁力任务：Transmission 里的 info-hash。它同时是任务的稳定标识
    //（重启、重连都不会变），控制接口直接拿它当任务号用。
    public string Gid { get; set; } = "";
    public bool IsTorrent { get; set; }
    // 磁力任务：用户显式填了名称时为 true，此时不拿种子里面的名字覆盖它
    public bool NameFixed { get; set; }
    public HashSet<string> Aliases { get; set; } = new HashSet<string>();
    // 重新开始（失败/取消后重试）所需的信息：直链会过期，必须能回到分享重新取链。
    // Dest 一并保留 —— 只有原本的目标路径才能命中 .geziresume / .geziparts，续传才有意义。
    public string ShareUrl { get; set; } = "";
    public string Fid { get; set; } = "";
    public string ParentFid { get; set; } = "";
    public string Cookie { get; set; } = "";
    public string Referer { get; set; } = "";
    public string Subdir { get; set; } = "";
    public PauseToken Pause { get; set; } = new PauseToken();
    public DateTime Created { get; set; } = DateTime.Now;
    public CancellationTokenSource Cts { get; set; }
    public List<string> StoredIds { get; set; } = new List<string>();
    public PanKind Kind { get; set; }

    // —— 任务级排队名额（2026-12-07 01:40）——
    // 暂停/取消都要把名额还给排队中的任务，所以「持没持有」必须能被接口线程安全地
    // 读和改：RunJob 的 finally、取消回调、/pause、/resume 四个地方都可能动它。
    private readonly object _slotSync = new object();
    private bool _slotHeld;
    public bool SlotHeld { get { lock (_slotSync) { return _slotHeld; } } }
    /// <summary>领名额；已经持有则返回 false（调用方据此把多抢的许可还回信号量）。</summary>
    public bool ClaimSlot() { lock (_slotSync) { if (_slotHeld) return false; _slotHeld = true; return true; } }
    /// <summary>还名额；本来就没持有则返回 false（幂等，避免重复 Release 把名额放大）。</summary>
    public bool DropSlot() { lock (_slotSync) { if (!_slotHeld) return false; _slotHeld = false; return true; } }
    /// <summary>RunJob 注入：归还名额（/pause 直接调）。任务结束或还没进队列时为 null。</summary>
    public Action SlotRelease;
    /// <summary>RunJob 注入：重新抢名额（/resume 调；抢不到就一直等，等于重新排队）。</summary>
    public Func<CancellationToken, Task<bool>> SlotAcquire;
    /// <summary>
    /// 用户主动暂停的意图。区别于「因为没名额而停」：后者只是在等，不该显示成暂停。
    /// volatile：接口线程写，抢名额的后台线程读，必须保证可见性。
    /// </summary>
    public volatile bool UserPaused;

    // —— 暂停/继续（2026-12-07 02:20）——
    // 暂停 = 本轮干净结束，继续 = 用保存的参数重起一轮、从 .geziresume 续传。
    // 所以要把这一轮的参数原样记住（尤其是取链回调，直链过期时要靠它就地换链）。
    public string RunUrl = "";
    public int RunThreads;
    public string RunCookie = "";
    public string RunReferer = "";
    public PanKind RunKind;
    public Func<CancellationToken, Task<string>> RunRefresher;
    /// <summary>暂停期间点了「继续」，但旧一轮还在收尾：收尾结束后自动重起。</summary>
    public bool PendingResume;

    // 全局闸门的「暂停中」计数：暂停计数不变式（每个任务最多 +1 / -1 一次），
    // 否则计数漂移会让 governor 永久跳过自适应判定。
    private readonly object _pauseHoldSync = new object();
    private bool _pauseHold;
    public void SetPauseHold(bool on)
    {
        lock (_pauseHoldSync)
        {
            if (_pauseHold == on) return;
            _pauseHold = on;
        }
        GeZi.DownloadEngine.Transport.GlobalConnGate.PauseHold(on);
    }
}

/// <summary>
/// 任务快照（写 data/tasks.json）。只留「重启后能救回来」的字段：
/// Dest 必须原样保留，否则续传点（按目标文件路径定位）全部失效。
/// </summary>
class TaskSnapshot
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Dest { get; set; } = "";
    public string ShareUrl { get; set; } = "";
    public string Fid { get; set; } = "";
    public string ParentFid { get; set; } = "";
    public string Subdir { get; set; } = "";
    public int Threads { get; set; }
    public string Cookie { get; set; } = "";
    public string Referer { get; set; } = "";
    public string Kind { get; set; } = "";
    public double Percent { get; set; }
    public long Done { get; set; }
    public long Total { get; set; }
    public string Created { get; set; } = "";
}
class PauseReq { public bool? Paused { get; set; } }class QrPollReq { public string Token { get; set; } }
class SyncProgress<T> : IProgress<T>
{
    public T Value;
    public void Report(T value) { Value = value; }
}
class LinksReq
{
    public string ShareUrl { get; set; }
    public string ParentFid { get; set; }
    public string[] Fids { get; set; }
}

class ParseReq { public string Url { get; set; } public string ParentFid { get; set; } }
class MagnetReq
{
    /// <summary>magnet:?xt=urn:btih:… 或裸 info-hash。</summary>
    public string Magnet { get; set; }
    /// <summary>可选显示名；缺省用 info-hash 前 12 位，拿到元数据后会自动换成种子名。</summary>
    public string Name { get; set; }
    /// <summary>可选保存子目录，缺省「磁力」。</summary>
    public string Subdir { get; set; }
}
class AppSettings { public string SaveSubdir { get; set; } = ""; }
class SettingsReq { public string SaveSubdir { get; set; } }
class DownloadReq
{
    public string Url { get; set; }
    public string ShareUrl { get; set; }
    public string Fid { get; set; }
    /// <summary>当前所在目录 fid：据此定位文件（分享根目录之外的文件也能找到）。</summary>
    public string ParentFid { get; set; }
    public string Name { get; set; }
    public string Cookie { get; set; }
    public string Referer { get; set; }
    public PanKind Kind { get; set; }
    public int Threads { get; set; }
    public string Subdir { get; set; }
}
