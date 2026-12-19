// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Storage;
using Silverback.Util;

namespace Silverback.Messaging.Producing.TransactionalOutbox;

/// <summary>
///     Writes to the EntityFramework outbox.
/// </summary>
public class EntityFrameworkOutboxWriter : IOutboxWriter
{
    private readonly EntityFrameworkOutboxSettings _settings;

    private readonly IServiceScopeFactory _serviceScopeFactory;

    private readonly TimeProvider _timeProvider;

    /// <summary>
    ///     Initializes a new instance of the <see cref="EntityFrameworkOutboxWriter" /> class.
    /// </summary>
    /// <param name="settings">
    ///     The outbox settings.
    /// </param>
    /// <param name="serviceScopeFactory">
    ///     The <see cref="IServiceScopeFactory" />.
    /// </param>
    /// <param name="timeProvider">
    ///     The <see cref="TimeProvider" /> used to set the creation timestamp of the messages.
    /// </param>
    public EntityFrameworkOutboxWriter(
        EntityFrameworkOutboxSettings settings,
        IServiceScopeFactory serviceScopeFactory,
        TimeProvider timeProvider)
    {
        _settings = Check.NotNull(settings);
        _serviceScopeFactory = Check.NotNull(serviceScopeFactory);
        _timeProvider = Check.NotNull(timeProvider);
    }

    /// <inheritdoc cref="AddAsync(OutboxMessage,ISilverbackContext?,CancellationToken)" />
    public Task AddAsync(
        OutboxMessage outboxMessage,
        ISilverbackContext? context = null,
        CancellationToken cancellationToken = default) =>
        AddAsync(Enumerable.Repeat(outboxMessage, 1), context, cancellationToken);

    /// <inheritdoc cref="AddAsync(IEnumerable{OutboxMessage},ISilverbackContext?,CancellationToken)" />
    public async Task AddAsync(
        IEnumerable<OutboxMessage> outboxMessages,
        ISilverbackContext? context = null,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(outboxMessages);

        using IServiceScope scope = _serviceScopeFactory.CreateScope();
        DbContext dbContext = _settings.GetDbContext(scope.ServiceProvider, context);
        await using ConfiguredAsyncDisposable disposable = dbContext.ConfigureAwait(false);

        dbContext.UseTransactionIfAvailable(context);

        foreach (OutboxMessage outboxMessage in outboxMessages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            dbContext.Add(MapToEntity(outboxMessage));
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc cref="AddAsync(IAsyncEnumerable{OutboxMessage},ISilverbackContext?,CancellationToken)" />
    public async Task AddAsync(
        IAsyncEnumerable<OutboxMessage> outboxMessages,
        ISilverbackContext? context = null,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(outboxMessages);

        using IServiceScope scope = _serviceScopeFactory.CreateScope();
        DbContext dbContext = _settings.GetDbContext(scope.ServiceProvider, context);
        await using ConfiguredAsyncDisposable disposable = dbContext.ConfigureAwait(false);

        dbContext.UseTransactionIfAvailable(context);

        await foreach (OutboxMessage outboxMessage in outboxMessages.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            dbContext.Add(MapToEntity(outboxMessage));
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private SilverbackOutboxMessage MapToEntity(OutboxMessage outboxMessage) =>
        new()
        {
            Content = outboxMessage.Content,
            Headers = outboxMessage.Headers == null ? null : JsonSerializer.Serialize(outboxMessage.Headers),
            EndpointName = outboxMessage.EndpointName,
            Created = _timeProvider.GetUtcNow().UtcDateTime
        };
}
