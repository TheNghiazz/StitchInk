using System.Numerics;
using InkFlow.Core.Models;
using InkFlow.Core.Scene;

namespace InkFlow.Core.History;

public interface IUndoableCommand
{
    string Description { get; }
    void Execute();
    void Undo();
}

/// <summary>
/// Atomic transaction-capable Undo/Redo stack supporting multi-step grouping
/// (e.g., precision eraser drag or multi-page spacer reflow as 1 single Undo step).
/// </summary>
public sealed class UndoRedoStack
{
    private readonly Stack<IUndoableCommand> _undo = new();
    private readonly Stack<IUndoableCommand> _redo = new();
    private readonly int _maxDepth;
    private List<IUndoableCommand>? _activeTransaction;
    private string _activeTransactionName = string.Empty;

    public event Action? StateChanged;

    public UndoRedoStack(int maxDepth = 200) => _maxDepth = Math.Max(10, maxDepth);

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;
    public bool IsInTransaction => _activeTransaction is not null;

    public void Execute(IUndoableCommand command)
    {
        command.Execute();
        if (_activeTransaction is not null)
        {
            _activeTransaction.Add(command);
            return;
        }
        PushCommitted(command);
    }

    public void BeginTransaction(string description)
    {
        if (_activeTransaction is not null)
            throw new InvalidOperationException("Nested transactions are not supported.");
        _activeTransaction = new List<IUndoableCommand>();
        _activeTransactionName = description;
    }

    public void CommitTransaction()
    {
        if (_activeTransaction is null) return;
        var list = _activeTransaction;
        _activeTransaction = null;
        if (list.Count == 0) return;

        IUndoableCommand committed = list.Count == 1
            ? list[0]
            : new CompositeTransactionCommand(_activeTransactionName, list);
        PushCommitted(committed);
    }

    public void RollbackTransaction()
    {
        if (_activeTransaction is null) return;
        var list = _activeTransaction;
        _activeTransaction = null;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            list[i].Undo();
        }
        StateChanged?.Invoke();
    }

    public bool Undo()
    {
        if (_activeTransaction is not null) CommitTransaction();
        if (_undo.Count == 0) return false;
        var cmd = _undo.Pop();
        cmd.Undo();
        _redo.Push(cmd);
        StateChanged?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        var cmd = _redo.Pop();
        cmd.Execute();
        _undo.Push(cmd);
        StateChanged?.Invoke();
        return true;
    }

    public void Clear()
    {
        _activeTransaction = null;
        _undo.Clear();
        _redo.Clear();
        StateChanged?.Invoke();
    }

    private void PushCommitted(IUndoableCommand command)
    {
        _undo.Push(command);
        _redo.Clear();
        if (_undo.Count > _maxDepth)
        {
            var trimmed = _undo.Take(_maxDepth).Reverse().ToArray();
            _undo.Clear();
            foreach (var item in trimmed) _undo.Push(item);
        }
        StateChanged?.Invoke();
    }

    private sealed class CompositeTransactionCommand(string description, List<IUndoableCommand> children) : IUndoableCommand
    {
        public string Description => description;

        public void Execute()
        {
            for (int i = 0; i < children.Count; i++)
                children[i].Execute();
        }

        public void Undo()
        {
            for (int i = children.Count - 1; i >= 0; i--)
                children[i].Undo();
        }
    }
}

public sealed class AddEntityCommand(SceneGraph scene, EntityBase entity) : IUndoableCommand
{
    private readonly EntityBase _snapshot = entity.DeepClone();
    public string Description => $"Add {entity.Kind}";

    public void Execute() => scene.AddEntity(_snapshot.DeepClone());
    public void Undo() => scene.RemoveEntity(_snapshot.Id, out _);
}

public sealed class RemoveEntityCommand(SceneGraph scene, Guid entityId) : IUndoableCommand
{
    private EntityBase? _removedSnapshot;
    public string Description => "Delete Entity";

    public void Execute()
    {
        if (scene.RemoveEntity(entityId, out var removed) && removed is not null)
            _removedSnapshot = removed.DeepClone();
    }

    public void Undo()
    {
        if (_removedSnapshot is not null)
            scene.AddEntity(_removedSnapshot.DeepClone());
    }
}

public sealed class TransformEntitiesCommand(SceneGraph scene, IReadOnlyList<Guid> ids, Matrix3x2 delta) : IUndoableCommand
{
    public string Description => $"Transform {ids.Count} item(s)";

    public void Execute()
    {
        foreach (var id in ids) scene.ApplyTransform(id, delta);
    }

    public void Undo()
    {
        if (Matrix3x2.Invert(delta, out var inv))
        {
            foreach (var id in ids) scene.ApplyTransform(id, inv);
        }
    }
}

public sealed class UpdatePaperCommand(SceneGraph scene, PaperConfig nextPaper) : IUndoableCommand
{
    private readonly PaperConfig _prevPaper = scene.Paper;
    public string Description => "Change Paper Setup";

    public void Execute() => scene.SetPaper(nextPaper);
    public void Undo() => scene.SetPaper(_prevPaper);
}

/// <summary>
/// Atomically replaces a set of entities with new entities (used by Precision Segment Eraser and Hold-to-Shape).
/// </summary>
public sealed class ReplaceEntitiesCommand : IUndoableCommand
{
    private readonly SceneGraph _scene;
    private readonly List<EntityBase> _removedSnapshots;
    private readonly List<EntityBase> _addedSnapshots;

    public string Description { get; }

    public ReplaceEntitiesCommand(
        SceneGraph scene,
        IEnumerable<EntityBase> toRemove,
        IEnumerable<EntityBase> toAdd,
        string description = "Replace Entities")
    {
        _scene = scene;
        _removedSnapshots = toRemove.Select(e => e.DeepClone()).ToList();
        _addedSnapshots = toAdd.Select(e => e.DeepClone()).ToList();
        Description = description;
    }

    public void Execute()
    {
        foreach (var old in _removedSnapshots) _scene.RemoveEntity(old.Id, out _);
        foreach (var added in _addedSnapshots) _scene.AddEntity(added.DeepClone());
    }

    public void Undo()
    {
        foreach (var added in _addedSnapshots) _scene.RemoveEntity(added.Id, out _);
        foreach (var old in _removedSnapshots) _scene.AddEntity(old.DeepClone());
    }
}
