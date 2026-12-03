using Yakinda.Application.Abstractions.Persistence;
using Yakinda.Application.Events.Promote;

namespace Yakinda.Infrastructure.Persistence.Repositories;

internal sealed class PromotionRepository(DbSession session) : RepositoryBase(session), IPromotionRepository
{
    /// <summary>Mağaza kimliğiyle kaydedilmiş öne çıkarmayı okur (benzersiz indeks üzerinden).</summary>
    public Task<EventPromotion?> GetByStoreKeyAsync(string storeKey, CancellationToken cancellationToken) =>
        QuerySingleOrDefaultAsync<EventPromotion>("""
            SELECT id AS "Id", event_id AS "EventId", user_id AS "UserId", platform AS "Platform",
                   product_id AS "ProductId", store_key AS "StoreKey", sandbox AS "Sandbox",
                   starts_at AS "StartsAt", ends_at AS "EndsAt"
            FROM event_promotions
            WHERE store_key = @StoreKey
            """, new { StoreKey = storeKey }, cancellationToken);

    /// <summary>Etkinliğin verilen andan sonra biten öne çıkarmalarının en geç bitişini döner.</summary>
    public Task<DateTime?> GetActiveUntilAsync(Guid eventId, DateTime afterUtc, CancellationToken cancellationToken) =>
        ExecuteScalarAsync<DateTime?>("""
            SELECT max(ends_at) FROM event_promotions
            WHERE event_id = @EventId AND ends_at > @After
            """, new { EventId = eventId, After = afterUtc }, cancellationToken);

    /// <summary>Öne çıkarma kaydını ekler; aynı mağaza kimliği ikinci kez eklenemez (benzersiz indeks).</summary>
    public Task AddAsync(EventPromotion promotion, CancellationToken cancellationToken) =>
        ExecuteAsync("""
            INSERT INTO event_promotions (id, event_id, user_id, platform, product_id, store_key, sandbox, starts_at, ends_at)
            VALUES (@Id, @EventId, @UserId, @Platform, @ProductId, @StoreKey, @Sandbox, @StartsAt, @EndsAt)
            """, promotion, cancellationToken);
}
