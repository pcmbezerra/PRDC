using System.ComponentModel;

namespace PRDC.MultiWindowPoC;

internal sealed class SessionContainer : UserControl
{
    public SessionContainer(string title, PocRdpHost rdpHost)
    {
        SessionId = Guid.NewGuid();
        Kind = PocSessionKind.RdpActiveX;
        Title = title;
        RdpHost = rdpHost;
        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(16, 20, 26);
        Controls.Add(rdpHost);
    }

    public SessionContainer(string title, PocWebView2Host webViewHost)
    {
        SessionId = Guid.NewGuid();
        Kind = PocSessionKind.WebView2Guacamole;
        PortalId = webViewHost.PortalId;
        Title = title;
        WebViewHost = webViewHost;
        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(16, 20, 26);
        Controls.Add(webViewHost);
    }

    public Guid SessionId { get; }
    public Guid? PortalId { get; }
    public PocSessionKind Kind { get; }
    public string Title { get; }
    public PocRdpHost? RdpHost { get; }
    public PocWebView2Host? WebViewHost { get; }

    public int HandleCreatedCount { get; private set; }
    public int HandleDestroyedCount { get; private set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int TransferCount { get; set; }

    public Control NativeHostControl => Kind == PocSessionKind.RdpActiveX
        ? (Control)RdpHost!
        : WebViewHost!.InnerWebView;

    public HandleIdentitySnapshot CaptureIdentitySnapshot()
    {
        IntPtr containerHwnd = IsHandleCreated ? Handle : IntPtr.Zero;
        IntPtr nativeHwnd = NativeHostControl.IsHandleCreated ? NativeHostControl.Handle : IntPtr.Zero;
        IntPtr rootHwnd = containerHwnd != IntPtr.Zero
            ? NativeMethods.GetAncestor(containerHwnd, NativeMethods.GaRoot)
            : IntPtr.Zero;

        IReadOnlyList<ChildWindowSnapshot> nativeChildren = NativeMethods.GetChildWindows(nativeHwnd);

        return new HandleIdentitySnapshot(
            ContainerHandle: containerHwnd.ToInt64(),
            ContainerHandleCreatedCount: HandleCreatedCount,
            ContainerHandleDestroyedCount: HandleDestroyedCount,
            NativeHostHandle: nativeHwnd.ToInt64(),
            NativeHostHandleCreatedCount: Kind == PocSessionKind.RdpActiveX
                ? RdpHost!.HandleCreatedCount
                : WebViewHost!.WebViewHandleCreatedCount,
            NativeHostHandleDestroyedCount: Kind == PocSessionKind.RdpActiveX
                ? RdpHost!.HandleDestroyedCount
                : WebViewHost!.WebViewHandleDestroyedCount,
            RootWindowHandle: rootHwnd.ToInt64(),
            NativeChildWindows: nativeChildren,
            WebView2BrowserProcessId: WebViewHost?.BrowserProcessId,
            RdpCreateSinkCount: RdpHost?.CreateSinkCount,
            RdpDetachSinkCount: RdpHost?.DetachSinkCount,
            RdpNativeConnectedState: RdpHost?.ReadNativeConnectedState());
    }

    public void NotifyReparented(Form? targetForm)
    {
        if (Kind == PocSessionKind.WebView2Guacamole)
        {
            WebViewHost!.OnReparentedToWindow(targetForm);
        }
        else if (Kind == PocSessionKind.RdpActiveX)
        {
            RdpHost!.RequestDynamicResize();
        }
    }

    public void FocusSessionHost()
    {
        if (Kind == PocSessionKind.WebView2Guacamole)
        {
            WebViewHost!.FocusWebView();
        }
        else
        {
            RdpHost!.Focus();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        HandleCreatedCount++;
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        HandleDestroyedCount++;
        base.OnHandleDestroyed(e);
    }
}
