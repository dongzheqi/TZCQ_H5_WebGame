namespace WebGame.Server;

/// <summary>角色基础存档及JSON玩法数据，数据库主键、角色标识和实体句柄分别管理。</summary>
public sealed class RoleInfo
{
    /// <summary>数据库自增主键，与协议角色标识分开管理。</summary>
    public int Id;
    /// <summary>所属账号的数据库主键。</summary>
    public int AccountId;
    /// <summary>持久角色标识，取值保持协议double的整数精度。</summary>
    public long ActorId;
    /// <summary>角色所属区服编号。</summary>
    public int ServerId;
    /// <summary>同账号同区服的角色槽位。</summary>
    public int Slot;
    /// <summary>角色姓名。</summary>
    public string Name = "";
    /// <summary>角色职业，1为战士、2为法师、3为道士。</summary>
    public int Job;
    /// <summary>客户端协议定义的角色性别值。</summary>
    public int Sex;
    /// <summary>普通经验等级，也是原有永久成长依据；客户端最终等级另加Game.ExtraLevel。</summary>
    public int Level = 1;
    /// <summary>当前场景编号，须与副本编号共同定位地图。</summary>
    public int MapId = 7003;
    /// <summary>当前副本编号，须与场景编号共同隔离实体。</summary>
    public int InstanceId = 50003;
    /// <summary>服务端确认的当前地图横坐标。</summary>
    public int X = 330;
    /// <summary>服务端确认的当前地图纵坐标。</summary>
    public int Y = 332;
    /// <summary>客户端坐标规则下的角色朝向。</summary>
    public int Direction;
    /// <summary>当前生命值，使用BIGINT保存，限制在生命上限及协议double精确整数范围内。</summary>
    public long Hp = 100;
    /// <summary>由有效属性来源完整重算的生命上限，允许60亿绝对生命等高属性来源。</summary>
    public long HpMax = 100;
    /// <summary>当前魔法值，使用BIGINT保存，属性重算后限制在魔法上限内。</summary>
    public long Mp = 100;
    /// <summary>由有效属性来源完整重算的魔法上限，不超过协议double精确整数范围。</summary>
    public long MpMax = 100;
    /// <summary>当前等级累计的剩余经验，由统一升级流程消费。</summary>
    public long Exp;
    /// <summary>背包、货币、装备、任务、技能等玩法状态的JSON，对应LONGTEXT列，随角色基础行统一保存和加载。</summary>
    public string StateJson = "";
    /// <summary>StateJson对应的运行时玩法对象，保存前序列化、加载后恢复，不参与字段自动映射。</summary>
    [IgnoreFieldMysql] public RoleGameState Game = new();
    /// <summary>公共攻击冷却的TickCount64毫秒截止值，仅本进程有效，不写入数据库。</summary>
    [IgnoreFieldMysql] public long PublicAttackCooldownEnd;
    /// <summary>按客户端skillId/1000技能组记录独立冷却截止值，单位为TickCount64毫秒，不写入数据库。</summary>
    [IgnoreFieldMysql] public Dictionary<int, long> SkillCooldownEnds = [];
    /// <summary>本进程战斗效果、被动触发和临时实体状态，永久学习事实仍保存于Game。</summary>
    [IgnoreFieldMysql] public RoleCombatState Combat = new();
    /// <summary>基础、装备道具及Buff属性分层运行时快照，不写入角色基础字段。</summary>
    [IgnoreFieldMysql] public RoleAttributeLayers AttributeLayers = new();
    /// <summary>角色创建时间，UTC Unix秒；同时作为个人玩法开服时间，重登及重启不重置。</summary>
    public long CreatedAt;
    /// <summary>个人玩法开服时间，按上海时区解释已持久化的建角秒；计算属性不增加数据库列。</summary>
    public DateTimeOffset PersonalOpenTime => DateTimeOffset.FromUnixTimeSeconds(CreatedAt)
        .ToOffset(TimeSpan.FromHours(8));
    /// <summary>个人玩法开服日，建角当天为第一日，之后在上海零点递增，离线也经过自然日。</summary>
    public int PersonalOpenDay => CreatedAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? 0 :
        Math.Max(0, checked((int)(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).Date -
            PersonalOpenTime.Date).TotalDays + 1));
    /// <summary>最近一次完成角色归属绑定的时间，UTC Unix秒。</summary>
    public long LastLoginAt;
    /// <summary>最近一次由准确会话退出的时间，UTC Unix秒。</summary>
    public long LastLogoutAt;

    /// <summary>深复制玩法对象和运行时技能冷却，供锁外保存、玩法计算或发送。</summary>
    /// <returns>与运行中角色相互独立的字段快照；运行时字段仍不参与数据库映射。</returns>
    public RoleInfo Clone()
    {
        RoleInfo copy = (RoleInfo)MemberwiseClone();
        copy.Game = Game.Clone();
        copy.SkillCooldownEnds = new(SkillCooldownEnds);
        copy.Combat = Combat.Clone();
        copy.AttributeLayers = AttributeLayers.Clone();
        return copy;
    }

    /// <summary>浅复制基础字段并共享只读玩法快照，供技能上下文只覆盖位置和战斗状态时避免深克隆。</summary>
    /// <returns>共享 Game/AttributeLayers 的轻量快照，调用方不得修改共享容器。</returns>
    public RoleInfo ShallowClone() => (RoleInfo)MemberwiseClone();
}
