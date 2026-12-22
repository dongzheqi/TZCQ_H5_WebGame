using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>按固定ExpConfig推进经验；直接升等级的道具保留当前余经验。</summary>
internal static class ExpHelper
{
    /// <summary>组合普通等级与最终等级道具的独立增量，不改变升级经验门槛。</summary>
    /// <param name="role">可信角色快照。</param><returns>客户端展示及地图条件使用的最终等级。</returns>
    public static int DisplayLevel(RoleInfo role) => checked(role.Level + ExtraLevels(role));

    /// <summary>合成永久最终等级与当前穿戴等级贡献，移除装备后立即撤销后者。</summary>
    /// <param name="role">已恢复临时等级来源的角色。</param><returns>原生0/92的总额外等级。</returns>
    public static int ExtraLevels(RoleInfo role) =>
        checked(role.Game.ExtraLevel + role.Game.EngravingExtraLevel);

    /// <summary>增加经验并逐级消耗门槛，支持单次奖励跨多级。</summary>
    /// <param name="role">事务内独立角色。</param><param name="config">固定配置缓存。</param>
    /// <param name="amount">非负经验；仅本次事务累计的新增量用于客户端提示。</param>
    public static void Add(RoleInfo role, GameConfig config, long amount)
    {
        if (amount < 0 || amount > BagHelper.MaximumExactInteger ||
            role.Exp < 0 || role.Exp > BagHelper.MaximumExactInteger - amount ||
            role.Game.ExperienceGain > BagHelper.MaximumExactInteger - amount)
            throw new GameplayException("经验值超出可精确同步的范围。");
        JsonElement table = config.Table("ExpConfig");
        int level = role.Level;
        long experience = role.Exp + amount;
        while (table.TryGetProperty(level.ToString(CultureInfo.InvariantCulture), out JsonElement current))
        {
            long threshold = current.GetProperty("exp").GetInt64();
            if (threshold <= 0)
                throw new InvalidDataException("升级经验门槛必须大于零。");
            if (experience < threshold || !table.TryGetProperty(
                (level + 1).ToString(CultureInfo.InvariantCulture), out _))
                break;
            experience -= threshold;
            level++;
        }
        if (!table.TryGetProperty(level.ToString(CultureInfo.InvariantCulture), out _))
            throw new InvalidDataException("角色等级没有对应经验配置。");
        int previous = role.Level;
        role.Level = level;
        role.Exp = experience;
        role.Game.ExperienceGain += amount;
        if (level != previous)
            GameplayEventHelper.OnEvent(role, config, new GameplayEvent("level", level, level - previous, role.MapId));
    }

    /// <summary>只读判断本次经验是否触发普通等级提升，不修改角色或触发事件。</summary>
    /// <param name="role">当前可信角色。</param>
    /// <param name="config">固定配置缓存。</param>
    /// <param name="amount">本次计划增加的非负经验。</param>
    /// <returns>经验足以跨过至少一级门槛时为真；参数越界时返回真交由Add抛出。</returns>
    public static bool WillLevelUp(RoleInfo role, GameConfig config, long amount)
    {
        // 参数越界或经验溢出时交给Add统一校验并抛错。
        if (amount < 0 || amount > BagHelper.MaximumExactInteger ||
            role.Exp < 0 || role.Exp > BagHelper.MaximumExactInteger - amount)
            return true;
        JsonElement table = config.Table("ExpConfig");
        int level = role.Level;
        long experience = role.Exp + amount;
        while (table.TryGetProperty(level.ToString(CultureInfo.InvariantCulture), out JsonElement current))
        {
            long threshold = current.GetProperty("exp").GetInt64();
            // 门槛非法或下一级不存在时与Add保持相同停止语义。
            if (threshold <= 0 || experience < threshold ||
                !table.TryGetProperty((level + 1).ToString(CultureInfo.InvariantCulture), out _))
                break;
            experience -= threshold;
            level++;
        }
        // 跨过任意一级就需要走完整升级提交。
        return level > role.Level;
    }

    /// <summary>只改变等级并验证目标存在，不清空或折算角色已有余经验。</summary>
    /// <param name="role">事务内独立角色。</param><param name="config">固定配置。</param>
    /// <param name="target">不低于当前等级的目标等级。</param>
    public static void SetLevel(RoleInfo role, GameConfig config, int target)
    {
        if (target < role.Level || !config.Table("ExpConfig").TryGetProperty(
            target.ToString(CultureInfo.InvariantCulture), out _))
            throw new GameplayException("目标等级超出当前配置。");
        int before = role.Level;
        role.Level = target;
        if (target != before)
            GameplayEventHelper.OnEvent(role, config, new GameplayEvent("level", target, target - before, role.MapId));
    }
}
