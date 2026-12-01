using System.Numerics;
using InkFlow.Core.Models;

namespace InkFlow.Core.Scene;

/// <summary>
/// Unified page scene graph combining flexible Document Layers, Z-Order, and R-Tree spatial indexing.
/// </summary>
public sealed class SceneGraph
{
    private readonly Dictionary<Guid, LayerNode> _layers = new();
    private readonly Dictionary<Guid, EntityBase> _entities = new();
    private readonly RTreeSpatialIndex _spatialIndex = new();
    private List<LayerNode> _orderedLayersCache = new();
    private int _nextZIndex;

    public event Action<RectF>? DirtyRegionInvalidated;
    public event Action? StructureChanged;
    public event Action<EntityBase>? EntityAdded;
    public event Action? PaperChanged;
    public event Action? SceneContentChanged;

    public PaperConfig Paper { get; private set; } = new();
    public int EntityCount => _entities.Count;
    public IReadOnlyList<LayerNode> OrderedLayers => _orderedLayersCache;

    private void RebuildLayerOrderCache()
    {
        _orderedLayersCache = _layers.Values.OrderBy(l => l.Order).ToList();
    }

    public bool TryGetLayerOrder(Guid layerId, out int order)
    {
        if (_layers.TryGetValue(layerId, out var layer))
        {
            order = layer.Order;
            return true;
        }
        order = 0;
        return false;
    }

    public void LoadFromPage(PageModel page)
    {
        _layers.Clear();
        _entities.Clear();
        _spatialIndex.Clear();
        _nextZIndex = 0;
        Paper = page.Paper;

        foreach (var layer in page.Layers)
        {
            _layers[layer.Id] = layer;
        }

        if (_layers.Count == 0)
        {
            var def = new LayerNode { Name = "Handwriting & Ink", BadgeColorHex = "#1E5AA8", Order = 0 };
            _layers[def.Id] = def;
        }

        RebuildLayerOrderCache();
        var defaultLayerId = _orderedLayersCache[^1].Id;

        foreach (var entity in page.Entities)
        {
            if (!_layers.ContainsKey(entity.LayerId))
            {
                entity.LayerId = defaultLayerId;
            }
            _entities[entity.Id] = entity;
            _spatialIndex.Insert(entity.Id, entity.ComputeWorldBounds());
            _nextZIndex = Math.Max(_nextZIndex, entity.ZIndex + 1);
        }

        SceneContentChanged?.Invoke();
        StructureChanged?.Invoke();
    }

    public PageModel ExportToPage(Guid pageId, string label) => ExportToPage(pageId, label, cloneEntities: true);

    public PageModel ExportToPage(Guid pageId, string label, bool cloneEntities) => new()
    {
        Id = pageId,
        Label = label,
        Paper = Paper,
        Layers = _orderedLayersCache.ToList(),
        Entities = cloneEntities
            ? _entities.Values.OrderBy(e => e.ZIndex).Select(e => e.DeepClone()).ToList()
            : _entities.Values.OrderBy(e => e.ZIndex).ToList(),
        UpdatedAtUtc = DateTimeOffset.UtcNow
    };

    public Guid GetDefaultInkLayerId() => _orderedLayersCache[^1].Id;

    public void SetPaper(PaperConfig config)
    {
        Paper = config;
        var (w, h) = config.GetLogicalSize();
        PaperChanged?.Invoke();
        DirtyRegionInvalidated?.Invoke(new RectF(0, 0, w, h));
        StructureChanged?.Invoke();
    }

    public void AddLayer(LayerNode layer)
    {
        layer.Order = _layers.Count;
        _layers[layer.Id] = layer;
        RebuildLayerOrderCache();
        StructureChanged?.Invoke();
    }

    public void SetLayerVisibility(Guid layerId, bool visible)
    {
        if (_layers.TryGetValue(layerId, out var layer) && layer.IsVisible != visible)
        {
            layer.IsVisible = visible;
            var (w, h) = Paper.GetLogicalSize();
            SceneContentChanged?.Invoke();
            DirtyRegionInvalidated?.Invoke(new RectF(0, 0, w, h));
            StructureChanged?.Invoke();
        }
    }

    public void SetLayerLocked(Guid layerId, bool locked)
    {
        if (_layers.TryGetValue(layerId, out var layer))
        {
            layer.IsLocked = locked;
            StructureChanged?.Invoke();
        }
    }

    public void AddEntity(EntityBase entity)
    {
        if (entity.LayerId == Guid.Empty || !_layers.ContainsKey(entity.LayerId))
        {
            entity.LayerId = GetDefaultInkLayerId();
        }
        if (entity.ZIndex <= 0)
        {
            entity.ZIndex = ++_nextZIndex;
        }
        else
        {
            _nextZIndex = Math.Max(_nextZIndex, entity.ZIndex + 1);
        }

        var bounds = entity.ComputeWorldBounds();
        _entities[entity.Id] = entity;
        _spatialIndex.Insert(entity.Id, bounds);
        EntityAdded?.Invoke(entity);
        DirtyRegionInvalidated?.Invoke(bounds);
        StructureChanged?.Invoke();
    }

    public bool RemoveEntity(Guid entityId, out EntityBase? removed)
    {
        if (!_entities.TryGetValue(entityId, out removed))
            return false;

        var oldBounds = removed.ComputeWorldBounds();
        _entities.Remove(entityId);
        _spatialIndex.Remove(entityId);
        SceneContentChanged?.Invoke();
        DirtyRegionInvalidated?.Invoke(oldBounds);
        StructureChanged?.Invoke();
        return true;
    }

    public EntityBase? GetEntity(Guid id) => _entities.GetValueOrDefault(id);

    public void ApplyTransform(Guid entityId, Matrix3x2 deltaTransform)
    {
        if (!_entities.TryGetValue(entityId, out var entity)) return;
        var oldBounds = entity.ComputeWorldBounds();
        entity.Transform = entity.Transform * deltaTransform;
        var newBounds = entity.ComputeWorldBounds();
        _spatialIndex.Update(entityId, newBounds);
        SceneContentChanged?.Invoke();
        DirtyRegionInvalidated?.Invoke(oldBounds.Union(newBounds));
    }

    public void ApplyTransformBatch(IReadOnlyList<Guid> entityIds, Matrix3x2 deltaTransform, bool silent = false)
    {
        var dirty = RectF.Empty;
        for (int i = 0; i < entityIds.Count; i++)
        {
            if (!_entities.TryGetValue(entityIds[i], out var entity)) continue;
            var oldBounds = entity.ComputeWorldBounds();
            entity.Transform = entity.Transform * deltaTransform;
            var newBounds = entity.ComputeWorldBounds();
            _spatialIndex.Update(entityIds[i], newBounds);
            dirty = dirty.Union(oldBounds.Union(newBounds));
        }
        if (!silent && !dirty.IsEmpty)
        {
            SceneContentChanged?.Invoke();
            DirtyRegionInvalidated?.Invoke(dirty);
        }
    }

    public void BringForward(Guid entityId)
    {
        if (!_entities.TryGetValue(entityId, out var entity)) return;
        entity.ZIndex = ++_nextZIndex;
        SceneContentChanged?.Invoke();
        DirtyRegionInvalidated?.Invoke(entity.ComputeWorldBounds());
        StructureChanged?.Invoke();
    }

    public List<EntityBase> QueryVisibleEntities(RectF viewport)
    {
        var ids = _spatialIndex.Query(viewport);
        var visible = new List<EntityBase>(ids.Count);
        foreach (var id in ids)
        {
            if (_entities.TryGetValue(id, out var e) &&
                _layers.TryGetValue(e.LayerId, out var layer) &&
                layer.IsVisible)
            {
                visible.Add(e);
            }
        }

        visible.Sort((a, b) =>
        {
            int layerCmp = _layers[a.LayerId].Order.CompareTo(_layers[b.LayerId].Order);
            return layerCmp != 0 ? layerCmp : a.ZIndex.CompareTo(b.ZIndex);
        });
        return visible;
    }

    public List<EntityBase> HitTest(PointF point, float radius = 6f)
    {
        var ids = _spatialIndex.QueryPoint(point, radius);
        var hits = new List<EntityBase>(ids.Count);
        foreach (var id in ids)
        {
            if (_entities.TryGetValue(id, out var e) &&
                _layers.TryGetValue(e.LayerId, out var layer) &&
                layer.IsVisible && !layer.IsLocked && !e.IsLocked)
            {
                hits.Add(e);
            }
        }
        hits.Sort((a, b) => b.ZIndex.CompareTo(a.ZIndex));
        return hits;
    }
}
