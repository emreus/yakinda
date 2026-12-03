using Dapper;
using FluentValidation;
using MediatR;
using Yakinda.Application.Abstractions.Auth;
using Yakinda.Application.Abstractions.Messaging;
using Yakinda.Application.Abstractions.Persistence;
using Yakinda.Application.Common;
using Yakinda.Application.Events.Common;

namespace Yakinda.Application.Events.GetNearby;

public enum NearbySort
{
    Distance,
    StartTime,
    /// <summary>Organizatör puanına göre (az oyla yüksek puan alanı öne çıkarmayan Bayesian ortalama).</summary>
    OrganizerRating
}

/// <summary>
/// Kullanıcının konumuna göre yarıçap içindeki aktif (bitmemiş, iptal edilmemiş) etkinlikler.
/// </summary>
public sealed record GetNearbyEventsQuery(
    double Latitude,
    double Longitude,
    double RadiusKm = 10,
    short? CategoryId = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    bool OnlyAvailable = false,
    NearbySort Sort = NearbySort.Distance,
    int Page = 1,
    int PageSize = 20,
    string? Search = null) : IQuery<PagedResult<EventListItemDto>>;

internal sealed class GetNearbyEventsQueryValidator : AbstractValidator<GetNearbyEventsQuery>
{
    /// <summary>
    /// Yakındakiler sorgusunun kuralları: enlem ve boylam geçerli aralıkta, yarıçap 0,1 ile 100 km arasında,
    /// sayfa 1 ile 1000 arasında, sayfa boyutu 1 ile 50 arasında, arama metni en fazla 100 karakter;
    /// bitiş tarihi verildiyse başlangıç tarihinden sonra olmalı.
    /// </summary>
    public GetNearbyEventsQueryValidator()
    {
        RuleFor(x => x.Latitude).InclusiveBetween(-90d, 90d);
        RuleFor(x => x.Longitude).InclusiveBetween(-180d, 180d);
        RuleFor(x => x.RadiusKm).InclusiveBetween(0.1d, 100d).WithName("Yarıçap");
        RuleFor(x => x.Page).InclusiveBetween(1, Paging.MaxPage);
        RuleFor(x => x.PageSize).InclusiveBetween(1, 50);
        RuleFor(x => x.Search).MaximumLength(100).WithName("Arama");
        RuleFor(x => x.To)
            .Must((query, to) => to is null || query.From is null || to > query.From)
            .WithMessage("Bitiş tarihi başlangıç tarihinden sonra olmalı.");
    }
}

internal sealed class GetNearbyEventsQueryHandler(IDbConnectionFactory db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IRequestHandler<GetNearbyEventsQuery, PagedResult<EventListItemDto>>
{
    /// <summary>
    /// Verilen noktanın çevresindeki etkinlikleri sayfalı döner. Tek SQL çalışır: PostGIS ST_DWithin ile
    /// yarıçap içindeki aktif ve bitmemiş etkinlikler seçilir; kategori, tarih, "yeri olanlar" ve arama
    /// filtreleri uygulanır; organizatörüyle arada engel olanlar çıkarılır; mesafe ST_Distance ile metre
    /// olarak hesaplanır ve yakınlığa, zamana ya da organizatör puanına göre sıralanır. Sayfa boyutundan bir
    /// fazla satır istenir; fazlalık geldiyse atılır ve HasMore true olur.
    /// </summary>
    public async Task<PagedResult<EventListItemDto>> Handle(GetNearbyEventsQuery query, CancellationToken cancellationToken)
    {
        // ORDER BY kullanıcı girdisinden değil enum'dan üretilir (SQL injection riski yok). Öne çıkarılmış
        // etkinlikler her sıralamada önce gelir; kendi aralarında seçilen sıralamaya göre dizilir.
        var orderBy = query.Sort switch
        {
            NearbySort.StartTime => "e.starts_at ASC, distance_meters ASC",
            NearbySort.OrganizerRating => "organizer_score DESC, distance_meters ASC",
            _ => "distance_meters ASC, e.starts_at ASC"
        };

        var search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();

        // ST_DWithin + GiST index => yarıçap filtresi index üzerinden çalışır.
        var sql = $"""
            WITH origin AS (
                SELECT ST_SetSRID(ST_MakePoint(@Longitude, @Latitude), 4326)::geography AS point
            ),
            -- Bayesian ortalama: (C·m + Σpuan) / (C + n). m = tüm organizatörlerin ortalaması, C = {PriorWeight}.
            -- Tek oyla 5,0 alan biri 200 oyla 4,8 alanın önüne geçmez; oy arttıkça kendi ortalamasına yaklaşır.
            prior AS (
                SELECT COALESCE(SUM(rating_sum)::float8 / NULLIF(SUM(rating_count), 0), {DefaultPrior}) AS mean
                FROM users
            )
            SELECT {EventSql.ListItemColumns},
                   ST_Distance(e.location, o.point) AS distance_meters,
                   ({PriorWeight} * p.mean + u.rating_sum) / ({PriorWeight} + u.rating_count) AS organizer_score,
                   EXISTS (SELECT 1 FROM event_promotions pr
                            WHERE pr.event_id = e.id AND pr.ends_at > @Now) AS is_promoted
            FROM events e
            JOIN categories c ON c.id = e.category_id
            JOIN users u      ON u.id = e.organizer_id
            CROSS JOIN origin o
            CROSS JOIN prior p
            WHERE e.status = 0
              AND ST_DWithin(e.location, o.point, @RadiusMeters)
              AND {EventSql.EffectiveEndsAt} >= @Now
              AND (@CategoryId::smallint IS NULL OR e.category_id = @CategoryId::smallint)
              AND (@From::timestamptz IS NULL OR e.starts_at >= @From::timestamptz)
              AND (@To::timestamptz IS NULL OR e.starts_at <= @To::timestamptz)
              AND (NOT @OnlyAvailable OR e.capacity IS NULL OR e.participant_count < e.capacity)
              AND (@Search::text IS NULL
                   OR e.title ILIKE @SearchPattern
                   OR e.description ILIKE @SearchPattern
                   OR e.place_name ILIKE @SearchPattern)
              AND NOT {Safety.BlockSql.EitherWay("@ViewerId", "e.organizer_id")}
            ORDER BY is_promoted DESC, {orderBy}, e.id
            LIMIT @Limit OFFSET @Offset
            """;

        var parameters = new
        {
            query.Latitude,
            query.Longitude,
            RadiusMeters = query.RadiusKm * 1000,
            Now = timeProvider.GetUtcNow().UtcDateTime,
            query.CategoryId,
            From = query.From?.UtcDateTime,
            To = query.To?.UtcDateTime,
            query.OnlyAvailable,
            ViewerId = currentUser.RequireUserId(),
            Search = search,
            SearchPattern = search is null ? null : $"%{EscapeLike(search)}%",
            Limit = query.PageSize + 1, // bir fazlasını çekip "HasMore" hesaplanır
            Offset = (query.Page - 1) * query.PageSize
        };

        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        var rows = (await connection.QueryAsync<EventListItemDto>(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken))).AsList();

        var hasMore = rows.Count > query.PageSize;
        if (hasMore)
            rows.RemoveAt(rows.Count - 1);

        return new PagedResult<EventListItemDto>(rows, query.Page, query.PageSize, hasMore);
    }

    private const int PriorWeight = 5;
    private const string DefaultPrior = "3.5";

    /// <summary>Kullanıcının yazdığı %, _ ve \ karakterleri joker değil, düz metin olarak aransın.</summary>
    private static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
