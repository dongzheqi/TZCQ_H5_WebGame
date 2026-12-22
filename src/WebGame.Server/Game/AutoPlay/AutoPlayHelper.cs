using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>校验并规范客户端挂机方案，地图和功能开放始终依据服务端配置事实。</summary>
internal static class AutoPlayHelper
{
    /// <summary>验证存档内的挂机方案结构及地图配置关联。</summary>
    /// <param name="state">挂机状态。</param><param name="config">固定配置目录。</param>
    /// <exception cref="GameplayException">方案越界或地图不属于固定挂机配置。</exception>
    public static void Validate(AutoPlayStateInfo state, GameConfig config)
    {
        if (state is null || state.Values is null || state.Maps is null || state.AutoPlayMaps is null ||
            state.Settings is null || state.OfflineMaps is null ||
            state.Maps.Any(map => map is null) || state.Settings.Any(pair => pair.Value is null ||
                pair.Value.ValueStrings is null || pair.Value.ValueStrings.Any(value => value is null)) ||
            state.AutoPlayMaps.Any(pair => pair.Value is null))
            throw new GameplayException("挂机存档结构损坏。");
        if (state.TargetType is < 0 or > 2 || state.Values.Count > 9 ||
            state.Values.Any(pair => pair.Key is < 1 or > 9 || pair.Value is < 0 or > 100000) ||
            state.Maps.Count > 256 ||
            state.AutoPlayMaps.Count > 32 || state.Settings.Count > 7)
            throw new GameplayException("挂机设置无效。");
        HashSet<(int, int)> keys = [];
        foreach (AutoPlayMapInfo map in state.Maps)
        {
            if (map.CaseIndex is < 1 or > 32 || map.MapIndex is < 1 or > 256 ||
                map.Index < 0 || map.SceneId <= 0 || map.InstanceId <= 0 ||
                map.IsLeadBoss is < 0 or > 1 || map.HeightLevelMap < 0 ||
                !keys.Add((map.CaseIndex, map.MapIndex)))
                throw new GameplayException("挂机地图设置无效。");
            if (!TryMap(config, map.InstanceId, map.SceneId, map.HeightLevelMap != 0, out _, out _))
                throw new GameplayException("挂机地图不在固定配置中。");
        }
        foreach ((int group, List<int> values) in state.AutoPlayMaps)
            if (group is < 0 or > 31 || values.Count > 128 || values.Any(value => value is < 0 or > 1))
                throw new GameplayException("挂机玩法方案无效。");
        foreach ((int index, AutoPlaySettingInfo setting) in state.Settings)
            if (index is < 1 or > 7 || setting.Use is < 0 or > 1 ||
                setting.Value is < 0 or > 100000 || setting.ValueStrings.Count > 8 ||
                setting.ValueStrings.Any(value => value.Length > 16))
                throw new GameplayException("挂机定时设置无效。");
        if (state.OfflineMaps.Count > 6 || state.OfflineMaps.Distinct().Count() != state.OfflineMaps.Count ||
            state.OfflineMaps.Any(id => id <= 0 || !config.TryEntry("HangUpSceneConfig", id, out _)) ||
            state.MainTask is < 0 or > 1 || state.FirstClick is < 0 or > 1 || state.OfflineChangeTime is < 0 or > 86400)
            throw new GameplayException("离线挂机存档无效。");
    }

    /// <summary>从真实地图请求只保留客户端AI所需字段，不保存可伪造名称与花费。</summary>
    /// <param name="role">待提交候选。</param><param name="config">固定配置。</param>
    /// <param name="request">客户端提交方案。</param>
    public static void SetMaps(RoleInfo role, GameConfig config, AutoPlayProtocol.c2sAccMapChooseSet request)
    {
        if (request.AccMapData.Count > 256)
            throw new GameplayException("挂机地图数量超出限制。");
        Dictionary<int, int> special = PrivilegeHelper.SpecialAttributes(role, config);
        // 空方案只是关闭巡航，不要求资格；真正配置地图时才校验自动巡航187。
        bool hasMap = request.AccMapData.Any(item => item.FbId != 0 || item.ScId != 0);
        if (hasMap && special.GetValueOrDefault(187) <= 0)
            throw new GameplayException("尚未激活自动巡航特权。");
        // AI小秘书154与原特殊属性81都能开放多方案槽，避免只认单一来源。
        bool expanded = special.GetValueOrDefault(81) > 0 || PrivilegeHelper.HasActive(role, 154);
        JsonElement sizes = config.Table("MiscConfig").GetProperty("accCases")[expanded ? 1 : 0];
        List<AutoPlayMapInfo> maps = [];
        HashSet<(int, int)> keys = [];
        foreach (AutoPlayProtocol.AccMapChooseProto item in request.AccMapData)
        {
            // 原生方案包含未选中的空槽；它们只由客户端按容量重建，不落库为虚假地图。
            if (item.FbId == 0 && item.ScId == 0) continue;
            if (item.CaseIdx is < 1 or > 32 || item.MapIdx is < 1 or > 256 ||
                item.FbId <= 0 || item.ScId <= 0 || !keys.Add((item.CaseIdx, item.MapIdx)) ||
                !TryMap(config, item.FbId, item.ScId, item.HeightLvMap != 0, out JsonElement entry, out _) ||
                !GameplayConditionHelper.Satisfied(role, config,
                    config.GetMap(item.FbId, item.ScId).Definition.GetProperty("cond")))
                throw new GameplayException("挂机地图未开放或与固定配置不符。");
            if (item.CaseIdx > sizes.GetArrayLength() || item.MapIdx > sizes[item.CaseIdx - 1].GetInt32() ||
                item.MapIdx > 2 || item.HeightLvMap != 0 && special.GetValueOrDefault(82) <= 0)
                throw new GameplayException("当前挂机地图槽或高级地图尚未解锁。");
            RequireMapEntry(role, config, config.GetMap(item.FbId, item.ScId));
            maps.Add(new AutoPlayMapInfo
            {
                CaseIndex = item.CaseIdx, MapIndex = item.MapIdx, Index = item.Index,
                SceneId = item.ScId, InstanceId = item.FbId,
                IsLeadBoss = entry[2].GetInt32(),
                HeightLevelMap = item.HeightLvMap, LeaveMapTime = item.LeaveMapTime
            });
        }
        role.Game.AutoPlay.Maps = maps;
    }

    /// <summary>从准确地图目录查出允许挂机项目，不接受客户端自定义副本。</summary>
    /// <param name="config">固定配置。</param><param name="instanceId">副本编号。</param>
    /// <param name="sceneId">场景编号。</param><param name="high">是否高级列表。</param>
    /// <param name="map">匹配的地图数组。</param><param name="group">包含该地图的配置分组。</param>
    /// <returns>存在唯一固定关联时为真。</returns>
    internal static bool TryMap(GameConfig config, int instanceId, int sceneId, bool high,
        out JsonElement map, out JsonElement group)
    {
        foreach (JsonProperty branch in config.Table(high ? "AccHighClassConfig" : "AccConfig").EnumerateObject())
            foreach (JsonElement candidate in branch.Value.GetProperty("maps").EnumerateArray())
                if (candidate[0].GetInt32() == instanceId && candidate[1].GetInt32() == sceneId)
                {
                    map = candidate; group = branch.Value; return true;
                }
        map = default; group = default; return false;
    }

    /// <summary>选择本角色真正满足的普通入口组，不能把第一组误认为全部玩家的唯一条件。</summary>
    /// <param name="role">真实角色。</param><param name="config">固定配置。</param><param name="map">目标地图。</param>
    /// <exception cref="GameplayException">没有允许的普通传送条件。</exception>
    internal static void RequireMapEntry(RoleInfo role, GameConfig config, SceneInfo map)
    {
        string[] blockers = MapEntryHelper.GetBlockers(config, map);
        if (blockers.Length != 0) throw new GameplayException("该挂机地图暂不能普通传送：" + string.Join("；", blockers));
        foreach (string name in new[] { "cond", "condServer" })
        {
            if (!map.Definition.TryGetProperty(name, out JsonElement groups) || groups.ValueKind != JsonValueKind.Array)
                continue;
            for (int index = 1; index <= groups.GetArrayLength(); index++)
            {
                try { MapEntryHelper.ValidateEntry(config, role, map, index); return; }
                catch (GameplayException) { }
            }
        }
        throw new GameplayException("尚未满足挂机地图的普通入口条件。");
    }
}
