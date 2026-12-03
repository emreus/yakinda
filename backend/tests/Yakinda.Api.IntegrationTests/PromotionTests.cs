using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Yakinda.Api.IntegrationTests;

/// <summary>
/// Öne çıkarma: organizatör mağazadan aldığı satın almayla etkinliğini 24 saat (en geç başlangıcına kadar) listenin
/// üstüne taşır. Mağaza yerine FakeStoreVerifier kullanılır. Diğer testlerle karışmaması için ıssız konumlar.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PromotionTests(ApiFixture api)
{
    private const string Product = "yakinda_boost_24h";

    /// <summary>Etkinliği verilen satın alma belirteciyle (Android) öne çıkarmayı dener.</summary>
    private static Task<HttpResponseMessage> Promote(TestUser user, Guid eventId, string token, string product = Product) =>
        user.Client.PostAsJsonAsync($"/api/events/{eventId}/promote",
            new { platform = "android", productId = product, purchaseToken = token });

    /// <summary>Etkinlik detayını kullanıcının gözünden okur.</summary>
    private static async Task<JsonNode> Detail(TestUser user, Guid eventId) =>
        await (await user.Client.GetAsync($"/api/events/{eventId}")).ReadJsonAsync(HttpStatusCode.OK);

    /// <summary>Verilen noktanın 5 km çevresindeki etkinliklerin sıralı listesi (varsayılan: uzaklığa göre).</summary>
    private static async Task<List<JsonNode>> Nearby(TestUser user, double lat, double lng, string sort = "Distance")
    {
        var url = FormattableString.Invariant($"/api/events/nearby?lat={lat}&lng={lng}&radiusKm=5&sort={sort}");
        var json = await (await user.Client.GetAsync(url)).ReadJsonAsync(HttpStatusCode.OK);
        return json["items"]!.AsArray().Select(i => i!).ToList();
    }

    /// <summary>
    /// Organizatör öne çıkarınca etkinlik listede (uzaklık sıralamasında daha uzakta olsa da) en üste geçer ve
    /// "isPromoted" taşır; detayda herkes öne çıkarıldığını, yalnız organizatör bitişini görür. Süre 24 saattir ve
    /// Google Play satın alması onaylanır.
    /// </summary>
    [Fact]
    public async Task Promoted_event_comes_first_and_lasts_24_hours()
    {
        var organizer = await api.RegisterAsync();
        var viewer = await api.RegisterAsync();
        var near = await (await api.RegisterAsync()).CreateEventAsync(title: "Yakın", latitude: 33.300, longitude: 33.300);
        var far = await organizer.CreateEventAsync(title: "Uzak", latitude: 33.320, longitude: 33.300, startsAt: DateTimeOffset.UtcNow.AddDays(3));

        var before = await Nearby(viewer, 33.300, 33.300);
        Assert.Equal(near, Guid.Parse(before[0]["id"]!.GetValue<string>()));

        var token = api.Store.Add(organizer.Id);
        var startedAt = DateTime.UtcNow;
        var result = await (await Promote(organizer, far, token)).ReadJsonAsync(HttpStatusCode.OK);
        var until = DateTime.Parse(result["promotedUntil"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        Assert.InRange(until, startedAt.AddHours(24).AddMinutes(-1), DateTime.UtcNow.AddHours(24).AddMinutes(1));
        Assert.Contains(token, api.Store.Acknowledged);

        var after = await Nearby(viewer, 33.300, 33.300);
        Assert.Equal(far, Guid.Parse(after[0]["id"]!.GetValue<string>()));
        Assert.True(after[0]["isPromoted"]!.GetValue<bool>());
        Assert.False(after[1]["isPromoted"]!.GetValue<bool>());

        var seenByViewer = await Detail(viewer, far);
        Assert.True(seenByViewer["isPromoted"]!.GetValue<bool>());
        Assert.Null(seenByViewer["promotedUntil"]);
        Assert.False(seenByViewer["canPromote"]!.GetValue<bool>());

        var seenByOrganizer = await Detail(organizer, far);
        Assert.NotNull(seenByOrganizer["promotedUntil"]);
        Assert.True(seenByOrganizer["canPromote"]!.GetValue<bool>());
    }

    /// <summary>
    /// İkinci satın alma süreyi süren öne çıkarmanın sonuna ekler (48 saat). Aynı satın almanın yeniden gönderilmesi
    /// (uygulama işlemi kapatamadıysa) süreyi bir daha uzatmaz, aynı bitişi döner.
    /// </summary>
    [Fact]
    public async Task Second_purchase_extends_and_a_repeated_purchase_does_not()
    {
        var organizer = await api.RegisterAsync();
        var eventId = await organizer.CreateEventAsync(latitude: 33.400, longitude: 33.400, startsAt: DateTimeOffset.UtcNow.AddDays(5));

        var first = api.Store.Add(organizer.Id);
        var untilFirst = (await (await Promote(organizer, eventId, first)).ReadJsonAsync(HttpStatusCode.OK))["promotedUntil"]!.GetValue<DateTime>();

        var second = api.Store.Add(organizer.Id);
        var untilSecond = (await (await Promote(organizer, eventId, second)).ReadJsonAsync(HttpStatusCode.OK))["promotedUntil"]!.GetValue<DateTime>();
        Assert.Equal(untilFirst.AddHours(24), untilSecond, TimeSpan.FromSeconds(1));

        var repeated = (await (await Promote(organizer, eventId, second)).ReadJsonAsync(HttpStatusCode.OK))["promotedUntil"]!.GetValue<DateTime>();
        Assert.Equal(untilSecond, repeated, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Etkinlik 24 saatten önce başlıyorsa öne çıkarma başlangıçta biter; başlangıca kadar uzamışsa detay artık yeni
    /// satın almaya izin vermez (canPromote false) ve yeni satın alma reddedilir.
    /// </summary>
    [Fact]
    public async Task Promotion_ends_when_the_event_starts()
    {
        var organizer = await api.RegisterAsync();
        var startsAt = DateTimeOffset.UtcNow.AddHours(3);
        var eventId = await organizer.CreateEventAsync(latitude: 33.500, longitude: 33.500, startsAt: startsAt);

        var until = (await (await Promote(organizer, eventId, api.Store.Add(organizer.Id))).ReadJsonAsync(HttpStatusCode.OK))["promotedUntil"]!.GetValue<DateTime>();
        Assert.Equal(startsAt.UtcDateTime, until.ToUniversalTime(), TimeSpan.FromSeconds(1));
        Assert.False((await Detail(organizer, eventId))["canPromote"]!.GetValue<bool>());

        var again = await Promote(organizer, eventId, api.Store.Add(organizer.Id));
        Assert.Equal("promotion.until_start", await again.ProblemCodeAsync(HttpStatusCode.UnprocessableEntity));
    }

    /// <summary>
    /// Reddedilenler: organizatör olmayan (403), mağazanın tanımadığı satın alma, başka hesabın satın alması, başka
    /// bir etkinlikte kullanılmış satın alma (422) ve bilinmeyen ürün (400). Etkinlik öne çıkmamış kalır.
    /// </summary>
    [Fact]
    public async Task Invalid_promotions_are_rejected()
    {
        var organizer = await api.RegisterAsync();
        var stranger = await api.RegisterAsync();
        var eventId = await organizer.CreateEventAsync(latitude: 33.600, longitude: 33.600);
        var otherEvent = await organizer.CreateEventAsync(latitude: 33.600, longitude: 33.601);

        Assert.Equal("event.not_organizer",
            await (await Promote(stranger, eventId, api.Store.Add(stranger.Id))).ProblemCodeAsync(HttpStatusCode.Forbidden));
        Assert.Equal("promotion.invalid_purchase",
            await (await Promote(organizer, eventId, "unknown-token-0123456789abcdef")).ProblemCodeAsync(HttpStatusCode.UnprocessableEntity));
        Assert.Equal("promotion.invalid_purchase",
            await (await Promote(organizer, eventId, api.Store.Add(stranger.Id))).ProblemCodeAsync(HttpStatusCode.UnprocessableEntity));
        await (await Promote(organizer, eventId, "x", product: "baska_urun")).ExpectAsync(HttpStatusCode.BadRequest);

        var used = api.Store.Add(organizer.Id);
        await (await Promote(organizer, otherEvent, used)).ExpectAsync(HttpStatusCode.OK);
        Assert.Equal("promotion.already_used",
            await (await Promote(organizer, eventId, used)).ProblemCodeAsync(HttpStatusCode.UnprocessableEntity));

        Assert.False((await Detail(organizer, eventId))["isPromoted"]!.GetValue<bool>());
    }

    /// <summary>İptal edilmiş etkinlik öne çıkarılamaz (422 event.cancelled).</summary>
    [Fact]
    public async Task Cancelled_event_cannot_be_promoted()
    {
        var organizer = await api.RegisterAsync();
        var eventId = await organizer.CreateEventAsync(latitude: 33.700, longitude: 33.700);
        await (await organizer.Client.PostAsync($"/api/events/{eventId}/cancel", null)).ExpectAsync(HttpStatusCode.NoContent);

        Assert.Equal("event.cancelled",
            await (await Promote(organizer, eventId, api.Store.Add(organizer.Id))).ProblemCodeAsync(HttpStatusCode.UnprocessableEntity));
    }
}
