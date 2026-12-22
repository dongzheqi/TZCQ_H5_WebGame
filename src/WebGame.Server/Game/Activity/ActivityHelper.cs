using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>按固定配置维护开服目标、首领悬赏、兑换与七日登录。</summary>
internal static class ActivityHelper
{
    /// <summary>本批有完整配置及协议适配的活动编号。</summary>
    public static readonly int[] SupportedIds = [18, 42, 43, 46, 47, 48, 50, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 1221, 1311, 1312, 1313,
        173, 176, 177, 178, 179, 180, 181, 204, 376, 377, 378, 578, 839, 840, 888, 1906, 1907, 1908, 88901, 88902];

    /// <summary>创建不与其他活动冲突的条目键。</summary>
    /// <param name="id">活动编号。</param><param name="index">配置条目号。</param><returns>稳定复合键。</returns>
    public static string Key(int id, int index) => $"{id}:{index}";

    /// <summary>依据角色事实刷新等级、普通转生、鸿蒙剑气及已领取子目标总数。</summary>
    /// <param name="role">候选角色及个人开服日历。</param><param name="config">固定配置。</param>
    public static void Refresh(RoleInfo role, GameConfig config)
    {
        ActivityStateInfo state = role.Game.Activities;
        if (IsOpen(role, config, 73))
        {
            state.SevenDayOpened = true;
            int threshold = config.Entry("ActivityType62_2Config", 73)
                .GetProperty("recharge").GetInt32();
            // UI明确以dayRmb+dayRmbCard检查今天真充，普通充值卡的dayRmbItem不能替代。
            // 达标后保存已解锁事实，避免跨日日累计归零又撤回此前获得的提前领取资格。
            if (threshold > 0 && RechargeHelper.DayRealAmount(role) >= threshold)
                state.SevenDayUnlocked = true;
        }
        foreach (int id in new[] { 63, 64, 1221 })
            foreach (JsonProperty entry in config.Entry("ActivityType7Config", id)
                .EnumerateObject())
            {
                int index = entry.Value.GetProperty("index").GetInt32();
                int target = entry.Value.GetProperty("target").GetInt32();
                // type8按客户端展示等级；param2001明确对应普通2/1分支，不合并额外转生。
                int value = id switch
                {
                    63 => ExpHelper.DisplayLevel(role),
                    64 => role.Game.RebirthLevel,
                    _ => LevelGrowthHelper.Level(role, 133, 1)
                };
                state.Progress[Key(id, index)] = Math.Min(target, Math.Max(0, value));
            }
        foreach (JsonProperty entry in config.Entry("ActivityType7Config", 62).EnumerateObject())
        {
            JsonElement rule = entry.Value;
            int index = rule.GetProperty("index").GetInt32();
            int source = rule.GetProperty("belongActId").GetInt32();
            int count = 0;
            // 总目标采用来源档位的领取事实，鸿蒙剑气与其他成长档位采用同一口径。
            if (source == 66)
                count = config.Entry("ActivityType58Config", 66).EnumerateObject().Count(item =>
                    state.Claimed.Contains(Key(66, item.Value.GetProperty("index").GetInt32())));
            else if (source is 63 or 64 or 65 or 1221)
                count = config.Entry("ActivityType7Config", source).EnumerateObject()
                    .Count(item => state.Claimed.Contains(Key(source, item.Value.GetProperty("index").GetInt32())));
            state.Progress[Key(62, index)] = count;
        }
    }

    /// <summary>累计配置白名单内的真实击杀，首领悬赏另外核对实际副本类型。</summary>
    /// <param name="role">正在修改的角色。</param><param name="config">固定配置。</param>
    /// <param name="gameEvent">已经发生的权威玩法事件。</param>
    public static void OnEvent(RoleInfo role, GameConfig config, GameplayEvent gameEvent)
    {
        if (gameEvent.Kind != "monster-kill" || gameEvent.Count <= 0)
            return;
        if (IsOpen(role, config, 65))
        {
            foreach (JsonProperty entry in config.Entry("ActivityType7Config", 65).EnumerateObject())
            {
                JsonElement rule = entry.Value;
                if (!rule.GetProperty("param").EnumerateArray().Any(item => item.GetInt32() == gameEvent.Id))
                    continue;
                string key = Key(65, rule.GetProperty("index").GetInt32());
                long previous = role.Game.Activities.Progress.GetValueOrDefault(key);
                int target = rule.GetProperty("target").GetInt32();
                role.Game.Activities.Progress[key] =
                    (int)Math.Min(target, previous + Math.Min(gameEvent.Count, int.MaxValue));
            }
        }
        OpenServerBenefitsHelper.OnKill(role, config, gameEvent);
    }

    /// <summary>本角色在线秒推进，不补算离线时间，已开放天档同时累计。</summary>
    /// <param name="role">持账号门的候选角色。</param><param name="config">固定配置。</param>
    public static void AdvanceOnline(RoleInfo role, GameConfig config)
    {
        Refresh(role, config);
        if (IsOpen(role, config, 66))
            role.Game.Activities.OnlineSeconds = Math.Min(int.MaxValue - 1,
                role.Game.Activities.OnlineSeconds) + 1;
        if (!IsOpen(role, config, 73) || role.Game.Activities.SevenDayFinalClaimed)
            return;
        int limit = config.Table("ActivityType62_2Config").GetProperty("73").GetProperty("onlineTime").GetInt32();
        int opened = Math.Min(7, role.PersonalOpenDay);
        for (int index = 0; index < opened; index++)
            role.Game.Activities.SevenDayOnline[index] =
                Math.Min(limit - 1, role.Game.Activities.SevenDayOnline[index]) + 1;
    }

    /// <summary>检查活动系统开启事实、固定时间窗和第八天补领例外。</summary>
    /// <param name="role">角色。</param><param name="config">固定配置。</param>
    /// <param name="id">活动编号。</param><returns>当前允许读取或操作。</returns>
    public static bool IsOpen(RoleInfo role, GameConfig config, int id)
    {
        if (RedPacketActivityHelper.IsSupported(id))
            return RedPacketActivityHelper.IsOpen(role, config, id);
        if (id == 18) return MaterialGiftPurchaseHelper.IsOpen(role, config);
        if (id == 578) return FlyingSwordCommerceHelper.InvestmentOpen(role, config);
        if (id == 888 && role.PersonalOpenDay < 1) return false;
        if (FirstAchievementHelper.Ids.Contains(id))
            return FirstAchievementHelper.IsOpen(role, config, id);
        // 每日福利持有独立时间窗，不进入首批开服目标的timeType0分支。
        if (StrongerActivityHelper.Ids.Contains(id)) return StrongerActivityHelper.IsOpen(role, config, id);
        if (!SupportedIds.Contains(id) || role.PersonalOpenDay < 1)
            return false;
        JsonElement entry = config.Entry("ActivityConfig", id);
        if (entry.TryGetProperty("openLevel", out JsonElement system) &&
            !role.Game.OpenSystems.Contains(system.GetInt32()))
            return false;
        (int start, int end) = Times(role, config, id);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return now >= start && (now < end ||
            id == 73 && role.Game.Activities.SevenDayOpened && !role.Game.Activities.SevenDayFinalClaimed);
    }

    /// <summary>解析本批timeType0的个人开服日时分，角色建角日零点为起点，重登不重置。</summary>
    /// <param name="role">已保存建角时间的角色。</param>
    /// <param name="config">固定活动配置。</param><param name="id">活动号。</param>
    /// <returns>本角色活动起止Unix秒。</returns>
    public static (int Start, int End) Times(RoleInfo role, GameConfig config, int id)
    {
        if (RedPacketActivityHelper.IsSupported(id))
            return RedPacketActivityHelper.Times(role, config, id);
        // 功能活动18没有ActivityConfig时间行，随系统602开放并持续展示。
        if (id == 18) return (checked((int)role.PersonalOpenTime.ToUnixTimeSeconds()), int.MaxValue);
        if (id == 578) return FlyingSwordCommerceHelper.InvestmentTimes(role);
        if (id == 888)
        {
            DateTimeOffset origin888 = new(role.PersonalOpenTime.Date, role.PersonalOpenTime.Offset);
            JsonElement entry888 = config.Entry("ActivityConfig", 888);
            return (ReadTime(origin888, entry888.GetProperty("startTime").GetString()!),
                ReadTime(origin888, entry888.GetProperty("endTime").GetString()!));
        }
        if (StrongerActivityHelper.Ids.Contains(id)) return StrongerActivityHelper.Times();
        JsonElement entry = config.Entry("ActivityConfig", id);
        if (entry.GetProperty("timeType").GetInt32() != 0)
            throw new InvalidDataException("首批活动存在未适配的时间类型。");
        // 活动天档仍沿用客户端零点语义，晚加入角色拥有自己的完整活动日程。
        DateTimeOffset personalTime = role.PersonalOpenTime;
        DateTimeOffset origin = new(personalTime.Date, personalTime.Offset);
        return (ReadTime(origin, entry.GetProperty("startTime").GetString()!),
            ReadTime(origin, entry.GetProperty("endTime").GetString()!));
    }

    /// <summary>严格解析已确认的日-时:分字符串。</summary>
    /// <param name="origin">固定开服日零点。</param><param name="text">配置时间。</param>
    /// <returns>可编码的Unix秒。</returns>
    private static int ReadTime(DateTimeOffset origin, string text)
    {
        string[] values = text.Split(['-', ':']);
        if (values.Length != 3 || !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
            !int.TryParse(values[1], NumberStyles.None, CultureInfo.InvariantCulture, out int hour) ||
            !int.TryParse(values[2], NumberStyles.None, CultureInfo.InvariantCulture, out int minute) ||
            day < 0 || hour is < 0 or > 23 || minute is < 0 or > 59)
            throw new InvalidDataException("活动起止时间格式无效。");
        return checked((int)origin.AddDays(day).AddHours(hour).AddMinutes(minute).ToUnixTimeSeconds());
    }

    /// <summary>领取开服目标，普通分支和次数已由协议入口严格验证。</summary>
    /// <param name="role">独立候选角色。</param><param name="config">固定配置。</param>
    /// <param name="id">62至65或1221活动号。</param><param name="index">真实配置条目。</param>
    public static void ClaimTarget(RoleInfo role, GameConfig config, int id, int index)
    {
        RequireOpen(role, config, id);
        if (id is not (62 or 63 or 64 or 65 or 1221) ||
            !config.Entry("ActivityType7Config", id).TryGetProperty(index.ToString(), out JsonElement rule))
            throw new GameplayException("开服目标不存在。");
        Refresh(role, config);
        string key = Key(id, index);
        if (role.Game.Activities.Claimed.Contains(key) ||
            role.Game.Activities.Progress.GetValueOrDefault(key) < rule.GetProperty("target").GetInt32())
            throw new GameplayException("目标尚未达成或奖励已经领取。");
        RewardHelper.Apply(role, config, RewardHelper.Read(rule.GetProperty("reward")));
        role.Game.Activities.Claimed.Add(key);
        Refresh(role, config);
    }

    /// <summary>领取累计在线目标，累计值不因领取或跨日清零。</summary>
    /// <param name="role">独立候选角色。</param><param name="config">固定配置。</param>
    /// <param name="index">在线目标条目号。</param>
    public static void ClaimOnline(RoleInfo role, GameConfig config, int index)
    {
        RequireOpen(role, config, 66);
        if (!config.Table("ActivityType58Config").GetProperty("66").TryGetProperty(index.ToString(), out JsonElement rule))
            throw new GameplayException("在线目标不存在。");
        string key = Key(66, index);
        if (role.Game.Activities.Claimed.Contains(key) ||
            role.Game.Activities.OnlineSeconds < rule.GetProperty("onlineTime").GetInt32())
            throw new GameplayException("在线时间不足或奖励已经领取。");
        RewardHelper.Apply(role, config, RewardHelper.Read(rule.GetProperty("rewards")));
        role.Game.Activities.Claimed.Add(key);
        Refresh(role, config);
    }

    /// <summary>领取开放日档的固定奖励并保存一次抽取数字，允许同日补领多个已开放档。</summary>
    /// <param name="role">独立候选角色。</param><param name="config">固定配置。</param>
    /// <param name="day">一至七的天档。</param>
    public static void ClaimSevenDay(RoleInfo role, GameConfig config, int day)
    {
        RequireOpen(role, config, 73);
        Refresh(role, config);
        ActivityStateInfo state = role.Game.Activities;
        int online = config.Table("ActivityType62_2Config").GetProperty("73").GetProperty("onlineTime").GetInt32();
        if (day is < 1 or > 7 || state.SevenDayDigits[day - 1] != -1 ||
            !state.SevenDayUnlocked && (day > role.PersonalOpenDay || state.SevenDayOnline[day - 1] < online))
            throw new GameplayException("该天档尚未满足领取条件或已经领取。");
        RewardHelper.Apply(role, config, RewardHelper.Read(config.Table("ActivityType62_1Config")
            .GetProperty("73").GetProperty(day.ToString()).GetProperty("reward")));
        // 本地规则已获授权：0..9等概率，仅生成一次并与每日奖励一起持久化。
        state.SevenDayDigits[day - 1] = RandomNumberGenerator.GetInt32(10);
        state.SevenDayOpened = true;
    }

    /// <summary>角色个人第八天起按客户端day7至day1的显示位序组成灵符，传奇只翻倍最终奖。</summary>
    /// <param name="role">独立候选角色。</param><param name="config">固定配置。</param>
    public static void ClaimSevenDayFinal(RoleInfo role, GameConfig config)
    {
        RequireOpen(role, config, 73);
        ActivityStateInfo state = role.Game.Activities;
        if (role.PersonalOpenDay < 8 || state.SevenDayFinalClaimed || state.SevenDayDigits.Any(value => value < 0))
            throw new GameplayException("请于第八天起领取已集齐的七日登录大奖。");
        long amount = 0;
        // OSATarget62Panel将天档reverse后横向展示：day1为个位，day7为百万位。
        foreach (int digit in state.SevenDayDigits.Reverse())
            amount = checked(amount * 10 + digit);
        if (SponsorHelper.IsActive(role, 5))
            amount = checked(amount * 2);
        // 七个零的合法结果为零，不将预览sevenDayReward重复发放。
        if (amount > 0)
            RewardHelper.Apply(role, config, [new RewardInfo(0, 2, amount)]);
        state.SevenDayFinalClaimed = true;
    }

    /// <summary>统一拒绝未知、未开或已经关闭的活动操作。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="id">活动编号。</param>
    private static void RequireOpen(RoleInfo role, GameConfig config, int id)
    {
        if (!IsOpen(role, config, id))
            throw new GameplayException("该活动尚未开放或已经结束。");
    }
}
