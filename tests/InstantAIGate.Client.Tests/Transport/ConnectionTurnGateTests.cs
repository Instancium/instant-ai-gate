namespace InstantAIGate.Client.Tests.Transport;

using System;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.Transport;
using Microsoft.AspNetCore.SignalR.Client;

/// <summary>
/// Unit tests for the connection-scoped streaming turn gate (TZ D2).
/// The mutual-exclusion property proved here is what guarantees that an error raised by a second
/// session cannot complete the first session's channel: the second turn cannot even subscribe to
/// ReceiveError until the first turn releases the slot. The end-to-end two-session scenario is
/// asserted at the GatewayChatClient level once the gate is wired into the client.
/// </summary>
public sealed class ConnectionTurnGateTests
{
    [Fact]
    public async Task AcquireAsync_SecondAcquire_WaitsUntilFirstLeaseDisposed()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new ConnectionTurnGate();
        IDisposable first = await gate.AcquireAsync(ct);

        Task<IDisposable> second = gate.AcquireAsync(ct);
        await AssertPendingAsync(second, ct);

        first.Dispose();
        IDisposable secondLease = await AwaitWithTimeoutAsync(second, ct);
        secondLease.Dispose();
    }

    [Fact]
    public async Task AcquireAsync_LeaseDisposeIsIdempotent_DoesNotOverRelease()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new ConnectionTurnGate();
        IDisposable first = await gate.AcquireAsync(ct);
        first.Dispose();
        first.Dispose();

        IDisposable second = await gate.AcquireAsync(ct);
        Task<IDisposable> third = gate.AcquireAsync(ct);
        await AssertPendingAsync(third, ct);

        second.Dispose();
        (await AwaitWithTimeoutAsync(third, ct)).Dispose();
    }

    [Fact]
    public async Task AcquireAsync_CancelledWhileWaiting_ThrowsOperationCanceledException()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new ConnectionTurnGate();
        IDisposable first = await gate.AcquireAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task<IDisposable> waiting = gate.AcquireAsync(cts.Token);
        await AssertPendingAsync(waiting, ct);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        first.Dispose();
    }

    [Fact]
    public void Registry_SameConnection_ReturnsSameGate()
    {
        var connection = new StubGatewayConnection();
        ConnectionTurnGate first = ConnectionTurnGateRegistry.GetOrCreate(connection);
        ConnectionTurnGate second = ConnectionTurnGateRegistry.GetOrCreate(connection);
        Assert.Same(first, second);
    }

    [Fact]
    public void Registry_DifferentConnections_ReturnDifferentGates()
    {
        ConnectionTurnGate first = ConnectionTurnGateRegistry.GetOrCreate(new StubGatewayConnection());
        ConnectionTurnGate second = ConnectionTurnGateRegistry.GetOrCreate(new StubGatewayConnection());
        Assert.NotSame(first, second);
    }

    [Fact]
    public void Registry_NullConnection_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => ConnectionTurnGateRegistry.GetOrCreate(null!));
    }

    private static async Task AssertPendingAsync(Task task, CancellationToken cancellationToken)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken));
        Assert.NotSame(task, completed);
    }

    private static async Task<T> AwaitWithTimeoutAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
        Assert.Same(task, completed);
        return await task;
    }

    /// <summary>
    /// Minimal connection identity stub; the gate and registry never dispatch transport operations.
    /// </summary>
    private sealed class StubGatewayConnection : IGatewayConnection
    {
        public GatewayOptions Options { get; } = new();

        public Task<HubConnection> GetConnectedHubAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EnsureReadyAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
