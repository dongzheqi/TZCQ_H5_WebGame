using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>红包窗口内活动的角色候选计算，所有奖励与领取事实由外层同次保存。</summary>
internal static class RedPacketActivityHelper
{
    /// <summary>真实活动编号，不能将type889当作活动号。</summary>
    public static readonly int[] Ids = [1906, 1907, 1908, 88901, 88902];
    private static readonly int[] MainlandTargets = [3, 5, 7, 8, 9, 10, 11, 12, 13, 14];

    /// <summary>判断是否由本模块负责活动状态和领奖。</summary>
    /// <param name="id">活动配置编号。</param><returns>已实现时为真。</returns>
    public static bool IsSupported(int id) => Ids.Contains(id);

    /// <summary>按个人开服时间和固定系统门槛判断活动是否可操作。</summary>
    /// <param name="role">角色事实。</param><param name="config">固定配置。</param>
    /// <param name="id">活动编号。</param><returns>活动已开放时为真。</returns>
    public static bool IsOpen(RoleInfo role, GameConfig config, int id)
    {
        if (!IsSupported(id) || !config.Table("ActivityConfig").TryGetProperty(
                id.ToString(CultureInfo.InvariantCulture), out JsonElement entry) ||
            entry.TryGetProperty("openLevel", out JsonElement system) &&
                !role.Game.OpenSystems.Contains(system.GetInt32()))
            return false;
        (int start, int end) = Times(role, config, id);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return now >= start && now < end;
    }

    /// <summary>解析固定timeType0的个人日历，不使用全服开服时间替代登录累计日。</summary>
    /// <param name="role">持有建角时间的角色。</param><param name="config">活动配置。</param>
    /// <param name="id">本模块活动编号。</param><returns>起止Unix秒。</returns>
    public static (int Start, int End) Times(RoleInfo role, GameConfig config, int id)
    {
        JsonElement rule = config.Entry("ActivityConfig", id);
        if (!IsSupported(id) || rule.GetProperty("timeType").GetInt32() != 0)
            throw new InvalidDataException("刷怪红包关联活动时间类型无效。");
        DateTimeOffset personal = role.PersonalOpenTime;
        DateTimeOffset origin = new(personal.Date, personal.Offset);
        return (ReadTime(origin, rule.GetProperty("startTime").GetString()!),
            ReadTime(origin, rule.GetProperty("endTime").GetString()!));
    }

    /// <summary>严格读取固定配置的日-时:分边界。</summary>
    /// <param name="origin">个人开服日零点。</param><param name="text">配置时间。</param>
    /// <returns>小端int协议可表示的Unix秒。</returns>
    private static int ReadTime(DateTimeOffset origin, string text)
    {
        string[] values = text.Split(['-', ':']);
        if (values.Length != 3 ||
            !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out int days) ||
            !int.TryParse(values[1], NumberStyles.None, CultureInfo.InvariantCulture, out int hours) ||
            !int.TryParse(values[2], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            days < 0 || hours is < 0 or > 23 || minutes is < 0 or > 59)
            throw new InvalidDataException("红包关联活动时间配置无效。");
        return checked((int)origin.AddDays(days).AddHours(hours).AddMinutes(minutes).ToUnixTimeSeconds());
    }

    /// <summary>仅归一当前业务日的日事实，不发奖、不抽随机数、不增加登录天数。</summary>
    /// <param name="role">候选或受角色锁保护的内存状态。</param><param name="config">固定配置。</param>
    public static void Refresh(RoleInfo role, GameConfig config)
    {
        RedPacketActivityStateInfo state = role.Game.RedPacketActivities;
        int day = ItemUseCountHelper.CurrentDay();
        if (state.Day == day) return;
        // 永久积分和待领奖结果保留；每日首领第一份与特权第二份领取位一并清空。
        state.Day = day;
        state.DrawDailyClaimed = false;
        state.BossDailyScore = 0;
        state.BossDailyClaimed.Clear();
        state.BossDailySecondClaimed.Clear();
    }

    /// <summary>仅在真人成功入游时按UTC+8个人日登记一次累计登录。</summary>
    /// <param name="role">将与成功入游事实一起保存的角色。</param><param name="config">固定配置。</param>
    public static void OnRealLogin(RoleInfo role, GameConfig config)
    {
        Refresh(role, config);
        RedPacketActivityStateInfo state = role.Game.RedPacketActivities;
        // 登录福利按建角日起算的个人UTC+8日历去重，不受晚开服或全服日期影响。
        int day = role.PersonalOpenDay;
        if (day <= state.LastRealLoginDay) return;
        state.LastRealLoginDay = day;
        state.LoginDays = Math.Min(999, state.LoginDays + 1);
    }

    /// <summary>由真人角色的一秒回调归一每日状态并推进在线时间，不伪造新的登录日。</summary>
    /// <param name="role">角色锁保护的状态。</param><param name="config">固定配置。</param>
    public static void AdvanceOnline(RoleInfo role, GameConfig config)
    {
        Refresh(role, config);
        if (IsOpen(role, config, 1908))
            role.Game.RedPacketActivities.OnlineSeconds =
                Math.Min(int.MaxValue - 1, role.Game.RedPacketActivities.OnlineSeconds) + 1;
    }

    /// <summary>消费已确认的真实击杀事件，积分与死亡结算共同保存，不因双爆重复触发。</summary>
    /// <param name="role">角色候选。</param><param name="config">固定首领目录。</param>
    /// <param name="gameEvent">已确认归属的死亡事件。</param>
    public static void OnEvent(RoleInfo role, GameConfig config, GameplayEvent gameEvent)
    {
        if (gameEvent.Kind != "monster-kill" || gameEvent.Count <= 0 ||
            !IsOpen(role, config, 88901)) return;
        Refresh(role, config);
        int score = RedPacketBossScoreHelper.Score(config, role.InstanceId, gameEvent.MapId, gameEvent.Id);
        if (score <= 0) return;
        int seconds = config.Table("ActivityType889Config").GetProperty("88901").GetProperty("1")
            .GetProperty("multScoreTime").GetInt32();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long multiplier = now < (long)Times(role, config, 88901).Start + seconds ? 2 : 1;
        // 限制乘法上界，异常大事件数量不能溢出成为负积分。
        long gain = Math.Min(gameEvent.Count, int.MaxValue) * score * multiplier;
        RedPacketActivityStateInfo state = role.Game.RedPacketActivities;
        state.BossTotalScore = (int)Math.Min(int.MaxValue, state.BossTotalScore + gain);
        state.BossDailyScore = (int)Math.Min(int.MaxValue, state.BossDailyScore + gain);
    }

    /// <summary>按真实类型写入S25/7正文；type5登录次数通过独立S25/5同步。</summary>
    /// <param name="role">权威角色。</param><param name="config">固定配置。</param>
    /// <param name="id">活动编号。</param><param name="writer">正文写入器。</param>
    /// <returns>固定客户端activityType。</returns>
    public static short WriteState(RoleInfo role, GameConfig config, int id, GameByteWriter writer)
    {
        RedPacketActivityStateInfo state = role.Game.RedPacketActivities;
        if (id is 1906 or 1908)
        {
            WriteLoginState(state, id, writer);
            return 5;
        }
        if (id == 1907)
        {
            writer.Int(state.DrawTurn);
            writer.Int(state.DrawCount);
            writer.Int(state.DrawRecord);
            writer.Int(state.Day == ItemUseCountHelper.CurrentDay() && state.DrawDailyClaimed ? 1 : 0);
            return 73;
        }
        if (id is not (88901 or 88902)) throw new InvalidDataException("关联活动编号无效。");
        JsonElement[] rows = Rows(config, "ActivityType889Config", id);
        writer.Int(rows.Length);
        foreach (JsonElement row in rows)
        {
            int index = row.GetProperty("index").GetInt32();
            writer.Int(index);
            writer.Int(Progress(role, id, row));
            bool canClaimSecond = id == 88901 && IsClaimed(role, id, row) &&
                PrivilegeHelper.SpecialAttributes(role, config).GetValueOrDefault(213) > 0 &&
                !IsSecondClaimed(role, row) && IsEligibleForSecond(role, row);
            writer.Int(canClaimSecond ? 1 : IsClaimed(role, id, row) ? 2 :
                IsEligible(role, id, row) ? 1 : 0);
        }
        return 889;
    }

    /// <summary>将永久领取序号转换为客户端一基分组的unsigned32位图。</summary>
    /// <param name="state">角色活动事实。</param><param name="id">1906或1908。</param>
    /// <param name="writer">S25/7或领奖正文写入器。</param>
    internal static void WriteLoginState(RedPacketActivityStateInfo state, int id, GameByteWriter writer)
    {
        HashSet<int> claimed = id == 1906 ? state.LoginClaimed : state.OnlineLoginClaimed;
        var groups = claimed.GroupBy(sequence => (sequence - 1) / 32 + 1).OrderBy(group => group.Key).ToArray();
        writer.Int(state.OnlineSeconds);
        writer.Int(groups.Length);
        foreach (var group in groups)
        {
            uint bits = 0;
            foreach (int sequence in group) bits |= 1U << ((sequence - 1) % 32);
            writer.Int(group.Key);
            writer.Int(unchecked((int)bits));
        }
    }

    /// <summary>按配置索引及实际登录日校验type5领取，末档每一天只保留一个永久领取位。</summary>
    /// <param name="role">独立候选。</param><param name="config">固定配置。</param>
    /// <param name="id">1906或1908。</param><param name="index">配置索引。</param>
    /// <param name="actualDay">真实登录日；在线档固定为零。</param>
    internal static void ClaimLogin(RoleInfo role, GameConfig config, int id, int index, int actualDay)
    {
        RequireOpen(role, config, id);
        if (id is not (1906 or 1908) || !config.Table("ActivityType5Config").GetProperty(
                id.ToString(CultureInfo.InvariantCulture)).TryGetProperty(
                    index.ToString(CultureInfo.InvariantCulture), out JsonElement row))
            throw new GameplayException("登录福利档位无效。");
        RedPacketActivityStateInfo state = role.Game.RedPacketActivities;
        int sequence;
        if (row.TryGetProperty("onlineTime", out JsonElement online))
        {
            if (actualDay != 0 || state.OnlineSeconds < online.GetInt32())
                throw new GameplayException("累计在线时间尚未达到该福利档。");
            sequence = index;
        }
        else
        {
            JsonElement days = row.GetProperty("day");
            if (actualDay < days[0].GetInt32() || actualDay > days[1].GetInt32() ||
                actualDay > state.LoginDays)
                throw new GameplayException("累计登录天数尚未达到该福利档。");
            // 每条配置奖励只允许领取一次；末档[51,999]不能按实际天数生成新领取位。
            sequence = index;
        }
        HashSet<int> claimed = id == 1906 ? state.LoginClaimed : state.OnlineLoginClaimed;
        if (claimed.Contains(sequence)) return;
        RewardInfo[] rewards = RewardHelper.Read(row.GetProperty("rewards"));
        RewardHelper.Apply(role, config, rewards);
        // 奖池只累计实际灵符奖励的1%，不从玩家奖励中另扣。
        MarkSixHelper.AddLoginContribution(role, config, rewards.Where(reward => reward.Type == 0 && reward.Id == 33)
            .Sum(reward => reward.Count));
        claimed.Add(sequence);
    }

    /// <summary>领取配置889目标，前置档、到访事实、日周期和奖励共同校验。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="id">88901或88902。</param><param name="index">配置条目。</param>
    internal static void ClaimTarget(RoleInfo role, GameConfig config, int id, int index)
    {
        RequireOpen(role, config, id);
        Refresh(role, config);
        if (id is not (88901 or 88902) || !config.Table("ActivityType889Config").GetProperty(
                id.ToString(CultureInfo.InvariantCulture)).TryGetProperty(
                    index.ToString(CultureInfo.InvariantCulture), out JsonElement row))
            throw new GameplayException("首领或大陆奖励档位无效。");
        if (IsClaimed(role, id, row))
        {
            // 特权213允许每日或累计首领档各领第二份；大陆达标仍严格一次。
            if (id != 88901 || PrivilegeHelper.SpecialAttributes(role, config).GetValueOrDefault(213) <= 0 ||
                IsSecondClaimed(role, row))
                return;
            if (!IsEligibleForSecond(role, row))
                throw new GameplayException("尚未达到首领馈赠第二份奖励条件。");
            RewardHelper.Apply(role, config, RewardHelper.Read(row.GetProperty("rewards")));
            (IsDaily(row) ? role.Game.RedPacketActivities.BossDailySecondClaimed :
                role.Game.RedPacketActivities.BossTotalSecondClaimed).Add(index);
            return;
        }
        if (!IsEligible(role, id, row) || row.TryGetProperty("preDis", out JsonElement previous) &&
            previous.EnumerateArray().Any(value => !role.Game.RedPacketActivities.BossTotalClaimed.Contains(value.GetInt32())))
            throw new GameplayException("目标尚未完成或前置奖励尚未领取。");
        RewardHelper.Apply(role, config, RewardHelper.Read(row.GetProperty("rewards")));
        RedPacketActivityStateInfo state = role.Game.RedPacketActivities;
        (id == 88902 ? state.MainlandClaimed : IsDaily(row) ? state.BossDailyClaimed : state.BossTotalClaimed).Add(index);
    }

    /// <summary>读取一项目标的当前值，大陆显示最高真实到访大陆但领取仍核对对应大陆。</summary>
    /// <param name="role">权威角色。</param><param name="id">活动编号。</param><param name="row">配置行。</param>
    /// <returns>客户端显示进度。</returns>
    private static int Progress(RoleInfo role, int id, JsonElement row) => id == 88902
        ? Math.Max(1, role.Game.Counters.GetValueOrDefault("mainland:land"))
        : IsDaily(row) ? role.Game.RedPacketActivities.Day == ItemUseCountHelper.CurrentDay()
            ? role.Game.RedPacketActivities.BossDailyScore : 0 : role.Game.RedPacketActivities.BossTotalScore;

    /// <summary>核对已保存的奖励领取事实，不因显示最高大陆而补造未访问大陆。</summary>
    /// <param name="role">角色。</param><param name="id">活动编号。</param><param name="row">配置行。</param>
    /// <returns>当前有效周期已领取时为真。</returns>
    private static bool IsClaimed(RoleInfo role, int id, JsonElement row)
    {
        RedPacketActivityStateInfo state = role.Game.RedPacketActivities;
        int index = row.GetProperty("index").GetInt32();
        return id == 88902 ? state.MainlandClaimed.Contains(index) : IsDaily(row)
            ? state.Day == ItemUseCountHelper.CurrentDay() && state.BossDailyClaimed.Contains(index)
            : state.BossTotalClaimed.Contains(index);
    }

    /// <summary>检查首领奖励的独立第二份领取凭据；其他活动不使用该位图。</summary>
    /// <param name="role">候选角色。</param><param name="row">目标配置。</param>
    /// <returns>当前档第二份已领取。</returns>
    private static bool IsSecondClaimed(RoleInfo role, JsonElement row)
    {
        RedPacketActivityStateInfo state = role.Game.RedPacketActivities;
        int index = row.GetProperty("index").GetInt32();
        return (IsDaily(row) ? state.BossDailySecondClaimed : state.BossTotalSecondClaimed).Contains(index);
    }

    /// <summary>第二份只复用已满足的积分门槛，不重新要求已完成的前置领取链。</summary>
    /// <param name="role">候选角色。</param><param name="row">已达成的首领馈赠配置。</param>
    /// <returns>当前日或累计积分仍达到目标。</returns>
    private static bool IsEligibleForSecond(RoleInfo role, JsonElement row) =>
        (IsDaily(row) ? role.Game.RedPacketActivities.BossDailyScore :
            role.Game.RedPacketActivities.BossTotalScore) >= row.GetProperty("score").GetInt32();

    /// <summary>核对配置积分或实际大陆进入事实。</summary>
    /// <param name="role">角色。</param><param name="id">活动编号。</param><param name="row">配置行。</param>
    /// <returns>已达成且未领取时为真。</returns>
    private static bool IsEligible(RoleInfo role, int id, JsonElement row)
    {
        if (IsClaimed(role, id, row)) return false;
        int index = row.GetProperty("index").GetInt32();
        return id == 88902
            ? index is >= 1 and <= 10 &&
                role.Game.Counters.GetValueOrDefault("mainland:entered:" + MainlandTargets[index - 1]) > 0
            : Progress(role, id, row) >= row.GetProperty("score").GetInt32();
    }

    /// <summary>判定配置是否明确属于每日重置档。</summary>
    /// <param name="row">目标配置。</param><returns>dayReset=1时为真。</returns>
    private static bool IsDaily(JsonElement row) =>
        row.TryGetProperty("dayReset", out JsonElement reset) && reset.GetInt32() == 1;

    /// <summary>取得固定配置行并按真实index排序。</summary>
    /// <param name="config">固定配置。</param><param name="table">配置表名。</param><param name="id">活动编号。</param>
    /// <returns>按配置索引排序的完整行。</returns>
    internal static JsonElement[] Rows(GameConfig config, string table, int id) =>
        config.Table(table).GetProperty(id.ToString(CultureInfo.InvariantCulture)).EnumerateObject()
            .Select(property => property.Value).OrderBy(row => row.GetProperty("index").GetInt32()).ToArray();

    /// <summary>拒绝未开放活动的业务操作。</summary>
    /// <param name="role">角色。</param><param name="config">固定配置。</param><param name="id">活动编号。</param>
    internal static void RequireOpen(RoleInfo role, GameConfig config, int id)
    {
        if (!IsOpen(role, config, id))
            throw new GameplayException("该红包关联活动尚未开放或已经结束。");
    }
}
