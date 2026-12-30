# Changelog

## 1.1.2

- Sort files within each group by Name or Size. Name defaults to A–Z, and the app remembers the selected column and each column's sort direction between launches.
- Start queued files from the top of each group in the current sort order. Sorting during a download changes which files start next as slots open. Active transfers continue, and per-site limits still apply.
- Click a selected group again to clear the selection. Download starts all eligible groups when the selection is clear, or just the selected groups or files when a selection is active.
- Keep the group's measured Size fixed as completed rows disappear, so the Downloaded column still has the full group total for comparison.
- Double-click anywhere on a file row to open its download folder in File Explorer.
- Redraw Download Speed History at the same adjustable rate as the live chart. The history window catches up when restored after being minimized.
- Rename the Settings section to **Download Folder**.

## 1.1.1

- Keep the Settings panels aligned when the scrollbar appears and center the thumb in the right padding.

## 1.1

### YouTube

- A watch link checks its own video, even when the URL includes a playlist. Use the playlist link to scan the playlist.
- Discovery skips YouTube groups without a downloadable video. Thumbnails, subtitles, and standalone audio are omitted when no video is found.
- YouTube accounts label the credential field **Browser Session Cookies** and give clearer feedback when YouTube fails to confirm the session or returns an HTTP error. **Account Name** is a local label.

### Download queue

- The Links panel removes each URL as soon as its check finishes. URLs that error stay in the panel for retry.
- An empty grid shows **Nothing Found To Download** when a search adds no results. Details about failed checks appear in the Links panel.
- Files tied to a saved account use the matching account. Idle rows show **Account required** when that account is unavailable.
- Resizable dialogs use their edges and corners for resizing. The dotted resize grip has been removed.

### Known limitation

- YouTube can refuse a media download with HTTP 403 even after a video appears in discovery.

## 1.0

- Initial Windows x64 release with link and manifest discovery, a download queue, and transfer resume where supported.
