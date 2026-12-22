using System.Buffers.Binary;
using System.Text;

namespace WebGame.Server;

/// <summary>固定客户端版本的应用层业务消息及服务端完成接收校验的单调时间。</summary>
/// <param name="SystemId">客户端系统号。</param>
/// <param name="MessageId">客户端消息号。</param>
/// <param name="Body">协议正文。</param>
internal sealed record GamePacket(byte SystemId, byte MessageId, byte[] Body)
{
    /// <summary>完整消息解码完成时的TickCount64，用于测量服务端队列等待，不参与玩法判定。</summary>
    public long ReceivedAtTick { get; init; } = Environment.TickCount64;
}

/// <summary>还原客户端模块 364430、574228、421524 的盐值、CRC 与包头。</summary>
internal static class GamePacketCodec
{
    public const int MaximumPacketLength = 65547;
    private const uint Tag = 0xCCEE;
    private const ushort HeaderSeed = 30301;

    /// <summary>按 JavaScript 的三十二位位运算生成当前连接密钥。</summary>
    /// <param name="clientSalt">客户端盐值。</param><param name="serverSalt">服务端盐值。</param>
    /// <returns>JavaScript 位运算对应的低三十二位密钥。</returns>
    public static uint MakeKey(uint clientSalt, uint serverSalt) => unchecked((uint)(8254 + (int)(clientSalt ^ serverSalt)));

    /// <summary>计算客户端使用的反射 CRC16，初始值和最终异或均为零。</summary>
    /// <param name="bytes">需要校验的完整字节范围。</param><returns>十六位校验值。</returns>
    public static ushort Crc(ReadOnlySpan<byte> bytes)
    {
        ushort value = 0;
        // 逐位实现与客户端反射表同义，避免移植时混淆 CRC 的初始值和结束位置。
        foreach (byte item in bytes)
        {
            value ^= item;
            for (int bit = 0; bit < 8; bit++)
                value = (ushort)((value >> 1) ^ ((value & 1) != 0 ? 0x8408 : 0));
        }
        return value;
    }

    /// <summary>计算对方应回传的两字节握手校验值。</summary>
    /// <param name="key">当前连接密钥。</param><returns>小端密钥字节的校验值。</returns>
    public static ushort CheckKey(uint key)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, key);
        return Crc(bytes);
    }

    /// <summary>验证一个客户端应用包；序号由会话在验证通过后单独检查。</summary>
    /// <param name="bytes">一个完整应用包。</param><param name="key">当前连接密钥。</param>
    /// <param name="sequence">包内客户端自增序号。</param><returns>头与校验均合法的消息。</returns>
    public static GamePacket Decode(byte[] bytes, uint key, out uint sequence)
    {
        // 客户端发包有额外四字节序号，不能套用服务端发包正文偏移。
        if (bytes.Length < 18 || bytes.Length > MaximumPacketLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Tag ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) != bytes.Length - 12)
            throw new InvalidDataException("游戏包长度或标记无效。");
        // 头部只在栈上复制一份用于解密与 CRC 校验，避免每个入站包额外分配数组。
        Span<byte> header = stackalloc byte[12];
        bytes.AsSpan(0, 12).CopyTo(header);
        for (int index = 8; index < 12; index++)
            header[index] ^= (byte)(key >> ((index % 4) * 8));
        ushort bodyCrc = BinaryPrimitives.ReadUInt16LittleEndian(header[8..]);
        ushort headerCrc = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
        BinaryPrimitives.WriteUInt16LittleEndian(header[10..], HeaderSeed);
        // 先验证正文再验证带默认校验种子的头，只有 8..11 字节参与 XOR。
        if (bodyCrc != Crc(bytes.AsSpan(12)) || headerCrc != Crc(header))
            throw new InvalidDataException("游戏包 CRC 校验失败。");
        sequence = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12));
        return new GamePacket(bytes[16], bytes[17], bytes.AsSpan(18).ToArray());
    }

    /// <summary>生成客户端实际接收的十二字节头和两字节消息号，不插入客户端序号。</summary>
    /// <param name="systemId">系统号。</param><param name="messageId">消息号。</param>
    /// <param name="body">已编码正文。</param><returns>完整服务端应用包。</returns>
    public static byte[] Encode(byte systemId, byte messageId, byte[] body)
    {
        if (body.Length > ushort.MaxValue - 2)
            throw new InvalidDataException("服务端游戏包长度超过协议上限。");
        byte[] bytes = new byte[14 + body.Length];
        // 接收客户端跳过两个 CRC 字段；仍填写正确校验，避免把未初始化数据发出。
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, Tag);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)(bytes.Length - 12));
        bytes[12] = systemId;
        bytes[13] = messageId;
        body.CopyTo(bytes, 14);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), Crc(bytes.AsSpan(12)));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), HeaderSeed);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), Crc(bytes.AsSpan(0, 12)));
        return bytes;
    }
}

/// <summary>对应 GameByteArray 小端数字和 UTF8 长度加末尾零的自定义正文。</summary>
internal sealed class GameByteWriter : IDisposable
{
    private readonly MemoryStream _stream = new();
    private readonly BinaryWriter _writer;

    /// <summary>创建独立正文写入器。</summary>
    public GameByteWriter() => _writer = new BinaryWriter(_stream, Encoding.UTF8, true);

    /// <summary>写入有符号三十二位整数。</summary>
    /// <param name="value">整数值。</param>
    public void Int(int value) => _writer.Write(value);

    /// <summary>写入有符号十六位整数。</summary>
    /// <param name="value">整数值。</param>
    public void Short(short value) => _writer.Write(value);

    /// <summary>写入一个字节。</summary>
    /// <param name="value">字节值。</param>
    public void Byte(byte value) => _writer.Write(value);

    /// <summary>按客户端 double 表示写入数值。</summary>
    /// <param name="value">数值。</param>
    public void Double(double value) => _writer.Write(value);

    /// <summary>写入小端 UTF8 字节长度、内容及客户端约定的零字节。</summary>
    /// <param name="value">需要写入的文本；超长时拒绝。</param>
    public void String(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        // UTF 长度只占两字节，超长字符串必须拒绝而非截断。
        // 正文上限还要容纳两字节长度和末尾零字节。
        if (_stream.Length + bytes.LongLength + 3 > ushort.MaxValue - 2)
            throw new InvalidDataException("游戏字符串过长。");
        _writer.Write((ushort)bytes.Length);
        _writer.Write(bytes);
        _writer.Write((byte)0);
    }

    /// <summary>返回当前正文副本。</summary>
    /// <returns>独立字节数组。</returns>
    public byte[] ToArray() => _stream.ToArray();

    /// <summary>释放正文流。</summary>
    public void Dispose()
    {
        _writer.Dispose();
        _stream.Dispose();
    }
}
