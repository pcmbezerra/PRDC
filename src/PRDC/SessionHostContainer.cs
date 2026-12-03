using System;
using System.Windows.Forms;

namespace PRDC;

/// <summary>
/// Contêiner estável 1:1 responsável por deter o controle nativo da sessão
/// (<see cref="RdpClientHost"/> ou <see cref="GuacamoleSessionHost"/>),
/// desacoplando o ciclo de vida da sessão do ciclo de vida visual da <see cref="TabPage"/>.
/// </summary>
internal sealed class SessionHostContainer : UserControl
{
    private bool _disposed;

    public SessionHostContainer(RdpClientHost rdpHost)
    {
        ArgumentNullException.ThrowIfNull(rdpHost);

        Kind = SessionKind.NativeRdp;
        RdpHost = rdpHost;
        InitializeContainer();
        Controls.Add(rdpHost);
    }

    public SessionHostContainer(GuacamoleSessionHost guacamoleHost)
    {
        ArgumentNullException.ThrowIfNull(guacamoleHost);

        Kind = SessionKind.GuacamoleWeb;
        GuacamoleHost = guacamoleHost;
        InitializeContainer();
        Controls.Add(guacamoleHost);
    }

    public SessionKind Kind { get; }

    public RdpClientHost? RdpHost { get; private set; }

    public GuacamoleSessionHost? GuacamoleHost { get; }

    public Control HostControl => Kind == SessionKind.GuacamoleWeb
        ? GuacamoleHost!
        : RdpHost!;

    public TabPage? CurrentTabPage => Parent as TabPage;

    public bool IsHostDisposed => _disposed || IsDisposed || HostControl.IsDisposed;

    public bool OwnsHost(object? sender)
    {
        return Kind == SessionKind.GuacamoleWeb
            ? ReferenceEquals(GuacamoleHost, sender)
            : ReferenceEquals(RdpHost, sender);
    }

    public void AttachToTabPage(TabPage targetPage)
    {
        ArgumentNullException.ThrowIfNull(targetPage);
        ObjectDisposedException.ThrowIf(_disposed || IsDisposed, this);

        if (!ReferenceEquals(Parent, targetPage))
        {
            targetPage.Controls.Add(this);
        }

        Dock = DockStyle.Fill;
        PerformLayout();
        NotifyReparented(targetPage.FindForm());
    }

    public TabPage? DetachFromTabPage()
    {
        if (_disposed || IsDisposed)
        {
            return null;
        }

        if (Parent is TabPage currentPage)
        {
            currentPage.Controls.Remove(this);
            return currentPage;
        }

        Parent?.Controls.Remove(this);
        return null;
    }

    public void ReplaceRdpHost(RdpClientHost newHost)
    {
        ArgumentNullException.ThrowIfNull(newHost);
        ObjectDisposedException.ThrowIf(_disposed || IsDisposed, this);

        if (Kind != SessionKind.NativeRdp || RdpHost is null)
        {
            throw new InvalidOperationException("ReplaceRdpHost aplica-se apenas a sessões NativeRdp.");
        }

        RdpClientHost previous = RdpHost;
        Controls.Remove(previous);
        RdpHost = newHost;
        RdpHost.Dock = DockStyle.Fill;
        Controls.Add(RdpHost);
        previous.Dispose();
    }

    public void NotifyReparented(Form? ownerForm)
    {
        if (_disposed || IsDisposed)
        {
            return;
        }

        if (Kind == SessionKind.GuacamoleWeb)
        {
            GuacamoleHost?.NotifyHostWindowChanged(ownerForm);
        }
        else if (RdpHost is not null && !RdpHost.IsDisposed)
        {
            RdpHost.Invalidate();
        }
    }

    public void FocusHost()
    {
        if (_disposed || IsDisposed || HostControl.IsDisposed)
        {
            return;
        }

        HostControl.Focus();
    }

    public static void DisposeDetachedTabPage(TabPage? page)
    {
        if (page is null || page.IsDisposed)
        {
            return;
        }

        if (page.Controls.Count > 0)
        {
            throw new InvalidOperationException(
                "Não é permitido descartar uma TabPage visual que ainda hospeda um SessionHostContainer.");
        }

        page.Tag = null;
        page.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;

            // Desvincula do pai visual antes de descartar para evitar efeito colateral na TabPage.
            if (Parent is not null && !Parent.IsDisposed)
            {
                Parent.Controls.Remove(this);
            }

            if (Kind == SessionKind.GuacamoleWeb)
            {
                GuacamoleHost?.Dispose();
            }
            else
            {
                RdpHost?.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private void InitializeContainer()
    {
        Dock = DockStyle.Fill;
        Padding = Padding.Empty;
        Margin = Padding.Empty;
    }
}
