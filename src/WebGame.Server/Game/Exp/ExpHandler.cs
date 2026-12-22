using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>经验通知、685在线泡点和0/76配置等级丹。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>绑定客户端真实等级丹请求类型，保留不接受未知字段的原有约束。</summary>
    private void RegisterExpHandlers() => RegisterProtobuf(0, 76, Protocol.c2sUseUpDan.Parser,
        UseLevelDanAsync, rejectUnknownFields: true);

    /// <summary>处理模块480702等级丹请求；成本、等级和使用次数在同一事务内提交。</summary>
    /// <param name="session">持有账号门的在线会话。</param><param name="request">已通过必填检查的等级丹消息。</param>
    /// <returns>升级提交与次数同步完成的任务。</returns>
    private async Task UseLevelDanAsync(ClientSession session, Protocol.c2sUseUpDan request)
    {
        int gained = 0;
        RoleInfo committed = await CommitGameplayAsync(session, role =>
            gained = UseLevelDan(role, request.ItemId, request.UpIndex, request.BranchUpIndex));
        await SendAsync(session, 0, 76, PacketHelper.Result(gained));
        await SendLevelDanStateAsync(session, committed);
    }

    /// <summary>按真实等级区间、分支、次数和比例成本执行一次等级丹升级。</summary>
    /// <param name="role">独立候选角色。</param><param name="itemId">ItemExpConfig编号。</param>
    /// <param name="index">配置index1。</param><param name="branch">配置index2。</param>
    /// <returns>本次实际升级数，达到区间上限时小于标称升级数。</returns>
    private int UseLevelDan(RoleInfo role, int itemId, int index, int branch)
    {
        string key = itemId.ToString(CultureInfo.InvariantCulture);
        if (!config.Table("ItemExpConfig").TryGetProperty(key, out JsonElement entry) ||
            !config.Table("ItemExpCostConfig").TryGetProperty(key, out JsonElement choices) ||
            !choices.TryGetProperty(index.ToString(CultureInfo.InvariantCulture), out JsonElement branches) ||
            !branches.TryGetProperty(branch.ToString(CultureInfo.InvariantCulture), out JsonElement choice))
            throw new GameplayException("等级丹升级选项不存在。");
        JsonElement interval = entry.GetProperty("lvLimit");
        if (role.Level < interval[0].GetInt32() || role.Level > interval[1].GetInt32())
            throw new GameplayException("当前等级不在该等级丹使用区间。");
        BagHelper.CheckPropertyLimits(role, BagHelper.ItemConfig(config, itemId), config);
        BagHelper.CheckPropertyLimits(role, entry, config);
        if (choice.TryGetProperty("lvLimit", out JsonElement limit) && role.Level >= limit.GetInt32())
            throw new GameplayException("当前等级已达该升级选项上限。");
        string counter = LevelDanCounter(itemId, index, branch);
        int used = role.Game.Counters.GetValueOrDefault(counter);
        if (choice.TryGetProperty("count", out JsonElement count) &&
            count.GetInt32() > 0 && used >= count.GetInt32())
            throw new GameplayException("该等级丹选项的使用次数已达上限。");
        if (used == int.MaxValue)
            throw new GameplayException("等级丹使用次数超出保存范围。");
        int planned = choice.GetProperty("lv").GetInt32();
        int gained = Math.Min(planned, entry.GetProperty("MaxLv").GetInt32() - role.Level);
        if (planned <= 0 || gained <= 0)
            throw new GameplayException("等级已经达到上限。");
        RewardInfo[] costs = RewardHelper.Read(choice.GetProperty("cost")).Select(cost =>
        {
            // 模块480702 checkConSumeEnough：最后一段按实际升级比例向上取整每项成本。
            long numerator = checked(cost.Count * gained);
            return cost with { Count = checked((numerator + planned - 1) / planned) };
        }).ToArray();
        RewardHelper.Consume(role, config, costs);
        ExpHelper.SetLevel(role, config, checked(role.Level + gained));
        role.Game.Counters[counter] = used + 1;
        foreach (RewardInfo cost in costs.Where(cost => cost.Type == 1))
            GameplayEventHelper.OnEvent(role, config, new GameplayEvent("item-use", cost.Id, cost.Count, role.MapId));
        return gained;
    }

    /// <summary>构造独立的等级丹分支次数键，避免不同档位共享次数。</summary>
    /// <param name="item">道具编号。</param><param name="index">一级选项。</param>
    /// <param name="branch">二级选项。</param><returns>稳定持久键。</returns>
    private static string LevelDanCounter(int item, int index, int branch) =>
        string.Create(CultureInfo.InvariantCulture, $"level-dan:{item}:{index}:{branch}");

    /// <summary>发送generated s2cUpDanInfo的全部已使用分支，供登录或成功升级后刷新。</summary>
    /// <param name="session">当前会话。</param><param name="role">已提交角色。</param>
    /// <returns>使用次数发送完成的任务。</returns>
    private Task SendLevelDanStateAsync(ClientSession session, RoleInfo role) => SendAsync(session, 0, 77,
        PacketHelper.Write(output =>
        {
            foreach ((string key, int count) in role.Game.Counters.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!key.StartsWith("level-dan:", StringComparison.Ordinal))
                    continue;
                string[] parts = key.Split(':');
                if (parts.Length != 4 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture,
                    out int itemId) || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture,
                    out int index) || !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture,
                    out int branch) || count < 0)
                    throw new InvalidDataException("等级丹持久次数记录无效。");
                PacketHelper.Nested(output, 1, PacketHelper.Write(info =>
                {
                    PacketHelper.Int(info, 1, itemId);
                    PacketHelper.Int(info, 2, index);
                    PacketHelper.Int(info, 3, branch);
                    PacketHelper.Int(info, 4, count);
                }));
            }
        }));

    /// <summary>由角色通用秒时钟推进一次在线泡点，不补发延误或离线经验。</summary>
    /// <param name="session">由角色秒时钟调用且已持有账号门的准确会话。</param>
    /// <returns>开启685且未达1000级时完成一次十万经验提交，否则直接完成。</returns>
    private async Task AdvanceExperienceAsync(ClientSession session)
    {
        // 初判只读权威引用，避免每秒都构造一份角色候选。
        RoleInfo role = roles.Peek(session);
        if (!role.Game.OpenSystems.Contains(685) || role.Level >= 1000)
            return;
        // 未升级时只改经验字段，原地推进并直接下发0/7，避免每秒克隆整角色和扫描全部差分模块。
        if (!ExpHelper.WillLevelUp(role, config, 100000))
        {
            RoleInfo after = roles.MutateRuntime(session, candidate =>
            {
                // 一秒频率统一由角色秒时钟控制；回调内复验开启状态和等级上限。
                if (candidate.Game.OpenSystems.Contains(685) && candidate.Level < 1000)
                {
                    candidate.Game.ExperienceGain = 0;
                    ExpHelper.Add(candidate, config, 100000);
                }
            });
            // 经验提示使用本次累计值，未升级时只需下发0/7。
            using GameByteWriter writer = new();
            writer.Int(ExpHelper.DisplayLevel(after));
            writer.Double(after.Exp);
            writer.Double(after.Game.ExperienceGain);
            writer.Double(0);
            await SendAsync(session, 0, 7, writer.ToArray());
            return;
        }
        // 升级会解锁系统、技能并刷新属性，保留独立候选走完整提交与完整差分。
        (RoleInfo Before, RoleInfo After) applied = await ApplyMemoryProgressAsync(session, candidate =>
        {
            // 一秒频率统一由角色秒时钟控制；回调内复验开启状态和等级上限。
            if (candidate.Game.OpenSystems.Contains(685) && candidate.Level < 1000)
                ExpHelper.Add(candidate, config, 100000);
        });
        await NotifyCommittedGameplayAsync(session, applied.Before, applied.After);
    }

    /// <summary>按模块9162的四字段结构通知变化，经验提示使用本事务累计值。</summary>
    /// <param name="session">当前会话。</param><param name="before">事务前快照。</param>
    /// <param name="after">已提交快照。</param><returns>经验通知发送完成的任务。</returns>
    private async Task SendExperienceChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        if (ExpHelper.ExtraLevels(before) != ExpHelper.ExtraLevels(after))
            await SendAsync(session, 0, 92, PacketHelper.Result(ExpHelper.ExtraLevels(after)));
        if (ExpHelper.DisplayLevel(before) == ExpHelper.DisplayLevel(after) &&
            before.Exp == after.Exp && after.Game.ExperienceGain == 0)
            return;
        using GameByteWriter writer = new();
        writer.Int(ExpHelper.DisplayLevel(after));
        writer.Double(after.Exp);
        writer.Double(after.Game.ExperienceGain);
        writer.Double(0);
        await SendAsync(session, 0, 7, writer.ToArray());
    }
}
