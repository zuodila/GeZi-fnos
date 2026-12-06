// GeZi 鸽子下载器
// Copyright (C) 2026 GeZi contributors
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 全局连接闸门（跨任务）+ 自适应并发。
//
// 🚨🚨 为什么必须要有闸门（2026-12-06 实测）：
//   网盘的并发配额是**按账号**结算的，而引擎里每个任务各自按 threads 开连接。
//   用户一次勾 6 个分卷（各 512）就是 3000+ 条并发请求，实测结果：
//     · 626 条 → 合计 7.4 MB/s（正常）
//     · 1253 条 → 掉到 2 条、0.7 MB/s，日志里几千条 "The operation has timed out"
//   因为服务端的做法不是拒绝，而是**不回数据**：多余连接全部卡到读超时，
//   重试风暴把原本能跑的那几百条也挤掉了。
//
// 🚨🚨 为什么判据是「许可利用率」而不是「失败率」（2026-12-07 00:10 实测踩的坑）：
//   第一版按「开连接失败率 > 45% 就缩」来做，结果把跑得好好的任务砍死了：
//     · 00:10:29  连接 165，上限 300，速度 1.4 MB/s —— 正常
//     · 00:10:36  连接 207，上限 364，速度 2.2 MB/s —— 还在涨，但失败率显示 100%
//   原因是失败率按「尝试次数」统计，而高并发下 512 个 worker 里绝大多数尝试
//   都在超时（分片要跑几百秒，成功的那些一直占着连接），尝试失败率天然接近 100%，
//   跟「服务端到底给不给带宽」没有关系。按它缩容等于自废武功。
//
//   真正的坏状态是：服务端**不回数据** → 拿到的许可全都建不起连接 →
//   在飞连接数掉到个位数。所以看「在飞连接 / 当前上限」这个利用率：
//     · 利用率 < 25% 持续 3 个窗口 → 说明许可发了却建不起连接，服务端在拒绝我们，缩
//     · 利用率 ≥ 50% → 说明是我们在自己卡自己，可以继续涨
//   惩罚窗口里利用率 ≈ 0%，会自动退到地板；窗口一过，利用率上来又自动涨回硬上限。
using System;
using System.Threading;
using System.Threading.Tasks;

namespace GeZi.DownloadEngine.Transport
{
    /// <summary>
    /// 跨任务的全局连接数上限：真正打开响应流之前必须拿到一个许可。
    /// 上限会按「许可利用率」自适应升降（建不起连接就缩，用满了就涨）。
    /// </summary>
    public static class GlobalConnGate
    {
        /// <summary>默认硬上限：实测 600 条左右是拐点（626 条仍能跑满 7.4 MB/s）。</summary>
        public const int DefaultLimit = 600;

        private const int TickMs = 2000;
        private const int MinSamples = 12;      // 一个窗口内至少这么多次尝试才值得判断（任务空闲时不判断）
        private const double HighUtil = 0.50;   // 高于这个利用率 → 我们自己卡自己，该涨

        /// <summary>
        /// 「门口有人在等」的门槛：同时有这么多分片卡在 <see cref="AcquireAsync"/> 上，
        /// 就是最真实的需求信号（比 attempts 诚实 —— 大家都堵在门口时谁也 ReportAttempt 不了）。
        /// </summary>
        private const int StarveWaiters = 8;

        /// <summary>软启动起点：新任务/重启后先只放这么多条，靠利用率涨回硬上限。</summary>
        private const int SoftStartLimit = 96;

        /// <summary>判「服务端彻底不理我们」的门槛：一个窗口内这么多次尝试却一条连接都没建起来。</summary>
        private const int ZeroLiveAttempts = 40;

        /// <summary>连续两个窗口全零才冷却（避免启动瞬间、正常抖动被误判）。</summary>
        private const int ZeroStreakToCool = 2;

        /// <summary>「多久一次连接都没建起来」才允许冷却（毫秒）。</summary>
        private const long NoLiveCoolMs = 30_000;

        /// <summary>首次冷却秒数，之后每次翻倍，封顶。</summary>
        private const int CoolBaseSec = 20;
        private const int CoolMaxSec = 180;

        /// <summary>
        /// 冷却结束后从多少条重新起步。
        /// 🚨 必须比 <see cref="SoftStartLimit"/> 小得多：惩罚窗口刚过时服务端还在
        ///    「看我们一眼就拒」的状态，96 条同时 SYN 会立刻触发下一轮冷却
        ///    （实测 01:06 连续 20→40→80→160 秒就是这么来的）。24 条建得起来后，
        ///    governor 会按利用率每 2 秒 +64 自己涨回去。
        /// </summary>
        private const int RecoverLimit = 24;

        private static readonly SemaphoreSlim Gate = CreateGate();

        // 🚨 注意：这两个字段**不能**在这里写初值。
        //   静态字段按声明顺序初始化，而 Gate = CreateGate() 声明在上面，
        //   也就是说 CreateGate 里的赋值会先执行、再被这里的初值覆盖回 600 ——
        //   软启动 96 就永远不生效（实测 deploy 后 /api/tasks 显示 alloc=600 才发现）。
        private static int _hardMax;
        private static int _limit;
        private static int _reserved;
        private static int _waiting;
        private static int _timeouts;
        private static int _attempts;     // 窗口内：建连尝试次数
        private static int _live;         // 当前真实在飞连接数
        private static int _holding;      // 0/1：扣留循环是否正在跑（防重复扣留，见 Reconcile）
        private static int _zeroStreak;   // 连续「在飞 0 条」的窗口数
        private static int _cooldownCount; // 连续冷却次数（冷却时长按次数递增）
        private static long _cooldownUntil; // 冷却结束时刻（Environment.TickCount64 口径）
        private static int _pausedTasks;   // 当前处于暂停态的任务数（见 PauseHold）
        private static long _lastLiveTick;  // 最近一次成功建连的时刻（判「服务端彻底不理我们」用）

        /// <summary>
        /// 暂停期间「在飞数掉了」是用户主动停下的，不是服务端拒连。
        /// <para>
        /// 🚨 2026-12-07 01:52：暂停 = 本轮下载直接结束（见 Program.cs 的 SetPause），
        /// 在飞数从 512 一下掉到 0。如果 governor 按这个数判，会把正常暂停当成
        /// 「服务端在建连失败」→ 连续降档、甚至整队冷却 20 秒 + 上限打回 96。
        /// 用户看到的就是「暂停一下，恢复后速度要爬好几分钟」。
        /// 所以只要有任务处于暂停态，governor 完全跳过判定（窗口清零，不缩不涨不冷却）。
        /// </para>
        /// </summary>
        public static void PauseHold(bool paused)
        {
            if (paused)
            {
                Interlocked.Increment(ref _pausedTasks);
            }
            else if (Volatile.Read(ref _pausedTasks) > 0)
            {
                Interlocked.Decrement(ref _pausedTasks);
            }
        }

        public static bool AnyPaused { get { return Volatile.Read(ref _pausedTasks) > 0; } }

        /// <summary>上限变化时的输出口（由 Web 层接到 web.log）。</summary>
        public static Action<string> LogSink;

        private static SemaphoreSlim CreateGate()
        {
            int limit = DefaultLimit;
            string env = Environment.GetEnvironmentVariable("GEZI_TOTAL_CONNS");
            int v;
            if (int.TryParse(env, out v) && v >= 8 && v <= 4096)
            {
                limit = v;
            }
            _hardMax = limit;
            // 🚨 软启动（2026-12-07 00:40）：原来一上来就放满 600 条。
            //   但这个账号的单连接只有 4~67 KB/s，600 条同时建连会把服务端的
            //   SYN/请求队列打爆 —— 实测直接表现为「预检 5 秒握手超时、任务判死、
            //   进度 0%」。改成从 96 条起（每 4 秒 +64，约 30 秒涨满），
            //   先让第一批连接真的读到数据，再往上加。
            _limit = Math.Min(limit, SoftStartLimit);
            int initial = _limit;
            _ = Task.Run(() =>
            {
                try { Reconcile(initial); } catch { }
                GovernorLoop();
            });
            return new SemaphoreSlim(limit, limit);
        }

        /// <summary>当前生效上限（会随利用率浮动）。</summary>
        public static int Limit { get { return Volatile.Read(ref _limit); } }

        /// <summary>配置的硬上限（不浮动）。</summary>
        public static int HardMax { get { return _hardMax; } }

        /// <summary>当前真实在飞的连接数。</summary>
        public static int Live { get { return Volatile.Read(ref _live); } }

        /// <summary>正在等许可的分片数（诊断用）。</summary>
        public static int Waiting { get { return Volatile.Read(ref _waiting); } }

        /// <summary>排队等过许可的次数（诊断用；现在等待不会超时，只是「排过队」的计数）。</summary>
        public static int Timeouts { get { return Volatile.Read(ref _timeouts); } }

        /// <summary>冷却剩余秒数（0 = 没有冷却）。给界面用：让用户看到「在等」而不是「卡死」。</summary>
        public static int CooldownLeftSec
        {
            get
            {
                long left = Volatile.Read(ref _cooldownUntil) - Environment.TickCount64;
                return left <= 0 ? 0 : (int)(left / 1000) + 1;
            }
        }

        /// <summary>记录一次建连尝试（不区分成败，只在「有没有活干」上用于忽略空闲窗口）。</summary>
        public static void ReportAttempt() { Interlocked.Increment(ref _attempts); }

        /// <summary>一条连接真正建立（拿到响应头）。必须在释放时配 <see cref="Leave"/>。</summary>
        public static void Enter()
        {
            Volatile.Write(ref _lastLiveTick, Environment.TickCount64);
            Interlocked.Increment(ref _live);
        }

        /// <summary>连接释放。</summary>
        public static void Leave()
        {
            if (Interlocked.Decrement(ref _live) < 0)
            {
                Interlocked.Exchange(ref _live, 0);
            }
        }

        /// <summary>
        /// 拿一个许可。拿到后必须 <see cref="Release"/>。
        /// <para>
        /// 🚨🚨 这里是**无限等待**，只有任务被取消才退出 —— 这是 2026-12-07 00:45 用户截图
        /// （任务 19.2% 判「写盘失败：全局连接已满（上限 203 条）」）之后的修正。
        /// </para>
        /// <para>
        /// 原来的写法是「等 90 秒拿不到就返回 false」，调用方把它转成一个普通
        /// <see cref="System.IO.IOException"/>。而引擎的异常分类里，只有「带传输层特征」
        /// 的 IOException 才算可重试（<c>RetryPolicy.IsTransportIo</c>），这条消息既没有
        /// 「传输连接」也没有「连接已关闭」字样 ⇒ 落进兜底 catch ⇒
        /// <c>LogCritical("分片 N 发生致命错误")</c> + throw ⇒ 融合引擎整体失败 ⇒
        /// 任务判死，还套上「写盘失败：」前缀（让用户去查磁盘，完全错误的归因）。
        /// </para>
        /// <para>
        /// 语义上闸门满就是**排队**：自适应把上限从 600 降到 203 时，512 个 worker 里
        /// 必然有 300 多个在等许可，这是设计预期，不是错误。等待期间分片原地不动、
        /// 续传点完好，许可一空出来立刻建连继续下。
        /// </para>
        /// </summary>
        public static async Task AcquireAsync(CancellationToken cancel)
        {
            // 🚨🚨 2026-12-07 00:55：冷却期不发放任何新连接。
            //   实测（00:51~00:52）账号被压进惩罚窗口后，512 个 worker 每个窗口仍会发起
            //   180~298 次建连尝试，全部读超时 —— 这种重试风暴只会把惩罚窗口拖得更长。
            //   与其每秒打几百次，不如整队停 20~180 秒（按次数翻倍），让服务端忘掉我们。
            await WaitCooldownAsync(cancel).ConfigureAwait(false);

            if (Gate.Wait(0, CancellationToken.None))
            {
                return;
            }

            Interlocked.Increment(ref _waiting);
            Interlocked.Increment(ref _timeouts);   // 语义改为「排队过多少次」，纯诊断
            try
            {
                await Gate.WaitAsync(cancel).ConfigureAwait(false);
                // 排队期间可能刚好进入冷却：拿到许可也要先还回去等，别在冷却期建连。
                if (Volatile.Read(ref _cooldownUntil) - Environment.TickCount64 > 0)
                {
                    try { Gate.Release(); } catch (SemaphoreFullException) { }
                    await WaitCooldownAsync(cancel).ConfigureAwait(false);
                    // 冷却结束后重新排队
                    await Gate.WaitAsync(cancel).ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _waiting);
            }
        }

        private static async Task WaitCooldownAsync(CancellationToken cancel)
        {
            while (true)
            {
                long left = Volatile.Read(ref _cooldownUntil) - Environment.TickCount64;
                if (left <= 0) return;
                await Task.Delay((int)Math.Min(left, 1000), cancel).ConfigureAwait(false);
            }
        }

        /// <summary>归还许可。</summary>
        public static void Release()
        {
            try { Gate.Release(); }
            catch (SemaphoreFullException) { /* 多还一次：忽略，不能让收尾路径抛异常 */ }
        }

        // —— 自适应：用「扣住许可不还」来实现上限下移（SemaphoreSlim 上限不可变） ——
        private static void GovernorLoop()
        {
            while (true)
            {
                try
                {
                    Thread.Sleep(TickMs);
                    int attempts = Interlocked.Exchange(ref _attempts, 0);
                    int cur = Volatile.Read(ref _limit);
                    int live = Volatile.Read(ref _live);
                    int waiting = Volatile.Read(ref _waiting);

                    // ---- ① 服务端拒连 → 整队冷却 ----
                    // 🚨🚨 2026-12-07 02:35 修「每个任务刚开始就被误判成『服务端拒连』，
                    //   上限直接打到 24 条，之后整场都只有几百 KB/s」：
                    //   旧判据只有「在飞 0 + 窗口内 ≥40 次尝试」，可任务刚提交的头几秒
                    //   （解析分享、取链、预检）本来就是 0 条在飞，而 512 个 worker 已经
                    //   在拼命 ReportAttempt → 每次都精准踩中 → 冷却 → RecoverLimit=24。
                    //   实测日志 01:28 / 01:38×4 / 01:49 / 02:18 全是这个假阳性。
                    //   真判据必须加一条：**有人真的堵在闸门门口等许可**（waiting>0），
                    //   连一条都建不起来，才叫服务端不理我们。
                    // 🚨 再叠一道时间闸：最近 30 秒内**一次都没成功建连**才算「服务端不理我们」。
                    //   否则任务刚提交（DNS/取链/TLS 慢）或链子刚换（预检 5 秒）都可能
                    //   短暂 0 在飞，2 个窗口就够骗出一次冷却 —— 而冷却会把上限打到 24。
                    bool noLiveForLong = Environment.TickCount64 - Volatile.Read(ref _lastLiveTick) > NoLiveCoolMs;
                    if (!AnyPaused && live == 0 && waiting > 0 && attempts >= ZeroLiveAttempts && noLiveForLong)
                    {
                        if (Interlocked.Increment(ref _zeroStreak) >= ZeroStreakToCool)
                        {
                            Interlocked.Exchange(ref _zeroStreak, 0);
                            int n = Interlocked.Increment(ref _cooldownCount);
                            int sec = Math.Min(CoolMaxSec, CoolBaseSec * (1 << Math.Min(3, n - 1)));
                            Volatile.Write(ref _cooldownUntil, Environment.TickCount64 + sec * 1000L);
                            if (Volatile.Read(ref _limit) > RecoverLimit)
                            {
                                Volatile.Write(ref _limit, RecoverLimit);
                                Reconcile(RecoverLimit);
                            }
                            var csink = LogSink;
                            if (csink != null)
                            {
                                csink("服务端拒连：窗口内 " + attempts + " 次尝试、在飞 0 条"
                                    + "（" + waiting + " 个分片在等许可），"
                                    + "暂停发放新连接 " + sec + " 秒（第 " + n + " 次冷却），"
                                    + "等惩罚窗口过后从 " + RecoverLimit + " 条重新起步");
                            }
                            continue;
                        }
                    }
                    else
                    {
                        Interlocked.Exchange(ref _zeroStreak, 0);
                        if (live > 0) Interlocked.Exchange(ref _cooldownCount, 0);
                    }

                    // ---- ② 只涨不降 ----
                    // 🚨🚨 2026-12-07 02:35 删除「利用率 <25% 连续 3 窗口就 ×0.6」这一档。
                    //   两个致命后果，实测都踩到了：
                    //   · 低利用率几乎总是「没人干活」（任务刚起、暂停、收尾），
                    //     根本不是服务端拒连 —— 降档纯属自残；真正的拒连由 ① 负责。
                    //   · 一旦降到 RecoverLimit=24，`_waiting` 有 500 多个分片堵着，
                    //     但每窗口的 attempts 只有 12~14 次（大家都卡在门口，压根没机会
                    //     重新 ReportAttempt），`attempts < MinSamples` 又把窗口判成「空闲」
                    //     → 24 条永远涨不回去。这就是持续几十分钟的「几百 KB/s」。
                    //
                    //   现在涨的判据换成「有没有人在门口等」——`waiting` 是本进程最诚实的
                    //   需求信号：有人等就是要更多连接，直接从 24 一路抬到硬上限。
                    bool cooling = Volatile.Read(ref _cooldownUntil) > Environment.TickCount64;
                    bool starved = waiting >= StarveWaiters;
                    bool saturated = attempts >= MinSamples && (long)live * 10 >= (long)cur * 5;
                    if (!cooling && cur < _hardMax && (starved || saturated))
                    {
                        // 低档时步子迈大些（24 → 88 → 152 → 228 → 342 → 513 → 600，约 12 秒涨满），
                        // 高档时半步走，避免一口气把服务端打爆。
                        int step = cur < 128 ? 64 : Math.Max(64, cur / 2);
                        int next = Math.Min(_hardMax, cur + step);
                        Volatile.Write(ref _limit, next);
                        Reconcile(next);
                        var sink = LogSink;
                        if (sink != null)
                        {
                            sink("并发自适应：" + cur + " → " + next + " 条，在飞 " + live
                                + " 条，" + waiting + " 个分片在等许可"
                                + (starved ? "（名额不够用）" : "（利用率 "
                                    + (cur <= 0 ? 100 : live * 100 / cur) + "%）"));
                        }
                    }
                }
                catch
                {
                    // governor 绝不能挂：任何异常下一轮继续
                }
            }
        }

        /// <summary>把「该扣住的许可数」对齐到 hardMax - effective。</summary>
        private static void Reconcile(int effective)
        {
            int target = Math.Max(0, _hardMax - effective);
            int held = Volatile.Read(ref _reserved);
            if (held > target)
            {
                int give = held - target;
                Interlocked.Add(ref _reserved, -give);
                // 逐个放：Release(int) 一旦会超过 capacity 就整体抛异常、一个都不放，
                // 那会让 _reserved 与 Gate 真实计数永久错开（上限从此再也升不回去）。
                for (int i = 0; i < give; i++)
                {
                    try { Gate.Release(); }
                    catch (SemaphoreFullException) { break; }
                }
                return;
            }

            // 🚨🚨 2026-12-07 00:45 修「降档会把许可扣过头」：
            //   原来每一轮 governor 判定要缩，就 Task.Run 一个 HoldAsync(差额)。
            //   但 HoldAsync 是异步抢许可的 —— 它还没抢够时 _reserved 仍是旧值，
            //   下一轮（2 秒后）又看到 held < target，于是**再起一个 HoldAsync**，
            //   多个并发抢 → 扣留量远超目标 → worker 拿不到许可全部饿死 →
            //   在飞掉到 0 → 利用率 0% → 继续降档 → 死亡螺旋。
            //   截图里「上限 203 条但页面上写着 264 条在飞」就是这个错位。
            //   现在用 _holding 保证同一时刻只有一个扣留循环，且每抢到一个都重新核对目标。
            if (held < target && Interlocked.CompareExchange(ref _holding, 1, 0) == 0)
            {
                _ = Task.Run(HoldLoopAsync);
            }
        }

        private static async Task HoldLoopAsync()
        {
            try
            {
                while (true)
                {
                    int target = Math.Max(0, _hardMax - Volatile.Read(ref _limit));
                    if (Volatile.Read(ref _reserved) >= target) return;

                    await Gate.WaitAsync().ConfigureAwait(false);

                    // 等待期间上限可能已经涨回去了：这时刚抢到的许可要还回去，
                    // 否则它会一直被冻结在 _reserved 里，上限看起来涨了却没有新连接。
                    int now = Math.Max(0, _hardMax - Volatile.Read(ref _limit));
                    if (Volatile.Read(ref _reserved) >= now)
                    {
                        try { Gate.Release(); } catch (SemaphoreFullException) { }
                        return;
                    }
                    Interlocked.Increment(ref _reserved);
                }
            }
            catch
            {
                // 扣留失败不能让 governor 停摆：下一轮 Reconcile 会重来
            }
            finally
            {
                Interlocked.Exchange(ref _holding, 0);
            }
        }
    }
}
