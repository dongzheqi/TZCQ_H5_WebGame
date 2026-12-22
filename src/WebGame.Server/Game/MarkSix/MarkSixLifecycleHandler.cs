namespace WebGame.Server;

/// <summary>宝彩公共实体、边界任务及角色行确认；不承担全服战斗推进。</summary>
public sealed partial class NetworkEngine
{
    private readonly SemaphoreSlim markSixGate = new(1, 1);
    private MarkSixPublicState? markSixPublic;
    private CancellationTokenSource? markSixStop;
    private Task? markSixTask;
    private int markSixPublicDirty;

    /// <summary>读取本服隔离的公共账本，损坏时停止启动。</summary>
    /// <returns>仅能在markSixGate内读取或修改的存储。</returns>
    private MarkSixPublicState MarkSixStore() => markSixPublic ??= new MarkSixPublicState(settings.ServerId);

    /// <summary>监听前按权威角色行恢复未决预留，再补结停服期间的期次。</summary>
    /// <returns>首次恢复和任务登记完成。</returns>
    public async Task StartMarkSixAsync()
    {
        if (markSixTask is not null)
            throw new InvalidOperationException("宝彩边界任务已启动。");
        long[] actors;
        await markSixGate.WaitAsync().ConfigureAwait(false);
        try { actors = MarkSixStore().Read().Pending.Select(value => value.ActorId).ToArray(); }
        finally { markSixGate.Release(); }
        foreach (long actor in actors)
        {
            // 数据库读取发生在公共门外；此时宿主尚未允许新业务。
            RoleInfo role = await Task.Run(() => repository.GetRoleForRecovery(actor, settings.ServerId));
            await ResolveMarkSixRoleAsync(role);
        }
        await markSixGate.WaitAsync().ConfigureAwait(false);
        try { EnsureMarkSixBoundariesLocked(DateTimeOffset.UtcNow.ToUnixTimeSeconds()); }
        finally { markSixGate.Release(); }
        markSixStop = new CancellationTokenSource();
        markSixTask = RunMarkSixBoundariesAsync(markSixStop.Token);
    }

    /// <summary>最终角色存档前取消边界任务并等待完成，不关闭其他玩法任务。</summary>
    /// <returns>宝彩任务完全退出。</returns>
    public async Task StopMarkSixAsync()
    {
        markSixStop?.Cancel();
        if (markSixTask is not null)
            await markSixTask.ConfigureAwait(false);
        markSixTask = null;
        markSixStop?.Dispose();
        markSixStop = null;
    }

    /// <summary>经济change之前绑定公共当前期，并清理此前已知失败留下的准确角色预留。</summary>
    /// <param name="candidate">尚未执行本次change、来源为已发布权威角色的独立候选。</param>
    /// <returns>当前期绑定和公共预留确认完成，不发送网络通知。</returns>
    private async Task PrepareMarkSixChangeAsync(RoleInfo candidate)
    {
        await markSixGate.WaitAsync().ConfigureAwait(false);
        try
        {
            MarkSixPublicState store = MarkSixStore();
            store.Resolve(candidate);
            EnsureMarkSixBoundariesLocked(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var state = store.Read();
            var period = state.Periods[state.CurrentDraw];
            MarkSixHelper.Prepare(candidate, state.CurrentDraw, period.DrawAt - 600);
        }
        finally { markSixGate.Release(); }
    }

    /// <summary>冻结开奖后建立下一期；有未确认角色行时保留旧期等待恢复，不猜测扣物结果。</summary>
    /// <param name="now">统一Unix秒。</param>
    private void EnsureMarkSixBoundariesLocked(long now)
    {
        MarkSixPublicState store = MarkSixStore();
        if (store.Read().CurrentDraw == 0)
        {
            var initial = store.Copy();
            initial.CurrentDraw = 1;
            initial.Periods.Add(1, new MarkSixPublicState.Period
            {
                StartAt = config.ServerOpenTime.ToUnixTimeSeconds(),
                DrawAt = MarkSixHelper.NextDrawAt(config, 0), Pool = MarkSixHelper.InitialPoolOf(config)
            });
            store.Save(initial);
        }
        while (store.Read().Periods[store.Read().CurrentDraw].DrawAt <= now)
        {
            if (store.Read().Pending.Count > 0)
                return;
            var candidate = store.Copy();
            var prior = candidate.Periods[candidate.CurrentDraw];
            SettleMarkSixPeriod(prior);
            candidate.CurrentDraw = checked(candidate.CurrentDraw + 1);
            candidate.Periods.Add(candidate.CurrentDraw, new MarkSixPublicState.Period
            {
                StartAt = prior.DrawAt, DrawAt = MarkSixHelper.NextDrawAt(config, prior.DrawAt),
                Pool = checked(MarkSixHelper.InitialPoolOf(config) + prior.Carry)
            });
            // 完整关联图确认发布后同时冻结旧期与建立新期，重启不重复结转或补池。
            store.Save(candidate);
            Interlocked.Exchange(ref markSixPublicDirty, 1);
        }
    }

    /// <summary>冻结四位数字与每注奖项，显式补池后分配，保证不透支、不超发。</summary>
    /// <param name="period">尚未发布的单期公共候选。</param>
    private void SettleMarkSixPeriod(MarkSixPublicState.Period period)
    {
        if (period.Settled)
            throw new InvalidDataException("宝彩期次已结算，不能重新开奖。");
        period.Numbers = Enumerable.Range(0, 4).Select(_ => FastRandom.GetRandomInt(0, 9)).ToArray();
        long fixedTotal = 0;
        long jackpots = 0;
        foreach ((long actor, var info) in period.Actors)
        {
            List<MarkSixPublicState.Prize> prizes = [];
            foreach (MarkSixBetInfo bet in info.Bets)
            {
                int hit = MarkSixHelper.Hits(bet, period.Numbers);
                var rule = config.Entry("SMarkSixPrizeConfig", hit);
                long lingfu = hit == 4 ? 0 : rule.GetProperty("rewards2").GetInt64();
                var prize = new MarkSixPublicState.Prize
                {
                    Hit = hit, Lingfu = lingfu,
                    Rewards = RewardHelper.Read(rule.GetProperty("rewards")).ToList()
                };
                // 固定实物不能夹带灵符，奖池现金只从Lingfu账目统一支付。
                if (prize.Rewards.Any(reward => reward.Type == 0 && reward.Id == 33))
                    throw new InvalidDataException("宝彩固定奖励与奖池灵符重复配置。");
                prizes.Add(prize);
                fixedTotal = checked(fixedTotal + lingfu);
                if (hit == 4) jackpots++;
            }
            period.Prizes.Add(actor, prizes);
        }
        long minimum = MarkSixHelper.MinimumJackpotOf(config);
        long maximum = MarkSixHelper.MaximumJackpotOf(config);
        if (maximum < minimum)
            throw new InvalidDataException("宝彩头奖封顶不能低于保底。");
        long required = checked(fixedTotal + jackpots * minimum);
        if (required > BagHelper.MaximumExactInteger)
            throw new InvalidDataException("宝彩本期奖励负债超过可精确同步范围。");
        period.SystemTopUp = Math.Max(0, checked(required - period.Pool));
        long available = checked(period.Pool + period.SystemTopUp - fixedTotal);
        if (checked(period.Pool + period.SystemTopUp) > BagHelper.MaximumExactInteger)
            throw new InvalidDataException("宝彩本期奖池超过可精确同步范围。");
        long share = jackpots == 0 ? 0 : Math.Min(maximum, available / jackpots);
        foreach (var prize in period.Prizes.Values.SelectMany(value => value).Where(value => value.Hit == 4))
            prize.Lingfu = share;
        period.Carry = checked(available - share * jackpots);
        period.Settled = true;
    }

    /// <summary>边界任务只维护公共账本，最多30秒重试；只在真实共享变化时广播。</summary>
    /// <param name="cancellationToken">宿主取消信号。</param><returns>任务停止。</returns>
    private async Task RunMarkSixBoundariesAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            long next = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30;
            try
            {
                await markSixGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    EnsureMarkSixBoundariesLocked(now);
                    var state = MarkSixStore().Read();
                    long draw = state.Periods[state.CurrentDraw].DrawAt;
                    next = Math.Min(next, draw - 600 > now ? draw - 600 : Math.Max(now + 1, draw));
                }
                finally { markSixGate.Release(); }
                if (Interlocked.Exchange(ref markSixPublicDirty, 0) != 0)
                    await BroadcastMarkSixStateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                UIMessage.SendLogger($"宝彩边界或广播失败，保留公共账本等待重试：{ex.GetType().Name}。");
                Interlocked.Exchange(ref markSixPublicDirty, 1);
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(
                    next - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 1, 30)), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    /// <summary>共享期次或奖池改变后推送在线角色，门外发送且不驱动个人玩法。</summary>
    /// <param name="cancellationToken">宿主取消信号。</param><returns>本次通知尝试结束。</returns>
    private async Task BroadcastMarkSixStateAsync(CancellationToken cancellationToken)
    {
        foreach (ClientSession session in accounts.Values.Where(value => value.Ready && !value.Superseded))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await SendMarkSixStateAsync(session, roles.Get(session)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                UIMessage.SendLogger($"宝彩共享通知未完成，角色 {session.ActorId} 重登可恢复：{ex.GetType().Name}。");
            }
        }
    }
}
