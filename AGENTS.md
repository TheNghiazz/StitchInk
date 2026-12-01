# StitchInk v2 — Workspace Rules

## 1. Active Codebase & Verification
- The active application is **StitchInk v2** under `v2/` (`v2/rust/ink_engine` + `v2/StitchInkV2.sln`).
- Before finishing any code change:
  - If `v2/rust/ink_engine` was modified, run Rust tests and release build with `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"` and `$env:RUSTFLAGS = "-D warnings"`.
  - Build `v2/StitchInkV2.sln` (`Release`, `x64`, `TreatWarningsAsErrors=true`) and run the relevant unit tests (`StitchInk.V2.Tests`, plus `InkFlow.Core.Tests` / `InkFlow.Storage.Tests` when touching `src/InkFlow.*`).
  - If `v2/artifacts/StitchInkV2` exists and `StitchInkV2.exe` is not running, refresh the published executable (`dotnet publish` self-contained `win-x64`) so the local binary stays in sync.

## 2. Auto-Push to GitHub on Completion
- After every completed and verified task, automatically:
  1. Check `git status` and stage only the files relevant to the completed task (never commit secrets or build artifacts).
  2. Create a clear conventional commit (e.g., `fix(v2): ...`, `feat(v2): ...`).
  3. Push to `origin main` (or the current tracked branch) and report the commit hash in the final response.
