// <copyright file="DataTransferGateTests.cs" company="Fubar Development Junker">
// Copyright (c) Fubar Development Junker. All rights reserved.
// </copyright>

using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using FubarDev.FtpServer.ServerCommands;

using Xunit;

namespace FubarDev.FtpServer.Tests
{
    public class DataTransferGateTests
    {
        private static DataConnectionServerCommand Transfer() =>
            new DataConnectionServerCommand((c, ct) => Task.FromResult<IFtpResponse?>(null), new FtpCommand("STOR", "f"));

        [Theory]
        [InlineData("ABOR", "", true)]
        [InlineData("abor", "", true)]
        [InlineData("QUIT", "", true)]
        [InlineData("NOOP", "", true)]
        [InlineData("STAT", "", true)]
        [InlineData("stat", null, true)]
        [InlineData("STAT", "/some/dir", false)]
        [InlineData("SIZE", "f", false)]
        [InlineData("MKD", "d", false)]
        [InlineData("DELE", "f", false)]
        [InlineData("RNFR", "f", false)]
        [InlineData("LIST", "", false)]
        [InlineData("RETR", "f", false)]
        [InlineData("MLST", "f", false)]
        public void OnlyTransferAndConnectionControlCommandsMayRunDuringATransfer(string name, string? argument, bool allowed)
        {
            Assert.Equal(allowed, DataTransferGate.IsAllowedDuringTransfer(new FtpCommand(name, argument)));
        }

        [Fact]
        public async Task WaitIdle_CompletesImmediatelyWhenNoTransferIsRunning()
        {
            var gate = new DataTransferGate();
            await gate.WaitIdleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }

        [Fact]
        public async Task WaitIdle_WaitsForEveryTransferToEnd()
        {
            var gate = new DataTransferGate();
            gate.Begin();
            gate.Begin();

            var waiting = gate.WaitIdleAsync(CancellationToken.None);
            await Task.Delay(50);
            Assert.False(waiting.IsCompleted);

            gate.End();
            await Task.Delay(50);
            Assert.False(waiting.IsCompleted);

            gate.End();
            await waiting.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, gate.Count);
        }

        [Fact]
        public async Task WaitIdle_HonoursCancellation()
        {
            var gate = new DataTransferGate();
            gate.Begin();

            using var cts = new CancellationTokenSource(50);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.WaitIdleAsync(cts.Token));
        }

        [Fact]
        public void End_WithoutBegin_DoesNotGoNegative()
        {
            var gate = new DataTransferGate();
            gate.End();
            Assert.Equal(0, gate.Count);
        }

        [Fact]
        public async Task Writer_CountsATransferBeforeTheReaderCanSeeIt()
        {
            var gate = new DataTransferGate();
            var channel = Channel.CreateBounded<IServerCommand>(3);
            var writer = new DataTransferGate.TrackingWriter(channel.Writer, gate);

            await writer.WriteAsync(Transfer());

            Assert.Equal(1, gate.Count);
            Assert.True(channel.Reader.TryRead(out _));
            Assert.Equal(1, gate.Count);   // still running until the executor calls End()
        }

        [Fact]
        public async Task Writer_DoesNotCountOtherServerCommands()
        {
            var gate = new DataTransferGate();
            var channel = Channel.CreateBounded<IServerCommand>(3);
            var writer = new DataTransferGate.TrackingWriter(channel.Writer, gate);

            await writer.WriteAsync(new CloseConnectionServerCommand());
            Assert.True(writer.TryWrite(new CloseConnectionServerCommand()));

            Assert.Equal(0, gate.Count);
        }

        [Fact]
        public void Writer_RollsBackWhenTheChannelIsFull()
        {
            var gate = new DataTransferGate();
            var channel = Channel.CreateBounded<IServerCommand>(1);
            var writer = new DataTransferGate.TrackingWriter(channel.Writer, gate);

            Assert.True(writer.TryWrite(Transfer()));
            Assert.False(writer.TryWrite(Transfer()));

            Assert.Equal(1, gate.Count);
        }

        [Fact]
        public async Task Writer_RollsBackWhenTheWriteFails()
        {
            var gate = new DataTransferGate();
            var channel = Channel.CreateBounded<IServerCommand>(3);
            var writer = new DataTransferGate.TrackingWriter(channel.Writer, gate);
            channel.Writer.Complete();

            await Assert.ThrowsAnyAsync<ChannelClosedException>(async () => await writer.WriteAsync(Transfer()));

            Assert.Equal(0, gate.Count);
        }

        [Fact]
        public async Task PipelinedFilesystemCommand_WaitsUntilTheQueuedTransferHasFinished()
        {
            // Mirrors the dispatcher: the transfer is queued (counted), then a pipelined SIZE arrives at once.
            var gate = new DataTransferGate();
            var channel = Channel.CreateBounded<IServerCommand>(3);
            var writer = new DataTransferGate.TrackingWriter(channel.Writer, gate);

            await writer.WriteAsync(Transfer());

            var sizeCommand = new FtpCommand("SIZE", "f");
            var sizeRan = false;
            var dispatch = Task.Run(async () =>
            {
                if (!DataTransferGate.IsAllowedDuringTransfer(sizeCommand))
                {
                    await gate.WaitIdleAsync(CancellationToken.None);
                }

                sizeRan = true;
            });

            await Task.Delay(100);
            Assert.False(sizeRan);

            // ABOR is never held back.
            Assert.True(DataTransferGate.IsAllowedDuringTransfer(new FtpCommand("ABOR", null)));

            Assert.True(channel.Reader.TryRead(out _));
            gate.End();                               // transfer finished

            await dispatch.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(sizeRan);
        }
    }
}
