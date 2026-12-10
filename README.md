# transtools

WPF tray app for Windows 11 22H2+ (build 22621+) that lets you drag-select a region, OCR it, and show a small non-activating translation bubble above the selection.

## Features

- Selected-text-first translation on the main hotkey, with fallback to region selection when no text is captured.
- Region screenshot editing with pin, copy, save, long screenshot, redraw, and annotation tools.
- Long screenshot capture with a fixed selection frame, live preview, and copy/save/pin actions.
- Non-activating translation bubble with configurable colors, font, spacing, and max width.
- Built-in and custom bubble skins with embedded background images, opacity control, and portable JSON import/export; translation and paste history bubbles can use different skins.
- Automatic update checks and one-click download, verified installation, and restart through GitHub Releases, preserving settings, protected credentials, notes, and custom skins.

## Project layout

- `ScreenTranslator/`: application source
- `docs/`: user-facing docs
- `scripts/`: local build and release scripts
- `artifacts/`: generated build and publish output

## Build and run

Requires Windows 11 and .NET 8 SDK.

```powershell
dotnet restore .\ScreenTranslator\ScreenTranslator.csproj
dotnet build .\ScreenTranslator\ScreenTranslator.csproj -c Release
dotnet run --project .\ScreenTranslator\ScreenTranslator.csproj
```

With `Directory.Build.props`, SDK outputs are centralized under `artifacts/` instead of scattering under the repo root.

## Tests

```powershell
dotnet test .\ScreenTranslator.Tests\ScreenTranslator.Tests.csproj -c Release
```

## Release

Every version update must include a matching entry in [CHANGELOG.md](CHANGELOG.md), alongside the version change in `ScreenTranslator/ScreenTranslator.csproj`. Describe new features, fixes, and behavior changes for users, using the release date. The matching entry supplies the GitHub Release and in-app update notes.

Local single-file self-contained release:

```powershell
.\scripts\Publish-OneFile.ps1
```

Optional arguments:

- `-Configuration Release`
- `-Runtime win-x64`
- `-VersionSuffix v1`
- `-NoZip`

Default output:

- `artifacts\packages\transtools-win-x64-onefile-<yyyyMMdd>\transtools.exe`
- `artifacts\packages\transtools-win-x64-onefile-<yyyyMMdd>.zip`

GitHub Release publishing is tag-driven. Push a version tag and GitHub Actions will use that tag as the app version, build the app, create a setup installer, and upload the installer to the matching release:

Pushes to `main` also run tests, compile the installer, and validate upgrading an isolated installation from `v1.0.10`, preserving its settings and restarting with its custom profile. Only version tags publish a release. The installer validation script runs exclusively on disposable GitHub-hosted runners, and its report and installer logs are uploaded as Action artifacts.

```powershell
git tag v1.0.3
git push origin v1.0.3
```

## Usage

- Hotkey: `Ctrl+Alt+T`
- Drag to select. Selection is clamped to the monitor where the gesture starts.
- A translation bubble appears above the selected region.
- Screenshot hotkey: `Ctrl+Alt+S`
- While recording a GIF, the screenshot hotkey still opens selection and annotation. These actions appear in the GIF; `Esc` handles the screenshot first and leaves the recording running. Finish or cancel the screenshot to return to the recording controls.
- GIF recordings show the current key or shortcut at the bottom of the image by default. Use **Show keys** on the recording toolbar to switch this off or on. Key labels remain for about one second after release.
- Screenshot edit toolbar order: `Move`, `Rectangle`, `Arrow`, `Brush`, `Mosaic`, `Text`, `Undo`, `Clear`, `Long Screenshot`, `GIF`, `Redraw`, `Pin`, `OCR`, `Save`, `Cancel`, `Copy`
- `Ctrl+Shift+C` (or the `OCR` toolbar button) opens an editable text panel in rectangular and freeform modes. Copy selected text or all text from the panel; closing it keeps the screenshot open.
- OCR can use Windows OCR, optional PP-OCRv5 Mobile offline models, or AI recognition when configured. Download or remove offline models in Settings; AI failures and timeouts fall back to local OCR.
- `Ctrl+Z` undoes the last annotation in rectangular and freeform screenshots. While editing text, it undoes text changes.
- Drag the selection edges or handles to resize; annotations keep their screen positions and cropped portions reappear when expanded again.
- Choose `Move` and drag inside the selection, or hold `Space` while dragging with any annotation tool, to move the selection and its annotations without changing its size.

## Recent Fixes

- Enhanced pinned screenshot windows (`PinWindow`) with `Ctrl+Wheel` opacity adjustment (20%–100% with live percentage badge), one-click opacity reset, and right-click OCR / Translate / Lookup actions directly on pinned images.
- Upgraded Paste History (`Ctrl+Shift+V`) with live search filtering, per-item pin-to-top and delete (`Delete` key or button), and single/total image memory caps (16 MB / 64 MB) that evict oldest unpinned images first.
- Added collapsible text follow-up input and recent query history drawer inside Lookup Anything bubbles (`LookupBubbleWindow`).
- Linked screenshot OCR result panels in both rectangular and freeform modes to one-click Translate and Lookup actions (respecting partial text selection).
- Accelerated screenshot startup on multi-monitor setups by removing `AllowsTransparency` from full-screen screenshot overlays (restoring hardware acceleration) and switching to zero-copy native DIB/section capture that only `BitBlt`s active monitor regions.
- Fixed screenshot and freeform overlay zoom/offset on mixed-DPI multi-monitor setups by aligning overlay metrics with the active native window render DPI and updating layout on `OnDpiChanged`.
- Added OCR engine fallback when the requested Windows OCR language pack is not installed (automatically falls back to an installed Windows OCR language pack instead of failing).
- Added in-bubble quick currency switching (`CNY` / `USD` / `EUR` / `JPY`) for Lookup Anything price results using cached local exchange rates with zero extra LLM calls.
- Added pure OCR text extraction (`OCR` button / `Ctrl+Shift+C`) to both rectangular and freeform screenshot toolbars.
- Extended Paste History (`Ctrl+Shift+V`) to store and preview clipboard images alongside text entries.
- Long screenshots now align text seams to individual pixels, reject ambiguous white-space matches, and preserve fixed side navigation only once. Identical frames are not appended; manual capture stays active until Stop, and automatic bottom detection requires stable content across the full viewport. Mismatches pause for repair instead of terminating after repeated skips.
- Query and translation track the foreground text selection ahead of the hotkey. A fresh selection snapshot can immediately choose text or region capture. Mouse, keyboard, focus, and selection changes invalidate old snapshots; unreadable or expired state still uses live text capture and copy fallback. Selection text stays in memory, and background tracking never copies or queries a provider.
- Immediate routing requires a current, readable selection state. Applications without reliable accessibility still need live copy fallback; an unknown state is never assumed to mean no selection.
- Query and translation hotkeys skip clipboard copying when Windows reports an empty text selection. Accessibility probing is capped at 150 ms, and clipboard fallback polls every 10 ms without a fixed settling delay, while retaining the 360 ms allowance for delayed copy responses.
- Selected-text capture now reads the foreground application's selected range through native Windows UIA3 before trying Ctrl+C. Browser text queries no longer rely solely on simulated copy; clipboard fallback preserves held Ctrl and waits for other modifiers to be released. Hosted Windows checks cover real Chrome and Edge web selections.
- Added application updates in Settings > General and the tray menu. Checks run 10 seconds after startup and every 6 hours, and can be disabled. Download and installation start when the user clicks the update button.
- Update installers retain the existing install directory and user/admin mode, wait for the old process to exit, and restart with the same settings profile. Users of versions without an updater need to manually install an updater-enabled release once.
- Fixed saving settings before a floating note has a saved position; unset coordinates now round-trip without silently blocking the save.

- Moved selected-text clipboard access to a background STA thread and bounded the capture probe, keeping the UI responsive when another app delays clipboard access.
- Prevented repeated translation hotkeys from starting overlapping selected-text probes and guarded clipboard restoration against newer clipboard content.
- Warmed up screenshot capture and hidden selection windows during startup idle time without showing overlays or taking focus.
- Reordered the screenshot toolbar and removed the unused clear-annotation action from the rectangular screenshot flow.
- Hardened long-screenshot startup and capture handling, including UI-thread-safe capture hooks and clearer completion diagnostics.
- Prevented the normal screenshot background capture from including the overlay mask by hiding the overlay while the frozen background is captured.

## User guide

- English: `docs/user-guide.md`
- ZH-CN: `docs/user-guide.zh-CN.md`
- Custom bubble skins: [creation and file format guide](docs/bubble-skins.md)

## Settings

- Tray icon menu: `Settings`
- Provider selection and API secrets are stored in `%AppData%\transtools\settings.json`

## Notes

- Local OCR uses optional PP-OCRv5 Mobile models for supported languages, with Windows OCR (`Windows.Media.Ocr`) as a fallback. Model loading and inference run in the background.
- Translation providers:
  - `mock`: returns original text
  - `youdao`: Youdao Text Translation API (requires AppId + Secret)
