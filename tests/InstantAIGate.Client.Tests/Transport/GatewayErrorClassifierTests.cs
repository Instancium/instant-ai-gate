namespace InstantAIGate.Client.Tests.Transport;

using System;
using System.IO;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Exceptions;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// Unit tests for the centralized recoverable-error classifier (TZ D4).
/// The matrix pins the exact 1.7.0 behavior: session-loss conditions are retryable, while
/// content-level failures and cancellations must surface to the caller unchanged.
/// </summary>
public sealed class GatewayErrorClassifierTests
{
    [Fact]
    public void IsRecoverableSessionError_SessionLostException_IsRecoverable()
    {
        var exception = new GatewaySessionLostException("session-1", "rollback verification failed");

        Assert.True(GatewayErrorClassifier.IsRecoverableSessionError(exception));
    }

    [Fact]
    public void IsRecoverableSessionError_IOException_IsRecoverable()
    {
        Assert.True(GatewayErrorClassifier.IsRecoverableSessionError(
            new IOException("SignalR connection closed while streaming inference tokens.")));
    }

    [Theory]
    [InlineData("Session 'x' is not active.")]
    [InlineData("SESSION 'X' IS NOT ACTIVE.")]
    [InlineData("Session 'x' was not found.")]
    [InlineData("session 'x' WAS NOT FOUND")]
    public void IsRecoverableSessionError_InvalidOperationExceptionWithDomainPhrase_IsRecoverable(string message)
    {
        Assert.True(GatewayErrorClassifier.IsRecoverableSessionError(new InvalidOperationException(message)));
    }

    [Fact]
    public void IsRecoverableSessionError_InvalidOperationExceptionWithoutDomainPhrase_IsNotRecoverable()
    {
        Assert.False(GatewayErrorClassifier.IsRecoverableSessionError(
            new InvalidOperationException("Gateway returned an unspecified inference error.")));
    }

    [Fact]
    public void IsRecoverableSessionError_ContextOverflow_IsNotRecoverable()
    {
        var exception = new ContextOverflowException("session-1", 4000, 200, 256, 4096);

        Assert.False(GatewayErrorClassifier.IsRecoverableSessionError(exception));
    }

    [Fact]
    public void IsRecoverableSessionError_HubException_IsNotRecoverable()
    {
        Assert.False(GatewayErrorClassifier.IsRecoverableSessionError(
            new HubException("ImageFileContent is not permitted on the remote plane.")));
    }

    [Fact]
    public void IsRecoverableSessionError_Cancellation_IsNotRecoverable()
    {
        Assert.False(GatewayErrorClassifier.IsRecoverableSessionError(new OperationCanceledException()));
    }

    [Fact]
    public void IsRecoverableSessionError_Null_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => GatewayErrorClassifier.IsRecoverableSessionError(null!));
    }
}
