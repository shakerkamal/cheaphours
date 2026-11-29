using CheapHours.Core.Commands;
using CheapHours.Core.Ids;
using CheapHours.Persistence;
using CheapHours.Persistence.Commands;
using CheapHours.Persistence.Outbox;
using MongoDB.Bson;

namespace CheapHours.IntegrationTests.Commands;

/// <summary>
/// The real <see cref="CommandStore"/>, except that the first save matching <c>loseWhen</c> loses to another writer:
/// just before it, the stored command's <c>version</c> is incremented, the way a concurrent dispatcher's claim or
/// release would. The save then finds a newer version and stores nothing, exactly as in a real race.
/// </summary>
internal sealed class RacingCommandStore(IMongoDatabase database, Func<StoredCommand, bool> loseWhen) : ICommandStore
{
    private readonly CommandStore _inner = new(database);
    private int _lost;

    /// <summary>Gets how many saves lost to the simulated writer (0 or 1).</summary>
    public int Lost => Volatile.Read(ref _lost);

    public async Task<StoredCommand?> SaveAsync(StoredCommand command, CancellationToken cancellationToken)
    {
        if (loseWhen(command) && Interlocked.CompareExchange(ref _lost, 1, 0) == 0)
        {
            await database.GetCollection<BsonDocument>(MongoIndexes.Commands).UpdateOneAsync(
                new BsonDocument("_id", command.Id.Value),
                new BsonDocument("$inc", new BsonDocument("version", 1)),
                cancellationToken: cancellationToken);
        }

        return await _inner.SaveAsync(command, cancellationToken);
    }

    public Task<bool> CreateWithOutboxAsync(StoredCommand command, OutboxEntry announcement, CancellationToken cancellationToken) =>
        _inner.CreateWithOutboxAsync(command, announcement, cancellationToken);

    public Task<StoredCommand?> GetAsync(OwnerId ownerId, CommandId commandId, CancellationToken cancellationToken) =>
        _inner.GetAsync(ownerId, commandId, cancellationToken);

    public Task<StoredCommand?> FindAsync(CommandId commandId, CancellationToken cancellationToken) =>
        _inner.FindAsync(commandId, cancellationToken);

    public Task<StoredCommand?> SaveWithOutboxAsync(StoredCommand command, OutboxEntry announcement, CancellationToken cancellationToken) =>
        _inner.SaveWithOutboxAsync(command, announcement, cancellationToken);

    public Task<StoredCommand?> TryClaimAsync(CommandId commandId, string claimant, DateTimeOffset now, TimeSpan duration, CancellationToken cancellationToken) =>
        _inner.TryClaimAsync(commandId, claimant, now, duration, cancellationToken);

    public Task<bool> ReleaseClaimAsync(CommandId commandId, string claimant, CancellationToken cancellationToken) =>
        _inner.ReleaseClaimAsync(commandId, claimant, cancellationToken);

    public Task<long> ExpireClaimsAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        _inner.ExpireClaimsAsync(now, cancellationToken);

    public Task<IReadOnlyList<StoredCommand>> ListInStateAsync(CommandState state, int limit, CancellationToken cancellationToken) =>
        _inner.ListInStateAsync(state, limit, cancellationToken);

    public Task<IReadOnlyList<StoredCommand>> ListSendableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
        _inner.ListSendableAsync(now, limit, cancellationToken);

    public Task<IReadOnlyList<StoredCommand>> ListOpenForDeviceAsync(DeviceId deviceId, CancellationToken cancellationToken) =>
        _inner.ListOpenForDeviceAsync(deviceId, cancellationToken);

    public Task<IReadOnlyList<StoredCommand>> ListForPlanAsync(PlanId planId, CancellationToken cancellationToken) =>
        _inner.ListForPlanAsync(planId, cancellationToken);

    public Task<IReadOnlyList<StoredCommand>> ListForPlanVersionAsync(PlanId planId, int version, CancellationToken cancellationToken) =>
        _inner.ListForPlanVersionAsync(planId, version, cancellationToken);
}
