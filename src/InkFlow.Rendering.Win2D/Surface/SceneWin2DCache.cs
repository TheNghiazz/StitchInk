using InkFlow.Core.Models;
using InkFlow.Core.Scene;
using InkFlow.Rendering.Win2D.Brushes;
using InkFlow.Rendering.Win2D.Paper;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Windows.Foundation;

namespace InkFlow.Rendering.Win2D.Surface;

/// <summary>
/// Offscreen GPU multi-layer cache separating Paper, Dry Scene (with O(1) top-Z append),
/// and Active Wet Stroke (incremental O(1) segment baking) for constant sub-millisecond frames.
/// </summary>
public sealed class SceneWin2DCache : IDisposable
{
    private const float MaxSurfacePixels = 4096f;

    private CanvasRenderTarget? _paperTarget;
    private CanvasRenderTarget? _dryTarget;
    private CanvasRenderTarget? _wetTarget;

    private PaperConfig? _cachedPaper;
    private float _cachedWidth;
    private float _cachedHeight;
    private float _cachedDpi;

    private bool _paperDirty = true;
    private bool _dryDirty = true;

    private int _maxCachedZIndex;
    private int _topVisibleLayerOrder;

    private Guid? _activeWetStrokeId;
    private int _wetDrawnPointCount;

    public void InvalidatePaper()
    {
        _paperDirty = true;
        _dryDirty = true;
    }

    public void InvalidateDry()
    {
        _dryDirty = true;
    }

    public void InvalidateAll()
    {
        _paperDirty = true;
        _dryDirty = true;
        ResetWet();
    }

    public void ResetWet()
    {
        _activeWetStrokeId = null;
        _wetDrawnPointCount = 0;
    }

    /// <summary>
    /// Attempts an O(1) incremental append of a newly committed entity onto the dry render target.
    /// Falls back to full dry invalidation if the entity is below existing Z-order or target is uninitialized.
    /// </summary>
    public bool TryAppendDryEntity(SceneGraph scene, EntityBase entity, Func<ImageEntity, CanvasBitmap?>? imageResolver = null)
    {
        if (_paperDirty || _dryDirty || _dryTarget is null)
        {
            _dryDirty = true;
            return false;
        }

        if (!scene.TryGetLayerOrder(entity.LayerId, out int layerOrder))
        {
            _dryDirty = true;
            return false;
        }

        if (layerOrder < _topVisibleLayerOrder || entity.ZIndex < _maxCachedZIndex)
        {
            _dryDirty = true;
            return false;
        }

        var layers = scene.OrderedLayers;
        for (int i = 0; i < layers.Count; i++)
        {
            if (layers[i].Id == entity.LayerId && !layers[i].IsVisible)
            {
                return true;
            }
        }

        using (var dds = _dryTarget.CreateDrawingSession())
        {
            SceneWin2DRenderer.DrawSingleEntity(dds, entity, scene.Paper.IsBlackPaper, imageResolver);
        }

        _topVisibleLayerOrder = Math.Max(_topVisibleLayerOrder, layerOrder);
        _maxCachedZIndex = Math.Max(_maxCachedZIndex, entity.ZIndex);
        return true;
    }

    public void Render(
        CanvasDrawingSession ds,
        ICanvasResourceCreatorWithDpi resourceCreator,
        SceneGraph scene,
        float width,
        float height,
        float dpi,
        CanvasOverlayState? overlays)
    {
        if (width <= 0 || height <= 0) return;

        float effectiveDpi = ComputeSafeDpi(width, height, dpi);
        var device = resourceCreator.Device;

        EnsureStaticTargets(device, width, height, effectiveDpi);

        var fullRect = new Rect(0, 0, width, height);

        if (_paperDirty || !Equals(_cachedPaper, scene.Paper))
        {
            using (var pds = _paperTarget!.CreateDrawingSession())
            {
                pds.Clear(Colors.Transparent);
                ProceduralPaperRenderer.DrawPaper(pds, scene.Paper, width, height);
            }
            _cachedPaper = scene.Paper;
            _paperDirty = false;
            _dryDirty = true;
        }

        if (_dryDirty)
        {
            using (var dds = _dryTarget!.CreateDrawingSession())
            {
                dds.Clear(Colors.Transparent);
                dds.DrawImage(_paperTarget!, fullRect);

                var entities = scene.QueryVisibleEntities(new RectF(0, 0, width, height));
                SceneWin2DRenderer.DrawEntities(dds, entities, scene.Paper.IsBlackPaper, overlays?.ImageResolver);

                _maxCachedZIndex = 0;
                _topVisibleLayerOrder = 0;
                for (int i = 0; i < entities.Count; i++)
                {
                    if (entities[i].ZIndex > _maxCachedZIndex) _maxCachedZIndex = entities[i].ZIndex;
                    if (scene.TryGetLayerOrder(entities[i].LayerId, out int lo) && lo > _topVisibleLayerOrder)
                        _topVisibleLayerOrder = lo;
                }
            }
            _dryDirty = false;
        }

        // Single GPU blit for paper + all dry entities
        ds.DrawImage(_dryTarget!, fullRect);

        if (overlays is null) return;

        bool isBlackPaper = scene.Paper.IsBlackPaper;

        if (overlays.EphemeralLaserStrokes is { Count: > 0 } laserStrokes)
        {
            for (int i = 0; i < laserStrokes.Count; i++)
                InkBrushRenderer.DrawStroke(ds, laserStrokes[i], isBlackPaper);
        }

        if (overlays.HoldToShapePreview is not null)
        {
            SceneWin2DRenderer.DrawShape(ds, overlays.HoldToShapePreview, isBlackPaper);
        }
        else if (overlays.ActiveShapeDrag is not null)
        {
            SceneWin2DRenderer.DrawShape(ds, overlays.ActiveShapeDrag, isBlackPaper);
        }
        else if (overlays.ActiveWetStroke is { } wet)
        {
            DrawActiveWetStroke(ds, device, width, height, effectiveDpi, fullRect, wet, isBlackPaper);
        }
        else if (_activeWetStrokeId is not null)
        {
            ResetWet();
        }

        SceneWin2DRenderer.DrawOverlaysAfterWet(ds, width, height, isBlackPaper, overlays);
    }

    private void DrawActiveWetStroke(
        CanvasDrawingSession ds,
        CanvasDevice device,
        float width,
        float height,
        float effectiveDpi,
        Rect fullRect,
        InkStrokeEntity wet,
        bool isBlackPaper)
    {
        // Highlighter uses CanvasBlend.Min against underlying dry layer via 1 fast polyline geometry.
        if (wet.PenKind is PenKind.HighlighterChisel or PenKind.HighlighterRound)
        {
            InkBrushRenderer.DrawStrokeRange(ds, wet, 1, wet.Points.Count - 1, isBlackPaper, isLiveTip: true, forceVectorFallback: true);
            return;
        }

        if (_wetTarget is null || _wetTarget.Device != device)
        {
            _wetTarget?.Dispose();
            _wetTarget = new CanvasRenderTarget(device, width, height, effectiveDpi);
            _activeWetStrokeId = null;
            _wetDrawnPointCount = 0;
        }

        int ptCount = wet.Points.Count;
        if (ptCount == 0) return;

        if (_activeWetStrokeId != wet.Id || ptCount < _wetDrawnPointCount)
        {
            using (var wds = _wetTarget.CreateDrawingSession())
            {
                wds.Clear(Colors.Transparent);
                InkBrushRenderer.DrawStrokeRange(wds, wet, 1, ptCount - 1, isBlackPaper, isLiveTip: true, forceVectorFallback: true);
            }
            _activeWetStrokeId = wet.Id;
            _wetDrawnPointCount = ptCount;
        }
        else if (_wetDrawnPointCount == 1 && ptCount >= 2)
        {
            using (var wds = _wetTarget.CreateDrawingSession())
            {
                wds.Clear(Colors.Transparent);
                InkBrushRenderer.DrawStrokeRange(wds, wet, 1, ptCount - 1, isBlackPaper, isLiveTip: true, forceVectorFallback: true);
            }
            _wetDrawnPointCount = ptCount;
        }
        else if (ptCount > _wetDrawnPointCount)
        {
            using (var wds = _wetTarget.CreateDrawingSession())
            {
                InkBrushRenderer.DrawStrokeRange(wds, wet, _wetDrawnPointCount, ptCount - 1, isBlackPaper, isLiveTip: true, forceVectorFallback: true);
            }
            _wetDrawnPointCount = ptCount;
        }

        ds.DrawImage(_wetTarget, fullRect);
    }

    private void EnsureStaticTargets(CanvasDevice device, float width, float height, float effectiveDpi)
    {
        bool needRecreate = _paperTarget is null ||
                            _dryTarget is null ||
                            _paperTarget.Device != device ||
                            MathF.Abs(_cachedWidth - width) > 0.5f ||
                            MathF.Abs(_cachedHeight - height) > 0.5f ||
                            MathF.Abs(_cachedDpi - effectiveDpi) > 0.5f;

        if (!needRecreate) return;

        DisposeTargets();
        _paperTarget = new CanvasRenderTarget(device, width, height, effectiveDpi);
        _dryTarget = new CanvasRenderTarget(device, width, height, effectiveDpi);
        _cachedWidth = width;
        _cachedHeight = height;
        _cachedDpi = effectiveDpi;
        _paperDirty = true;
        _dryDirty = true;
        ResetWet();
    }

    private static float ComputeSafeDpi(float width, float height, float dpi)
    {
        float effectiveDpi = Math.Max(48f, dpi);
        float maxDim = Math.Max(width, height);
        if (maxDim * (effectiveDpi / 96f) > MaxSurfacePixels)
        {
            effectiveDpi = 96f * (MaxSurfacePixels / maxDim);
        }
        return Math.Max(48f, effectiveDpi);
    }

    public void DisposeTargets()
    {
        _paperTarget?.Dispose();
        _paperTarget = null;
        _dryTarget?.Dispose();
        _dryTarget = null;
        _wetTarget?.Dispose();
        _wetTarget = null;
        _cachedPaper = null;
    }

    public void Dispose()
    {
        DisposeTargets();
    }
}
