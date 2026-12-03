namespace Yakinda.Application.Abstractions.Payments;

/// <summary>
/// Mağazanın doğruladığı tek seferlik (tüketilebilir) satın alma. StoreKey: iOS'ta işlem kimliği, Android'de satın alma
/// belirteci. AccountId: satın alırken verilen hesap kimliği (iOS appAccountToken, Android obfuscatedAccountId); satın
/// almanın hangi kullanıcıya ait olduğu buradan anlaşılır. Sandbox: test satın alması (TestFlight, lisans testi).
/// </summary>
public sealed record StorePurchase(string StoreKey, string ProductId, string? AccountId, bool Sandbox);

/// <summary>
/// App Store ve Google Play satın almalarını mağazanın sunucusuna sorarak doğrular. Uygulamanın gönderdiği bilgiye
/// güvenilmez: ürün, hesap ve durum mağazanın yanıtından okunur.
/// </summary>
public interface IStoreVerifier
{
    /// <summary>
    /// Satın almanın mağazadaki durumunu okur. Mağaza tanımıyorsa, satın alma iptal ya da iade edilmişse ya da ödeme
    /// bekliyorsa null döner. Mağaza anahtarı ayarlı değilse ya da mağazaya ulaşılamıyorsa ServiceUnavailableException.
    /// platform: "ios" ya da "android"; key: iOS'ta işlem kimliği, Android'de satın alma belirteci.
    /// </summary>
    Task<StorePurchase?> VerifyConsumableAsync(string platform, string productId, string key, CancellationToken cancellationToken);

    /// <summary>
    /// Google Play'de satın almayı onaylar (3 gün içinde onaylanmayan satın alma iade edilir). iOS'ta bir şey yapmaz.
    /// Başarısızlık sessizce loglanır: uygulama da işlemi kapatırken satın almayı tüketir.
    /// </summary>
    Task AcknowledgeAsync(string platform, string productId, string key, CancellationToken cancellationToken);
}
