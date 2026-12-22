using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>只为具备闭包执行能力的客户端技能创建一次性脚本。</summary>
internal static class SkillRegistry
{
    private static readonly HashSet<int> CompositeSkills =
        [81130000, 185130000, 86010000, 86020000, 85020000, 88010000, 185050000,
            87050000, 184090000, 88090000, 186110000, 185140000, 50054000, 50055000];

    /// <summary>以真实技能编号和固定配置创建独立实例。</summary>
    /// <param name="skillId">客户端技能编号。</param><param name="config">已加载固定配置。</param>
    /// <returns>新实例；能力闭包不完整时返回null。</returns>
    public static ISkillScript? Create(int skillId, GameConfig config)
    {
        if (AstrolabeHelper.IsCombatSkill(skillId))
            return new AstrolabeCombatSkillScript();
        // 横扫由真实主动命中钩子执行，旧组合技能的镜像子段不能再结算一次。
        if (SweepSkillHelper.IsSkill(skillId))
            return SweepSkillHelper.ValidateSkill(config, skillId) ? SweepSkillHelper.CreateSkillScript() : null;
        // 原石有独立吸怪与生命锁链执行器，不能误走施法者突进或空type6效果。
        if (ThanosSkillHelper.IsSkill(skillId))
            return ThanosSkillHelper.Create(config, skillId);
        if (CelestialDharmakayaCombatHelper.IsSkill(config, skillId))
            return CelestialDharmakayaCombatHelper.Create(config, skillId);
        if (!CanCreate(skillId, config))
            return null;
        return skillId switch
        {
            82051000 => new WR_82051000(),
            87080000 => new TS_87080000(),
            83160000 => new WR_83160000(),
            82160000 => new WR_82160000(),
            81160000 => new WR_81160000(),
            81130000 => new WR_81130000(),
            185130000 => new WZ_185130000(),
            84130000 => new WZ_84130000(),
            184130000 => new WZ_184130000(),
            89060000 => new TS_89060000(),
            189060000 => new TS_189060000(),
            87050000 => new TS_87050000(),
            88090000 => new TS_88090000(),
            88010000 => new TS_88010000(),
            20150000 or 20150001 or 20150002 => new CM_20150000(),
            86120000 => new WZ_86120000(),
            89120000 => new TS_89120000(),
            82120000 or 85120000 or 186120000 or 189120000 => new NearDeathSkillScript(),
            _ when ConfiguredSkillScript.Int(config.Entry("SkillsConfig", skillId), "teleport") > 0
                => new TeleportSkillScript(),
            _ when CompositeSkills.Contains(skillId) => new CompositeSkillScript(),
            _ => new ConfiguredSkillScript()
        };
    }

    /// <summary>递归核对真实依赖闭包；未知机制、循环、缺表或缺技能均拒绝脚本路径。</summary>
    /// <param name="skillId">根技能编号。</param><param name="config">固定技能配置。</param>
    /// <returns>闭包内每个技能都由已实现机制支持时为true。</returns>
    public static bool CanCreate(int skillId, GameConfig config)
    {
        try
        {
            if (AstrolabeHelper.IsCombatSkill(skillId))
                return config.TryEntry("SkillsConfig", skillId, out _);
            if (SweepSkillHelper.IsSkill(skillId))
                return SweepSkillHelper.ValidateSkill(config, skillId);
            if (ThanosSkillHelper.IsSkill(skillId))
                return ThanosSkillHelper.ValidateSkillClosure(config, skillId);
            if (CelestialDharmakayaCombatHelper.IsSkill(config, skillId))
                return CelestialDharmakayaCombatHelper.ValidateSkillClosure(config, skillId);
            if (AscensionRoadSkillHelper.IsSpecialSkill(config, skillId))
                return AscensionRoadSkillHelper.ValidateSkillClosure(config, skillId);
            return Check(skillId, config, [], 0);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or
                                           FormatException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>验证一层技能及其所有递归子编号。</summary>
    /// <param name="skillId">当前编号。</param><param name="config">配置。</param>
    /// <param name="visited">当前递归路径。</param><param name="depth">零起递归深度。</param>
    /// <returns>机制及依赖完整时为true。</returns>
    private static bool Check(int skillId, GameConfig config, HashSet<int> visited, int depth)
    {
        if (depth >= 8 || skillId <= 0 || !visited.Add(skillId))
            return false;
        JsonElement table = config.Table("SkillsConfig");
        if (!table.TryGetProperty(skillId.ToString(CultureInfo.InvariantCulture), out JsonElement entry))
            return false;
        // 客户端SkillData缺省Normal=1，召唤AI普攻也会省略calcType，不能按缺配置拒绝。
        int calcType = ConfiguredSkillScript.Int(entry, "calcType", 1);
        // 普通/倍率/召唤伤害由同一个原子战斗路径结算；args允许真实客户端缺省。
        bool supported = calcType is 0 or 1 or 5 or 9 or 11 ||
                         calcType == 16 && skillId is 16001001 or 16004001 or
                             16401001 or 16402001 or 16403001 or 16404001 or
                             16405001 or 16406001 or 16407001 or 16408001 or 16501001 ||
                         skillId is 84130000 or 184130000 or 1995000 or
                             20150000 or 20150001 or 20150002 ||
                         calcType == 2 && skillId is 82051000 or 87080000 ||
                         calcType == 12 && skillId == 84141000;
        if (calcType == 6)
            supported = CompositeSkills.Contains(skillId);
        if (skillId == 83160000 || skillId == 82160000 || skillId == 81160000 || skillId == 10090000)
            supported = calcType is 0 or 1;
        if (!supported)
            return false;
        // 固定客户端使用三个s的passsiveSkills；定向被动同样属于能力依赖。
        foreach (string field in new[] { "otherSkills", "passsiveSkills" })
        {
            if (!entry.TryGetProperty(field, out JsonElement children))
                continue;
            if (children.ValueKind != JsonValueKind.Array)
                return false;
            foreach (JsonElement child in children.EnumerateArray())
            {
                if (!child.TryGetInt32(out int childId) || !Check(childId, config, new(visited), depth + 1))
                    return false;
            }
        }
        return true;
    }
}
