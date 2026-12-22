using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>按固定客户端检查普通地图条件，并将首次转职秘境交给专属资格校验。</summary>
internal static class MapEntryHelper
{
    /// <summary>列出1/68入口的静态约束；首次转职秘境使用专属规则，其他私有副本保持关闭。</summary>
    /// <param name="config">固定客户端配置。</param><param name="map">已载入阻挡及区域的副本场景组合。</param>
    /// <returns>不能直接进入的原因；空数组表示存在可验证的普通条件分支。</returns>
    public static string[] GetBlockers(GameConfig config, SceneInfo map)
    {
        // 长城36图以本地规则承载cross并使用固化入口；真实成长条件仍在请求时验证。
        if (SwordWallHelper.IsMap(map.InstanceId, map.SceneId))
            return [];
        // 三职业秘境走已有专属校验；不能被普通公开地图规则挡住，也不能放开其他私有副本。
        if (ChangeJobMapHelper.IsMap(map.InstanceId, map.SceneId))
            return ChangeJobMapHelper.GetBlockers(map);
        List<string> blockers = [];
        if (map.InstanceType is not (0 or 20) &&
            !(map.InstanceType == 51 && YaochiFairylandHelper.IsMap(map.InstanceId, map.SceneId)))
            blockers.Add($"副本类型 {map.InstanceType} 需要专用进入及结算流程");
        if (Int(map.InstanceDefinition, "isPublic") != 1)
            blockers.Add("非公开副本需要独立实例及归属");
        if (Int(map.InstanceDefinition, "cross") != 0)
            blockers.Add("跨服副本需要跨服入口");
        // 有可通行格但无born0的普通公开图改由中心连通区随机落点进入；完全无通行格的图仍保持关闭。
        if (!map.HasDefaultBorn && !map.HasWalkableCell && !MonsterWarrantHelper.IsMap(config, map))
            blockers.Add("没有已确认且可通行的 born0");
        // 两套区服条件均保留，真正使用哪套由角色区服在请求时决定。
        List<string> conditionErrors = [];
        bool hasSupportedGroup = false;
        foreach (string name in new[] { "cond", "condServer" })
        {
            if (!map.Definition.TryGetProperty(name, out JsonElement groups) ||
                groups.ValueKind != JsonValueKind.Array)
                continue;
            foreach (JsonElement group in groups.EnumerateArray())
            {
                string? error = UnsupportedGroup(group);
                if (error is null) hasSupportedGroup = true;
                else conditionErrors.Add(error);
            }
        }
        if (!hasSupportedGroup)
        {
            if (conditionErrors.Count == 0) blockers.Add("没有有效的场景进入条件组");
            else blockers.AddRange(conditionErrors);
        }
        return blockers.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>在没有born0的地图上从中心连通区随机选择可通行落点，避免进入封闭区域。</summary>
    /// <param name="map">已加载的副本场景。</param>
    /// <returns>可通行网格坐标。</returns>
    /// <exception cref="GameplayException">地图没有任何从中心可达的通行格。</exception>
    internal static (int X, int Y) RandomEntry(SceneInfo map)
    {
        List<(int X, int Y)> reachable = MonsterWarrantHelper.ReachableMapCells(map);
        if (reachable.Count == 0)
            throw new GameplayException($"地图 {map.InstanceId}/{map.SceneId} 没有可通行落点。");
        return reachable[Random.Shared.Next(reachable.Count)];
    }

    /// <summary>验证原始条件组；普通地图递归检查前置，首次转职秘境另核职业、试炼与祭司事实。</summary>
    /// <param name="config">固定客户端配置。</param><param name="role">当前权威角色快照。</param>
    /// <param name="map">准确副本场景组合。</param><param name="conditionIndex">客户端传入的1-based组号。</param>
    /// <exception cref="GameplayException">条件未满足或依赖的玩法尚未恢复。</exception>
    public static void ValidateEntry(GameConfig config, RoleInfo role, SceneInfo map, int conditionIndex)
    {
        if (SwordWallHelper.IsMap(map.InstanceId, map.SceneId))
        {
            SwordWallHelper.ValidateEntry(role, config, map, conditionIndex);
            return;
        }
        // 专属入口核对职业和前置事实，实际NPC仍由切图处理器按区域配置核对。
        if (ChangeJobMapHelper.IsMap(map.InstanceId, map.SceneId))
        {
            ChangeJobMapHelper.ValidateEntry(role, config, map, conditionIndex, 0);
            return;
        }
        string[] blockers = GetBlockers(config, map);
        if (blockers.Length != 0)
            throw new GameplayException("该地图不能普通传送：" + string.Join("；", blockers));
        JsonElement groups = Conditions(map.Definition, role.ServerId);
        if (groups.ValueKind != JsonValueKind.Array || conditionIndex <= 0 ||
            conditionIndex > groups.GetArrayLength())
            throw new GameplayException("地图进入条件组无效。");
        string? error = GroupError(config, role, groups[conditionIndex - 1]);
        if (error is not null)
            throw new GameplayException(error);
        // preScenes是资格前置，不是角色必须正站在前一张地图；客户端使用visited防止配置环。
        ValidatePreScenes(config, role, map.SceneId, map.Definition, []);
    }

    /// <summary>本服承载的火龙地图复用准确条件与前置，不沿用跨服组网及公共性阻断。</summary>
    /// <param name="config">固定配置。</param><param name="role">真实角色。</param>
    /// <param name="map">目标地图。</param><param name="conditionIndex">一开始的组号；零自动选择任一满足组。</param>
    public static void ValidateDragonEntry(GameConfig config, RoleInfo role, SceneInfo map, int conditionIndex)
    {
        JsonElement groups = Conditions(map.Definition, role.ServerId);
        if (groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength() == 0 ||
            conditionIndex < 0 || conditionIndex > groups.GetArrayLength())
            throw new GameplayException("地图进入条件组无效。");
        bool passed = conditionIndex == 0
            ? groups.EnumerateArray().Any(group => GameplayConditionHelper.Satisfied(role, config, group))
            : GameplayConditionHelper.Satisfied(role, config, groups[conditionIndex - 1]);
        if (!passed) throw new GameplayException("尚未满足当前地图的进入条件。");
        ValidatePreScenes(config, role, map.SceneId, map.Definition, []);
    }

    /// <summary>按客户端preScenes语义要求每个前置场景至少有一组条件成立。</summary>
    /// <param name="config">只读配置。</param><param name="role">权威角色。</param>
    /// <param name="sceneId">当前递归场景。</param><param name="definition">该场景配置。</param>
    /// <param name="visited">已检查的场景集合。</param>
    private static void ValidatePreScenes(GameConfig config, RoleInfo role, int sceneId,
        JsonElement definition, HashSet<int> visited)
    {
        if (!visited.Add(sceneId) || !definition.TryGetProperty("preScenes", out JsonElement previous))
            return;
        if (previous.ValueKind != JsonValueKind.Array)
            throw new GameplayException("地图前置场景配置无效。");
        foreach (JsonElement value in previous.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int id))
                throw new GameplayException("地图前置场景编号无效。");
            if (id == 0)
                continue;
            if (!config.TryEntry("ScenesConfig", id,
                    out JsonElement parent))
                throw new GameplayException($"前置场景 {id} 配置缺失。");
            ValidatePreScenes(config, role, id, parent, visited);
            JsonElement groups = Conditions(parent, role.ServerId);
            string? reason = "没有有效进入条件";
            bool passed = false;
            if (groups.ValueKind == JsonValueKind.Array)
                foreach (JsonElement group in groups.EnumerateArray())
                {
                    reason = GroupError(config, role, group);
                    if (reason is null) { passed = true; break; }
                }
            if (!passed)
                throw new GameplayException($"前置场景 {id} 条件未满足：{reason}");
        }
    }

    /// <summary>仅在serverLimit命中且condServer非空时选择区服专用条件。</summary>
    /// <param name="definition">原始场景配置。</param><param name="serverId">当前角色区服。</param>
    /// <returns>保留原始数组下标的条件组。</returns>
    private static JsonElement Conditions(JsonElement definition, int serverId)
    {
        if (definition.TryGetProperty("serverLimit", out JsonElement limit) &&
            limit.ValueKind == JsonValueKind.String &&
            definition.TryGetProperty("condServer", out JsonElement special) &&
            special.ValueKind == JsonValueKind.Array && special.GetArrayLength() > 0)
        {
            foreach (string range in (limit.GetString() ?? "").Split(','))
            {
                string[] bounds = range.Split('-');
                if (int.TryParse(bounds[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int first) &&
                    (bounds.Length == 1 && serverId == first ||
                     bounds.Length == 2 && int.TryParse(bounds[1], NumberStyles.Integer,
                         CultureInfo.InvariantCulture, out int last) && serverId >= first && serverId <= last))
                    return special;
            }
        }
        return definition.TryGetProperty("cond", out JsonElement normal) ? normal : default;
    }

    /// <summary>识别整组条件能否由当前持久事实可靠验证，日条件严格要求整数，不把空组视为无条件通过。</summary>
    /// <param name="group">原始组。</param><returns>不支持原因，或null表示可检查。</returns>
    private static string? UnsupportedGroup(JsonElement group)
    {
        if (group.ValueKind != JsonValueKind.Array || group.GetArrayLength() == 0 ||
            group[0].ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return "场景进入条件组为空";
        foreach (JsonElement condition in group.EnumerateArray())
        {
            if (condition.ValueKind == JsonValueKind.Null) continue;
            int type = Int(condition, "type");
            if (type is not (1 or 3 or 18 or 21 or 26 or 27 or 28 or 40 or 42 or 45 or 48 or 49 or 50 or 51 or 54 or 55 or 57 or 60 or 65 or 66 or 67 or 68 or 71 or 72 or 74 or 75))
                return type == 4 ? "入口消耗尚未接入切图事务" : $"进入条件类型 {type} 尚未接入";
            if (type == 3 && (!TryInteger(condition, "value", out int openDay) || openDay < 0))
                return "进入开服日条件配置无效";
            if (type == 28 &&
                (!condition.TryGetProperty("dayRange", out JsonElement range) ||
                 range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2 ||
                 range[0].ValueKind != JsonValueKind.Number ||
                 range[1].ValueKind != JsonValueKind.Number ||
                 !range[0].TryGetInt32(out int firstDay) ||
                 !range[1].TryGetInt32(out int lastDay) ||
                 firstDay < 0 || lastDay < firstDay))
                return "进入开服日区间配置无效";
            if (type is 21 or 27)
            {
                if (!condition.TryGetProperty("limit", out JsonElement limits) ||
                    limits.ValueKind != JsonValueKind.Array)
                    return "进入属性条件配置无效";
                foreach (JsonElement limit in limits.EnumerateArray())
                {
                    if (limit.ValueKind == JsonValueKind.Null) continue;
                    if (limit.ValueKind != JsonValueKind.Object ||
                        !limit.TryGetProperty("id", out JsonElement identifier) ||
                        identifier.ValueKind != JsonValueKind.Number || !identifier.TryGetInt32(out _))
                        return "进入属性编号配置无效";
                    int id = Int(limit, "id");
                    // 33/165与当前Appearance发送的真实值一致；其他成长属性不能冒充等级。
                    if (type == 21 && id is not (12 or 14 or 29 or 33 or 46 or 165 or 169 or 171))
                        return $"角色表现属性 {id} 的成长系统尚未接入";
                    string comparison = Text(limit, "type");
                    if (comparison is not ("" or ">" or ">=" or "<" or "<=" or "==" or "!=") ||
                        !limit.TryGetProperty("value", out JsonElement number) ||
                        number.ValueKind != JsonValueKind.Number)
                        return "进入属性比较配置无效";
                }
            }
            if ((type is 18 or 55) && (!condition.TryGetProperty("id", out JsonElement target) ||
                                    target.ValueKind != JsonValueKind.Number ||
                                    !target.TryGetInt32(out _) ||
                                    !condition.TryGetProperty("value", out JsonElement value) ||
                                    value.ValueKind != JsonValueKind.Number))
                return "装备或货币进入条件配置无效";
        }
        return null;
    }

    /// <summary>按AND检查组内条件，日条件以角色创建日为准，属性限制内部也为AND；不变更状态或扣费。</summary>
    /// <param name="config">固定配置。</param><param name="role">权威角色事实。</param>
    /// <param name="group">单个原始条件组。</param><returns>首个拒绝原因，或null表示通过。</returns>
    private static string? GroupError(GameConfig config, RoleInfo role, JsonElement group)
    {
        string? unsupported = UnsupportedGroup(group);
        if (unsupported is not null) return unsupported;
        return GameplayConditionHelper.Satisfied(role, config, group)
            ? null : "尚未满足地图前置、成长或角色属性条件。";
    }

    /// <summary>还原Currency.get默认关联余额语义，只用于进入资格检查，不执行扣费。</summary>
    /// <param name="config">固定MoneyConfig。</param><param name="role">权威角色。</param>
    /// <param name="type">客户端货币编号。</param><returns>主余额加配置关联余额。</returns>
    private static double CurrencyAmount(GameConfig config, RoleInfo role, int type)
    {
        double amount = role.Game.Currencies.FirstOrDefault(value => value.Type == type)?.Amount ?? 0;
        if (config.TryEntry("MoneyConfig", type,
                out JsonElement definition) && definition.TryGetProperty("relation", out JsonElement relation) &&
            relation.ValueKind == JsonValueKind.Number && relation.TryGetInt32(out int linked))
            amount += role.Game.Currencies.FirstOrDefault(value => value.Type == linked)?.Amount ?? 0;
        return amount;
    }

    /// <summary>使用客户端getLimitBoolean支持的六种比较，空字符串默认大于等于。</summary>
    /// <param name="comparison">原始运算符。</param><param name="current">当前值。</param>
    /// <param name="required">配置值。</param><returns>比较结果。</returns>
    private static bool Compare(string comparison, double current, double required) => comparison switch
    {
        ">" => current > required, "" or ">=" => current >= required, "<" => current < required,
        "<=" => current <= required, "==" => current == required, "!=" => current != required, _ => false
    };

    /// <summary>读取可选配置整数；缺失字段返回客户端使用的零值。</summary>
    /// <param name="value">配置对象。</param><param name="name">字段名。</param><returns>整数。</returns>
    private static int Int(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement property) &&
        property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out int result) ? result : 0;

    /// <summary>读取存在且可表示为Int32的配置整数，不把字符串或小数隐式转换为条件值。</summary>
    /// <param name="value">原始配置对象。</param><param name="name">字段名称。</param>
    /// <param name="result">成功时返回的整数值。</param>
    /// <returns>字段存在且为合法Int32时返回true。</returns>
    private static bool TryInteger(JsonElement value, string name, out int result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement property) &&
            property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out result);
    }

    /// <summary>读取可选配置数值。</summary>
    /// <param name="value">配置对象。</param><param name="name">字段名。</param><returns>数值或零。</returns>
    private static double Number(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement property) &&
        property.ValueKind == JsonValueKind.Number
            ? property.GetDouble() : 0;

    /// <summary>读取可选字符串，避免改变比较运算符和区服范围原文。</summary>
    /// <param name="value">配置对象。</param><param name="name">字段名。</param><returns>字符串或空。</returns>
    private static string Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? "" : "";
}
