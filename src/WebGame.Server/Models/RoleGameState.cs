namespace WebGame.Server;

/// <summary>角色玩法JSON对象，只保存事实，面板属性从配置重新计算。</summary>
public sealed class RoleGameState
{
    /// <summary>当前JSON结构的默认标记值，不用于数据库版本校验。</summary>
    public const int CurrentVersion = 2;

    /// <summary>角色初始暴击几率的默认值，单位万分比；旧存档缺失该字段时同样按该值恢复。</summary>
    public const double DefaultBaseCritChance = 1000;

    /// <summary>随JSON保留的结构标记，不执行旧存档迁移或版本比较。</summary>
    public int Version = CurrentVersion;

    /// <summary>保留的存档修订元数据，当前保存流程不递增或校验此值。</summary>
    public long Revision;

    /// <summary>下一个可分配的物品实例UID，建角后位于本角色独占的编号区间。</summary>
    public long NextItemUid = 1;

    /// <summary>普通背包的格子容量，其他容器容量由各自配置决定。</summary>
    public int BagCapacity = 240;

    /// <summary>药品共享1秒冷却的UTC Unix毫秒截止时间，零表示尚未使用；与扣药和恢复同次保存。</summary>
    public long MedicineCooldownUntil;

    /// <summary>角色持有的全部物品实例，背包和穿戴通过容器及装备槽位区分。</summary>
    public List<ItemInfo> Items = [];

    /// <summary>按客户端货币类型保存的余额，经验由角色升级流程独立管理。</summary>
    public List<CurrencyInfo> Currencies = [];

    /// <summary>按任务族和配置复合键保存的任务进度及状态，避免不同任务族编号冲突。</summary>
    public Dictionary<string, TaskInfo> Tasks = [];

    /// <summary>已完成的领取或结算操作键，与奖励一起保存，用于防止重复发放。</summary>
    public HashSet<string> Claims = [];

    /// <summary>每个瑶池BOSS模板最近一次死亡的单件神女结果，最多100项；与死亡凭据同次保存。</summary>
    public Dictionary<int, YaochiGoddessDropInfo> YaochiGoddessDrops = [];

    /// <summary>角色已开启的系统编号，包括需要跨登录保留的玩法开启状态。</summary>
    public HashSet<int> OpenSystems = [];
    /// <summary>原生0/84设置中主动取消的特殊属性，目前仅允许法象双倍528。</summary>
    public HashSet<int> CancelledSpecialAttributes = [];

    /// <summary>按业务键保存的次数、选择项和开关等整数状态。</summary>
    public Dictionary<string, int> Counters = [];

    /// <summary>按属性编号索引的运行时面板，由有效来源重算，写入StateJson前清空副本中的此集合。</summary>
    public Dictionary<int, double> Attributes = [];

    /// <summary>角色初始暴击几率，单位万分比；装备与临时Buff在其基础上增减，可被减益压到零。</summary>
    public double BaseCritChance = DefaultBaseCritChance;

    /// <summary>按来源键保存的通用临时Buff事实，与道具变更共同写入角色StateJson。</summary>
    public Dictionary<string, BuffInfo> Buffs = [];

    /// <summary>按特权编号保存的有效期和次数等事实，供登录恢复及属性重算使用。</summary>
    public Dictionary<int, PrivilegeInfo> Privileges = [];

    /// <summary>按技能位置索引保存的学习状态，实际技能编号由职业及技能配置解析。</summary>
    public Dictionary<int, RoleSkillInfo> Skills = [];

    /// <summary>普通转生等级，对应LevelTemplate2的2/1分支。</summary>
    public int RebirthLevel;

    /// <summary>最终转生额外等级，与普通转生独立保存并合成客户端总转生。</summary>
    public int ExtraRebirthLevel;

    /// <summary>最终等级道具提供的额外等级，不覆盖普通经验等级。</summary>
    public int ExtraLevel;
    /// <summary>当前穿戴刻印提供的显示等级，按穿戴事实重建，不写入存档或基础升级经验。</summary>
    [Newtonsoft.Json.JsonIgnore] public int EngravingExtraLevel;

    /// <summary>普通充值卡累充与游戏真充的分类日累计及总累计，不代表外部支付流水。</summary>
    public RechargeInfo Recharge = new();

    /// <summary>开服福利和七日登录的角色级进度、在线秒数及领取事实。</summary>
    public ActivityStateInfo Activities = new();

    /// <summary>刷怪红包的待开数、随机结果及分组领取事实。</summary>
    public RedPacketStateInfo RedPackets = new();

    /// <summary>飞剑段位、个人经验球、每日领取及本轮奇遇事实。</summary>
    public FlyingSwordStateInfo FlyingSword = new();

    /// <summary>登录福利、战力抽奖、首领馈赠与大陆达标的角色事实。</summary>
    public RedPacketActivityStateInfo RedPacketActivities = new();

    /// <summary>单服宝彩的角色下注、加注券及公共操作确认事实。</summary>
    public MarkSixRoleStateInfo MarkSix = new();

    /// <summary>翻翻乐当前牌局、九张牌值、福运和历史记录。</summary>
    public FlippingFunStateInfo FlippingFun = new();

    /// <summary>五行礼包四组购买、抽奖结果及合购额外奖励事实。</summary>
    public FiveElementsGiftStateInfo FiveElementsGift = new();

    /// <summary>财神日签当前轮次、选择项、已中索引及每日抽奖事实。</summary>
    public FortuneSignStateInfo FortuneSign = new();

    /// <summary>装备图鉴的历史获得位图及套装、大陆领取事实，删除物品不回退。</summary>
    public EquipCollectionStateInfo Collection = new();

    /// <summary>前五档白嫖赞助的激活事实，不直接重复贡献职业技能已有属性。</summary>
    public SponsorStateInfo Sponsor = new();

    /// <summary>当前基础职业下的转职分支，零为未转职，一至三为配置中的职业分支。</summary>
    public int SubJob;

    /// <summary>按成长丹配置编号记录的永久使用次数，面板从配置重新构建。</summary>
    public Dictionary<int, int> GrowthPills = [];

    /// <summary>永久属性道具的准确使用来源、随机结果及一次性觉醒事实。</summary>
    public PermanentItemStateInfo PermanentItems = new();

    /// <summary>永久与有效限时装扮、当前幻化及独立成长事实。</summary>
    public DressStateInfo Dress = new();

    /// <summary>称号的激活、成长及角色和聊天展示事实。</summary>
    public TitleStateInfo Titles = new();

    /// <summary>法象与龙魂殿的次数、首通及当前个人挑战事实。</summary>
    public DragonDungeonStateInfo DragonDungeons = new();

    /// <summary>飞升之路路线进度、失败冷却、强化选择与扫荡日次数。</summary>
    public AscensionRoadState AscensionRoad = new();

    /// <summary>平台奖励的周期进度与逐项领取事实。</summary>
    public PlatformRewardStateInfo PlatformRewards = new();

    /// <summary>客户端自动挂机地图与筛选设置，不包含未经配置证明的离线收益。</summary>
    public AutoPlayStateInfo AutoPlay = new();

    /// <summary>真实离线机器人拾取的暂存物品、货币及有效挂机秒数。</summary>
    public OfflineHangupStateInfo OfflineHangup = new();

    /// <summary>系统邮件、附件领取及可靠投递去重事实。</summary>
    public MailStateInfo Mail = new();

    /// <summary>国战专属战令的赛季、任务经验及免费奖励领取事实。</summary>
    public CountryWarPassStateInfo CountryWarPass = new();

    /// <summary>个人首杀首获及本服胜者事实，与奖励在同一角色行持久化。</summary>
    public FirstAchievementStateInfo FirstAchievements = new();

    /// <summary>本服国战报名、阵营、领取和城池占领事实。</summary>
    public CountryWarStateInfo CountryWar = new();

    /// <summary>角色主动攻击模式，一为全体、二为和平；其他关系模式未接通时拒绝攻击。</summary>
    public int PkMode = 2;

    /// <summary>本次玩法变更累计获得的经验，仅供客户端增量通知，不写入JSON存档。</summary>
    [Newtonsoft.Json.JsonIgnore] public long ExperienceGain;

    /// <summary>建立独立深快照，候选计算不影响在线对象。</summary>
    /// <returns>没有共享可变集合的状态副本。</returns>
    /// <summary>只复制状态外壳引用，供只读数值快照覆盖少量字段，避免整份玩法状态深拷贝。</summary>
    /// <returns>共享内部集合引用的浅克隆实例。</returns>
    public RoleGameState ShallowClone() => (RoleGameState)MemberwiseClone();

    /// <summary>深拷贝全部玩法状态，供需要独立回滚或后台差分的提交使用。</summary>
    /// <returns>与当前状态完全隔离的候选。</returns>
    public RoleGameState Clone() => new()
    {
        Version = Version, 
        Revision = Revision, 
        NextItemUid = NextItemUid, 
        BagCapacity = BagCapacity,
        MedicineCooldownUntil = MedicineCooldownUntil,
        Items = Items.Select(item => item.Clone()).ToList(),
        Currencies = Currencies.Select(currency => currency.Clone()).ToList(),
        Tasks = Tasks.ToDictionary(pair => pair.Key, pair => pair.Value.Clone()),
        Claims = [.. Claims], // [.. ] 等价于 new(Claims)
        YaochiGoddessDrops = YaochiGoddessDrops.ToDictionary(pair => pair.Key, pair => pair.Value.Clone()),
        OpenSystems = [.. OpenSystems],
        CancelledSpecialAttributes = [.. CancelledSpecialAttributes],
        Counters = new(Counters), 
        Attributes = new(Attributes),
        BaseCritChance = BaseCritChance,
        Buffs = Buffs.ToDictionary(pair => pair.Key, pair => pair.Value.Clone()),
        ExperienceGain = ExperienceGain,
        Privileges = Privileges.ToDictionary(pair => pair.Key, pair => pair.Value.Clone()),
        Skills = Skills.ToDictionary(pair => pair.Key, pair => pair.Value.Clone()),
        RebirthLevel = RebirthLevel,
        ExtraRebirthLevel = ExtraRebirthLevel,
        ExtraLevel = ExtraLevel,
        EngravingExtraLevel = EngravingExtraLevel,
        Recharge = Recharge.Clone(),
        Activities = Activities.Clone(),
        RedPackets = RedPackets.Clone(),
        FlyingSword = FlyingSword.Clone(),
        RedPacketActivities = RedPacketActivities.Clone(),
        MarkSix = MarkSix.Clone(),
        FlippingFun = FlippingFun.Clone(),
        FiveElementsGift = FiveElementsGift.Clone(),
        FortuneSign = FortuneSign.Clone(),
        Collection = Collection.Clone(),
        Sponsor = Sponsor.Clone(),
        SubJob = SubJob,
        GrowthPills = new(GrowthPills),
        PermanentItems = PermanentItems.Clone(),
        Dress = Dress.Clone(),
        Titles = Titles.Clone(),
        DragonDungeons = DragonDungeons.Clone(),
        AscensionRoad = AscensionRoad.Clone(),
        PlatformRewards = PlatformRewards.Clone(),
        AutoPlay = AutoPlay.Clone(),
        OfflineHangup = OfflineHangup.Clone(),
        Mail = Mail.Clone(),
        CountryWarPass = CountryWarPass.Clone(),
        FirstAchievements = FirstAchievements.Clone(),
        CountryWar = CountryWar.Clone(),
        PkMode = PkMode
    };
}

/// <summary>角色最近结算的瑶池神女随机事实；地物与BOSS时钟仍由现有场景生命周期管理。</summary>
public sealed class YaochiGoddessDropInfo
{
    /// <summary>准确死亡代次凭据，防止待确认恢复读取另一代掉落结果。</summary>
    public string Claim = "";

    /// <summary>死亡候选中抽定的唯一神女装备编号。</summary>
    public int ItemId;

    /// <summary>复制单次掉落事实，候选不能修改在线角色持有的结果。</summary>
    /// <returns>独立掉落事实。</returns>
    public YaochiGoddessDropInfo Clone() => new() { Claim = Claim, ItemId = ItemId };
}

/// <summary>飞升之路可持久化进度；活动战斗实例仍由地图和战斗生命周期拥有。</summary>
public sealed class AscensionRoadState
{
    /// <summary>路线编号到最高通关层的映射，层数范围由固定路线配置限定。</summary>
    public Dictionary<int, int> Progress = [];
    /// <summary>最高进度最近结算的UTC+8业务日，首次建档当天不产生昨日扫荡资格。</summary>
    public int ProgressDay;
    /// <summary>前一业务日已完成的最高层快照，今日新通关不提前提高扫荡奖励。</summary>
    public Dictionary<int, int> PreviousDayProgress = [];
    /// <summary>上次使用扫荡次数时的UTC+8业务日。</summary>
    public int SweepDay;
    /// <summary>当前业务日已使用扫荡次数。</summary>
    public int SweepsUsed;
    /// <summary>连续失败次数，决定下一次失败冷却档位。</summary>
    public int FailCount;
    /// <summary>失败冷却结束的UTC Unix毫秒。</summary>
    public long CooldownUntilUnixMilliseconds;
    /// <summary>当前路线战斗事实；只由公共路线地图及战斗入口创建、推进和清理。</summary>
    public AscensionRoadChallengeState? Challenge;

    /// <summary>深复制路线集合和在途挑战，避免候选快照之间共享列表。</summary>
    /// <returns>独立路线状态副本。</returns>
    public AscensionRoadState Clone() => new()
    {
        Progress = new(Progress), ProgressDay = ProgressDay, PreviousDayProgress = new(PreviousDayProgress),
        SweepDay = SweepDay, SweepsUsed = SweepsUsed,
        FailCount = FailCount, CooldownUntilUnixMilliseconds = CooldownUntilUnixMilliseconds,
        Challenge = Challenge?.Clone()
    };

    /// <summary>拒绝越界路线、进度、日计数或损坏的战斗快照。</summary>
    public void Validate()
    {
        if (Progress is null || Progress.Count > 6 || Progress.Any(pair => pair.Key is < 1 or > 6 || pair.Value is < 0 or > 36) ||
            ProgressDay < 0 || PreviousDayProgress is null || PreviousDayProgress.Count > 6 ||
            PreviousDayProgress.Any(pair => pair.Key is < 1 or > 6 || pair.Value is < 0 or > 36) ||
            SweepDay < 0 || SweepsUsed is < 0 or > 1 || FailCount < 0 ||
            CooldownUntilUnixMilliseconds < 0 || Challenge is not null && !Challenge.IsValid())
            throw new InvalidDataException("飞升之路存档不满足路线状态约束。");
    }
}

/// <summary>路线挑战的角色事实快照；地图实体和刷怪内容不由此对象伪造。</summary>
public sealed class AscensionRoadChallengeState
{
    /// <summary>当前挑战路线编号。</summary>
    public int RoadId;
    /// <summary>当前挑战层数。</summary>
    public int Layer;
    /// <summary>当前战斗波次。</summary>
    public int Wave = 1;
    /// <summary>战斗准备结束的UTC Unix毫秒。</summary>
    public long StartedAtUnixMilliseconds;
    /// <summary>配置战斗时限的UTC Unix毫秒截止值。</summary>
    public long DeadlineUnixMilliseconds;
    /// <summary>本次挑战已经选择的强化编号。</summary>
    public List<int> EnhanceIndexes = [];
    /// <summary>战斗模块为下一次选择提供的准确候选编号。</summary>
    public List<int> CandidateEnhanceIndexes = [];
    /// <summary>当前候选对应的战斗波次；零表示没有等待选择。</summary>
    public int CandidateWave;
    /// <summary>本次挑战已结算的刷新键，避免重复死亡回调重复推进波次和奖励。</summary>
    public HashSet<string> KilledSpawnKeys = [];
    /// <summary>进入路线前的真实副本编号。</summary>
    public int ReturnInstanceId;
    /// <summary>进入路线前的真实场景编号。</summary>
    public int ReturnSceneId;
    /// <summary>本次路线确定的强化流派，零表示尚未选择。</summary>
    public int Sect;

    /// <summary>复制挑战事实及所有强化列表。</summary>
    /// <returns>与原状态隔离的挑战副本。</returns>
    public AscensionRoadChallengeState Clone() => new()
    {
        RoadId = RoadId, Layer = Layer, Wave = Wave,
        StartedAtUnixMilliseconds = StartedAtUnixMilliseconds,
        DeadlineUnixMilliseconds = DeadlineUnixMilliseconds,
        EnhanceIndexes = [.. EnhanceIndexes], CandidateEnhanceIndexes = [.. CandidateEnhanceIndexes],
        CandidateWave = CandidateWave, KilledSpawnKeys = new(KilledSpawnKeys, StringComparer.Ordinal),
        ReturnInstanceId = ReturnInstanceId, ReturnSceneId = ReturnSceneId, Sect = Sect
    };

    /// <summary>校验挑战范围及列表完整性。</summary>
    /// <returns>结构上可安全读取的挑战状态。</returns>
    public bool IsValid() => RoadId is >= 1 and <= 6 && Layer is >= 1 and <= 36 &&
        Wave is >= 1 and <= 8 && StartedAtUnixMilliseconds > 0 &&
        DeadlineUnixMilliseconds >= StartedAtUnixMilliseconds && EnhanceIndexes is not null &&
        CandidateEnhanceIndexes is not null && KilledSpawnKeys is not null &&
        KilledSpawnKeys.Count <= 1024 && KilledSpawnKeys.All(key => !string.IsNullOrWhiteSpace(key) && key.Length <= 160) &&
        ReturnInstanceId >= 0 && ReturnSceneId >= 0 && Sect >= 0 && CandidateWave is >= 0 and <= 8 &&
        EnhanceIndexes.Count <= 40 && CandidateEnhanceIndexes.Count <= 40 &&
        EnhanceIndexes.All(index => index is >= 1 and <= 40) &&
        CandidateEnhanceIndexes.All(index => index is >= 1 and <= 40) &&
        EnhanceIndexes.Distinct().Count() == EnhanceIndexes.Count &&
        CandidateEnhanceIndexes.Distinct().Count() == CandidateEnhanceIndexes.Count &&
        (CandidateEnhanceIndexes.Count == 0) == (CandidateWave == 0);
}

/// <summary>地图适配层接收的路线挑战准入事实，不包含客户端传入地图坐标。</summary>
internal sealed record AscensionRoadEntryRequest(int RoadId, int Layer, int InstanceId,
    int SceneId, int TimeLimitSeconds, int ReadyTimeSeconds, int WaveCount);

/// <summary>特权体验卡持久事实，永久特权的结束时间沿用客户端协议语义。</summary>
public sealed class PrivilegeInfo
{
    public int Id;
    public double EndTime;
    public int Count;

    /// <summary>复制特权状态，避免候选共享可变对象。</summary>
    /// <returns>独立特权记录。</returns>
    public PrivilegeInfo Clone() => (PrivilegeInfo)MemberwiseClone();
}

/// <summary>主角色已学习技能位置，技能编号由职业配置解析。</summary>
public sealed class RoleSkillInfo
{
    public int Index;
    public int Level;
    public int IsGod;

    /// <summary>复制技能学习事实。</summary>
    /// <returns>独立技能记录。</returns>
    public RoleSkillInfo Clone() => (RoleSkillInfo)MemberwiseClone();
}

/// <summary>物品唯一实例，BagType=1为背包，EquipSlot非负表示主角色穿戴位置。</summary>
public sealed class ItemInfo
{
    public long Uid;
    public int ItemId;
    public int Count;
    public int Index;
    public int BagType = 1;
    public int EquipSlot = -1;
    public bool Bind = true;
    /// <summary>国战专属物品的来源赛季；仅cwsItem=1物品使用，零表示非赛季来源。</summary>
    public int CountryWarSeason;
    /// <summary>创灭神装白星数量，每颗仅增幅该装备本体10%。</summary>
    public int WhiteStar;
    /// <summary>创灭神装金星数量，每颗仅增幅该装备本体50%；两类星合计不超过十颗。</summary>
    public int GoldStar;
    public Dictionary<int, double> Attributes = [];

    /// <summary>复制实例及其独立属性，穿脱不产生新UID。</summary>
    /// <returns>物品深快照。</returns>
    public ItemInfo Clone() => new()
    {
        Uid = Uid, ItemId = ItemId, Count = Count, Index = Index, BagType = BagType, EquipSlot = EquipSlot,
        Bind = Bind, CountryWarSeason = CountryWarSeason,
        WhiteStar = WhiteStar, GoldStar = GoldStar, Attributes = new(Attributes)
    };
}

/// <summary>按客户端实际货币类型保存余额，不把经验当货币。</summary>
public sealed class CurrencyInfo
{
    public int Type;
    public long Amount;

    /// <summary>复制余额记录。</summary>
    /// <returns>独立余额。</returns>
    public CurrencyInfo Clone() => new() { Type = Type, Amount = Amount };
}

/// <summary>任务族及原始复合路径对应的进度，状态由所属任务族解释。</summary>
public sealed class TaskInfo
{
    public string Family = "";
    public string Key = "";
    public int Id;
    public int Progress;
    public int State;

    /// <summary>复制任务状态。</summary>
    /// <returns>独立任务记录。</returns>
    public TaskInfo Clone() => (TaskInfo)MemberwiseClone();
}

/// <summary>纯内存玩法事件，任务适配器只消费已确认语义。</summary>
/// <param name="Kind">已经在候选中真实发生的事件类别。</param>
/// <param name="Id">事件对应的怪物、物品或玩法编号。</param>
/// <param name="Count">真实发生次数，不含额外掉落轮次。</param>
/// <param name="MapId">事件发生的实际场景编号。</param>
/// <param name="InstanceType">实际目标副本配置类型；未知为负一，不得当作类型零。</param>
public sealed record GameplayEvent(string Kind, int Id = 0, long Count = 1, int MapId = 0,
    int InstanceType = -1);

/// <summary>配置奖励项，Type=0/Id=0为经验，其他Type=0为货币，Type=1为物品。</summary>
public sealed record RewardInfo(int Type, int Id, long Count);

/// <summary>规则校验失败，向当前玩家显示提示而不关闭连接。</summary>
public sealed class GameplayException : Exception
{
    /// <summary>建立可向玩家展示的业务错误。</summary>
    /// <param name="message">不含凭据或SQL的错误原因。</param>
    public GameplayException(string message) : base(message) { }
}

/// <summary>提交响应丢失，不能断言事务失败并用旧缓存覆盖数据库。</summary>
public sealed class SaveUncertainException : Exception
{
    /// <summary>保留需要确认的稳定快照。</summary>
    /// <param name="snapshot">本次提交内容。</param><param name="inner">提交异常。</param>
    public SaveUncertainException(RoleInfo snapshot, Exception inner)
        : base("数据库提交结果不明，角色写入已暂停，需确认存档后重载。", inner) => Snapshot = snapshot.Clone();
    public RoleInfo Snapshot { get; }
}
