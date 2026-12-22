using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>横扫千军使用准确134成长事实及独立效果定义，不修改固定客户端配置对象。</summary>
internal static class SweepSkillHelper
{
    internal const int Type = 134;
    internal const int PoisonEffect = 134000001;
    internal const int FrozenEffect = 134000002;

    /// <summary>识别由主分支授予的七级横扫，不开放旧表中的镜像子技能。</summary>
    /// <param name="skill">客户端技能编号。</param><returns>属于横扫千军主技能时为真。</returns>
    internal static bool IsSkill(int skill) => skill is >= 74001 and <= 74007;

    /// <summary>核对横扫技能存在且对应准确134主分支，旧子技能只提供普通伤害系数。</summary>
    /// <param name="config">固定配置缓存。</param><param name="skill">横扫主技能。</param>
    /// <returns>主技能及当前级普通子段都存在时为真。</returns>
    internal static bool ValidateSkill(GameConfig config, int skill)
    {
        if (!IsSkill(skill) ||
            !config.TryEntry("SkillsConfig", skill, out JsonElement entry) ||
            CombatEffectHelper.Number(entry, "calcType") != 6 ||
            !config.Table("SkillsConfig").TryGetProperty(
                (75100 + skill - 74000).ToString(CultureInfo.InvariantCulture), out _))
            return false;
        return true;
    }

    /// <summary>核对五个分支的持久等级及已获得技能，损坏事实不能回退为未激活。</summary>
    /// <param name="role">恢复或重算中的角色。</param><param name="config">固定配置。</param>
    internal static void Validate(RoleInfo role, GameConfig config)
    {
        for (int id = 1; id <= 5; id++)
        {
            int level = LevelGrowthHelper.Level(role, Type, id);
            if (level < 0 || level > (id == 1 ? 7 : 1))
                throw new InvalidDataException("横扫千军成长等级超出已实现配置。");
            _ = LevelGrowthHelper.Current(role, config, Type, id);
            if (id == 1 && level > 0 && !ValidateSkill(config, 74000 + level))
                throw new InvalidDataException("横扫千军已保存技能能力缺少配置。");
        }
    }

    /// <summary>创建无伤害的被动能力标记，实际触发只由真实主动命中钩子执行。</summary>
    /// <returns>每次调用独立创建的已结束脚本。</returns>
    internal static ISkillScript CreateSkillScript() => new SweepPassiveSkillScript();

    /// <summary>升级134主技能或激活四命石，免费资格必须来自配置指定官职的激活事实。</summary>
    /// <param name="role">外层保存失败时整体丢弃的独立角色候选。</param>
    /// <param name="config">固定配置。</param><param name="id">分支1主技能、2～5命石。</param>
    /// <param name="costType">原生客户端固定使用cost1。</param><returns>升级完成时为真。</returns>
    internal static bool Upgrade(RoleInfo role, GameConfig config, int id, int costType)
    {
        if (id is < 1 or > 5 || costType != 1)
            throw new GameplayException("横扫千军分支或消耗方式无效。");
        int level = LevelGrowthHelper.Level(role, Type, id);
        JsonElement levels = LevelGrowthHelper.Branches(config, Type)
            .GetProperty(id.ToString(CultureInfo.InvariantCulture));
        if (!levels.TryGetProperty(level.ToString(CultureInfo.InvariantCulture), out JsonElement current) ||
            !levels.TryGetProperty((level + 1).ToString(CultureInfo.InvariantCulture), out JsonElement next))
            throw new GameplayException("横扫千军已达当前配置上限。");
        // 免费与付费共用下一层能力校验，不能支付后才发现技能闭包不可执行。
        if (next.TryGetProperty("skills", out JsonElement skills))
            foreach (string job in new[] { "0", role.Job.ToString(CultureInfo.InvariantCulture) }.Distinct())
                if (skills.TryGetProperty(job, out JsonElement values) &&
                    values.EnumerateArray().Any(value => !SkillRegistry.CanCreate(value.GetInt32(), config)))
                    throw new GameplayException("下一层横扫技能能力尚未完整接入。");
        bool free = false;
        if (id == 1 && current.TryGetProperty("cond", out JsonElement conditions))
        {
            // 官职是免费支付路线；未激活时仍可扣灵符，不能被通用升级条件阻断。
            free = FreeCondition(role, conditions);
        }
        if (!free)
            RewardHelper.Consume(role, config, RewardHelper.Read(current.GetProperty("cost1")));
        role.Game.Counters[$"level-system:{Type}:{id}"] = checked(level + 1);
        GameplayEventHelper.OnEvent(role, config, new GameplayEvent("level-growth", Type, 1, role.MapId));
        return true;
    }

    /// <summary>按客户端外层或、内层且读取官职免费路线，只接受真实指定档激活事实。</summary>
    /// <param name="role">支付前的角色事实。</param><param name="condition">官职对象或条件组。</param>
    /// <returns>至少一个非空路线全部满足时为真。</returns>
    private static bool FreeCondition(RoleInfo role, JsonElement condition)
    {
        if (condition.ValueKind == JsonValueKind.Object)
            return CombatEffectHelper.Number(condition, "type") == 47 &&
                OfficeHelper.IsActive(role, CombatEffectHelper.Number(condition, "upLv"));
        if (condition.ValueKind != JsonValueKind.Array || condition.GetArrayLength() == 0)
            return false;
        return condition[0].ValueKind == JsonValueKind.Array
            ? condition.EnumerateArray().Any(group => group.ValueKind == JsonValueKind.Array &&
                group.GetArrayLength() > 0 && group.EnumerateArray().All(value => FreeCondition(role, value)))
            : condition.EnumerateArray().All(value => FreeCondition(role, value));
    }

    /// <summary>为独立横扫毒、冰冻合并运行时配置副本，原解包JSON及已有定义保持只读。</summary>
    /// <param name="original">EffectsConfig原始根节点。</param>
    /// <returns>附带两个本地效果的独立根节点。</returns>
    internal static JsonElement OverlayEffects(JsonElement original)
    {
        using MemoryStream output = new();
        using (Utf8JsonWriter writer = new(output))
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in original.EnumerateObject())
            {
                if (property.Name is "134000001" or "134000002")
                    throw new InvalidDataException("横扫本地效果编号与固定配置冲突。");
                property.WriteTo(writer);
            }
            WriteEffect(writer, PoisonEffect, 1, 3000, 1000, false);
            WriteEffect(writer, FrozenEffect, 4, 1000, 0, true);
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(output.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>写入一项本地效果，毒按职业攻击下限快照计算，冰冻使用真实Frozen状态。</summary>
    /// <param name="writer">配置副本写入器。</param><param name="id">独立效果编号及组。</param>
    /// <param name="type">真实客户端效果类型。</param><param name="duration">持续毫秒。</param>
    /// <param name="interval">周期毫秒，零表示没有周期。</param><param name="frozen">是否为冰冻控制。</param>
    private static void WriteEffect(Utf8JsonWriter writer, int id, int type, int duration, int interval, bool frozen)
    {
        writer.WritePropertyName(id.ToString(CultureInfo.InvariantCulture));
        writer.WriteStartObject();
        writer.WriteNumber("id", id);
        writer.WriteNumber("group", id);
        writer.WriteNumber("type", type);
        writer.WriteNumber("duration", duration);
        writer.WriteNumber("interval", interval);
        writer.WriteNumber("overlayType", 0);
        writer.WriteNumber("isBuff", 0);
        writer.WriteNumber("probabilityBuff", 10000);
        writer.WritePropertyName("args");
        writer.WriteStartObject();
        if (frozen)
            writer.WriteNumber("i", 9);
        else
        {
            // 165在现有公式中按施法职业映射4/6/8，不误使战士和法师读取道术。
            writer.WriteNumber("i", 0);
            writer.WriteNumber("a", .05);
            writer.WriteNumber("b", 165);
            writer.WriteNumber("c", 0);
            writer.WriteNumber("mianyitype", 24);
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>只声明技能来源，不让旧calc6组合再执行普通及三倍两个镜像伤害分支。</summary>
    private sealed class SweepPassiveSkillScript : ISkillScript
    {
        /// <summary>横扫专属钩子无延时脚本，始终已结束。</summary>
        public bool IsFinished => true;

        /// <summary>学习被动不产生主动施放动作。</summary>
        /// <param name="context">能力来源快照。</param><returns>空动作列表。</returns>
        public IReadOnlyList<SkillAction> Start(SkillContext context) => [];

        /// <summary>横扫无独立脚本时钟。</summary>
        /// <param name="context">能力来源快照。</param><returns>空动作列表。</returns>
        public IReadOnlyList<SkillAction> Tick(SkillContext context) => [];

        /// <summary>真实命中由统一专属钩子处理，不从普通被动事件重复结算。</summary>
        /// <param name="context">能力来源快照。</param><param name="skillEvent">当前结算事件。</param>
        /// <returns>空动作列表。</returns>
        public IReadOnlyList<SkillAction> OnEvent(SkillContext context, SkillEvent skillEvent) => [];

        /// <summary>能力标记没有需要清理的临时实体。</summary>
        /// <param name="context">能力来源快照。</param><returns>空动作列表。</returns>
        public IReadOnlyList<SkillAction> Stop(SkillContext context) => [];
    }
}
