using System.Runtime.CompilerServices;
using System.Text.Json;
using Google.Protobuf;
using WebGame.Server.Protocol;

namespace WebGame.Server;

/// <summary>九重天劫使用所属角色100ms时钟；服务端独立生成天雷与判断存活。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>准确连接持有的本次试炼，断线后不复用旧会话实例。</summary>
    private readonly ConditionalWeakTable<ClientSession, MainlandTrialRuntime> mainlandTrials = new();

    /// <summary>登记天劫原生消息，客户端不能通过自报结果推进仙阶。</summary>
    private void RegisterMainlandTrialHandlers()
    {
        RegisterProtobuf(62, 1, c2sHeavenTriInfo.Parser, QueryMainlandTrialAsync);
        RegisterProtobuf(62, 4, c2sHeavenTriStart.Parser, StartMainlandTrialAsync);
        RegisterProtobuf(62, 5, c2sHeavenTriReset.Parser, ResetMainlandTrialAsync);
    }

    /// <summary>查询时先保存跨日事实，避免客户端展示过期的成功或重置次数。</summary>
    /// <param name="session">账号门内会话。</param><param name="request">空请求。</param>
    /// <returns>62/1。</returns>
    private async Task QueryMainlandTrialAsync(ClientSession session, c2sHeavenTriInfo request)
    {
        RoleInfo role = roles.Get(session);
        if (role.Game.Counters.GetValueOrDefault("heaven-trial:day") != ItemUseCountHelper.CurrentDay())
            role = await CommitGameplayAsync(session, MainlandSupportHelper.RefreshTrialDay);
        await SendMainlandTrialInfoAsync(session, role);
    }

    /// <summary>天劫期间由统一入口拒绝移动、恢复、道具和传送；结束后允许原生退出。</summary>
    /// <param name="session">当前会话。</param><returns>是否处于尚未结算的渡劫。</returns>
    private bool MainlandTrialIsActive(ClientSession session) =>
        mainlandTrials.TryGetValue(session, out MainlandTrialRuntime? runtime) && !runtime.Finished;

    /// <summary>接管固定1/68天劫地图入口，资格、门票和失败天雷数在入图同次保存。</summary>
    /// <param name="session">账号门内会话。</param><param name="map">固定地图。</param>
    /// <param name="condition">客户端条件组。</param><returns>是否属于天劫入口。</returns>
    private async Task<bool> TryEnterMainlandTrialAsync(ClientSession session, SceneInfo map, int condition)
    {
        if (!MainlandSupportHelper.IsTrialMap(map.InstanceId, map.SceneId))
            return false;
        RoleInfo role = roles.Get(session);
        if (MainlandTrialIsActive(session) || role.Hp <= 0 ||
            role.Game.DragonDungeons.Active is not null)
            throw new GameplayException("请先结束当前挑战。");
        int level = role.Game.Counters.GetValueOrDefault("heaven-trial:level");
        JsonElement table = config.Table("HeavenTribulationConfig");
        if (!table.TryGetProperty((level + 1).ToString(), out _) ||
            !table.TryGetProperty(level.ToString(), out JsonElement entry) ||
            IntMainlandTrial(entry, "fbId") != map.InstanceId)
            throw new GameplayException("该仙阶不对应当前渡劫入口。");
        GameplayConditionHelper.Require(role, config, entry.GetProperty("cond"));
        MapEntryHelper.ValidateDragonEntry(config, role, map, condition);
        int count = TrialCount(role);
        await TransferDragonDungeonAsync(session, map, candidate =>
        {
            RequireMainlandSupportSystem(candidate, 752);
            MainlandSupportHelper.RefreshTrialDay(candidate);
            GameplayConditionHelper.Require(candidate, config, entry.GetProperty("cond"));
            if (candidate.Game.Counters.GetValueOrDefault("heaven-trial:success") >=
                IntMainlandTrial(config.Table("HeavenTribulationBaseConfig"), "successCounts"))
                throw new GameplayException("今日渡劫成功次数已用完。");
            JsonElement costs = config.Table("HeavenTribulationCostConfig")
                .GetProperty(level.ToString()).GetProperty(count.ToString()).GetProperty("cost");
            RewardHelper.Consume(candidate, config, FlyingSwordAdventureHelper.AdjustEntryCosts(
                candidate, config, map.InstanceId, RewardHelper.Read(costs)));
        });
        mainlandTrials.Remove(session);
        mainlandTrials.Add(session, new MainlandTrialRuntime
        {
            Level = level, Count = count, InstanceId = map.InstanceId, SceneId = map.SceneId,
            ReadyAt = checked(Environment.TickCount64 + IntMainlandTrial(
                config.Table("HeavenTribulationBaseConfig"), "autoStartTime") * 1000L)
        });
        await SendMainlandTrialInfoAsync(session, roles.Get(session));
        return true;
    }

    /// <summary>客户端开始或继续按钮只请求推进；天雷未命中或段间隔未到时保持原状态。</summary>
    /// <param name="session">账号门内会话。</param><param name="request">空请求。</param>
    /// <returns>当前段开始通知。</returns>
    private async Task StartMainlandTrialAsync(ClientSession session, c2sHeavenTriStart request)
    {
        if (!mainlandTrials.TryGetValue(session, out MainlandTrialRuntime? runtime) || runtime.Finished)
            throw new GameplayException("当前没有进行中的渡劫。");
        long now = Environment.TickCount64;
        if (runtime.StrikeAt != 0 || now < runtime.NextAllowedAt)
            return;
        await BeginMainlandThunderAsync(session, runtime);
    }

    /// <summary>抽取当前仙阶、总雷数和段号的真实权重，先公告后等待三秒结算。</summary>
    /// <param name="session">账号门内会话。</param><param name="runtime">本次独立挑战。</param>
    /// <returns>62/3通知。</returns>
    private Task BeginMainlandThunderAsync(ClientSession session, MainlandTrialRuntime runtime)
    {
        JsonElement weights = config.Table("HeavenTribulationWeightConfig")
            .GetProperty(runtime.Level.ToString()).GetProperty(runtime.Count.ToString())
            .GetProperty((runtime.Completed + 1).ToString()).GetProperty("skillWeights");
        int total = weights.EnumerateArray().Sum(row => IntMainlandTrial(row, "weight"));
        if (total <= 0)
            throw new GameplayException("天劫权重配置无效。");
        int roll = Random.Shared.Next(total);
        foreach (JsonElement row in weights.EnumerateArray())
        {
            roll -= IntMainlandTrial(row, "weight");
            if (roll >= 0) continue;
            runtime.Skill = IntMainlandTrial(row, "skill");
            break;
        }
        runtime.StrikeAt = checked(Environment.TickCount64 + IntMainlandTrial(
            config.Table("HeavenTribulationBaseConfig"), "thunderTime") * 1000L);
        return SendAsync(session, 62, 3, new s2cHeavenTriFbInfo
            { Cnt = runtime.Completed + 1, SkillId = runtime.Skill }.ToByteArray());
    }

    /// <summary>所属玩家时钟每回调最多结算一雷，忙时不补发多段或信任客户端攻击结果。</summary>
    /// <param name="session">已持账号门的准确会话。</param><returns>本段生命和结果通知。</returns>
    private async Task AdvanceMainlandTrialAsync(ClientSession session)
    {
        if (!mainlandTrials.TryGetValue(session, out MainlandTrialRuntime? runtime) || runtime.Finished)
            return;
        RoleInfo before = roles.Get(session);
        if (before.InstanceId != runtime.InstanceId || before.MapId != runtime.SceneId)
        {
            mainlandTrials.Remove(session);
            return;
        }
        long now = Environment.TickCount64;
        if (runtime.Completed >= runtime.Count && before.Hp > 0)
        {
            await FinishMainlandTrialAsync(session, runtime, true);
            return;
        }
        if (before.Hp <= 0)
        {
            await FinishMainlandTrialAsync(session, runtime, false);
            return;
        }
        if (runtime.StrikeAt == 0)
        {
            if (now >= runtime.ReadyAt && now >= runtime.NextAllowedAt)
                await BeginMainlandThunderAsync(session, runtime);
            return;
        }
        if (now < runtime.StrikeAt) return;
        JsonElement args = config.Entry("EffectsConfig", runtime.Skill).GetProperty("args");
        // UI明确固定真伤和最大生命百分比；禁护盾、回血、复活、无敌及反伤链。
        decimal amount = Math.Max(0, (decimal)CombatEffectHelper.Value(args, "c") +
            before.HpMax * (decimal)CombatEffectHelper.Value(args, "a"));
        long damage = (long)Math.Min(before.Hp, decimal.Floor(amount));
        RoleInfo after = await CommitGameplayAsync(session, candidate =>
        {
            candidate.Hp = Math.Max(0, candidate.Hp - damage);
            if (candidate.Hp == 0)
            {
                candidate.Combat.Effects.Clear();
                candidate.Combat.UiProtections.Clear();
                candidate.Combat.ShieldSlows.Clear();
                // 天雷不经过普通技能死亡入口，真实存活转死亡在同一候选登记一次。
                GameplayEventHelper.OnEvent(candidate, config,
                    new GameplayEvent("role-death", 0, 1, candidate.MapId));
            }
        }, $"heaven-trial:strike:{runtime.Id}:{runtime.Completed + 1}", notify: false);
        // 保存已经确认后先推进本实例，发送失败不能让同一道天雷重复扣血。
        runtime.Completed++;
        runtime.StrikeAt = 0;
        runtime.NextAllowedAt = checked(now + IntMainlandTrial(config.Table("HeavenTribulationNameConfig")
            .GetProperty(runtime.Skill.ToString()), "nextReadyTime"));
        runtime.ReadyAt = runtime.NextAllowedAt;
        await SendAsync(session, 2, 1, SkillResult(EntityHandle(before), EntityHandle(before),
            runtime.Skill, before.X, before.Y, [EntityHandle(before)]));
        await SendAsync(session, 0, 32, BloodResult(EntityHandle(before), EntityHandle(before),
            damage, runtime.Skill, 1));
        await NotifyGameplayAsync(session, before, after);
        if (after.Hp <= 0)
        {
            session.Movement = null;
            session.ContinuousMoveStartedAt = 0; session.ContinuousMoveEndsAt = 0;
            deadTimes[after.ActorId] = now;
            await StopRoleSkillExecutionsAsync(session, sceneOwned: true, preserveFollowers: true);
            await FinishMainlandTrialAsync(session, runtime, false);
        }
        else if (runtime.Completed >= runtime.Count)
            await FinishMainlandTrialAsync(session, runtime, true);
    }

    /// <summary>失败减少下次雷数，成功推进一次仙阶与日次数；保存后才打开结算窗口。</summary>
    /// <param name="session">账号门内会话。</param><param name="runtime">准确本次挑战。</param>
    /// <param name="success">服务端存活判定。</param><returns>保存及62/1、62/2。</returns>
    private async Task FinishMainlandTrialAsync(ClientSession session, MainlandTrialRuntime runtime, bool success)
    {
        RoleInfo role = await CommitGameplayAsync(session, candidate =>
        {
            MainlandSupportHelper.RefreshTrialDay(candidate);
            if (success)
            {
                candidate.Game.Counters["heaven-trial:level"] = runtime.Level + 1;
                candidate.Game.Counters["heaven-trial:success"] = checked(
                    candidate.Game.Counters.GetValueOrDefault("heaven-trial:success") + 1);
            }
            candidate.Game.Counters["heaven-trial:count"] = success ? IntMainlandTrial(
                config.Table("HeavenTribulationBaseConfig"), "maxThunderNum") : Math.Max(1, runtime.Count - 1);
        }, $"heaven-trial:result:{runtime.Id}");
        runtime.Finished = true;
        await SendMainlandTrialInfoAsync(session, role);
        await SendAsync(session, 62, 2, new s2cHeavenTriResult
            { Result = success ? 1 : 0, Lv = role.Game.Counters.GetValueOrDefault("heaven-trial:level") }.ToByteArray());
    }

    /// <summary>每天一次恢复九雷，只清当前失败累积，不恢复今日成功资格。</summary>
    /// <param name="session">账号门内会话。</param><param name="request">空请求。</param><returns>62/1。</returns>
    private async Task ResetMainlandTrialAsync(ClientSession session, c2sHeavenTriReset request)
    {
        if (MainlandTrialIsActive(session))
            throw new GameplayException("渡劫期间不能重置。");
        RoleInfo role = await CommitGameplayAsync(session, candidate =>
        {
            RequireMainlandSupportSystem(candidate, 752);
            MainlandSupportHelper.RefreshTrialDay(candidate);
            int maximum = IntMainlandTrial(config.Table("HeavenTribulationBaseConfig"), "maxThunderNum");
            if (TrialCount(candidate) >= maximum)
                throw new GameplayException("当前没有需要重置的失败次数。");
            if (candidate.Game.Counters.GetValueOrDefault("heaven-trial:resets") >= IntMainlandTrial(
                config.Table("HeavenTribulationBaseConfig"), "resetNum"))
                throw new GameplayException("今日天劫重置次数已用完。");
            candidate.Game.Counters["heaven-trial:resets"] =
                checked(candidate.Game.Counters.GetValueOrDefault("heaven-trial:resets") + 1);
            candidate.Game.Counters["heaven-trial:count"] = maximum;
        });
        await SendMainlandTrialInfoAsync(session, role);
    }

    /// <summary>提供原生退出副本闭包，进行中的天劫按UI不能通过传送退出。</summary>
    /// <param name="session">账号门内会话。</param><returns>是否已接管退出。</returns>
    private async Task<bool> TryExitMainlandTrialAsync(ClientSession session)
    {
        RoleInfo role = roles.Get(session);
        if (!MainlandSupportHelper.IsTrialMap(role.InstanceId, role.MapId)) return false;
        if (MainlandTrialIsActive(session))
            throw new GameplayException("渡劫期间不能传送。");
        await TransferDragonDungeonAsync(session, config.GetMap(50003, 7003), candidate =>
        {
            if (candidate.Hp <= 0)
            {
                candidate.Hp = candidate.HpMax;
                candidate.Mp = candidate.MpMax;
            }
        });
        mainlandTrials.Remove(session);
        return true;
    }

    /// <summary>切图、重复登录交接和断线仅摘本连接运行时，持久仙阶及次数保持不变。</summary>
    /// <param name="session">准确会话。</param><param name="force">断线及停止强制清理。</param>
    private void CleanupMainlandTrial(ClientSession session, bool force = false)
    {
        if (force || !MainlandSupportHelper.IsTrialMap(roles.Get(session).InstanceId, roles.Get(session).MapId))
            mainlandTrials.Remove(session);
    }

    /// <summary>按固定客户端必填布局发送当前仙阶、雷数、剩余重置及已成功次数。</summary>
    /// <param name="session">会话。</param><param name="role">已提交角色。</param><returns>62/1。</returns>
    private Task SendMainlandTrialInfoAsync(ClientSession session, RoleInfo role) =>
        SendAsync(session, 62, 1, new s2cHeavenTriInfo
        {
            Lv = role.Game.Counters.GetValueOrDefault("heaven-trial:level"), Cnt = TrialCount(role),
            ResetTimes = Math.Max(0, IntMainlandTrial(config.Table("HeavenTribulationBaseConfig"), "resetNum") -
                role.Game.Counters.GetValueOrDefault("heaven-trial:resets")),
            SuccTimes = role.Game.Counters.GetValueOrDefault("heaven-trial:success")
        }.ToByteArray());

    /// <summary>没有失败事实时使用配置九雷，绝不把默认零当作免费跳过试炼。</summary>
    /// <param name="role">角色。</param><returns>本次应抗雷数。</returns>
    private int TrialCount(RoleInfo role) => role.Game.Counters.TryGetValue("heaven-trial:count", out int count)
        ? Math.Clamp(count, 1, IntMainlandTrial(config.Table("HeavenTribulationBaseConfig"), "maxThunderNum"))
        : IntMainlandTrial(config.Table("HeavenTribulationBaseConfig"), "maxThunderNum");

    /// <summary>读取当前配置行整数，字段缺失交由原配置校验报告。</summary>
    /// <param name="row">配置行。</param><param name="key">字段。</param><returns>整数。</returns>
    private static int IntMainlandTrial(JsonElement row, string key) => row.GetProperty(key).GetInt32();

    /// <summary>每个连接独立持有的毫秒截止时间，无独立Timer且不放入角色JSON。</summary>
    private sealed class MainlandTrialRuntime
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public int Level { get; init; }
        public int Count { get; init; }
        public int InstanceId { get; init; }
        public int SceneId { get; init; }
        public int Completed { get; set; }
        public int Skill { get; set; }
        public long ReadyAt { get; set; }
        public long StrikeAt { get; set; }
        public long NextAllowedAt { get; set; }
        public bool Finished { get; set; }
    }
}
