using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace PRDC;

/// <summary>
/// Fonte única de verdade para registro, identidade, localização lógica e ciclo de vida
/// das sessões (<see cref="RdpSession"/>) no PRDC.
/// </summary>
internal sealed class SessionManager : IDisposable
{
    private readonly Dictionary<XElement, RdpSession> _sessionsByServer = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Guid, RdpSession> _sessionsById = new();
    private bool _disposed;

    public int Count => _sessionsByServer.Count;

    public IReadOnlyCollection<RdpSession> Sessions => _sessionsByServer.Values;

    public int ActiveSessionCount => _sessionsByServer.Values.Count(IsSessionActive);

    public RdpSession GetOrCreate(IConnectionSource source, RdgNode server, out bool created)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(server);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_sessionsByServer.TryGetValue(server.Element, out RdpSession? existing))
        {
            existing.DisplayName = server.Name;
            if (existing.Context is not null && existing.Context.SourceId == source.Id)
            {
                existing.Context.SourceDisplayName = source.DisplayName;
            }

            created = false;
            return existing;
        }

        RdpSession session = source.GuacamoleReferences.TryGetValue(server.Element, out GuacamoleConnectionReference? reference)
            ? new RdpSession(server.Element, server.Name, reference, source.Id)
            : new RdpSession(server.Element, server.Name);

        SessionContext context = new(
            source.Id,
            source.DisplayName,
            server.Element,
            session);
        session.Context = context;

        if (_sessionsById.ContainsKey(context.SessionId))
        {
            session.Dispose();
            throw new InvalidOperationException($"Identificador de sessão duplicado: {context.SessionId}.");
        }

        _sessionsByServer.Add(server.Element, session);
        _sessionsById.Add(context.SessionId, session);
        created = true;
        return session;
    }

    public bool TryGetByServer(XElement serverElement, out RdpSession? session)
    {
        ArgumentNullException.ThrowIfNull(serverElement);
        return _sessionsByServer.TryGetValue(serverElement, out session);
    }

    public RdpSession? GetByServer(XElement serverElement)
    {
        ArgumentNullException.ThrowIfNull(serverElement);
        return _sessionsByServer.GetValueOrDefault(serverElement);
    }

    public bool TryGetById(Guid sessionId, out RdpSession? session)
    {
        if (sessionId == Guid.Empty)
        {
            session = null;
            return false;
        }

        return _sessionsById.TryGetValue(sessionId, out session);
    }

    public bool Contains(RdpSession? session)
    {
        if (session is null)
        {
            return false;
        }

        return _sessionsByServer.TryGetValue(session.ServerElement, out RdpSession? registered)
            && ReferenceEquals(registered, session);
    }

    public RdpSession? FindByHost(object? hostSender)
    {
        if (hostSender is null)
        {
            return null;
        }

        return _sessionsByServer.Values.FirstOrDefault(candidate => candidate.OwnsHost(hostSender));
    }

    public IReadOnlyList<RdpSession> GetBySource(Guid sourceId)
    {
        return _sessionsByServer.Values
            .Where(session => session.Context?.SourceId == sourceId)
            .ToArray();
    }

    public IReadOnlyList<RdpSession> GetBySubtree(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return _sessionsByServer.Values
            .Where(session => ReferenceEquals(session.ServerElement, element)
                || session.ServerElement.Ancestors().Any(ancestor => ReferenceEquals(ancestor, element)))
            .ToArray();
    }

    public bool HasActiveSessions()
    {
        return _sessionsByServer.Values.Any(IsSessionActive);
    }

    public bool HasActiveSessionsForSource(Guid sourceId)
    {
        return _sessionsByServer.Values.Any(session => session.Context?.SourceId == sourceId && IsSessionActive(session));
    }

    public bool HasSessionsForSource(Guid sourceId)
    {
        return _sessionsByServer.Values.Any(session => session.Context?.SourceId == sourceId);
    }

    public bool HasConnectedThumbnailSessions()
    {
        return _sessionsByServer.Values.Any(candidate => candidate.SupportsThumbnail && IsSessionConnected(candidate));
    }

    public static bool IsSessionActive(RdpSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.ConnectionState is
            RdpConnectionState.Connecting or RdpConnectionState.Connected or RdpConnectionState.LoggedIn;
    }

    public static bool IsSessionConnected(RdpSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.ConnectionState is RdpConnectionState.Connected or RdpConnectionState.LoggedIn;
    }

    public void SyncSourceDisplayNames(IEnumerable<IConnectionSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        IReadOnlyList<IConnectionSource> sourceList = sources as IReadOnlyList<IConnectionSource> ?? sources.ToArray();

        foreach (RdpSession session in _sessionsByServer.Values)
        {
            SyncSourceDisplayName(session, sourceList);
        }
    }

    public static void SyncSourceDisplayName(RdpSession session, IEnumerable<IConnectionSource> sources)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sources);

        if (session.Context is null)
        {
            return;
        }

        IConnectionSource? source = sources.FirstOrDefault(s => s.Id == session.Context.SourceId);
        if (source is not null && !string.Equals(session.Context.SourceDisplayName, source.DisplayName, StringComparison.Ordinal))
        {
            session.Context.SourceDisplayName = source.DisplayName;
        }
    }

    public static string GetQualifiedSessionTitle(RdpSession session, IEnumerable<IConnectionSource> sources)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sources);

        string? sourceDisplayName = null;
        if (session.Context is not null)
        {
            IConnectionSource? source = sources.FirstOrDefault(s => s.Id == session.Context.SourceId);
            sourceDisplayName = source?.DisplayName ?? session.Context.SourceDisplayName;
        }

        if (!string.IsNullOrWhiteSpace(sourceDisplayName))
        {
            string sourceName = Path.GetFileNameWithoutExtension(sourceDisplayName);
            if (string.IsNullOrWhiteSpace(sourceName))
            {
                sourceName = sourceDisplayName;
            }

            return $"[{sourceName}] {session.DisplayName}";
        }

        return session.DisplayName;
    }

    public void DisconnectAllActive(Action<RdpSession, Exception>? onDisconnectError = null)
    {
        foreach (RdpSession session in _sessionsByServer.Values.Where(IsSessionActive).ToArray())
        {
            TryDisconnect(session, onDisconnectError);
        }
    }

    public bool CloseSession(
        RdpSession session,
        Action<RdpSession>? beforeDispose = null,
        Action<RdpSession, Exception>? onDisconnectError = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!Contains(session))
        {
            return false;
        }

        if (IsSessionActive(session))
        {
            TryDisconnect(session, onDisconnectError);
        }

        _sessionsByServer.Remove(session.ServerElement);
        if (session.Context is not null)
        {
            _sessionsById.Remove(session.Context.SessionId);
        }

        try
        {
            beforeDispose?.Invoke(session);
        }
        finally
        {
            session.Dispose();
        }

        return true;
    }

    public IReadOnlyList<RdpSession> CloseSessionsForSource(
        Guid sourceId,
        Action<RdpSession>? beforeDispose = null,
        Action<RdpSession, Exception>? onDisconnectError = null)
    {
        IReadOnlyList<RdpSession> sessions = GetBySource(sourceId);
        foreach (RdpSession session in sessions)
        {
            CloseSession(session, beforeDispose, onDisconnectError);
        }

        return sessions;
    }

    public IReadOnlyList<RdpSession> CloseSessionsForSubtree(
        XElement element,
        Action<RdpSession>? beforeDispose = null,
        Action<RdpSession, Exception>? onDisconnectError = null)
    {
        IReadOnlyList<RdpSession> sessions = GetBySubtree(element);
        foreach (RdpSession session in sessions)
        {
            CloseSession(session, beforeDispose, onDisconnectError);
        }

        return sessions;
    }

    public IReadOnlyList<RdpSession> CloseAll(
        Action<RdpSession>? beforeDispose = null,
        Action<RdpSession, Exception>? onDisconnectError = null)
    {
        RdpSession[] sessions = _sessionsByServer.Values.ToArray();
        foreach (RdpSession session in sessions)
        {
            CloseSession(session, beforeDispose, onDisconnectError);
        }

        _sessionsByServer.Clear();
        _sessionsById.Clear();
        return sessions;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseAll();
    }

    private static void TryDisconnect(RdpSession session, Action<RdpSession, Exception>? onDisconnectError)
    {
        try
        {
            session.Disconnect();
        }
        catch (Exception exception) when (
            exception is COMException
                or InvalidComObjectException
                or TargetInvocationException
                or ObjectDisposedException
                or InvalidOperationException)
        {
            onDisconnectError?.Invoke(session, exception);
        }
    }
}
