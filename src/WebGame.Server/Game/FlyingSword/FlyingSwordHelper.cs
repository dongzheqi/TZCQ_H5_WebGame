using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>只计算个人飞剑候选，不使用客户端参数推进杀怪事实或伪造行会经验。</summary>
internal static class FlyingSwordHelper
{
    /// <summary>读取个人飞剑段位。</summary>
    /// <param name="role">角色事实。</param><returns>零至二十五段。</returns>
    internal static int Level(RoleInfo role) => role.Game.FlyingSword.Level;

    /// <summary>按208真实激活事实统计飞剑数量。</summary>
    /// <param name="role">角色事实。</param><returns>已经激活的剑数。</returns>
    internal static int SwordCount(RoleInfo role) =>
        Enumerable.Range(1, 5).Count(id => LevelGrowthHelper.Level(role, 208, id) > 0);

    /// <summary>读取当前段位配置，非法段位不能降级成零重新领取。</summary>
    /// <param name="role">角色事实。</param><param name="config">固定配置。</param>
    /// <returns>准确段位配置。</returns>
    internal static JsonElement Current(RoleInfo role, GameConfig config) =>
        config.Table("HiddenWeaponLvConfig").GetProperty(Level(role).ToString(CultureInfo.InvariantCulture));

    /// <summary>只刷新日期和合法性；不会领取经验、随机发奖或产生邮件。</summary>
    /// <param name="role">角色候选或日历缓存。</param><param name="config">固定配置。</param>
    internal static void Refresh(RoleInfo role, GameConfig config)
    {
        FlyingSwordStateInfo state = role.Game.FlyingSword;
        state.Validate();
        int day = ItemUseCountHelper.CurrentDay();
        if (state.Day != day)
        {
            // 日统计归零，球、溢出、段位和领奖位始终保留。
            state.Day = day;
            state.SelfClaimedExperience = 0;
            state.AutoClaimedExperience = 0;
        }
    }

    /// <summary>在真实死亡候选中每只怪记录一点基础经验，额外掉落不重复调用此入口。</summary>
    /// <param name="role">死亡奖励所属角色候选。</param><param name="config">固定配置。</param>
    /// <param name="gameEvent">权威怪物死亡事件。</param>
    internal static void OnEvent(RoleInfo role, GameConfig config, GameplayEvent gameEvent)
    {
        if (gameEvent.Kind != "monster-kill" || gameEvent.Count <= 0 || role.PersonalOpenDay < 1)
            return;
        int map = gameEvent.MapId > 0 ? gameEvent.MapId : role.MapId;
        int limit = CombatEffectHelper.Number(Current(role, config), "expLimit");
        if (limit > 0 && MapMainland(config, map) < limit)
            return;
        long raw = checked(gameEvent.Count *
            FlyingSwordAdventureHelper.Rules.GetProperty("baseKillExperience").GetInt32());
        AddExperience(role, config, raw);
    }

    /// <summary>读取实际地图大陆；不能用角色最高大陆放行低阶地图经验或幻化。</summary>
    /// <param name="config">固定场景配置。</param><param name="mapId">实际场景编号。</param>
    /// <returns>配置大陆，未知为零。</returns>
    internal static int MapMainland(GameConfig config, int mapId)
    {
        foreach (JsonProperty row in config.Table("WorldMapConfig").EnumerateObject())
            if (CombatEffectHelper.Number(row.Value, "sceneId") == mapId)
            {
                // 重塑神龙仍属于十八大陆，不采用配置目录的展示编号25。
                int mainland = int.Parse(row.Name, CultureInfo.InvariantCulture);
                return mainland == 25 ? 18 : mainland is >= 1 and <= 18 ? mainland : 0;
            }
        return 0;
    }

    /// <summary>加入确定经验；物品直加不进入球，也不再享受领取倍率。</summary>
    /// <param name="role">独立候选。</param><param name="config">固定配置。</param>
    /// <param name="amount">非负基础经验；入球时统一应用奇遇效率。</param><param name="intoBall">是否为杀怪或修炼入球。</param>
    internal static void AddExperience(RoleInfo role, GameConfig config, long amount, bool intoBall = true)
    {
        if (amount < 0 || amount > BagHelper.MaximumExactInteger)
            throw new GameplayException("飞剑经验数量超出范围。");
        if (amount == 0) return;
        FlyingSwordStateInfo state = role.Game.FlyingSword;
        if (!intoBall)
        {
            long total = checked(state.Experience + amount);
            while (state.Level < 25)
            {
                long required = Current(role, config).GetProperty("exp").GetInt64();
                if (total < required) break;
                total -= required;
                state.Level++;
            }
            // 没有下一段配置，不继续虚构等级；末档经验仍可产生有限切割。
            state.Experience = Math.Min(total, Current(role, config).GetProperty("exp").GetInt64());
            return;
        }
        // 杀怪和修炼共用效率余量；直加和领取结果不重复享受入球倍率。
        int efficiency = FlyingSwordAdventureHelper.Has(role, 11) ? 120 : 100;
        long scaled = checked(amount * efficiency + state.ExperienceRemainder);
        state.ExperienceRemainder = (int)(scaled % 100);
        amount = scaled / 100;
        long capacity = Current(role, config).GetProperty("selfExpBall")[0].GetInt64() +
            state.SelfBallCapacityBonus;
        // 配置下调时保留原球内经验；新增经验不再进入超出新容量的部分。
        long accepted = Math.Min(amount, Math.Max(0, capacity - state.SelfBallExperience));
        state.SelfBallExperience += accepted;
        state.OverflowExperience = checked(state.OverflowExperience + amount - accepted);
        if (state.OverflowExperience > BagHelper.MaximumExactInteger)
            throw new GameplayException("飞剑溢出经验已达到存档精度上限。");
    }

    /// <summary>解锁领取权限，调用方可选择由原生81/5扣物或由道具入口提前扣物。</summary>
    /// <param name="role">独立候选。</param><param name="config">固定配置。</param>
    /// <param name="alreadyConsumed">道具入口已经扣除轩辕剑魄。</param>
    internal static void Unlock(RoleInfo role, GameConfig config, bool alreadyConsumed = false)
    {
        RequireOpen(role);
        if (role.Game.FlyingSword.Unlocked)
        {
            // 道具入口重复解锁按灵符回收；协议重复请求仍保留原提示。
            if (alreadyConsumed)
                throw new DuplicateItemException();
            throw new GameplayException("飞剑已经解锁。");
        }
        if (!alreadyConsumed)
            RewardHelper.Consume(role, config, RewardHelper.Read(
                config.Table("HiddenWeaponMiscConfig").GetProperty("expUnlockCost")));
        role.Game.FlyingSword.Unlocked = true;
    }

    /// <summary>领取个人经验，客户端自动标记只能选择已持有的特权，不能伪造授权。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="type">1个人球，2行会球本期未实现。</param><param name="automatic">是否自动领取。</param>
    internal static void ClaimExperience(RoleInfo role, GameConfig config, int type, bool automatic)
    {
        RequireOpen(role);
        Refresh(role, config);
        FlyingSwordStateInfo state = role.Game.FlyingSword;
        if (!state.Unlocked || type is not (1 or 2))
            throw new GameplayException("飞剑尚未解锁或经验类型无效。");
        if (type == 2)
            throw new GameplayException("行会共享经验尚未开放。");
        bool canAuto = Active(role, 385);
        if (automatic && !canAuto)
            throw new GameplayException("未持有自动领取飞剑经验特权。");
        long maximum = Current(role, config).GetProperty("selfExpBall")[1].GetInt64();
        long available = checked(state.SelfBallExperience + (canAuto ? state.OverflowExperience : 0));
        long allowed = maximum < 0 ? available : Math.Min(available,
            Math.Max(0, maximum - state.SelfClaimedExperience));
        allowed = Math.Min(allowed, int.MaxValue - (long)state.SelfClaimedExperience);
        if (allowed <= 0) return;
        long gained = HasExperienceBoost(role) ? checked(allowed * 3 / 2) : allowed;
        long fromBall = Math.Min(state.SelfBallExperience, allowed);
        state.SelfBallExperience -= fromBall;
        state.OverflowExperience -= allowed - fromBall;
        state.SelfClaimedExperience += checked((int)allowed);
        if (automatic)
            state.AutoClaimedExperience = checked((int)Math.Min(int.MaxValue,
                state.AutoClaimedExperience + gained));
        AddExperience(role, config, gained, intoBall: false);
    }

    /// <summary>判断384永久、409永久或446限时任一经验倍率特权仍在有效期。</summary>
    /// <param name="role">候选角色。</param><returns>领取经验时应用1.5倍时为真。</returns>
    internal static bool HasExperienceBoost(RoleInfo role) =>
        Active(role, 384) || Active(role, 409) || Active(role, 446);

    /// <summary>激活飞剑经验倍率特权，永久卡直接置永久，限时卡在剩余期限上顺延。</summary>
    /// <param name="role">独立角色候选。</param><param name="privilege">384、409或446。</param>
    /// <param name="days">有效天数，零表示永久。</param><param name="count">本批真实数量。</param>
    internal static void ActivateExperiencePrivilege(RoleInfo role, int privilege, int days, int count)
    {
        // 数量异常可能来自损坏存档或错误奖励，拒绝写入永久特权。
        if (count is < 1 or > 9999)
            throw new GameplayException("飞剑经验倍率特权数量无效。");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // 特权结束时间沿用存档的double秒，永久卡保持可精确展示的远端哨兵。
        double end = 253402300799;
        // 限时卡按已有剩余时间顺延，多张叠加不会损失原有效期。
        if (days > 0)
            end = Math.Max(now, role.Game.Privileges.GetValueOrDefault(privilege)?.EndTime ?? now) +
                checked(86400L * days * count);
        role.Game.Privileges[privilege] = new PrivilegeInfo
        { Id = privilege, Count = 1, EndTime = end };
    }

    /// <summary>识别提升飞剑经验球上限的获得即生效道具。</summary>
    /// <param name="id">真实物品编号。</param><returns>属于个人球或行会球上限道具时为真。</returns>
    internal static bool IsBallCapacityItem(int id) => id is >= 21502005 and <= 21502009;

    /// <summary>把经验球上限道具折算为永久容量加成，个人球与行会球分别累计。</summary>
    /// <param name="role">独立角色候选。</param><param name="id">21502005至21502009。</param>
    /// <param name="count">本批真实数量。</param>
    internal static void AddBallCapacity(RoleInfo role, int id, int count)
    {
        // 数量异常时不扩容，避免损坏存档放大成超大经验球。
        if (count is < 1 or > 9999)
            throw new GameplayException("飞剑经验球上限道具数量无效。");
        int amount = id switch
        {
            21502005 => 200, 21502006 => 300, 21502007 => 400,
            21502008 => 50, 21502009 => 100,
            _ => throw new GameplayException("该道具不增加飞剑经验球上限。")
        };
        FlyingSwordStateInfo state = role.Game.FlyingSword;
        // 个人球与行会球分开累计，行会共享经验接入时直接读取对应字段。
        if (id <= 21502007)
            state.SelfBallCapacityBonus = checked(state.SelfBallCapacityBonus + amount * count);
        else
            state.GuildBallCapacityBonus = checked(state.GuildBallCapacityBonus + amount * count);
    }

    /// <summary>在即将保存的候选中自动领取及投递每日特权邮件，不在普通缓存刷新里发奖。</summary>
    /// <param name="role">独立角色候选。</param><param name="config">固定配置。</param>
    internal static void ProcessPending(RoleInfo role, GameConfig config)
    {
        Refresh(role, config);
        FlyingSwordStateInfo state = role.Game.FlyingSword;
        if (state.Unlocked && Active(role, 385) &&
            (state.SelfBallExperience >= Current(role, config).GetProperty("selfExpBall")[0].GetInt64() +
                state.SelfBallCapacityBonus || state.OverflowExperience > 0))
            ClaimExperience(role, config, 1, automatic: true);
        if (Active(role, 408))
            MailHelper.Add(role, config, $"flying-sword:qiyu:{state.Day}", "飞剑免费奇遇",
                "飞剑特权今日奇遇令，请查收。", [new RewardInfo(1, 21292, 1)]);
    }

    /// <summary>领取已经达到的准确段位奖励，失败时奖励和位图随候选一并丢弃。</summary>
    /// <param name="role">候选角色。</param><param name="config">固定配置。</param>
    /// <param name="level">请求领取的配置段位。</param>
    internal static void ClaimLevel(RoleInfo role, GameConfig config, int level)
    {
        RequireOpen(role);
        FlyingSwordStateInfo state = role.Game.FlyingSword;
        if (!state.Unlocked || level < 0 || level > state.Level || state.AwardedLevels.Contains(level))
            throw new GameplayException("飞剑段位未达到或该奖励已领取。");
        var row = config.Entry("HiddenWeaponLvConfig", level);
        RewardHelper.Apply(role, config, RewardHelper.Read(row.GetProperty("rewards")));
        state.AwardedLevels.Add(level);
    }

    /// <summary>处理准确飞剑道具；消费由统一ItemUse入口完成。</summary>
    /// <param name="role">已扣物的候选。</param><param name="config">固定配置。</param>
    /// <param name="entry">真实物品配置。</param><param name="count">已验证使用数量。</param>
    internal static void UseConsumedItem(RoleInfo role, GameConfig config, JsonElement entry, int count)
    {
        RequireOpen(role);
        int id = entry.GetProperty("id").GetInt32();
        if (id == 21502002)
        {
            if (count != 1) throw new GameplayException("轩辕剑魄每次只能使用一件。");
            Unlock(role, config, alreadyConsumed: true);
        }
        else if (id is 21502001 or 21283 or 21284 or 21285)
        {
            var args = entry.GetProperty("useArg");
            int target = args.GetProperty("maxLv").GetInt32();
            for (int index = 0; index < count; index++)
            {
                if (target > Level(role))
                {
                    // 直升越过的段位保留手动领奖，不提前重复发放配置奖励。
                    role.Game.FlyingSword.Level = target;
                    role.Game.FlyingSword.Experience = 0;
                }
                else
                    AddExperience(role, config, args.GetProperty("exp").GetInt64(), intoBall: false);
            }
        }
        else if (id is 21267 or 21268 or 21269 or 21270 or 21282 or 21287 or
                 21502003 or 21502004 or 21502010)
        {
            int privilege = entry.GetProperty("useArg").GetInt32();
            int days = id switch { 21502003 => 10, 21502010 => 30, _ => 0 };
            // 永久特权已激活时交给统一入口回收灵符；未激活时仍限制一次只能使用一张。
            if (days == 0 && Active(role, privilege))
                throw new DuplicateItemException();
            if (days == 0 && count != 1)
                throw new GameplayException("该飞剑特权只能单次使用，物品已保留。");
            ActivateExperiencePrivilege(role, privilege, days, count);
        }
        else if (IsBallCapacityItem(id))
        {
            // 上限道具获得时已自动折算，此处只兜底异常请求，避免继续留在背包。
            AddBallCapacity(role, id, count);
        }
        else if (IsZhanPoItem(id))
        {
            // 技能书兜底使用同样只折算永久技能，避免异常请求把道具留在背包。
            LearnZhanPo(role, id - 21503000);
        }
        else
            throw new GameplayException("该道具不属于已接通的飞剑道具。");
    }

    /// <summary>识别本系统精确消费入口，避免泛开放全部83/84物品。</summary>
    /// <param name="id">物品编号。</param><returns>有完整飞剑使用规则时为真。</returns>
    internal static bool IsItem(int id) =>
        IsZhanPoItem(id) || IsBallCapacityItem(id) ||
        id is 21502001 or 21502002 or 21502003 or 21502004 or 21502010 or
            21283 or 21284 or 21285 or 21267 or 21268 or 21269 or 21270 or 21282 or 21287;

    /// <summary>识别太虚斩魄1至26级技能书，道具尾数即真实技能等级。</summary>
    /// <param name="id">真实物品编号。</param><returns>属于太虚斩魄技能书时为真。</returns>
    internal static bool IsZhanPoItem(int id) => id is >= 21503001 and <= 21503026;

    /// <summary>记录已学习太虚斩魄等级，同一技能重复获得时只升不降。</summary>
    /// <param name="role">独立角色候选。</param><param name="level">一至二十六级。</param>
    internal static void LearnZhanPo(RoleInfo role, int level)
    {
        // 超出配置范围的编号不产生技能，直接拒绝损坏请求。
        if (level is < 1 or > 26)
            throw new GameplayException("太虚斩魄等级无效。");
        // 低阶技能书不能覆盖已经学会的更高等级。
        if (level > role.Game.FlyingSword.ZhanPoLevel)
            role.Game.FlyingSword.ZhanPoLevel = level;
    }

    /// <summary>判断道具是否在获得时直接折算，不进入背包。</summary>
    /// <param name="id">真实物品编号。</param><returns>属于获得即生效的飞剑道具时为真。</returns>
    private static bool IsAutomaticItem(int id) =>
        IsZhanPoItem(id) || IsBallCapacityItem(id) || id == 21502010;

    /// <summary>检查主背包与乾坤袋中是否仍存在获得即生效的飞剑道具。</summary>
    /// <param name="role">角色事实。</param><returns>存在可兑换道具时为真。</returns>
    internal static bool HasAutomaticItems(RoleInfo role) =>
        role.Game.Items.Any(item => item.EquipSlot < 0 && item.BagType is 1 or 8 &&
            IsAutomaticItem(item.ItemId));

    /// <summary>把背包中全部获得即生效的飞剑道具折算后移除。</summary>
    /// <param name="role">独立角色候选。</param>
    internal static void ExchangeAutomaticItems(RoleInfo role)
    {
        foreach (ItemInfo item in role.Game.Items.Where(item => item.EquipSlot < 0 &&
            item.BagType is 1 or 8 && IsAutomaticItem(item.ItemId)).ToArray())
        {
            // 按真实道具类型折算，技能等级、球上限和限时特权与扣物同候选提交。
            if (IsZhanPoItem(item.ItemId))
                LearnZhanPo(role, item.ItemId - 21503000);
            else if (IsBallCapacityItem(item.ItemId))
                AddBallCapacity(role, item.ItemId, item.Count);
            else
                ActivateExperiencePrivilege(role, 446, 30, item.Count);
            BagHelper.Remove(role, item.Uid, item.Count);
        }
    }

    /// <summary>将有明确获得即用说明的物品在原奖励候选中消费，不依赖客户端再次发请求。</summary>
    /// <param name="role">奖励候选。</param><param name="config">固定配置。</param>
    /// <param name="id">准确奖励物品。</param><param name="count">确定奖励数量。</param>
    /// <returns>本次已执行获得即用。</returns>
    internal static bool ApplyAutomaticItem(RoleInfo role, GameConfig config, int id, int count)
    {
        // 太虚斩魄技能书按获得即学处理，直接转为永久技能，不进入背包。
        if (IsZhanPoItem(id))
        {
            LearnZhanPo(role, id - 21503000);
            return true;
        }
        // 30天多倍经验卡按获得即用处理，直接激活446，不占用背包。
        if (id == 21502010)
        {
            ActivateExperiencePrivilege(role, 446, 30, count);
            return true;
        }
        // 经验球上限道具获得后直接计入永久容量，不进入背包。
        if (IsBallCapacityItem(id))
        {
            AddBallCapacity(role, id, count);
            return true;
        }
        if (id is not (21283 or 21284 or 21285 or 21502003)) return false;
        UseConsumedItem(role, config, config.Entry("ItemConfig", id), count);
        return true;
    }

    /// <summary>累计跨段所需经验与本段经验，生成经验来源切割，避免以当前门槛乘段位。</summary>
    /// <param name="role">真实段位。</param><param name="config">固定配置。</param>
    /// <returns>经验来源切割，不含其他来源。</returns>
    internal static double ExperienceCutting(RoleInfo role, GameConfig config)
    {
        long sum = role.Game.FlyingSword.Experience;
        for (int level = 0; level < Level(role); level++)
            sum = checked(sum + config.Table("HiddenWeaponLvConfig")
                .GetProperty(level.ToString(CultureInfo.InvariantCulture)).GetProperty("exp").GetInt64());
        return sum * config.Table("HiddenWeaponMiscConfig").GetProperty("expExHurtRate").GetDouble() *
            (FlyingSwordAdventureHelper.Has(role, 32) ? 2 : 1);
    }

    /// <summary>重建剑位及经验属性，不重复添加奖励道具的展示属性。</summary>
    /// <param name="role">角色事实。</param><param name="config">固定配置。</param>
    /// <returns>普通面板的原始属性来源。</returns>
    internal static IEnumerable<KeyValuePair<int, double>> Attributes(RoleInfo role, GameConfig config)
    {
        yield return new(68, ExperienceCutting(role, config));
        foreach (int id in Enumerable.Range(1, 5))
            if (LevelGrowthHelper.Level(role, 208, id) > 0)
                foreach (var attr in LevelGrowthHelper.Attributes(role, LevelGrowthHelper.Current(role, config, 208, id)))
                    yield return attr;
        // 继承、固定伤害卡查询接口已有准确映射，按真实使用次数重建属性。
        yield return new(288, PermanentItemRuleHelper.FlyingSwordAttackInheritanceBonus(role) * 10000);
        yield return new(289, PermanentItemRuleHelper.FlyingSwordCuttingInheritanceBonus(role) * 10000);
        yield return new(290, PermanentItemRuleHelper.FlyingSwordFixedDamage(role));
    }

    /// <summary>读取准确特权期限，不把历史领取记录永久视为有效。</summary>
    /// <param name="role">角色事实。</param><param name="id">特权编号。</param>
    /// <returns>当前仍有效。</returns>
    internal static bool Active(RoleInfo role, int id) =>
        role.Game.Privileges.TryGetValue(id, out var state) && PrivilegeHelper.IsActive(state);

    /// <summary>按已批准本地规则验证首日开放，不沿用原服9666哨兵。</summary>
    /// <param name="role">真实个人日历。</param>
    internal static void RequireOpen(RoleInfo role)
    {
        if (role.PersonalOpenDay < 1)
            throw new GameplayException("飞剑系统尚未开放。");
    }
}
