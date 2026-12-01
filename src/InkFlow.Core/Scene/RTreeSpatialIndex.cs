using InkFlow.Core.Models;

namespace InkFlow.Core.Scene;

/// <summary>
/// Dynamic 2D R-Tree with quadratic node splitting for O(log N) viewport culling and hit-testing.
/// </summary>
public sealed class RTreeSpatialIndex
{
    private const int MaxEntries = 16;
    private const int MinEntries = 4;

    private sealed class Node
    {
        public bool IsLeaf;
        public RectF Bounds = RectF.Empty;
        public List<Entry> Entries = new(MaxEntries + 1);

        public void RecalculateBounds()
        {
            var b = RectF.Empty;
            for (int i = 0; i < Entries.Count; i++)
            {
                b = b.Union(Entries[i].Bounds);
            }
            Bounds = b;
        }
    }

    private struct Entry
    {
        public RectF Bounds;
        public Guid ItemId;
        public Node? Child;
    }

    private Node _root = new() { IsLeaf = true };
    private readonly Dictionary<Guid, RectF> _itemBounds = new();

    public int Count => _itemBounds.Count;

    public void Clear()
    {
        _root = new Node { IsLeaf = true };
        _itemBounds.Clear();
    }

    public void Insert(Guid id, RectF bounds)
    {
        if (_itemBounds.ContainsKey(id))
        {
            Update(id, bounds);
            return;
        }

        _itemBounds[id] = bounds;
        var split = InsertInternal(_root, new Entry { Bounds = bounds, ItemId = id });
        if (split is not null)
        {
            var newRoot = new Node { IsLeaf = false };
            newRoot.Entries.Add(new Entry { Bounds = _root.Bounds, Child = _root });
            newRoot.Entries.Add(new Entry { Bounds = split.Bounds, Child = split });
            newRoot.RecalculateBounds();
            _root = newRoot;
        }
    }

    public bool Remove(Guid id)
    {
        if (!_itemBounds.TryGetValue(id, out var bounds))
            return false;

        _itemBounds.Remove(id);
        RemoveInternal(_root, id, bounds);
        if (!_root.IsLeaf && _root.Entries.Count == 1 && _root.Entries[0].Child is not null)
        {
            _root = _root.Entries[0].Child!;
        }
        return true;
    }

    public void Update(Guid id, RectF newBounds)
    {
        Remove(id);
        Insert(id, newBounds);
    }

    public List<Guid> Query(RectF area)
    {
        var results = new List<Guid>();
        if (_itemBounds.Count == 0 || area.IsEmpty) return results;
        QueryInternal(_root, area, results);
        return results;
    }

    public List<Guid> QueryPoint(PointF point, float radius = 2f) =>
        Query(new RectF(point.X - radius, point.Y - radius, radius * 2f, radius * 2f));

    private static void QueryInternal(Node node, RectF area, List<Guid> results)
    {
        if (!node.Bounds.Intersects(area)) return;
        for (int i = 0; i < node.Entries.Count; i++)
        {
            var e = node.Entries[i];
            if (!e.Bounds.Intersects(area)) continue;
            if (node.IsLeaf)
            {
                results.Add(e.ItemId);
            }
            else if (e.Child is not null)
            {
                QueryInternal(e.Child, area, results);
            }
        }
    }

    private static Node? InsertInternal(Node node, Entry entry)
    {
        if (node.IsLeaf)
        {
            node.Entries.Add(entry);
            node.Bounds = node.Bounds.Union(entry.Bounds);
            return node.Entries.Count > MaxEntries ? SplitNode(node) : null;
        }

        int bestIdx = ChooseSubtree(node, entry.Bounds);
        var chosen = node.Entries[bestIdx];
        var splitChild = InsertInternal(chosen.Child!, entry);
        chosen.Bounds = chosen.Child!.Bounds;
        node.Entries[bestIdx] = chosen;

        if (splitChild is not null)
        {
            node.Entries.Add(new Entry { Bounds = splitChild.Bounds, Child = splitChild });
        }

        node.RecalculateBounds();
        return node.Entries.Count > MaxEntries ? SplitNode(node) : null;
    }

    private static int ChooseSubtree(Node node, RectF target)
    {
        int bestIdx = 0;
        float minEnlargement = float.MaxValue;
        float minArea = float.MaxValue;

        for (int i = 0; i < node.Entries.Count; i++)
        {
            var eb = node.Entries[i].Bounds;
            var area = eb.Area;
            var enlargement = eb.Union(target).Area - area;
            if (enlargement < minEnlargement ||
                (Math.Abs(enlargement - minEnlargement) < 1e-4f && area < minArea))
            {
                minEnlargement = enlargement;
                minArea = area;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static Node SplitNode(Node node)
    {
        var entries = node.Entries;
        int seed1 = 0, seed2 = 1;
        float worstWaste = float.MinValue;

        for (int i = 0; i < entries.Count; i++)
        {
            for (int j = i + 1; j < entries.Count; j++)
            {
                var combined = entries[i].Bounds.Union(entries[j].Bounds);
                var waste = combined.Area - entries[i].Bounds.Area - entries[j].Bounds.Area;
                if (waste > worstWaste)
                {
                    worstWaste = waste;
                    seed1 = i;
                    seed2 = j;
                }
            }
        }

        var group1 = new List<Entry>(MaxEntries) { entries[seed1] };
        var group2 = new List<Entry>(MaxEntries) { entries[seed2] };
        var b1 = entries[seed1].Bounds;
        var b2 = entries[seed2].Bounds;

        for (int i = 0; i < entries.Count; i++)
        {
            if (i == seed1 || i == seed2) continue;
            var e = entries[i];

            int remaining = entries.Count - i;
            if (group1.Count + remaining == MinEntries)
            {
                group1.Add(e);
                b1 = b1.Union(e.Bounds);
            }
            else if (group2.Count + remaining == MinEntries)
            {
                group2.Add(e);
                b2 = b2.Union(e.Bounds);
            }
            else
            {
                float d1 = b1.Union(e.Bounds).Area - b1.Area;
                float d2 = b2.Union(e.Bounds).Area - b2.Area;
                if (d1 < d2 || (Math.Abs(d1 - d2) < 1e-4f && b1.Area <= b2.Area))
                {
                    group1.Add(e);
                    b1 = b1.Union(e.Bounds);
                }
                else
                {
                    group2.Add(e);
                    b2 = b2.Union(e.Bounds);
                }
            }
        }

        node.Entries = group1;
        node.Bounds = b1;

        var sibling = new Node { IsLeaf = node.IsLeaf, Entries = group2, Bounds = b2 };
        return sibling;
    }

    private static bool RemoveInternal(Node node, Guid id, RectF bounds)
    {
        if (!node.Bounds.Intersects(bounds)) return false;

        if (node.IsLeaf)
        {
            for (int i = 0; i < node.Entries.Count; i++)
            {
                if (node.Entries[i].ItemId == id)
                {
                    node.Entries.RemoveAt(i);
                    node.RecalculateBounds();
                    return true;
                }
            }
            return false;
        }

        for (int i = 0; i < node.Entries.Count; i++)
        {
            var e = node.Entries[i];
            if (e.Child is not null && RemoveInternal(e.Child, id, bounds))
            {
                if (e.Child.Entries.Count == 0)
                {
                    node.Entries.RemoveAt(i);
                }
                else
                {
                    e.Bounds = e.Child.Bounds;
                    node.Entries[i] = e;
                }
                node.RecalculateBounds();
                return true;
            }
        }
        return false;
    }
}
