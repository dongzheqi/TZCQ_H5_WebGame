using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;

namespace WebGame.Server;

/// <summary>首阶段账号校验、双槽建角和角色进入流程。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>将登录路由直接绑定固定客户端的生成消息和强类型处理方法。</summary>
    private void RegisterLoginHandlers()
    {
        RegisterProtobuf(255, 1, Protocol.c2sCheckPassWord.Parser, CheckPasswordAsync, PacketStage.Authentication);
        RegisterProtobuf(255, 4, Protocol.c2sQueryList.Parser, QueryRolesAsync, PacketStage.Authenticated,
            rejectUnknownFields: true);
        RegisterProtobuf(255, 6, Protocol.c2sRandomName.Parser, RandomNameAsync, PacketStage.Authenticated);
        RegisterProtobuf(255, 2, Protocol.c2sCreateActor.Parser, CreateRoleAsync, PacketStage.Authenticated);
        RegisterProtobuf(255, 5, Protocol.c2sEnterGame.Parser, EnterGameAsync, PacketStage.Authenticated);
    }

    /// <summary>消费本地票据，并在旧角色保存成功后原子交接账号归属。</summary>
    /// <param name="session">尚未认证的新会话。</param><param name="request">已通过必填及类型校验的认证消息。</param>
    /// <returns>认证及归属交接完成的任务。</returns>
    private async Task CheckPasswordAsync(ClientSession session, Protocol.c2sCheckPassWord request)
    {
        if (session.AccountId != 0)
            throw new InvalidDataException("连接不能重复认证。");
        int serverId = request.ServerId;
        string account = request.Account;
        string token = request.Password;
        if (serverId != settings.ServerId || !tickets.TryConsume(token, account, serverId, out int accountId))
        {
            await SendAsync(session, 255, 1, PacketHelper.Result(serverId != settings.ServerId ? 7 : 1));
            return;
        }
        SemaphoreSlim gate = AccountGate(accountId);
        // 真人优先；等待旧会话动作结束必须释放账号门，否则其最后回调无法完成。
        while (true)
        {
            await gate.WaitAsync();
            if (!accounts.TryGetValue(accountId, out ClientSession? previous))
                break;
            previous.Cancel();
            gate.Release();
            try { await EndSessionAsync(previous, registerOffline: false); }
            catch (Exception ex)
            {
                UIMessage.SendUIMsg($"重复登录交接保存失败：{ex.GetType().Name}");
                await SendAsync(session, 255, 1, PacketHelper.Result(6));
                return;
            }
        }
        try
        {
            if (stopping)
                return;
            // 认证阶段不再写数据库；缓存待写状态由周期存档统一落库，原离线池保留到完整选角。
            // 与停止快照共用短准入锁，锁内重新核对连接，避免清理后迟到发布。
            lock (admission)
            {
                if (stopping || session.InputStop.IsCancellationRequested || session.Completed.Task.IsCompleted)
                    return;
                session.AccountId = accountId;
                session.Account = account;
                session.LoginAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                accounts[accountId] = session;
            }
            await SendAsync(session, 255, 1, PacketHelper.Result(0));
        }
        catch (Exception ex) when (ex is not WebSocketException and not OperationCanceledException)
        {
            // 旧实例确认或待保存登记失败不能宣布接管成功；原池继续等待权威重读。
            UIMessage.SendUIMsg($"账号认证交接未完成：{ex.GetType().Name}");
            await SendAsync(session, 255, 1, PacketHelper.Result(6));
        }
        finally
        {
            gate.Release();
            NotifyOnline();
        }
    }

    /// <summary>按合法性别生成本地候选名称，不为其他登录消息承担分发职责。</summary>
    /// <param name="session">已持有账号门的认证会话。</param><param name="request">随机名请求。</param>
    /// <returns>随机名称发送完成的任务。</returns>
    private Task RandomNameAsync(ClientSession session, Protocol.c2sRandomName request)
    {
        int sex = request.Sex;
        if (sex is < 0 or > 1)
            throw new InvalidDataException("随机名称性别无效。");
        return SendAsync(session, 255, 6, PacketHelper.Write(output =>
        {
            PacketHelper.Int(output, 1, sex);
            PacketHelper.Text(output, 2, "勇士" + RandomNumberGenerator.GetInt32(1000, 10000));
            PacketHelper.Int(output, 3, 0);
        }));
    }

    /// <summary>从数据库和待保存缓存构建双槽角色列表，重建派生面板后填写职业战斗力。</summary>
    /// <param name="session">持有账号门的会话。</param><param name="request">已验证为空的角色列表请求。</param>
    /// <returns>角色列表发送完成的任务。</returns>
    private async Task QueryRolesAsync(ClientSession session, Protocol.c2sQueryList request)
    {
        List<RoleInfo> list;
        try
        {
            list = roles.Merge(session.AccountId, repository.GetRoles(session.AccountId, settings.ServerId));
            // StateJson不保存派生面板；列表power需要先从当前固定配置恢复属性。
            foreach (RoleInfo role in list)
                RoleAttrHelper.Recalculate(role, config);
        }
        catch (Exception ex)
        {
            UIMessage.SendUIMsg($"角色列表读取失败：{ex.GetType().Name}");
            await SendAsync(session, 255, 4, QueryList(session, [], -1));
            return;
        }
        await SendAsync(session, 255, 4, QueryList(session, list, 0));
    }

    /// <summary>编码含必需平台字段、出生区服及职业攻击上限power的角色列表。</summary>
    /// <param name="session">已认证账号。</param><param name="list">成功取得的角色列表。</param>
    /// <param name="result">明确的成功或错误码。</param><returns>列表协议正文。</returns>
    private byte[] QueryList(ClientSession session, List<RoleInfo> list, int result) => PacketHelper.Write(output =>
    {
        PacketHelper.Int(output, 1, result);
        PacketHelper.Text(output, 2, session.Account);
        PacketHelper.Int(output, 3, session.AccountId);
        foreach (RoleInfo role in list)
        {
            PacketHelper.Nested(output, 4, PacketHelper.Write(actor =>
            {
                PacketHelper.Double(actor, 1, role.ActorId);
                PacketHelper.Double(actor, 2, RoleAttrHelper.GetPower(role));
                PacketHelper.Text(actor, 3, role.Name);
                PacketHelper.Int(actor, 4, role.Job);
                PacketHelper.Int(actor, 5, ExpHelper.DisplayLevel(role));
                PacketHelper.Int(actor, 6, 0);
                PacketHelper.Int(actor, 7, role.Sex);
                PacketHelper.Int(actor, 8, (int)Math.Min(role.LastLogoutAt, int.MaxValue));
                PacketHelper.Int(actor, 9, 0);
                PacketHelper.Int(actor, 10, role.ServerId);
                PacketHelper.Int(actor, 11, 1010002);
                PacketHelper.Int(actor, 12, 0);
            }));
        }
        PacketHelper.Text(output, 5, settings.ServerName);
        PacketHelper.Text(output, 6, "local");
    });

    /// <summary>创建数据库已经提交的角色，按客户端约定始终返回 actorId 和 ret。</summary>
    /// <param name="session">建角账号会话。</param><param name="request">已解码的建角请求。</param>
    /// <returns>事务提交或失败结果已返回的任务。</returns>
    private async Task CreateRoleAsync(ClientSession session, Protocol.c2sCreateActor request)
    {
        string name = request.Name.Trim();
        int sex = request.Sex, job = request.Job;
        long actorId = 0;
        int result = 0;
        if (session.Ready)
            result = -3;
        else if (job is < 1 or > 3 || sex is < 0 or > 1)
            result = -8;
        else if (name.Length is < 2 or > 12 || name.EnumerateRunes().Any(rune =>
                     Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format ||
                     rune.Value == 0xFFFD))
            result = -12;
        else
        {
            try { actorId = repository.CreateRole(session.AccountId, settings.ServerId, name, job, sex).ActorId; }
            catch (ArgumentException) { result = -9; }
            catch (RoleCreationException ex) { result = ex.Ret; }
            catch (Exception ex)
            {
                UIMessage.SendUIMsg($"建角保存失败：{ex.GetType().Name}");
                result = -1;
            }
        }
        await SendAsync(session, 255, 2, PacketHelper.Write(output =>
        {
            PacketHelper.Double(output, 1, actorId);
            PacketHelper.Int(output, 2, result);
        }));
    }

    /// <summary>验证角色归属并初始化首地图；成功码必须为一，随后才发送角色状态。</summary>
    /// <param name="session">当前账号所有者。</param><param name="request">已解码的选角请求。</param>
    /// <returns>入场初始化完成或错误结果已返回的任务。</returns>
    private async Task EnterGameAsync(ClientSession session, Protocol.c2sEnterGame request)
    {
        double requested = request.ActorId;
        if (!double.IsFinite(requested) || requested <= 0 || requested > 9007199254740991d ||
            Math.Truncate(requested) != requested || session.Ready || session.ActorId != 0)
        {
            await SendAsync(session, 255, 5, PacketHelper.Result(-3));
            return;
        }
        RoleInfo? role;
        try
        {
            role = roles.Merge(session.AccountId, repository.GetRoles(session.AccountId, settings.ServerId))
                .FirstOrDefault(item => item.ActorId == (long)requested);
        }
        catch (Exception ex)
        {
            UIMessage.SendUIMsg($"角色存档读取失败：{ex.GetType().Name}");
            await SendAsync(session, 255, 5, PacketHelper.Result(-1));
            return;
        }
        if (role is null)
        {
            await SendAsync(session, 255, 5, PacketHelper.Result(-5));
            return;
        }
        bool successSent = false;
        try
        {
            // 私人挑战运行实例不跨登录恢复；先按已确认的副本归一规则返回安全地图。
            NormalizeDragonDungeonLogin(role);
            NormalizeStrongerTreasureLogin(role);
            NormalizeAscensionRoadLogin(role);
            MainlandSupportHelper.NormalizeLogin(role, config);
            // 禁止将异常或其他地图存档静默改写为首地图。
            if (!config.IsOpenMap(role.InstanceId, role.MapId) ||
                !config.IsWalkable(role.InstanceId, role.MapId, role.X, role.Y))
            {
                await SendAsync(session, 255, 5, PacketHelper.Result(-3));
                return;
            }
            NoviceGiftHelper.Initialize(role, config);
            GameplayEventHelper.Refresh(role, config);
            // 断电遗留的在线限定Buff仍须在新登录实例清理。
            BuffHelper.RemoveOnLogout(role);
            RoleAttrHelper.Recalculate(role, config);
            session.ActorId = role.ActorId;
            role = roles.Attach(role, session);
            // 待保存缓存优先于登录读取候选，归属绑定后再清在线限定来源并重建，覆盖脏缓存重登路径。
            role = await CommitGameplayAsync(session, candidate =>
            {
                NormalizeDragonDungeonLogin(candidate);
                NormalizeStrongerTreasureLogin(candidate);
                NormalizeAscensionRoadLogin(candidate);
                MainlandSupportHelper.NormalizeLogin(candidate, config);
                BuffHelper.RemoveOnLogout(candidate);
                MainlandSupportHelper.OnLogin(candidate, config);
                // 仅真人确认入游记录战令登录事实，机器人准入不经过本入口。
                CountryWarPassHelper.RecordLogin(candidate, config);
                // 登录福利按真人成功选角日去重，不用角色年龄或机器人准入代替。
                RedPacketActivityHelper.OnRealLogin(candidate, config);
            }, notify: false);
            await SettleDragonTreasureRanksAsync(session);
            role = roles.Get(session);
            if (role.Hp == 0)
            {
                // 本地规则：死亡重登免费回盟重；客户端拒绝创建HP为零的主角色实体。
                // 必须先提交复活位置和血蓝，再发送入游成功，禁止仅修饰网络包掩盖死档。
                SceneInfo town = config.GetMap(50003, 7003);
                role = await CommitGameplayAsync(session, candidate =>
                {
                    candidate.MapId = town.SceneId;
                    candidate.InstanceId = town.InstanceId;
                    candidate.X = town.BornX;
                    candidate.Y = town.BornY;
                    candidate.Hp = candidate.HpMax;
                    candidate.Mp = candidate.MpMax;
                });
            }
            // 客户端ret=1触发initLogin，必须先重置客户端再发送各模块状态。
            await SendAsync(session, 255, 5, PacketHelper.Result(1));
            successSent = true;
            await InitializeGameAsync(session, role);
            // 初始化完整完成才撤销内存原池，数据库删除由周期存档统一执行。
            await RemoveOfflineHangupForLoginAsync(session.AccountId);
            // 仅完整初始化成功的在线实例启动时钟。
            StartRoleTimer(session);
            NotifyOnline();
        }
        catch (Exception ex)
        {
            // 初始化可能已登记场景成员；离场后才释放所有权，避免幽灵实体和半入场会话。
            try
            {
                if (session.Ready)
                    await LeaveSceneAsync(session);
            }
            catch (Exception cleanupError)
            {
                // 离场已独立撤销成员；保留原初始化错误，不让附属清理故障跳过失败响应。
                UIMessage.SendLogger($"入场失败后的离场清理异常：{cleanupError.GetType().Name}。");
            }
            finally
            {
                roles.Detach(session);
                session.Ready = false;
                session.ActorId = 0;
                session.Movement = null;
                if (successSent)
                    session.Cancel();
                NotifyOnline();
            }
            UIMessage.SendUIMsg($"入场初始化未完成：{ex.GetType().Name}。");
            if (!successSent && ex is not (WebSocketException or OperationCanceledException))
                await SendAsync(session, 255, 5, PacketHelper.Result(-1));
        }
    }

    /// <summary>仅对定义为无正文的已实现请求执行空检查。</summary>
    /// <param name="body">实际正文；存在内容时拒绝。</param>
    private static void RequireEmpty(byte[] body)
    {
        if (body.Length != 0)
            throw new InvalidDataException("该请求不接受正文。");
    }

    /// <summary>每个连接只记录一次未实现路由，不发送通用空回包。</summary>
    /// <param name="session">保存去重集合的会话。</param><param name="packet">未实现消息。</param>
    private static void LogUnsupported(ClientSession session, GamePacket packet)
    {
        if (session.UnknownMessages.Add((packet.SystemId << 8) | packet.MessageId))
        {
            //UIMessage.SendLogger($"尚未实现 {packet.SystemId}/{packet.MessageId}，正文 {packet.Body.Length} 字节。");
        }
    }
}
