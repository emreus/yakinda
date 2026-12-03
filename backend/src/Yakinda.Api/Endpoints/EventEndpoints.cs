using MediatR;
using Yakinda.Application.Events.Update;
using Yakinda.Application.Events.Cancel;
using Yakinda.Application.Events.Common;
using Yakinda.Application.Events.Create;
using Yakinda.Application.Events.GetDetail;
using Yakinda.Application.Events.GetNearby;
using Yakinda.Application.Events.GetParticipants;
using Yakinda.Application.Events.GetRatings;
using Yakinda.Application.Events.Join;
using Yakinda.Application.Events.Leave;
using Yakinda.Application.Events.Participants;
using Yakinda.Application.Events.Promote;
using Yakinda.Application.Events.Rate;
using Yakinda.Application.Media;
using Yakinda.Api.Infrastructure;

namespace Yakinda.Api.Endpoints;

public sealed record RateEventRequest(short Score, string? Comment);

/// <summary>Öne çıkarma satın alması: iOS'ta işlem kimliği, Android'de satın alma belirteci.</summary>
public sealed record PromoteEventRequest(string? Platform, string? ProductId, string? TransactionId, string? PurchaseToken);

public sealed record UpdateEventRequest(
    short CategoryId,
    string Title,
    string? Description,
    DateTimeOffset StartsAt,
    DateTimeOffset? EndsAt,
    double Latitude,
    double Longitude,
    string? PlaceName,
    string? Address,
    int? Capacity);

public static class EventEndpoints
{
    /// <summary>
    /// Etkinlik uçlarını /api/events altına bağlar; hepsi giriş gerektirir. Her uç isteği bir command ya da
    /// query nesnesine çevirip MediatR'a gönderir.
    /// </summary>
    public static RouteGroupBuilder MapEventEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/events").WithTags("Events").RequireAuthorization();

        // PUT /api/events/{id}/image: kapak görselini yükler (yalnızca organizatör). İstek multipart/form-data
        // biçimindedir, dosya "file" alanında gelir; yanıtta görselin adresi döner.
        group.MapPut("/{id:guid}/image", async (Guid id, HttpRequest request, ISender sender, CancellationToken ct) =>
            Results.Ok(await sender.Send(new SetEventImageCommand(id, await request.ReadImageUploadAsync(ct)), ct)));

        // DELETE /api/events/{id}/image: kapak görselini kaldırır (yalnızca organizatör).
        group.MapDelete("/{id:guid}/image", async (Guid id, ISender sender, CancellationToken ct) =>
        {
            await sender.Send(new DeleteEventImageCommand(id), ct);
            return Results.NoContent();
        });

        // GET /api/events/nearby?lat=41.01&lng=28.97&radiusKm=10&categoryId=1&onlyAvailable=true&sort=time&page=1
        // Verilen noktanın çevresindeki etkinlikleri sayfalı döner. lat ve lng zorunludur; yarıçap verilmezse
        // 10 km, sayfa boyutu verilmezse 20 kullanılır. sort: time (başlangıç saati) ya da rating (organizatör
        // puanı), verilmezse yakınlık. q ile başlık, açıklama ve mekan adında metin araması yapılır; from ve
        // to ile başlangıç saati aralığı verilebilir.
        group.MapGet("/nearby", async (
            double lat,
            double lng,
            double? radiusKm,
            short? categoryId,
            DateTimeOffset? from,
            DateTimeOffset? to,
            bool? onlyAvailable,
            string? sort,
            int? page,
            int? pageSize,
            string? q,
            ISender sender,
            CancellationToken ct) =>
        {
            var query = new GetNearbyEventsQuery(
                lat,
                lng,
                radiusKm ?? 10,
                categoryId,
                from,
                to,
                onlyAvailable ?? false,
                sort?.ToLowerInvariant() switch
                {
                    "time" => NearbySort.StartTime,
                    "rating" => NearbySort.OrganizerRating,
                    _ => NearbySort.Distance
                },
                page ?? 1,
                pageSize ?? 20,
                q);

            return Results.Ok(await sender.Send(query, ct));
        });

        // GET /api/events/{id}: etkinlik detayı; isteği yapana özel durum ve yetki bayraklarıyla.
        group.MapGet("/{id:guid}", async (Guid id, ISender sender, CancellationToken ct) =>
            Results.Ok(await sender.Send(new GetEventDetailQuery(id), ct)));

        // POST /api/events: etkinlik oluşturur; 201 ve yeni etkinliğin kimliğini döner.
        group.MapPost("/", async (CreateEventCommand command, ISender sender, CancellationToken ct) =>
        {
            var id = await sender.Send(command, ct);
            return Results.Created($"/api/events/{id}", new { id });
        });

        // PUT /api/events/{id}: organizatör düzenler (başlamadan önce)
        group.MapPut("/{id:guid}", async (Guid id, UpdateEventRequest body, ISender sender, CancellationToken ct) =>
        {
            await sender.Send(new UpdateEventCommand(
                id, body.CategoryId, body.Title, body.Description, body.StartsAt, body.EndsAt,
                body.Latitude, body.Longitude, body.PlaceName, body.Address, body.Capacity), ct);
            return Results.NoContent();
        });

        // POST /api/events/{id}/cancel: etkinliği iptal eder (yalnızca organizatör).
        group.MapPost("/{id:guid}/cancel", async (Guid id, ISender sender, CancellationToken ct) =>
        {
            await sender.Send(new CancelEventCommand(id), ct);
            return Results.NoContent();
        });

        // POST /api/events/{id}/promote: mağazadan alınan öne çıkarmayı etkinliğe uygular (yalnızca organizatör).
        // Satın alma sunucuda mağazaya sorularak doğrulanır; yanıt öne çıkarmanın bitişidir.
        group.MapPost("/{id:guid}/promote", async (Guid id, PromoteEventRequest body, ISender sender, CancellationToken ct) =>
            Results.Ok(await sender.Send(
                new PromoteEventCommand(id, body.Platform, body.ProductId, body.TransactionId, body.PurchaseToken), ct)));

        // POST /api/events/{id}/join: etkinliğe katılır ve alınan durumu döner: Approved (hemen katıldı),
        // Pending (organizatör onayı bekliyor) ya da Waitlisted (kontenjan dolu, bekleme listesinde).
        group.MapPost("/{id:guid}/join", async (Guid id, ISender sender, CancellationToken ct) =>
            Results.Ok(await sender.Send(new JoinEventCommand(id), ct)));

        // POST /api/events/{id}/leave: etkinlikten ya da bekleme listesinden ayrılır.
        group.MapPost("/{id:guid}/leave", async (Guid id, ISender sender, CancellationToken ct) =>
        {
            await sender.Send(new LeaveEventCommand(id), ct);
            return Results.NoContent();
        });

        // GET /api/events/{id}/participants: onaylı katılımcılar; organizatöre ayrıca bekleyen istekler.
        group.MapGet("/{id:guid}/participants", async (Guid id, ISender sender, CancellationToken ct) =>
            Results.Ok(await sender.Send(new GetEventParticipantsQuery(id), ct)));

        // POST /api/events/{id}/participants/{userId}/approve: organizatör katılım isteğini onaylar.
        group.MapPost("/{id:guid}/participants/{userId:guid}/approve", async (Guid id, Guid userId, ISender sender, CancellationToken ct) =>
        {
            await sender.Send(new ReviewParticipantCommand(id, userId, Approve: true), ct);
            return Results.NoContent();
        });

        // POST /api/events/{id}/participants/{userId}/reject: organizatör isteği reddeder ya da onaylı
        // katılımcıyı çıkarır.
        group.MapPost("/{id:guid}/participants/{userId:guid}/reject", async (Guid id, Guid userId, ISender sender, CancellationToken ct) =>
        {
            await sender.Send(new ReviewParticipantCommand(id, userId, Approve: false), ct);
            return Results.NoContent();
        });

        // PUT /api/events/{id}/rating: etkinliğe 1-5 arası puan ve isteğe bağlı yorum verir. PUT olduğu için
        // aynı kullanıcı tekrar gönderirse yeni kayıt açılmaz, önceki puanı güncellenir.
        group.MapPut("/{id:guid}/rating", async (Guid id, RateEventRequest body, ISender sender, CancellationToken ct) =>
            Results.Ok(await sender.Send(new RateEventCommand(id, body.Score, body.Comment), ct)));

        // GET /api/events/{id}/ratings: puan ve yorumlar, sayfalı. Sonuç cache'lendiği için önce görünürlük
        // (etkinlik var mı, engel var mı) ayrı bir sorguyla denetlenir.
        group.MapGet("/{id:guid}/ratings", async (Guid id, int? page, int? pageSize, ISender sender, CancellationToken ct) =>
        {
            // Yorumlar cache'lenir; etkinlik var mı ve organizatörle aramızda engel var mı kontrolü her istekte yapılır.
            await sender.Send(new EnsureEventVisibleQuery(id), ct);
            return Results.Ok(await sender.Send(new GetEventRatingsQuery(id, page ?? 1, pageSize ?? 20), ct));
        });

        return api;
    }
}
