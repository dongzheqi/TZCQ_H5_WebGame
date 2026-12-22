using System.Text.Json;

namespace WebGame.Server;

/// <summary>仅修改候选角色邮箱；投递键、附件领取与角色经济由外层单行提交。</summary>
internal static class MailHelper
{
    internal const int MaximumBodyLength = ushort.MaxValue - 2;

    /// <summary>校验个人邮箱及单封协议边界；系统邮件允许超过客户端显示容量，不能阻断结算奖励。</summary>
    /// <param name="role">待保存或加载的角色。</param><param name="config">邮件与附件配置。</param>
    public static void Validate(RoleInfo role, GameConfig config)
    {
        role.Game.Mail.Validate();
        foreach (MailInfo mail in role.Game.Mail.Mails)
            if (new MailProtocol.MailAddResponse { Mail = Message(mail) }.CalculateSize() > MaximumBodyLength)
                throw new InvalidDataException("单封邮件超过客户端协议正文上限。");
        foreach (MailAttachmentInfo item in role.Game.Mail.Mails.SelectMany(mail => mail.Items))
            ValidateReward(config, new RewardInfo(item.Type, item.Id, item.Count));
    }

    /// <summary>按稳定键投递系统邮件；重复键直接成功去重，超过显示容量仍保留全部奖励。</summary>
    /// <param name="role">独立候选角色。</param><param name="config">固定客户端配置。</param>
    /// <param name="deliveryKey">全业务唯一且可重试的投递键。</param><param name="title">邮件标题。</param>
    /// <param name="context">可展示的正文。</param><param name="rewards">服务端确定的全部附件。</param>
    /// <param name="countryWarSeason">附件来源赛期，非国战传0。</param>
    /// <param name="sentAt">可选的业务发生Unix秒，延迟投递仍保留原时间。</param>
    /// <returns>本次新增返回true，已经投递返回false。</returns>
    public static bool Add(RoleInfo role, GameConfig config, string deliveryKey, string title,
        string context, IEnumerable<RewardInfo> rewards, int countryWarSeason = 0, long? sentAt = null)
    {
        if (string.IsNullOrWhiteSpace(deliveryKey) || deliveryKey.Length > 256 ||
            deliveryKey.Any(char.IsControl) || title is null || title.Length > 256 ||
            context is null || context.Length > 16000 || countryWarSeason < 0)
            throw new GameplayException("邮件投递参数无效。");
        MailStateInfo state = role.Game.Mail;
        // 系统投递允许溢出；玩家删除已读邮件后也不会再次收到旧奖励。
        if (state.DeliveryKeys.Contains(deliveryKey)) return false;
        long time = sentAt ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (state.NextUid <= 0 || state.NextUid == int.MaxValue || time is < 0 or > int.MaxValue)
            throw new GameplayException("邮件编号或发送时间超出客户端协议范围。");
        RewardInfo[] attachments = rewards.ToArray();
        foreach (RewardInfo reward in attachments) ValidateReward(config, reward);
        MailInfo mail = new()
        {
            Uid = state.NextUid, DeliveryKey = deliveryKey, Head = title, Context = context,
            SendTime = (int)time, Claimed = attachments.Length == 0,
            Items = attachments.Select(reward => new MailAttachmentInfo
            {
                Type = reward.Type, Id = reward.Id, Count = reward.Count, CountryWarSeason = countryWarSeason
            }).ToList()
        };
        // 留出赛季失效说明空间；包长问题必须在保存、确认outbox之前发现。
        if (new MailProtocol.MailAddResponse { Mail = Message(mail) }.CalculateSize() > MaximumBodyLength - 512)
            throw new GameplayException("邮件内容超过客户端协议上限。");
        state.NextUid++;
        state.Mails.Add(mail);
        state.DeliveryKeys.Add(deliveryKey);
        return true;
    }

    /// <summary>读取自己的邮件并在候选内标记已读；未知编号不泄露其他角色状态。</summary>
    /// <param name="role">候选角色。</param><param name="uid">正数邮件编号。</param>
    /// <returns>本角色的邮件实例。</returns>
    public static MailInfo Read(RoleInfo role, int uid)
    {
        MailInfo mail = Require(role, uid);
        mail.Read = true;
        return mail;
    }

    /// <summary>整批应用所有未领取附件；任何容量失败由外层放弃整个候选。</summary>
    /// <param name="role">独立候选角色。</param><param name="config">固定客户端奖励配置。</param>
    /// <param name="uids">非空且无重复的本角色邮件编号。</param>
    public static void Claim(RoleInfo role, GameConfig config, IEnumerable<int> uids)
    {
        int[] ids = uids.ToArray();
        if (ids.Length == 0 || ids.Length > Capacity(config) || ids.Distinct().Count() != ids.Length)
            throw new GameplayException("邮件领取列表为空、重复或过长。");
        MailInfo[] mails = ids.Select(uid => Require(role, uid)).ToArray();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // 边界投递清理可能稍后拿到账号门；领奖自身仍须阻止抢领已经过期的专属附件。
        foreach (int season in mails.Where(mail => !mail.Claimed).SelectMany(mail => mail.Items)
                     .Where(item => item.CountryWarSeason > 0).Select(item => item.CountryWarSeason).Distinct().ToArray())
        {
            long end = CountryWarHelper.Schedule(config, season).End;
            if (end > 0 && end <= now) ExpireCountryWarItems(role, config, season);
        }
        // 已经领取的编号保持幂等；重发请求不会再次发放附件。
        foreach (MailInfo mail in mails.Where(mail => !mail.Claimed))
        {
            // 在创建或合堆之前传递赛季来源，不能事后改写已存在堆叠的归属。
            foreach (MailAttachmentInfo item in mail.Items)
                RewardHelper.Apply(role, config, [new RewardInfo(item.Type, item.Id, item.Count)],
                    countryWarSeason: item.CountryWarSeason);
            mail.Read = true;
            mail.Claimed = true;
        }
        // 过期说明及领取标记均已确定，在候选发布前确认回执仍可编码。
        MailProtocol.MailClaimResponse response = new();
        response.Mails.Add(mails.Select(Message));
        if (response.CalculateSize() > MaximumBodyLength)
            throw new GameplayException("本批邮件内容过长，请减少同时领取的邮件数量。");
    }

    /// <summary>删除已读且附件已处理的邮件；-1只删除满足条件的已读邮件。</summary>
    /// <param name="role">候选角色。</param><param name="uid">正数编号或客户端删已读哨兵-1。</param>
    public static void Delete(RoleInfo role, int uid)
    {
        if (uid == -1)
        {
            role.Game.Mail.Mails.RemoveAll(mail => mail.Read && mail.Claimed);
            return;
        }
        MailInfo mail = Require(role, uid);
        if (!mail.Read || !mail.Claimed)
            throw new GameplayException("请先阅读并领取全部附件后再删除邮件。");
        role.Game.Mail.Mails.Remove(mail);
    }

    /// <summary>移除指定旧赛期尚未领取的107项专属附件，保留永久奖励及投递去重事实。</summary>
    /// <param name="role">待提交角色。</param><param name="config">专属物品标识配置。</param>
    /// <param name="oldSeason">准确清理的旧赛期，不处理其他赛期。</param>
    /// <returns>实际失效的附件资源项数量。</returns>
    public static int ExpireCountryWarItems(RoleInfo role, GameConfig config, int oldSeason)
    {
        if (oldSeason <= 0) throw new GameplayException("国战附件清理赛期无效。");
        int removed = 0;
        foreach (MailInfo mail in role.Game.Mail.Mails.Where(mail => !mail.Claimed))
        {
            int count = mail.Items.RemoveAll(item => item.Type == 1 && item.CountryWarSeason == oldSeason &&
                IsCountryWarItem(config, item.Id));
            if (count == 0) continue;
            removed += count;
            // 永久附件仍可领取；全部过期时变为普通可读邮件，不能复活旧奖励。
            const string note = "\n本邮件中已到期的赛季专属附件已失效，永久附件保留。";
            if (!mail.Context.EndsWith(note, StringComparison.Ordinal)) mail.Context += note;
            if (mail.Items.Count == 0) mail.Claimed = true;
        }
        return removed;
    }

    /// <summary>按明确清单和cwsItem双重限制判断赛季专属物品，不按750前缀泛化。</summary>
    /// <param name="config">固定物品配置。</param><param name="itemId">待检查物品。</param>
    /// <returns>属于用户确认107项且配置cwsItem为1时为true。</returns>
    public static bool IsCountryWarItem(GameConfig config, int itemId) =>
        (itemId is >= 750001 and <= 750010 or >= 750012 and <= 750040 or 750047 or 750048 or
            >= 751001 and <= 751033 or >= 751101 and <= 751133) &&
        config.Table("ItemConfig").TryGetProperty(itemId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            out JsonElement row) && row.TryGetProperty("cwsItem", out JsonElement flag) && flag.GetInt32() == 1;

    /// <summary>读取固定客户端显示容量及单批领取上限，系统投递不因该显示值拒绝奖励。</summary>
    /// <param name="config">MiscConfig配置。</param><returns>合法的显示容量。</returns>
    public static int Capacity(GameConfig config)
    {
        JsonElement misc = config.Table("MiscConfig");
        int maximum = misc.TryGetProperty("mailMax", out JsonElement value) ? value.GetInt32() : 200;
        return maximum > 0 ? maximum : throw new InvalidDataException("邮件容量配置无效。");
    }

    /// <summary>比较两封邮件会下发的协议字段，避免差分时反复构造PB对象。</summary>
    /// <param name="previous">旧邮件。</param>
    /// <param name="current">新邮件。</param>
    /// <returns>协议可见内容完全一致时为真。</returns>
    internal static bool SameMessage(MailInfo previous, MailInfo current)
    {
        if (previous.Uid != current.Uid || previous.Head != current.Head ||
            previous.Context != current.Context || previous.SendTime != current.SendTime ||
            previous.Read != current.Read || previous.Claimed != current.Claimed ||
            previous.Items.Count != current.Items.Count)
            return false;
        for (int index = 0; index < previous.Items.Count; index++)
        {
            MailAttachmentInfo oldItem = previous.Items[index];
            MailAttachmentInfo newItem = current.Items[index];
            if (oldItem.Type != newItem.Type || oldItem.Id != newItem.Id || oldItem.Count != newItem.Count)
                return false;
        }
        return true;
    }

    /// <summary>按固定mailDataProto编码完整邮件，供保存前包长检查及保存后通知复用。</summary>
    /// <param name="mail">角色所属的完整邮件事实。</param><returns>不共享可变附件集合的协议消息。</returns>
    internal static MailProtocol.MailData Message(MailInfo mail)
    {
        MailProtocol.MailData result = new()
        {
            Head = mail.Head, Context = mail.Context, Uid = mail.Uid, SendTime = mail.SendTime,
            ReadStatus = mail.Read ? 1 : 0, AwardStatus = mail.Claimed ? 1 : 0
        };
        result.Items.Add(mail.Items.Select(item => new MailProtocol.MailItem
        {
            Type = item.Type, Id = item.Id, Count = item.Count
        }));
        return result;
    }

    /// <summary>验证附件资源配置及协议数量边界，不提前发奖或创建物品。</summary>
    /// <param name="config">奖励配置。</param><param name="reward">待投递附件。</param>
    private static void ValidateReward(GameConfig config, RewardInfo reward)
    {
        if (reward.Count <= 0 || reward.Count > BagHelper.MaximumExactInteger ||
            reward.Type is < 0 or > 1 || reward.Id < 0 ||
            reward.Type == 1 && (reward.Id == 0 || reward.Count > int.MaxValue))
            throw new GameplayException("邮件附件资源无效。");
        if (reward.Type == 1) _ = BagHelper.ItemConfig(config, reward.Id);
        else if (reward.Id != 0 && !config.Table("MoneyConfig").TryGetProperty(
            reward.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), out _))
            throw new GameplayException("邮件货币附件配置不存在。");
    }

    /// <summary>只从当前角色邮箱解析正数编号。</summary>
    /// <param name="role">邮件所有者。</param><param name="uid">请求编号。</param><returns>归属正确的邮件。</returns>
    private static MailInfo Require(RoleInfo role, int uid) => uid > 0
        ? role.Game.Mail.Mails.FirstOrDefault(mail => mail.Uid == uid) ??
            throw new GameplayException("邮件不存在或不属于当前角色。")
        : throw new GameplayException("邮件编号无效。");
}
