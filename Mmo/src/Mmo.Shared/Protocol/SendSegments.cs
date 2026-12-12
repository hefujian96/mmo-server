using System;
using System.Collections.Generic;

namespace Mmo.Shared.Protocol;

public static class SendSegments
{
    /// <summary>从分散发送列表中跳过已写出的字节，保留首个未写完的分段。</summary>
    public static void Advance(List<ArraySegment<byte>> segments, int sent)
    {
        if (sent < 0) throw new ArgumentOutOfRangeException(nameof(sent));
        int index = 0;
        while (index < segments.Count && sent >= segments[index].Count)
            sent -= segments[index++].Count;
        if (sent > 0)
        {
            if (index == segments.Count) throw new ArgumentOutOfRangeException(nameof(sent));
            segments[index] = segments[index].Slice(sent);
        }
        if (index > 0) segments.RemoveRange(0, index);
    }
}
