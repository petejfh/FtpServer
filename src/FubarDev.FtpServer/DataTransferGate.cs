// <copyright file="DataTransferGate.cs" company="Fubar Development Junker">
// Copyright (c) Fubar Development Junker. All rights reserved.
// </copyright>

using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using FubarDev.FtpServer.ServerCommands;

namespace FubarDev.FtpServer
{
    /// <summary>
    /// Tracks the data transfers (<see cref="DataConnectionServerCommand"/>) that a connection has queued or is running,
    /// so that the command dispatcher can wait for them to finish before running filesystem commands.
    /// </summary>
    internal sealed class DataTransferGate
    {
        private readonly object _lock = new object();
        private int _count;
        private TaskCompletionSource<bool> _idle = CreateCompleted();

        /// <summary>
        /// Gets the number of transfers that are queued or running.
        /// </summary>
        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _count;
                }
            }
        }

        /// <summary>
        /// Decides whether a command may run while a data transfer is in progress.
        /// Only commands that control the transfer or the connection itself may.
        /// </summary>
        /// <param name="command">The command.</param>
        /// <returns><see langword="true"/> if the command does not need to wait for the transfer.</returns>
        public static bool IsAllowedDuringTransfer(FtpCommand command)
        {
            if (command == null)
            {
                throw new ArgumentNullException(nameof(command));
            }

            if (string.Equals(command.Name, "ABOR", StringComparison.OrdinalIgnoreCase)
                || string.Equals(command.Name, "QUIT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(command.Name, "NOOP", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // STAT without an argument only reports the connection status. With an argument it lists the filesystem.
            return string.Equals(command.Name, "STAT", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(command.Argument);
        }

        /// <summary>
        /// Registers a transfer. Must be called before the transfer can be started.
        /// </summary>
        public void Begin()
        {
            lock (_lock)
            {
                if (_count++ == 0)
                {
                    _idle = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }

        /// <summary>
        /// Registers the end of a transfer (successful, failed or cancelled).
        /// </summary>
        public void End()
        {
            lock (_lock)
            {
                if (_count > 0 && --_count == 0)
                {
                    _idle.TrySetResult(true);
                }
            }
        }

        /// <summary>
        /// Waits until no transfer is queued or running.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The task.</returns>
        public Task WaitIdleAsync(CancellationToken cancellationToken)
        {
            Task idle;
            lock (_lock)
            {
                if (_count == 0)
                {
                    return Task.CompletedTask;
                }

                idle = _idle.Task;
            }

            return idle.WaitAsync(cancellationToken);
        }

        private static TaskCompletionSource<bool> CreateCompleted()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.SetResult(true);
            return tcs;
        }

        /// <summary>
        /// A server command writer that registers data transfers with the <see cref="DataTransferGate"/> when they are queued.
        /// </summary>
        internal sealed class TrackingWriter : ChannelWriter<IServerCommand>
        {
            private readonly ChannelWriter<IServerCommand> _inner;
            private readonly DataTransferGate _gate;

            public TrackingWriter(ChannelWriter<IServerCommand> inner, DataTransferGate gate)
            {
                _inner = inner;
                _gate = gate;
            }

            public override bool TryWrite(IServerCommand item)
            {
                if (!(item is DataConnectionServerCommand))
                {
                    return _inner.TryWrite(item);
                }

                // Registered before the item is visible to the reader, so that End() can never run before Begin().
                _gate.Begin();
                if (_inner.TryWrite(item))
                {
                    return true;
                }

                _gate.End();
                return false;
            }

            public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
            {
                return _inner.WaitToWriteAsync(cancellationToken);
            }

            public override async ValueTask WriteAsync(IServerCommand item, CancellationToken cancellationToken = default)
            {
                if (!(item is DataConnectionServerCommand))
                {
                    await _inner.WriteAsync(item, cancellationToken).ConfigureAwait(false);
                    return;
                }

                _gate.Begin();
                try
                {
                    await _inner.WriteAsync(item, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    _gate.End();
                    throw;
                }
            }

            public override bool TryComplete(Exception? error = null)
            {
                return _inner.TryComplete(error);
            }
        }
    }
}
