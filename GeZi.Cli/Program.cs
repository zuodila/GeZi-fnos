// GeZi 飞牛版 —— CLI 下载器入口（核心引擎已在 Linux/.NET 8 验证通过）
// 用法: gezi <直链URL> <目标路径> [线程数] [Cookie] [Referer]
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.DownloadEngine;
using GeZi.DownloadEngine.Storage;

class Program
{
    static async Task<int> Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("GeZi 飞牛版 (.NET 8 / Linux)");
            Console.WriteLine("用法: gezi <直链URL> <目标路径> [线程数=32] [Cookie] [Referer] [网盘=quark]");
            Console.WriteLine("网盘: quark | uc | aliyun | xunlei");
            return 2;
        }
        string url = args[0], dest = args[1];
        int threads = args.Length > 2 && int.TryParse(args[2], out var t) ? t : 32;
        string cookie = args.Length > 3 ? args[3] : "";
        string referer = args.Length > 4 ? args[4] : "";
        PanKind kind = PanKind.Quark;
        if (args.Length > 5)
        {
            switch (args[5].ToLowerInvariant())
            {
                case "uc": kind = PanKind.Uc; break;
                case "aliyun": kind = PanKind.Aliyun; break;
                case "xunlei": kind = PanKind.Xunlei; break;
            }
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(dest));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var job = new DownloadJob
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = Path.GetFileName(dest),
            Url = url,
            Dest = dest,
            Threads = threads,
            MaxParallelCount = threads,
            Cookie = cookie,
            Referer = referer,
            PartsRoot = Path.Combine(dir ?? ".", ".gezi-parts"),
            PanKind = (int)kind,
            UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) GeZi/2.4.5",
        };

        Console.WriteLine($"[gezi] 开始下载 {job.Name}  线程={threads} 网盘={kind}");
        var lastPct = -1;
        var progress = new Progress<DownloadProgress>(p =>
        {
            int pct = (int)p.Percent;
            if (pct != lastPct && pct % 5 == 0)
            {
                lastPct = pct;
                Console.WriteLine($"[gezi] {pct}%  {p.Done / 1024 / 1024}MB / {p.Total / 1024 / 1024}MB  {p.DisplaySpeed:0.0} MB/s");
            }
        });

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); Console.WriteLine("[gezi] 收到中断，正在保存续传点..."); };

        var result = await FusionDownloader.DownloadAsync(
            job, threads, progress, cts.Token, new PauseToken(),
            StorageMode.Sequential,
            log: msg => Console.WriteLine("[engine] " + msg));

        if (result.Ok)
        {
            Console.WriteLine($"[gezi] ✓ 完成: {dest}  ({new FileInfo(dest).Length / 1024 / 1024}MB)");
            return 0;
        }
        Console.WriteLine($"[gezi] ✗ 失败: {result.Message}");
        return 1;
    }
}
