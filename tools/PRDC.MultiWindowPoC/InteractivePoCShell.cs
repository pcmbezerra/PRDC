using System.Diagnostics;

namespace PRDC.MultiWindowPoC;

internal static class InteractivePoCShell
{
    public static int Run()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "PRDC.MultiWindowPoC", $"interactive-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        SessionTransferCoordinator coordinator = new();
        PocWebView2EnvironmentPool envPool = new(tempRoot);
        Guid portalAId = Guid.NewGuid();
        Guid portalBId = Guid.NewGuid();
        HashSet<int> trackedPids = [];

        SessionWindowForm primary = new("Primary", isPrimary: true, coordinator, initialSize: new Size(1160, 740))
        {
            StartPosition = FormStartPosition.CenterScreen
        };

        SessionWindowForm? secondary = null;

        ToolStrip toolbar = new() { Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden };
        TextBox logBox = new()
        {
            Dock = DockStyle.Bottom,
            Height = 150,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(18, 22, 28),
            ForeColor = Color.FromArgb(220, 230, 240),
            Font = new Font("Consolas", 9f)
        };

        void AppendLog(string message)
        {
            if (logBox.IsDisposed)
            {
                return;
            }

            if (logBox.InvokeRequired)
            {
                logBox.BeginInvoke(() => AppendLog(message));
                return;
            }

            logBox.AppendText(message + Environment.NewLine);
        }

        SessionWindowForm EnsureSecondary()
        {
            if (secondary is null || secondary.IsDisposed)
            {
                secondary = new SessionWindowForm("Secondary", isPrimary: false, coordinator, primary, new Size(1160, 740))
                {
                    Location = new Point(primary.Location.X + 80, primary.Location.Y + 60)
                };
                secondary.DiagnosticEvent += AppendLog;
                secondary.Show(primary);
                AppendLog($"[UI] Janela secundária criada (DeviceDpi={secondary.DeviceDpi}).");
            }

            return secondary;
        }

        primary.DiagnosticEvent += AppendLog;

        ToolStripButton btnRdp = new("+ RDP Real");
        btnRdp.Click += (_, _) =>
        {
            string? host = PromptInput("Conectar RDP (endpoint autorizado)", "Hostname ou IP[:porta]:", string.Empty);
            if (string.IsNullOrWhiteSpace(host))
            {
                return;
            }

            string server = host.Trim();
            int port = 3389;
            int colon = server.LastIndexOf(':');
            if (colon > 0 && int.TryParse(server[(colon + 1)..], out int parsedPort))
            {
                port = parsedPort;
                server = server[..colon];
            }

            string? user = PromptInput("Usuário RDP (opcional, não será gravado em disco)", "Usuário (ou vazio):", string.Empty);

            try
            {
                PocRdpHost rdp = PocRdpHost.Create();
                rdp.DiagnosticEvent += AppendLog;
                SessionContainer container = new($"RDP: {server}", rdp);
                primary.AttachNewSession(container);
                rdp.ConnectTo(server, port, string.IsNullOrWhiteSpace(user) ? null : user);
                AppendLog($"[UI] Sessão RDP iniciada (SessionId={container.SessionId}, Handle=0x{rdp.Handle.ToInt64():X}).");
            }
            catch (Exception ex)
            {
                AppendLog($"[ERRO] Falha ao abrir RDP: {ex.Message}");
            }
        };

        async Task OpenGuacAsync(Guid portalId, string portalLabel)
        {
            string? url = PromptInput($"Abrir Guacamole ({portalLabel})", "URL do portal autorizado (https://...):", string.Empty);
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
            {
                return;
            }

            try
            {
                PocWebView2Host wv = new(envPool, portalId, portalLabel);
                wv.DiagnosticEvent += AppendLog;
                SessionContainer container = new($"{portalLabel}: {uri.Host}", wv);
                primary.AttachNewSession(container);
                await wv.InitializeAndNavigateAsync(uri);
                if (wv.BrowserProcessId is int pid)
                {
                    trackedPids.Add(pid);
                }

                AppendLog($"[UI] Sessão {portalLabel} iniciada (SessionId={container.SessionId}, PID={wv.BrowserProcessId}, Handle=0x{wv.InnerWebView.Handle.ToInt64():X}).");
            }
            catch (Exception ex)
            {
                AppendLog($"[ERRO] Falha ao abrir {portalLabel}: {ex.Message}");
            }
        }

        ToolStripButton btnGuacA = new("+ Guac Portal A");
        btnGuacA.Click += async (_, _) => await OpenGuacAsync(portalAId, "PortalA");

        ToolStripButton btnGuacB = new("+ Guac Portal B");
        btnGuacB.Click += async (_, _) => await OpenGuacAsync(portalBId, "PortalB");

        ToolStripButton btnDetach = new("Destacar -> Secundária");
        btnDetach.Click += (_, _) =>
        {
            SessionContainer? selected = primary.GetSelectedSession();
            if (selected is null)
            {
                AppendLog("[UI] Nenhuma aba selecionada na janela primária.");
                return;
            }

            SessionWindowForm sec = EnsureSecondary();
            TransferResult tr = coordinator.Transfer(selected, primary, sec);
            AppendLog($"[TRANSFER] {selected.Title}: Primary->Secondary ok={tr.Succeeded} ({tr.ElapsedMilliseconds}ms) HwndPreserved={tr.ContainerHandlePreserved && tr.NativeHostHandlePreserved} ChildPreserved={tr.NativeChildHandlesPreserved} SinkPreserved={tr.SinkPreserved} BrowserPreserved={tr.BrowserProcessPreserved}");
        };

        ToolStripButton btnReturn = new("Retornar -> Primária");
        btnReturn.Click += (_, _) =>
        {
            if (secondary is null || secondary.IsDisposed)
            {
                AppendLog("[UI] Janela secundária não está aberta.");
                return;
            }

            SessionContainer? selected = secondary.GetSelectedSession();
            if (selected is null)
            {
                AppendLog("[UI] Nenhuma aba selecionada na janela secundária.");
                return;
            }

            TransferResult tr = coordinator.Transfer(selected, secondary, primary);
            AppendLog($"[TRANSFER] {selected.Title}: Secondary->Primary ok={tr.Succeeded} ({tr.ElapsedMilliseconds}ms) HwndPreserved={tr.ContainerHandlePreserved && tr.NativeHostHandlePreserved} ChildPreserved={tr.NativeChildHandlesPreserved}");
        };

        ToolStripButton btnStress = new("Stress 100x (Aba Ativa)");
        btnStress.Click += async (_, _) =>
        {
            SessionContainer? active = primary.GetSelectedSession() ?? secondary?.GetSelectedSession();
            if (active is null)
            {
                AppendLog("[UI] Abra e selecione uma sessão antes de iniciar o stress de 100 transferências.");
                return;
            }

            SessionWindowForm sec = EnsureSecondary();
            SessionWindowForm current = ReferenceEquals(active.FindForm(), sec) ? sec : primary;
            SessionWindowForm other = ReferenceEquals(current, primary) ? sec : primary;

            ResourceSnapshot beforeRes = ResourceSnapshot.Capture("interactive_before_100", trackedPids);
            int failures = 0;
            Stopwatch sw = Stopwatch.StartNew();

            for (int i = 0; i < 100; i++)
            {
                TransferResult tr = coordinator.Transfer(active, current, other, focusTarget: (i == 99));
                if (!tr.Succeeded || !tr.ContainerHandlePreserved || !tr.NativeHostHandlePreserved || !tr.NativeChildHandlesPreserved || !tr.BrowserProcessPreserved || !tr.SinkPreserved)
                {
                    failures++;
                }

                (current, other) = (other, current);
                if (i % 5 == 0)
                {
                    Application.DoEvents();
                    await Task.Delay(10);
                }
            }

            sw.Stop();
            ResourceSnapshot afterRes = ResourceSnapshot.Capture("interactive_after_100", trackedPids);
            AppendLog($"[STRESS-100] '{active.Title}': falhas={failures}/100, tempo={sw.ElapsedMilliseconds}ms, GDI={beforeRes.GdiObjectCount}->{afterRes.GdiObjectCount}, USER={beforeRes.UserObjectCount}->{afterRes.UserObjectCount}, Handles={beforeRes.ProcessHandleCount}->{afterRes.ProcessHandleCount}, WS={beforeRes.WorkingSetMb}MB->{afterRes.WorkingSetMb}MB");
        };

        ToolStripButton btnRollback = new("Testar Rollback");
        btnRollback.Click += (_, _) =>
        {
            SessionContainer? active = primary.GetSelectedSession();
            if (active is null)
            {
                AppendLog("[UI] Selecione uma aba na janela primária para testar rollback.");
                return;
            }

            SessionWindowForm sec = EnsureSecondary();
            TransferResult tr = coordinator.Transfer(active, primary, sec, injectFailureAfterReparent: true);
            AppendLog($"[ROLLBACK] '{active.Title}': Succeeded={tr.Succeeded}, RolledBack={tr.RolledBack}, HwndPreserved={tr.ContainerHandlePreserved && tr.NativeHostHandlePreserved}, Erro='{tr.ErrorMessage}'");
        };

        ToolStripButton btnTelemetry = new("Snapshot Recursos/DPI");
        btnTelemetry.Click += (_, _) =>
        {
            ResourceSnapshot res = ResourceSnapshot.Capture("manual", trackedPids);
            AppendLog($"[TELEMETRY] Handles={res.ProcessHandleCount} GDI={res.GdiObjectCount} USER={res.UserObjectCount} WS={res.WorkingSetMb}MB Priv={res.PrivateMemoryMb}MB PrimaryDPI={primary.DeviceDpi} SecondaryDPI={(secondary is { IsDisposed: false } ? secondary.DeviceDpi.ToString() : "N/A")}");
        };

        toolbar.Items.AddRange([btnRdp, btnGuacA, btnGuacB, new ToolStripSeparator(), btnDetach, btnReturn, btnStress, btnRollback, new ToolStripSeparator(), btnTelemetry]);

        primary.Controls.Add(toolbar);
        primary.Controls.Add(logBox);
        toolbar.BringToFront();
        primary.SessionTabs.BringToFront();

        AppendLog($"[INIT] Modo interativo pronto (HighDpiMode={Application.HighDpiMode}, Monitores={Screen.AllScreens.Length}).");
        AppendLog("[INIT] Use os botões acima para validar endpoints RDP/Guacamole reais autorizados e múltiplos monitores/DPI.");

        primary.FormClosed += (_, _) =>
        {
            if (secondary is { IsDisposed: false })
            {
                secondary.AllowDisposeHostedSessionsOnClose = true;
                secondary.Close();
                secondary.Dispose();
            }

            envPool.Clear();
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Melhor esforço ao sair do modo interativo.
            }
        };

        Application.Run(primary);
        return 0;
    }

    private static string? PromptInput(string title, string label, string defaultValue)
    {
        using Form dialog = new()
        {
            Text = title,
            Width = 460,
            Height = 155,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false
        };

        Label lbl = new() { Left = 12, Top = 12, Width = 420, Text = label };
        TextBox tb = new() { Left = 12, Top = 36, Width = 420, Text = defaultValue };
        Button ok = new() { Text = "OK", Left = 272, Width = 75, Top = 74, DialogResult = DialogResult.OK };
        Button cancel = new() { Text = "Cancelar", Left = 357, Width = 75, Top = 74, DialogResult = DialogResult.Cancel };

        dialog.Controls.AddRange([lbl, tb, ok, cancel]);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;

        return dialog.ShowDialog() == DialogResult.OK ? tb.Text : null;
    }
}
