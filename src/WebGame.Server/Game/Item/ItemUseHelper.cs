using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WebGame.Server;

/// <summary>统一校验和执行道具效果；只修改候选角色，保存及协议通知由外层处理。</summary>
internal sealed partial class ItemUseHelper
{
    private readonly GameConfig config;
    private readonly Dictionary<int, JsonElement> entries;
    private readonly JsonElement[] countedEntries;
    private readonly Dictionary<int, ItemUseRegistration> handlers = [];
    private readonly ConcurrentDictionary<int, Lazy<ItemRandomResolution>> randomRules = [];

    /// <summary>索引全量物品，注册已实现效果，并为其余配置类型保留明确分支。</summary>
    /// <param name="config">已恢复字段引用的固定客户端配置。</param>
    public ItemUseHelper(GameConfig config)
    {
        this.config = config;
        entries = config.Table("ItemConfig").EnumerateObject()
            .ToDictionary(entry => int.Parse(entry.Name, CultureInfo.InvariantCulture), entry => entry.Value);
        countedEntries = entries.Values.Where(entry => entry.TryGetProperty("useCount", out _))
            .OrderBy(entry => entry.GetProperty("id").GetInt32()).ToArray();
        RegisterEffects();
        // 新配置出现未知类型时也必须落入明确的保留分支，不能回退成“扣物成功”。
        foreach (JsonElement entry in entries.Values)
            if (entry.TryGetProperty("useType", out JsonElement type) && type.TryGetInt32(out int id))
                handlers.TryAdd(id, new ItemUseRegistration($"配置类型 {id}", null));
    }

    /// <summary>提供已登记类型数量，用于启动日志核对全量配置覆盖。</summary>
    public int TypeCount => handlers.Count;
    internal static readonly string[] sourceArray = ["attrs", "addAttr", "addAttr2", "effAttr2"];

    /// <summary>读取已索引的次数限制配置，不在每次通知扫描全量物品表。</summary>
    /// <param name="role">权威角色快照。</param><param name="day">本次通知固定的业务日。</param>
    /// <returns>按道具编号排序的客户端次数状态。</returns>
    public (int ItemId, int Used, int Group)[] UseCounts(RoleInfo role, int day) =>
        countedEntries.Select(entry => ItemUseCountHelper.State(role, entry, day)).ToArray();

    /// <summary>在调用方的独立角色快照内执行一次完整使用，任何异常都必须放弃该快照。</summary>
    /// <param name="role">尚未保存、未发布的候选角色。</param>
    /// <param name="request">服务端已解码的使用数量、原始选择索引及可选实例归属。</param>
    /// <returns>实际发放的奖励，供保存成功后的奖励窗口显示；其他状态走统一差异同步。</returns>
    /// <exception cref="GameplayException">条件不满足、类型预留或配置证据不完整，不发布任何变更。</exception>
    public ItemUseResult Use(RoleInfo role, ItemUseRequest request)
    {
        if (request.Count is < 1 or > 500 || request.BagType is not (0 or 1 or 2 or 8) ||
            request.Selection < 0 || request.Uid is not null && request.BagType == 0 ||
            request.Uid is null && request.BagType == 2)
            throw new GameplayException("道具使用数量、容器或选择项无效，物品已保留。");
        if (!entries.TryGetValue(request.ItemId, out JsonElement entry))
            throw new GameplayException("道具配置不存在，物品已保留。");
        try
        {
            ValidateSources(role, request);
            CheckConditions(role, entry);
            int day = ItemUseCountHelper.CurrentDay();
            ItemUseCountHelper.Validate(role, entry, request.Count, day);
            ItemUseContext context = new(role, entry, request);
            Action<ItemUseContext> effect = ResolveEffect(context);
            // 源道具先腾出格子；后续容量、奖励或效果失败只影响外层会丢弃的候选。
            Consume(role, request);
            // 已拥有或已激活的重复道具不再报错，按每件1万非流通灵符回收。
            try { effect(context); }
            catch (DuplicateItemException)
            {
                RewardHelper.Apply(role, config, [new RewardInfo(0, 33, checked(10000L * request.Count))]);
            }
            RewardInfo[] rewards = context.Rewards.GroupBy(item => (item.Type, item.Id))
                .Select(group => new RewardInfo(group.Key.Type, group.Key.Id, group.Sum(item => item.Count)))
                .ToArray();
            RewardInfo[] feedback = FeedbackRewards(rewards);
            // 产物沿用现有RewardHelper的绑定规则，不递归伪造子道具使用请求。
            RewardHelper.Apply(role, config, rewards);
            // 使用事实和实际效果一起保存，失败的候选不会消耗次数。
            ItemUseCountHelper.Record(role, entry, request.Count, day);
            GameplayEventHelper.OnEvent(role, config,
                new GameplayEvent("item-use", request.ItemId, request.Count, role.MapId));
            return new ItemUseResult(feedback);
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or
            OverflowException or KeyNotFoundException)
        {
            throw new GameplayException($"道具 {request.ItemId} 的参数不完整或数值越界，物品已保留。");
        }
    }

    /// <summary>先按客户端专属入口分流，再从已注册的真实使用类型选择效果。</summary>
    /// <param name="context">本次候选角色及原始道具参数。</param>
    /// <returns>唯一效果处理函数；未开放入口直接抛出业务提示。</returns>
    private Action<ItemUseContext> ResolveEffect(ItemUseContext context)
    {
        JsonElement entry = context.Entry;
        int itemId = context.Request.ItemId;
        int type = entry.TryGetProperty("useType", out JsonElement value) ? value.GetInt32() : -1;
        bool optionalJump = entry.TryGetProperty("jumpUse", out JsonElement jump) &&
            jump.ValueKind == JsonValueKind.Object &&
            jump.TryGetProperty("type", out JsonElement jumpType) && jumpType.GetInt32() == 1 &&
            jump.TryGetProperty("jump", out JsonElement target) && target.GetInt32() == 69;
        // 自选参数必须先验证，赞助卡等专属分支不能绕过入口语义。
        if (context.Request.Selection > 0)
        {
            if (entry.TryGetProperty("jumpUse", out _) && !optionalJump)
                throw new GameplayException($"道具 {itemId} 的专属玩法入口尚未接通，物品已保留。");
            if (type != 7 && !optionalJump)
                throw new GameplayException("该道具不是已接通的自选礼包，物品已保留。");
            CheckDescription(entry, [1, 8, 29]);
            return UseOptionalGift;
        }
        // 赞助卡跳转1180拥有首开与重复回收两种效果，不能按普通useArg礼包处理。
        if (SponsorHelper.IsCard(itemId))
            return value => SponsorHelper.UseConsumedCard(value.Role, config,
                value.Request.ItemId, value.Request.Count);
        if (SkillHelper.IsLegacyBook(itemId))
            return value => value.Rewards.AddRange(SkillHelper.ExchangeLegacyBook(value.Role, config,
                value.Entry, value.Request.Count));
        if (FlyingSwordHelper.IsItem(itemId))
            return value => FlyingSwordHelper.UseConsumedItem(value.Role, config,
                value.Entry, value.Request.Count);
        // 91001的UI明确每颗1000天衍之气；dropId仅为隐藏掉落引用，不走随机礼包预览推测。
        if (itemId == config.Table("AscensionLevelBaseConfig").GetProperty("addItemId").GetInt32() &&
            context.Request.Selection == 0)
            return value => value.Rewards.Add(new RewardInfo(0, 74, checked(1000L * value.Request.Count)));
        if (RechargeHelper.IsRechargeCard(entry))
        {
            if (context.Request.Selection != 0)
                throw new GameplayException("充值卡不包含自选项，物品已保留。");
            return value => value.Rewards.AddRange(RechargeHelper.UseRechargeCard(value.Role, config,
                value.Entry, value.Request.Count));
        }
        if (type is 26 or 86)
            throw new GameplayException("请在技能界面学习或神话该技能，技能书已保留。");
        if (itemId == 750047 && type == 94 && context.Request.Selection == 0)
        {
            ValidateCountryWarPassExperienceSource(context);
            return UseCountryWarPassExperience;
        }
        // 法宝与直升卡有独立事实和属性来源，不能退回普通奖励或永久属性消费。
        if (context.Request.Selection == 0 && type == 75 && itemId is 21136 or 21301)
            return value => MainlandSupportHelper.UseDoomArtifact(value.Role, config,
                value.Entry, value.Request.Count);
        if (context.Request.Selection == 0 && type == 77 && itemId is 21154 or 21305)
            return value => MainlandSupportHelper.UseDoomLevelCard(value.Role, config,
                value.Entry, value.Request.Count);
        if (type == 3 && context.Request.Selection == 0 &&
            MainlandSupportHelper.IsDoomExperienceItem(config, entry))
            return value => MainlandSupportHelper.UseDoomExperience(value.Role, config,
                value.Entry, value.Request.Count);
        if (context.Request.Selection == 0 && LevelGrowthHelper.IsTargetItem(entry))
            return value => LevelGrowthHelper.UseTargetItem(value.Role, config,
                value.Entry, value.Request.Count);
        // 坐骑契约礼包含外观属性展示镜像，真实效果只有发放10801，不能落入普通属性道具。
        if (itemId == 10800 && context.Request.Selection == 0)
            return UseDragonMountGift;
        // 专属外观和永久成长在jumpUse之前分流；只开放精确映射，不能泛放行同类型物品。
        if (context.Request.Selection == 0 && DressHelper.IsItem(config, itemId))
            return value => DressHelper.UseConsumedItem(value.Role, config, value.Entry, value.Request.Count);
        if (context.Request.Selection == 0 && TitleHelper.IsItem(config, itemId))
            return value => TitleHelper.UseConsumedItem(value.Role, config, value.Entry, value.Request.Count);
        if (context.Request.Selection == 0 && PermanentItemHelper.IsSupported(entry))
            return value => PermanentItemHelper.Use(value.Role, config, value.Entry, value.Request.Count);
        if (entry.TryGetProperty("jumpUse", out _) && !optionalJump)
            throw new GameplayException($"道具 {itemId} 的专属玩法入口尚未接通，物品已保留。");
        if (type == 7 || optionalJump)
            throw new GameplayException("请在自选礼包界面选择奖励后领取，物品已保留。");
        if (!handlers.TryGetValue(type, out ItemUseRegistration? registration))
            throw new GameplayException("该道具走装备、材料或独立玩法入口，不能直接消耗。");
        if (registration.Execute is null)
            throw new GameplayException($"道具使用分支已预留：{registration.Name}（类型 {type}），物品已保留。");
        if (type is 6 or 27 or 28 or 63 or 65 or 67)
            return registration.Execute;
        // 描述类别还会改变客户端入口，不能仅凭useArg恰好是奖励数组就开放特殊系统。
        CheckDescription(entry, [1, 8, 29]);
        return registration.Execute;
    }

    /// <summary>检查统一实体条件和未恢复的复杂约束，整批经验使用只校验批次开始状态。</summary>
    /// <param name="role">扣除任何物品之前的候选角色。</param><param name="entry">原始物品配置。</param>
    private void CheckConditions(RoleInfo role, JsonElement entry)
    {
        BagHelper.CheckPropertyLimits(role, entry, config);
        foreach (string field in new[] { "useCond", "cond", "cost", "levelTypeLimit", "levelTypeUp" })
            if (entry.TryGetProperty(field, out _) && !PermanentItemHelper.IsSupported(entry) &&
                !LevelGrowthHelper.IsTargetItem(entry))
                throw new GameplayException($"该道具的 {field} 规则尚未接通，物品已保留。");
        if (entry.TryGetProperty("sysId", out JsonElement system) && system.GetInt32() > 0 &&
            !role.Game.OpenSystems.Contains(system.GetInt32()))
            throw new GameplayException("该道具所属系统尚未开放，物品已保留。");
    }

    /// <summary>核实描述类别允许通用使用，保留坐骑、乾坤袋等同类型专属界面分支。</summary>
    /// <param name="entry">原始物品配置。</param><param name="allowed">本入口已核对的描述类别。</param>
    private void CheckDescription(JsonElement entry, int[] allowed)
    {
        int index = entry.GetProperty("descIndex").GetInt32();
        if (!config.TryEntry("ItemDescConfig", index,
                out JsonElement description) ||
            !description.TryGetProperty("type", out JsonElement type) ||
            !allowed.Contains(type.GetInt32()))
            throw new GameplayException("该道具的描述类别需要独立玩法处理，物品已保留。");
    }

    /// <summary>校验准确实例、指定容器或默认主包与乾坤袋总量，不允许用装备或仓库垫付。</summary>
    /// <param name="role">尚未变更的候选角色。</param><param name="request">可信解码后的请求。</param>
    private static void ValidateSources(RoleInfo role, ItemUseRequest request)
    {
        ItemInfo[] sources = SourceItems(role, request);
        if (request.Uid is not null && sources.Length != 1 ||
            sources.Sum(item => (long)item.Count) < request.Count)
            throw new GameplayException("物品不存在、归属不符或数量不足，物品已保留。");
    }

    /// <summary>为校验、消费和赛季来源检查提供一致的源实例集合，零容器表示默认主包和乾坤袋。</summary>
    /// <param name="role">候选角色。</param><param name="request">已经验证结构的使用请求。</param>
    /// <returns>按容器和格位排序的准确源实例。</returns>
    private static ItemInfo[] SourceItems(RoleInfo role, ItemUseRequest request) =>
        role.Game.Items.Where(item => item.ItemId == request.ItemId && item.EquipSlot < 0 &&
            (request.BagType == 0 ? item.BagType is 1 or 8 : item.BagType == request.BagType) &&
            (request.Uid is null || item.Uid == request.Uid.Value))
            .OrderBy(item => item.BagType).ThenBy(item => item.Index).ToArray();

    /// <summary>将大额奖励拆成协议可表示的Int32行，完整保留数量并限制单包展示工作量。</summary>
    /// <param name="rewards">实际发放且已合并的资源奖励。</param>
    /// <returns>可供S3/14直接编码的奖励行，不改变真实余额。</returns>
    private static RewardInfo[] FeedbackRewards(IEnumerable<RewardInfo> rewards)
    {
        List<RewardInfo> result = [];
        foreach (RewardInfo reward in rewards)
        {
            if (reward.Count <= 0 || reward.Count > BagHelper.MaximumExactInteger)
                throw new GameplayException("奖励数量超出可同步范围，物品已保留。");
            long remaining = reward.Count;
            while (remaining > 0)
            {
                if (result.Count >= 2000)
                    throw new GameplayException("本批奖励过多，请减少使用数量，物品已保留。");
                int amount = (int)Math.Min(int.MaxValue, remaining);
                result.Add(new RewardInfo(reward.Type, reward.Id, amount));
                remaining -= amount;
            }
        }
        return result.ToArray();
    }

    /// <summary>只消费已经校验的源实例；明确容器的按编号请求不得跨容器补扣。</summary>
    /// <param name="role">独立候选角色。</param><param name="request">通过源物品验证的请求。</param>
    private static void Consume(RoleInfo role, ItemUseRequest request)
    {
        // 无限石仍要求真实持有实例；useCount是次数限制，不能据此判断是否消耗物品。
        if (request.ItemId is 300023 or 300024)
            return;
        int remaining = request.Count;
        foreach (ItemInfo item in SourceItems(role, request))
        {
            int removed = Math.Min(remaining, item.Count);
            BagHelper.Remove(role, item.Uid, removed);
            remaining -= removed;
            if (remaining == 0) break;
        }
    }

    /// <summary>展开标准固定奖励数组；附带养成或永久属性语义的道具留给专属玩法处理。</summary>
    /// <param name="context">已经验证入口和源实例的候选上下文。</param>
    private void UseFixedGift(ItemUseContext context)
    {
        // 例如21219承诺坐骑直升，不能只发useArg里的材料就认定完整使用成功。
        if (sourceArray.Any(field => context.Entry.TryGetProperty(field, out _)))
            throw new GameplayException("该道具包含专属成长或属性效果，使用分支已预留，物品已保留。");
        context.Rewards.AddRange(ItemGiftHelper.ResolveFixed(config, context.Entry, context.Request.Count));
    }

    /// <summary>打开九五至尊契约，保留10800到10801到衣柜433的真实两次使用链。</summary>
    /// <param name="context">已扣除源礼包的候选；后续失败由外层整体丢弃。</param>
    private void UseDragonMountGift(ItemUseContext context)
    {
        JsonElement entry = context.Entry;
        if (context.Request.Count != 1 || entry.GetProperty("id").GetInt32() != 10800 ||
            AppearanceConfigHelper.Int(entry, "useType") != 3 ||
            AppearanceConfigHelper.Int(entry, "descIndex") != 267 ||
            AppearanceConfigHelper.Int(config.Table("ItemDescConfig").GetProperty("267"), "type") != 98)
            throw new GameplayException("九五至尊契约使用参数无效，物品已保留。");
        RewardInfo[] rewards = ItemGiftHelper.ResolveFixed(config, entry, 1);
        JsonElement activation = BagHelper.ItemConfig(config, 10801);
        if (rewards.Length != 1 || rewards[0] != new RewardInfo(1, 10801, 1) ||
            AppearanceConfigHelper.Int(activation, "useType") != 37 ||
            !activation.TryGetProperty("useArg", out JsonElement argument) ||
            AppearanceConfigHelper.Int(argument, "id") != 433 ||
            !DressHelper.IsItem(config, 10801))
            throw new InvalidDataException("九五至尊契约与装扮激活配置不一致。");
        // 礼包及激活道具的attrs/addAttr不写永久来源；433激活后统一按衣柜当前UI属性重建。
        context.Rewards.AddRange(rewards);
    }

    /// <summary>按原始选项索引获得自选奖励，不将预览清单全部发放。</summary>
    /// <param name="context">具有正数选择项的候选上下文。</param>
    private void UseOptionalGift(ItemUseContext context) =>
        context.Rewards.AddRange(ItemGiftHelper.ResolveOptional(context.Role, config,
            context.Request.ItemId, context.Request.Count, context.Request.Selection));

    /// <summary>缓存静态文案解析结果；每个礼包仍独立抽取，不把上一次随机结果缓存。</summary>
    /// <param name="context">已经通过入口验证的随机礼包。</param>
    private void UseRandomGift(ItemUseContext context)
    {
        // 缓存只捕获不可变配置，不能把包含整份角色快照的context长期挂在Lazy上。
        JsonElement entry = context.Entry;
        ItemRandomResolution resolution = randomRules.GetOrAdd(context.Request.ItemId,
            _ => new Lazy<ItemRandomResolution>(() =>
            {
                bool accepted = ItemGiftHelper.TryResolveRandom(config, entry,
                    out ItemRandomRule? rule, out string reason);
                return new ItemRandomResolution(accepted ? rule : null, reason);
            })).Value;
        if (resolution.Rule is null)
        {
            // 通用随机解析失败后，再处理神宝箱与元宝箱的明确规则。
            if (TryUseShenbaoBox(context) || TryUseYuanbaoBox(context)) return;
            throw new GameplayException($"该礼包的随机分支已预留：{resolution.Reason}物品已保留。");
        }
        context.Rewards.AddRange(ItemGiftHelper.Roll(resolution.Rule, context.Request.Count));
    }

    /// <summary>按说明概率抽取神宝，每个品质内的四个部位等概率。</summary>
    /// <param name="context">已通过入口校验的神宝随机箱上下文。</param>
    /// <returns>识别为神宝箱并已抽取时为true。</returns>
    private static bool TryUseShenbaoBox(ItemUseContext context)
    {
        int[][] tiers;
        // 中级箱为凡/灵/玄/仙四档，高级箱为灵/玄/仙/帝四档。
        if (context.Request.ItemId == 10782)
            tiers =
            [
                [361101, 361102, 361103, 361104],
                [361201, 361202, 361203, 361204],
                [361301, 361302, 361303, 361304],
                [361401, 361402, 361403, 361404]
            ];
        else if (context.Request.ItemId == 10783)
            tiers =
            [
                [361201, 361202, 361203, 361204],
                [361301, 361302, 361303, 361304],
                [361401, 361402, 361403, 361404],
                [361501, 361502, 361503, 361504]
            ];
        else
            return false;
        // 每个箱子独立抽取：40%第一档、30%第二档、20%第三档、10%第四档。
        for (int index = 0; index < context.Request.Count; index++)
        {
            int roll = Random.Shared.Next(100);
            int tier = roll < 40 ? 0 : roll < 70 ? 1 : roll < 90 ? 2 : 3;
            int[] candidates = tiers[tier];
            context.Rewards.Add(new RewardInfo(1, candidates[Random.Shared.Next(candidates.Length)], 1));
        }
        return true;
    }

    /// <summary>按名称解析元宝箱并直接发放元宝。</summary>
    /// <param name="context">已通过入口校验的元宝箱上下文。</param>
    /// <returns>识别为元宝箱并已发放时为true。</returns>
    private static bool TryUseYuanbaoBox(ItemUseContext context)
    {
        if (context.Request.ItemId is not (12010 or (>= 320231 and <= 320244)))
            return false;
        string name = context.Entry.TryGetProperty("name", out JsonElement value) ? value.GetString() ?? "" : "";
        Match match = Regex.Match(name, @"(\d+)(万|亿)?元宝箱");
        if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out long amount))
            return false;
        // “万/亿”单位换算成元宝个数，再乘本次使用的箱数。
        if (match.Groups[2].Value == "万")
            amount = checked(amount * 10000);
        else if (match.Groups[2].Value == "亿")
            amount = checked(amount * 100000000);
        context.Rewards.Add(new RewardInfo(0, 1, checked(amount * context.Request.Count)));
        return true;
    }

    /// <summary>处理明确的角色经验数值，排除同为类型5的随机技能书。</summary>
    /// <param name="context">已在批次开始前校验等级限制的上下文。</param>
    private void UseExperience(ItemUseContext context)
    {
        JsonElement entry = context.Entry;
        if (!entry.TryGetProperty("useArg", out JsonElement value) || !value.TryGetInt64(out long amount) ||
            amount <= 0 || !entry.TryGetProperty("desc", out JsonElement description) ||
            !(description.GetString() ?? "").Contains("经验", StringComparison.Ordinal) ||
            !entry.TryGetProperty("name", out JsonElement name) ||
            !(name.GetString() ?? "").Contains("经验", StringComparison.Ordinal))
            throw new GameplayException("该类型5道具不是已确认的角色经验效果，物品已保留。");
        ExpHelper.Add(context.Role, config, checked(amount * context.Request.Count));
    }

    /// <summary>消费真实持有的国战战令经验道具，按useArg经验推进且满级或到期时回滚扣物。</summary>
    /// <param name="context">已经验证并在候选中扣除源实例的使用上下文。</param>
    private void UseCountryWarPassExperience(ItemUseContext context)
    {
        if (context.Request.ItemId != 750047 || !context.Entry.TryGetProperty("useArg", out JsonElement argument) ||
            !argument.TryGetInt64(out long amount) || amount <= 0)
            throw new GameplayException("国战战令经验道具参数无效，物品已保留。");
        // 只处理本国战专用94类型，不将100024的跨服89类型全局改流。
        if (CountryWarPassHelper.AddExperience(context.Role, config,
                checked(amount * context.Request.Count)) == 0)
            throw new GameplayException("国战战令已达最高等级，物品已保留。");
    }

    /// <summary>在扣物前验证经验卡的赛季来源，避免日界清理尚未执行时使用旧季物品。</summary>
    /// <param name="context">仍保留全部源物品的候选上下文。</param>
    private void ValidateCountryWarPassExperienceSource(ItemUseContext context)
    {
        CountryWarPassStateInfo state = CountryWarPassHelper.Ensure(context.Role, config);
        IEnumerable<ItemInfo> sources = SourceItems(context.Role, context.Request);
        if (sources.Any(item => item.CountryWarSeason != state.Season))
            throw new GameplayException("该战令经验道具属于已过期赛季，请等待赛季清理。");
    }

    /// <summary>按目标等级与超出后的经验转换处理直升丹，整批只消耗一颗完成直升。</summary>
    /// <param name="context">包含maxLv和exp结构的候选上下文。</param>
    private void UseTargetLevel(ItemUseContext context)
    {
        JsonElement argument = context.Entry.GetProperty("useArg");
        int target = argument.GetProperty("maxLv").GetInt32();
        long converted = argument.GetProperty("exp").GetInt64();
        if (target <= 0 || converted < 0)
            throw new GameplayException("直升丹参数无效，物品已保留。");
        // 已达到目标等级的直升丹按灵符回收，未达等级时仍限制一次只能使用一颗。
        if (context.Request.ItemId is 280308 or 280309)
        {
            if (context.Role.Level >= target)
                throw new DuplicateItemException();
            if (context.Request.Count != 1)
                throw new GameplayException("该直升丹只允许低于目标等级时使用一颗，物品已保留。");
        }
        int rest = context.Request.Count;
        if (context.Role.Level < target)
        {
            ExpHelper.SetLevel(context.Role, config, target);
            rest--;
        }
        if (rest > 0)
            ExpHelper.Add(context.Role, config, checked(converted * rest));
    }

    /// <summary>按配置增量和上限提升等级，缺少完整二元组时保留专用等级入口。</summary>
    /// <param name="context">类型61的候选上下文。</param>
    private void UseLevelIncrement(ItemUseContext context)
    {
        if (context.Request.ItemId == 300198)
        {
            RebirthHelper.UseExtraLevel(context.Role, config, context.Entry, context.Request.Count);
            return;
        }
        // 300162为标量增量且上限写在说明中，每颗固定提升2级并最多到200级。
        if (context.Request.ItemId == 300162)
        {
            const int pillStep = 2, pillMaximum = 200;
            if (context.Role.Level >= pillMaximum ||
                context.Request.Count > ((long)pillMaximum - context.Role.Level + pillStep - 1) / pillStep)
                throw new GameplayException("等级已达该道具使用上限或数量超过需要，物品已保留。");
            ExpHelper.SetLevel(context.Role, config,
                (int)Math.Min(pillMaximum, context.Role.Level + (long)pillStep * context.Request.Count));
            return;
        }
        // 未恢复的其他附加成长不混入普通等级。
        if (context.Entry.TryGetProperty("addAttr2", out _) ||
            context.Entry.TryGetProperty("effAttr2", out _))
            throw new GameplayException("最终等级或附加成长效果尚未接通，物品已保留。");
        bool hasArgument = context.Entry.TryGetProperty("useArg", out JsonElement argument) &&
            argument.ValueKind == JsonValueKind.Array && argument.GetArrayLength() == 2;
        // 高等级段等级丹没有useArg，增量按已核实编号读取，其余仍保留独立入口。
        int step = hasArgument ? argument[0].GetInt32() : LevelPillStep(context.Request.ItemId);
        if (!hasArgument && step <= 0)
            throw new GameplayException("该等级道具需要独立等级系统处理，物品已保留。");
        ReadLevelRange(context.Entry, out int minimum, out int maximum);
        // 配置缺少上限时退回useArg第二个值，两者都没有则不虚构使用区间。
        if (maximum == int.MaxValue && hasArgument)
            maximum = argument[1].GetInt32();
        if (step <= 0 || maximum == int.MaxValue ||
            context.Role.Level < minimum || context.Role.Level >= maximum ||
            context.Request.Count > ((long)maximum - context.Role.Level + step - 1) / step)
            throw new GameplayException("等级不在该等级丹使用区间或数量超过需要，物品已保留。");
        int target = (int)Math.Min(maximum, context.Role.Level + (long)step * context.Request.Count);
        ExpHelper.SetLevel(context.Role, config, target);
    }

    /// <summary>读取等级丹配置中171等级的允许区间，未知条件不扩大使用范围。</summary>
    /// <param name="entry">真实道具配置。</param>
    /// <param name="minimum">允许使用的最低等级，缺省零。</param>
    /// <param name="maximum">允许使用的最高等级，缺省int上限。</param>
    private static void ReadLevelRange(JsonElement entry, out int minimum, out int maximum)
    {
        minimum = 0;
        maximum = int.MaxValue;
        // 没有properyLimit时保持缺省区间，交给useArg上限兜底。
        if (!entry.TryGetProperty("properyLimit", out JsonElement limits) ||
            limits.ValueKind != JsonValueKind.Array)
            return;
        foreach (JsonElement limit in limits.EnumerateArray())
        {
            // 不是171等级的条件不参与等级丹区间判断。
            if (!limit.TryGetProperty("id", out JsonElement id) || id.GetInt32() != 171)
                continue;
            string op = limit.GetProperty("type").GetString() ?? string.Empty;
            int value = limit.GetProperty("value").GetInt32();
            // 只采用已核实的>=与<=，其它比较符不改变边界。
            if (op == ">=")
                minimum = value;
            else if (op == "<=")
                maximum = value;
        }
    }

    /// <summary>按已核实道具说明读取高等级段等级丹的固定增量。</summary>
    /// <param name="id">283002至283018。</param>
    /// <returns>每颗提升的等级，零表示未登记。</returns>
    private static int LevelPillStep(int id) => id switch
    {
        283002 or 283003 or 283004 or 283005 or 283006 => 5,
        283007 => 6, 283008 => 7, 283009 => 8, 283010 => 9,
        283011 or 283012 or 283013 => 10,
        283014 or 283015 => 5, 283016 => 4, 283017 => 10, 283018 => 2,
        _ => 0
    };

    /// <summary>保留原来已核实的685泡点解锁；其他解锁依赖对应玩法初始化。</summary>
    /// <param name="context">类型8的候选上下文。</param>
    private static void UseSystemOpen(ItemUseContext context)
    {
        if (context.Request.ItemId != 280310 ||
            context.Entry.GetProperty("useArg").GetProperty("id").GetInt32() != 685)
            throw new GameplayException("该系统解锁分支已预留，物品已保留。");
        if (context.Request.Count != 1)
            throw new GameplayException("泡点解锁道具只能单次使用，物品已保留。");
        // 已开启685或达到1000级时按重复道具回收灵符。
        if (context.Role.Level >= 1000 || !context.Role.Game.OpenSystems.Add(685))
            throw new DuplicateItemException();
    }

    /// <summary>处理已核实的永久特权和六种24小时极品爆率卡，其余特权保留规则缺口。</summary>
    /// <param name="context">类型38的候选上下文。</param>
    private void UsePrivilege(ItemUseContext context)
    {
        // 与源道具扣除共用本次候选；外层保存成功后再发布期限和Buff效果。
        if (context.Request.ItemId is >= 270291 and <= 270294 or 272301 or 272302)
        {
            PrivilegeHelper.ActivateDropRateCard(context.Role, config, context.Request.ItemId,
                context.Request.Count);
            return;
        }
        if (context.Request.ItemId is not (270126 or 270128 or 270183 or 119002))
        {
            // 自动巡航、自动屠龙与AI小秘书的期限固定在这些真实道具规则中，按useArg激活对应特权。
            (int privilege, int days) = context.Request.ItemId switch
            {
                300038 => (135, 0),
                300280 => (445, 30),
                21249 => (309, 0),
                574106 => (154, 0),
                _ => (0, 0)
            };
            // 其余38类道具的useArg都是真实特权号，按说明期限通用激活，避免所有特权卡都报预留。
            if (privilege == 0 && context.Entry.TryGetProperty("useArg", out JsonElement useArg) &&
                useArg.ValueKind == JsonValueKind.Number &&
                config.Table("TeQuanConfig").TryGetProperty(
                    useArg.GetInt32().ToString(CultureInfo.InvariantCulture), out _))
            {
                privilege = useArg.GetInt32();
                days = PrivilegeDays(context.Entry);
            }
            // 未登记的特权继续按原规则保留物品，不泛开放全部38类型。
            if (privilege == 0)
                throw new GameplayException("该特权的期限、次数或效果分支已预留，物品已保留。");
            // useArg必须与已核实编号一致，防止错误道具激活别的特权。
            if (context.Entry.GetProperty("useArg").GetInt32() != privilege)
                throw new GameplayException("该特权道具配置与已核实编号不符，物品已保留。");
            // 永久特权已激活时不再重复覆盖，交给统一入口按1万非流通灵符回收；限时卡仍顺延。
            if (days == 0 && PrivilegeHelper.HasActive(context.Role, privilege) &&
                context.Role.Game.Privileges[privilege].EndTime >= 253402300799)
                throw new DuplicateItemException();
            PrivilegeHelper.ActivateTimed(context.Role, config, privilege, days, context.Request.Count);
            return;
        }
        PrivilegeHelper.Activate(context.Role, config, context.Entry.GetProperty("useArg").GetInt32(),
            context.Request.Count);
    }

    /// <summary>从道具名称与说明读取特权期限，永久或未标注期限的旧卡按永久处理。</summary>
    /// <param name="entry">真实道具配置。</param>
    /// <returns>有效天数，零表示永久。</returns>
    private static int PrivilegeDays(JsonElement entry)
    {
        string text = (entry.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? "" : "") + " " +
            (entry.TryGetProperty("desc", out JsonElement desc) ? desc.GetString() ?? "" : "");
        // 明确写永久时优先，避免说明中的其它天数误判。
        if (text.Contains("永久", StringComparison.Ordinal))
            return 0;
        Match match = Regex.Match(text, @"(\d+)\s*天");
        // 名称或说明写明天数时按天顺延。
        if (match.Success && int.TryParse(match.Groups[1].Value, out int days) && days is > 0 and <= 3650)
            return days;
        Match hours = Regex.Match(text, @"(\d+)\s*小时");
        // 小时卡向上折算为天，至少一天。
        if (hours.Success && int.TryParse(hours.Groups[1].Value, out int value) && value > 0)
            return Math.Max(1, (value + 23) / 24);
        // 未标注期限的旧特权卡按永久处理。
        return 0;
    }

    /// <summary>一次使用的候选工作区，禁止在处理函数内执行网络、数据库或发布缓存。</summary>
    /// <param name="Role">外层提交入口拥有的独立角色快照。</param>
    /// <param name="Entry">固定道具配置。</param><param name="Request">解码并校验边界后的请求。</param>
    private sealed record ItemUseContext(RoleInfo Role, JsonElement Entry, ItemUseRequest Request)
    {
        /// <summary>本次实际发放的资源，统一经过RewardHelper应用并在提交后展示。</summary>
        public List<RewardInfo> Rewards { get; } = [];
    }

    /// <summary>类型注册项；没有执行函数表示明确预留，绝不作为使用成功处理。</summary>
    /// <param name="Name">已核实的分支名称或待接通玩法说明。</param>
    /// <param name="Execute">只修改候选角色的处理函数，预留分支为空。</param>
    private sealed record ItemUseRegistration(string Name, Action<ItemUseContext>? Execute);

    /// <summary>静态解析缓存，缺证据的规则同样缓存，避免每次点击重复扫描描述和预览。</summary>
    /// <param name="Rule">明确可运行的规则，证据不足时为空。</param><param name="Reason">不能开启的原因。</param>
    private sealed record ItemRandomResolution(ItemRandomRule? Rule, string Reason);
}

/// <summary>统一使用请求；选择索引为原始options的一基编号，零表示非自选。</summary>
/// <param name="ItemId">配置编号。</param><param name="Count">单包使用数量，1至500。</param>
/// <param name="Uid">可选准确实例编号；为空表示按编号从允许的源容器消费。</param>
/// <param name="BagType">明确源容器；零表示按编号请求默认允许主背包和乾坤袋。</param>
/// <param name="Selection">自选项原始一基索引。</param>
internal sealed record ItemUseRequest(int ItemId, int Count, long? Uid = null, int BagType = 0, int Selection = 0);

/// <summary>使用后的实际资源奖励；等级、特权及其他角色状态走既有差异同步。</summary>
/// <param name="Rewards">需要保存后展示的真实资源奖励，不含道具说明或预览。</param>
internal sealed record ItemUseResult(RewardInfo[] Rewards);

/// <summary>已拥有或已激活的重复道具，由统一道具入口回收为固定非流通灵符。</summary>
internal sealed class DuplicateItemException : Exception
{
}
