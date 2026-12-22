namespace WebGame.Server;

/// <summary>首杀首获公共实体的独立候选保存与角色凭据恢复。</summary>
internal sealed class FirstAchievementPublicState
{
    private readonly PublicStateStore<FirstAchievementPublicInfo> storage;
    private readonly GameConfig config;
    private FirstAchievementPublicInfo state;

    /// <summary>严格读取本服全服归属及预留，数据库失败不能降级为空目录。</summary>
    /// <param name="serverId">配置中的单服编号。</param><param name="config">固定首位目录配置。</param>
    public FirstAchievementPublicState(int serverId, GameConfig config)
    {
        this.config = config;
        storage = new PublicStateStore<FirstAchievementPublicInfo>(serverId);
        state = storage.Load(() => new FirstAchievementPublicInfo());
        Validate(state);
    }

    /// <summary>在玩法门内复制当前权威图，候选不共享赢家或预留子对象。</summary>
    /// <returns>数据库主键均为零的独立公共候选。</returns>
    public FirstAchievementPublicInfo Read()
    {
        storage.EnsureAvailable();
        return Copy(state);
    }

    /// <summary>核验完整新图并读回确认后才发布缓存。</summary>
    /// <param name="candidate">持玩法门、基于当前图创建的独立候选。</param>
    public void Save(FirstAchievementPublicInfo candidate)
    {
        Validate(candidate);
        storage.Save(candidate);
        state = Copy(candidate);
    }

    /// <summary>由周期存档将最新公共候选写回数据库。</summary>
    public void Flush() => storage.Flush();

    /// <summary>依据严格确认的角色行发布或撤销其预留，不从全角色JSON重建公共权威。</summary>
    /// <param name="saved">数据库已确认的角色，不能使用尚未保存的候选。</param>
    public void Resolve(RoleInfo saved)
    {
        FirstAchievementPublicInfo next = Read();
        FirstAchievementPendingInfo? pending = next.Pending.ToList()
            .SingleOrDefault(value => value.ActorId == saved.ActorId);
        if (pending is null) return;
        FirstAchievementStateInfo personal = saved.Game.FirstAchievements;
        if (personal.LastPublicOperation == pending.OperationKey)
        {
            foreach (FirstAchievementWinnerInfo change in pending.Changes.ToList())
            {
                string key = FirstAchievementHelper.Key(change.ActivityId, change.ObjectId);
                if (!personal.Achieved.Contains(key) || !personal.Winners.Contains(key) ||
                    personal.Claimed.Contains(key) != change.Claimed)
                    throw new InvalidDataException("角色首位操作凭据存在，但归属或奖励事实不完整。");
                FirstAchievementWinnerInfo? existing = next.Winners.ToList().SingleOrDefault(value =>
                    value.ActivityId == change.ActivityId && value.ObjectId == change.ObjectId);
                if (existing is null)
                    next.Winners.Add(CopyWinner(change));
                else
                {
                    // 目标已有归属时只能推进同一赢家的领取状态，不能改名或转移归属。
                    if (existing.ActorId != change.ActorId || existing.Claimed && !change.Claimed)
                        throw new InvalidDataException("首位预留与已发布归属冲突。");
                    existing.Claimed = change.Claimed;
                }
            }
        }
        // 无同次角色凭据表示该候选没有提交；删除预留与发布归属使用同一新图。
        next.Pending.Remove(pending);
        Save(next);
    }

    /// <summary>复制完整子实体图并清空数据库主键，保留业务身份。</summary>
    /// <param name="value">已确认图或待保存图。</param>
    /// <returns>不共享可变对象的新图。</returns>
    private static FirstAchievementPublicInfo Copy(FirstAchievementPublicInfo value) => new()
    {
        Winners = value.Winners.ToList().Select(CopyWinner).ToListSafe(),
        Pending = value.Pending.ToList().Select(pending => new FirstAchievementPendingInfo
        {
            OperationKey = pending.OperationKey, ActorId = pending.ActorId,
            Changes = pending.Changes.ToList().Select(CopyWinner).ToListSafe()
        }).ToListSafe()
    };

    /// <summary>复制一条归属，不复用已发布关联行编号。</summary>
    /// <param name="value">源归属。</param><returns>独立子实体。</returns>
    internal static FirstAchievementWinnerInfo CopyWinner(FirstAchievementWinnerInfo value) => new()
    {
        ActivityId = value.ActivityId, ObjectId = value.ObjectId, Type = value.Type,
        System = value.System, ActorId = value.ActorId, Name = value.Name, Claimed = value.Claimed
    };

    /// <summary>检查公共图身份、唯一目标及操作键，拒绝损坏预留继续覆盖数据库。</summary>
    /// <param name="value">严格读取或准备提交的完整公共图。</param>
    private void Validate(FirstAchievementPublicInfo value)
    {
        if (value.Winners is null || value.Pending is null)
            throw new InvalidDataException("首位公共关联列表缺失。");
        List<FirstAchievementWinnerInfo> winners = value.Winners.ToList();
        List<FirstAchievementPendingInfo> pending = value.Pending.ToList();
        if (pending.Any(item => item is null || item.ActorId <= 0 ||
                item.ActorId > BagHelper.MaximumExactInteger || string.IsNullOrEmpty(item.OperationKey) ||
                item.OperationKey.Length > 80 ||
                !item.OperationKey.StartsWith("first-achievement:", StringComparison.Ordinal) ||
                item.Changes is null || item.Changes.Count == 0) ||
            pending.Select(item => item.ActorId).Distinct().Count() != pending.Count ||
            pending.Select(item => item.OperationKey).Distinct().Count() != pending.Count)
            throw new InvalidDataException("首位公共预留身份或凭据无效。");
        List<FirstAchievementWinnerInfo> changes = pending.SelectMany(item => item.Changes.ToList()).ToList();
        if (winners.Concat(changes).Any(item => item is null || item.ActivityId is not (75 or 77) ||
                item.ObjectId <= 0 || item.Type != (item.ActivityId == 75 ? 2 : 1) || item.System <= 0 ||
                item.ActorId <= 0 || item.ActorId > BagHelper.MaximumExactInteger || string.IsNullOrEmpty(item.Name)) ||
            winners.Select(item => (item.ActivityId, item.ObjectId)).Distinct().Count() != winners.Count ||
            changes.Select(item => (item.ActivityId, item.ObjectId)).Distinct().Count() != changes.Count ||
            pending.Any(item => item.Changes.ToList().Any(change => change.ActorId != item.ActorId)))
            throw new InvalidDataException("首位公共目标重复或归属无效。");
        foreach (FirstAchievementWinnerInfo item in winners.Concat(changes))
        {
            // 公共存档必须仍对应固定客户端目录，不能悄悄隐藏未知目标或错误分类。
            if (!FirstAchievementHelper.Entries(config, item.ActivityId).TryGetProperty(
                    item.ObjectId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var rule) ||
                rule.GetProperty("type").GetInt32() != item.Type ||
                rule.GetProperty("system").GetInt32() != item.System)
                throw new InvalidDataException("首位公共存档目标与配置不一致。");
        }
        foreach (FirstAchievementWinnerInfo change in changes)
        {
            FirstAchievementWinnerInfo? existing = winners.SingleOrDefault(item =>
                item.ActivityId == change.ActivityId && item.ObjectId == change.ObjectId);
            if (existing is not null && (existing.ActorId != change.ActorId || existing.Name != change.Name ||
                    existing.Claimed && !change.Claimed))
                throw new InvalidDataException("首位公共预留不能转移赢家或撤销已领取事实。");
        }
    }
}
