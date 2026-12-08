# PRDC Architecture & Engineering Reference (v1.6.0)

PRDC is a focused Remote Desktop connection manager for Windows built on .NET 10 (Windows Forms). It provides unified management for traditional RDCMan `.rdg` files and Apache Guacamole portals inside a persistent, multi-source workspace.

---

## 1. High-Level System Architecture

```mermaid
graph TD
    UI["MainForm (Primary ISessionWindowHost)"] --> SM[SessionManager]
    UI --> WNM[WindowManager]
    UI --> STC[SessionTransferCoordinator]
    UI --> TSC[SessionTabStripController]
    UI --> WM[WorkspaceManager]
    UI --> FM[FavoriteManager]
    UI --> SCM[SearchCatalogManager]
    UI --> QO[QuickOpenOverlayForm]
    UI --> TM[ThemeManager]

    WNM --> SWF["SessionWindowForm (Secondary STA Windows)"]
    SWF --> STC
    SWF --> TSC
    STC --> SM
    STC --> WNM

    WM --> WDoc[(workspace.json)]
    WM --> CS[IConnectionSource Collections]

    CS --> RFS[RdgFileSource]
    CS --> GIS[GuacamoleInventorySource]

    RFS --> RDG[RdgDocument / XML]
    GIS --> GPM[GuacamolePortalManager]
    GPM --> GIC[GuacamoleInventoryCache]
    GIC --> GCache["Portals/{portalId:N}/inventory.json"]

    FM --> SL[ServerLocator Engine]
    SL --> CS

    SCM --> GSE[GlobalSearchEntry Index]
    GSE --> CS
    GSE --> FM

    SM --> RS["RdpSession (Logical Session)"]
    RS --> SC[SessionContext Metadata Binding]
    RS --> SHC["SessionHostContainer (1:1 Stable Host Owner)"]
    SHC --> RDP[RdpClientHost: mstscax.dll ActiveX]
    SHC --> GUAC[GuacamoleSessionHost: WebView2]
    GUAC --> WVP[WebView2EnvironmentPool]
    WVP --> WVCache["WebView2/portals/{portalId:N}/"]
```

---

## 2. Core Architectural Boundaries

### 2.1. The `IConnectionSource` Contract
`IConnectionSource` defines the internal abstraction for any collection of remote endpoints:

```csharp
internal interface IConnectionSource : IDisposable
{
    Guid Id { get; }
    string DisplayName { get; }
    ConnectionSourceKind Kind { get; }
    bool IsDirty { get; }
    bool IsReadOnly { get; }
    RdgDocument Document { get; }
    IReadOnlyList<RdgNode> Roots => Document.Roots;
    IReadOnlyDictionary<XElement, GuacamoleConnectionReference> GuacamoleReferences { get; }
    event EventHandler? DirtyChanged;

    void Save();
    void SaveAs(string filePath);
    void MarkModified();
    void MarkClean();
}
```

Two concrete implementations exist:
1. **`RdgFileSource`:** Represents a physical or new RDCMan `.rdg` document. Tracks unsaved modifications, file paths, and handles load, save (`Ctrl+S`), and save-as operations. If a file is moved or deleted, it transitions to a graceful `IsMissing` state.
2. **`GuacamoleInventorySource`:** Represents an imported Apache Guacamole portal. Associated with a canonical `PortalId`, it holds an in-memory `RdgDocument` projection alongside a dictionary mapping server XML elements to their `GuacamoleConnectionReference` parameters.

### 2.2. Session Ownership (`SessionManager`, `SessionHostContainer`, `RdpSession`) and Context Isolation (`SessionContext`)
To track originating sources reliably across concurrent RDG and Guacamole connections and prepare Multi-Window tab movement (`RFC-007`), `SessionManager` acts as the single source of truth for logical session registration and lifecycle, attaching a `SessionContext` metadata object to each active `RdpSession`:

```csharp
internal sealed class SessionContext
{
    public Guid SessionId { get; } = Guid.NewGuid();
    public Guid SourceId { get; }
    public string SourceDisplayName { get; internal set; }
    public XElement ServerElement { get; }
    public RdpSession Session { get; }
}
```

- **Ownership Model (`RFC-007` Packages 1 & 2):** `SessionManager` owns the unique session registry (indexed by `XElement` reference equality and `SessionId`), preventing duplicates and coordinating scoped disposal across all windows. `WindowManager` maintains the exclusive 1:1 mapping between each `SessionId` and its current `ISessionWindowHost` (`MainForm` or `SessionWindowForm`, all on the same STA UI thread), auto-closing empty secondary windows and coordinating global shutdown from `MainForm`.
- **Stable Host Container & Transactional Transfers (`SessionHostContainer` / `SessionTransferCoordinator`):** Each `RdpSession` holds a 1:1 `SessionHostContainer : UserControl` that owns the native transport control (`RdpClientHost` or `GuacamoleSessionHost`). `TabPage` acts as a disposable visual view; `SessionTransferCoordinator` handles both intra-window reordering and cross-window movement atomically (blocking unsafe states such as `Connecting` cross-window, `IsLogOffPending`, `IsClosing`, or reentrant transfers), with atomic rollback and host preservation even if rollback fails.
- **Shared Tab Strip UX (`SessionTabStripController`):** Both `MainForm` and `SessionWindowForm` delegate owner-drawn tab rendering, close buttons, multi-window context menus, and intra-window / cross-window / tear-off drag-and-drop to `SessionTabStripController`.
- **Context Binding:** When `SessionManager.GetOrCreate` creates a session, it assigns `session.Context = new SessionContext(source.Id, source.DisplayName, server.Element, session)` so session lookups, source closing (`CloseSessionsForSource`), tab reordering, and tab-to-active-source synchronization remain isolated across homonymous servers from distinct origins.
- Native RDP sessions use `RdpClientHost` (`mstscax.dll`) with cascading dynamic COM fallback (`MsRdpClient11` down to `MsRdpClient6`), fail-closed RD Gateway (`IMsRdpClientTransportSettings`/`2`) and RD Connection Broker (`LoadBalanceInfo` via binary `SysAllocStringByteLen` + `IDispatch`, `IMsRdpPreferredRedirectionInfo.UseRedirectionServerName`) configuration with read-back verification, and scoped `NativeWindow` interception on `IHWindowClass` (`RdpInputWindowInterceptor`) for `Ctrl+Shift+R` and `Ctrl+Shift+D`.
- Guacamole sessions use `GuacamoleSessionHost` (Microsoft Edge WebView2 with `ReparentableWebView2` public `OnParentChanged`/`OnLocationChanged` top-level rebinding and no private reflection) with fail-closed URI origin/path canonicalization (`IsAllowedUri`).

### 2.3. Shared WebView2 Environment Pool (`WebView2EnvironmentPool`)
Apache Guacamole sessions communicate with `guacd` over WebSocket tunnels embedded in WebView2. Spawning independent browser environments for each tab wastes RAM and OS handles.
`WebView2EnvironmentPool` maintains a pooled dictionary of `CoreWebView2Environment` instances keyed by `PortalId`, storing user data under `%LOCALAPPDATA%\PRDC\WebView2\portals\{portalId:N}\` (with `WebView2EnvironmentProvider` providing the fallback/shared path `%LOCALAPPDATA%\PRDC\WebView2\` when `portalId == Guid.Empty`):
- Initializes environments with `--no-proxy-server`.
- Reuses browser processes across multiple concurrent Guacamole tabs within the same portal.
- Isolates cookies (`GUAC_AUTH`), cache, and storage between different Guacamole portals.

---

## 3. Multi-Portal Guacamole Management (`GuacamolePortalManager`)

PRDC `1.5.0` manages multiple concurrent Guacamole portals:
- **Canonical Storage:** Each portal is assigned a `Guid` (`PortalId`) and stores metadata (`portal.json`) and its inventory cache (`inventory.json`) under `%LOCALAPPDATA%\PRDC\Portals\{portalId:N}\`.
- **Atomic Transactional Pipeline:** Inventory saves utilize `WriteThrough`, temporary `.tmp` file staging, round-trip validation, and atomic replacement via `File.Replace` (keeping `.bak` recovery support).
- **Defensive Limits:** Structural validation guards against oversized or malformed payloads (maximum 50 MB file size, maximum 64 tree depth levels, maximum 100,000 groups and 100,000 connections).

---

## 4. Persistent Workspace Subsystem (`WorkspaceManager`)

The workspace represents the persisted UI and source configuration of PRDC in `%LOCALAPPDATA%\PRDC\workspace.json`:

### 4.1. `workspace.json` Structure
```json
{
  "schemaVersion": 1,
  "workspaceId": "f7d3a241-0000-0000-0000-000000000000",
  "lastModifiedUtc": "2026-11-06T04:00:00Z",
  "sources": [
    { "type": "RdgFile", "id": "...", "path": "C:\\infra\\prod.rdg", "displayName": "prod.rdg" },
    { "type": "GuacamolePortal", "id": "...", "portalId": "...", "displayName": "Guac-Prod" }
  ],
  "layout": {
    "window": { "x": 100, "y": 100, "width": 1280, "height": 800, "isMaximized": false },
    "connectionPane": { "isVisible": true, "width": 280 },
    "splitterDistance": 280
  },
  "state": { "activeSourceId": "..." },
  "extensions": {
    "favorites": [ ]
  }
}
```

Favorites are persisted inside `extensions["favorites"]` via `FavoriteManager.ApplyToWorkspace` and `FavoriteManager.ExtractFromWorkspace` so forward schema compatibility is preserved cleanly.

### 4.2. Crash Recovery and Quarantine
1. **Atomic Saving:** Written via temporary file staging and atomic replace/move (`WorkspaceManager.SaveWorkspace`).
2. **Quarantine:** If `workspace.json` is empty, truncated, or contains invalid JSON, it is moved to `workspace.json.corrupt.{timestamp}` and an empty workspace is initialized cleanly.
3. **Forward Schema Protection:** If `schemaVersion > CurrentSchemaVersion` (`1`), PRDC enters Read-Only Recovery Mode (`IsRecoveryMode = true`) to prevent overwriting newer schemas.

---

## 5. Global Favorites Subsystem (`FavoriteManager`)

The Favorites subsystem provides quick access to connections spanning different `.rdg` files and Guacamole portals.

### 5.1. Resilient Server Resolution (`ServerLocator`)
Each `FavoriteEntry` carries a `ServerLocator`:
- **Primary Resolution:** Resolves by `NodePath` (for RDG files) or `ConnectionIdentifier`/`DataSource` (for Guacamole portals).
- **Heuristic Fallback Resolution:** If a server was moved or renamed in an RDG file, `ServerLocator` searches by `HostName` + `OriginalDisplayName` (and unique `HostName`). For Guacamole portals, fallback matches by `DisplayName`.
- **Custom Aliases (`CustomAlias`):** Users can assign custom display names (`F2` on a favorite node) without mutating the underlying `.rdg` document or portal inventory.
- **Orphan Lifecycle:** If a source or server is unavailable, favorites transition to `FavoriteOrphanStatus.MissingSource` or `MissingNode`, rendered visually in the tree without losing the favorite entry.

---

## 6. Global Search & Quick Open Subsystem (`SearchCatalogManager`)

The Quick Open subsystem (`Ctrl+P`) provides fast search across open sources and favorites.

### 6.1. In-Memory Indexing
`SearchCatalogManager` maintains a source-partitioned in-memory index of `GlobalSearchEntry` records:
- Indexes display names, hostnames/IP addresses, group hierarchy paths, source names, and favorite aliases.
- Supports full build (`BuildCatalog`) and per-source incremental updates (`IndexSource`, `RebuildSource`, `RemoveSource`, `UpdateFavorite`).

### 6.2. Scoring and Ranking Algorithm
Queries are tokenized by whitespace and evaluated using a weighted scoring model with a Min-Heap of size `K` (`O(N log K)`):
- **Prefix and Exact Matching:** Prioritizes exact and prefix matches on display name and hostname.
- **Multi-term Token Match:** Requires all query tokens to match the normalized search target across name, host, group path, or source display name.
- **Favorite Relevance Boost:** Entries marked as favorites receive a `+10,000` bonus and appear first on empty queries.
- **Measured Local Benchmark (Release x64, 20,000 synthetic connections):** Index build median `62.55 ms`; top-20 query search median `0.92 ms` (`P95 = 2.27 ms`).

### 6.3. Floating Overlay (`QuickOpenOverlayForm`)
- Non-modal, borderless overlay centered dynamically over `MainForm`.
- Keyboard navigation: `Up`/`Down`/`PageUp`/`PageDown` for selection, `Enter` to connect directly via `ExecuteQuickOpenConnectAsync`, `Ctrl+Enter` to focus the server node in the tree via `ExecuteQuickOpenGoToSource`, and `Esc` to close.

---

## 7. UI Threading & Timers

1. **Reentrancy Protection in Tab Resizing:** `UpdateSessionTabSizes` employs an `_updatingSessionTabSizes` guard and measures text with `TextRenderer.MeasureText`.
2. **Timers:**
   - Guacamole resize debounce (`_resizeDebounceTimer`): `250 ms` (`GuacamoleSessionHost`).
   - Workspace auto-save debounce (`_workspaceSaveDebounceTimer`): `500 ms` (`MainForm`).
   - Connection pane auto-hide timer (`_autoHideTimer`): `500 ms` (`MainForm`).
   - Active RDP thumbnail refresh (`_thumbnailTimer`): `1000 ms` (`MainForm`).
3. **Theme Management (`ThemeManager`):** Handles `WM_SETTINGCHANGE` / `WM_THEMECHANGED` for Light, Dark, and System themes across `MenuStrip`, `StatusStrip`, `TreeView`, `TabControl`, and dialogs, saving user selection in `%LOCALAPPDATA%\PRDC\settings.json`.

---

## 8. Security & Privacy Guarantees

- **No Plaintext Credential Persistence:** Plaintext passwords, auth tokens, and private keys are never written to `workspace.json`, local caches, or logs.
- **Isolated User Profiles:** Guacamole WebView2 profiles are partitioned per portal under `%LOCALAPPDATA%\PRDC\WebView2\portals\{portalId:N}\`.
- **Fail-Closed Guacamole Navigation Filtering (`GuacamoleSessionHost.IsAllowedUri`):** Enforces scheme/host/port matching, rejects `UserInfo`/`@` in authority, validates normalized paths against traversal (including percent-encoded/UTF-8 and matrix segments), and isolates tunnel endpoints (`/api/session/tunnels/.../protocol` and `/api/tokens`).
- **Native Security Controls:** Remote RDP sessions use the native Windows `mstscax.dll` credential dialogs, enforce CredSSP/NLA (`AuthenticationLevel = 2`, `EnableCredSspSupport = true`), and keep RD Gateway / RD Connection Broker fail-closed without silent fallback to direct connections.
- **RDP Import Sanitization (`RFC-014`):** `RdpFileParser` immediately redacts sensitive and binary attributes (`password*`, `secret*`, `token*`, `cookie*`, `ticket*`, `otp*`, `:b:`) before mapping/preview, and `RdpImportService` applies changes transactionally with full rollback on cancellation or failure. Original `.rdp` signatures (`signscope`/`signature`) are not carried into `.rdg` files; TLS/CredSSP certificate validation by `mstscax.dll` remains active.
