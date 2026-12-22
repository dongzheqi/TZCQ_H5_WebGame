using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>刀荡乾坤十把名刀的永久激活、常驻贡献和实际杀怪收益。</summary>
internal static class BladeHelper
{
    internal const string ActivePrefix = "blade:active:";
    internal const string DayKey = "blade:day";
    private const string YuanbaoKey = "blade:daily-yuanbao";
    private const string TalismanKey = "blade:daily-talisman";

    /// <summary>读取一个准确名刀的永久激活事实，未激活时不根据物品持有量推导。</summary>
    /// <param name="role">角色事实。</param><param name="id">名刀配置编号。</param>
    /// <returns>已成功保存激活时为真。</returns>
    internal static bool IsActive(RoleInfo role, int id) =>
        role.Game.Counters.GetValueOrDefault(ActivePrefix + id.ToString(CultureInfo.InvariantCulture)) == 1;

    /// <summary>读取按编号稳定排序的完整激活列表，登录及操作结果使用同一事实。</summary>
    /// <param name="role">角色事实。</param><param name="config">固定名刀目录。</param>
    /// <returns>配置内已经激活的名刀编号。</returns>
    internal static int[] ActiveIds(RoleInfo role, GameConfig config) =>
        config.Table("DaoDangQianKunConfig").EnumerateObject()
            .Select(row => int.Parse(row.Name, CultureInfo.InvariantCulture))
            .Where(id => IsActive(role, id)).Order().ToArray();

    /// <summary>在候选内验证激活方式、支付材料或免费资格，再记录永久激活。</summary>
    /// <param name="role">独立角色候选。</param><param name="config">固定名刀和物品配置。</param>
    /// <param name="id">准确名刀编号。</param><param name="way">一为材料激活，二为官职或充值免费激活。</param>
    internal static void Activate(RoleInfo role, GameConfig config, int id, int way)
    {
        JsonElement row = Entry(config, id);
        if (way is not (1 or 2))
            throw new GameplayException("名刀激活方式无效。");
        if (!role.Game.OpenSystems.Contains(645))
            throw new GameplayException("刀荡乾坤尚未开放。");
        // 重发已激活名刀只恢复面板，不再次扣物或要求已经消费过的材料。
        if (IsActive(role, id))
            return;
        if (way == 1)
            RewardHelper.Consume(role, config, RewardHelper.Read(row.GetProperty("cost")));
        else
        {
            int office = CombatEffectHelper.Number(row, "enIndex");
            long recharge = row.TryGetProperty("recharge", out JsonElement amount) ? amount.GetInt64() : 0;
            // 此页明确包含普通充值卡；不能复用只计游戏真充的官职资格口径。
            long total = checked(role.Game.Recharge.TotalCardAmount + role.Game.Recharge.TotalItemAmount);
            if (office > 0 && !OfficeHelper.IsActive(role, office) || recharge > total)
                throw new GameplayException("尚未满足该名刀的免费激活条件。");
        }
        role.Game.Counters[ActivePrefix + id.ToString(CultureInfo.InvariantCulture)] = 1;
    }

    /// <summary>累加全部已激活名刀的普通属性，特殊编号不混入战斗面板。</summary>
    /// <param name="role">已激活事实及职业。</param><param name="config">固定名刀目录。</param>
    /// <returns>各条未提前合并的普通属性来源。</returns>
    internal static IEnumerable<KeyValuePair<int, double>> Attributes(RoleInfo role, GameConfig config)
    {
        foreach (int id in ActiveIds(role, config))
        {
            JsonElement attributes = Entry(config, id).GetProperty("attrs");
            // 0为全职业公共属性，职业分支若存在则只追加本职业一次。
            foreach (string branch in new[] { "0", role.Job.ToString(CultureInfo.InvariantCulture) }.Distinct())
            {
                if (!attributes.TryGetProperty(branch, out JsonElement rows) || rows.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (JsonElement attribute in rows.EnumerateArray())
                    if (CombatEffectHelper.Number(attribute, "category") != 2)
                        yield return new(attribute.GetProperty("type").GetInt32(),
                            attribute.GetProperty("value").GetDouble());
            }
        }
    }

    /// <summary>累加各把名刀的杀怪收益和每日上限，保留特殊属性独立命名空间。</summary>
    /// <param name="role">永久名刀事实。</param><param name="config">固定目录。</param>
    /// <returns>特殊属性16至19及其累计原值。</returns>
    internal static Dictionary<int, int> SpecialAttributes(RoleInfo role, GameConfig config)
    {
        Dictionary<int, int> result = [];
        foreach (int id in ActiveIds(role, config))
            foreach (JsonElement attribute in Entry(config, id).GetProperty("specAttr").EnumerateArray())
            {
                int type = attribute.GetProperty("type").GetInt32();
                int value = attribute.GetProperty("value").GetInt32();
                if (type is < 16 or > 19 || value < 0)
                    throw new InvalidDataException("名刀特殊属性超出已确认范围。");
                result[type] = checked(result.GetValueOrDefault(type) + value);
            }
        return result;
    }

    /// <summary>在真实有效怪物死亡的同一候选内累计日收益，调用方负责死亡资格和幂等领取键。</summary>
    /// <param name="role">已经绑定死亡领取键的独立候选。</param><param name="config">名刀与货币配置。</param>
    /// <param name="offline">机器人收益进入离线待领区，真人收益即时到账。</param>
    internal static void ApplyKill(RoleInfo role, GameConfig config, bool offline)
    {
        Dictionary<int, int> attributes = SpecialAttributes(role, config);
        if (attributes.Count == 0)
            return;
        int day = Today();
        // 跨日只在候选中清零，随后奖励、日期和两个累计一起保存；查询不修改旧日存档。
        if (role.Game.Counters.GetValueOrDefault(DayKey) != day)
        {
            role.Game.Counters[DayKey] = day;
            role.Game.Counters[YuanbaoKey] = 0;
            role.Game.Counters[TalismanKey] = 0;
        }
        List<RewardInfo> rewards = [];
        foreach ((int type, int currency, string key) in new[]
                 { (16, 1, YuanbaoKey), (18, 33, TalismanKey) })
        {
            int prior = role.Game.Counters.GetValueOrDefault(key);
            int maximum = attributes.GetValueOrDefault(type + 1);
            int gain = Math.Min(attributes.GetValueOrDefault(type), Math.Max(0, maximum - prior));
            if (gain <= 0)
                continue;
            role.Game.Counters[key] = checked(prior + gain);
            rewards.Add(new RewardInfo(0, currency, gain));
        }
        // 不从主包转换离线收益，也不在日收益上叠加普通爆率或回收倍率。
        if (offline) OfflineHangupHelper.ApplyRewards(role, config, rewards);
        else RewardHelper.Apply(role, config, rewards);
    }

    /// <summary>读取给定业务日已经结算的累计，过日的旧账不作为今日已得收益。</summary>
    /// <param name="role">已提交事实。</param><param name="type">特殊属性16或18。</param>
    /// <param name="day">本服YYYYMMDD业务日。</param><returns>该日累计收益。</returns>
    internal static int DailyTotal(RoleInfo role, int type, int day)
    {
        string key = type switch
        {
            16 => YuanbaoKey,
            18 => TalismanKey,
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        return role.Game.Counters.GetValueOrDefault(DayKey) == day
            ? role.Game.Counters.GetValueOrDefault(key) : 0;
    }

    /// <summary>构造与游戏其他日收益一致的UTC+8自然日编号，不依赖主机本地时区。</summary>
    /// <returns>YYYYMMDD业务日。</returns>
    internal static int Today()
    {
        DateTime date = DateTime.UtcNow.AddHours(8);
        return date.Year * 10000 + date.Month * 100 + date.Day;
    }

    /// <summary>拒绝未知名刀、非法激活值或超过配置上限的累计，防止错误事实进入缓存。</summary>
    /// <param name="role">待发布或刚加载角色。</param><param name="config">固定目录。</param>
    internal static void Validate(RoleInfo role, GameConfig config)
    {
        foreach (var pair in role.Game.Counters.Where(pair =>
                     pair.Key.StartsWith(ActivePrefix, StringComparison.Ordinal)))
            if (pair.Value != 1 || !int.TryParse(pair.Key.AsSpan(ActivePrefix.Length), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int id) ||
                id is < 1 or > 10 || pair.Key != ActivePrefix + id.ToString(CultureInfo.InvariantCulture) ||
                !config.TryEntry("DaoDangQianKunConfig", id, out _))
                throw new InvalidDataException("名刀激活存档无效。");
        int day = role.Game.Counters.GetValueOrDefault(DayKey);
        if (day != 0 && (!DateTime.TryParseExact(day.ToString(CultureInfo.InvariantCulture), "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _) || day > Today()))
            throw new InvalidDataException("名刀日收益日期无效。");
        Dictionary<int, int> attributes = SpecialAttributes(role, config);
        foreach ((string key, int cap) in new[] { (YuanbaoKey, 17), (TalismanKey, 19) })
        {
            int amount = role.Game.Counters.GetValueOrDefault(key);
            if (amount < 0 || amount > attributes.GetValueOrDefault(cap) || amount > 0 && day == 0)
                throw new InvalidDataException("名刀日收益累计无效。");
        }
    }

    /// <summary>读取准确名刀配置，客户端不能用展示模型号或物品编号替代名刀编号。</summary>
    /// <param name="config">固定目录。</param><param name="id">名刀编号1至10。</param>
    /// <returns>对应的固定配置项。</returns>
    private static JsonElement Entry(GameConfig config, int id)
    {
        if (id is < 1 or > 10 ||
            !config.TryEntry("DaoDangQianKunConfig", id, out JsonElement row))
            throw new GameplayException("名刀配置不存在。");
        return row;
    }
}
