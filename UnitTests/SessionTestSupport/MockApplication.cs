using System;

namespace UnitTests.SessionTestSupport;

public class MockApplication : QuickFix.IApplication
{
    public Exception? FromAppException { get; set; }
    public Exception? FromAdminException { get; set; }

    /// <summary>Runs once, inside the next FromApp, before it throws or returns.</summary>
    public Action? DuringNextFromApp { get; set; }

    public int FromAppCount { get; private set; }
    public Exception? ToAppException { get; set; }
    public Exception? ToAdminException { get; set; }

    public void ToAdmin(QuickFix.Message message, QuickFix.SessionID sessionId)
    {
        if (ToAdminException is not null)
            throw ToAdminException;
    }

    public void FromAdmin(QuickFix.Message message, QuickFix.SessionID sessionId)
    {
        if (FromAdminException is not null)
            throw FromAdminException;
    }

    public void ToApp(QuickFix.Message message, QuickFix.SessionID sessionId)
    {
        if (ToAppException is not null)
            throw ToAppException;
    }

    public void FromApp(QuickFix.Message message, QuickFix.SessionID sessionId)
    {
        FromAppCount++;
        Action? during = DuringNextFromApp;
        DuringNextFromApp = null;
        during?.Invoke();
        if (FromAppException is not null)
            throw FromAppException;
    }

    public void OnCreate(QuickFix.SessionID sessionId) { }

    public void OnLogout(QuickFix.SessionID sessionId) { }

    public void OnLogon(QuickFix.SessionID sessionId) { }
}
