using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>独立实体保存首位归属；账号门先于玩法门，网络通知不持玩法门。</summary>
public sealed partial class NetworkEngine
{
    private readonly SemaphoreSlim firstAchievementGate = new(1, 1);
    private FirstAchievementPublicState? firstAchievementPublic;

    /// <summary>取得本服首位公共存储，数据库失败不得降级为角色扫描或内存目录。</summary>
    /// <returns>须持首位玩法门使用的公共存储。</returns>
    private FirstAchievementPublicState FirstAchievementStore() =>
        firstAchievementPublic ??= new FirstAchievementPublicState(settings.ServerId, config);

    /// <summary>接入玩家前逐角色恢复公共预留，不在玩法门内取得任何账号门。</summary>
    /// <returns>全部首位预留恢复完成。</returns>
    private async Task StartFirstAchievementsAsync()
    {
        long[] actors;
        await firstAchievementGate.WaitAsync().ConfigureAwait(false);
        try { actors = FirstAchievementStore().Read().Pending.ToList().Select(value => value.ActorId).ToArray(); }
        finally { firstAchievementGate.Release(); }
        foreach (long actorId in actors)
        {
            RoleInfo saved = await Task.Run(() => repository.GetRoleForRecovery(actorId, settings.ServerId))
                .ConfigureAwait(false);
            await firstAchievementGate.WaitAsync().ConfigureAwait(false);
            try { FirstAchievementStore().Resolve(saved); }
            finally { firstAchievementGate.Release(); }
        }
    }

    /// <summary>新候选产生前确认同角色旧预留，禁止覆盖尚未恢复的操作键。</summary>
    /// <param name="before">持账号门且未冻结的权威角色。</param>
    /// <returns>旧预留发布或撤销完成。</returns>
    private async Task PrepareFirstAchievementChangeAsync(RoleInfo before)
    {
        await firstAchievementGate.WaitAsync().ConfigureAwait(false);
        try { FirstAchievementStore().Resolve(before); }
        finally { firstAchievementGate.Release(); }
    }

    /// <summary>角色行保存前持久化新归属和领奖预留，只冻结相冲突目标的竞争。</summary>
    /// <param name="candidate">已经产生真实达成及奖励、尚未保存的独立角色。</param>
    /// <returns>统一保存流程确认或撤销的持久化凭据。</returns>
    private Task<FirstAchievementReservation> FirstAchievementReserveAsync(RoleInfo candidate) =>
        FirstAchievementReserveAsync(null, candidate);

    /// <summary>按指定修改前基线预留首位，供后台异步处理避免占用账号门。</summary>
    /// <param name="before">修改前首获状态快照；为空时读取权威缓存。</param>
    /// <param name="candidate">已完成首获变更的独立快照。</param>
    /// <returns>统一保存流程确认或撤销的持久化凭据。</returns>
    private async Task<FirstAchievementReservation> FirstAchievementReserveAsync(RoleInfo? before, RoleInfo candidate)
    {
        // 优先使用调用方提供的修改前基线，后台任务不读取可能已被原地修改的权威首获状态。
        FirstAchievementStateInfo previous = before?.Game.FirstAchievements.Clone() ??
            roles.ReadValue(candidate.ActorId, role => role.Game.FirstAchievements.Clone()) ??
            throw new InvalidOperationException("首位提交角色不在权威缓存中。");
        FirstAchievementStateInfo next = candidate.Game.FirstAchievements;
        string[] changed = next.Achieved.Except(previous.Achieved)
            .Concat(next.Claimed.Except(previous.Claimed).Where(next.Winners.Contains))
            .Where(key => FirstAchievementHelper.TryKey(key, out int id, out _) && id is (75 or 77))
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        if (changed.Length == 0) return new();
        await firstAchievementGate.WaitAsync().ConfigureAwait(false);
        try
        {
            FirstAchievementPublicState store = FirstAchievementStore();
            FirstAchievementPublicInfo state = store.Read();
            List<FirstAchievementWinnerInfo> winners = state.Winners.ToList();
            List<FirstAchievementPendingInfo> pending = state.Pending.ToList();
            if (pending.Any(value => value.ActorId == candidate.ActorId))
                throw new GameplayException("本角色首位提交尚待确认，请先确认保存。");
            FirstAchievementPendingInfo operation = new()
            {
                ActorId = candidate.ActorId, OperationKey = "first-achievement:" + Guid.NewGuid().ToString("N")
            };
            foreach (string key in changed)
            {
                _ = FirstAchievementHelper.TryKey(key, out int id, out int target);
                if (pending.SelectMany(value => value.Changes.ToList())
                    .Any(value => value.ActivityId == id && value.ObjectId == target))
                    throw new GameplayException("该首位目标的保存结果尚待确认，请稍后重试。");
                FirstAchievementWinnerInfo? winner = winners.SingleOrDefault(value =>
                    value.ActivityId == id && value.ObjectId == target);
                bool newClaim = next.Claimed.Contains(key) && !previous.Claimed.Contains(key);
                // 领取不能根据私有资格镜像创造赢家或覆盖公共已领事实，候选奖励尚未落库。
                if (newClaim && (id == 77 || next.Winners.Contains(key)) &&
                    (winner is null || winner.ActorId != candidate.ActorId || winner.Claimed))
                    throw new InvalidDataException("首位领奖与公共赢家或已领取事实不一致。");
                if (winner is not null && winner.ActorId != candidate.ActorId)
                {
                    if (next.Winners.Contains(key) || next.Claimed.Contains(key) && id == 77)
                        throw new InvalidDataException("角色首位资格与公共归属冲突。");
                    continue;
                }
                next.Winners.Add(key);
                bool claimed = next.Claimed.Contains(key);
                if (winner is not null && winner.Claimed == claimed) continue;
                JsonElement rule = FirstAchievementHelper.Entries(config, id)
                    .GetProperty(target.ToString(CultureInfo.InvariantCulture));
                operation.Changes.Add(new FirstAchievementWinnerInfo
                {
                    ActivityId = id, ObjectId = target, ActorId = candidate.ActorId,
                    Name = winner?.Name ?? candidate.Name, Type = rule.GetProperty("type").GetInt32(),
                    System = rule.GetProperty("system").GetInt32(), Claimed = claimed
                });
            }
            if (operation.Changes.Count == 0) return new();
            state.Pending.Add(operation);
            store.Save(state);
            // 凭据必须与达成、奖励和领取位写入同一角色行，公共预留不能先成为赢家。
            next.LastPublicOperation = operation.OperationKey;
            return new FirstAchievementReservation { Key = operation.OperationKey, ActorId = candidate.ActorId };
        }
        finally { firstAchievementGate.Release(); }
    }

    /// <summary>角色行成功后确认公共归属，失败保留预留并由统一流程冻结角色。</summary>
    /// <param name="reservation">当前公共预留。</param><param name="candidate">已保存角色。</param>
    /// <returns>首位公共事实发布完成。</returns>
    private async Task FirstAchievementPublishAsync(FirstAchievementReservation reservation, RoleInfo candidate)
    {
        if (reservation.Key.Length == 0) return;
        await firstAchievementGate.WaitAsync().ConfigureAwait(false);
        try { FirstAchievementStore().Resolve(candidate); }
        finally { firstAchievementGate.Release(); }
    }

    /// <summary>角色明确未提交时撤销当前预留；公共保存失败仍保留数据库恢复凭据。</summary>
    /// <param name="reservation">本次已经持久化的操作。</param>
    /// <returns>预留撤销完成。</returns>
    private async Task FirstAchievementReleaseAsync(FirstAchievementReservation reservation)
    {
        if (reservation.Key.Length == 0) return;
        await firstAchievementGate.WaitAsync().ConfigureAwait(false);
        try
        {
            FirstAchievementPublicState store = FirstAchievementStore();
            FirstAchievementPublicInfo state = store.Read();
            FirstAchievementPendingInfo? pending = state.Pending.ToList()
                .SingleOrDefault(value => value.OperationKey == reservation.Key);
            if (pending is not null)
            {
                state.Pending.Remove(pending);
                store.Save(state);
            }
        }
        finally { firstAchievementGate.Release(); }
    }

    /// <summary>保存结果不明时保留持久预留，竞争由预留目标隔离且不持有异步门。</summary>
    /// <param name="reservation">已经持久化、不能擅自撤销的操作凭据。</param>
    private static void FirstAchievementFreeze(FirstAchievementReservation reservation)
    {
        // 公共Pending已持久化；角色恢复或下次启动依据同次保存的操作键确认结果。
        _ = reservation;
    }

    /// <summary>统一存档确认角色行后恢复公共首位，调用方随后才可解除角色冻结。</summary>
    /// <param name="saved">调用方持账号门且严格确认的权威角色。</param>
    private void ResolveFirstAchievementRole(RoleInfo saved)
    {
        firstAchievementGate.Wait();
        try { FirstAchievementStore().Resolve(saved); }
        finally { firstAchievementGate.Release(); }
    }
}
