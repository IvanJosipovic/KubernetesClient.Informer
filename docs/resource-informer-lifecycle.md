# Resource informer lifecycle and logs

These diagrams describe `ResourceInformer<TResource>` only; they exclude host startup and hosted-service adapter logs.

## `RunAsync`

`RunAsync` waits for `StartWatching()` before requesting resources. It publishes the initial cache and completes `ReadyAsync()` only after every list page succeeds and initial callbacks finish. A failed page publishes neither partial cache contents nor callbacks; retryable failures restart the whole list. HTTP and Kubernetes status failures with status 408, 429, or 5xx are retried; status 410 triggers a full relist, while other status failures fault the run. Bare `HttpRequestException` failures are retried when they carry no status code (transport errors) or a retryable status; 401/403/404 fault immediately rather than retrying forever. Only known transient exception categories are retried — unexpected exceptions (null references, invalid operations, etc.) fault the run. Retry delays use bounded exponential backoff with jitter and honor Kubernetes `Retry-After` where available. A watch lasting at least one minute is considered sustained and resets the consecutive retry backoff if it then fails; normal watch completion also resets it. The WatchList bootstrap request and stream are capped at 30 seconds even when a longer watch timeout is configured; the cap ends at the initial-events bookmark and does not bound callback delivery. A malformed, nonblank watch frame is a recovery boundary: bootstrap falls back to a full list, and a regular watch reconnects from the last successfully processed resource version instead of accepting a later bookmark.

```mermaid
flowchart TD
    A["RunAsync called<br/>Status = Starting"] --> B{"StartWatching signaled?"}
    B -- "No" --> C["Wait for StartWatching"]
    C --> B
    B -- "Yes" --> D["List all pages into a staged cache"]
    D --> E{"Every page succeeded?"}
    E -- "No" --> F["Log one classified retry event<br/>Status = Retrying; back off"]
    F --> D
    E -- "Yes" --> G["Commit cache and resource version;<br/>enqueue callbacks"]
    G --> H["Complete initial ReadyAsync waiters<br/>after initial callback delivery"]
    H --> I["Status = Running; open watch"]
    I --> J{"Watch activity"}
    J -- "Added / Modified / Deleted" --> K["Update cache and resource version;<br/>enqueue per-registration callbacks"]
    K --> J
    J -- "Bookmark" --> L["Update resource version;<br/>no resource callback"]
    L --> J
    J -- "Watch error" --> M["Rethrow to centralized retry handler"]
    M --> N["Log one classified retry event<br/>Status = Retrying; back off"]
    N --> O{"Expired resource version?"}
    O -- "Yes" --> D
    O -- "No" --> I
    J -- "Idle over 9.5 minutes" --> P["Debug · EventId 107<br/>Close watch to reconnect"]
    P --> Q["Normal reconnect rate limit"]
    J -- "Watch ends normally" --> Q
    Q --> I
    D -. "RunAsync token canceled" .-> R["Status = Stopped;<br/>Information · EventId 105"]
    I -. "RunAsync token canceled" .-> R
    N -. "RunAsync token canceled" .-> R
```

## `RunInfinite`

`RunInfinite` calls `StartWatching()` and repeatedly invokes `RunAsync`. Retryable list/watch failures are normally handled inside `RunAsync`; any other retryable non-cancellation exception that escapes is logged once with EventId 110 and retried with bounded backoff. Non-retryable HTTP or Kubernetes status failures fault the run instead of being retried. Unexpected (non-transient) exceptions are retried for resilience but fault after three consecutive failures so a persistent defect cannot spin forever. The retry log uses the same severity classifier as list/watch failures. Cancellation by the supplied token — or by disposing the informer — stops the informer cleanly; an unrelated `OperationCanceledException` is treated as a fault and escapes. For clients other than the concrete `Kubernetes` client, WatchList is skipped and a portable `IKubernetes` watch is used.

```mermaid
flowchart TD
    A["RunInfinite called"] --> B["StartWatching; call RunAsync"]
    B --> C{"RunAsync exits"}
    C -- "Normally" --> D{"Token canceled?"}
    D -- "No" --> B
    D -- "Yes" --> E["Status = Stopped"]
    C -- "Exception; supplied token not canceled" --> F["Status = Retrying;<br/>EventId 110 with exception and delay"]
    F --> G["Backoff + Retry-After"]
    G --> B
    C -- "Supplied token cancellation" --> E
    C -- "Unrelated cancellation" --> H["Status = Faulted;<br/>Error · EventId 109; rethrow"]
```

## Registrations and callbacks

Registrations can be added at any time. A registration added before the initial cache is committed participates in the initial delivery. A later registration asynchronously replays the current cache as `Added`, followed by subsequent events. Each registration has an asynchronous single-reader queue, preserving its event order; registrations may run concurrently. A registration whose live-event backlog exceeds 10,000 queued notifications is removed (EventId 112) so a stalled consumer cannot grow memory without bound; one-shot cache replay (initial sync, relist, or late registration) is exempt from that limit so a large cache is never silently truncated. `ReadyAsync()` waits for initial delivery or late-cache replay. A callback exception is logged with Error and EventId 111, then only that registration is removed; it does not fault the informer. Relist-generated deletions carry the last full object observed by the informer.

## Log levels and operational criticality

Retryable list and watch request failures share EventId 104 (`ReceivedError`). The watch-stream error callback rethrows into the central handler, so one failure produces one retry log. The exception is attached to the log and the selected retry delay is included as structured context. Non-retryable failures and unexpected exceptions bypass these retry handlers and are logged by the terminal handler with EventId 109. Status failures that are classified as retryable continue to retry; severity does not change retry behavior.

| Level | Event | Operational meaning |
|---|---|---|
| **Debug** | 106 `InformerWatchEvent` | Per-event detail; potentially high volume. Initial-list resources are not logged individually. |
| **Debug** | 107 `DisposingToReconnect` | Expected reconnect after an idle watch exceeds 9.5 minutes. |
| **Information** | 101 `SynchronizeStarted`; 102 `SynchronizeComplete` | Normal list/relist lifecycle. |
| **Information** | 103 `WatchingResource` | A watch opens, including after reconnect. |
| **Information** | 104 `ReceivedError` for 410 / expired resource version | Expected recovery; the informer backs off and performs a full relist. |
| **Information** | 105 `WatchingStopped` | `RunAsync` observed cancellation from its supplied token. |
| **Warning** | 104 `ReceivedError` for transport errors, timeouts, 408, 429, or 5xx | Transient failure is being retried; exception and retry delay are included. |
| **Error** | 109 `WatchingFailed` for non-retryable 4xx or unexpected failures | Actionable terminal failure; these failures bypass EventId 104 and fault the run. |
| **Warning / Error / Information** | 110 `WatchingRetryScheduled` | `RunInfinite` retries an exception that escaped `RunAsync`; severity reflects the same failure classification. |
| **Error** | 109 `WatchingFailed` | `RunAsync` exits faulted. This is suppressed inside `RunInfinite` when EventId 110 will report and retry the exception. |
| **Error** | 111 `CallbackFailed` | One event callback failed; only that registration is removed. |
| **Error** | 112 `RegistrationBacklog` | A registration's notification queue exceeded its limit; the registration was removed. |

There are no Critical-level logs in `ResourceInformer<TResource>`. `StartWatching()` and `ReadyAsync()` do not log directly.
