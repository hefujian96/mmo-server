using System;
using System.Collections.Generic;

namespace Mmo.Game.World;

/// <summary>实体种类。数值与协议里的 EntityView.Kind 保持一致。</summary>
public enum EntityKind : byte
{
    Player = 1,
    Monster = 2,
    Drop = 3,
    Npc = 4,
}

/// <summary>AOI 网格里的一个节点。只存位置与引用，不存业务逻辑。</summary>
public sealed class AoiNode
{
    public long WorldId;
    public EntityKind Kind;
    public object Entity;
    public float X;
    public float Z;
    public int CellX;
    public int CellZ;
    public bool Active = true;
}

/// <summary>
/// 九宫格 AOI。
/// <para>
/// 只有"跨格"才需要重算视野；格内移动是零成本的。
/// 这是九宫格能扛住高密度的根本原因。
/// </para>
/// </summary>
public sealed class AoiGrid
{
    public const int CellSize = 24;

    private readonly Dictionary<long, List<AoiNode>> _cells = new();
    private int _nodeCount;

    public int NodeCount => _nodeCount;
    public int CellCount => _cells.Count;

    private static long CellKey(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;

    public static int ToCell(float v) => (int)MathF.Floor(v / CellSize);

    public void Insert(AoiNode node)
    {
        node.CellX = ToCell(node.X);
        node.CellZ = ToCell(node.Z);
        GetOrCreate(CellKey(node.CellX, node.CellZ)).Add(node);
        node.Active = true;
        _nodeCount++;
    }

    public void Remove(AoiNode node)
    {
        if (!node.Active) return;
        if (_cells.TryGetValue(CellKey(node.CellX, node.CellZ), out var list))
            list.Remove(node);
        node.Active = false;
        _nodeCount--;
    }

    /// <summary>移动并维护格子归属。返回 true 表示跨格（需要重算视野）。</summary>
    public bool Move(AoiNode node, float x, float z)
    {
        int cx = ToCell(x);
        int cz = ToCell(z);

        if (cx == node.CellX && cz == node.CellZ)
        {
            node.X = x;
            node.Z = z;
            return false;
        }

        if (_cells.TryGetValue(CellKey(node.CellX, node.CellZ), out var oldList))
            oldList.Remove(node);

        node.X = x;
        node.Z = z;
        node.CellX = cx;
        node.CellZ = cz;
        GetOrCreate(CellKey(cx, cz)).Add(node);
        return true;
    }

    /// <summary>取 3×3 格内所有活跃节点（不含自己），写入 result。</summary>
    public void Query9(AoiNode self, List<AoiNode> result)
    {
        result.Clear();
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!_cells.TryGetValue(CellKey(self.CellX + dx, self.CellZ + dz), out var list))
                    continue;

                // 倒序遍历：即使遍历中元素被移除也不会越界
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var n = list[i];
                    if (n.Active && n.WorldId != self.WorldId) result.Add(n);
                }
            }
        }
    }

    /// <summary>清空并返回被移除的节点，用于场景关闭。</summary>
    public void Clear()
    {
        _cells.Clear();
        _nodeCount = 0;
    }

    private List<AoiNode> GetOrCreate(long key)
    {
        if (!_cells.TryGetValue(key, out var list))
            _cells[key] = list = new List<AoiNode>(16);
        return list;
    }
}
