using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>实现固定客户端装扮、称号及累计成长的自定义二进制协议。</summary>
public sealed partial class NetworkEngine
{
    private static readonly JsonSerializerOptions AppearanceJson = new() { IncludeFields = true };

    /// <summary>注册固定客户端已确认的衣柜消息，不扩展或复用其他系统号。</summary>
    private void RegisterDressHandlers()
    {
        RegisterBinary(44, 2, HandleDressActivateAsync);
        RegisterBinary(44, 3, HandleDressWearAsync);
        RegisterBinary(44, 4, HandleDressTakeOffAsync);
        RegisterBinary(44, 6, HandleDressLevelUpAsync);
        RegisterBinary(44, 8, HandleDressSwordAsync);
        RegisterBinary(44, 14, HandleDressGrowthAsync);
        RegisterEmpty(44, 15, HandleDressInfoAsync);
        RegisterBinary(44, 16, HandleDressClaimAsync);
        RegisterBinary(48, 4, HandleAddUpLevelAsync);
    }

    /// <summary>注册固定客户端称号穿戴、聊天称号、成长和升星入口。</summary>
    private void RegisterTitleHandlers()
    {
        RegisterBinary(38, 4, HandleTitleWearAsync);
        RegisterBinary(38, 5, HandleTitleChatAsync);
        RegisterEmpty(38, 6, HandleTitleInfoAsync);
        RegisterBinary(38, 7, HandleTitleGrowthAsync);
        RegisterBinary(38, 8, HandleTitleLevelUpAsync);
    }

    /// <summary>严格读取N个小端整数的固定正文。</summary>
    /// <param name="body">原始正文。</param><param name="count">字段数。</param>
    /// <returns>解码的整数值。</returns>
    private static int[] ReadInts(byte[] body, int count)
    {
        if (body.Length != checked(count * 4))
            throw new InvalidDataException("装扮请求参数长度无效。");
        return Enumerable.Range(0, count).Select(index =>
            BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(index * 4, 4))).ToArray();
    }

    /// <summary>激活准确衣柜编号，成本、唯一事实及属性均随角色候选一起保存。</summary>
    /// <param name="session">当前会话。</param><param name="body">角色编号及装扮编号。</param>
    /// <returns>激活事实保存及客户端差分完成。</returns>
    private async Task HandleDressActivateAsync(ClientSession session, byte[] body)
    {
        int[] values = ReadInts(body, 2);
        if (values[0] != 0 || values[1] <= 0)
            throw new GameplayException("装扮激活请求归属无效。");
        await CommitGameplayAsync(session, candidate => DressHelper.Activate(candidate, config, values[1]));
    }

    /// <summary>穿戴或更换一件已激活装扮，不改变衣柜属性归属。</summary>
    /// <param name="session">当前会话。</param><param name="body">角色编号及装扮编号。</param>
    /// <returns>幻化保存及同步完成。</returns>
    private async Task HandleDressWearAsync(ClientSession session, byte[] body)
    {
        int[] values = ReadInts(body, 2);
        if (values[0] != 0 || values[1] <= 0) throw new GameplayException("装扮穿戴参数无效。");
        await CommitGameplayAsync(session, candidate => DressHelper.Wear(candidate, config, values[1]));
    }

    /// <summary>只取消当前幻化外观，不删除已激活事实和常驻属性。</summary>
    /// <param name="session">当前会话。</param><param name="body">角色编号及装扮编号。</param>
    /// <returns>取消保存及同步完成。</returns>
    private async Task HandleDressTakeOffAsync(ClientSession session, byte[] body)
    {
        int[] values = ReadInts(body, 2);
        if (values[0] != 0 || values[1] <= 0) throw new GameplayException("装扮取消参数无效。");
        await CommitGameplayAsync(session, candidate => DressHelper.TakeOff(candidate, values[1]));
    }

    /// <summary>按当前等级配置消费材料并升级装扮。</summary>
    /// <param name="session">当前会话。</param><param name="body">角色编号及装扮编号。</param>
    /// <returns>升级与材料变更提交完成。</returns>
    private async Task HandleDressLevelUpAsync(ClientSession session, byte[] body)
    {
        int[] values = ReadInts(body, 2);
        if (values[0] != 0 || values[1] <= 0) throw new GameplayException("装扮升级参数无效。");
        await CommitGameplayAsync(session, candidate => DressHelper.LevelUp(candidate, config, values[1]));
    }

    /// <summary>保存客户端杀器显示开关；它只控制表现，不改变战斗属性。</summary>
    /// <param name="session">当前会话。</param><param name="body">开关int。</param>
    /// <returns>显示事实及S44/8回包完成。</returns>
    private async Task HandleDressSwordAsync(ClientSession session, byte[] body)
    {
        int value = ReadInts(body, 1)[0];
        if (value is < 0 or > 1) throw new GameplayException("杀器显示状态无效。");
        await CommitGameplayAsync(session, role => role.Game.Dress.SwordState = value);
        using GameByteWriter data = new(); data.Short(checked((short)value));
        await SendAsync(session, 44, 8, data.ToArray());
    }

    /// <summary>兑换旧装扮模板的一层属性，按原C44/14读取装扮ID及模板条目。</summary>
    /// <param name="session">当前会话。</param><param name="body">装扮ID及成长索引。</param>
    /// <returns>成长事实与属性提交完成。</returns>
    private async Task HandleDressGrowthAsync(ClientSession session, byte[] body)
    {
        int[] values = ReadInts(body, 2);
        if (values[1] == int.MaxValue)
            throw new GameplayException("累计成长应通过专用入口升级。");
        await CommitGameplayAsync(session,
            candidate => DressHelper.ClaimGrowth(candidate, config, values[0], values[1]));
    }

    /// <summary>读取C44/15后回送完整衣柜成长明细。</summary>
    /// <param name="session">当前会话。</param>
    /// <returns>完整明细发送完成。</returns>
    private async Task HandleDressInfoAsync(ClientSession session)
    {
        RoleInfo role = roles.Get(session);
        await SendDressGrowthAsync(session, role);
    }

    /// <summary>领取已完成的旧装扮成长奖励。</summary>
    /// <param name="session">当前会话。</param><param name="body">装扮编号。</param>
    /// <returns>待领奖次数与奖励原子保存完成。</returns>
    private async Task HandleDressClaimAsync(ClientSession session, byte[] body)
    {
        int id = ReadInts(body, 1)[0];
        await CommitGameplayAsync(session, candidate => DressHelper.ClaimReward(candidate, config, id));
    }

    /// <summary>设置头顶称号；零只隐藏显示。</summary>
    /// <param name="session">当前会话。</param><param name="body">角色short与称号int。</param>
    /// <returns>当前头顶显示保存及通知完成。</returns>
    private async Task HandleTitleWearAsync(ClientSession session, byte[] body)
    {
        if (body.Length != 6 || BinaryPrimitives.ReadInt16LittleEndian(body) != 0)
            throw new InvalidDataException("称号穿戴正文无效。");
        int id = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(2));
        await CommitGameplayAsync(session, candidate => TitleHelper.Wear(candidate, id));
    }

    /// <summary>设置符合配置的聊天称号。</summary>
    /// <param name="session">当前会话。</param><param name="body">称号编号。</param>
    /// <returns>聊天称号状态保存及通知完成。</returns>
    private async Task HandleTitleChatAsync(ClientSession session, byte[] body)
    {
        int id = ReadInts(body, 1)[0];
        await CommitGameplayAsync(session, candidate => TitleHelper.WearChat(candidate, config, id));
    }

    /// <summary>请求称号成长数据并回送完整称号成长表。</summary>
    /// <param name="session">当前会话。</param>
    /// <returns>成长明细发送完成。</returns>
    private async Task HandleTitleInfoAsync(ClientSession session)
    {
        RoleInfo role = roles.Get(session);
        await SendTitleGrowthAsync(session, role);
    }

    /// <summary>领取称号旧模板属性成长。</summary>
    /// <param name="session">当前会话。</param><param name="body">称号编号和成长索引。</param>
    /// <returns>属性成长事实提交完成。</returns>
    private async Task HandleTitleGrowthAsync(ClientSession session, byte[] body)
    {
        int[] values = ReadInts(body, 2);
        if (values[1] == int.MaxValue)
            throw new GameplayException("累计成长应通过专用入口升级。");
        await CommitGameplayAsync(session,
            candidate => TitleHelper.ClaimGrowth(candidate, config, values[0], values[1]));
    }

    /// <summary>消费当前称号等级配置的材料后升级至下一层。</summary>
    /// <param name="session">当前会话。</param><param name="body">称号编号。</param>
    /// <returns>材料及新等级保存完成。</returns>
    private async Task HandleTitleLevelUpAsync(ClientSession session, byte[] body)
    {
        int id = ReadInts(body, 1)[0];
        await CommitGameplayAsync(session, role => TitleHelper.LevelUp(role, config, id));
    }

    /// <summary>升级现代累计任务属性，每次消耗一层可用完成次数。</summary>
    /// <param name="session">当前会话。</param><param name="body">TaskTemplateAddUpConfig索引。</param>
    /// <returns>可用完成次数及升级属性保存完成。</returns>
    private async Task HandleAddUpLevelAsync(ClientSession session, byte[] body)
    {
        int index = ReadInts(body, 1)[0];
        await CommitGameplayAsync(session, candidate => ClaimModernGrowth(candidate, index));
    }

    /// <summary>提交一个角色持有外观关联的现代成长等级。</summary>
    /// <param name="role">候选角色。</param><param name="index">真实addUp索引。</param>
    private void ClaimModernGrowth(RoleInfo role, int index)
    {
        if (FlyingSwordAdventureHelper.TryClaimGrowth(role, config, index))
            return;
        foreach (int id in role.Game.Dress.Activated.Keys.Where(id => DressHelper.IsActive(role, id)))
            if (role.Game.Dress.Growth.TryGetValue(id, out var growth) &&
                growth.TryGetValue(int.MaxValue, out AppearanceGrowthInfo? state) &&
                state.Index == int.MaxValue && state.TotalFinish > state.Level &&
                AppearanceConfigHelper.Int(AppearanceConfigCache.For(config).Dresses[id], "index") == index)
            {
                AppearanceGrowthHelper.ClaimAttribute(
                    config.Entry("TaskTemplateAddUpConfig", index), state);
                return;
            }
        foreach (int id in role.Game.Titles.Activated.Keys.Where(id => TitleHelper.IsActive(role, id)))
            if (role.Game.Titles.Growth.TryGetValue(id, out var growth) &&
                growth.TryGetValue(int.MaxValue, out AppearanceGrowthInfo? state) &&
                state.TotalFinish > state.Level &&
                AppearanceConfigHelper.Int(AppearanceConfigCache.For(config).Titles[id], "index") == index)
            {
                AppearanceGrowthHelper.ClaimAttribute(
                    config.Entry("TaskTemplateAddUpConfig", index), state);
                return;
            }
        throw new GameplayException("角色没有该累计成长任务。");
    }

    /// <summary>按真实外观所属index枚举现代成长事实，不混入同编号的旧任务模板。</summary>
    /// <param name="role">角色快照。</param><returns>真实addUp编号与独立成长事实。</returns>
    private IEnumerable<(int Index, AppearanceGrowthInfo State)> ModernGrowthStates(RoleInfo role)
    {
        foreach (var pair in FlyingSwordAdventureHelper.GrowthStates(role))
            yield return pair;
        foreach ((int id, Dictionary<int, AppearanceGrowthInfo> rows) in role.Game.Dress.Growth.OrderBy(pair => pair.Key))
            if (DressHelper.IsActive(role, id) && rows.TryGetValue(int.MaxValue, out var state))
                yield return (AppearanceConfigHelper.Int(AppearanceConfigCache.For(config).Dresses[id], "index"), state);
        foreach ((int id, Dictionary<int, AppearanceGrowthInfo> rows) in role.Game.Titles.Growth.OrderBy(pair => pair.Key))
            if (TitleHelper.IsActive(role, id) && rows.TryGetValue(int.MaxValue, out var state))
                yield return (AppearanceConfigHelper.Int(AppearanceConfigCache.For(config).Titles[id], "index"), state);
    }

    /// <summary>按原LevelUpTaskData.parse编码一个6int现代成长状态，不额外追加数量头。</summary>
    /// <param name="data">编码器。</param><param name="index">配置编号。</param>
    /// <param name="states">该编号真实完成事实。</param>
    private static void WriteModernGrowth(GameByteWriter data, int index, AppearanceGrowthInfo[] states)
    {
        int value = states.Sum(state => state.Progress), finish = states.Sum(state => state.TotalFinish);
        int level = states.Sum(state => state.Level);
        int day = int.Parse(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd",
            CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        int today = states.Where(state => state.Day == day).Sum(state => state.TodayFinish);
        data.Int(index); data.Int(value); data.Int(finish); data.Int(today); data.Int(level); data.Int(0);
    }

    /// <summary>构造原S44/1衣柜初始化数据，角色index、激活记录和26个位置严格按顺序编码。</summary>
    /// <param name="session">目标连接。</param><param name="role">权威角色。</param>
    /// <returns>衣柜与成长初始化发送完成。</returns>
    private async Task SendDressStateAsync(ClientSession session, RoleInfo role)
    {
        using GameByteWriter data = new();
        data.Int(1);
        data.Int(role.Game.Dress.Activated.Count);
        foreach (AppearanceActivationInfo item in role.Game.Dress.Activated.Values.OrderBy(item => item.Id))
        {
            data.Int(item.Id); data.Int(checked((int)item.ExpiresAt)); data.Int(item.Level);
        }
        data.Int(26);
        for (int position = 1; position <= 26; position++)
            data.Int(role.Game.Dress.WornByPosition.GetValueOrDefault(position));
        await SendAsync(session, 44, 1, data.ToArray());
        await SendDressGrowthAsync(session, role);
        using GameByteWriter modern = new();
        var groups = ModernGrowthStates(role).GroupBy(pair => pair.Index).OrderBy(group => group.Key).ToArray();
        modern.Int(groups.Length);
        foreach (var group in groups)
            WriteModernGrowth(modern, group.Key, group.Select(pair => pair.State).ToArray());
        await SendAsync(session, 48, 1, modern.ToArray());
    }

    /// <summary>只将旧TaskTemplate成长写入S44/15，隐藏现代内部隔离索引。</summary>
    /// <param name="session">连接。</param><param name="role">角色快照。</param>
    /// <returns>S44/15分组状态发送完成。</returns>
    private async Task SendDressGrowthAsync(ClientSession session, RoleInfo role)
    {
        using GameByteWriter growth = new();
        var groups = role.Game.Dress.Growth.Where(pair => DressHelper.IsActive(role, pair.Key) &&
            pair.Value.Any(row => row.Key != int.MaxValue)).OrderBy(pair => pair.Key).ToArray();
        growth.Int(groups.Length);
        foreach ((int id, Dictionary<int, AppearanceGrowthInfo> rows) in groups)
        {
            var items = rows.Values.Where(item => item.Index != int.MaxValue).OrderBy(item => item.Index).ToArray();
            growth.Int(id); growth.Int(items.Length);
            foreach (AppearanceGrowthInfo item in items)
            {
                growth.Int(item.Index); growth.Int(item.Level); growth.Int(item.Progress); growth.Int(item.RewardTimes);
            }
        }
        await SendAsync(session, 44, 15, growth.ToArray());
    }

    /// <summary>发送称号初始化及旧称号成长明细。</summary>
    /// <param name="session">目标会话。</param><param name="role">角色。</param>
    /// <returns>激活、显示和成长初始化发送完成。</returns>
    private async Task SendTitleStateAsync(ClientSession session, RoleInfo role)
    {
        using GameByteWriter data = new();
        data.Int(role.Game.Titles.Activated.Count);
        foreach (AppearanceActivationInfo item in role.Game.Titles.Activated.Values.OrderBy(item => item.Id))
        {
            data.Int(item.Id); data.Int(checked((int)item.ExpiresAt)); data.Int(item.Level);
        }
        await SendAsync(session, 38, 1, data.ToArray());
        await SendTitlePositionAsync(session, role);
        await SendTitleChatAsync(session, role);
        await SendTitleGrowthAsync(session, role);
    }

    /// <summary>发送原S38/6的称号成长分组，不将现代任务写入旧模板索引。</summary>
    /// <param name="session">连接。</param><param name="role">角色。</param>
    /// <returns>称号成长分组发送完成。</returns>
    private async Task SendTitleGrowthAsync(ClientSession session, RoleInfo role)
    {
        using GameByteWriter growth = new();
        var groups = role.Game.Titles.Growth.Where(pair => TitleHelper.IsActive(role, pair.Key) &&
            pair.Value.Any(row => row.Key != int.MaxValue)).OrderBy(pair => pair.Key).ToArray();
        growth.Int(groups.Length);
        foreach ((int id, Dictionary<int, AppearanceGrowthInfo> rows) in groups)
        {
            var items = rows.Values.Where(item => item.Index != int.MaxValue).OrderBy(item => item.Index).ToArray();
            growth.Int(id); growth.Int(items.Length);
            foreach (AppearanceGrowthInfo item in items)
            {
                growth.Int(item.Index); growth.Int(item.Level); growth.Int(item.Progress);
            }
        }
        await SendAsync(session, 38, 6, growth.ToArray());
    }

    /// <summary>通知单项激活或等级变化，S44/2与S44/6字段顺序不同。</summary>
    /// <param name="session">目标连接。</param><param name="role">保存后的角色。</param>
    /// <param name="id">装扮编号。</param><param name="levelUp">是否升级回包。</param>
    /// <returns>激活或升级差分发送完成。</returns>
    private async Task SendDressActivationAsync(ClientSession session, RoleInfo role, int id, bool levelUp = false)
    {
        AppearanceActivationInfo item = role.Game.Dress.Activated[id];
        using GameByteWriter data = new();
        data.Int(0); data.Int(id);
        if (levelUp) { data.Int(checked((int)item.ExpiresAt)); data.Int(item.Level); }
        else { data.Int(item.Level); data.Int(checked((int)item.ExpiresAt)); }
        await SendAsync(session, 44, levelUp ? (byte)6 : (byte)2, data.ToArray());
    }

    /// <summary>按准确位置回送S44/3，取消时使用零ID。</summary>
    /// <param name="session">目标连接。</param><param name="role">提交后角色。</param>
    /// <param name="position">准确装扮位置，取消时仍使用同一位置并下发零ID。</param>
    /// <returns>当前幻化或取消差分发送完成。</returns>
    private async Task SendDressPositionAsync(ClientSession session, RoleInfo role, int position)
    {
        int id = role.Game.Dress.WornByPosition.GetValueOrDefault(position);
        using GameByteWriter data = new();
        data.Int(0); data.Int(position); data.Int(role.Game.Dress.WornByPosition.GetValueOrDefault(position));
        await SendAsync(session, 44, id == 0 ? (byte)4 : (byte)3, data.ToArray());
    }

    /// <summary>将称号当前激活期限回送给旧Title客户端解析器。</summary>
    /// <param name="session">目标连接。</param><param name="role">角色。</param><param name="id">称号ID。</param>
    /// <returns>当前激活状态发送完成。</returns>
    private async Task SendTitleActivationAsync(ClientSession session, RoleInfo role, int id)
    {
        AppearanceActivationInfo item = role.Game.Titles.Activated[id];
        using GameByteWriter data = new();
        data.Int(id); data.Int(checked((int)item.ExpiresAt)); data.Int(item.Level); data.Int(1);
        await SendAsync(session, 38, 2, data.ToArray());
    }

    /// <summary>通知头顶称号状态，零表示客户端隐藏。</summary>
    /// <param name="session">目标连接。</param><param name="role">角色。</param>
    /// <returns>S38/4角色与称号状态发送完成。</returns>
    private async Task SendTitlePositionAsync(ClientSession session, RoleInfo role)
    {
        using GameByteWriter data = new(); data.Int(0); data.Int(role.Game.Titles.WornTitleId);
        await SendAsync(session, 38, 4, data.ToArray());
    }

    /// <summary>通知聊天称号状态，不改变头顶显示槽。</summary>
    /// <param name="session">目标连接。</param><param name="role">角色。</param>
    /// <returns>S38/5聊天称号发送完成。</returns>
    private async Task SendTitleChatAsync(ClientSession session, RoleInfo role)
    {
        using GameByteWriter data = new(); data.Int(role.Game.Titles.ChatTitleId);
        await SendAsync(session, 38, 5, data.ToArray());
    }

    /// <summary>比较提交前后衣柜事实，仅在变化时刷新对应客户端面板状态。</summary>
    /// <param name="session">连接。</param><param name="before">旧状态。</param><param name="after">新状态。</param>
    /// <returns>所有变化的衣柜和现代成长差分发送完成。</returns>
    private async Task SendDressChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        DressStateInfo old = before.Game.Dress, current = after.Game.Dress;
        foreach (int id in old.Activated.Keys.Except(current.Activated.Keys).Order())
            await SendAsync(session, 44, 5, Integers(0, id));
        foreach ((int id, AppearanceActivationInfo state) in current.Activated.OrderBy(pair => pair.Key))
            if (!old.Activated.TryGetValue(id, out AppearanceActivationInfo? previous))
                await SendDressActivationAsync(session, after, id);
            else if (state.Level != previous.Level || state.ExpiresAt != previous.ExpiresAt)
                await SendDressActivationAsync(session, after, id, true);
        foreach (int position in old.WornByPosition.Keys.Union(current.WornByPosition.Keys).Order())
            if (old.WornByPosition.GetValueOrDefault(position) != current.WornByPosition.GetValueOrDefault(position))
                await SendDressPositionAsync(session, after, position);
        if (!AppearanceEquals(old.Growth, current.Growth))
            await SendDressGrowthAsync(session, after);
        var oldModern = ModernGrowthStates(before).GroupBy(pair => pair.Index)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.State).ToArray());
        var newModern = ModernGrowthStates(after).GroupBy(pair => pair.Index).ToArray();
        foreach (var group in newModern)
        {
            AppearanceGrowthInfo[] states = group.Select(pair => pair.State).ToArray();
            if (oldModern.TryGetValue(group.Key, out var previous) && AppearanceEquals(previous, states))
                continue;
            using GameByteWriter data = new(); WriteModernGrowth(data, group.Key, states);
            await SendAsync(session, 48, 2, data.ToArray());
        }
        int[] removed = oldModern.Keys.Except(newModern.Select(group => group.Key)).ToArray();
        if (removed.Length > 0)
            await SendAsync(session, 48, 6, Integers(new[] { removed.Length }.Concat(removed).ToArray()));
    }

    /// <summary>比较称号事实并在激活、成长或显示变化时刷新客户端。</summary>
    /// <param name="session">连接。</param><param name="before">旧状态。</param><param name="after">新状态。</param>
    /// <returns>已提交称号变化发送完成。</returns>
    private async Task SendTitleChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        TitleStateInfo old = before.Game.Titles, current = after.Game.Titles;
        foreach (int id in old.Activated.Keys.Except(current.Activated.Keys).Order())
            await SendAsync(session, 38, 3, Integers(id));
        foreach ((int id, AppearanceActivationInfo state) in current.Activated.OrderBy(pair => pair.Key))
            if (!old.Activated.TryGetValue(id, out var previous) ||
                state.Level != previous.Level || state.ExpiresAt != previous.ExpiresAt)
                await SendTitleActivationAsync(session, after, id);
        if (old.WornTitleId != current.WornTitleId)
            await SendTitlePositionAsync(session, after);
        if (old.ChatTitleId != current.ChatTitleId)
            await SendTitleChatAsync(session, after);
        if (!AppearanceEquals(old.Growth, current.Growth))
            await SendTitleGrowthAsync(session, after);
    }

    /// <summary>跨深克隆候选比较规则化JSON快照，避免漏掉嵌套成长进度差异。</summary>
    /// <typeparam name="T">当前外观事实类型。</typeparam>
    /// <param name="left">旧可变事实。</param><param name="right">新可变事实。</param>
    /// <returns>两侧序列化状态相同。</returns>
    private static bool AppearanceEquals<T>(T left, T right) =>
        JsonSerializer.Serialize(left, AppearanceJson) == JsonSerializer.Serialize(right, AppearanceJson);
}
