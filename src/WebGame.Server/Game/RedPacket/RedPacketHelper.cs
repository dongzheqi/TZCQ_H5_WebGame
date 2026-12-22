using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>刷怪红包的真实击杀抽取、手动与自动开奖及原生累计奖励结算。</summary>
internal static class RedPacketHelper
{
    /// <summary>只对已经确认的一次真实死亡抽取一次红包，不按双爆或事件数量扩增机会。</summary>
    /// <param name="role">参与死亡结算的独立候选角色。</param><param name="config">固定配置与本地补充规则。</param>
    /// <param name="gameEvent">战斗死亡事务产生的权威事件。</param>
    internal static void OnEvent(RoleInfo role, GameConfig config, GameplayEvent gameEvent)
    {
        if (gameEvent.Kind != "monster-kill" || gameEvent.Count != 1 || gameEvent.Id <= 0 ||
            !role.Game.OpenSystems.Contains(Rule(config, "systemId")))
            return;
        if (!config.Table("MonstersConfig").TryGetProperty(
                gameEvent.Id.ToString(CultureInfo.InvariantCulture), out _))
            throw new InvalidDataException("刷怪红包收到不存在的怪物死亡事件。");
        Refresh(role, config);
        int chance = Rule(config, "killChanceBps");
        if (chance is < 0 or > 10000)
            throw new InvalidDataException("刷怪红包击杀概率超出万分比范围。");
        if (FastRandom.GetRandomInt(0, 9999) >= chance)
            return;
        // 只有实际抽中的超量红包计入损失，不能把每次满包击杀都记作丢失红包。
        RedPacketStateInfo state = role.Game.RedPackets;
        if (state.Pending >= Rule(config, "pendingCap"))
            state.LostCount = checked(state.LostCount + 1);
        else
            state.Pending++;
    }

    /// <summary>按UTC+8自然日刷新领取事实；此入口不随机开奖、不发奖励。</summary>
    /// <param name="role">独立候选或只读投影角色。</param><param name="config">本地规则及原生累计奖励配置。</param>
    internal static void Refresh(RoleInfo role, GameConfig config)
    {
        RedPacketStateInfo state = role.Game.RedPackets;
        state.Validate();
        int cap = Rule(config, "pendingCap");
        if (cap != 10 || state.Pending > cap)
            throw new InvalidDataException("刷怪红包待开上限必须与客户端说明的十个一致。");
        int today = BladeHelper.Today();
        if (state.DayKey == today)
            return;
        // type2属于当前组永久累计；跨日只清除每日type1及其特权第二份领取位。
        int permanentMask = 0;
        foreach (JsonProperty entry in Group(config, state.RewardGroup).EnumerateObject())
            if (entry.Value.GetProperty("type").GetInt32() == 2)
                permanentMask |= 1 << (entry.Value.GetProperty("index2").GetInt32() - 1);
        state.DayKey = today;
        state.DailyOpened = 0;
        state.FirstFlags &= permanentMask;
        state.SecondFlags = 0;
    }

    /// <summary>只在将要保存的候选内自动开完待开红包；背包不足保留全部待开数供后续重试。</summary>
    /// <param name="role">统一经济提交内的角色候选，禁止在普通缓存刷新中调用。</param>
    /// <param name="config">固定配置及自动开特权编号。</param>
    internal static void ProcessAutoOpen(RoleInfo role, GameConfig config)
    {
        if (role.Game.RedPackets.Pending <= 0 ||
            !role.Game.OpenSystems.Contains(Rule(config, "systemId")) ||
            PrivilegeHelper.SpecialAttributes(role, config).GetValueOrDefault(Rule(config, "autoPrivilege")) <= 0)
            return;
        // 整批在第二份快照试算；只允许明确的背包空间不足延后，配置错误仍必须暴露。
        RoleInfo trial = role.Clone();
        try { Open(trial, config, trial.Game.RedPackets.Pending, 0); }
        catch (GameplayException ex) when (ex.Message == "背包空间不足。") { return; }
        role.Game = trial.Game;
    }

    /// <summary>按同一奖励池开启指定待开红包，全部发物成功后才扣数量和写开奖回执。</summary>
    /// <param name="role">尚未保存的独立候选。</param><param name="config">固定道具、累计奖励与本地抽取规则。</param>
    /// <param name="count">本次开启数，客户端自动模式允许一至十任意数。</param>
    /// <param name="mode">零为具备特权83的自动模式，一为手动模式。</param>
    internal static void Open(RoleInfo role, GameConfig config, int count, int mode)
    {
        RequireOpen(role, config);
        Refresh(role, config);
        if (mode is not (0 or 1) || count < 1 || count > Rule(config, "pendingCap"))
            throw new GameplayException("红包开启数量或方式无效。");
        if (mode == 0 && PrivilegeHelper.SpecialAttributes(role, config)
                .GetValueOrDefault(Rule(config, "autoPrivilege")) <= 0)
            throw new GameplayException("尚未获得自动开启红包的特权。");
        RedPacketStateInfo state = role.Game.RedPackets;
        // 客户端收到旧S122后仍可能自动请求；已由服务端自动开空时只恢复权威状态。
        if (mode == 0 && state.Pending == 0)
            return;
        if (count > state.Pending)
            throw new GameplayException("待开红包数量不足。");
        int chance = Rule(config, "rechargeChanceBps");
        if (chance is < 0 or > 10000)
            throw new InvalidDataException("红包充值卡概率超出万分比范围。");
        int[] cards = Pool(config, "rechargeCardIds", 1);
        int[] talismans = Pool(config, "talismanRedPacketIds", 3);
        List<RewardInfo> rewards = [];
        for (int index = 0; index < count; index++)
        {
            // 类别5%/95%来自客户端说明；类别内部等概率为独立的本地补充规则。
            int[] pool = FastRandom.GetRandomInt(0, 9999) < chance ? cards : talismans;
            rewards.Add(new RewardInfo(1, pool[FastRandom.GetRandomInt(0, pool.Length - 1)], 1));
        }
        RewardHelper.Apply(role, config, rewards);
        state.Pending -= count;
        state.DailyOpened = checked(state.DailyOpened + count);
        state.TotalOpened = checked(state.TotalOpened + count);
        state.LifetimeOpened = checked(state.LifetimeOpened + count);
        if (mode == 0)
            state.AutoOpened = checked(state.AutoOpened + count);
        // 最近回执只服务差分通知，重登不会再次播放，更不会再次应用奖励。
        state.LastOpenSequence = checked(state.LastOpenSequence + 1);
        state.RecentOpens.Add(new RedPacketOpenReceipt { Sequence = state.LastOpenSequence, Rewards = rewards });
        if (state.RecentOpens.Count > 10)
            state.RecentOpens.RemoveAt(0);
    }

    /// <summary>领取当前组原生累计奖励；每日第一份与特权第二份分开领取，累计300档领取后晋级。</summary>
    /// <param name="role">统一提交内的独立角色候选。</param><param name="config">真实BossRedPacketTotalConfig。</param>
    /// <param name="index">当前组内的准确配置条目键，一至六。</param>
    internal static void Claim(RoleInfo role, GameConfig config, int index)
    {
        RequireOpen(role, config);
        Refresh(role, config);
        RedPacketStateInfo state = role.Game.RedPackets;
        if (index is < 1 or > 6 || !Group(config, state.RewardGroup).TryGetProperty(
                index.ToString(CultureInfo.InvariantCulture), out JsonElement entry))
            throw new GameplayException("红包累计奖励编号无效。");
        int type = entry.GetProperty("type").GetInt32();
        int target = entry.GetProperty("count").GetInt32();
        int bit = 1 << (entry.GetProperty("index2").GetInt32() - 1);
        if (type is not (1 or 2) || target <= 0)
            throw new InvalidDataException("红包累计奖励条件配置无效。");
        if ((type == 1 ? state.DailyOpened : state.TotalOpened) < target)
            throw new GameplayException("尚未达到红包累计开启条件。");
        bool second = (state.FirstFlags & bit) != 0;
        if (second && (type != 1 || (state.SecondFlags & bit) != 0))
            return;
        if (second && PrivilegeHelper.SpecialAttributes(role, config)
                .GetValueOrDefault(Rule(config, "doublePrivilege")) <= 0)
            return;
        RewardHelper.Apply(role, config, RewardHelper.Read(entry.GetProperty("reward")));
        if (second)
            state.SecondFlags |= bit;
        else
            state.FirstFlags |= bit;
        // 本地晋级规则：前两组各自累计300并领取该档后进入下一组，终身数与今日数保留。
        if (type == 2 && state.RewardGroup < 3)
        {
            state.CompletedGroups |= 1 << (state.RewardGroup - 1);
            state.RewardGroup++;
            state.TotalOpened = 0;
            state.FirstFlags = 0;
            state.SecondFlags = 0;
        }
    }

    /// <summary>核对原生系统742开启事实，不使用旧系统595作为红包资格。</summary>
    /// <param name="role">当前候选角色。</param><param name="config">本地系统编号配置。</param>
    private static void RequireOpen(RoleInfo role, GameConfig config)
    {
        if (!role.Game.OpenSystems.Contains(Rule(config, "systemId")))
            throw new GameplayException("刷怪红包尚未开放。");
    }

    /// <summary>读取本地整数规则，缺失或非整数时拒绝猜测默认值。</summary>
    /// <param name="config">已钉住的配置来源。</param><param name="name">准确规则键名。</param>
    /// <returns>配置原始整数。</returns>
    private static int Rule(GameConfig config, string name) => config.RedPacketRules.GetProperty(name).GetInt32();

    /// <summary>读取并验证当前奖励组的真实六档配置，领取位按原生index2解释。</summary>
    /// <param name="config">固定客户端配置。</param><param name="group">奖励组一至三。</param>
    /// <returns>原始配置中的奖励组。</returns>
    private static JsonElement Group(GameConfig config, int group)
    {
        JsonElement entries = config.Entry("BossRedPacketTotalConfig", group);
        if (entries.EnumerateObject().Count() != 6 ||
            entries.EnumerateObject().Any(entry => entry.Value.GetProperty("index2").GetInt32() is < 1 or > 6 ||
                entry.Value.GetProperty("rewardIndex").GetInt32() != group))
            throw new InvalidDataException("红包累计奖励组与固定客户端布局不一致。");
        return entries;
    }

    /// <summary>验证本地列出的实际道具及useType，避免以面额猜测不存在的物品编号。</summary>
    /// <param name="config">固定ItemConfig与本地奖励池。</param><param name="name">准确奖励池规则键。</param>
    /// <param name="useType">充值卡为一，灵符红包为三。</param>
    /// <returns>类别内部等概率抽样的真实物品编号。</returns>
    private static int[] Pool(GameConfig config, string name, int useType)
    {
        int[] ids = config.RedPacketRules.GetProperty(name).EnumerateArray().Select(value => value.GetInt32()).ToArray();
        if (ids.Length == 0 || ids.Distinct().Count() != ids.Length ||
            ids.Any(id => BagHelper.ItemConfig(config, id).GetProperty("useType").GetInt32() != useType))
            throw new InvalidDataException("红包开奖道具池无效。");
        return ids;
    }
}
