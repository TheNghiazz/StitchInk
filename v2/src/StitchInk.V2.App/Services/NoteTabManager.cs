namespace StitchInk.V2.App.Services;

public enum SplitPaneTarget
{
    Primary = 0,
    Secondary = 1
}

public sealed record NoteTabItem(Guid NoteId, string Title, bool IsDirty);

/// <summary>
/// Manages open note tabs, active/secondary split pane targets, dirty indicators, and cycling.
/// </summary>
public sealed class NoteTabManager
{
    private readonly List<NoteTabItem> _tabs = [];

    public IReadOnlyList<NoteTabItem> Tabs => _tabs;

    public Guid? ActiveNoteId { get; private set; }

    public Guid? SecondaryNoteId { get; private set; }

    public bool IsSplitEnabled { get; private set; }

    public SplitPaneTarget ActivePane { get; private set; } = SplitPaneTarget.Primary;

    public void OpenOrActivate(Guid noteId, string title)
    {
        if (noteId == Guid.Empty) return;

        string normalized = NormalizeTitle(title);
        int idx = FindIndex(noteId);
        if (idx >= 0)
        {
            if (!string.Equals(_tabs[idx].Title, normalized, StringComparison.Ordinal))
            {
                _tabs[idx] = _tabs[idx] with { Title = normalized };
            }
        }
        else
        {
            _tabs.Add(new NoteTabItem(noteId, normalized, IsDirty: false));
        }

        ActiveNoteId = noteId;
    }

    public void EnsureBackgroundTab(Guid noteId, string title)
    {
        if (noteId == Guid.Empty) return;

        string normalized = NormalizeTitle(title);
        int idx = FindIndex(noteId);
        if (idx >= 0)
        {
            if (!string.Equals(_tabs[idx].Title, normalized, StringComparison.Ordinal))
            {
                _tabs[idx] = _tabs[idx] with { Title = normalized };
            }
            return;
        }

        _tabs.Add(new NoteTabItem(noteId, normalized, IsDirty: false));
        ActiveNoteId ??= noteId;
    }

    public Guid? CloseTab(Guid noteId)
    {
        int idx = FindIndex(noteId);
        if (idx < 0) return ActiveNoteId;

        _tabs.RemoveAt(idx);
        if (_tabs.Count == 0)
        {
            ActiveNoteId = null;
            DisableSplit();
            return null;
        }

        if (ActiveNoteId == noteId)
        {
            int nextIdx = Math.Clamp(idx, 0, _tabs.Count - 1);
            ActiveNoteId = _tabs[nextIdx].NoteId;
        }

        if (IsSplitEnabled && (SecondaryNoteId == noteId || SecondaryNoteId == ActiveNoteId || SecondaryNoteId is null))
        {
            NoteTabItem? other = _tabs.FirstOrDefault(t => t.NoteId != ActiveNoteId);
            if (other is not null)
            {
                SecondaryNoteId = other.NoteId;
            }
            else
            {
                DisableSplit();
            }
        }

        return ActiveNoteId;
    }

    public void RenameTab(Guid noteId, string title)
    {
        int idx = FindIndex(noteId);
        if (idx < 0) return;

        string normalized = NormalizeTitle(title);
        if (!string.Equals(_tabs[idx].Title, normalized, StringComparison.Ordinal))
        {
            _tabs[idx] = _tabs[idx] with { Title = normalized };
        }
    }

    public void SetDirty(Guid noteId, bool isDirty)
    {
        int idx = FindIndex(noteId);
        if (idx < 0) return;

        if (_tabs[idx].IsDirty != isDirty)
        {
            _tabs[idx] = _tabs[idx] with { IsDirty = isDirty };
        }
    }

    public Guid? EnableSplit(Guid? secondaryNoteId = null)
    {
        if (secondaryNoteId is { } explicitId && explicitId != Guid.Empty && explicitId != ActiveNoteId)
        {
            SecondaryNoteId = explicitId;
            IsSplitEnabled = true;
            return SecondaryNoteId;
        }

        NoteTabItem? other = _tabs.FirstOrDefault(t => t.NoteId != ActiveNoteId);
        if (other is not null)
        {
            SecondaryNoteId = other.NoteId;
            IsSplitEnabled = true;
            return SecondaryNoteId;
        }

        DisableSplit();
        return null;
    }

    public void DisableSplit()
    {
        IsSplitEnabled = false;
        SecondaryNoteId = null;
        ActivePane = SplitPaneTarget.Primary;
    }

    public void SetActivePane(SplitPaneTarget pane)
    {
        ActivePane = IsSplitEnabled ? pane : SplitPaneTarget.Primary;
    }

    public Guid? CycleNextTab()
    {
        if (_tabs.Count == 0) return null;

        int currentIndex = ActiveNoteId is { } activeId ? FindIndex(activeId) : -1;
        int nextIndex = (currentIndex + 1) % _tabs.Count;
        ActiveNoteId = _tabs[nextIndex].NoteId;
        return ActiveNoteId;
    }

    private int FindIndex(Guid noteId)
    {
        for (int i = 0; i < _tabs.Count; i++)
        {
            if (_tabs[i].NoteId == noteId)
                return i;
        }
        return -1;
    }

    private static string NormalizeTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? "Ghi chú mới" : title.Trim();
}
