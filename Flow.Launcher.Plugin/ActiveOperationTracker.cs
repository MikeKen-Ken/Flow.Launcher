using System;
using System.Threading;

namespace Flow.Launcher.Plugin
{
    /// <summary>
    /// Lightweight process-wide tracker for background plugin operations that should defer silent app restarts.
    /// </summary>
    public static class ActiveOperationTracker
    {
        private static int _activeOperations;

        /// <summary>
        /// Gets a value indicating whether any tracked plugin operation is currently in progress.
        /// </summary>
        public static bool HasActiveOperations => Volatile.Read(ref _activeOperations) > 0;

        /// <summary>
        /// Marks an operation as active until the returned scope is disposed.
        /// </summary>
        /// <returns>An <see cref="IDisposable"/> scope that decrements the active operation count when disposed.</returns>
        public static IDisposable BeginOperation()
        {
            Interlocked.Increment(ref _activeOperations);
            return new OperationScope();
        }

        private sealed class OperationScope : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref _activeOperations);
                }
            }
        }
    }
}
