using Google.Protobuf;

namespace WebGame.Server;

/// <summary>固定客户端UserMail系统8，列表只在登录主动下发，不注册不存在的C8/1。</summary>
public sealed partial class NetworkEngine
{
    /// <summary>用固定codec对应的真实强类型请求登记详情、删除与附件领取。</summary>
    private void RegisterMailHandlers()
    {
        RegisterProtobuf(8, 2, MailProtocol.MailDetailsRequest.Parser, HandleMailDetailsAsync, rejectUnknownFields: true);
        RegisterProtobuf(8, 3, MailProtocol.MailDeleteRequest.Parser, HandleMailDeleteAsync, rejectUnknownFields: true);
        RegisterProtobuf(8, 4, MailProtocol.MailClaimRequest.Parser, HandleMailClaimAsync, rejectUnknownFields: true);
    }

    /// <summary>详情读取同角色提交保存已读事实，再返回完整邮件。</summary>
    /// <param name="session">准确在线角色会话。</param><param name="request">optional uid，业务必须存在。</param>
    /// <returns>读取保存及S8/2发送任务。</returns>
    private async Task HandleMailDetailsAsync(ClientSession session, MailProtocol.MailDetailsRequest request)
    {
        if (!request.HasUid) throw new InvalidDataException("邮件详情缺少编号。");
        RoleInfo role = roles.Get(session);
        MailInfo? mail = role.Game.Mail.Mails.FirstOrDefault(value => value.Uid == request.Uid);
        if (mail is null || !mail.Read)
            role = await CommitGameplayAsync(session, candidate => MailHelper.Read(candidate, request.Uid));
        await SendAsync(session, 8, 2, new MailProtocol.MailDetailsResponse
        {
            MailData = MailMessage(role.Game.Mail.Mails.First(value => value.Uid == request.Uid))
        }.ToByteArray());
    }

    /// <summary>删除仅作用于本角色已读且已处理附件的邮件。</summary>
    /// <param name="session">当前角色。</param><param name="request">正数uid或-1。</param>
    /// <returns>角色提交及差异同步任务。</returns>
    private async Task HandleMailDeleteAsync(ClientSession session, MailProtocol.MailDeleteRequest request)
    {
        if (!request.HasUid) throw new InvalidDataException("删除邮件缺少编号。");
        await CommitGameplayAsync(session, candidate => MailHelper.Delete(candidate, request.Uid));
    }

    /// <summary>批量领取附件并将领取状态与经济同次保存，重复请求仅回传权威状态。</summary>
    /// <param name="session">当前角色。</param><param name="request">归属当前角色的邮件列表。</param>
    /// <returns>提交、背包通知和S8/4发送任务。</returns>
    private async Task HandleMailClaimAsync(ClientSession session, MailProtocol.MailClaimRequest request)
    {
        RoleInfo role = await CommitGameplayAsync(session, candidate => MailHelper.Claim(candidate, config, request.Uids));
        MailProtocol.MailClaimResponse response = new();
        response.Mails.Add(request.Uids.Select(uid => MailMessage(role.Game.Mail.Mails.First(mail => mail.Uid == uid))));
        await SendAsync(session, 8, 4, response.ToByteArray());
    }

    /// <summary>登录发送个人邮箱全量；先清空并填充首包，超长余量用原生新增消息补齐。</summary>
    /// <param name="session">准确角色会话。</param><param name="role">权威角色状态。</param>
    /// <returns>S8/1发送任务。</returns>
    private async Task SendMailListAsync(ClientSession session, RoleInfo role)
    {
        // doMailData会清空旧列表，后续doAddMail向首部插入；从旧到新追加才能保持最终倒序。
        MailProtocol.MailData[] mails = role.Game.Mail.Mails.OrderBy(mail => mail.SendTime).ThenBy(mail => mail.Uid)
            .Select(MailMessage).ToArray();
        MailProtocol.MailListResponse response = new();
        int offset = 0, size = 0;
        while (offset < mails.Length)
        {
            int entrySize = 1 + CodedOutputStream.ComputeMessageSize(mails[offset]);
            if (entrySize > MailHelper.MaximumBodyLength - size) break;
            size += entrySize;
            offset++;
        }
        response.Mails.Add(mails.Take(offset).Reverse());
        await SendAsync(session, 8, 1, response.ToByteArray());
        foreach (MailProtocol.MailData mail in mails.Skip(offset))
            await SendAsync(session, 8, 5, new MailProtocol.MailAddResponse { Mail = mail }.ToByteArray());
    }

    /// <summary>保存成功后发布新增、删除和状态变化，不在候选计算内发包。</summary>
    /// <param name="session">当前在线角色。</param><param name="before">保存前角色。</param>
    /// <param name="after">已保存角色。</param><returns>按客户端8号系统顺序发送完成任务。</returns>
    private async Task SendMailChangesAsync(ClientSession session, RoleInfo before, RoleInfo after)
    {
        Dictionary<int, MailInfo> old = before.Game.Mail.Mails.ToDictionary(mail => mail.Uid);
        HashSet<int> current = after.Game.Mail.Mails.Select(mail => mail.Uid).ToHashSet();
        MailProtocol.MailDeleteResponse removed = new();
        removed.Uids.Add(old.Keys.Where(uid => !current.Contains(uid)).Order());
        // 系统邮件可溢出显示容量，批删也按最坏int32编码控制正文长度。
        foreach (int[] ids in removed.Uids.Chunk(10000))
        {
            MailProtocol.MailDeleteResponse chunk = new();
            chunk.Uids.Add(ids);
            await SendAsync(session, 8, 3, chunk.ToByteArray());
        }
        foreach (MailInfo mail in after.Game.Mail.Mails)
        {
            if (!old.TryGetValue(mail.Uid, out MailInfo? previous))
                await SendAsync(session, 8, 5, new MailProtocol.MailAddResponse { Mail = MailMessage(mail) }.ToByteArray());
            else if (!MailHelper.SameMessage(previous, mail))
                await SendAsync(session, 8, 2, new MailProtocol.MailDetailsResponse { MailData = MailMessage(mail) }.ToByteArray());
        }
    }

    /// <summary>按固定mailDataProto布局编码完整内容，已领附件仅改变状态不重复创建物品。</summary>
    /// <param name="mail">已保存的个人邮件。</param><returns>强类型PB邮件消息。</returns>
    private static MailProtocol.MailData MailMessage(MailInfo mail) => MailHelper.Message(mail);
}
