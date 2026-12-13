using ProtoBuf;

namespace Mmo.Shared.Messages;

// ============================ System ============================

[ProtoContract]
public sealed class ReqHeartbeat : Protocol.IMessage
{
    [ProtoMember(1)] public long ClientTimeMs { get; set; }
}

[ProtoContract]
public sealed class ResHeartbeat : Protocol.IMessage
{
    [ProtoMember(1)] public long ServerTimeMs { get; set; }
}

[ProtoContract]
public sealed class ReqAuth : Protocol.IMessage
{
    [ProtoMember(1)] public string Token { get; set; }
}

[ProtoContract]
public sealed class ResAuth : Protocol.IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long AccountId { get; set; }
    [ProtoMember(3)] public string Message { get; set; }
}

[ProtoContract]
public sealed class NotifyKick : Protocol.IMessage
{
    [ProtoMember(1)] public int Reason { get; set; }
    [ProtoMember(2)] public string Message { get; set; }
}
