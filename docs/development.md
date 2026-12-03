# Development

## Requirements

- Windows x64 (Windows 10 1809+, Windows 11, or Windows Server 2019/2022/2025).
- .NET 10 SDK (verified locally on `10.0.303`).
- Windows Remote Desktop ActiveX control (`mstscax.dll`) for native RDP sessions.
- Microsoft Edge WebView2 Runtime for live Apache Guacamole sessions.

### NuGet Dependencies

- `src/PRDC/PRDC.csproj`: `Microsoft.Web.WebView2` (`1.0.4314.35`).
- `tests/PRDC.Tests/PRDC.Tests.csproj`: `MSTest.Sdk` (`4.5.3`, running natively on Microsoft.Testing.Platform via `global.json`).
- `tools/PRDC.Benchmarks/PRDC.Benchmarks.csproj`: no external NuGet packages (`ProjectReference` to `PRDC.csproj` only).
- `tools/PRDC.MultiWindowPoC/PRDC.MultiWindowPoC.csproj` *(outside `PRDC.sln`)*: isolated diagnostic PoC tool for Multi-Window validation (`Microsoft.Web.WebView2` `1.0.4314.35`; see [`tools/PRDC.MultiWindowPoC/README.md`](../tools/PRDC.MultiWindowPoC/README.md)).

## Restore and build

```powershell
dotnet restore PRDC.sln
dotnet build PRDC.sln --configuration Release --no-restore
```

> [!NOTE]
> In offline environments without access to `https://api.nuget.org/v3/index.json`, `dotnet restore` / `dotnet build` emits environmental warning `NU1900` from NuGet Audit. Do not disable NuGet Audit; verify vulnerability audit in an online environment before final release approval.

## Run application

```powershell
dotnet run --project src/PRDC/PRDC.csproj
```

The Release executable is written to:

```text
src/PRDC/bin/Release/net10.0-windows/PRDC.exe
```

## Automated regression tests (`PRDC.Tests`)

The versioned regression suite runs deterministically offline (`TestCategory!=Environment`) using `IsolatedTestEnvironment` (`%TEMP%\PRDC.Tests`) without touching `%LOCALAPPDATA%\PRDC`, COM ActiveX (`mstscax.dll`), or WebView2 Runtime:

```powershell
dotnet test `
  --project tests/PRDC.Tests/PRDC.Tests.csproj `
  --configuration Release `
  --no-build `
  --results-directory TestResults `
  --minimum-expected-tests 129 `
  --filter "TestCategory!=Environment" `
  --report-trx `
  --report-trx-filename prdc-tests-local.trx `
  --output Detailed
```

## Reproducible benchmarks (`PRDC.Benchmarks`)

```powershell
tools\PRDC.Benchmarks\bin\Release\net10.0-windows\PRDC.Benchmarks.exe `
  --json-out artifacts\benchmarks\prdc-benchmarks-latest.json
```

The benchmark harness isolates storage under `%TEMP%\PRDC.Benchmarks` and measures fresh-process startup (warm OS cache), in-process `MainForm` startup, `PopulateTree` (10,000 servers), `SearchCatalogManager` indexing/search (20,000 connections), `QuickOpenOverlayForm`, and memory footprint before/after indexing and after release.

## Release packaging (Windows x64)

Generate clean distribution packages from the committed release state (`PRDC.csproj` version `1.5.0`):

```powershell
# Framework-dependent (win-x64)
dotnet publish src/PRDC/PRDC.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained false `
  --output artifacts/publish/PRDC-v1.5.0-win-x64

# Self-contained single-file (win-x64)
dotnet publish src/PRDC/PRDC.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  --output artifacts/publish/PRDC-v1.5.0-win-x64-self-contained
```

Generate ZIP archives and `SHA-256` checksums before release publication (see `docs/project/PRDC_HOMOLOGATION_CHECKLIST_v1.5.0.md`).

## CI/CD Policy (LOCAL FIRST)

- Builds, regression tests, and benchmarks are executed **locally first**.
- `.github/workflows/build.yml` is intentionally configured for manual `workflow_dispatch` only (automatic `push` and `pull_request` triggers are disabled to conserve CI quota).

## Manual validation

For changes that affect persistence:

1. Create a document with nested groups and servers.
2. Save and reopen the `.rdg` file and workspace.
3. Confirm names, hosts, hierarchy, favorites, and expansion state.
4. Confirm unrelated XML elements remain present.

For changes that affect RDP or Guacamole:

1. Use only an authorized server or Guacamole portal.
2. Confirm connecting, connected, reconnect, disconnect, logoff (RDP), and tab close states.
3. Confirm Windows credential/certificate dialogs remain native and Guacamole portals keep isolated WebView2 profiles.
4. Confirm disconnect and application shutdown release sessions, COM wrappers, timers, and event subscriptions.

Never commit production RDG files or credentials as test fixtures.

## Pull-request validation

Record only commands and runtime checks that actually ran, distinguishing local validations from remote CI runs. If no authorized RDP or Guacamole endpoint was available, state that limitation explicitly.
