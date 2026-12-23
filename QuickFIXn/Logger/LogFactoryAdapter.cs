using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace QuickFix.Logger;

/// <summary>
/// Wraps the legacy (pre-v1.14) ILogFactory interface so that it can
/// be used as an IQuickFixLoggerFactory.
/// </summary>
internal class LogFactoryAdapter : IQuickFixLoggerFactory, IDisposable
{
    private readonly ILogFactory _logFactory;
    private readonly object _dictionaryLock = new();
    private readonly Dictionary<SessionID, ILogger> _loggers = new();
    private readonly Lazy<ILogger> _nonSessionLogger;

    internal LogFactoryAdapter(ILogFactory logFactory)
    {
        _logFactory = logFactory;
        _nonSessionLogger = new Lazy<ILogger>(() => new LogAdapter(_logFactory.CreateNonSessionLog()));
    }

    public ILogger CreateSessionLogger(SessionID sessionId)
    {
        lock (_dictionaryLock)
        {
            if (!_loggers.TryGetValue(sessionId, out var logger))
            {
                logger = new LogAdapter(_logFactory.Create(sessionId));
                _loggers.Add(sessionId, logger);
            }

            return logger;
        }
    }

    // FP Enhancement: 2026-12-23 — for an acceptor that releases the logger of a session it could not create.
    internal bool HasSessionLogger(SessionID sessionId)
    {
        lock (_dictionaryLock)
            return _loggers.ContainsKey(sessionId);
    }

    internal void ReleaseSessionLogger(SessionID sessionId)
    {
        ILogger? logger;
        lock (_dictionaryLock)
            _loggers.Remove(sessionId, out logger);

        try { (logger as IDisposable)?.Dispose(); }
        catch { /* as in Dispose below */ }
    }

    public ILogger CreateNonSessionLogger<T>() => _nonSessionLogger.Value;

    public void Dispose()
    {
        lock (_dictionaryLock)
        {
            foreach (var (_, logger) in _loggers)
            {
                if (logger is IDisposable disposable)
                {
                    try
                    {
                        disposable.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        try
        {
            if (_nonSessionLogger.IsValueCreated && _nonSessionLogger.Value is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        catch
        {
        }
    }
}
