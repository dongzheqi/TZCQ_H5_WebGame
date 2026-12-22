using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WebGame.Server;

/// <summary>国战边界、事件方案、冻结快照和可恢复投递清单的公共数据库账本。</summary>
internal sealed class CountryWarPublicState
{
    private readonly PublicStateStore<CountryWarPublicInfo> storage;
    private State state;
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };

    /// <summary>读取本服公共数据库账本；数据损坏时拒绝继续结算，不能重新抽取事件。</summary>
    /// <param name="serverId">公共状态所属服务器编号。</param>
    public CountryWarPublicState(int serverId)
    {
        storage = new PublicStateStore<CountryWarPublicInfo>(serverId);
        state = FromEntity(storage.Load(() => ToEntity(new State())));
        if (state.Seed <= 0 || state.Seasons is null || state.Plans is null || state.Outbox is null || state.BossRuns is null ||
            state.Projections is null || state.Events is null ||
            state.Outbox.Select(value => value.Key).Distinct().Count() != state.Outbox.Count ||
            state.Outbox.Any(value => value.ActorId <= 0 || value.ActorId > BagHelper.MaximumExactInteger ||
                value.AccountId <= 0 || value.Season <= 0 || value.SentAt <= 0 || value.Key.Length == 0 ||
                value.Kind is not ("mail" or "cleanup") || value.Rewards is null) ||
            state.Seasons.Any(value => value.Key <= 0 || value.Value is null ||
                value.Value.Assignments is null || value.Value.Positions is null || value.Value.Days is null ||
                value.Value.Assignments.Any(assignment => assignment.Key <= 0 || assignment.Value is < 1 or > 7) ||
                value.Value.Positions.Any(position => position.Key <= 0 || position.Value is < 1 or > 3) ||
                value.Value.Days.Select(snapshot => snapshot.At).Distinct().Count() != value.Value.Days.Count ||
                value.Value.Days.Any(snapshot => !ValidSettlement(snapshot)) ||
                value.Value.Final is not null && !ValidSettlement(value.Value.Final)) ||
            state.Plans.Any(value => value.Value is null || value.Value.Season <= 0 || value.Value.Story != 1 ||
                value.Value.Day <= 0 || value.Value.Cities is null || value.Value.Cities.Count != 5 ||
                !value.Value.Cities.Values.Order().SequenceEqual(Enumerable.Range(1, 5))))
            throw new InvalidDataException("国战公共状态损坏。");
    }

    /// <summary>拒绝不完整冻结结果，避免重启后按损坏快照投递或重算已完成边界。</summary>
    /// <param name="snapshot">公共数据库账本中的结算快照。</param><returns>字段和唯一名次均有效。</returns>
    private static bool ValidSettlement(Settlement snapshot) =>
        snapshot is not null && snapshot.At > 0 && snapshot.Day > 0 && snapshot.Cities is not null &&
        snapshot.Cities.All(value => value.Key > 0 && value.Value is >= 1 and <= 7) &&
        snapshot.Scores is not null && snapshot.Scores.Count == 7 &&
        snapshot.Scores.Keys.Order().SequenceEqual(Enumerable.Range(1, 7)) &&
        snapshot.Scores.Values.All(value => value >= 0) &&
        snapshot.Camps is not null && snapshot.Camps.Order().SequenceEqual(Enumerable.Range(1, 7)) &&
        snapshot.Participants is not null && snapshot.Participants.All(value => value is not null &&
            value.ActorId > 0 && value.ActorId <= BagHelper.MaximumExactInteger && value.AccountId > 0 &&
            value.Camp is >= 1 and <= 7 && value.Story == 1 && value.Name is not null &&
            value.Power >= 0 && value.Power <= BagHelper.MaximumExactInteger &&
            value.DisplayedLevel >= 0 && value.Position is >= 1 and <= 6) &&
        snapshot.Participants.Select(value => value.ActorId).Distinct().Count() == snapshot.Participants.Count;

    /// <summary>取得已发布只读快照；修改必须通过复制再提交。</summary>
    /// <returns>不可由调用方直接修改的公共状态。</returns>
    public State Read()
    {
        storage.EnsureAvailable();
        return Volatile.Read(ref state);
    }

    /// <summary>深复制公共对象，避免保存失败污染已发布状态。</summary>
    /// <returns>独立候选。</returns>
    public State Copy()
    {
        storage.EnsureAvailable();
        return JsonSerializer.Deserialize<State>(JsonSerializer.Serialize(state, Options), Options)!;
    }

    /// <summary>完整候选保存并确认后才发布内存，调用方持国战门且不等待账号门。</summary>
    /// <param name="candidate">完整候选。</param>
    public void Save(State candidate)
    {
        // 数据库确认成功前保留原快照，避免保存失败污染结算边界。
        storage.Save(ToEntity(candidate));
        Volatile.Write(ref state, candidate);
    }

    /// <summary>由周期存档将最新国战公共状态写回数据库。</summary>
    public void Flush() => storage.Flush();

    /// <summary>将运行时字典和列表转换为实体工具可递归保存的公开字段树。</summary>
    /// <param name="value">完整运行时状态。</param>
    /// <returns>所有数据库主键均为零的新实体图。</returns>
    private static CountryWarPublicInfo ToEntity(State value) => new()
    {
        Seed = value.Seed,
        Seasons = value.Seasons.OrderBy(row => row.Key).Select((row, index) => new CountryWarSeasonEntryInfo
        {
            Sequence = index, EntryKey = row.Key, Value = new CountryWarSeasonEntityInfo
            {
                InitialAssigned = row.Value.InitialAssigned,
                Assignments = row.Value.Assignments.OrderBy(item => item.Key)
                    .Select((item, order) => new CountryWarLongIntEntityInfo { Sequence = order, EntryKey = item.Key, Value = item.Value }).ToListSafe(),
                Positions = row.Value.Positions.OrderBy(item => item.Key)
                    .Select((item, order) => new CountryWarLongIntEntityInfo { Sequence = order, EntryKey = item.Key, Value = item.Value }).ToListSafe(),
                PositionAt = row.Value.PositionAt,
                Days = row.Value.Days.Select((item, order) => ToEntity(item, order)).ToListSafe(),
                Final = row.Value.Final is null ? null : ToEntity(row.Value.Final, 0)
            }
        }).ToListSafe(),
        Plans = value.Plans.OrderBy(row => row.Key, StringComparer.Ordinal)
            .Select((row, index) => new CountryWarPlanEntryInfo
            {
                Sequence = index, EntryKey = row.Key,
                Value = new CountryWarPlanEntityInfo
                {
                    Season = row.Value.Season, Story = row.Value.Story, Day = row.Value.Day,
                    Cities = row.Value.Cities.OrderBy(item => item.Key)
                        .Select((item, order) => new CountryWarIntIntEntityInfo { Sequence = order, EntryKey = item.Key, Value = item.Value }).ToListSafe()
                }
            }).ToListSafe(),
        Outbox = value.Outbox.Select((item, index) => new CountryWarDeliveryEntityInfo
        {
            Sequence = index, OperationKey = item.Key, Kind = item.Kind, ActorId = item.ActorId, AccountId = item.AccountId,
            Season = item.Season, SentAt = item.SentAt, Title = item.Title, ContextParts = SplitText(item.Context),
            Rewards = item.Rewards.Select((reward, order) => new CountryWarRewardEntityInfo
            {
                Sequence = order, Type = reward.Type, RewardId = reward.Id, Count = reward.Count
            }).ToListSafe()
        }).ToListSafe(),
        BossRuns = value.BossRuns.Order(StringComparer.Ordinal)
            .Select((item, index) => new CountryWarStringEntityInfo { Sequence = index, Value = item }).ToListSafe(),
        Projections = value.Projections.OrderBy(row => row.Key).Select((row, index) => new CountryWarProjectionEntryInfo
        {
            Sequence = index, EntryKey = row.Key,
            Value = row.Value.Select((item, order) => new CountryWarProjectionEntityInfo
            {
                Sequence = order, At = item.At, Season = item.Season, Story = item.Story, Camp = item.Camp,
                Power = item.Power, DisplayedLevel = item.DisplayedLevel, Name = item.Name
            }).ToListSafe()
        }).ToListSafe(),
        Events = value.Events.OrderBy(row => row.Key).Select((row, index) => new CountryWarEventEntryInfo
        {
            Sequence = index, EntryKey = row.Key,
            Value = row.Value.Select((item, order) => new CountryWarEventEntityInfo
            {
                Sequence = order, EventSequence = item.Sequence, At = item.At, Season = item.Season, Story = item.Story,
                Kind = item.Kind, Camp = item.Camp, City = item.City, ActorId = item.ActorId,
                Position = item.Position, TextParts = SplitText(item.Text)
            }).ToListSafe()
        }).ToListSafe()
    };

    /// <summary>将公开字段实体树恢复为运行时字典和领域对象。</summary>
    /// <param name="value">数据库查询得到的完整实体树。</param>
    /// <returns>独立可用的运行时快照。</returns>
    private static State FromEntity(CountryWarPublicInfo value)
    {
        if (value.Seasons is null || value.Plans is null || value.Outbox is null || value.BossRuns is null ||
            value.Projections is null || value.Events is null)
            throw new InvalidDataException("国战公共实体子表缺失。");
        return new State
        {
            Seed = value.Seed,
            Seasons = value.Seasons.OrderBy(row => row.Sequence).ToDictionary(row => row.EntryKey, row =>
            {
                CountryWarSeasonEntityInfo season = row.Value ?? throw new InvalidDataException("国战赛期实体缺失。");
                return new SeasonState
                {
                    InitialAssigned = season.InitialAssigned,
                    Assignments = season.Assignments.ToDictionary(item => item.EntryKey, item => item.Value),
                    Positions = season.Positions.ToDictionary(item => item.EntryKey, item => item.Value),
                    PositionAt = season.PositionAt,
                    Days = season.Days.OrderBy(item => item.Sequence).Select(FromEntity).ToList(),
                    Final = season.Final is null ? null : FromEntity(season.Final)
                };
            }),
            Plans = value.Plans.OrderBy(row => row.Sequence).ToDictionary(row => row.EntryKey, row =>
            {
                CountryWarPlanEntityInfo plan = row.Value ?? throw new InvalidDataException("国战事件方案实体缺失。");
                return new DayPlan
                {
                    Season = plan.Season, Story = plan.Story, Day = plan.Day,
                    Cities = plan.Cities.ToDictionary(item => item.EntryKey, item => item.Value)
                };
            }, StringComparer.Ordinal),
            Outbox = value.Outbox.OrderBy(row => row.Sequence).Select(row => new Delivery
            {
                Key = row.OperationKey, Kind = row.Kind, ActorId = row.ActorId, AccountId = row.AccountId, Season = row.Season,
                SentAt = row.SentAt, Title = row.Title, Context = JoinText(row.ContextParts),
                Rewards = row.Rewards.OrderBy(item => item.Sequence)
                    .Select(item => new RewardInfo(item.Type, item.RewardId, item.Count)).ToList()
            }).ToList(),
            BossRuns = value.BossRuns.OrderBy(row => row.Sequence).Select(row => row.Value).ToHashSet(StringComparer.Ordinal),
            Projections = value.Projections.OrderBy(row => row.Sequence).ToDictionary(row => row.EntryKey,
                row => row.Value.OrderBy(item => item.Sequence).Select(item => new CountryWarProjectionInfo
                {
                    At = item.At, Season = item.Season, Story = item.Story, Camp = item.Camp, Power = item.Power,
                    DisplayedLevel = item.DisplayedLevel, Name = item.Name
                }).ToList()),
            Events = value.Events.OrderBy(row => row.Sequence).ToDictionary(row => row.EntryKey,
                row => row.Value.OrderBy(item => item.Sequence).Select(item => new CountryWarEventInfo
                {
                    Sequence = item.EventSequence, At = item.At, Season = item.Season, Story = item.Story,
                    Kind = item.Kind, Camp = item.Camp, City = item.City, ActorId = item.ActorId,
                    Position = item.Position, Text = JoinText(item.TextParts, 500)
                }).ToList())
        };
    }

    /// <summary>将单个冻结结算转换为无数据库编号的递归实体。</summary>
    /// <param name="value">运行时结算。</param><param name="sequence">结算列表顺序。</param>
    /// <returns>公开字段结算实体。</returns>
    private static CountryWarSettlementEntityInfo ToEntity(Settlement value, int sequence) => new()
    {
        Sequence = sequence, At = value.At, Day = value.Day,
        Cities = value.Cities.OrderBy(row => row.Key)
            .Select((row, index) => new CountryWarIntIntEntityInfo { Sequence = index, EntryKey = row.Key, Value = row.Value }).ToListSafe(),
        Scores = value.Scores.OrderBy(row => row.Key)
            .Select((row, index) => new CountryWarScoreEntityInfo { Sequence = index, EntryKey = row.Key, Value = row.Value }).ToListSafe(),
        Camps = value.Camps.Select((item, index) => new CountryWarIntEntityInfo { Sequence = index, Value = item }).ToListSafe(),
        Participants = value.Participants.Select((item, index) => new CountryWarParticipantEntityInfo
        {
            Sequence = index, ActorId = item.ActorId, AccountId = item.AccountId, Name = item.Name, Story = item.Story,
            Camp = item.Camp, Power = item.Power, DisplayedLevel = item.DisplayedLevel, Position = item.Position,
            Participated = item.Participated
        }).ToListSafe()
    };

    /// <summary>将数据库结算实体恢复为冻结运行时事实。</summary>
    /// <param name="value">数据库结算子实体。</param><returns>独立领域结算。</returns>
    private static Settlement FromEntity(CountryWarSettlementEntityInfo value) => new()
    {
        At = value.At, Day = value.Day,
        Cities = value.Cities.ToDictionary(row => row.EntryKey, row => row.Value),
        Scores = value.Scores.ToDictionary(row => row.EntryKey, row => row.Value),
        Camps = value.Camps.OrderBy(row => row.Sequence).Select(row => row.Value).ToList(),
        Participants = value.Participants.OrderBy(row => row.Sequence).Select(row => new Participant
        {
            ActorId = row.ActorId, AccountId = row.AccountId, Name = row.Name, Story = row.Story, Camp = row.Camp,
            Power = row.Power, DisplayedLevel = row.DisplayedLevel, Position = row.Position, Participated = row.Participated
        }).ToList()
    };

    /// <summary>按默认数据库字符串列可容纳的短段保存长文本，不切开UTF-16代理对。</summary>
    /// <param name="text">完整公告或邮件正文。</param>
    /// <returns>从零连续编号、每段不超过200个UTF-16字符的实体列表。</returns>
    private static ListSafe<CountryWarStringEntityInfo> SplitText(string text)
    {
        if (text is null || !ValidText(text))
            throw new InvalidDataException("国战公共文本包含无效字符。");
        ListSafe<CountryWarStringEntityInfo> parts = [];
        for (int offset = 0; offset < text.Length;)
        {
            int length = Math.Min(200, text.Length - offset);
            // 完整代理对必须放在同一子实体中，防止数据库编码时替换半个字符。
            if (char.IsHighSurrogate(text[offset + length - 1])) length--;
            parts.Add(new CountryWarStringEntityInfo
            {
                Sequence = parts.Count, Value = text.Substring(offset, length)
            });
            offset += length;
        }
        return parts;
    }

    /// <summary>严格按连续顺序恢复分段文本，拒绝缺号、重复、超长及损坏代理对。</summary>
    /// <param name="parts">数据库保存的文本分段。</param>
    /// <param name="maximumLength">领域允许的最大UTF-16字符长度。</param>
    /// <returns>完整原始文本。</returns>
    private static string JoinText(ListSafe<CountryWarStringEntityInfo> parts, int maximumLength = int.MaxValue)
    {
        if (parts is null) throw new InvalidDataException("国战公共文本分段缺失。");
        StringBuilder text = new();
        int sequence = 0;
        foreach (CountryWarStringEntityInfo part in parts.OrderBy(value => value?.Sequence ?? -1))
        {
            // 校验每段和总长度后再拼接，不用截断掩盖不完整存档。
            if (part is null || part.Sequence != sequence++ || part.Value is null ||
                part.Value.Length is < 1 or > 200 || !ValidText(part.Value) ||
                text.Length > maximumLength - part.Value.Length)
                throw new InvalidDataException("国战公共文本分段无效。");
            text.Append(part.Value);
        }
        return text.ToString();
    }

    /// <summary>拒绝未配对UTF-16代理项，保证文本分段可被数据库无损保存。</summary>
    /// <param name="text">待检查的完整文本或单个分段。</param>
    /// <returns>全部代理项均成对时返回true。</returns>
    private static bool ValidText(string text)
    {
        for (int index = 0; index < text.Length; index++)
        {
            if (char.IsHighSurrogate(text[index]))
            {
                if (++index >= text.Length || !char.IsLowSurrogate(text[index])) return false;
            }
            else if (char.IsLowSurrogate(text[index])) return false;
        }
        return true;
    }

    /// <summary>公共状态正文；快照含空参赛名单时也保留已完成边界。</summary>
    internal sealed class State
    {
        /// <summary>首次创建即持久化的稳定赛季随机种子。</summary>
        public long Seed { get; set; } = Math.Max(1, BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & long.MaxValue);
        /// <summary>各赛季冻结边界与分配结果。</summary>
        public Dictionary<int, SeasonState> Seasons { get; set; } = [];
        /// <summary>按赛季、剧本和上海业务日索引的五城事件。</summary>
        public Dictionary<string, DayPlan> Plans { get; set; } = [];
        /// <summary>邮件和旧赛季清理的待提交项；完成后删除但快照永久保留。</summary>
        public List<Delivery> Outbox { get; set; } = [];
        /// <summary>已经发布过的南蛮王窗口，重启不重复生成已击杀的一轮。</summary>
        public HashSet<string> BossRuns { get; set; } = [];
        /// <summary>按角色保存的带时间个人投影镜像，角色行始终是公共账本恢复依据。</summary>
        public Dictionary<long, List<CountryWarProjectionInfo>> Projections { get; set; } = [];
        /// <summary>已保存城池、任命及参与事件镜像，未经角色行确认的候选不在此列。</summary>
        public Dictionary<long, List<CountryWarEventInfo>> Events { get; set; } = [];
    }

    /// <summary>单赛季权威结算事实。</summary>
    internal sealed class SeasonState
    {
        /// <summary>首次前21名随机均衡分组是否已冻结。</summary>
        public bool InitialAssigned { get; set; }
        /// <summary>初始及未选择角色的稳定阵营，角色提交时同步落入角色行。</summary>
        public Dictionary<long, int> Assignments { get; set; } = [];
        /// <summary>当前冻结的前三官职，非前三任命沿角色日志处理。</summary>
        public Dictionary<long, int> Positions { get; set; } = [];
        /// <summary>当前官职对应边界。</summary>
        public long PositionAt { get; set; }
        /// <summary>逐日快照，累计积分来自最后一份快照。</summary>
        public List<Settlement> Days { get; set; } = [];
        /// <summary>末日快照，非空表示季结边界已经完成。</summary>
        public Settlement? Final { get; set; }
    }

    /// <summary>一个上海业务日的互异城事件方案。</summary>
    internal sealed class DayPlan
    {
        /// <summary>赛季。</summary>
        public int Season { get; set; }
        /// <summary>剧本。</summary>
        public int Story { get; set; }
        /// <summary>上海yyyyMMdd。</summary>
        public int Day { get; set; }
        /// <summary>城池到事件1..5，恰好五座互异城。</summary>
        public Dictionary<int, int> Cities { get; set; } = [];
    }

    /// <summary>某结算边界的冻结事实，奖励据此生成，后续战力变化不重算。</summary>
    internal sealed class Settlement
    {
        /// <summary>边界Unix秒。</summary>
        public long At { get; set; }
        /// <summary>业务日。</summary>
        public int Day { get; set; }
        /// <summary>冻结城市归属。</summary>
        public Dictionary<int, int> Cities { get; set; } = [];
        /// <summary>累计阵营积分。</summary>
        public Dictionary<int, long> Scores { get; set; } = [];
        /// <summary>顺序即唯一名次。</summary>
        public List<int> Camps { get; set; } = [];
        /// <summary>报名及阵营有效的参与者，含当天参与资格与UI战令等级。</summary>
        public List<Participant> Participants { get; set; } = [];

        /// <summary>深复制末日日结供季榜单独排序，不改变当日日奖使用的名次。</summary>
        /// <returns>独立冻结快照。</returns>
        public Settlement Clone() => JsonSerializer.Deserialize<Settlement>(JsonSerializer.Serialize(this, Options), Options)!;
    }

    /// <summary>结算时冻结的个人资格。</summary>
    internal sealed class Participant
    {
        /// <summary>角色标识。</summary>
        public long ActorId { get; set; }
        /// <summary>账号，投递时先取得账号门。</summary>
        public int AccountId { get; set; }
        /// <summary>快照角色名。</summary>
        public string Name { get; set; } = "";
        /// <summary>剧本。</summary>
        public int Story { get; set; }
        /// <summary>阵营。</summary>
        public int Camp { get; set; }
        /// <summary>常驻职业攻击上限。</summary>
        public long Power { get; set; }
        /// <summary>UI显示等级，40对应原生协议等级至少41。</summary>
        public int DisplayedLevel { get; set; }
        /// <summary>冻结官职。</summary>
        public int Position { get; set; }
        /// <summary>当天已完成国战任务或产生真实伤害、击杀。</summary>
        public bool Participated { get; set; }
    }

    /// <summary>角色行提交成功后才允许确认的公共投递项。</summary>
    internal sealed class Delivery
    {
        /// <summary>稳定去重键，同时存入角色邮箱。</summary>
        public string Key { get; set; } = "";
        /// <summary>mail或cleanup。</summary>
        public string Kind { get; set; } = "mail";
        /// <summary>所属角色。</summary>
        public long ActorId { get; set; }
        /// <summary>账号门编号。</summary>
        public int AccountId { get; set; }
        /// <summary>来源赛季。</summary>
        public int Season { get; set; }
        /// <summary>应发送时间。</summary>
        public long SentAt { get; set; }
        /// <summary>邮件标题。</summary>
        public string Title { get; set; } = "";
        /// <summary>邮件正文。</summary>
        public string Context { get; set; } = "";
        /// <summary>已按快照冻结的附件，不从重试时的配置重新取价。</summary>
        public List<RewardInfo> Rewards { get; set; } = [];
    }
}
