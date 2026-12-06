// GeZi 飞牛版 —— WinHttpHandler 兼容层（net48 → net8）
// 原 H2ChunkTransport 依赖 Windows 的 WinHttpHandler 拿到 HTTP/2（ALPN）。
// .NET 8 的 HttpClientHandler 内部已是 SocketsHttpHandler，原生支持 h2/ALPN，
// 只需补上 WinHttpHandler 独有的三个超时属性即可让原业务代码一字不改编译。
// 本文件为验证用途编写，遵循原项目 AGPL-3.0 许可。

using System;
using System.Net.Http;
using System.Threading;

namespace System.Net.Http
{
    /// <summary>
    /// WinHttpHandler 的 net8 替身：继承 HttpClientHandler（SocketsHttpHandler），
    /// 保留 H2ChunkTransport 用到的全部成员语义。
    /// </summary>
    public class WinHttpHandler : HttpClientHandler
    {
        /// <summary>整发超时。net8 用 HttpClient/CancellationToken 控制，此处仅保留 API 语义。</summary>
        public TimeSpan SendTimeout { get; set; } = Timeout.InfiniteTimeSpan;

        /// <summary>响应头超时。net8 由 ConnectTimeout + 调用方 CTS 覆盖。</summary>
        public TimeSpan ReceiveHeadersTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>两次数据到达之间的读超时。net8 由调用方分片看门狗覆盖。</summary>
        public TimeSpan ReceiveDataTimeout { get; set; } = TimeSpan.FromSeconds(30);

        public WinHttpHandler()
        {
            // 原代码不解压，且 req.Version=2.0 走 ALPN 协商 h2。
            AutomaticDecompression = DecompressionMethods.None;
            // 让 HttpClient 用 ALPN 协商 h2；SocketsHttpHandler 默认支持。
        }
    }
}
