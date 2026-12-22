using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>固定客户端733555的星盘套装激活及装备套装展示确认入口。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>显式注册原生套装激活和展示确认，成长及穿戴仍复用各自统一入口。</summary>
    private void RegisterAstrolabeHandlers()
    {
        RegisterBinary(127, 78, ActivateAstrolabeSuitAsync);
        RegisterBinary(127, 58, ConfirmEquipmentSuitShowAsync);
        RegisterProtobuf(140, 12, AstrolabeProtocol.c2sZtGiftInfo.Parser, QueryAstrolabeGiftViewAsync,
            rejectUnknownFields: true);
        RegisterProtobuf(140, 13, AstrolabeProtocol.c2sZtGiftSet.Parser, SaveAstrolabeGiftViewAsync,
            rejectUnknownFields: true);
    }

    /// <summary>恢复星盘礼包查看标记；只影响红点，不创建购买事实或发放付费奖励。</summary>
    /// <param name="session">当前会话。</param><param name="request">固定id=1的查询。</param>
    /// <returns>包含两个必填int32字段的原生140/12。</returns>
    private Task QueryAstrolabeGiftViewAsync(ClientSession session, AstrolabeProtocol.c2sZtGiftInfo request)
    {
        if (request.Id != 1) throw new GameplayException("星盘礼包查看分支无效。");
        return SendAstrolabeGiftViewAsync(session, roles.Get(session));
    }

    /// <summary>保存固定三礼包的查看位图，允许本地显示确认但不越过任何购买与领奖条件。</summary>
    /// <param name="session">持账号门会话。</param><param name="request">准确id和位图。</param>
    /// <returns>必要角色保存完成；原客户端保存无独立响应。</returns>
    private async Task SaveAstrolabeGiftViewAsync(ClientSession session, AstrolabeProtocol.c2sZtGiftSet request)
    {
        int allowed = AstrolabeHelper.GiftViewMask(config);
        if (request.Id != 1 || request.Value < 0 || (request.Value & ~allowed) != 0)
            throw new GameplayException("星盘礼包查看位图无效。");
        if (roles.Get(session).Game.Counters.GetValueOrDefault("astrolabe:gift-view") != request.Value)
            await CommitGameplayAsync(session, role => role.Game.Counters["astrolabe:gift-view"] = request.Value);
    }

    /// <summary>按固定PB字段号恢复礼包查看位图，两个必填字段即使为零也显式编码。</summary>
    /// <param name="session">接收连接。</param><param name="role">已提交角色。</param>
    /// <returns>140/12完整响应发送完成。</returns>
    private Task SendAstrolabeGiftViewAsync(ClientSession session, RoleInfo role) =>
        SendAsync(session, 140, 12, PacketHelper.Write(output =>
        {
            PacketHelper.Int(output, 1, 1);
            PacketHelper.Int(output, 2, role.Game.Counters.GetValueOrDefault("astrolabe:gift-view"));
        }));

    /// <summary>解析三个int的星盘套装激活；属性、技能和激活事实同次提交。</summary>
    /// <param name="session">持账号门的连接。</param><param name="body">suitId/suitLv/dressCount。</param>
    /// <returns>持久化及全量套装响应完成。</returns>
    private async Task ActivateAstrolabeSuitAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 12) throw new InvalidDataException("星盘套装激活正文长度无效。");
        int id = BinaryPrimitives.ReadInt32LittleEndian(body), level = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        int point = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(8));
        if (id is < 106 or > 117 || level is < 1 or > 6 || point is not (3 or 6 or 12))
            throw new GameplayException("星盘套装激活参数无效。");
        RoleInfo before = roles.Get(session);
        int log = AstrolabeHelper.ShowId(id, level, point);
        // 同一档位重发只恢复状态，不能再触发经济变更或删除历史激活事实。
        if (before.Game.Counters.GetValueOrDefault(AstrolabeHelper.SuitPrefix +
                log.ToString(CultureInfo.InvariantCulture)) == 1)
        {
            await SendAstrolabeStateAsync(session, before);
            return;
        }
        await CommitGameplayAsync(session, role => AstrolabeHelper.Activate(role, config, id, level, point));
    }

    /// <summary>保存两个int的展示确认后回全量；状态仅影响展示，不授予任何套装能力。</summary>
    /// <param name="session">持账号门的连接。</param><param name="body">日志号及状态。</param>
    /// <returns>角色保存和原生127/58响应完成。</returns>
    private async Task ConfirmEquipmentSuitShowAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 8) throw new InvalidDataException("套装展示确认正文长度无效。");
        int log = BinaryPrimitives.ReadInt32LittleEndian(body), state = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        RoleInfo role = roles.Get(session);
        string key = AstrolabeHelper.ShowPrefix + log.ToString(CultureInfo.InvariantCulture);
        // 即使重复确认也执行参数校验；无状态变化时免除重复保存。
        RoleInfo check = role.Clone();
        AstrolabeHelper.SetShowLog(check, config, log, state);
        if (role.Game.Counters.GetValueOrDefault(key) != state)
            role = await CommitGameplayAsync(session, candidate => AstrolabeHelper.SetShowLog(candidate, config, log, state));
        await SendEquipmentSuitShowAsync(session, role);
    }

    /// <summary>按原生全量布局发送展示事实，再发送星盘永久激活档，避免重登重复弹展示窗口。</summary>
    /// <param name="session">接收连接。</param><param name="role">已提交角色。</param>
    /// <returns>127/58及127/79均已发送。</returns>
    private async Task SendAstrolabeStateAsync(ClientSession session, RoleInfo role)
    {
        await SendEquipmentSuitShowAsync(session, role);
        var states = AstrolabeHelper.States(role, config).ToArray();
        using GameByteWriter writer = new();
        writer.Int(states.Length);
        foreach (var state in states)
        {
            writer.Int(state.Id);
            writer.Int(state.Level);
            writer.Int(state.Point);
        }
        await SendAsync(session, 127, 79, writer.ToArray());
    }

    /// <summary>恢复全部已保存展示日志，每项两个int与固定客户端postShowLog对应。</summary>
    /// <param name="session">接收连接。</param><param name="role">真实日志事实。</param>
    /// <returns>原生127/58全量发送完成。</returns>
    private Task SendEquipmentSuitShowAsync(ClientSession session, RoleInfo role)
    {
        var logs = role.Game.Counters.Where(pair => pair.Key.StartsWith(AstrolabeHelper.ShowPrefix, StringComparison.Ordinal))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        using GameByteWriter writer = new();
        writer.Int(logs.Length);
        foreach (var log in logs)
        {
            writer.Int(int.Parse(log.Key.AsSpan(AstrolabeHelper.ShowPrefix.Length), CultureInfo.InvariantCulture));
            writer.Int(log.Value);
        }
        return SendAsync(session, 127, 58, writer.ToArray());
    }

    /// <summary>保存成功后同步激活变化与星宿槽状态，卸装不会删除永久套装记录。</summary>
    /// <param name="session">当前连接。</param><param name="before">提交前角色。</param><param name="after">提交后角色。</param>
    /// <returns>必要原生通知完成。</returns>
    private async Task SendAstrolabeChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        if (!AstrolabeHelper.States(before, config).SequenceEqual(AstrolabeHelper.States(after, config)))
            await SendAstrolabeStateAsync(session, after);
        // 一次遍历配置算出全部开放槽位，避免48个槽位重复枚举星宿配置。
        HashSet<int> oldOpen = AstrolabeHelper.OpenPositions(before, config);
        HashSet<int> currentOpen = AstrolabeHelper.OpenPositions(after, config);
        foreach (int position in Enumerable.Range(1304, 48))
        {
            bool wasOpen = oldOpen.Contains(position);
            bool isOpen = currentOpen.Contains(position);
            if (wasOpen != isOpen)
                await SendAsync(session, 127, 13, Integers(0, position, isOpen ? 1 : 0));
        }
    }

}
