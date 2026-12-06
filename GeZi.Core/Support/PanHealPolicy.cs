// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using GeZi.Core.Api;

namespace GeZi.Core.Support
{
    /// <summary>
    /// 降速时该做什么动作（2026-11-22，用户原话「不同的网盘有不同策略」）。
    /// </summary>
    public enum SlowHealAction
    {
        /// <summary>
        /// 不换链：本网盘的限速来自**单台 CDN 主机**或**单 IP 总带宽**，
        /// 换一条链只是换签名，服务端配额一分不多 —— 换了纯属空转。
        /// </summary>
        None = 0,

        /// <summary>
        /// 热切换直链 + 让活跃分片重连：本网盘的多条直链可能落在**不同节点**，
        /// 换一条确实有机会换到给得多的那台。
        /// </summary>
        HotSwitchLink = 1,
    }

    /// <summary>
    /// 各网盘的「降速自愈」策略表。
    ///
    /// <para>
    /// 🚨 2026-11-22 第二轮（用户实测纠正）：
    /// 上一版是按「换链能不能换到不同节点」分流的 —— 夸克三条直链同一主机，判成「不换链」。
    /// 但实测证明真正起作用的是**换链之后连接有没有跟着重建**：
    /// 换链只改「下一次请求用哪个地址」，512 路在飞连接全挂旧地址，
    /// 分片 1.45 MB、每路 9.2 KB/s，要 170 秒才轮到新请求 —— 等于没换。
    /// 而原来的「重建 service」能把 512 条连接全部换新，速度确实回到 20 兆以上。
    /// ⇒ 所以四家**统一启用换链**，差别只落在「换完怎么重建连接」上（见调用方）：
    /// 分片多的分批重建，分片少的一次断完。链池与取链频率的逻辑一行不动。
    /// </para>
    /// <para>
    /// 阈值仍按网盘分开（<see cref="FloorBpsFor"/>）：迅雷峰值实测只有 0.6~1.5 MB/s，
    /// 拿 5 MB/s 当「掉速线」它永远触发不了；阿里单 IP 2.5 MB/s 硬限同理。
    /// </para>
    /// </summary>
    public static class PanHealPolicy
    {
        /// <summary>
        /// 这个网盘掉速时该做什么。
        /// </summary>
        public static SlowHealAction ActionFor(int panKind)
        {
            // 四家统一换链（2026-11-22 第二轮）。None 保留给将来真要按网盘关掉时用，
            // 目前没有任何一家走这条分支 —— 链池轮换是有用的，只是换完必须让连接跟上。
            return SlowHealAction.HotSwitchLink;
        }

        /// <summary>
        /// 这个网盘「真的掉速了」的绝对下限（字节/秒）。
        ///
        /// <para>
        /// 依据是各家实测上限，不是拍脑袋：夸克能到 30 MB/s、UC 单 IP 7~8、
        /// 阿里 2.5 硬限、迅雷 16 路 0.6~1.5。阈值必须落在各家自己的量级里，
        /// 否则要么永远触发不了（迅雷用 5 MB/s 就是），要么正常波动就被判掉速。
        /// </para>
        /// </summary>
        public static double FloorBpsFor(int panKind)
        {
            switch (panKind)
            {
                case (int)PanKind.Xunlei: return 512 * 1024;      // 0.5 MB/s
                case (int)PanKind.Aliyun: return 1024 * 1024;     // 1 MB/s
                case (int)PanKind.Uc: return 2 * 1024 * 1024;     // 2 MB/s
                // 🚨 2026-12-06 修正：夸克原来写 5 MB/s，是「正常账号能跑 20~30 MB/s」时期的数。
                //   本机实测这个账号单连接只有 10~70 KB/s：128 条 ≈1.2、256 条 ≈3.2、
                //   600 条能到 7 但十几秒后服务端就不再给数据（掉到 2 条连接 / 0.2 MB/s）。
                //   也就是说峰值根本摸不到 5，`worthHealing` 永远为假 ——
                //   引擎里写好的「掉速热切换直链」（换链重开突发窗口）一次都不会触发。
                //   阈值降到 1.5 MB/s 后，掉到 0.2 的轮次会被判掉速并换链。
                //   可用 GEZI_HEAL_FLOOR_KB 覆盖（单位 KB/s）。
                default: return HealFloorFromEnv(1536);            // 夸克 1.5 MB/s
            }
        }

        /// <summary>读环境变量覆盖阈值（KB/s），非法值回落到给定默认。</summary>
        private static double HealFloorFromEnv(int defaultKb)
        {
            string env = System.Environment.GetEnvironmentVariable("GEZI_HEAL_FLOOR_KB");
            int kb;
            if (int.TryParse(env, out kb) && kb >= 64 && kb <= 102400)
            {
                return kb * 1024.0;
            }
            return defaultKb * 1024.0;
        }

        /// <summary>日志用：为什么这家不做换链（说明给用户看，避免以为程序卡了）。</summary>
        public static string ReasonFor(int panKind)
        {
            switch (panKind)
            {
                case (int)PanKind.Uc:
                    return "UC 单 IP 总带宽 7~8 MB/s";
                case (int)PanKind.Aliyun:
                    return "阿里单 IP 约 2.5 MB/s 硬限速";
                case (int)PanKind.Xunlei:
                    return "迅雷并发封 16，超了会大面积 503";
                default:
                    return "夸克按连接限速，加连接线性有效";
            }
        }
    }
}
