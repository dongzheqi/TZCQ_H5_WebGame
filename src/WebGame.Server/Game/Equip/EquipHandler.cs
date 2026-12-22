using System.Buffers.Binary;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>模块423854的127系装备协议，不混用4/141辅助系统。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>注册已确认的普通装备穿脱请求，由统一入口保证入游状态和账号门。</summary>
    private void RegisterEquipHandlers() => RegisterBinary(127, 12, ChangeEquipmentAsync);

    /// <summary>处理主角色穿脱，普通装备使用主包或乾坤袋，星盘装备使用专用袋。</summary>
    /// <param name="session">持有账号门的入游会话。</param><param name="body">固定24字节穿脱正文。</param>
    /// <returns>穿脱事务提交及客户端同步完成的任务。</returns>
    private async Task ChangeEquipmentAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 24)
            throw new InvalidDataException("装备穿脱请求长度无效。");
        int roleId = BinaryPrimitives.ReadInt32LittleEndian(body);
        int position = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        long uid = ReadItemUid(body.AsSpan(8));
        int parameter = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(16));
        int bag = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(20));
        if (roleId != 0 || bag is not (1 or 8 or 18) || parameter != 0 ||
            bag == 18 && !AstrolabeHelper.IsPosition(position))
            throw new GameplayException("穿脱角色或来源容器无效；星盘装备请使用专用袋。");
        await CommitGameplayAsync(session, role => EquipHelper.Change(role, config, position, uid, bag));
    }

    /// <summary>登录发送已支持槽位完整状态，包括空槽，清除上次连接装备缓存。</summary>
    /// <param name="session">当前会话。</param><param name="role">已提交角色。</param>
    /// <returns>全量装备发送完成的任务。</returns>
    private Task SendEquipmentAsync(ClientSession session, RoleInfo role) => SendAsync(session, 127, 11,
        PacketHelper.Write(output =>
        {
            PacketHelper.Int(output, 1, 1);
            foreach (int position in EquipHelper.SupportedPositions)
                PacketHelper.Nested(output, 2, EquipmentState(role, position,
                    role.Game.Items.SingleOrDefault(item => item.EquipSlot == position)));
        }));

    /// <summary>只同步实际变更槽位，由调用方安排在背包删除之后、面板之前。</summary>
    /// <param name="session">当前会话。</param><param name="before">事务前角色。</param>
    /// <param name="after">已提交角色。</param><returns>变更装备发送完成的任务。</returns>
    private async Task SendEquipmentChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        // 预先建立穿戴槽位索引，避免每个部位都线性扫描全部背包物品。
        Dictionary<int, ItemInfo> oldEquipped = new();
        foreach (ItemInfo item in before.Game.Items)
        {
            if (item.EquipSlot >= 0)
                oldEquipped[item.EquipSlot] = item;
        }
        Dictionary<int, ItemInfo> currentEquipped = new();
        foreach (ItemInfo item in after.Game.Items)
        {
            if (item.EquipSlot >= 0)
                currentEquipped[item.EquipSlot] = item;
        }
        foreach (int position in EquipHelper.SupportedPositions)
        {
            oldEquipped.TryGetValue(position, out ItemInfo? old);
            currentEquipped.TryGetValue(position, out ItemInfo? current);
            bool oldOpen = EquipmentSlotOpen(before, position);
            bool currentOpen = EquipmentSlotOpen(after, position);
            bool openChanged = oldOpen != currentOpen;
            // 所有配置化功能槽位都用原生通知同步开关，不能只刷新当前物品状态。
            if (openChanged && HasFunctionOpenLimit(position))
                await SendAsync(session, 127, 13, Integers(0, position, currentOpen ? 1 : 0));
            // 合成升级保留实例UID，仍需推送新配置，不能只用UID判断槽位未变。
            if (old?.Uid == current?.Uid && old?.ItemId == current?.ItemId &&
                old?.WhiteStar == current?.WhiteStar && old?.GoldStar == current?.GoldStar &&
                !openChanged && (!AstrolabeHelper.IsPosition(position) ||
                 (old is null || AstrolabeHelper.IsEffectiveEquipment(before, config, old)) ==
                 (current is null || AstrolabeHelper.IsEffectiveEquipment(after, config, current))))
                continue;
            await SendAsync(session, 127, 12, PacketHelper.Write(output =>
                PacketHelper.Nested(output, 1, EquipmentState(after, position, current))));
        }
    }

    /// <summary>按当前系统及星盘解锁事实编码槽位状态，其他已支持普通槽位保持开放。</summary>
    /// <param name="role">候选提交前或提交后的角色快照。</param><param name="position">准确装备槽。</param>
    /// <returns>槽位当前可穿戴时为真；配置化功能槽位遵循对应系统开放状态。</returns>
    private bool EquipmentSlotOpen(RoleInfo role, int position)
    {
        if (AstrolabeHelper.IsPosition(position))
            return AstrolabeHelper.SlotOpen(role, config, position);
        if (position is >= 928 and <= 937)
            return role.Game.OpenSystems.Contains(852);
        return !TryFunctionOpenLimit(position, out int system) ||
            role.Game.OpenSystems.Contains(system);
    }

    /// <summary>判断装备槽是否声明功能系统门槛，用于同步原生槽位开关通知。</summary>
    /// <param name="position">客户端装备位置。</param>
    /// <returns>配置包含fnopenLimit时为真。</returns>
    private bool HasFunctionOpenLimit(int position) =>
        position is >= 928 and <= 937 || TryFunctionOpenLimit(position, out _);

    /// <summary>读取装备位置配置中的功能开放系统编号。</summary>
    /// <param name="position">客户端装备位置。</param>
    /// <param name="system">成功时返回系统编号。</param>
    /// <returns>位置配置存在且声明合法fnopenLimit时为真。</returns>
    private bool TryFunctionOpenLimit(int position, out int system)
    {
        system = 0;
        if (position is >= 928 and <= 937)
        {
            system = 852;
            return true;
        }
        return config.Table("EquipTypeConfig").TryGetProperty(
                position.ToString(System.Globalization.CultureInfo.InvariantCulture), out JsonElement slot) &&
            slot.TryGetProperty("fnopenLimit", out JsonElement value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out system);
    }

    /// <summary>按generated equipBaseProto字段号编码基础装备，不伪造来源和高级培养值。</summary>
    /// <param name="role">当前已提交角色及槽位资格。</param>
    /// <param name="position">真实槽位。</param><param name="item">穿戴实例；空引用表示空槽。</param>
    /// <returns>可供127/11或127/12嵌套的Protobuf正文。</returns>
    private byte[] EquipmentState(RoleInfo role, int position, ItemInfo? item) => PacketHelper.Write(output =>
    {
        PacketHelper.Int(output, 1, 0); // 主角色roleId。
        PacketHelper.Int(output, 2, position);
        PacketHelper.Int(output, 3, item?.ItemId ?? 0);
        PacketHelper.Int(output, 5, EquipmentSlotOpen(role, position) ? 1 : 0);
        PacketHelper.Int(output, 10, item is null ? 0 : 10000);
        PacketHelper.Text(output, 11, "");
        PacketHelper.Int(output, 12, item?.Bind == true ? 1 : 0);
        PacketHelper.Int(output, 21, item?.WhiteStar ?? 0);
        PacketHelper.Int(output, 22, item?.GoldStar ?? 0);
        // 未持久化来源、保险和神铸时，采用generated协议的零默认值。
        foreach (int field in new[] { 4, 6, 7, 8, 9, 14, 15, 16, 17, 18, 19, 20 })
            PacketHelper.Int(output, field, 0);
    });
}
