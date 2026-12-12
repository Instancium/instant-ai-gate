namespace InstantAIGate.Client.Transport;

using System;
using InstantAIGate.Client.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Default <see cref="IGatewayConnectionPool"/> cloning validated base <see cref="GatewayOptions"/>
/// into isolated <see cref="GatewayConnection"/> instances.
/// </summary>
public sealed class GatewayConnectionPool : IGatewayConnectionPool
{
    private readonly GatewayOptions _baseOptions;
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="GatewayConnectionPool"/> class.
    /// </summary>
    /// <param name="baseOptions">Validated base gateway options.</param>
    /// <param name="loggerFactory">Logger factory used to construct per-connection loggers.</param>
    public GatewayConnectionPool(IOptions<GatewayOptions> baseOptions, ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(baseOptions);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _baseOptions = baseOptions.Value ?? throw new ArgumentNullException(nameof(baseOptions));
        _baseOptions.Validate();
        _loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    public IGatewayConnection CreateIsolatedConnection(
        string? llmRepoId = null,
        string? embeddingRepoId = null,
        string? clientIdSuffix = null)
    {
        string? clientId = string.IsNullOrWhiteSpace(clientIdSuffix)
            ? null
            : $"{_baseOptions.ClientId}-{clientIdSuffix.Trim()}";

        GatewayOptions cloned = GatewayOptionsCloner.Clone(
            _baseOptions,
            llmRepoIdOverride: llmRepoId,
            embeddingRepoIdOverride: embeddingRepoId,
            clientIdOverride: clientId);

        return new GatewayConnection(
            Options.Create(cloned),
            _loggerFactory.CreateLogger<GatewayConnection>());
    }
}