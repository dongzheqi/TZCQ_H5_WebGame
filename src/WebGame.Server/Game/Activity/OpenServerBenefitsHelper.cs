using System.Text.Json;

namespace WebGame.Server;

/// <summary>首领悬赏与灵符兑换仅修改独立角色候选，不直接保存或发送通知。</summary>
internal static class OpenServerBenefitsHelper
{
    /// <summary>读取按客户端条目号排列的全部悬赏档位。</summary>
    /// <param name="config">固定客户端配置。</param><returns>完整有序档位快照。</returns>
    public static JsonElement[] BountyRules(GameConfig config) =>
        config.Table("ActivityType59Config").GetProperty("67").EnumerateObject()
            .Select(entry => entry.Value).OrderBy(rule => rule.GetProperty("index").GetInt32()).ToArray();

    /// <summary>真实击杀按怪物和副本类型双白名单推进，达到档位上限后不再累计。</summary>
    /// <param name="role">独立角色候选。</param><param name="config">固定配置。</param>
    /// <param name="gameEvent">包含实际死亡副本类型的事件；未知类型不计入。</param>
    public static void OnKill(RoleInfo role, GameConfig config, GameplayEvent gameEvent)
    {
        if (gameEvent.Kind != "monster-kill" || gameEvent.Count <= 0 ||
            gameEvent.InstanceType < 0 || !ActivityHelper.IsOpen(role, config, 67))
            return;
        foreach (JsonElement rule in BountyRules(config))
        {
            if (!rule.GetProperty("bossId").EnumerateArray().Any(value => value.GetInt32() == gameEvent.Id) ||
                !rule.GetProperty("fbType").EnumerateArray().Any(value => value.GetInt32() == gameEvent.InstanceType))
                continue;
            string key = ActivityHelper.Key(67, rule.GetProperty("index").GetInt32());
            long previous = role.Game.Activities.Progress.GetValueOrDefault(key);
            role.Game.Activities.Progress[key] = (int)Math.Min(rule.GetProperty("count").GetInt32(),
                previous + Math.Min(gameEvent.Count, int.MaxValue));
        }
    }

    /// <summary>领取单项悬赏或全部单项领取后的总奖，两组总奖一次提交。</summary>
    /// <param name="role">独立角色候选。</param><param name="config">固定配置。</param>
    /// <param name="index">零表示总奖，其他值必须为真实档位。</param>
    public static void ClaimBounty(RoleInfo role, GameConfig config, int index)
    {
        if (!ActivityHelper.IsOpen(role, config, 67))
            throw new GameplayException("首领悬赏尚未开放或已经结束。");
        ActivityStateInfo state = role.Game.Activities;
        string key = ActivityHelper.Key(67, index);
        if (index < 0 || state.Claimed.Contains(key))
            throw new GameplayException("悬赏档位无效或已经领取。");
        JsonElement[] rules = BountyRules(config);
        if (index == 0)
        {
            if (!rules.All(rule => state.Claimed.Contains(
                    ActivityHelper.Key(67, rule.GetProperty("index").GetInt32()))))
                throw new GameplayException("请先领取全部悬赏档位奖励。");
            // UI分别展示足迹和额外奖励，二者属于同一份总奖，不能只发预览中的一组。
            JsonElement total = config.Table("ActivityType59_1Config").GetProperty("67");
            RewardHelper.Apply(role, config, RewardHelper.Read(total.GetProperty("reward"))
                .Concat(RewardHelper.Read(total.GetProperty("reward2"))));
        }
        else
        {
            JsonElement rule = rules.FirstOrDefault(value => value.GetProperty("index").GetInt32() == index);
            if (rule.ValueKind != JsonValueKind.Object ||
                state.Progress.GetValueOrDefault(key) < rule.GetProperty("count").GetInt32())
                throw new GameplayException("悬赏目标不存在或尚未完成。");
            RewardHelper.Apply(role, config, RewardHelper.Read(rule.GetProperty("reward")));
        }
        state.Claimed.Add(key);
    }

    /// <summary>编码客户端type59完整状态，未完成档位也必须包含在正文中。</summary>
    /// <param name="role">已提交角色。</param><param name="config">固定配置。</param>
    /// <param name="writer">活动正文编码器。</param>
    public static void WriteBounty(RoleInfo role, GameConfig config, GameByteWriter writer)
    {
        JsonElement[] rules = BountyRules(config);
        writer.Int(rules.Length);
        foreach (JsonElement rule in rules)
        {
            int index = rule.GetProperty("index").GetInt32();
            string key = ActivityHelper.Key(67, index);
            writer.Int(index);
            writer.Int(Math.Min(rule.GetProperty("count").GetInt32(),
                role.Game.Activities.Progress.GetValueOrDefault(key)));
            writer.Int(role.Game.Activities.Claimed.Contains(key) ? 1 : 0);
        }
        writer.Int(role.Game.Activities.Claimed.Contains(ActivityHelper.Key(67, 0)) ? 1 : 0);
    }

    /// <summary>按配置回收主背包未穿戴装备，整套校验完成后才扣物发奖。</summary>
    /// <param name="role">独立角色候选。</param><param name="config">固定配置。</param>
    /// <param name="id">68至72活动编号。</param><param name="index">套装配置号。</param>
    /// <param name="itemId">零表示整套，非零表示配置允许的单件。</param>
    public static void Exchange(RoleInfo role, GameConfig config, int id, int index, int itemId)
    {
        if (id is < 68 or > 72 || !ActivityHelper.IsOpen(role, config, id))
            throw new GameplayException("灵符兑换尚未开放或已经结束。");
        if (!config.Entry("ActivityType60Config", id)
                .TryGetProperty(index.ToString(), out JsonElement items) ||
            !config.Entry("ActivityType60_1Config", id)
                .TryGetProperty(index.ToString(), out JsonElement suit))
            throw new GameplayException("兑换套装不存在。");
        int[] needed;
        JsonElement reward;
        if (itemId == 0)
        {
            needed = items.EnumerateObject().Select(entry => entry.Value.GetProperty("itemId").GetInt32()).ToArray();
            reward = suit.GetProperty("reward");
        }
        else
        {
            if (!suit.TryGetProperty("showAuto", out JsonElement showAuto) || showAuto.GetInt32() != 1 ||
                !items.TryGetProperty(itemId.ToString(), out JsonElement item) ||
                !item.TryGetProperty("reward", out reward))
                throw new GameplayException("该档位不支持单件兑换。");
            needed = [itemId];
        }
        if (needed.Length == 0 || needed.Distinct().Count() != needed.Length)
            throw new InvalidDataException("兑换装备清单为空或存在重复项。");

        // 固定选择真实UID，不调用同时消费乾坤袋的RemoveById。
        ItemInfo[] selected = needed.Select(required => role.Game.Items
                .Where(item => item.ItemId == required && item.BagType == 1 && item.EquipSlot < 0 && item.Count > 0)
                .OrderBy(item => item.Index).ThenBy(item => item.Uid).FirstOrDefault()
                ?? throw new GameplayException("主背包装备数量不足。")).ToArray();
        foreach (ItemInfo item in selected)
            BagHelper.Remove(role, item.Uid, 1);
        RewardHelper.Apply(role, config, RewardHelper.Read(reward));
    }
}
