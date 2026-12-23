using System;
using System.Collections.Generic;
using QuickFix;
using QuickFix.Store;

namespace UnitTests;

/// <summary>
/// Memory stores of which the first ones to be closed fail to close, each with an exception of its own. Whichever
/// session is released first, the others are released after a failure.
/// </summary>
internal sealed class FailingCloseStoreFactory(int failures = 1) : IMessageStoreFactory
{
    private int Failures { get; } = failures;

    /// <summary>The failures, in the order in which they were thrown.</summary>
    public List<Exception> Thrown { get; } = [];

    public List<Store> Stores { get; } = [];

    public IMessageStore Create(SessionID sessionId)
    {
        var store = new Store(this);
        Stores.Add(store);
        return store;
    }

    internal sealed class Store(FailingCloseStoreFactory owner) : MemoryStore
    {
        public bool Closed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            // Never from the finalizer.
            if (disposing && owner.Thrown.Count < owner.Failures)
            {
                var failure = new InvalidOperationException($"store close {owner.Thrown.Count + 1} failed");
                owner.Thrown.Add(failure);
                throw failure;
            }

            Closed |= disposing;
            base.Dispose(disposing);
        }
    }
}
