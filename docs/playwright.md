# Playwright Browser-Paint Correlation

Server-side Blazor and ASP.NET Core telemetry measures lifecycle execution and `StateHasChanged()` render requests, **not** browser layout or paint completion. Probe.NET provides a dedicated correlation hook to combine browser-side Playwright timings with server-side sessions without false attribution.

## Workflow

### 1. Capture Action-to-Paint Timing in Playwright

Propagate or capture the W3C `traceId` for the action under test, wait for the UI paint frame (`requestAnimationFrame` after target UI settles), and write a JSON file:

```json
{
  "scenario": "Load customer dashboard",
  "url": "https://localhost:5001/events/42",
  "traceId": "4bf92f3577b34da6a3ce929d0e0e4736",
  "actionStartUtc": "2026-12-22T11:10:00.000Z",
  "paintCompleteUtc": "2026-12-22T11:10:00.620Z",
  "actionToPaintMs": 620.0,
  "firstContentfulPaintMs": 180.0,
  "largestContentfulPaintMs": 620.0,
  "browserName": "chromium"
}
```

### 2. Import into the Probe.NET Session

```powershell
probe playwright import playwright-run.json --session latest --json
```

This stores `playwright.json` in the session directory and appends start/paint markers to `markers.jsonl` so they appear directly in `probe timeline --session latest`.

### 3. Honest Correlation Contract (Phase 6 Schema)

```powershell
probe analyze --session latest --json
```

Each entry in `browserCorrelations[]` includes:
- `status`: `"matched"` | `"missingTraceId"` | `"unmatchedTraceId"` | `"inconsistentWindow"`
- `statusReason`: human- and agent-readable explanation
- `matchedSpanCount`: count of server spans matching `traceId`
- `browserActionToPaintMs`: observed browser duration (always preserved even if correlation fails)
- `serverSpanEnvelopeMs`: `double?` — earliest-start to latest-end envelope of spans matching `traceId` (overlapping spans counted once; may include internal gaps). Explicitly serialized as `null` (rendered as `unknown` in CLI/Markdown) when `missingTraceId` or `unmatchedTraceId` — **never** falls back to the full session duration.
- `residualMs`: `double?` — `browserActionToPaintMs - serverSpanEnvelopeMs` when `status == "matched"`. Explicitly `null` when unmatched or when `serverSpanEnvelopeMs > browserActionToPaintMs` (`inconsistentWindow`) — **never** clamped from negative to zero. Residual time can include network transit, scheduling, unobserved server work, and browser layout/paint.

### Schema Migration Note (Phase 5 -> Phase 6)
Phase 5 emitted non-nullable `serverMeasuredMs` and `clientAndNetworkDeltaMs` (which fell back to session duration and clamped negatives to `0`). Phase 6 replaces them with `status`, `statusReason`, `matchedSpanCount`, nullable `serverSpanEnvelopeMs`, and nullable `residualMs` so consumers always distinguish genuine `0.0 ms` from `null`/`unknown`.
