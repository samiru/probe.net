# Playwright Browser-Paint Correlation

Server-side Blazor and ASP.NET Core telemetry measures lifecycle execution and `StateHasChanged()` render requests, **not** browser layout or paint completion. Probe.NET provides a dedicated correlation hook to combine browser-side Playwright timings with server-side sessions.

## Workflow

### 1. Capture Action-to-Paint Timing in Playwright

In your Playwright test (TypeScript/JavaScript or .NET), capture the click/navigation timestamp and wait for the UI paint frame (`requestAnimationFrame` after the target element settles), then write a JSON file:

```json
{
  "scenario": "Load customer dashboard",
  "url": "https://localhost:5001/events/42",
  "traceId": "<optional-w3c-trace-id>",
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

### 3. Inspect Server vs. Client/Network Breakdown

```powershell
probe analyze --session latest --json
```

Look at `browserCorrelations[]`:
- `browserActionToPaintMs`: total user-perceived browser time
- `serverMeasuredMs`: observed server-side execution time (matched by `traceId` if provided, or overall session span)
- `clientAndNetworkDeltaMs`: remainder attributable to network latency, SignalR/HTTP payload transfer, DOM diffing, and browser layout/paint
