# transtools User Guide

## Requirements
- Windows 11 22H2+ (build 22621+)
- If running from source: .NET 8 SDK

## Launch and Tray Menu
- The app runs in the system tray (notification area).
- Double-click the tray icon to start a translation selection.
- Right-click the tray icon for the menu:
  - Start selection
  - Paste history
  - Screenshot
  - Settings
  - Start with Windows
  - Exit

## Translate by Selection
1) Press `Ctrl+Alt+T` or choose "Start selection" from the tray menu.
2) Drag to select a region. Press `Esc` to cancel.
3) A bubble appears above the selection with the translation.

Bubble actions:
- Left-click: toggle between translated text and original text.
- Right-click: copy the currently displayed text.
- The bubble auto-closes after about 6 seconds or when you click outside it.

Note: Selection is clamped to the monitor where you start the drag.

## Lookup Anything

1. Enter your Qwen API key under **Settings → Lookup Anything**, or set **DASHSCOPE_API_KEY**. Use the OpenAI-compatible endpoint for your own region or workspace. The default primary model is **qwen3.8-flash**. You can also set a fast vision model for quick text and screen lookups, such as **qwen3.8-omni-flash**. For speech transcription, use **qwen3-asr-flash** or **qwen3.8-omni-flash**.
2. Highlight text and press **Ctrl+Alt+Q**. With no text selected, the same shortcut lets you drag around a part of the screen. The tray menu opens the screenshot selection directly.
3. Hold **Shift** while dragging multiple regions on one screen. Release Shift or press Enter to submit them together. For selections across windows, choose **Add selection** in the result bubble, switch windows, then press the lookup shortcut to add text or a screenshot. Click the selection count to preview the current selections and remove individual items. **Submit** looks up the remaining selections together. **Cancel** returns to the previous result.
4. Click the short answer to expand details and sources. To ask a follow-up, hold **Ctrl+Alt+M** or the bubble's microphone button while speaking, then release to send. The expanded details show the recognized question. Use **Hold to retry** to replace it using the same selections. Click outside the bubble or switch windows to dismiss it after collecting selections.
5. If a lookup fails, click **Retry lookup** in the error bubble to reuse the same selections and question. If speech recognition failed, the retry uses the same recording.
6. Price and currency lookup results include inline quick currency buttons (`CNY / USD / EUR / JPY`) inside the bubble to re-convert instantly using cached same-day exchange rates without another model call.
7. Click **Ask** in the bottom dock to open a collapsible text follow-up input (`Enter` to send, `Esc` to collapse) without using voice, and click **History** to browse and restore recent lookups.

Change the shortcuts, font size, padding, and maximum width in Lookup Anything settings. A lookup keeps its selections and responses for the active session. After three consecutive requests for the same conversion currency, the app remembers it as your default.

## Paste History (Clipboard Picker)
1) Press `Ctrl+Shift+V` or choose "Paste history" from the tray menu.
2) A small picker appears near the cursor with recent text and image entries (images include thumbnail previews and dimensions).
3) Use `Up`/`Down` to select, `Enter` or click to paste, `Delete` to remove the selected item, `Esc` to clear search or close.
4) Click the search bar to filter entries live by keyword or image dimensions; use row actions to pin frequently used items to the top or delete individual items.

Details:
- Stores both text and image entries with per-image and total image memory caps (oldest unpinned images are evicted first).
- Duplicates are removed (latest stays on top; pinned entries remain protected at the top).
- History size is configurable (1-20 items).

## Screenshot and Pin
1) Press `Ctrl+Alt+S` or choose "Screenshot" from the tray menu.
2) Drag to select a rectangle.
3) Use the toolbar:
   - Pin: keep the captured image on screen (always on top).
   - OCR: open an editable text panel, with copy selected / copy all actions.
   - Copy: copy to clipboard.
   - Save: save to file.
   - Long Screenshot: fixed-frame manual or automatic scroll stitching.
   - GIF: record actions inside the selected rectangle.
   - Freeform: switch to freeform capture.
   - Move: drag inside the selection to move it and its annotations without resizing.
   - Cancel: close the overlay.

Shortcuts in rectangle mode:
- `Enter` / `Ctrl+C`: copy selection.
- `Ctrl+Shift+C`: extract text (OCR) from selection and open the result panel.
- `Ctrl+S`: save selection.
- `Esc`: cancel.
- Middle mouse button: pin the selection.
- `Ctrl+Z`: undo the last annotation, or undo text edits while typing.
- Hold `Space` and drag inside the selection to move it and its annotations while using any annotation tool.
- Drag edges or handles to resize. Annotations keep their screen positions; cropped portions reappear when the selection is expanded again.

Freeform mode:
- Hold left mouse button to draw a shape, release to finish.
- Toolbar offers Pin / OCR / Copy / Save / Redraw / Cancel plus annotation tools.
- Supports `Ctrl+Z` to undo, `Ctrl+Shift+C` to extract text (OCR), `Ctrl+S` to save, and `Esc` to cancel.

Pinned image window:
- Drag to move.
- Mouse wheel to zoom; `Ctrl+Wheel` to adjust opacity (20%–100%).
- Right-click for Copy / Save / Extract text (OCR) / Translate image text / Lookup this image / Reset opacity / Close.
- Double-click or `Esc` to close.

OCR result panel:
- Drag or edit the panel contents, then copy selected text or all text. Closing it preserves the screenshot and annotations.
- Send the extracted (or selected) text directly to Translate or Lookup Anything in one click.
- Switch between local and AI OCR when an AI service is configured. AI failures and timeouts fall back to local recognition.
- Download or remove PP-OCRv5 Mobile offline models in Screenshot and Notes settings; the panel also offers a download action. Windows OCR remains available as a fallback.
- Supported screenshot and translation flows use installed local models automatically. Loading and inference run in the background.

## GIF recording

1) Select a rectangular region and choose `GIF` in the screenshot toolbar.
2) The screenshot hotkey remains available during recording. Selection and annotation appear in the GIF; `Esc` handles the screenshot first, leaving recording active.
3) **Show keys** is enabled by default. The GIF displays the current key or shortcut at the bottom for about one second after release; toggle it off or on during recording.
4) Stop recording or reach its duration limit, then choose a save location. If a screenshot is still open, finish it before the GIF save dialog appears.

## Long Screenshot (Manual or Automatic Scroll Stitch)
1) Press `Ctrl+Alt+S` to open screenshot mode.
2) Drag a rectangle over the scrollable content area.
3) Click `Long Screenshot` in the toolbar.
4) The long screenshot session starts immediately:
   - A locked frame indicates the capture area.
   - A compact control bar appears near the frame.
   - A preview panel appears near the frame with current frame + stitched tail + match markers.
5) During capture:
   - Scroll manually (mouse wheel / scrollbar / PageDown / Space) inside the selected app.
   - Choose `Auto Scroll` for automatic capture. The app measures page movement before adjusting scroll steps to preserve overlap.
   - Automatic scrolling sends messages to the original target window without moving the mouse. It pauses if that window becomes unavailable.
   - Manual capture stays active through unchanged frames; click `Stop` when finished.
   - Fixed side navigation is kept in the first viewport and omitted from subsequent appended frames.
   - `Pause`: switch to blue frame and adjust position/size.
   - `Continue`: lock frame again and resume capture.
   - `Stop`: finish and output current result.
   - `Cancel`: abort without output.
   - `Hide Preview` / `Show Preview`: toggle preview panel visibility.
6) If matching fails:
   - A red marker is added in preview.
   - An uncertain match pauses automatic scrolling and retains the stitched image; repeated skips do not terminate the session.
   - Click the red marker or click on stitched preview to apply manual seam correction.
   - You can also click `Skip` to ignore that frame.
7) After completion:
   - Result is copied to clipboard automatically.
   - If `Auto save screenshot` is enabled, it is also saved to file.
   - You can still click `Copy` / `Save` / `Pin`.

Notes:
- Vertical stitching only in this version.
- Manual mode processes new frames after scroll input. Automatic mode waits for stable content and retries uncertain frames without scrolling again.
- Automatic bottom detection requires at least five seconds of unchanged content. Frame and image-height limits still apply.

## Settings
Open from the tray menu.

General tab:
- Start with Windows.
- UI language (restart required to apply).
- Hotkeys (click a box, press the key combo; `Esc` cancels).
- Clipboard history size (1-20).
- Source and target languages for OCR and translation.
- Screenshot options: auto copy, auto save, save path, file name format.
- Long screenshot options:
  - Wheel notches per step.
  - Frame interval (ms).
  - Max frames.
  - Max total height (px).
  - No-change diff threshold (%).
  - No-change consecutive count.

API tab:
- Provider: `mock`, `youdao`, `deepl`, `google`.
- Credentials:
  - Youdao: AppId + AppSecret
  - DeepL/Google: API key
- Endpoint/Region are optional advanced fields.
- Settings file: `%AppData%\\transtools\\settings.json`
  - Secrets are stored using Windows DPAPI.

Bubble Style tab:
- Customize colors, font, padding, and width for:
  - Translation bubble
  - Paste history bubble
- Select Classic, Midnight, Mint, or a custom skin to preview it.
- Enter a name and use Save as skin to keep the current appearance in the shared skin list.
- Add a PNG/JPG/BMP background and adjust image opacity. Remove image restores a solid background.
- Export skin creates a portable `.bubble-skin.json` with its image embedded. Import skin loads a handmade or shared skin; duplicate names receive a suffix.
- Click Save Settings to persist the library and current appearances. New bubbles use the saved styles.
- Use Reset to restore defaults.
- See [the skin format guide](bubble-skins.md) for handmade skins and parameter ranges.

## Application updates

- Open Settings > General > Application updates, or Check for updates in the tray menu, to view the newest release and its notes.
- Release notes remain available when already up to date. Embedded notes for the current version are available offline.
- Automatic checks run 10 seconds after startup and every 6 hours. The checkbox takes effect immediately. Checking does not download or close the app.
- Download, install and restart shows download progress. Cancel download, or close Settings during downloading, to cancel; failures can be retried.
- Downloads must pass SHA-256 and size verification. Settings are saved before installation; save, verification, or installer-start failures leave the app running.
- Once ready, the installer waits for the old process to exit, reuses the installation directory and user/admin mode, and starts the updated app. Settings, protected credentials, notes, skins, and a custom `--settings-file` profile are retained.
- Restart and install update retries an already downloaded update. Closing Settings after the installer has started does not interrupt the handoff.
- Versions without an updater require one manual installation of an updater-enabled release before future in-app updates work.

## Troubleshooting
- Hotkey does not work: choose a different key combo if a conflict dialog appears.
- Translation fails: the bubble will show a "(failed)" message; check provider settings and network access.
