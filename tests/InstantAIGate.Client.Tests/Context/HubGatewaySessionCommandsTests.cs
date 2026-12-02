namespace InstantAIGate.Client.Tests.Context;

using InstantAIGate.Client.Context;

/// <summary>
/// Smoke tests proving the SDK test assembly can consume internal seams through
/// InternalsVisibleTo and that the default hub adapter guards its inputs.
/// WHY: validates the project-to-SDK wiring (internal visibility + test runner)
/// before reconnect, turn-gate, and classifier work is layered on top. No network involved.
/// </summary>
public sealed class HubGatewaySessionCommandsTests
{
    [Fact]
    public void FromScope_NullScope_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => HubGatewaySessionCommands.FromScope(null!));
    }

    [Fact]
    public void Constructor_NullHub_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new HubGatewaySessionCommands(null!));
    }
}

