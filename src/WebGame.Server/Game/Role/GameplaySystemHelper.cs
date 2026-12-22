using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>仅开放本批已有业务处理的系统，使用客户端的等级、转生、所属日历与表现条件。</summary>
internal static class GameplaySystemHelper
{
    /// <summary>按固定配置核对所需系统，不将未知活动或高级玩法批量置为开启。</summary>
    /// <param name="role">候选角色及个人日历。</param><param name="config">只读配置及全服例外日历。</param>
    public static void Refresh(RoleInfo role, GameConfig config)
    {
        HashSet<int> required = [1054, 1143, 277, 643, 944, 558, 247, 424, 468, 958,
            656, 664, 704, 705, 706, 788, 990, 996, 1004, 1064, 1097, 1098, 1099,
            679, 708, 700, 714, 752, 730, 715, 991, 1070, 1081, 1063, 1065, 1079,
            602, 648, 653, 655, 662, 672, 677, 680, 702, 707, 708, 709, 719, 726,
            274, 727, 728, 729, 746, 748, 753, 754, 755, 756, 757, 758, 759, 760, 761,
            226, 710, 807, 936, 937, 938, 1008, 1120,
            744, 723, 854, 892, 878, 955, 940, 988, 742, 942, 1091, 1092,
            // 装备槽位657/852依赖角色开放状态，缺少刷新会使客户端显示入口却无法穿戴。
            // 645为刀荡乾坤，漏加会让客户端入口可点但激活被服务端拒绝。
            // 910为加官进爵，遗漏会让27/94原生入口始终关闭。
            642, 645, 657, 696, 733, 852, 910];
        // 变强攻略子系统必须走同一套大陆、个人日历、装备及任务门槛，不能仅因handler存在而开放。
        required.UnionWith(LevelGrowthHelper.Systems.Values);
        foreach (JsonProperty map in config.Table("EquipTreasuryMapConfig").EnumerateObject())
            if (map.Value.TryGetProperty("sysId", out JsonElement id))
                required.Add(id.GetInt32());
        JsonElement systems = config.Table("OpenSystemConfig");
        foreach (int id in required)
        {
            if (!systems.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out JsonElement system))
                continue;
            // 穿戴门槛和互斥入口会改变；只重建本模块负责的编号，不保留已经失效的入口。
            if (MeetsConditions(role, config, system, []))
                role.Game.OpenSystems.Add(id);
            else
                role.Game.OpenSystems.Remove(id);
        }
    }

    /// <summary>仅判断已知开启字段，未知有值条件保持关闭，避免跳过任务或平台资格。</summary>
    /// <param name="role">角色事实及个人日历。</param><param name="config">固定全服日历。</param>
    /// <param name="entry">OpenSystemConfig原始条目。</param><param name="path">当前互斥检查路径，防止坏配置递归。</param>
    /// <returns>所有已配置条件均可验证且通过。</returns>
    private static bool MeetsConditions(RoleInfo role, GameConfig config, JsonElement entry, HashSet<int> path)
    {
        int systemId = Number(entry, "id");
        // 经确认的本地服入口均从个人第一日开放，原服9666与分服白名单不适用。
        if (systemId is 878 or 955)
            return role.PersonalOpenDay >= 1;
        if (!path.Add(systemId))
            return false;
        int mutualId = Number(entry, "mutualId");
        if (mutualId > 0 && config.Table("OpenSystemConfig").TryGetProperty(
                mutualId.ToString(CultureInfo.InvariantCulture), out JsonElement mutual) &&
            Number(mutual, "mutualId") != systemId &&
            MeetsConditions(role, config, mutual, new HashSet<int>(path)))
            return false;
        // 前后端共用明确例外编号；普通成长入口不因晚建角直接跳过前期阶段。
        int day = GameplayCalendarHelper.SystemOpenDay(role, config, systemId);
        // 固定主包checkSysOpen2是独立或条件，先于普通等级及judge检查。
        if (AlternativeSatisfied(role, config, entry, day))
            return true;
        bool upper = Number(entry, "than") != 0;
        if (Number(entry, "judge") == 1 ||
            !Compare(ExpHelper.DisplayLevel(role), Number(entry, "openlevel"), upper) ||
            !Compare(role.Game.RebirthLevel + (long)role.Game.ExtraRebirthLevel, Number(entry, "openzs"), upper) ||
            !Compare(day, Number(entry, "openday"), upper) ||
            Number(entry, "closeDay") > 0 && day <= Number(entry, "closeDay") ||
            Number(entry, "opendayEnd") > 0 && day >= Number(entry, "opendayEnd"))
            return false;
        // OpenSystem.checkChangeJob只检查实际分支；mainTaskIndex则等待指定成就已领取。
        if (Number(entry, "isChangeJob") != 0 && role.Game.SubJob == 0)
            return false;
        int achievementIndex = Number(entry, "mainTaskIndex");
        if (achievementIndex > 0)
        {
            if (!config.TryEntry("AchievementTaskConfig", achievementIndex, out _) ||
                !role.Game.Claims.Contains("task:AchievementTaskConfig/" + achievementIndex))
                return false;
        }
        // 阶段入口改按角色个人开服日；平台、合服及特殊活动资格仍需权威事实，不能猜测后开放。
        foreach (string field in new[] { "taskId", "task", "preSysId", "recharge", "vipLevel",
                     "pf", "mainTask", "mergeSerDay", "idType", "serverCheck", "rangeSid",
                     "serverLimit", "hideServer", "hideLoginType", "wdParams", "crossMinOpenDay",
                     "fightServerMinDay", "openServers", "closeTaskId", "openTaskId", "actWuShenIds",
                     "landPreheatId", "actId" })
            if (HasValue(entry, field))
                return false;
        if (entry.TryGetProperty("propLimitInfo", out JsonElement limits))
        {
            if (limits.ValueKind != JsonValueKind.Array)
                return false;
            try { BagHelper.CheckPropertyConditions(role, limits, config); }
            catch (GameplayException) { return false; }
        }
        if (entry.TryGetProperty("taskLimit", out JsonElement tasks) &&
            !TasksReceived(role, config, tasks))
            return false;
        if (entry.TryGetProperty("roleEquipRank", out JsonElement ranks) &&
            (ranks.ValueKind != JsonValueKind.Array || ranks.EnumerateArray().Any(row =>
                row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 3 ||
                row[0].GetInt32() != 0 ||
                GameplayConditionHelper.EquippedRank(role, config, row[1].GetInt32()) < row[2].GetInt32())))
            return false;
        if (entry.TryGetProperty("levelTypeLimit", out JsonElement levels) &&
            (levels.ValueKind != JsonValueKind.Array || levels.EnumerateArray().Any(row =>
                row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 3 ||
                GameplayConditionHelper.Level(role, row[0].GetInt32(), row[1].GetInt32()) < row[2].GetInt32())))
            return false;
        if (entry.TryGetProperty("chapterIds", out JsonElement chapters) && !ChaptersReceived(role, config, chapters))
            return false;
        return true;
    }

    /// <summary>恢复客户端的备用开启路径；个人天数、指定章节与大陆领取条件同时满足才放行。</summary>
    /// <param name="role">真实角色。</param><param name="config">固定配置。</param>
    /// <param name="entry">系统条目。</param><param name="day">该系统所属日历。</param><returns>备用路径已配置且满足。</returns>
    private static bool AlternativeSatisfied(RoleInfo role, GameConfig config, JsonElement entry, int day)
    {
        if (!HasValue(entry, "openday2") && !HasValue(entry, "chapterIds2") && !HasValue(entry, "land"))
            return false;
        if (day < Number(entry, "openday2") ||
            entry.TryGetProperty("chapterIds2", out JsonElement chapters) && !ChaptersReceived(role, config, chapters))
            return false;
        int land = Number(entry, "land");
        return land <= 0 || TaskConfigCache.For(config).Records.Any(task =>
            task.Family == "system" && task.Variant == "h5" && task.Group == 92 && task.Id == land &&
            Received(role, task));
    }

    /// <summary>按真实GodsTransformTaskConfig查询章节；客户端isFinish只认已经领取，不认待领取。</summary>
    /// <param name="role">角色领取事实。</param><param name="config">固定任务目录。</param>
    /// <param name="chapters">章号与任务号列表，任务号零表示全章。</param><returns>全部指定任务已经领取。</returns>
    private static bool ChaptersReceived(RoleInfo role, GameConfig config, JsonElement chapters)
    {
        if (chapters.ValueKind != JsonValueKind.Array)
            return false;
        foreach (JsonElement row in chapters.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 2)
                return false;
            int chapter = row[0].GetInt32(), id = row[1].GetInt32();
            TaskDefinition[] tasks = TaskConfigCache.For(config).MainTasks.Values.Where(task =>
                task.Chapter == chapter && (id == 0 || task.Id == id)).ToArray();
            // 不存在的任务引用不能通过空集合的全部满足判定。
            if (tasks.Length == 0 || tasks.Any(task => !Received(role, task)))
                return false;
        }
        return true;
    }

    /// <summary>按客户端UserTask.isReceive验证系统任务复合键，避免完成但未领时提前开启后续玩法。</summary>
    /// <param name="role">角色事实。</param><param name="config">任务目录。</param>
    /// <param name="triples">taskType/index/id列表。</param><returns>每项任务已领取。</returns>
    private static bool TasksReceived(RoleInfo role, GameConfig config, JsonElement triples)
    {
        if (triples.ValueKind != JsonValueKind.Array)
            return false;
        foreach (JsonElement triple in triples.EnumerateArray())
        {
            if (triple.ValueKind != JsonValueKind.Array || triple.GetArrayLength() != 3 ||
                TaskConfigCache.For(config).Find(
                    $"SystemTypeTaskConfig/{triple[0].GetInt32()}/{triple[1].GetInt32()}/{triple[2].GetInt32()}")
                    is not TaskDefinition task || !Received(role, task))
                return false;
        }
        return true;
    }

    /// <summary>从同一份领取事实读取任务是否已领，不创建额外前置标记。</summary>
    /// <param name="role">角色事实。</param><param name="task">准确任务。</param><returns>已领取时为真。</returns>
    private static bool Received(RoleInfo role, TaskDefinition task) =>
        role.Game.Claims.Contains(TaskHelper.ClaimKey(task)) ||
        role.Game.Tasks.TryGetValue(task.Key, out TaskInfo? state) && state.State >= 2;

    /// <summary>按客户端than恢复上下界比较。</summary>
    /// <param name="actual">实际值。</param><param name="expected">门槛。</param>
    /// <param name="upper">是否采用小于等于。</param><returns>比较结果。</returns>
    private static bool Compare(long actual, int expected, bool upper) => upper ? actual <= expected : actual >= expected;

    /// <summary>判断未解释字段是否含有真实条件，空数组与零不阻塞入口。</summary>
    /// <param name="entry">系统原始条目。</param><param name="name">字段。</param><returns>存在有意义的值时为真。</returns>
    private static bool HasValue(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null &&
        (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 0) &&
        (value.ValueKind != JsonValueKind.Number || value.GetDouble() != 0) &&
        (value.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(value.GetString()));

    /// <summary>读取开启条件的缺省零值。</summary>
    /// <param name="entry">原始配置。</param><param name="name">条件字段。</param><returns>已配置整数或零。</returns>
    private static int Number(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out JsonElement value) ? value.GetInt32() : 0;
}
