using StitchInk.V2.App.Services;
using Xunit;

namespace StitchInk.V2.Tests;

public sealed class NoteTabManagerTests
{
    [Fact]
    public void OpenOrActivate_DeduplicatesExistingNote_AndActivatesIt()
    {
        var manager = new NoteTabManager();
        var note1 = Guid.NewGuid();
        var note2 = Guid.NewGuid();

        manager.OpenOrActivate(note1, "Note 1");
        manager.OpenOrActivate(note2, "Note 2");
        Assert.Equal(2, manager.Tabs.Count);
        Assert.Equal(note2, manager.ActiveNoteId);

        manager.OpenOrActivate(note1, "Note 1 (Updated)");

        Assert.Equal(2, manager.Tabs.Count);
        Assert.Equal(note1, manager.ActiveNoteId);
        Assert.Equal("Note 1 (Updated)", manager.Tabs[0].Title);
    }

    [Fact]
    public void CloseTab_SwitchesToAdjacentTab_AndUpdatesSplitPaneIfClosed()
    {
        var manager = new NoteTabManager();
        var note1 = Guid.NewGuid();
        var note2 = Guid.NewGuid();
        var note3 = Guid.NewGuid();

        manager.OpenOrActivate(note1, "Note 1");
        manager.OpenOrActivate(note2, "Note 2");
        manager.OpenOrActivate(note3, "Note 3");
        manager.EnableSplit(note2);
        manager.OpenOrActivate(note3, "Note 3");

        // Closing the active tab (note3) switches ActiveNoteId to an adjacent tab.
        Guid? nextActive = manager.CloseTab(note3);
        Assert.NotNull(nextActive);
        Assert.Equal(nextActive, manager.ActiveNoteId);
        Assert.Equal(2, manager.Tabs.Count);

        // Closing the secondary split tab updates SecondaryNoteId to another open tab.
        manager.OpenOrActivate(note1, "Note 1");
        manager.EnableSplit(note2);
        Assert.True(manager.IsSplitEnabled);
        Assert.Equal(note2, manager.SecondaryNoteId);

        manager.CloseTab(note2);
        Assert.Single(manager.Tabs);
        Assert.Equal(note1, manager.ActiveNoteId);
        Assert.False(manager.IsSplitEnabled);
        Assert.Null(manager.SecondaryNoteId);

        // Closing the last remaining tab leaves no active tab and returns null.
        Guid? afterLast = manager.CloseTab(note1);
        Assert.Null(afterLast);
        Assert.Empty(manager.Tabs);
        Assert.Null(manager.ActiveNoteId);
    }

    [Fact]
    public void RenameAndDirty_UpdatesTabMetadata_AndCycleNextTabWrapsAround()
    {
        var manager = new NoteTabManager();
        var note1 = Guid.NewGuid();
        var note2 = Guid.NewGuid();
        var note3 = Guid.NewGuid();

        manager.OpenOrActivate(note1, "First");
        manager.OpenOrActivate(note2, "Second");
        manager.OpenOrActivate(note3, "Third");
        manager.OpenOrActivate(note1, "First");

        manager.RenameTab(note2, "Second Renamed");
        manager.SetDirty(note2, true);

        Assert.Equal("Second Renamed", manager.Tabs[1].Title);
        Assert.True(manager.Tabs[1].IsDirty);

        manager.SetDirty(note2, false);
        Assert.False(manager.Tabs[1].IsDirty);

        Assert.Equal(note2, manager.CycleNextTab());
        Assert.Equal(note3, manager.CycleNextTab());
        Assert.Equal(note1, manager.CycleNextTab());
        Assert.Equal(note1, manager.ActiveNoteId);
    }

    [Fact]
    public void EnableSplit_PicksOtherOpenTabByDefault_AndDisableSplitRestoresPrimaryFocus()
    {
        var manager = new NoteTabManager();
        var note1 = Guid.NewGuid();
        var note2 = Guid.NewGuid();

        manager.OpenOrActivate(note1, "Note 1");
        Assert.Null(manager.EnableSplit());
        Assert.False(manager.IsSplitEnabled);

        manager.OpenOrActivate(note2, "Note 2");
        manager.OpenOrActivate(note1, "Note 1");

        Guid? secondary = manager.EnableSplit();
        Assert.Equal(note2, secondary);
        Assert.True(manager.IsSplitEnabled);
        Assert.Equal(note2, manager.SecondaryNoteId);

        manager.SetActivePane(SplitPaneTarget.Secondary);
        Assert.Equal(SplitPaneTarget.Secondary, manager.ActivePane);

        manager.DisableSplit();
        Assert.False(manager.IsSplitEnabled);
        Assert.Null(manager.SecondaryNoteId);
        Assert.Equal(SplitPaneTarget.Primary, manager.ActivePane);
    }
}
