# AGENTS.md

Guidance for AI coding agents (and humans in a hurry) contributing to OpenUtau.
Read this before you change anything; it is the distilled version of what this
repository already does, its build and test commands, and the review feedback
contributors keep getting. Nothing here overrides the maintainers — when this
file and a review comment disagree, the review comment wins.

## What this repository is

OpenUtau is a free, open-source vocal synth editor for the UTAU community:
an Avalonia desktop UI on top of a large audio/render/core library, plus a
plugin ecosystem (phonemizers, resamplers, exporters, themes).

| Path | Contents | Rules of thumb |
| --- | --- | --- |
| `OpenUtau.Core/` | Models, document and render pipeline, formats (USTx, VSQX, SVP, MusicXML, MIDI), phonemizers, resamplers, package manager | **No Avalonia reference.** Core must stay UI-free and headless-testable. |
| `OpenUtau.Core/Execution/` | `WorkLanes`, `ThreadGuard`, work units | The threading model; see below before touching anything async. |
| `OpenUtau.Core/WorkGraph/` | Immutable project snapshots and the memoized graph engine | Read from the graph, never mutate a published document. |
| `OpenUtau/` | Avalonia app: views, view models, controls, theme, string tables | `Nullable` and `TreatWarningsAsErrors` are on; a new warning fails the build. |
| `OpenUtau.Plugin.Builtin/` | Built-in phonemizers, resamplers, exporters | Loaded by the app; keep the public surface stable. |
| `OpenUtau.Test/` | xunit tests for Core and app logic | Fast, no network, no UI. |
| `OpenUtau.UiTest/` | Headless Avalonia tests driving the real app | Separate process on purpose, see below. |
| `OpenUtau/Strings/` | 20+ `Strings.<culture>.axaml` translation files | Every user-visible string lives here. |
| `cpp/`, `OpenUtau.nsi`, `appcast.py`, `runtimes/` | Native helpers, installer, update feed, native binaries | Rarely touched; ask first. |
| `OpenUtau.Core/Api/README.md`, `OpenUtau.Core/Editing/README.md` | Plugin API documents | Update them when you change a plugin-facing API. |

## Environment and commands

- SDK: **.NET 10** (`net10.0`, `LangVersion 12`). CI also installs 6.0/8.0 for
  tooling. Do not bump `TargetFramework` to make something build.
- Line endings are enforced by `.gitattributes`: `*.cs`, `*.axaml`, `*.xaml`,
  `*.csproj`, `*.sln` are **CRLF** in the working tree. git normalizes to LF in
  the repository, so let it do that instead of rewriting whole files.
- `.editorconfig` is authoritative: 4 spaces, braces on the same line
  (`if (x) {`), `var` everywhere, UTF-8 with BOM for `.cs`, final newline,
  100 column guideline.

```bash
# Restore/build the app. A runtime identifier is required: native audio and ONNX
# packages are resolved per platform.
dotnet restore OpenUtau -r linux-x64
dotnet build OpenUtau/OpenUtau.csproj

# Unit tests (whole suite) — what CI runs
dotnet run --project OpenUtau.Test/OpenUtau.Test.csproj

# Headless UI tests (screenshots land in OpenUtau.UiTest/bin/**/ui-screenshots/)
dotnet run --project OpenUtau.UiTest/OpenUtau.UiTest.csproj
```

`dotnet test` does **not** work here: the projects run on xunit v3 / Microsoft
Testing Platform, which the VSTest host refuses. To run one class or namespace,
run the built assembly directly:

```bash
dotnet OpenUtau.Test/bin/Debug/net10.0/OpenUtau.Test.dll -class OpenUtau.Core.OnnxRuntimeVersionTest
dotnet OpenUtau.Test/bin/Debug/net10.0/OpenUtau.Test.dll -namespace OpenUtau.Core.Format
```

Known local results that are not your regression: the full suite currently ends
with two failing `DawIntegration` tests whose identity changes between runs
(`AutoConnectLeavesAManualDisconnectAlone`, `ABindingIsForgottenWhenThePluginReconnects`,
`ConnectAllAsksBeforeEachConnect`, ...), and each of them passes when its class
runs alone — test-ordering state, not the change under review. Some classes also
depend on global state another class sets up (the voicebank tests register
`System.Text.Encoding` code pages), so a class that fails alone may pass in the
full run. Reproduce a failure on unmodified `master` before blaming your diff,
and trust the full suite over a single class.

`OpenUtau.UiTest` must stay a separate project and process: launching the app
initializes process-wide singletons (DocManager's UI thread, phrase building)
for the rest of the process.

## Architecture you must not break

- **Threading.** Work runs on named lanes (`WorkLanes`: `Ui`, `DocWorker`,
  `CpuRender`, `Inference`, `Io`, `Save`). Phonemization and phrase building
  belong on `DocWorker`, CPU synthesis on `CpuRender`, files on `Io`; ML
  inference is a serialized gate. `ThreadGuard` asserts lane affinity in debug
  builds and compiles out in release, so a violation the tests catch is still a
  real bug for users — move the work to the right lane instead of relaxing the
  assert.
- **Document model.** The project is edited through commands and read through
  immutable snapshots (`ProjectDoc`, `WorkGraphEngine`). Do not mutate a
  published document, and do not cache a snapshot across an edit.
- **Undo.** User actions that change the project go through
  `DocManager.Inst.ExecuteCmd(...)` with a `UCommand` (inside a `UCommandGroup`
  when several steps must undo together). A UI feature that mutates `UProject`
  without an undoable command is a bug.
- **Notifications.** State changes are published as `UNotification`s through
  `DocManager`; subscribers **must** unsubscribe in `Dispose`. `PartControl`s,
  tracks and views are created and destroyed constantly — an unpaired
  `AddSubscriber` leaks disposed controls into every publish.
- **Singletons.** Reach existing services through their instances
  (`DocManager.Inst`, `PackageManager.Inst`, `Preferences.Default`,
  `PathManager.Inst`, `ThemeManager`). Do not add new static state or a service
  locator for one feature.
- **Formats.** Importers must survive malformed files: missing tempo, missing
  time signature, zero-length parts, out-of-range ticks. A file that throws
  inside `TimeAxis.BuildSegments` is an import bug, not a user error.

## C# conventions

- Block-scoped namespaces (`namespace OpenUtau.Core { ... }`), not file-scoped.
- `Nullable` is enabled in Core, App, Plugin.Builtin and UiTest. Prefer `?`,
  `??=`, `is null`; do not paper over nullability with `!` unless the invariant
  is genuinely local and obvious.
- Serialization models keep `snake_case` public fields when they map to an
  external format (`RegistrySoftware.id`, `homepage_url`, `OudepMetadata`).
  Everything else is PascalCase; `const` fields are PascalCase.
- Collection expressions (`[]`, `[.. items]`) are used in newer code; match the
  file you are editing.
- View models use ReactiveUI source generators: `[Reactive] public partial T X { get; set; }`
  plus `ReactiveCommand.Create...`. Raise dependent properties explicitly with
  `this.RaisePropertyChanged(...)` when they are not themselves `[Reactive]`.
- Prefer existing patterns over new machinery: `is SomeType typed` over
  `((SomeType)x)` casts, an existing notification over a new event, an existing
  helper over a parallel one.
- **Comments are English**, in code, doc comments, tests and index files. This
  is the single most repeated review comment; non-English comments get flagged
  even when the code is fine.
- Comments explain **why** (the constraint, the bug, the invariant). Do not
  narrate the next line.
- Do not log from per-frame or per-progress paths at `Information`: it floods
  the log window. Use `Debug`/`Verbose`, and log failures with the exception
  (`Log.Warning(e, "...")`).
- No `TODO`/`FIXME`, commented-out code, unused `using`s, dead fields kept
  "just in case", or debug leftovers (`Console.WriteLine`, `Debug.WriteLine`)
  in a PR diff.

## UI and localization

- Every user-visible string goes through the string tables: XAML uses
  `{DynamicResource some.key}`, code uses `ThemeManager.GetString("some.key")`.
  A missing key renders as the raw key name — that is a visible bug.
- Keys are lowercase dotted and grouped by area: `packages.col.source`,
  `command.note.add`, `prefs.rendering.*`, `button.ok`. A key's prefix must
  match the section where its control lives (a `prefs.rendering.*` label does
  not belong under the lyrics helper settings). New keys go into
  `OpenUtau/Strings/Strings.axaml` (English) in the same group.
- Existing keys and their order are shared by 20+ culture files; add, do not
  reorder or renumber. Format placeholders are `{0}`, `{1}`, filled with
  `string.Format`.
- Labels are sentence case (`Show ghost notes`), matching neighbouring rows.
  Buttons reuse the shared `button.*` keys where one exists.
- Translations: add a culture entry only if you can write it correctly —
  translation PRs here are reviewed by native speakers of that language, and
  machine-translated text is not accepted. Untranslated keys fall back to
  English, which is always better than a wrong translation. Keep the XML valid
  (it is loaded as a resource dictionary).
- Compiled bindings (`x:DataType`) are the norm; a view model property used
  from XAML must be public and observable if it changes. Check layout at
  different window sizes and DPI scales when you touch XAML, and use theme
  resources instead of hard-coded colors.

## Tests

- xunit v3, one class per area, method names are full sentences describing the
  behaviour: `VersionTieKeepsTheEarlierSource`,
  `AProjectWithoutAFileOnDiskCountsAsUnsaved`.
- A test class carries a short `///` summary: what the invariant is and why it
  matters. Comments inside tests explain the scenario, not the API.
- **Assert the value that would catch the bug.** A round-trip test that only
  compares the object to itself passes while a coordinate is offset, a unit is
  wrong or a default is lost; assert the specific field (`note.position == 0`,
  seconds vs milliseconds) that the bug would corrupt.
- Unit tests must not touch the network, the user's real preferences, or the
  installed package directory. Use temp directories and clean them in `finally`.
- Parse/render/format changes deserve a write → read back → compare test, with
  a malformed-input case for importers.
- Behaviour only a real editor session can show belongs in `OpenUtau.UiTest`
  (`HeadlessUi.Run` / `HeadlessUi.Flush`, screenshots via
  `HeadlessUi.SaveScreenshot`).
- Fixing a bug: the regression test ships in the same PR. If the bug cannot be
  tested, say so in the PR description.

## Git and pull requests

- Branch from `master`, one topic per branch, unrelated cleanup out. Merging
  `master` into your branch is fine; do not rewrite history after review starts.
- Commit subjects: imperative, sentence case, no conventional-commit prefix, no
  trailing period, ~72 characters. Good:
  `Cancel in-flight phrase builds on clear, skip caching null PCM`. Bad:
  `feat(pkg): add external sources.`
- Bodies explain the problem and the approach in prose, wrapped at ~75 columns.
  Merges are squashed, so the **PR title becomes the commit subject**.
- Run `git diff --check` before pushing: trailing whitespace and conflict
  markers are flagged in review and are pure noise.
- A PR description states: what changed and why; how it was verified (commands
  and OS); which platforms/configurations are **not** verified (DirectML, CUDA,
  macOS WebGPU, Korean voicebanks, ...). "Tested on Windows, not on Linux" is a
  useful sentence; silence is not.
- UI changes need a screenshot or a UI test. Format changes need a sample round
  trip. Behaviour changes name the affected feature explicitly.
- Reference the issue it closes (`Fixes #123`) when there is one.
- Before opening: build, run both test projects, and read your own diff with
  `.github/PR_REVIEW_CHECKLIST.md` in mind — scope, callers, edge cases,
  localization, accidental files.
- Ask before adding or upgrading a dependency, changing `.github/workflows/`,
  touching the `.nsi` installer, or editing version numbers. Alpha versions are
  derived from git tags by `.github/scripts/next-version.py`; stable and beta
  versions come from a workflow dispatch input. Do not hand-edit a version.
- Anyone can open a PR; only owners and collaborators can be requested as
  reviewers. Mention someone in a comment if you need a specific person's eyes,
  and do not ping repeatedly.

### Keep the design as small as the problem

Reviewers push back hardest on architecture that is bigger than the feature.
When a change needs two new `Progress` arguments in `IRenderer` and touches 22
files, the same behaviour usually belongs to the one component that already
knows the state (in that case the render request loop and the canvas), in 10
files. Before widening an interface, look for the narrowest owner of the data
and prefer one notification or one callback over a new cross-cutting concept.
A refactor that is not required by the feature belongs in its own PR.

### Answering review

- Reply in the thread with what changed, or with the measurement that answers
  the question ("wall time and CPU time are unchanged with spinning on or off;
  not tested on CUDA"). A number beats an assurance.
- Re-review goes faster with one summary comment after pushing: what was fixed,
  what was deliberately not, and what is still open.
- Resolve a thread only after the fix is pushed; if you disagree, say why and
  leave the decision to the maintainer.
- Reviews here are written as *Major issues / Minor issues / Cleanup / Checked
  and fine*, with file and line references. Match that structure when you
  explain a design in a PR, and expect it in return.

## Working as an AI agent

These are expectations, not restrictions: AI-assisted contributions are welcome
here, and maintainers use AI assistance themselves.

- **Be transparent.** Reviews and comments produced by an AI are labelled as
  such, and a human is accountable for them. Do not post AI-written text as if
  you had personally verified it, and do not claim a test run you did not do.
- **The human must be able to explain the diff.** Prefer the change you can
  justify line by line over the clever one you cannot. If you cannot explain
  why a line is there, it should not be there.
- **Smallest diff that solves the stated problem.** Do not reformat, rename or
  "tidy" code outside the change; it buries the real diff and gets PRs
  rejected. Do not reorder string tables, generated files or license headers.
- **Never disable, skip or weaken a test, analyzer or warning** to get a green
  build. If something is genuinely broken, report it.
- **Never commit** build output, caches, screenshots, editor state, absolute
  paths, machine names, credentials or large binaries. `bin/`, `obj/` and test
  artifacts stay ignored.
- **Do not invent** commands, flags, APIs, file paths, PR numbers or test
  results. Run the command and quote what it printed; name the step you could
  not run.
- **Do not push to `master`**, force-push a branch under review, or merge a PR
  yourself; maintainers own those actions.
- **Ask instead of guessing** when a review comment is ambiguous: post the
  options you see in the thread.

## Definition of done

- [ ] Builds: `dotnet build OpenUtau/OpenUtau.csproj`, no new warnings.
- [ ] `OpenUtau.Test` passes, with a regression test that would fail without the fix.
- [ ] `OpenUtau.UiTest` passes when UI or interaction changed.
- [ ] New user-visible text is in `Strings.axaml`, with translations only where correct.
- [ ] Project mutations are undoable commands; failures surface as user-readable errors.
- [ ] Diff contains only the change: no reformatting, no dead code, no non-English comments, no whitespace noise.
- [ ] PR title and body follow the style above and state what was and was not verified.
