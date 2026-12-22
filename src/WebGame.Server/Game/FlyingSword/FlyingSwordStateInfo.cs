namespace WebGame.Server;

/// <summary>个人飞剑段位、经验球及奇遇事实；与角色经济同一行提交。</summary>
public sealed class FlyingSwordStateInfo
{
    /// <summary>轩辕剑魄是否已经实际消耗并解锁经验领取。</summary>
    public bool Unlocked;
    /// <summary>飞剑总段位，独立于208类型各柄飞剑的激活等级。</summary>
    public int Level;
    /// <summary>当前段位已领取经验，满段仍按末档容量保存。</summary>
    public long Experience;
    /// <summary>尚未领取的个人经验球，不包含满球后的溢出经验。</summary>
    public long SelfBallExperience;
    /// <summary>个人球满后尚未被自动领取特权兑现的经验。</summary>
    public long OverflowExperience;
    /// <summary>已领取段位奖励，不随跨日和奇遇重置清除。</summary>
    public HashSet<int> AwardedLevels = [];
    /// <summary>UTC+8日领取统计对应的年月日。</summary>
    public int Day;
    /// <summary>本日领取的个人原始经验，倍率前统计。</summary>
    public int SelfClaimedExperience;
    /// <summary>本日由自动领取取得的倍率后经验，用于81/7提示。</summary>
    public int AutoClaimedExperience;
    /// <summary>经验效率按百分制累积的小数余量，避免逐怪取整丢失加成。</summary>
    public int ExperienceRemainder;
    /// <summary>剑荡八荒实际结束的UTC Unix秒，重登不重新计时。</summary>
    public long SwordDanceEndAt;
    /// <summary>剑荡八荒下次允许触发的UTC Unix秒，默认触发后冷却60秒，重登不重置。</summary>
    public long SwordDanceCooldownEndAt;
    /// <summary>已学习的太虚斩魄技能等级，零表示尚未学习；永久保留，不随段位重置。</summary>
    public int ZhanPoLevel;
    /// <summary>个人经验球上限的永久加成，由21502005至21502007获得即累计。</summary>
    public int SelfBallCapacityBonus;
    /// <summary>行会共享球上限的永久加成，由21502008和21502009获得即累计。</summary>
    public int GuildBallCapacityBonus;
    /// <summary>飞剑奇遇槽位、候选与本轮成长。</summary>
    public FlyingSwordAdventureStateInfo Adventure = new();

    /// <summary>复制全部可变成员，候选不能改写当前已发布角色。</summary>
    /// <returns>独立飞剑事实。</returns>
    public FlyingSwordStateInfo Clone() => new()
    {
        Unlocked = Unlocked, Level = Level, Experience = Experience,
        SelfBallExperience = SelfBallExperience, OverflowExperience = OverflowExperience,
        AwardedLevels = [.. AwardedLevels], Day = Day,
        SelfClaimedExperience = SelfClaimedExperience, AutoClaimedExperience = AutoClaimedExperience,
        ExperienceRemainder = ExperienceRemainder, SwordDanceEndAt = SwordDanceEndAt,
        SwordDanceCooldownEndAt = SwordDanceCooldownEndAt,
        ZhanPoLevel = ZhanPoLevel, SelfBallCapacityBonus = SelfBallCapacityBonus,
        GuildBallCapacityBonus = GuildBallCapacityBonus, Adventure = Adventure.Clone()
    };

    /// <summary>拒绝损坏的等级、协议整数字段和共享候选集合，不迁移旧档。</summary>
    public void Validate()
    {
        if (Level is < 0 or > 25 || Experience < 0 || Experience > BagHelper.MaximumExactInteger ||
            SelfBallExperience < 0 || SelfBallExperience > int.MaxValue ||
            OverflowExperience < 0 || OverflowExperience > BagHelper.MaximumExactInteger ||
            Day < 0 || SelfClaimedExperience < 0 ||
            AutoClaimedExperience < 0 || ExperienceRemainder is < 0 or >= 100 ||
            SwordDanceEndAt is < 0 or > int.MaxValue || SwordDanceCooldownEndAt is < 0 or > int.MaxValue ||
            ZhanPoLevel is < 0 or > 26 ||
            SelfBallCapacityBonus < 0 || GuildBallCapacityBonus < 0 ||
            AwardedLevels is null ||
            AwardedLevels.Any(level => level < 0 || level > Level) || Adventure is null)
            throw new InvalidDataException("飞剑存档数值或领取事实无效。");
        Adventure.Validate();
    }
}
