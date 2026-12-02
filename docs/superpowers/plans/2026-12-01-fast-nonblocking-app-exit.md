# Fast Non-Blocking App Exit, Note Tab Strip & Split Tab View Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Eliminate UI freezes/deadlocks when closing StitchInk v2, and add a convenient top Note Tab Strip + side-by-side Split Tab View so users can switch between notes or view/write on two notes simultaneously without going back to Browse.

**Architecture:** First, decouple shutdown persistence from the WPF `Dispatcher` using a bounded-timeout `ShutdownSaveCoordinator`, `DirtyPageTracker`, and thread-safe `PdfBackgroundService.Dispose()`, hiding the window immediately on Close. Second, introduce a testable `NoteTabManager` and a 36px Fluent Note Tab Strip above the toolbar paired with an optional `SecondaryInkHost` split pane (with a draggable `GridSplitter` and active-pane focus indicator) so both panes share the toolbar tools and save cleanly on switch or exit.

**Tech Stack:** C# .NET 8 WPF (`MainWindow.xaml`, `MainWindow.xaml.cs`, `InkCanvasHost.cs`, `PdfBackgroundService.cs`), `InkFlow.Storage` (`DocumentBundleStore`, `SqliteCatalogDb`), xUnit.

**Spec:** User requests:
1. *"app thường bị lag sau khi tôi click exit hoặc đóng ứng dụng, app not responding và không thoát được (chỉ ở desktop không làm gì được) trong 1 khoảng thời gian dài"*
2. *"thêm vào plan, làm dàn tab, split tab ở 1 vị trí tiện lợi để người dùng có thể dễ dàng chuyển đổi từ note 1 -> note 2 mà không cần vào browse"*

## Global Constraints

- Active codebase is StitchInk v2 under `v2/` (`v2/rust/ink_engine` + `v2/StitchInkV2.sln`).
- C# builds MUST pass `Release` / `x64` with `-p:TreatWarningsAsErrors=true` (zero warnings).
- All unit test suites (`StitchInk.V2.Tests`, `InkFlow.Core.Tests`, `InkFlow.Storage.Tests`) MUST pass.
- No unsaved data loss on tab switch, split close, or app exit: modified pages MUST be flushed to `.inknote` and `catalog.db` (within a bounded watchdog timeout on exit so a stalled filesystem never hangs the process).
- If `v2/artifacts/StitchInkV2` exists and `StitchInkV2.exe` is not running, refresh the published executable (`dotnet publish` self-contained `win-x64`).

## Review Focus

- **Closing while `_autoSaveTimer` / `SaveCurrentNoteAsync` is mid-flight:** Shutdown MUST never call `.GetAwaiter().GetResult()` on the UI thread; it hides the window immediately and awaits completion off the `Dispatcher` with a bounded timeout.
- **Closing or switching tabs on a large multi-page/PDF note:** Only dirty pages (`DirtyPageTracker`) should be exported and compressed, avoiding O(N_pages) UI-thread stalls.
- **Closing while `PdfBackgroundService` or `AutoUpdateService` is active:** Cancelling CTS and disposing services must be thread-safe and idempotent without `ObjectDisposedException` or `_gate` races.
- **Split View dual `InkCanvasHost` tool & state isolation:** Clicking/writing in either the Left or Right pane must route tools (Pen, Eraser, Shape, Select, Laser, Ruler) and Undo/Redo/Save cleanly without corrupting the other note's pages or `DocumentBundleStore`, and closing a tab that is open in Split View must update/close the split pane gracefully.
- **Re-entrant close & open popups (`UpdatePopup` with `StaysOpen="True"`, `PenPopup`, `SettingsPopup`):** All popups close on shutdown without re-queuing `FocusCanvasDelayed()`, and double-clicking Close (`X`) runs shutdown once.

---

## File Structure

- **Create:** `v2/src/StitchInk.V2.App/Services/ShutdownSaveCoordinator.cs` — `DirtyPageTracker` and `ShutdownSaveCoordinator.ExecuteWithTimeoutAsync` (bounded watchdog async persistence).
- **Create:** `v2/src/StitchInk.V2.App/Services/NoteTabManager.cs` — Pure, unit-tested open-tab & split-pane state manager (`OpenTabInfo`, `SplitPaneTarget`, open/activate/close/rename/split transitions).
- **Modify:** `v2/src/StitchInk.V2.App/Services/PdfBackgroundService.cs` — Thread-safe, idempotent `Dispose()` under `_gate` with `_disposed` guards.
- **Modify:** `v2/src/StitchInk.V2.App/MainWindow.xaml` — Add compact 36px `NoteTabBarBorder` (scrollable tab pills + `+` New/Open Note button + `Split` toggle button) above `NormalTopToolbarBorder`, and add `SecondaryInkColumn` + `SplitCanvasSplitter` + `SecondaryPaneContainer` (`SecondaryInkHost` + compact pane header) beside `InkHost`.
- **Modify:** `v2/src/StitchInk.V2.App/MainWindow.xaml.cs` — Wire non-blocking `OnWindowClosing`, `DirtyPageTracker`, `NoteTabManager` tab switching (`Ctrl+Tab` / `Ctrl+W` / click), and Split Tab dual-pane editing, PDF loading, and persistence.
- **Test:** `v2/tests/StitchInk.V2.Tests/ShutdownCoordinatorTests.cs` — Unit tests for `DirtyPageTracker`, `ShutdownSaveCoordinator`, and `PdfBackgroundService.Dispose()`.
- **Test:** `v2/tests/StitchInk.V2.Tests/NoteTabManagerTests.cs` — Unit tests for `NoteTabManager` (tab deduplication, switching, closing active tab, split-pane activation, deleting/renaming open tab).

---

### Task 1: `ShutdownSaveCoordinator` & `DirtyPageTracker` + Thread-Safe `PdfBackgroundService.Dispose()`

**Files:**
- Create: `v2/src/StitchInk.V2.App/Services/ShutdownSaveCoordinator.cs`
- Modify: `v2/src/StitchInk.V2.App/Services/PdfBackgroundService.cs:17-155,234-263`
- Test: `v2/tests/StitchInk.V2.Tests/ShutdownCoordinatorTests.cs`

**Interfaces:**
- Produces:
  - `public sealed class DirtyPageTracker` (`MarkDirty(int pageIndex)`, `MarkAllDirty(int pageCount)`, `Clear()`, `IReadOnlyList<int> SnapshotDirtyPages(int totalPages)`)
  - `public static class ShutdownSaveCoordinator` (`Task<bool> ExecuteWithTimeoutAsync(Func<CancellationToken, Task> work, TimeSpan timeout)`)
  - Thread-safe, idempotent `PdfBackgroundService.Dispose()`.

- [ ] **Step 1: Write failing unit tests in `v2/tests/StitchInk.V2.Tests/ShutdownCoordinatorTests.cs`**

Test `DirtyPageTracker_TracksSpecificPages_AndSupportsMarkAllAndClear`, `ExecuteWithTimeoutAsync_CompletesFastWork_AndReturnsFalseOnHungTaskWithoutBlocking`, `ExecuteWithTimeoutAsync_NeverDeadlocks_WhenAsyncIoCompletesOnThreadPool`, and `PdfBackgroundService_Dispose_IsIdempotent_AndSafeWithConcurrentClearCache`.

- [ ] **Step 2: Run test to verify RED**

Run: `dotnet test v2\tests\StitchInk.V2.Tests\StitchInk.V2.Tests.csproj -c Release -p:Platform=x64`
Expected: FAIL (`ShutdownSaveCoordinator` / `DirtyPageTracker` not defined).

- [ ] **Step 3: Implement `ShutdownSaveCoordinator.cs` and harden `PdfBackgroundService.Dispose()`**

- `DirtyPageTracker` tracks modified page indices (thread-safe or UI-confined) and snapshots sorted valid indices `< totalPages`.
- `ExecuteWithTimeoutAsync` awaits `Task.WhenAny(work(cts.Token), Task.Delay(timeout))` and cancels `cts` cleanly if timed out, returning `bool` without throwing.
- `PdfBackgroundService.Dispose()` sets `Volatile.Write(ref _disposed, true)` and clears `_docs`, `_bgraCache`, `_lruOrder` safely without disposing `_gate` unsafely while background tasks may still release it.

- [ ] **Step 4: Run build & tests (`TreatWarningsAsErrors=true`) to verify GREEN**

Run: `dotnet build v2\StitchInkV2.sln -c Release -p:Platform=x64 -p:TreatWarningsAsErrors=true; dotnet test v2\tests\StitchInk.V2.Tests\StitchInk.V2.Tests.csproj -c Release -p:Platform=x64 --no-build`
Expected: PASS (0 warnings, 0 errors).

- [ ] **Step 5: Commit**

```powershell
git add v2/src/StitchInk.V2.App/Services/ShutdownSaveCoordinator.cs v2/src/StitchInk.V2.App/Services/PdfBackgroundService.cs v2/tests/StitchInk.V2.Tests/ShutdownCoordinatorTests.cs
git commit -m "perf(v2): add bounded shutdown save coordinator and thread-safe PDF service disposal"
```

---

### Task 2: Non-Blocking `OnWindowClosing` & Dirty-Page-Only Flush in `MainWindow.xaml.cs`

**Files:**
- Modify: `v2/src/StitchInk.V2.App/MainWindow.xaml.cs`

**Interfaces:**
- Consumes: `DirtyPageTracker`, `ShutdownSaveCoordinator.ExecuteWithTimeoutAsync` (Task 1).
- Produces: Non-blocking `OnWindowClosing` with immediate `Hide()`, dirty-page-only `FlushDirtyPagesFromEngine()`, off-UI-thread `Task.Run` save (3.5s bounded timeout), `UpdatePopup.IsOpen = false`, and `_isClosing` guards on timers/callbacks.

- [ ] **Step 1: Wire `_dirtyPages`, `_isClosing`, `_closeSaveCompleted`, and `_activeSaveTask` in `MainWindow.xaml.cs`**

- Replace `FlushAllPagesFromEngine()` in `SaveCurrentNoteAsync()` with `FlushDirtyPagesFromEngine()` (exporting only `_dirtyPages.SnapshotDirtyPages(_pages.Count)` and saving only those pages in `DocumentBundleStore` when `dirtyIndices.Count > 0`), clearing `_dirtyPages` after save.
- Mark `_dirtyPages.MarkDirty(pageIdx)` in `OnEngineSceneChanged`, `OnClearPageClick`, `OnSelectPaperPresetTile`, `OnSelectPaperBackgroundColor`, `OnHideBorderLinesChanged`, and `MarkAllDirty(_pages.Count)` in `SetPageOrientation`, `OnImportPdfClick`, `CreateNewNoteAsync`, `OnAutoAppendPageRequested`.
- Add `if (_isClosing) return;` guards in `OnWindowActivated`, `OnPopupClosed`, `FocusCanvasDelayed`, `OnEngineSceneChanged`, `OnEngineActivePageChanged`, `OnEngineZoomChanged`, `OnAutoAppendPageRequested`.
- Rewrite `OnWindowClosing`:
  - Eliminate `.GetAwaiter().GetResult()` completely!
  - Immediately unhook `ComponentDispatcher.ThreadFilterMessage` & `_mainHwndSource`, stop timers, cancel `_pdfLoadCts` & `_updateCts`, close all popups including `UpdatePopup.IsOpen = false`.
  - If nothing is dirty and no save is in flight: `Hide();`, dispose `_autoUpdater`, `_pdfService`, `_catalogDb`, set `_closeSaveCompleted = true;`, return immediately.
  - If dirty or a save is in flight: `e.Cancel = true; Hide();`, snapshot dirty pages synchronously, then run `FinishShutdownAsync(...)` using `ShutdownSaveCoordinator.ExecuteWithTimeoutAsync(..., TimeSpan.FromMilliseconds(3500))` on `Task.Run(...).ConfigureAwait(false)`, dispose services, set `_closeSaveCompleted = true;`, and call `Close()`.

- [ ] **Step 2: Build & run all unit tests**

Run: `dotnet build v2\StitchInkV2.sln -c Release -p:Platform=x64 -p:TreatWarningsAsErrors=true; dotnet test v2\tests\StitchInk.V2.Tests\StitchInk.V2.Tests.csproj -c Release -p:Platform=x64 --no-build`
Expected: PASS (0 warnings, 0 errors).

- [ ] **Step 3: Commit**

```powershell
git add v2/src/StitchInk.V2.App/MainWindow.xaml.cs
git commit -m "fix(v2): make window closing non-blocking and flush only dirty pages"
```

---

### Task 3: Note Tab Manager & Top Tab Strip UI (`MainWindow.xaml` + `MainWindow.xaml.cs`)

**Files:**
- Create: `v2/src/StitchInk.V2.App/Services/NoteTabManager.cs`
- Modify: `v2/src/StitchInk.V2.App/MainWindow.xaml`
- Modify: `v2/src/StitchInk.V2.App/MainWindow.xaml.cs`
- Test: `v2/tests/StitchInk.V2.Tests/NoteTabManagerTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record NoteTabItem(Guid NoteId, string Title, bool IsDirty);`
  - `public sealed class NoteTabManager` with `Tabs`, `ActiveNoteId`, `SecondaryNoteId`, `IsSplitEnabled`, `ActivePane` (`Primary` | `Secondary`), `OpenOrActivate(Guid noteId, string title)`, `CloseTab(Guid noteId)`, `RenameTab(Guid noteId, string title)`, `SetDirty(Guid noteId, bool isDirty)`, `EnableSplit(Guid? secondaryNoteId)`, `DisableSplit()`, `SetActivePane(SplitPaneTarget pane)`, `CycleNextTab()`.

- [ ] **Step 1: Write failing unit tests in `v2/tests/StitchInk.V2.Tests/NoteTabManagerTests.cs`**

Test:
1. `OpenOrActivate_DeduplicatesExistingNote_AndActivatesIt`
2. `CloseTab_SwitchesToAdjacentTab_AndUpdatesSplitPaneIfClosed`
3. `RenameAndDirty_UpdatesTabMetadata_AndCycleNextTabWrapsAround`
4. `EnableSplit_PicksOtherOpenTabByDefault_AndDisableSplitRestoresPrimaryFocus`

- [ ] **Step 2: Run test to verify RED**

Run: `dotnet test v2\tests\StitchInk.V2.Tests\StitchInk.V2.Tests.csproj -c Release -p:Platform=x64`
Expected: FAIL (`NoteTabManager` not defined).

- [ ] **Step 3: Implement `NoteTabManager.cs` and add the 36px `NoteTabBarBorder` in `MainWindow.xaml` + wiring in `MainWindow.xaml.cs`**

- Add Row 0 (`Height="36"`) in `EditorViewGrid` for `NoteTabBarBorder` (`#F8FAFC` background, `#E2E8F0` bottom hairline):
  - Left/Center: Horizontal `ScrollViewer` with `NoteTabsPanel` rendering clean rounded-top/pill tab buttons (`Title`, unsaved dot `•`, and `×` close button when `Tabs.Count > 1`), plus a `+` button (`BtnNewTab`, creating a new note tab or opening a quick-pick menu of recent notes!).
  - Right: `BtnSplitTab` toggle button (icon + `"Split"` label) right on the tab bar for 1-click Split View!
- Populate tabs automatically from recent notes on startup (up to 4 most recent or active note + quick-add `+` menu showing recent notes from `_catalogDb.ListNotes()` + "Tạo ghi chú mới"), and update tabs whenever `OpenNoteByIdAsync`, `CreateNewNoteAsync`, `RenameNoteByIdAsync`, `DeleteNoteById`, or `OnTitleLostFocus` runs.
- Support `Ctrl+Tab` (next tab) and `Ctrl+W` (close current tab if `Tabs.Count > 1`).

- [ ] **Step 4: Build & run tests**

Run: `dotnet build v2\StitchInkV2.sln -c Release -p:Platform=x64 -p:TreatWarningsAsErrors=true; dotnet test v2\tests\StitchInk.V2.Tests\StitchInk.V2.Tests.csproj -c Release -p:Platform=x64 --no-build`
Expected: PASS (0 warnings, 0 errors).

- [ ] **Step 5: Commit**

```powershell
git add v2/src/StitchInk.V2.App/Services/NoteTabManager.cs v2/src/StitchInk.V2.App/MainWindow.xaml v2/src/StitchInk.V2.App/MainWindow.xaml.cs v2/tests/StitchInk.V2.Tests/NoteTabManagerTests.cs
git commit -m "feat(v2): add top Note Tab Strip for instant switching between notes"
```

---

### Task 4: Side-by-Side Split Tab View (`SecondaryInkHost` + `GridSplitter` + Dual-Pane Sync)

**Files:**
- Modify: `v2/src/StitchInk.V2.App/MainWindow.xaml`
- Modify: `v2/src/StitchInk.V2.App/MainWindow.xaml.cs`

**Interfaces:**
- Consumes: `NoteTabManager` (Task 3), `DirtyPageTracker` & `ShutdownSaveCoordinator` (Task 1–2).
- Produces: Side-by-side Split View hosting `InkHost` (Primary/Left) and `SecondaryInkHost` (Secondary/Right) separated by a draggable `GridSplitter`, with an active-pane indicator (`#0B5CAD` top accent line), independent note state & PDF background loading for the secondary pane, shared toolbar tools, and full persistence of both panes on save, tab switch, split close, and app exit.

- [ ] **Step 1: Update `MainWindow.xaml` canvas row to support Split View**

- Inside the canvas `Grid` (`Grid.Column="1"` beside `PagesSidebarBorder`), define 3 columns:
  - `PrimaryCanvasColumn` (`Width="*"`, `MinWidth="260"`) containing `PrimaryPaneBorder` (`InkHost` + subtle 2px top focus bar).
  - `SplitGridSplitterColumn` (`Width="Auto"`) containing `SplitCanvasSplitter` (`GridSplitter`, `Width="5"`, `Visibility="Collapsed"`).
  - `SecondaryCanvasColumn` (`Width="0"`, `MinWidth="0"`) containing `SecondaryPaneBorder` (`Visibility="Collapsed"`):
    - Compact 34px header bar (`#FFFFFF` / `#E2E8F0` border) with:
      - Secondary note selector `ComboBox` (lists open tabs + catalog notes so user can pick Note 2 directly in the right pane!).
      - Page counter `(1/N)` + `Save` status + `×` Close Split button (`BtnCloseSplit`).
    - `controls:InkCanvasHost x:Name="SecondaryInkHost"` below the header.

- [ ] **Step 2: Wire dual-pane state, tool sync, focus routing & persistence in `MainWindow.xaml.cs`**

- Encapsulate secondary pane state (`_secondaryStore`, `_secondaryManifest`, `_secondaryPages`, `_secondaryCurrentPageIndex`, `_secondaryHasUnsavedChanges`, `_secondaryDirtyPages`, `_secondaryUploadedPdfPages`, `_secondaryPdfLoadCts`).
- When `BtnSplitTab` is clicked:
  - Toggle Split View ON/OFF.
  - When turning ON: pick another open tab (or another note from `_catalogDb.ListNotes()`, or create a fresh note `"Ghi chú 2"` if only 1 note exists), load it into `SecondaryInkHost`, apply current pen/tool/interaction settings to `SecondaryInkHost`, and expand `SecondaryCanvasColumn` (`Width="*"`, `MinWidth="260"`).
  - When turning OFF: flush & save secondary pane if dirty, collapse `SecondaryCanvasColumn` (`Width="0"`), and focus `InkHost`.
- Apply active pen, tool mode, ruler, and interaction settings to **both** `InkHost` and `SecondaryInkHost` in `ApplyToolsToEngine()` / `ApplyAppSettings()` so writing in either pane uses the selected pen/eraser/shape immediately.
- On `OnWindowClosing`: flush & save both Primary and Secondary panes (if dirty) inside the same non-blocking background `FinishShutdownAsync` task!

- [ ] **Step 3: Full verification build, all unit tests, publish refresh & push to GitHub**

Run:
1. `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"; $env:RUSTFLAGS = "-D warnings"; cargo test --manifest-path v2\rust\ink_engine\Cargo.toml`
2. `dotnet build v2\StitchInkV2.sln -c Release -p:Platform=x64 -p:TreatWarningsAsErrors=true`
3. `dotnet test v2\tests\StitchInk.V2.Tests\StitchInk.V2.Tests.csproj -c Release -p:Platform=x64 --no-build`
4. `dotnet test tests\InkFlow.Core.Tests\InkFlow.Core.Tests.csproj -c Release`
5. `dotnet test tests\InkFlow.Storage.Tests\InkFlow.Storage.Tests.csproj -c Release`
6. Refresh `v2\artifacts\StitchInkV2\StitchInkV2.exe` via `dotnet publish` (when not running).
7. Commit and push to `origin main`.
