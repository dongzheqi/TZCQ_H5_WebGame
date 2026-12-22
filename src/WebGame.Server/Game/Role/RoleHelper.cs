using System.Buffers.Binary;
using Google.Protobuf;

namespace WebGame.Server;

/// <summary>以本地角色状态生成客户端首次初始化，不回放线上账号数据。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>区分场景角色句柄、主控句柄与持久角色编号，并保持 double 整数精度。</summary>
    /// <param name="role">数据库身份已验证的角色。</param><returns>角色场景句柄。</returns>
    private static long EntityHandle(RoleInfo role) => checked(role.ActorId * 2 + 1);

    /// <summary>主控句柄与角色句柄分离，同一角色在重登后保持稳定。</summary>
    /// <param name="role">数据库身份已验证的角色。</param><returns>角色主控句柄。</returns>
    private static long MasterHandle(RoleInfo role) => checked(role.ActorId * 2);

    /// <summary>按登录重置、基本状态、场景实体、零点初始化的依赖顺序发送。</summary>
    /// <param name="session">已经发送入游成功的会话。</param><param name="role">角色快照。</param>
    /// <returns>初始化和入图完成的任务。</returns>
    private async Task InitializeGameAsync(ClientSession session, RoleInfo role)
    {
        // 赛期和阵营先保存再生成初始化；后续所有状态包使用同一份已提交角色事实。
        await RefreshCountryWarRoleAsync(session);
        role = roles.Get(session);
        // 上线先把背包中遗留的获得即生效飞剑道具折算成技能、球上限或限时特权，再下发状态。
        // 上线统一回收重复或获得即生效道具，具体规则由专用方法维护。
        role = await RecycleLoginItemsAsync(session, role);
        // 255/5 ret=1 已先发送，客户端系统 initLogin 清空旧状态后才能接收下列初始化。
        // 本地独立协议先提供公共日历，随后0/23触发的入口观察仍只保留角色个人日期。
        await SendAsync(session, 254, 1, WorldOpenState());
        await SendAsync(session, 0, 1, ActorState(role));
        await SendAsync(session, 0, 2, SubRoleState(role));
        // 包正文与已发标记使用同一次取日；发送等待跨过零点时由下一秒继续刷新。
        int personalDay = role.PersonalOpenDay;
        await SendAsync(session, 0, 23, ServerOpenState(role, personalDay));
        session.ServerOpenDaySent = personalDay;
        await SendAsync(session, 0, 14, ServerTime());
        await SendAsync(session, 0, 91, ProtocolHash());
        await SendAsync(session, 0, 92, PacketHelper.Result(ExpHelper.ExtraLevels(role)));
        await SendDragonClientSettingStateAsync(session, role);
        await SendStrongerClientDataAsync(session, role);
        await SendAsync(session, 0, 61, EmptyClientData());
        await SendAsync(session, 0, 41, CurrencyState(role));
        await SendStorageStateAsync(session, role);
        await SendInventoryAsync(session, role);
        await SendItemUseCountsAsync(session, role);
        // 装扮posInfo会按客户端已开启系统过滤坐骑等位置，先恢复系统目录再恢复衣柜。
        await SendAsync(session, 0, 68, Integers(new[] { role.Game.OpenSystems.Count }
            .Concat(role.Game.OpenSystems.Order()).ToArray()));
        await SendDressStateAsync(session, role);
        await SendTitleStateAsync(session, role);
        await SendEquipmentAsync(session, role);
        await SendPrivilegesAsync(session, role);
        await SendCancelledSpecialAttributesAsync(session, role);
        await SendRecycleStateAsync(session, role);
        await SendRecycleBagStateAsync(session, role);
        await SendSmeltStateAsync(session, role);
        // 各模块在客户端登录清空状态后恢复角色事实，不能借用采集账号的固定回包。
        await SendShopStateAsync(session, role);
        await SendPlatformRewardsAsync(session, role);
        await SendAutoPlayStateAsync(session, role);
        await QueryOfflineAutoPlayAsync(session);
        await SendCountryWarStateAsync(session, role);
        await SendCountryWarPassStateAsync(session, role);
        if (role.Game.OpenSystems.Contains(226))
            await SendAsync(session, 9, 85, new CountryWarPassProtocol.CountryWarPassClientSetResponse
                { DayFlag = role.Game.CountryWarPass.DayFlag }.ToByteArray());
        await SendMailListAsync(session, role);
        // 先恢复法身阵容，技能列表中的法身主动才能按当前出战事实显示。
        await SendCelestialDharmakayaAsync(session, role);
        await SendRoleSkillsAsync(session, role);
        await SendRebirthStateAsync(session, role);
        await SendLevelGrowthStatesAsync(session, role);
        await SendFlyingSwordStateAsync(session, role);
        await SendAscensionStateAsync(session, role);
        await SendStrongerCombatStateAsync(session);
        // 角色JSON中的戒指截止时间跨重登保留，恢复UI倒计时但不延长冷却。
        await SendReviveRingCooldownAsync(session);
        await SendStrongerAtlasStateAsync(session, role);
        await SendStrongerWelfareStateAsync(session, role);
        await SendTaoistDemonStateAsync(session, role);
        await SendStrongerGrowthStateAsync(session, role);
        await SendEquipEnhanceStateAsync(session, role);
        await SendStrongerTreasureStateAsync(session, role);
        await SendCompoundStateAsync(session, role);
        await SendAstrolabeStateAsync(session, role);
        await SendSwordWallStateAsync(session, role);
        await SendOfficeStateAsync(session, role);
        await SendBladeStateAsync(session, role);
        await SendMainlandStateAsync(session, role);
        await SendDragonDungeonStateAsync(session, role);
        await SendExtraRebirthAsync(session, role);
        await SendRechargeStateAsync(session, role);
        await SendFiveElementsGiftStateAsync(session, role);
        await SendAsync(session, 4, 141, Integers(0));
        await SendDragonDungeonSystemClickStateAsync(session, role);
        await SendAsync(session, 0, 89, Integers(0));
        await SendLevelDanStateAsync(session, role);
        await SendNoviceGiftStateAsync(session, role);
        await SendSponsorsAsync(session, role);
        await SendCollectionsAsync(session, role);
        await SendActivitiesAsync(session, role);
        await SendRedPacketActivityLoginDaysAsync(session, role);
        await SendRedPacketStateAsync(session, role);
        await SendMarkSixStateAsync(session, role);
        // 翻翻乐牌面和未结算奖励属于角色JSON，登录时主动恢复，避免依赖客户端再次查询。
        await SendFlippingFunStateAsync(session, role);
        await SendFlippingFunRecordsAsync(session);
        await SendChangeJobStateAsync(session, role);
        await SendPkModeAsync(session, role);
        await SendPkFactsAsync(session, role);
        await SendTasksAsync(session, role);
        // 登录必须在0/3之前下发已到访大陆；客户端在0/3内判断首次进入，晚到会再次跑向大陆引导NPC。
        await SendAsync(session, 58, 12, VisitedLandState(role));
        await EnterSceneAsync(session, role);
        // 原生名刀收益处理先查找主角色实体，必须在入场创建实体后恢复日累计。
        await SendBladeDailyStateAsync(session, role);
        await SendAsync(session, 2, 20, CombatSkills(role));
        await SendAsync(session, 0, 35, []);
    }

    /// <summary>注册基础查询；Protobuf空消息也使用真实生成类型，自定义格式单独登记。</summary>
    private void RegisterRoleHandlers()
    {
        RegisterProtobuf(0, 14, Protocol.c2sServerTime.Parser, QueryServerTimeAsync, rejectUnknownFields: true,
            bypassSerial: true);
        RegisterProtobuf(0, 91, Protocol.c2sMd5Req.Parser, QueryProtocolHashAsync, rejectUnknownFields: true,
            bypassSerial: true);
        RegisterProtobuf(0, 92, Protocol.c2sAbsoluteLvInfo.Parser, QueryAbsoluteLevelAsync, rejectUnknownFields: true,
            bypassSerial: true);
        RegisterEmpty(0, 71, QueryClientDataAsync);
        RegisterBinary(0, 61, SaveStrongerClientDataAsync);
        RegisterEmpty(0, 89, QueryOnlineTimeAsync, bypassSerial: true);
        RegisterBinary(0, 84, SetCancelledSpecialAttributeAsync);
        RegisterEmpty(4, 141, QueryEquipmentHistoryAsync, bypassSerial: true);
        RegisterEmpty(0, 255, HeartbeatAsync, PacketStage.Authenticated, bypassSerial: true);
    }

    /// <summary>回复原生无正文心跳，认证后尚未入图也允许执行。</summary>
    /// <param name="session">已认证的当前会话。</param><returns>心跳发送完成的任务。</returns>
    private Task HeartbeatAsync(ClientSession session) => SendAsync(session, 0, 255, []);

    /// <summary>按真实时间查询消息回复当前Unix秒。</summary>
    /// <param name="session">当前会话。</param><param name="request">已验证的空时间请求。</param>
    /// <returns>时间发送完成的任务。</returns>
    private Task QueryServerTimeAsync(ClientSession session, Protocol.c2sServerTime request) =>
        SendAsync(session, 0, 14, ServerTime());

    /// <summary>回复固定主包的协议摘要。</summary>
    /// <param name="session">当前会话。</param><param name="request">已验证的空摘要请求。</param>
    /// <returns>摘要发送完成的任务。</returns>
    private Task QueryProtocolHashAsync(ClientSession session, Protocol.c2sMd5Req request) =>
        SendAsync(session, 0, 91, ProtocolHash());

    /// <summary>回复独立持久化的额外等级，供客户端还原普通经验等级。</summary>
    /// <param name="session">当前会话。</param><param name="request">已验证的空额外等级请求。</param>
    /// <returns>额外等级发送完成的任务。</returns>
    private Task QueryAbsoluteLevelAsync(ClientSession session, Protocol.c2sAbsoluteLvInfo request) =>
        SendAsync(session, 0, 92, PacketHelper.Result(ExpHelper.ExtraLevels(roles.Get(session))));

    /// <summary>恢复攻略持久查看记录，再用两个空GameString结束本次设置读取。</summary>
    /// <param name="session">当前会话。</param><returns>客户端数据发送完成的任务。</returns>
    private async Task QueryClientDataAsync(ClientSession session)
    {
        await SendStrongerClientDataAsync(session, roles.Get(session));
        await SendAsync(session, 0, 61, EmptyClientData());
    }

    /// <summary>回复当前连接的在线秒数，不补计离线时间。</summary>
    /// <param name="session">当前会话。</param><returns>在线时间发送完成的任务。</returns>
    private Task QueryOnlineTimeAsync(ClientSession session) => SendAsync(session, 0, 89,
        Integers((int)Math.Min(int.MaxValue, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - session.LoginAt)));

    /// <summary>回复当前未持久化历史培养穿戴记录的真实空状态。</summary>
    /// <param name="session">当前会话。</param><returns>记录数量发送完成的任务。</returns>
    private Task QueryEquipmentHistoryAsync(ClientSession session) => SendAsync(session, 4, 141, Integers(0));

    /// <summary>编码 Actor.postInit 使用的双句柄、姓名、经验和六个整数字段。</summary>
    /// <param name="role">可信角色快照。</param><returns>自定义 Actor 初始化正文。</returns>
    private static byte[] ActorState(RoleInfo role)
    {
        using GameByteWriter writer = new();
        writer.Double(MasterHandle(role));
        writer.Double(role.ActorId);
        writer.String(role.Name);
        writer.Double(role.Exp);
        writer.Int(role.ServerId);
        writer.Int(ExpHelper.DisplayLevel(role));
        writer.Int((int)Math.Min(role.CreatedAt, int.MaxValue));
        // 主会话第65行首次Actor初始化的powerRank为-1；当前未接入排行榜。
        writer.Int(-1);
        writer.Int(role.ServerId);
        writer.Int(0);
        return writer.ToArray();
    }

    /// <summary>编码唯一主角色及职业攻击上限power，不把账号角色槽误当作游戏内英雄列表。</summary>
    /// <param name="role">当前选择的角色。</param><returns>主角色属性初始化正文。</returns>
    private static byte[] SubRoleState(RoleInfo role)
    {
        using GameByteWriter writer = new();
        writer.Short(1);
        writer.Int(0);
        writer.Int(0);
        writer.Int(role.Job);
        writer.Int(role.Sex);
        // SubRoleData.parser在四个int之后读取独立double power。
        writer.Double(RoleAttrHelper.GetPower(role));
        (int Type, double Value)[] attributes = Attributes(role);
        writer.Short((short)attributes.Length);
        foreach ((int type, double value) in attributes)
        {
            writer.Int(type);
            writer.Double(value);
        }
        writer.Short(0);
        writer.Int(ExpHelper.DisplayLevel(role));
        writer.Int((int)Math.Min(role.Exp, int.MaxValue));
        writer.Int(0);
        writer.Int(0);
        return writer.ToArray();
    }

    /// <summary>按客户端属性编号发送统一重算结果，当前血蓝从角色事实读取。</summary>
    /// <param name="role">当前角色资源值。</param><returns>客户端枚举编号和属性值数组。</returns>
    private static (int Type, double Value)[] Attributes(RoleInfo role) =>
        role.Game.Attributes
            .Where(pair => pair.Key != 171)
            .Select(pair => (Type: pair.Key, Value:
                pair.Key == 0 ? (double)role.Hp : pair.Key == 1 ? role.Mp : pair.Value))
            .OrderBy(pair => pair.Type).ToArray();

    /// <summary>编码实体属性或表现属性中的一个 type/value 项。</summary>
    /// <param name="type">属性或表现编号。</param><param name="value">对应数值。</param>
    /// <returns>attrProto 正文。</returns>
    private static byte[] Attribute(int type, double value) => PacketHelper.Write(output =>
    {
        PacketHelper.Int(output, 1, type);
        PacketHelper.Double(output, 2, value);
    });

    /// <summary>编码 Role 类型实体，配置角色索引固定零，归属和数据库编号分别填写。</summary>
    /// <param name="role">可信角色快照。</param><returns>包含实体的 s2cEntityAppear 正文。</returns>
    private byte[] EntityState(RoleInfo role) => PacketHelper.Write(output =>
        PacketHelper.Nested(output, 1, PacketHelper.Write(entity =>
        {
            PacketHelper.Int(entity, 1, 2);
            PacketHelper.Double(entity, 2, EntityHandle(role));
            PacketHelper.Double(entity, 3, 0);
            PacketHelper.Double(entity, 4, MasterHandle(role));
            PacketHelper.Int(entity, 5, role.X);
            PacketHelper.Int(entity, 6, role.Y);
            PacketHelper.Int(entity, 7, role.Direction);
            foreach ((int type, double value) in Attributes(role))
                PacketHelper.Nested(entity, 8, Attribute(type, value));
            PacketHelper.Int(entity, 10, 0);
            PacketHelper.Text(entity, 11, role.Name);
            // MonsterData 从 propertyList 读取方向、外观、职业等表现字段。
            foreach ((int type, double value) in Appearance(role))
                PacketHelper.Nested(entity, 13, Attribute(type, value));
            PacketHelper.Double(entity, 14, role.ActorId);
            PacketHelper.Text(entity, 15, role.Name);
            PacketHelper.Int(entity, 16, role.ServerId);
        })));

    /// <summary>编码本地S254/1公共日历，仅供攻城、行会及赛季读取，不改原客户端协议映射。</summary>
    /// <returns>一个小端double表示配置开服时间的UTC Unix秒，整数秒可精确表示。</returns>
    private byte[] WorldOpenState()
    {
        // 独立日期随准确会话初始化推送，不通过启动HTTP接口或个人0/23字段转存。
        using GameByteWriter writer = new();
        writer.Double(config.ServerOpenTime.ToUnixTimeSeconds());
        return writer.ToArray();
    }

    /// <summary>沿原0/23布局编码个人建角日历；攻城、行会、赛季读取独立S254/1配置日历。</summary>
    /// <param name="role">已保存建角时间的当前角色。</param>
    /// <param name="personalDay">调用方同次捕获的个人日，同时用于连接已发标记，避免跨零点漏刷新。</param>
    /// <returns>九个小端整数构成的个人开服状态正文。</returns>
    private static byte[] ServerOpenState(RoleInfo role, int personalDay)
    {
        DateTimeOffset personalTime = role.PersonalOpenTime;
        int opened = checked((int)role.CreatedAt);
        int midnight = checked((int)new DateTimeOffset(personalTime.Date, personalTime.Offset)
            .ToUnixTimeSeconds());
        // 主会话1123行及GameServer.openDayAddOne确认首int从零计数；第二int是上海开服日零点。
        return Integers(Math.Max(0, personalDay - 1), midnight, 0, 0, 0, 0, 0, 0, opened);
    }

    /// <summary>编码客户端要求的 Unix 秒时间消息。</summary>
    /// <returns>s2cServerTime 正文。</returns>
    private static byte[] ServerTime() => PacketHelper.Result((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    /// <summary>返回导入快照主包的协议摘要，客户端会进行严格比对。</summary>
    /// <returns>s2cMd5Sync 正文。</returns>
    private byte[] ProtocolHash() => PacketHelper.Write(output =>
        PacketHelper.Text(output, 1, settings.Client.ProtoMd5));

    /// <summary>以两个空字符串明确结束当前无持久客户端设置的数据查询。</summary>
    /// <returns>合法的空客户端数据完成正文。</returns>
    private static byte[] EmptyClientData()
    {
        using GameByteWriter writer = new();
        writer.String("");
        writer.String("");
        return writer.ToArray();
    }

    /// <summary>编码角色JSON中的全部已持久货币余额。</summary>
    /// <param name="role">货币存档快照。</param><returns>两种货币的当前值正文。</returns>
    private static byte[] CurrencyState(RoleInfo role)
    {
        using GameByteWriter writer = new();
        writer.Int(role.Game.Currencies.Count);
        foreach (CurrencyInfo currency in role.Game.Currencies.OrderBy(item => item.Type))
        {
            writer.Int(currency.Type);
            writer.Double(currency.Amount);
        }
        return writer.ToArray();
    }

    /// <summary>上线统一回收重复或获得即生效道具，避免客户端本地拦截后长期占用背包。</summary>
    /// <param name="session">已持有账号门的入游会话。</param>
    /// <param name="role">当前已提交角色事实。</param>
    /// <returns>回收提交后的最新角色事实。</returns>
    private async Task<RoleInfo> RecycleLoginItemsAsync(ClientSession session, RoleInfo role)
    {
        // 背包里的获得即生效飞剑道具折算成技能、球上限或限时特权。
        if (FlyingSwordHelper.HasAutomaticItems(role))
            role = await CommitGameplayAsync(session,
                candidate => FlyingSwordHelper.ExchangeAutomaticItems(candidate));
        // 已激活紫霄剑客、北冥道剑等装扮道具按每件1万非流通灵符回收。
        if (DressHelper.HasRecyclableActivatedItems(role))
            role = await CommitGameplayAsync(session,
                candidate => DressHelper.RecycleActivatedItems(candidate, config));
        // 终极武器/铠甲宝箱属于客户端本地抽奖界面，登录时按每件1万非流通灵符回收。
        if (role.Game.Items.Any(item => item.EquipSlot < 0 && item.BagType is 1 or 8 &&
                item.ItemId is 10727 or 10728))
            role = await CommitGameplayAsync(session, RecycleUltimateBoxes);
        return role;
    }

    /// <summary>回收背包中未使用的终极武器/铠甲宝箱，每件折算1万非流通灵符。</summary>
    /// <param name="role">独立角色候选。</param>
    private void RecycleUltimateBoxes(RoleInfo role)
    {
        long count = 0;
        // 倒序回收，避免统一扣物器修改集合后索引失效。
        for (int index = role.Game.Items.Count - 1; index >= 0; index--)
        {
            ItemInfo item = role.Game.Items[index];
            // 只回收主背包和乾坤袋中未装备的终极武器/铠甲宝箱。
            if (item.EquipSlot >= 0 || item.BagType is not (1 or 8) ||
                item.ItemId is not (10727 or 10728))
                continue;
            count += item.Count;
            BagHelper.Remove(role, item.Uid, item.Count);
        }
        if (count > 0)
            RewardHelper.Apply(role, config, [new RewardInfo(0, 33, checked(10000L * count))]);
    }

    /// <summary>按自定义协议依次写入小端 int32。</summary>
    /// <param name="values">依次写入的值。</param><returns>小端整数正文。</returns>
    private static byte[] Integers(params int[] values)
    {
        using GameByteWriter writer = new();
        foreach (int value in values)
            writer.Int(value);
        return writer.ToArray();
    }
}
