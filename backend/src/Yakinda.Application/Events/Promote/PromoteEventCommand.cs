using FluentValidation;
using MediatR;
using Yakinda.Application.Abstractions.Auth;
using Yakinda.Application.Abstractions.Caching;
using Yakinda.Application.Abstractions.Messaging;
using Yakinda.Application.Abstractions.Payments;
using Yakinda.Application.Abstractions.Persistence;
using Yakinda.Application.Events.Common;
using Yakinda.Domain.Common;

namespace Yakinda.Application.Events.Promote;

/// <summary>Öne çıkarmanın kuralları: mağazadaki ürün ve bir satın almanın süresi.</summary>
public static class PromotionRules
{
    /// <summary>Mağazadaki tüketilebilir ürünün kimliği (App Store Connect ve Play Console'da aynı).</summary>
    public const string ProductId = "yakinda_boost_24h";

    /// <summary>Bir satın almanın öne çıkarma süresi; etkinlik daha önce başlarsa başlangıçta biter.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromHours(24);
}

/// <summary>Bir öne çıkarma kaydı: hangi etkinlik, kimin hangi satın almasıyla, ne zamandan ne zamana.</summary>
public sealed record EventPromotion(
    Guid Id,
    Guid EventId,
    Guid UserId,
    string Platform,
    string ProductId,
    string StoreKey,
    bool Sandbox,
    DateTime StartsAt,
    DateTime EndsAt);

/// <summary>
/// Etkinliği öne çıkarır. Uygulama mağazadan satın almayı yapar ve buraya iOS'ta işlem kimliğini (TransactionId),
/// Android'de satın alma belirtecini (PurchaseToken) gönderir; satın alma sunucuda mağazaya sorularak doğrulanır.
/// </summary>
public sealed record PromoteEventCommand(
    Guid EventId,
    string? Platform,
    string? ProductId,
    string? TransactionId,
    string? PurchaseToken) : ICommand<PromotionDto>;

/// <summary>Öne çıkarmanın bittiği an (UTC).</summary>
public sealed record PromotionDto(DateTime PromotedUntil);

internal sealed class PromoteEventCommandValidator : AbstractValidator<PromoteEventCommand>
{
    /// <summary>
    /// Platform "ios" ya da "android" olmalı; ürün öne çıkarma ürünü olmalı. iOS'ta yalnızca rakamlardan oluşan işlem
    /// kimliği, Android'de mağazanın biçimine uyan satın alma belirteci istenir (Cast'teki kurallarla aynı).
    /// </summary>
    public PromoteEventCommandValidator()
    {
        RuleFor(x => x.Platform).Must(p => p is "ios" or "android").WithMessage("Platform ios ya da android olmalı.");
        RuleFor(x => x.ProductId).Equal(PromotionRules.ProductId).WithMessage("Bilinmeyen ürün.");
        When(x => x.Platform == "ios", () =>
            RuleFor(x => x.TransactionId).NotEmpty().Matches("^[0-9]{1,30}$").WithName("İşlem kimliği"));
        When(x => x.Platform == "android", () =>
            RuleFor(x => x.PurchaseToken).NotEmpty().Matches("^[A-Za-z0-9._-]{20,2000}$").WithName("Satın alma belirteci"));
    }
}

internal sealed class PromoteEventCommandHandler(
    IEventRepository events,
    IPromotionRepository promotions,
    IStoreVerifier store,
    ICurrentUser currentUser,
    ICacheInvalidator cacheInvalidator,
    TimeProvider timeProvider) : IRequestHandler<PromoteEventCommand, PromotionDto>
{
    /// <summary>
    /// Etkinliği satır kilidiyle okur (aynı anda iki satın alma sıraya girer); yalnızca organizatör, iptal edilmemiş
    /// ve başlamamış etkinliği öne çıkarabilir. Aynı satın alma daha önce bu etkinlik için kullanıldıysa (uygulama
    /// yeniden gönderdiyse) mevcut bitiş döner; başka bir etkinlikte ya da hesapta kullanıldıysa reddedilir. Satın
    /// alma mağazaya sorulur: ürün ve hesap kimliği eşleşmeli. Süre, varsa süren öne çıkarmanın sonuna eklenir ve
    /// etkinliğin başlangıcını geçmez. Kayıttan sonra Google Play satın alması onaylanır.
    /// </summary>
    public async Task<PromotionDto> Handle(PromoteEventCommand request, CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        var platform = request.Platform!;
        var key = platform == "ios" ? request.TransactionId! : request.PurchaseToken!;

        var ev = await events.GetForUpdateAsync(request.EventId, cancellationToken)
            ?? throw EventErrors.NotFound();
        if (!ev.IsOrganizer(userId))
            throw EventErrors.NotOrganizer();

        // Aynı satın alma ikinci kez gelirse (uygulama işlemi kapatamadan kapandıysa) süre yeniden eklenmez.
        var existing = await promotions.GetByStoreKeyAsync(key, cancellationToken);
        if (existing is not null)
        {
            if (existing.EventId == ev.Id && existing.UserId == userId)
                return new PromotionDto(await promotions.GetActiveUntilAsync(ev.Id, DateTime.UnixEpoch, cancellationToken) ?? existing.EndsAt);
            throw new DomainException("promotion.already_used", "Bu satın alma daha önce kullanılmış.");
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        ev.EnsureCanBePromoted(now);

        var purchase = await store.VerifyConsumableAsync(platform, PromotionRules.ProductId, key, cancellationToken)
            ?? throw new DomainException("promotion.invalid_purchase", "Satın alma doğrulanamadı.");
        if (purchase.ProductId != PromotionRules.ProductId
            || !string.Equals(purchase.AccountId, userId.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new DomainException("promotion.invalid_purchase", "Satın alma doğrulanamadı.");

        // Süren öne çıkarma varsa yeni süre onun sonuna eklenir; etkinlik başlayınca öne çıkarma biter.
        var activeUntil = await promotions.GetActiveUntilAsync(ev.Id, now, cancellationToken);
        var startsAt = activeUntil is { } until && until > now ? until : now;
        var endsAt = startsAt + PromotionRules.Duration;
        if (endsAt > ev.StartsAt)
            endsAt = ev.StartsAt;
        if (endsAt <= startsAt)
            throw new DomainException("promotion.until_start", "Etkinlik başlayana kadar zaten öne çıkarılmış.");

        await promotions.AddAsync(new EventPromotion(
            Guid.NewGuid(), ev.Id, userId, platform, PromotionRules.ProductId, key, purchase.Sandbox,
            startsAt, endsAt), cancellationToken);
        cacheInvalidator.InvalidateAfterCommit(CacheTag.Event(ev.Id), CacheTag.User(userId));

        await store.AcknowledgeAsync(platform, PromotionRules.ProductId, key, cancellationToken);
        return new PromotionDto(endsAt);
    }
}
