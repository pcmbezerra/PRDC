using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace PRDC.MultiWindowPoC;

internal static class AutomatedPoCRunner
{
    public static int Run(int stressTransfersPerTechnology, string? jsonOutPath)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, threadScope: false);

        int exitCode = 1;
        Exception? fatalError = null;
        AutomatedPoCReport? report = null;

        using RunnerApplicationContext context = new(
            async () =>
            {
                try
                {
                    report = await ExecuteSuiteAsync(stressTransfersPerTechnology);
                    exitCode = report.OverallPassed ? 0 : 2;
                }
                catch (Exception ex)
                {
                    fatalError = ex;
                    exitCode = 3;
                }
            });

        Application.Run(context);

        if (fatalError is not null)
        {
            Console.Error.WriteLine($"[FATAL] Falha na execução automatizada da PoC: {fatalError}");
            return exitCode;
        }

        if (report is not null)
        {
            PrintSummary(report);

            if (!string.IsNullOrWhiteSpace(jsonOutPath))
            {
                string fullPath = Path.GetFullPath(jsonOutPath);
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(
                    report,
                    new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(fullPath, json);
                Console.WriteLine($"[INFO] Relatório JSON salvo em: {fullPath}");
            }
        }

        return exitCode;
    }

    private static async Task<AutomatedPoCReport> ExecuteSuiteAsync(int stressTransfers)
    {
        List<CheckResult> checks = [];
        List<ResourceSnapshot> timeline = [];
        Dictionary<string, object?> metrics = [];
        HashSet<int> trackedBrowserPids = [];

        string tempRunRoot = Path.Combine(Path.GetTempPath(), "PRDC.MultiWindowPoC", $"run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRunRoot);

        string webView2RuntimeVersion = "unavailable";
        try
        {
            webView2RuntimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (Exception ex)
        {
            webView2RuntimeVersion = $"error: {ex.Message}";
        }

        string[] monitors = Screen.AllScreens
            .Select((s, idx) =>
            {
                (uint dx, uint dy) = NativeMethods.GetMonitorEffectiveDpi(s);
                return $"Monitor{idx + 1}: {s.DeviceName} Bounds={s.Bounds.Width}x{s.Bounds.Height}@({s.Bounds.X},{s.Bounds.Y}) Primary={s.Primary} EffectiveDpi={dx}x{dy}";
            })
            .ToArray();

        string rdpClsid = "unavailable";
        SessionTransferCoordinator coordinator = new();
        PocWebView2EnvironmentPool envPool = new(tempRunRoot);

        timeline.Add(ResourceSnapshot.Capture("baseline_start", trackedBrowserPids));

        SessionWindowForm? primaryForm = null;
        SessionWindowForm? secondaryForm = null;
        SessionContainer? rdpContainer = null;
        SessionContainer? wvPortalAContainer = null;
        SessionContainer? wvPortalBContainer = null;

        await using LocalWebSocketTestServer testServer = new();
        testServer.Start();

        try
        {
            primaryForm = new SessionWindowForm("Primary", isPrimary: true, coordinator, initialSize: new Size(820, 560))
            {
                Location = new Point(40, 40)
            };
            secondaryForm = new SessionWindowForm("Secondary", isPrimary: false, coordinator, primaryForm, initialSize: new Size(1040, 680))
            {
                Location = new Point(120, 80)
            };

            primaryForm.Show();
            secondaryForm.Show();
            await PumpMessagesAsync(150);

            metrics["primaryInitialDpi"] = primaryForm.DeviceDpi;
            metrics["secondaryInitialDpi"] = secondaryForm.DeviceDpi;
            metrics["detectedMonitorCount"] = Screen.AllScreens.Length;

            // =========================================================================
            // BLOCO 1: RDP ActiveX (mstscax.dll real via AxHost, sem endpoint remoto)
            // =========================================================================
            PocRdpHost rdpHost = PocRdpHost.Create();
            rdpClsid = $"{rdpHost.ActiveXClassName} ({rdpHost.ActiveXClsid})";
            rdpContainer = new SessionContainer("RDP-Local-OCX", rdpHost);
            primaryForm.AttachNewSession(rdpContainer);
            rdpHost.ConfigureLocalTestProperties("poc-rdp-local.invalid");
            await PumpMessagesAsync(150);

            object? rdpOcxBefore = rdpHost.OcxInstance;
            Guid rdpSessionIdBefore = rdpContainer.SessionId;
            HandleIdentitySnapshot rdpInitialSnap = rdpContainer.CaptureIdentitySnapshot();
            metrics["rdpInitialChildWindows"] = rdpInitialSnap.NativeChildWindows.Select(c => $"{c.ClassName}:0x{c.Handle:X}").ToArray();

            checks.Add(new CheckResult(
                "RDP_OcxInstantiated",
                rdpOcxBefore is not null && rdpInitialSnap.NativeHostHandle != 0 && rdpHost.CreateSinkCount == 1,
                $"CLSID={rdpClsid}, Handle=0x{rdpInitialSnap.NativeHostHandle:X}, ChildHwnds={rdpInitialSnap.NativeChildWindows.Count}, CreateSink={rdpHost.CreateSinkCount}"));

            // 1.1 Transferência Primary -> Secondary -> Primary (DirectAdd)
            Size rdpSizePrimary = rdpHost.ClientSize;
            TransferResult rdpToSec = coordinator.Transfer(rdpContainer, primaryForm, secondaryForm, ReparentStrategy.DirectAddToTargetTab);
            await PumpMessagesAsync(100);
            Size rdpSizeSecondary = rdpHost.ClientSize;
            Form? rdpFormOnSec = rdpHost.FindForm();
            bool rdpFocusedOnSec = secondaryForm.ContainsFocus || rdpHost.Focused || rdpHost.ContainsFocus;

            TransferResult rdpBackToPri = coordinator.Transfer(rdpContainer, secondaryForm, primaryForm, ReparentStrategy.DirectAddToTargetTab);
            await PumpMessagesAsync(80);

            bool rdpRoundTripOk = rdpToSec.Succeeded
                && rdpBackToPri.Succeeded
                && rdpToSec.ContainerHandlePreserved
                && rdpToSec.NativeHostHandlePreserved
                && rdpToSec.NativeChildHandlesPreserved
                && rdpToSec.SinkPreserved
                && rdpBackToPri.ContainerHandlePreserved
                && rdpBackToPri.NativeHostHandlePreserved
                && rdpBackToPri.NativeChildHandlesPreserved
                && rdpBackToPri.SinkPreserved
                && ReferenceEquals(rdpOcxBefore, rdpHost.OcxInstance)
                && rdpContainer.SessionId == rdpSessionIdBefore
                && rdpHost.OnDisconnectedCount == 0
                && string.Equals(rdpHost.ReadConfiguredServer(), "poc-rdp-local.invalid", StringComparison.Ordinal)
                && ReferenceEquals(rdpFormOnSec, secondaryForm);

            checks.Add(new CheckResult(
                "RDP_RoundTrip_DirectAdd",
                rdpRoundTripOk,
                $"ToSec={rdpToSec.ElapsedMilliseconds}ms (Root=0x{rdpToSec.After.RootWindowHandle:X}), BackToPri={rdpBackToPri.ElapsedMilliseconds}ms, HwndDestroyed={rdpHost.HandleDestroyedCount}, DetachSink={rdpHost.DetachSinkCount}, ChildHwndsPreserved={rdpToSec.NativeChildHandlesPreserved && rdpBackToPri.NativeChildHandlesPreserved}"));

            // 1.2 Comparação empírica: RemoveThenAdd (trânsito pelo ParkingWindow)
            TransferResult rdpRemoveThenAdd = coordinator.Transfer(rdpContainer, primaryForm, secondaryForm, ReparentStrategy.RemoveThenAddToTargetTab);
            await PumpMessagesAsync(80);
            checks.Add(new CheckResult(
                "RDP_Compare_RemoveThenAdd",
                rdpRemoveThenAdd.Succeeded && rdpRemoveThenAdd.ContainerHandlePreserved && rdpRemoveThenAdd.NativeHostHandlePreserved && rdpRemoveThenAdd.NativeChildHandlesPreserved && rdpRemoveThenAdd.SinkPreserved,
                $"RemoveThenAdd HwndPreserved={rdpRemoveThenAdd.NativeHostHandlePreserved}, ChildPreserved={rdpRemoveThenAdd.NativeChildHandlesPreserved}, SinkPreserved={rdpRemoveThenAdd.SinkPreserved}, HwndDestroyed={rdpHost.HandleDestroyedCount}, DetachSink={rdpHost.DetachSinkCount}"));

            // 1.3 Resize dinâmico e foco após reparenting
            bool rdpResized = rdpSizeSecondary.Width > rdpSizePrimary.Width && rdpSizeSecondary.Height > rdpSizePrimary.Height && rdpHost.SizeChangedCount >= 2;
            checks.Add(new CheckResult(
                "RDP_DynamicResize_And_Focus",
                rdpResized && ReferenceEquals(rdpHost.FindForm(), secondaryForm),
                $"PrimarySize={rdpSizePrimary.Width}x{rdpSizePrimary.Height}, SecondarySize={rdpSizeSecondary.Width}x{rdpSizeSecondary.Height}, SizeChangedCount={rdpHost.SizeChangedCount}, FocusFlag={rdpFocusedOnSec}"));

            // 1.4 Rollback controlado (falha injetada ao mover Secondary -> Primary)
            TransferResult rdpRollback = coordinator.Transfer(
                rdpContainer,
                secondaryForm,
                primaryForm,
                ReparentStrategy.DirectAddToTargetTab,
                injectFailureAfterReparent: true);
            await PumpMessagesAsync(60);

            bool rdpRollbackOk = !rdpRollback.Succeeded
                && rdpRollback.RolledBack
                && !rdpContainer.IsDisposed
                && !rdpHost.IsDisposed
                && ReferenceEquals(rdpContainer.FindForm(), secondaryForm)
                && secondaryForm.GetHostedSessions().Contains(rdpContainer)
                && !primaryForm.GetHostedSessions().Contains(rdpContainer)
                && rdpRollback.ContainerHandlePreserved
                && rdpRollback.NativeHostHandlePreserved
                && rdpRollback.SinkPreserved;

            checks.Add(new CheckResult(
                "RDP_Rollback_OnTransferFailure",
                rdpRollbackOk,
                $"RolledBack={rdpRollback.RolledBack}, StillInSecondary={ReferenceEquals(rdpContainer.FindForm(), secondaryForm)}, PrimaryTabs={primaryForm.SessionTabs.TabPages.Count}, HwndPreserved={rdpRollback.NativeHostHandlePreserved}"));

            // 1.5 Stress: 100 transferências consecutivas RDP
            timeline.Add(ResourceSnapshot.Capture("rdp_before_stress", trackedBrowserPids));
            List<double> rdpLatencies = new(stressTransfers);
            int rdpStressFailures = 0;
            SessionWindowForm rdpCurrent = secondaryForm;
            SessionWindowForm rdpOther = primaryForm;

            for (int i = 0; i < stressTransfers; i++)
            {
                TransferResult tr = coordinator.Transfer(rdpContainer, rdpCurrent, rdpOther, ReparentStrategy.DirectAddToTargetTab, focusTarget: (i % 10 == 0));
                rdpLatencies.Add(tr.ElapsedMilliseconds);

                if (!tr.Succeeded
                    || !tr.ContainerHandlePreserved
                    || !tr.NativeHostHandlePreserved
                    || !tr.NativeChildHandlesPreserved
                    || !tr.SinkPreserved
                    || !ReferenceEquals(rdpOcxBefore, rdpHost.OcxInstance))
                {
                    rdpStressFailures++;
                }

                (rdpCurrent, rdpOther) = (rdpOther, rdpCurrent);
                if (i % 5 == 0)
                {
                    Application.DoEvents();
                }
            }

            await PumpMessagesAsync(100);
            timeline.Add(ResourceSnapshot.Capture("rdp_after_stress", trackedBrowserPids));

            rdpLatencies.Sort();
            double rdpP50 = Percentile(rdpLatencies, 0.50);
            double rdpP95 = Percentile(rdpLatencies, 0.95);
            double rdpMax = rdpLatencies[^1];
            metrics["rdpStressLatencyMs"] = new { p50 = rdpP50, p95 = rdpP95, max = rdpMax };

            checks.Add(new CheckResult(
                $"RDP_Stress_{stressTransfers}_Transfers",
                rdpStressFailures == 0 && rdpHost.HandleDestroyedCount == 0 && rdpHost.DetachSinkCount == 0 && rdpHost.OnDisconnectedCount == 0,
                $"Falhas={rdpStressFailures}/{stressTransfers}, HandleDestroyed={rdpHost.HandleDestroyedCount}, DetachSink={rdpHost.DetachSinkCount}, OnDisconnected={rdpHost.OnDisconnectedCount}, P50={rdpP50:F2}ms, P95={rdpP95:F2}ms, Max={rdpMax:F2}ms"));

            // 1.6 Fechamento seguro da janela secundária devolvendo sessão RDP
            using (SessionWindowForm tempSecondary = new("TempSecondary-RDP", isPrimary: false, coordinator, primaryForm, new Size(900, 600)))
            {
                tempSecondary.Location = new Point(160, 120);
                tempSecondary.Show();
                await PumpMessagesAsync(60);

                if (ReferenceEquals(rdpContainer.FindForm(), secondaryForm))
                {
                    coordinator.Transfer(rdpContainer, secondaryForm, tempSecondary);
                }
                else
                {
                    coordinator.Transfer(rdpContainer, primaryForm, tempSecondary);
                }

                await PumpMessagesAsync(60);
                tempSecondary.Close();
                await PumpMessagesAsync(80);

                bool rdpSafeCloseOk = tempSecondary.IsDisposed
                    && !rdpContainer.IsDisposed
                    && !rdpHost.IsDisposed
                    && ReferenceEquals(rdpContainer.FindForm(), primaryForm)
                    && primaryForm.GetHostedSessions().Contains(rdpContainer)
                    && rdpHost.HandleDestroyedCount == 0
                    && rdpHost.DetachSinkCount == 0;

                checks.Add(new CheckResult(
                    "RDP_SafeClose_SecondaryReturnsToPrimary",
                    rdpSafeCloseOk,
                    $"SecondaryDisposed={tempSecondary.IsDisposed}, ContainerAlive={!rdpContainer.IsDisposed}, ReturnedToPrimary={ReferenceEquals(rdpContainer.FindForm(), primaryForm)}, HandleDestroyed={rdpHost.HandleDestroyedCount}"));
            }

            // =========================================================================
            // BLOCO 2: WebView2 Guacamole (Runtime real + WebSocket local + 2 portais)
            // =========================================================================
            Guid portalAId = Guid.NewGuid();
            Guid portalBId = Guid.NewGuid();

            PocWebView2Host wvHostA = new(envPool, portalAId, "PortalA");
            PocWebView2Host wvHostB = new(envPool, portalBId, "PortalB");

            wvPortalAContainer = new SessionContainer("Guac-PortalA", wvHostA);
            wvPortalBContainer = new SessionContainer("Guac-PortalB", wvHostB);

            primaryForm.AttachNewSession(wvPortalAContainer);
            await wvHostA.InitializeAndNavigateAsync(testServer.GetPortalPageUri("PortalA"));
            if (wvHostA.BrowserProcessId is int pidA)
            {
                trackedBrowserPids.Add(pidA);
            }

            primaryForm.AttachNewSession(wvPortalBContainer);
            await wvHostB.InitializeAndNavigateAsync(testServer.GetPortalPageUri("PortalB"));
            if (wvHostB.BrowserProcessId is int pidB)
            {
                trackedBrowserPids.Add(pidB);
            }

            // Aguarda ambos os WebSockets abrirem e trocarem handshake.
            JsonElement stateABefore = await WaitForWebSocketOpenAsync(wvHostA);
            JsonElement stateBBefore = await WaitForWebSocketOpenAsync(wvHostB);

            string pageIdA = stateABefore.GetProperty("pageInstanceId").GetString()!;
            double timeOriginA = stateABefore.GetProperty("timeOrigin").GetDouble();
            string wsIdA = stateABefore.GetProperty("wsConnectionId").GetString()!;
            int navStartABefore = wvHostA.NavigationStartingCount;
            CoreWebView2 coreABefore = wvHostA.CoreWebView2!;
            int browserPidABefore = wvHostA.BrowserProcessId!.Value;

            string pageIdB = stateBBefore.GetProperty("pageInstanceId").GetString()!;
            double timeOriginB = stateBBefore.GetProperty("timeOrigin").GetDouble();
            string wsIdB = stateBBefore.GetProperty("wsConnectionId").GetString()!;
            int navStartBBefore = wvHostB.NavigationStartingCount;
            CoreWebView2 coreBBefore = wvHostB.CoreWebView2!;
            int browserPidBBefore = wvHostB.BrowserProcessId!.Value;

            // 2.1 Isolamento estrito entre dois portais antes das transferências
            bool isolationBeforeOk = browserPidABefore != browserPidBBefore
                && stateABefore.GetProperty("localStorageMarker").GetString() == "PortalA"
                && stateBBefore.GetProperty("localStorageMarker").GetString() == "PortalB"
                && stateABefore.GetProperty("cookie").GetString()!.Contains("TOKEN_PortalA", StringComparison.Ordinal)
                && !stateABefore.GetProperty("cookie").GetString()!.Contains("TOKEN_PortalB", StringComparison.Ordinal)
                && stateBBefore.GetProperty("cookie").GetString()!.Contains("TOKEN_PortalB", StringComparison.Ordinal)
                && !stateBBefore.GetProperty("cookie").GetString()!.Contains("TOKEN_PortalA", StringComparison.Ordinal);

            checks.Add(new CheckResult(
                "WV2_PortalIsolation_BeforeTransfers",
                isolationBeforeOk,
                $"PortalA PID={browserPidABefore} cookie={stateABefore.GetProperty("cookie").GetString()}; PortalB PID={browserPidBBefore} cookie={stateBBefore.GetProperty("cookie").GetString()}"));

            // 2.2 Diagnóstico crítico: sincronização de posição da janela secundária ao mover Form após reparenting de ancestral
            int widthPrimaryA = stateABefore.GetProperty("innerWidth").GetInt32();
            int heightPrimaryA = stateABefore.GetProperty("innerHeight").GetInt32();

            wvHostA.SyncOwnerFormMoveToController = false;
            TransferResult wvAToSec = coordinator.Transfer(wvPortalAContainer, primaryForm, secondaryForm);
            await PumpMessagesAsync(200);

            JsonElement stateAOnSecBeforeMove = await ReadPageStateAsync(wvHostA);
            int screenXBeforeNativeMove = stateAOnSecBeforeMove.GetProperty("screenX").GetInt32();
            int screenYBeforeNativeMove = stateAOnSecBeforeMove.GetProperty("screenY").GetInt32();

            secondaryForm.Location = new Point(secondaryForm.Location.X + 140, secondaryForm.Location.Y + 70);
            await PumpMessagesAsync(200);

            JsonElement stateAOnSecAfterNativeMove = await ReadPageStateAsync(wvHostA);
            int screenXAfterNativeMove = stateAOnSecAfterNativeMove.GetProperty("screenX").GetInt32();
            int screenYAfterNativeMove = stateAOnSecAfterNativeMove.GetProperty("screenY").GetInt32();
            bool nativeAutoTrackedMove = screenXAfterNativeMove != screenXBeforeNativeMove || screenYAfterNativeMove != screenYBeforeNativeMove;

            // Agora ativa sincronização pública sem reflexão (OnParentChanged + OnLocationChanged no WebView2)
            wvHostA.SyncOwnerFormMoveToController = true;
            wvHostA.NotifyAncestorWindowChanged();
            await PumpMessagesAsync(150);
            JsonElement stateAAfterManualSync = await ReadPageStateAsync(wvHostA);
            int screenXAfterSync = stateAAfterManualSync.GetProperty("screenX").GetInt32();
            int screenYAfterSync = stateAAfterManualSync.GetProperty("screenY").GetInt32();

            secondaryForm.Location = new Point(secondaryForm.Location.X + 80, secondaryForm.Location.Y + 40);
            await PumpMessagesAsync(200);
            JsonElement stateAAfterSyncedMove = await ReadPageStateAsync(wvHostA);
            int screenXAfterSyncedMove = stateAAfterSyncedMove.GetProperty("screenX").GetInt32();
            int screenYAfterSyncedMove = stateAAfterSyncedMove.GetProperty("screenY").GetInt32();
            bool syncedMoveUpdated = screenXAfterSyncedMove != screenXAfterSync || screenYAfterSyncedMove != screenYAfterSync;

            metrics["wv2WindowMoveTracking"] = new
            {
                usesPrivateReflection = false,
                nativeWithoutRebindUpdatedScreenXY = nativeAutoTrackedMove,
                beforeNativeMove = new { x = screenXBeforeNativeMove, y = screenYBeforeNativeMove },
                afterNativeMove = new { x = screenXAfterNativeMove, y = screenYAfterNativeMove },
                afterExplicitSync = new { x = screenXAfterSync, y = screenYAfterSync },
                afterSyncedMove = new { x = screenXAfterSyncedMove, y = screenYAfterSyncedMove },
                controllerPositionSyncCount = wvHostA.ControllerPositionSyncCount
            };

            checks.Add(new CheckResult(
                "WV2_TopLevelMove_PositionSync_NoReflection",
                syncedMoveUpdated || nativeAutoTrackedMove,
                $"UsesReflection=False; NativeWithoutRebindUpdated={nativeAutoTrackedMove} ({screenXBeforeNativeMove},{screenYBeforeNativeMove}->{screenXAfterNativeMove},{screenYAfterNativeMove}); WithPublicOnParentChanged+OnLocationChanged={syncedMoveUpdated} ({screenXAfterSync},{screenYAfterSync}->{screenXAfterSyncedMove},{screenYAfterSyncedMove})"));

            // 2.3 Resize dinâmico + foco + entrada no WebView2 após reparenting
            int widthSecondaryA = stateAAfterSyncedMove.GetProperty("innerWidth").GetInt32();
            int heightSecondaryA = stateAAfterSyncedMove.GetProperty("innerHeight").GetInt32();
            int resizeCountA = stateAAfterSyncedMove.GetProperty("resizeCount").GetInt32();

            secondaryForm.Activate();
            wvPortalAContainer.FocusSessionHost();
            await PumpMessagesAsync(120);
            _ = await wvHostA.ExecuteScriptAsync("window.__pocSetInput('rfc007-verified')");
            await PumpMessagesAsync(80);
            JsonElement stateAFocus = await ReadPageStateAsync(wvHostA);

            bool wvResizeAndInputOk = widthSecondaryA > widthPrimaryA
                && heightSecondaryA > heightPrimaryA
                && resizeCountA >= 1
                && stateAFocus.GetProperty("activeElementId").GetString() == "pocInput"
                && stateAFocus.GetProperty("inputValue").GetString() == "rfc007-verified"
                && stateAFocus.GetProperty("keyEvents").GetInt32() >= 1;

            checks.Add(new CheckResult(
                "WV2_DynamicResize_And_Input_AfterReparent",
                wvResizeAndInputOk,
                $"Viewport {widthPrimaryA}x{heightPrimaryA} -> {widthSecondaryA}x{heightSecondaryA} (resizes={resizeCountA}), activeEl={stateAFocus.GetProperty("activeElementId").GetString()}, input={stateAFocus.GetProperty("inputValue").GetString()}, keyEvents={stateAFocus.GetProperty("keyEvents").GetInt32()}"));

            // 2.4 Rollback controlado WebView2
            TransferResult wvRollback = coordinator.Transfer(
                wvPortalAContainer,
                secondaryForm,
                primaryForm,
                ReparentStrategy.DirectAddToTargetTab,
                injectFailureAfterReparent: true);
            await PumpMessagesAsync(100);
            JsonElement stateAAfterRollback = await ReadPageStateAsync(wvHostA);

            bool wvRollbackOk = !wvRollback.Succeeded
                && wvRollback.RolledBack
                && ReferenceEquals(wvPortalAContainer.FindForm(), secondaryForm)
                && wvRollback.ContainerHandlePreserved
                && wvRollback.NativeHostHandlePreserved
                && wvRollback.BrowserProcessPreserved
                && stateAAfterRollback.GetProperty("pageInstanceId").GetString() == pageIdA
                && stateAAfterRollback.GetProperty("wsConnectionId").GetString() == wsIdA
                && stateAAfterRollback.GetProperty("wsCloseCount").GetInt32() == 0;

            checks.Add(new CheckResult(
                "WV2_Rollback_OnTransferFailure",
                wvRollbackOk,
                $"RolledBack={wvRollback.RolledBack}, SamePage={stateAAfterRollback.GetProperty("pageInstanceId").GetString() == pageIdA}, SameWs={stateAAfterRollback.GetProperty("wsConnectionId").GetString() == wsIdA}, WsCloses={stateAAfterRollback.GetProperty("wsCloseCount").GetInt32()}"));

            // 2.5 Stress: 100 transferências consecutivas para PortalA e 100 para PortalB
            timeline.Add(ResourceSnapshot.Capture("wv2_before_stress", trackedBrowserPids));

            (int failuresA, List<double> latA) = await RunWebViewStressAsync(coordinator, wvPortalAContainer, secondaryForm, primaryForm, stressTransfers, coreABefore, browserPidABefore);
            (int failuresB, List<double> latB) = await RunWebViewStressAsync(coordinator, wvPortalBContainer, primaryForm, secondaryForm, stressTransfers, coreBBefore, browserPidBBefore);

            await PumpMessagesAsync(300); // Permite múltiplos heartbeats WebSocket pós-stress
            timeline.Add(ResourceSnapshot.Capture("wv2_after_stress", trackedBrowserPids));

            JsonElement stateAAfterStress = await ReadPageStateAsync(wvHostA);
            JsonElement stateBAfterStress = await ReadPageStateAsync(wvHostB);

            PortalSocketMetrics srvMetricsA = testServer.GetPortalMetrics("PortalA");
            PortalSocketMetrics srvMetricsB = testServer.GetPortalMetrics("PortalB");

            int wsMsgsABeforeWait = stateAAfterStress.GetProperty("wsMessages").GetInt32();
            int wsMsgsBBeforeWait = stateBAfterStress.GetProperty("wsMessages").GetInt32();
            await PumpMessagesAsync(300);
            JsonElement stateAFinalHeartbeat = await ReadPageStateAsync(wvHostA);
            JsonElement stateBFinalHeartbeat = await ReadPageStateAsync(wvHostB);
            int wsMsgsAAfterWait = stateAFinalHeartbeat.GetProperty("wsMessages").GetInt32();
            int wsMsgsBAfterWait = stateBFinalHeartbeat.GetProperty("wsMessages").GetInt32();

            latA.Sort();
            latB.Sort();
            metrics["wv2PortalAStressLatencyMs"] = new { p50 = Percentile(latA, 0.50), p95 = Percentile(latA, 0.95), max = latA[^1] };
            metrics["wv2PortalBStressLatencyMs"] = new { p50 = Percentile(latB, 0.50), p95 = Percentile(latB, 0.95), max = latB[^1] };

            bool portalAIntact = failuresA == 0
                && wvHostA.WebViewHandleDestroyedCount == 0
                && wvHostA.NavigationStartingCount == navStartABefore
                && wvHostA.ProcessFailedCount == 0
                && ReferenceEquals(coreABefore, wvHostA.CoreWebView2)
                && wvHostA.BrowserProcessId == browserPidABefore
                && stateAFinalHeartbeat.GetProperty("pageInstanceId").GetString() == pageIdA
                && Math.Abs(stateAFinalHeartbeat.GetProperty("timeOrigin").GetDouble() - timeOriginA) < 0.001
                && stateAFinalHeartbeat.GetProperty("wsOpen").GetBoolean()
                && stateAFinalHeartbeat.GetProperty("wsConnectionId").GetString() == wsIdA
                && stateAFinalHeartbeat.GetProperty("wsCloseCount").GetInt32() == 0
                && srvMetricsA.TotalAcceptedConnections == 1
                && srvMetricsA.TotalClosedConnections == 0
                && wsMsgsAAfterWait > wsMsgsABeforeWait;

            bool portalBIntact = failuresB == 0
                && wvHostB.WebViewHandleDestroyedCount == 0
                && wvHostB.NavigationStartingCount == navStartBBefore
                && wvHostB.ProcessFailedCount == 0
                && ReferenceEquals(coreBBefore, wvHostB.CoreWebView2)
                && wvHostB.BrowserProcessId == browserPidBBefore
                && stateBFinalHeartbeat.GetProperty("pageInstanceId").GetString() == pageIdB
                && Math.Abs(stateBFinalHeartbeat.GetProperty("timeOrigin").GetDouble() - timeOriginB) < 0.001
                && stateBFinalHeartbeat.GetProperty("wsOpen").GetBoolean()
                && stateBFinalHeartbeat.GetProperty("wsConnectionId").GetString() == wsIdB
                && stateBFinalHeartbeat.GetProperty("wsCloseCount").GetInt32() == 0
                && srvMetricsB.TotalAcceptedConnections == 1
                && srvMetricsB.TotalClosedConnections == 0
                && wsMsgsBAfterWait > wsMsgsBBeforeWait;

            checks.Add(new CheckResult(
                $"WV2_Stress_{stressTransfers}_Transfers_PortalA",
                portalAIntact,
                $"Falhas={failuresA}/{stressTransfers}, HandleDestroyed={wvHostA.WebViewHandleDestroyedCount}, NavStarts={wvHostA.NavigationStartingCount} (baseline={navStartABefore}), ProcFailed={wvHostA.ProcessFailedCount}, WsAccepted={srvMetricsA.TotalAcceptedConnections}, WsClosed={srvMetricsA.TotalClosedConnections}, WsMsgs={wsMsgsABeforeWait}->{wsMsgsAAfterWait}, P50={Percentile(latA, 0.50):F2}ms, P95={Percentile(latA, 0.95):F2}ms"));

            checks.Add(new CheckResult(
                $"WV2_Stress_{stressTransfers}_Transfers_PortalB",
                portalBIntact,
                $"Falhas={failuresB}/{stressTransfers}, HandleDestroyed={wvHostB.WebViewHandleDestroyedCount}, NavStarts={wvHostB.NavigationStartingCount} (baseline={navStartBBefore}), ProcFailed={wvHostB.ProcessFailedCount}, WsAccepted={srvMetricsB.TotalAcceptedConnections}, WsClosed={srvMetricsB.TotalClosedConnections}, WsMsgs={wsMsgsBBeforeWait}->{wsMsgsBAfterWait}, P50={Percentile(latB, 0.50):F2}ms, P95={Percentile(latB, 0.95):F2}ms"));

            bool isolationAfterOk = stateAFinalHeartbeat.GetProperty("localStorageMarker").GetString() == "PortalA"
                && stateBFinalHeartbeat.GetProperty("localStorageMarker").GetString() == "PortalB"
                && stateAFinalHeartbeat.GetProperty("cookie").GetString()!.Contains("TOKEN_PortalA", StringComparison.Ordinal)
                && !stateAFinalHeartbeat.GetProperty("cookie").GetString()!.Contains("TOKEN_PortalB", StringComparison.Ordinal)
                && stateBFinalHeartbeat.GetProperty("cookie").GetString()!.Contains("TOKEN_PortalB", StringComparison.Ordinal)
                && !stateBFinalHeartbeat.GetProperty("cookie").GetString()!.Contains("TOKEN_PortalA", StringComparison.Ordinal)
                && wvHostA.BrowserProcessId != wvHostB.BrowserProcessId;

            checks.Add(new CheckResult(
                "WV2_PortalIsolation_AfterStress",
                isolationAfterOk,
                $"PortalA storage={stateAFinalHeartbeat.GetProperty("localStorageMarker").GetString()} cookie={stateAFinalHeartbeat.GetProperty("cookie").GetString()}; PortalB storage={stateBFinalHeartbeat.GetProperty("localStorageMarker").GetString()} cookie={stateBFinalHeartbeat.GetProperty("cookie").GetString()}"));

            // 2.6 Fechamento seguro de janela secundária devolvendo AMBOS os portais WebView2
            using (SessionWindowForm tempSecondaryWv = new("TempSecondary-WV2", isPrimary: false, coordinator, primaryForm, new Size(960, 640)))
            {
                tempSecondaryWv.Location = new Point(200, 140);
                tempSecondaryWv.Show();
                await PumpMessagesAsync(60);

                SessionWindowForm formOfA = (SessionWindowForm)wvPortalAContainer.FindForm()!;
                SessionWindowForm formOfB = (SessionWindowForm)wvPortalBContainer.FindForm()!;
                coordinator.Transfer(wvPortalAContainer, formOfA, tempSecondaryWv);
                coordinator.Transfer(wvPortalBContainer, formOfB, tempSecondaryWv);
                await PumpMessagesAsync(100);

                tempSecondaryWv.Close();
                await PumpMessagesAsync(150);

                JsonElement afterCloseA = await ReadPageStateAsync(wvHostA);
                JsonElement afterCloseB = await ReadPageStateAsync(wvHostB);

                bool wvSafeCloseOk = tempSecondaryWv.IsDisposed
                    && !wvPortalAContainer.IsDisposed
                    && !wvPortalBContainer.IsDisposed
                    && ReferenceEquals(wvPortalAContainer.FindForm(), primaryForm)
                    && ReferenceEquals(wvPortalBContainer.FindForm(), primaryForm)
                    && afterCloseA.GetProperty("pageInstanceId").GetString() == pageIdA
                    && afterCloseB.GetProperty("pageInstanceId").GetString() == pageIdB
                    && afterCloseA.GetProperty("wsOpen").GetBoolean()
                    && afterCloseB.GetProperty("wsOpen").GetBoolean()
                    && srvMetricsA.TotalAcceptedConnections == 1
                    && srvMetricsB.TotalAcceptedConnections == 1;

                checks.Add(new CheckResult(
                    "WV2_SafeClose_SecondaryReturnsBothPortals",
                    wvSafeCloseOk,
                    $"SecondaryDisposed={tempSecondaryWv.IsDisposed}, BothInPrimary={ReferenceEquals(wvPortalAContainer.FindForm(), primaryForm) && ReferenceEquals(wvPortalBContainer.FindForm(), primaryForm)}, SamePages={afterCloseA.GetProperty("pageInstanceId").GetString() == pageIdA && afterCloseB.GetProperty("pageInstanceId").GetString() == pageIdB}, WsStillSingleConn={srvMetricsA.TotalAcceptedConnections == 1 && srvMetricsB.TotalAcceptedConnections == 1}"));
            }

            // 2.7 Transferência real entre monitores físicos distintos (se >= 2 monitores disponíveis)
            if (Screen.AllScreens.Length >= 2)
            {
                Screen primaryScr = Screen.PrimaryScreen ?? Screen.AllScreens[0];
                Screen secondaryScr = Screen.AllScreens.First(s => !s.Primary);
                (uint dpiPriX, _) = NativeMethods.GetMonitorEffectiveDpi(primaryScr);
                (uint dpiSecX, _) = NativeMethods.GetMonitorEffectiveDpi(secondaryScr);

                secondaryForm.Location = new Point(secondaryScr.WorkingArea.Left + 40, secondaryScr.WorkingArea.Top + 40);
                await PumpMessagesAsync(200);

                Screen actualPriScr = Screen.FromControl(primaryForm);
                Screen actualSecScr = Screen.FromControl(secondaryForm);

                TransferResult rdpCrossMon = coordinator.Transfer(rdpContainer, (SessionWindowForm)rdpContainer.FindForm()!, secondaryForm);
                TransferResult wvCrossMon = coordinator.Transfer(wvPortalAContainer, (SessionWindowForm)wvPortalAContainer.FindForm()!, secondaryForm);
                await PumpMessagesAsync(200);

                JsonElement stateCrossMon = await ReadPageStateAsync(wvHostA);
                bool crossMonOk = !string.Equals(actualPriScr.DeviceName, actualSecScr.DeviceName, StringComparison.OrdinalIgnoreCase)
                    && rdpCrossMon.Succeeded
                    && rdpCrossMon.NativeHostHandlePreserved
                    && rdpCrossMon.SinkPreserved
                    && wvCrossMon.Succeeded
                    && wvCrossMon.NativeHostHandlePreserved
                    && wvCrossMon.BrowserProcessPreserved
                    && stateCrossMon.GetProperty("pageInstanceId").GetString() == pageIdA
                    && stateCrossMon.GetProperty("wsOpen").GetBoolean()
                    && srvMetricsA.TotalAcceptedConnections == 1;

                metrics["multiMonitor"] = new
                {
                    primaryDevice = actualPriScr.DeviceName,
                    primaryMonitorEffectiveDpi = dpiPriX,
                    primaryFormDeviceDpi = primaryForm.DeviceDpi,
                    secondaryDevice = actualSecScr.DeviceName,
                    secondaryMonitorEffectiveDpi = dpiSecX,
                    secondaryFormDeviceDpi = secondaryForm.DeviceDpi,
                    heterogeneousDpiDetected = dpiPriX != dpiSecX
                };

                checks.Add(new CheckResult(
                    "MultiMonitor_CrossDisplay_Transfer",
                    crossMonOk,
                    $"Primary={actualPriScr.DeviceName}(EffDPI={dpiPriX},FormDPI={primaryForm.DeviceDpi}), Secondary={actualSecScr.DeviceName}(EffDPI={dpiSecX},FormDPI={secondaryForm.DeviceDpi}), HeterogeneousDpi={dpiPriX != dpiSecX}, RDP+WV2Preserved={crossMonOk}"));
            }
        }
        finally
        {
            // Teardown completo para medir liberação de handles, memória e processos WebView2
            if (secondaryForm is not null && !secondaryForm.IsDisposed)
            {
                secondaryForm.AllowDisposeHostedSessionsOnClose = true;
                secondaryForm.Close();
                secondaryForm.Dispose();
            }

            if (primaryForm is not null && !primaryForm.IsDisposed)
            {
                primaryForm.AllowDisposeHostedSessionsOnClose = true;
                primaryForm.Close();
                primaryForm.Dispose();
            }

            wvPortalAContainer?.Dispose();
            wvPortalBContainer?.Dispose();
            rdpContainer?.Dispose();
            envPool.Clear();

            await PumpMessagesAsync(200);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            // Aguarda encerramento dos processos msedgewebview2.exe criados pela PoC (até 6s)
            Stopwatch waitBrowserExit = Stopwatch.StartNew();
            while (waitBrowserExit.Elapsed < TimeSpan.FromSeconds(6))
            {
                ResourceSnapshot probe = ResourceSnapshot.Capture("probe", trackedBrowserPids);
                if (probe.ActiveTrackedWebView2BrowserProcesses == 0)
                {
                    break;
                }

                await PumpMessagesAsync(150);
            }

            timeline.Add(ResourceSnapshot.Capture("after_teardown_and_gc", trackedBrowserPids));
        }

        // Verifica encerramento de processos WebView2 e limpeza de %TEMP%
        ResourceSnapshot finalRes = timeline[^1];
        ResourceSnapshot beforeRdpStress = timeline.FirstOrDefault(t => t.Label == "rdp_before_stress") ?? timeline[0];
        ResourceSnapshot afterRdpStress = timeline.FirstOrDefault(t => t.Label == "rdp_after_stress") ?? timeline[^1];
        ResourceSnapshot beforeWvStress = timeline.FirstOrDefault(t => t.Label == "wv2_before_stress") ?? timeline[0];
        ResourceSnapshot afterWvStress = timeline.FirstOrDefault(t => t.Label == "wv2_after_stress") ?? timeline[^1];

        int rdpGdiDelta = (int)afterRdpStress.GdiObjectCount - (int)beforeRdpStress.GdiObjectCount;
        int rdpUserDelta = (int)afterRdpStress.UserObjectCount - (int)beforeRdpStress.UserObjectCount;
        int wvGdiDelta = (int)afterWvStress.GdiObjectCount - (int)beforeWvStress.GdiObjectCount;
        int wvUserDelta = (int)afterWvStress.UserObjectCount - (int)beforeWvStress.UserObjectCount;

        metrics["resourceDeltas"] = new
        {
            rdpStressGdiDelta = rdpGdiDelta,
            rdpStressUserDelta = rdpUserDelta,
            rdpStressHandleDelta = afterRdpStress.ProcessHandleCount - beforeRdpStress.ProcessHandleCount,
            wv2StressGdiDelta = wvGdiDelta,
            wv2StressUserDelta = wvUserDelta,
            wv2StressHandleDelta = afterWvStress.ProcessHandleCount - beforeWvStress.ProcessHandleCount,
            finalAliveTrackedWebView2Browsers = finalRes.ActiveTrackedWebView2BrowserProcesses
        };

        // Limpa diretório temporário de perfis WebView2 da PoC (com retry curto para lock de arquivo do Edge)
        bool tempCleaned = TryDeleteDirectoryWithRetry(tempRunRoot, maxAttempts: 10, delayMs: 250);
        // Remove pasta pai se estiver vazia
        string tempParent = Path.GetDirectoryName(tempRunRoot)!;
        if (Directory.Exists(tempParent) && !Directory.EnumerateFileSystemEntries(tempParent).Any())
        {
            TryDeleteDirectoryWithRetry(tempParent, maxAttempts: 3, delayMs: 100);
        }

        checks.Add(new CheckResult(
            "Resources_Handles_WebView2Processes_And_TempCleanup",
            finalRes.ActiveTrackedWebView2BrowserProcesses == 0 && tempCleaned && Math.Abs(rdpGdiDelta) < 25 && Math.Abs(rdpUserDelta) < 25 && Math.Abs(wvGdiDelta) < 40 && Math.Abs(wvUserDelta) < 40,
            $"AliveTrackedWV2Browsers={finalRes.ActiveTrackedWebView2BrowserProcesses}, TempCleaned={tempCleaned}, RDPDelta(GDI={rdpGdiDelta},USER={rdpUserDelta}), WV2Delta(GDI={wvGdiDelta},USER={wvUserDelta}), FinalMem(WS={finalRes.WorkingSetMb}MB,Priv={finalRes.PrivateMemoryMb}MB,GC={finalRes.ManagedHeapMb}MB)"));

        bool overallPassed = checks.All(c => c.Passed);

        return new AutomatedPoCReport(
            ExecutedAtUtc: DateTimeOffset.UtcNow,
            OsVersion: Environment.OSVersion.VersionString,
            DotNetVersion: Environment.Version.ToString(),
            HighDpiMode: Application.HighDpiMode.ToString(),
            DetectedMonitors: monitors,
            WebView2RuntimeVersion: webView2RuntimeVersion,
            RdpActiveXClsid: rdpClsid,
            StressTransfersPerTechnology: stressTransfers,
            OverallPassed: overallPassed,
            Checks: checks,
            ResourceTimeline: timeline,
            Metrics: metrics);
    }

    private static async Task<(int Failures, List<double> Latencies)> RunWebViewStressAsync(
        SessionTransferCoordinator coordinator,
        SessionContainer container,
        SessionWindowForm initialForm,
        SessionWindowForm alternateForm,
        int count,
        CoreWebView2 expectedCore,
        int expectedBrowserPid)
    {
        List<double> latencies = new(count);
        int failures = 0;
        SessionWindowForm current = initialForm;
        SessionWindowForm other = alternateForm;

        for (int i = 0; i < count; i++)
        {
            TransferResult tr = coordinator.Transfer(
                container,
                current,
                other,
                ReparentStrategy.DirectAddToTargetTab,
                focusTarget: (i % 10 == 0));

            latencies.Add(tr.ElapsedMilliseconds);

            if (!tr.Succeeded
                || !tr.ContainerHandlePreserved
                || !tr.NativeHostHandlePreserved
                || !tr.BrowserProcessPreserved
                || !ReferenceEquals(expectedCore, container.WebViewHost!.CoreWebView2)
                || container.WebViewHost.BrowserProcessId != expectedBrowserPid)
            {
                failures++;
            }

            (current, other) = (other, current);

            if (i % 5 == 0)
            {
                Application.DoEvents();
            }
        }

        await PumpMessagesAsync(50);
        return (failures, latencies);
    }

    private static async Task<JsonElement> WaitForWebSocketOpenAsync(PocWebView2Host host)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            JsonElement state = await ReadPageStateAsync(host);
            if (state.GetProperty("wsOpen").GetBoolean()
                && !string.IsNullOrEmpty(state.GetProperty("wsConnectionId").GetString())
                && state.GetProperty("wsMessages").GetInt32() >= 1)
            {
                return state;
            }

            await PumpMessagesAsync(60);
        }

        throw new TimeoutException($"WebSocket local não estabilizou no portal {host.PortalLabel}.");
    }

    private static async Task<JsonElement> ReadPageStateAsync(PocWebView2Host host)
    {
        string raw = await host.ExecuteScriptAsync("JSON.stringify(window.__pocState())");
        // ExecuteScriptAsync retorna uma string JSON escapada contendo o JSON de JSON.stringify.
        string innerJson = JsonSerializer.Deserialize<string>(raw)
            ?? throw new InvalidOperationException("Estado JS retornou nulo.");
        using JsonDocument doc = JsonDocument.Parse(innerJson);
        return doc.RootElement.Clone();
    }

    private static async Task PumpMessagesAsync(int milliseconds)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            await Task.Delay(15);
        }

        Application.DoEvents();
    }

    private static bool TryDeleteDirectoryWithRetry(string path, int maxAttempts, int delayMs)
    {
        if (!Directory.Exists(path))
        {
            return true;
        }

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return !Directory.Exists(path);
            }
            catch
            {
                Thread.Sleep(delayMs);
            }
        }

        return !Directory.Exists(path);
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return 0;
        }

        int index = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    private static void PrintSummary(AutomatedPoCReport report)
    {
        Console.WriteLine("=================================================================");
        Console.WriteLine("PRDC — RFC-007 — FASE 0A — PoC MULTI-WINDOW (RESULTADO --auto)");
        Console.WriteLine("=================================================================");
        Console.WriteLine($"OS: {report.OsVersion} | .NET: {report.DotNetVersion} | HighDpiMode: {report.HighDpiMode}");
        Console.WriteLine($"WebView2 Runtime: {report.WebView2RuntimeVersion}");
        Console.WriteLine($"RDP ActiveX: {report.RdpActiveXClsid}");
        Console.WriteLine($"Monitores detectados: {report.DetectedMonitors.Count}");
        foreach (string mon in report.DetectedMonitors)
        {
            Console.WriteLine($"  - {mon}");
        }

        Console.WriteLine();
        foreach (CheckResult check in report.Checks)
        {
            string tag = check.Passed ? "[PASS]" : "[FAIL]";
            Console.WriteLine($"{tag} {check.Name}: {check.Details}");
        }

        Console.WriteLine();
        Console.WriteLine("Linha do tempo de recursos:");
        foreach (ResourceSnapshot r in report.ResourceTimeline)
        {
            Console.WriteLine($"  - {r.Label,-24} Handles={r.ProcessHandleCount,4} GDI={r.GdiObjectCount,4} USER={r.UserObjectCount,4} WS={r.WorkingSetMb,6:F2}MB Priv={r.PrivateMemoryMb,6:F2}MB GC={r.ManagedHeapMb,5:F2}MB WV2Browsers={r.ActiveTrackedWebView2BrowserProcesses}");
        }

        Console.WriteLine();
        Console.WriteLine($"VEREDICTO LOCAL (--auto): {(report.OverallPassed ? "APROVADO" : "REPROVADO")} ({report.Checks.Count(c => c.Passed)}/{report.Checks.Count} checks)");
    }

    private sealed class RunnerApplicationContext : ApplicationContext
    {
        private readonly Func<Task> _work;
        private readonly System.Windows.Forms.Timer _kickoff = new() { Interval = 10 };

        public RunnerApplicationContext(Func<Task> work)
        {
            _work = work;
            _kickoff.Tick += OnKickoffTick;
            _kickoff.Start();
        }

        private async void OnKickoffTick(object? sender, EventArgs e)
        {
            _kickoff.Stop();
            _kickoff.Dispose();
            try
            {
                await _work();
            }
            finally
            {
                ExitThread();
            }
        }
    }
}
