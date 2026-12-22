namespace WebGame.Server;

/// <summary>由角色日志恢复本服国战共享事实，竞争门贯穿候选验证至保存结果发布。</summary>
public sealed partial class NetworkEngine
{
    private readonly SemaphoreSlim countryWarGate = new(1, 1);
    private readonly Dictionary<long, RoleInfo> countryWarRoles = [];
    private bool countryWarLoaded;
    private long countryWarSequence;
    private long countryWarGeneration;
    private long countryWarLoadedGeneration = -1;

    /// <summary>保存前复核阵营、官职及夺城意图；调用方不得提前持有此门。</summary>
    /// <param name="candidate">独立角色候选。</param><returns>由公共提交释放的持门凭据。</returns>
    private async Task<CountryWarReservation> CountryWarReserveAsync(RoleInfo candidate)
    {
        bool allocate = candidate.Game.CountryWar.Story > 0 && candidate.Game.CountryWar.Camp == 0 &&
            candidate.Game.CountryWar.Season == CountryWarHelper.Phase(candidate, config).Season &&
            CountryWarHelper.Phase(candidate, config).Phase == 3;
        // 只读投影比较战力与国战事实，避免为一次早退判断克隆整份角色。
        var publishedProbe = roles.Read(candidate.ActorId, role => (
            ProjectionChanged: candidate.Game.CountryWar.Story > 0 &&
                (CountryWarHelper.Power(role) != CountryWarHelper.Power(candidate) ||
                 CountryWarPassHelper.DisplayedLevel(role) != CountryWarPassHelper.DisplayedLevel(candidate)),
            HasChanges: HasCountryWarChanges(role.Game.CountryWar, candidate.Game.CountryWar)));
        bool projectionChanged = publishedProbe?.ProjectionChanged ?? candidate.Game.CountryWar.Story > 0;
        // 角色尚未进入缓存时仍进入公共门；确认无变化才跳过。
        if (!allocate && !projectionChanged && publishedProbe is not null && !publishedProbe.Value.HasChanges)
            return new CountryWarReservation { Held = false };
        await countryWarGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await LoadCountryWarAsync();
            long generation = Interlocked.Read(ref countryWarGeneration);
            if (!countryWarUncertainActors.IsEmpty)
                throw new GameplayException("国战共享状态存在待确认存档，请先确认保存。");
            CountryWarStateInfo state = candidate.Game.CountryWar;
            // 角色属性可能由其他经济操作更新，排名读取合并发布缓存后的快照。
            foreach (RoleInfo merged in roles.MergeRanking(countryWarRoles.Values.ToArray()))
                countryWarRoles[merged.ActorId] = merged;
            // 先冻结已到边界，再允许当前候选改变战力、归属或战令资格。
            EnsureCountryWarBoundariesLocked(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            CountryWarStateInfo prior = countryWarRoles.TryGetValue(candidate.ActorId, out RoleInfo? old)
                ? CountryWarHelper.Current(old, config) : new();
            if (state.Season == CountryWarHelper.Phase(candidate, config).Season && state.Story > 0)
            {
                int assigned = CountryWarAssignedCamp(state.Season, candidate.ActorId);
                if (assigned > 0)
                {
                    if (state.Camp != 0 && state.Camp != assigned)
                        throw new GameplayException("系统已为角色分配国战阵营，不能更换。");
                    state.Camp = assigned;
                }
                if (state.Camp != 0 && prior.Camp == 0)
                {
                    var members = CountryWarMembers(candidate, state.Season, state.Story);
                    int cap = Math.Max(1, (int)Math.Ceiling((members.Length + 1) / 7d));
                    if (assigned == 0 && members.Count(role => EffectiveCountryWarCamp(role, state.Season) == state.Camp) >= cap)
                        throw new GameplayException("所选国战阵营人数已满。");
                }
                if (CountryWarHelper.Phase(candidate, config).Phase == 3 && state.Camp == 0)
                {
                    // 恢复时仍未选择的角色只进入有名额阵营，稳定散列决定随机顺序。
                    var members = CountryWarMembers(candidate, state.Season, state.Story);
                    int cap = Math.Max(1, (int)Math.Ceiling((members.Length + 1) / 7d));
                    state.Camp = Enumerable.Range(1, 7).Where(camp => members.Count(role =>
                            EffectiveCountryWarCamp(role, state.Season) == camp) < cap)
                        .OrderBy(camp => CountryWarRandomKey(state.Season, 0, 0, candidate.ActorId + camp)).First();
                }
            }
            if (state.PendingCapture != 0)
            {
                int city = state.PendingCapture;
                bool valid = state.Season == CountryWarHelper.Phase(candidate, config).Season &&
                    CountryWarHelper.Phase(candidate, config).Phase == 3 && state.Story > 0 && state.Camp > 0 &&
                    CountryWarHelper.CaptureTime(config) && candidate.InstanceId == city &&
                    CountryWarHelper.MapRows(config, state.Story, city).Any(row => CountryWarHelper.Int(row, "type") == 1);
                int currentCamp = valid ? CountryWarOwner(state.Season, state.Story, city) : 0;
                // 夺城意图可能在同一图腾的并发死亡提交间过期；不能因此回滚击杀者普通结算。
                if (valid && currentCamp != state.Camp)
                {
                    state.Events.Add(new CountryWarEventInfo { Sequence = checked(++countryWarSequence), Season = state.Season,
                        Story = state.Story, Camp = state.Camp, Kind = "capture", City = city, ActorId = candidate.ActorId,
                        At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                    GameplayEventHelper.OnEvent(candidate, config,
                        new GameplayEvent("country-war-capture", city, 1, candidate.MapId));
                }
                state.PendingCapture = 0;
            }
            int businessDay = ItemUseCountHelper.CurrentDay();
            if (state.PendingParticipation && !state.Events.Any(value => value.Season == state.Season &&
                (value.Kind is "capture" or "participate") && int.Parse(DateTimeOffset.FromUnixTimeMilliseconds(value.At)
                    .ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd")) == businessDay))
            {
                state.Events.Add(new CountryWarEventInfo { Sequence = checked(++countryWarSequence), Season = state.Season,
                    Story = state.Story, Camp = state.Camp, Kind = "participate", ActorId = candidate.ActorId,
                    At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            }
            state.PendingParticipation = false;
            if (state.PendingAppointActor > 0)
            {
                if (CountryWarPosition(candidate) != 1 || state.PendingAppointPosition is not (4 or 5) ||
                    !countryWarRoles.TryGetValue(state.PendingAppointActor, out RoleInfo? target) ||
                    CountryWarHelper.Current(target, config).Camp != state.Camp ||
                    CountryWarHelper.Current(target, config).Story != state.Story ||
                    CountryWarHelper.Current(target, config).Season != state.Season ||
                    CountryWarPosition(target) is >= 1 and <= 3)
                    throw new GameplayException("国战任命权限或目标无效。");
                state.Events.Add(new CountryWarEventInfo { Sequence = checked(++countryWarSequence), Season = state.Season,
                    Story = state.Story, Camp = state.Camp, Kind = "appoint", ActorId = target.ActorId, Position = state.PendingAppointPosition,
                    At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                state.PendingAppointActor = 0; state.PendingAppointPosition = 0;
            }
            if (state.PendingNotice is not null)
            {
                if (CountryWarPosition(candidate) is < 1 or > 3) throw new GameplayException("只有前三职务可编辑国战公告。");
                state.Events.Add(new CountryWarEventInfo { Sequence = checked(++countryWarSequence), Season = state.Season,
                    Story = state.Story, Camp = state.Camp, Kind = "notice", Text = state.PendingNotice,
                    At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                state.PendingNotice = null;
            }
            if (state.PositionClaimed && (state.PositionDay != prior.PositionDay || !prior.PositionClaimed))
            {
                // 官职奖励只按持共享门时的准确职务计算，不能用门外过期排名价格。
                int position = CountryWarPosition(candidate);
                var row = CountryWarHelper.Prop(CountryWarHelper.Row(config, "NationalWarPositionRewardConfig", state.Story), position.ToString());
                RewardHelper.Apply(candidate, config, RewardHelper.Read(CountryWarHelper.Prop(row, "rewards")));
            }
            // 真实事件和官职奖励可能连带改变任务、成长及战令，投影必须记录最终派生事实。
            GameplayEventHelper.Refresh(candidate, config);
            RoleAttrHelper.Recalculate(candidate, config);
            long nowProjection = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int displayedLevel = candidate.Game.CountryWarPass.Season == state.Season
                ? CountryWarPassHelper.DisplayedLevel(candidate) : 0;
            long power = CountryWarHelper.Power(candidate);
            CountryWarProjectionInfo? latestProjection = state.Projections.LastOrDefault(value => value.Season == state.Season);
            if (state.Story > 0 && (latestProjection is null ||
                    latestProjection.Story != state.Story || latestProjection.Camp != state.Camp ||
                    latestProjection.Power != power || latestProjection.DisplayedLevel != displayedLevel ||
                    latestProjection.Name != candidate.Name))
            {
                state.Projections.Add(new CountryWarProjectionInfo
                {
                    At = nowProjection, Season = state.Season, Story = state.Story, Camp = state.Camp,
                    Power = power, DisplayedLevel = displayedLevel, Name = candidate.Name
                });
            }
            return new CountryWarReservation { ActorId = candidate.ActorId, Generation = generation };
        }
        catch { countryWarGate.Release(); throw; }
    }

    /// <summary>保存成功后发布共享角色日志并释放竞争门。</summary>
    /// <param name="reservation">当前预留凭据。</param><param name="candidate">已保存角色。</param>
    private void CountryWarPublish(CountryWarReservation reservation, RoleInfo candidate)
    {
        if (!reservation.Held) return;
        if (reservation.Generation == Interlocked.Read(ref countryWarGeneration))
        {
            countryWarRoles[candidate.ActorId] = candidate.Clone();
            var saved = CountryWarStore().Read();
            countryWarFactsDirty |= saved.Projections.GetValueOrDefault(candidate.ActorId)?.Count != candidate.Game.CountryWar.Projections.Count ||
                saved.Events.GetValueOrDefault(candidate.ActorId)?.Count != candidate.Game.CountryWar.Events.Count;
            try { SyncCountryWarFactsLocked(); }
            catch (Exception ex)
            {
                // 角色行已经成功，不向经济调用方报告回滚；脏镜像在下一边界前从权威角色日志恢复。
                countryWarFactsDirty = true;
                UIMessage.SendLogger($"国战角色 {candidate.ActorId} 已保存，公共投影等待恢复：{ex.GetType().Name}。");
            }
        }
        CountryWarRelease(reservation);
    }

    /// <summary>明确保存失败时释放预留而不发布候选。</summary><param name="reservation">当前凭据。</param>
    private void CountryWarRelease(CountryWarReservation reservation)
    {
        if (!reservation.Held) return;
        reservation.Held = false;
        countryWarGate.Release();
    }

    /// <summary>保存结果不明时冻结全部国战变更，防止另一角色重复夺城。</summary><param name="reservation">当前凭据。</param>
    private void CountryWarFreeze(CountryWarReservation reservation)
    {
        if (reservation.Held) countryWarUncertainActors.TryAdd(reservation.ActorId, 0);
        CountryWarRelease(reservation);
    }

    /// <summary>恢复确认后重新读取全部角色日志，不在账号门内同步等待国战门。</summary>
    /// <param name="actorId">已经确认其角色行结果的准确角色。</param>
    private void InvalidateCountryWarCache(long actorId)
    {
        Interlocked.Increment(ref countryWarGeneration);
        countryWarUncertainActors.TryRemove(actorId, out _);
        countryWarLoaded = false;
    }

    /// <summary>持竞争门加载本服全部玩家日志，冲突序号视为损坏存档。</summary><returns>恢复任务。</returns>
    private async Task LoadCountryWarAsync()
    {
        while (true)
        {
            long generation = Interlocked.Read(ref countryWarGeneration);
            if (countryWarLoaded && countryWarLoadedGeneration == generation) return;
            RoleInfo[] all = await ReadRankingRolesAsync();
            HashSet<long> versions = [];
            long sequence = 0;
            Dictionary<long, RoleInfo> loaded = [];
            foreach (RoleInfo role in all)
            {
                role.Game.CountryWar.Validate();
                foreach (CountryWarEventInfo value in role.Game.CountryWar.Events)
                {
                    if (!versions.Add(value.Sequence)) throw new InvalidDataException("国战共享日志存在重复版本。");
                    sequence = Math.Max(sequence, value.Sequence);
                }
                RoleInfo restored = role.Clone();
                // 数据库不保存运行时分层面板，查询和当前竞争需由常驻事实恢复；历史快照仍只读投影。
                restored.AttributeLayers.WithoutBuff = RoleAttrHelper.GetInheritableAttributes(restored, config);
                loaded[role.ActorId] = restored;
            }
            // 确认存档可能在读取期间改变；整轮重读后才允许使用这一代共享事实。
            if (generation != Interlocked.Read(ref countryWarGeneration)) continue;
            countryWarRoles.Clear();
            foreach (var pair in loaded) countryWarRoles.Add(pair.Key, pair.Value);
            countryWarSequence = sequence;
            countryWarLoaded = true;
            countryWarLoadedGeneration = generation;
            countryWarFactsDirty = true;
            return;
        }
    }

    /// <summary>取得一份查询共享状态所需的角色快照。</summary><returns>独立角色列表。</returns>
    private async Task<RoleInfo[]> CountryWarSnapshotAsync()
    {
        await countryWarGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await LoadCountryWarAsync();
            EnsureCountryWarBoundariesLocked(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            RoleInfo[] result = roles.MergeRanking(countryWarRoles.Values.ToArray());
            foreach (RoleInfo role in result)
            {
                role.AttributeLayers.WithoutBuff = RoleAttrHelper.GetInheritableAttributes(role, config);
                if (role.Game.CountryWar.Camp == 0)
                    role.Game.CountryWar.Camp = CountryWarAssignedCamp(role.Game.CountryWar.Season, role.ActorId);
            }
            return result;
        }
        finally { countryWarGate.Release(); }
    }

    /// <summary>在共享门内枚举同赛期与剧本的已报名角色。</summary>
    /// <param name="candidate">当前候选，排除缓存中的旧本人。</param><param name="season">赛期。</param><param name="story">剧本。</param>
    /// <returns>其他参加角色。</returns>
    private RoleInfo[] CountryWarMembers(RoleInfo candidate, int season, int story) => countryWarRoles.Values
        .Where(role => role.ActorId != candidate.ActorId && role.Game.CountryWar.Season == season && role.Game.CountryWar.Story == story).ToArray();

    /// <summary>持共享门读取城市最新归属。</summary>
    /// <param name="season">赛期。</param><param name="story">剧本。</param><param name="city">城池副本。</param><returns>阵营或零。</returns>
    private int CountryWarOwner(int season, int story, int city) => countryWarRoles.Values.SelectMany(role => role.Game.CountryWar.Events)
        .Where(value => value.Season == season && value.Story == story && value.Kind == "capture" && value.City == city)
        .OrderByDescending(value => value.Sequence).FirstOrDefault()?.Camp ?? 0;

    /// <summary>持共享门复用查询职务规则，避免领奖与客户端展示不一致。</summary>
    /// <param name="role">权威角色。</param><returns>官职编号或零。</returns>
    private int CountryWarPosition(RoleInfo role) => CountryWarPositionFrom(role, countryWarRoles.Values.ToArray());

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> countryWarUncertainActors = new();

    /// <summary>仅赛期报名、阵营或共享变更需要竞争门。</summary>
    /// <param name="before">发布前角色事实。</param><param name="after">待提交角色事实。</param><returns>国战事实发生改变。</returns>
    private static bool HasCountryWarChanges(CountryWarStateInfo before, CountryWarStateInfo after) =>
        before.Season != after.Season || before.Story != after.Story || before.Camp != after.Camp ||
        before.PendingCapture != after.PendingCapture || before.PendingAppointActor != after.PendingAppointActor ||
        before.PendingAppointPosition != after.PendingAppointPosition || before.PendingNotice != after.PendingNotice ||
        before.PendingParticipation != after.PendingParticipation ||
        before.Guide != after.Guide || before.GiftMask != after.GiftMask ||
        before.PositionClaimed != after.PositionClaimed || before.NpcClaimed != after.NpcClaimed ||
        before.PositionDay != after.PositionDay ||
        !before.FirstClaimed.SetEquals(after.FirstClaimed) ||
        before.TransferUntil != after.TransferUntil || before.Events.Count != after.Events.Count;
}
