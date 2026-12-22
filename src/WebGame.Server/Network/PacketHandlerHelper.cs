using System.Text;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace WebGame.Server;

/// <summary>按真实正文类型登记请求，集中执行认证阶段与协议边界检查。</summary>
public sealed partial class NetworkEngine
{
    private readonly Dictionary<int, PacketHandler> packetHandlers = [];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>请求可以执行的最早阶段；入游业务同时受存档冻结保护。</summary>
    private enum PacketStage { Authentication, Authenticated, InGame }

    /// <summary>保存启动时确定的阶段和正文处理入口，接入连接后不再修改。</summary>
    /// <param name="Stage">该请求需要的连接阶段。</param><param name="Handle">已绑定的正文处理委托。</param>
    /// <param name="OwnsAccountLocks">战斗入口自行按稳定顺序获取所有参与账号门，分发器不得预锁攻击者。</param>
    /// <param name="BypassSerial">无状态只读或心跳请求在收包线程直接处理，不进入业务FIFO和账号门。</param>
    private sealed record PacketHandler(PacketStage Stage, Func<ClientSession, byte[], Task> Handle,
        bool OwnsAccountLocks = false, bool BypassSerial = false);

    /// <summary>在启动推进循环前注册全部模块；重复路由直接阻止启动。</summary>
    private void RegisterHandlers()
    {
        RegisterLoginHandlers();
        RegisterRoleHandlers();
        RegisterMapHandlers();
        RegisterItemHandlers();
        RegisterStorageHandlers();
        RegisterSmeltHandlers();
        RegisterEquipHandlers();
        RegisterDressHandlers();
        RegisterTitleHandlers();
        RegisterExpHandlers();
        RegisterChatHandlers();
        RegisterTaskHandlers();
        RegisterCombatHandlers();
        RegisterPkHandlers();
        RegisterNoviceGiftHandlers();
        RegisterFiveElementsGiftHandlers();
        RegisterSkillHandlers();
        RegisterRecycleHandlers();
        RegisterRebirthHandlers();
        RegisterRechargeHandlers();
        RegisterActivityHandlers();
        RegisterCollectionHandlers();
        RegisterSponsorHandlers();
        RegisterChangeJobHandlers();
        RegisterCompoundHandlers();
        RegisterMainlandHandlers();
        RegisterDragonDungeonHandlers();
        RegisterYaochiRewardPreviewHandlers();
        RegisterAscensionHandlers();
        RegisterStrongerWelfareHandlers();
        RegisterDragonTreasureRankHandlers();
        RegisterTaoistDemonHandlers();
        RegisterStrongerGrowthHandlers();
        RegisterEquipEnhanceHandlers();
        RegisterStrongerTreasureMapHandlers();
        RegisterShopHandlers();
        RegisterPlatformRewardHandlers();
        RegisterAutoPlayHandlers();
        RegisterMailHandlers();
        RegisterCountryWarPassHandlers();
        RegisterFirstAchievementHandlers();
        RegisterRecycleBagHandlers();
        RegisterCountryWarHandlers();
        RegisterAstrolabeHandlers();
        RegisterSwordWallHandlers();
        RegisterOfficeHandlers();
        RegisterBladeHandlers();
        RegisterRedPacketHandlers();
        RegisterRedPacketActivityHandlers();
        RegisterMarkSixHandlers();
        RegisterFlippingFunHandlers();
        RegisterFlyingSwordHandlers();
        RegisterFlyingSwordCombatHandlers();
    }

    /// <summary>绑定真实生成的Protobuf类型，解析与校验通过后才调用强类型业务方法。</summary>
    /// <typeparam name="T">固定客户端对应的生成消息类型。</typeparam>
    /// <param name="system">系统号。</param><param name="message">消息号。</param>
    /// <param name="parser">该消息生成的Parser。</param><param name="handler">强类型处理方法。</param>
    /// <param name="stage">允许执行的连接阶段。</param>
    /// <param name="rejectUnknownFields">是否沿用该请求不接受额外字段的约束。</param>
    /// <param name="ownsAccountLocks">是否由处理器核对归属并按顺序获取多角色账号门。</param>
    /// <param name="bypassSerial">是否绕过业务FIFO与账号门在收包线程直接处理。</param>
    private void RegisterProtobuf<T>(byte system, byte message, MessageParser<T> parser,
        Func<ClientSession, T, Task> handler, PacketStage stage = PacketStage.InGame,
        bool rejectUnknownFields = false, bool ownsAccountLocks = false, bool bypassSerial = false) where T : IMessage<T>
    {
        RegisterBinary(system, message, (session, body) =>
        {
            T request = parser.ParseFrom(body);
            // 生成解析器会接受缺少required和重复标量，需保留原入口的严格校验。
            ValidateProtobufRequest(body, request.Descriptor, rejectUnknownFields);
            return handler(session, request);
        }, stage, ownsAccountLocks, bypassSerial);
    }

    /// <summary>登记自定义二进制请求；正文布局由对应模块独立验证，不伪造Protobuf。</summary>
    /// <param name="system">系统号。</param><param name="message">消息号。</param>
    /// <param name="handler">固定正文格式处理方法。</param><param name="stage">允许执行的连接阶段。</param>
    /// <param name="ownsAccountLocks">是否由业务入口自行获取所需账号门；仅用于多角色战斗。</param>
    /// <param name="bypassSerial">是否绕过业务FIFO与账号门在收包线程直接处理。</param>
    private void RegisterBinary(byte system, byte message, Func<ClientSession, byte[], Task> handler,
        PacketStage stage = PacketStage.InGame, bool ownsAccountLocks = false, bool bypassSerial = false)
    {
        if (!packetHandlers.TryAdd((system << 8) | message,
                new PacketHandler(stage, handler, ownsAccountLocks, bypassSerial)))
            throw new InvalidOperationException($"协议处理器重复注册：{system}/{message}。");
    }

    /// <summary>登记已确认无正文的自定义请求，拒绝把额外数据解释为空查询。</summary>
    /// <param name="system">系统号。</param><param name="message">消息号。</param>
    /// <param name="handler">无正文处理方法。</param><param name="stage">允许执行的连接阶段。</param>
    /// <param name="bypassSerial">是否绕过业务FIFO与账号门在收包线程直接处理。</param>
    private void RegisterEmpty(byte system, byte message, Func<ClientSession, Task> handler,
        PacketStage stage = PacketStage.InGame, bool bypassSerial = false) => RegisterBinary(system, message,
        (session, body) =>
        {
            RequireEmpty(body);
            return handler(session);
        }, stage, bypassSerial: bypassSerial);

    /// <summary>按真实描述符验证标量、独立或重复嵌套请求，保留必填和wire约束。</summary>
    /// <param name="body">原始Protobuf正文。</param><param name="descriptor">生成消息描述符。</param>
    /// <param name="rejectUnknownFields">是否拒绝未定义字段。</param>
    private static void ValidateProtobufRequest(byte[] body, MessageDescriptor descriptor, bool rejectUnknownFields)
    {
        CodedInputStream input = new(body);
        HashSet<int> seen = [];
        Dictionary<int, int>? repeatedCounts = null;
        while (!input.IsAtEnd)
        {
            uint tag = input.ReadTag();
            // 标签为零表示正文提前结束或损坏，不能按空消息继续。
            if (tag == 0)
                throw new InvalidDataException("Protobuf 标签无效。");
            int fieldNumber = (int)(tag >> 3);
            WireFormat.WireType wireType = (WireFormat.WireType)(tag & 7);
            FieldDescriptor? field = descriptor.FindFieldByNumber(fieldNumber);
            if (field is null)
            {
                // 未定义字段按开关拒绝，或只跳过其wire值不做业务解释。
                if (rejectUnknownFields)
                    throw new InvalidDataException("请求包含未知Protobuf字段。");
                SkipUnknownField(input, wireType);
                continue;
            }
            // 字段类型和wire类型必须匹配，避免把字符串或嵌套消息误当数字。
            if (!MatchesWireType(field, wireType))
                throw new InvalidDataException($"请求字段类型不受支持或wire错误：{field.FullName}。");
            if (!field.IsRepeated && !seen.Add(fieldNumber))
                throw new InvalidDataException("请求包含重复标量字段。");
            if (field.IsRepeated)
            {
                repeatedCounts ??= [];
                int count = repeatedCounts.GetValueOrDefault(fieldNumber) + 1;
                // 重复项沿用背包处理上限，避免一次请求构造过大集合。
                if (count > 200)
                    throw new InvalidDataException("请求重复项超过当前背包处理上限。");
                repeatedCounts[fieldNumber] = count;
            }
            ValidateFieldValue(input, field, rejectUnknownFields);
            seen.Add(fieldNumber);
        }
        foreach (FieldDescriptor field in descriptor.Fields.InFieldNumberOrder())
        {
            // 必填字段必须实际出现在正文中，生成解析器不会替调用方拒绝缺失。
            if (field.IsRequired && !seen.Contains(field.FieldNumber))
                throw new InvalidDataException($"请求缺少必需字段：{field.FullName}。");
        }
    }

    /// <summary>校验并消费一个字段值；嵌套消息递归扫描，标量只验证类型与范围。</summary>
    /// <param name="input">当前正文流。</param><param name="field">已匹配wire类型的字段描述符。</param>
    /// <param name="rejectUnknownFields">嵌套消息是否拒绝未定义字段。</param>
    private static void ValidateFieldValue(CodedInputStream input, FieldDescriptor field, bool rejectUnknownFields)
    {
        switch (field.FieldType)
        {
            case FieldType.Int32:
                long number = input.ReadInt64();
                // 与旧校验保持一致，超出int32范围的varint按类型错误拒绝。
                if (number is < int.MinValue or > int.MaxValue)
                    throw new InvalidDataException("整数字段类型或范围错误。");
                break;
            case FieldType.Double:
                double value = input.ReadDouble();
                // 非有限数值不能进入坐标、伤害或货币计算。
                if (!double.IsFinite(value))
                    throw new InvalidDataException("数值字段类型错误。");
                break;
            case FieldType.String:
                ByteString text = input.ReadBytes();
                // 文本字段沿用2048字节上限并做严格UTF8校验。
                if (text.Length > 2048)
                    throw new InvalidDataException("文本字段类型或长度错误。");
                _ = StrictUtf8.GetString(text.ToByteArray());
                break;
            case FieldType.Message:
                ValidateProtobufRequest(input.ReadBytes().ToByteArray(), field.MessageType, rejectUnknownFields);
                break;
            default:
                throw new InvalidDataException($"请求字段类型不受支持或wire错误：{field.FullName}。");
        }
    }

    /// <summary>判断描述符字段类型是否与wire类型匹配。</summary>
    /// <param name="field">字段描述符。</param><param name="wireType">实际wire类型。</param>
    /// <returns>类型匹配时为真。</returns>
    private static bool MatchesWireType(FieldDescriptor field, WireFormat.WireType wireType) => field.FieldType switch
    {
        FieldType.Int32 => wireType == WireFormat.WireType.Varint,
        FieldType.Double => wireType == WireFormat.WireType.Fixed64,
        FieldType.String or FieldType.Message => wireType == WireFormat.WireType.LengthDelimited,
        _ => false
    };

    /// <summary>跳过一个未定义字段的wire值，保持流位置与正文边界一致。</summary>
    /// <param name="input">当前正文流。</param><param name="wireType">未定义字段的wire类型。</param>
    private static void SkipUnknownField(CodedInputStream input, WireFormat.WireType wireType)
    {
        switch (wireType)
        {
            case WireFormat.WireType.Varint:
                _ = input.ReadInt64();
                break;
            case WireFormat.WireType.Fixed64:
                _ = input.ReadDouble();
                break;
            case WireFormat.WireType.LengthDelimited:
                _ = input.ReadBytes();
                break;
            case WireFormat.WireType.Fixed32:
                _ = input.ReadFixed32();
                break;
            default:
                throw new InvalidDataException("首阶段请求包含不支持的 wire 类型。");
        }
    }
}
