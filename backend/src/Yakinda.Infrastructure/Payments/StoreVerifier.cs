using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yakinda.Application.Abstractions.Payments;
using Yakinda.Application.Exceptions;

namespace Yakinda.Infrastructure.Payments;

/// <summary>
/// Mağaza anahtarları (ortam değişkenleri, Render panelinde; depoya yazılmaz):
/// <list type="bullet">
/// <item><c>Store__Apple</c>: {"issuerId", "keyId", "privateKey"}: App Store Connect → Users and Access → Integrations →
/// In-App Purchase anahtarı (.p8 dosyasının içeriği).</item>
/// <item><c>Store__GooglePlay</c>: Play Console'da "Finansal verileri görüntüleme" ve "Siparişleri yönetme" izni verilmiş
/// Google Cloud hizmet hesabının JSON anahtarı.</item>
/// </list>
/// Boş ya da okunamıyorsa o mağazanın doğrulaması kapalıdır: satın alma 503 alır, uygulamanın geri kalanı çalışır.
/// </summary>
public sealed class StoreOptions
{
    public const string SectionName = "Store";

    public string? Apple { get; set; }
    public string? GooglePlay { get; set; }
    public string BundleId { get; set; } = "com.emreus.yakinda";
    public string PackageName { get; set; } = "com.emreus.yakinda";
}

internal static class StoreCrypto
{
    /// <summary>Base64url (dolgusuz) kodlama: JWT parçaları için.</summary>
    public static string B64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Base64url metni çözer (eksik dolguyu tamamlar).</summary>
    public static byte[] FromB64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    /// <summary>PEM anahtarın gövdesi; panele tek satır yapıştırılmış (satır sonları \n ya da boşluk olmuş) anahtarı da okur.</summary>
    public static byte[] Pkcs8(string pem)
    {
        var body = Regex.Replace(pem.Replace("\\n", "\n"), "-----[A-Z ]+-----", string.Empty);
        return Convert.FromBase64String(Regex.Replace(body, @"\s", string.Empty));
    }

    /// <summary>
    /// JWS'nin içeriği, imzası doğrulanmadan. Yalnızca mağazanın kendisinden, kimliği doğrulanmış bir istekle alınan
    /// yanıtlarda kullanılır (yanıtın kaynağı zaten Apple).
    /// </summary>
    public static JsonNode? JwsPayload(string? jws)
    {
        if (string.IsNullOrEmpty(jws)) return null;
        var parts = jws.Split('.');
        return parts.Length == 3 ? JsonNode.Parse(FromB64Url(parts[1])) : null;
    }
}

/// <summary>App Store Server API: tek bir işlemin bilgisi (Get Transaction Info).</summary>
public sealed class AppleStoreClient(IHttpClientFactory http, IOptions<StoreOptions> options, ILogger<AppleStoreClient> logger)
{
    public const string HttpClientName = "app-store";
    private sealed record Key(string IssuerId, string KeyId, byte[] PrivateKey);

    /// <summary>Anahtarı ayarlardan okur ve geçerli bir EC anahtarı olduğunu denetler; yoksa ya da bozuksa null.</summary>
    private Key? ReadKey()
    {
        var raw = options.Value.Apple;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var n = JsonNode.Parse(raw);
            var (issuer, keyId, pem) = ((string?)n?["issuerId"], (string?)n?["keyId"], (string?)n?["privateKey"]);
            if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(pem)) return null;
            var der = StoreCrypto.Pkcs8(pem);
            using (var ec = ECDsa.Create()) ec.ImportPkcs8PrivateKey(der, out _);
            return new Key(issuer.Trim(), keyId.Trim(), der);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or CryptographicException)
        {
            logger.LogError("App Store anahtarı okunamadı (Store__Apple): {Error}", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>App Store Server API için kısa ömürlü (20 dakika) ES256 imzalı JWT.</summary>
    private string Token(Key key)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", kid = key.KeyId, typ = "JWT" });
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = key.IssuerId, iat = now, exp = now + 1200, aud = "appstoreconnect-v1", bid = options.Value.BundleId,
        });
        var input = $"{StoreCrypto.B64Url(header)}.{StoreCrypto.B64Url(payload)}";
        using var ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(key.PrivateKey, out _);
        return $"{input}.{StoreCrypto.B64Url(ec.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256))}";
    }

    /// <summary>
    /// İşlemin mağazadaki bilgisi. Önce canlı ortama, bulunamazsa test ortamına (TestFlight) sorulur; mağazada
    /// yayınlanmamış uygulamada canlı ortam geçerli anahtarı da 401 ile reddettiği için o durumda da test ortamına
    /// geçilir. Bilinmeyen işlemde, başka uygulamanın işleminde ya da iade edilmiş işlemde null.
    /// </summary>
    public async Task<StorePurchase?> TransactionAsync(string transactionId, CancellationToken cancellationToken)
    {
        var key = ReadKey() ?? throw new ServiceUnavailableException("store.unavailable", "App Store doğrulaması henüz ayarlanmadı.");
        var client = http.CreateClient(HttpClientName);
        var hosts = new[] { ("canlı", "https://api.storekit.itunes.apple.com"), ("sandbox", "https://api.storekit-sandbox.itunes.apple.com") };
        for (var i = 0; i < hosts.Length; i++)
        {
            var (env, host) = hosts[i];
            var lastHost = i == hosts.Length - 1;
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{host}/inApps/v1/transactions/{Uri.EscapeDataString(transactionId)}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(key));
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.NotFound) continue;
            if (response.StatusCode is HttpStatusCode.BadRequest) return null;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("App Store yanıtı {Status} ({Environment})", (int)response.StatusCode, env);
                if (response.StatusCode is HttpStatusCode.Unauthorized && !lastHost) continue;
                throw new ServiceUnavailableException("store.unavailable", "App Store'a şu an ulaşılamıyor. Biraz sonra tekrar dene.");
            }

            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var tx = StoreCrypto.JwsPayload((string?)root?["signedTransactionInfo"]);
            if (tx is null || (string?)tx["bundleId"] != options.Value.BundleId || tx["revocationDate"] is not null)
                return null;
            return new StorePurchase(
                StoreKey: (string?)tx["transactionId"] ?? transactionId,
                ProductId: (string?)tx["productId"] ?? string.Empty,
                AccountId: (string?)tx["appAccountToken"],
                Sandbox: (string?)tx["environment"] == "Sandbox");
        }
        return null;
    }
}

/// <summary>Google Play Developer API: tek seferlik ürün satın alması (purchases.products) ve onayı.</summary>
public sealed class GooglePlayClient(IHttpClientFactory http, IOptions<StoreOptions> options, ILogger<GooglePlayClient> logger)
{
    public const string HttpClientName = "google-play";
    private const string TokenUri = "https://oauth2.googleapis.com/token";
    private const string Api = "https://androidpublisher.googleapis.com/androidpublisher/v3/applications";
    private sealed record Account(string Email, byte[] PrivateKey);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _accessToken;
    private DateTime _accessTokenUntil;

    /// <summary>Hizmet hesabını ayarlardan okur ve RSA anahtarını denetler; yoksa ya da bozuksa null.</summary>
    private Account? ReadAccount()
    {
        var raw = options.Value.GooglePlay;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var n = JsonNode.Parse(raw);
            var (email, pem) = ((string?)n?["client_email"], (string?)n?["private_key"]);
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pem)) return null;
            var der = StoreCrypto.Pkcs8(pem);
            using (var rsa = RSA.Create()) rsa.ImportPkcs8PrivateKey(der, out _);
            return new Account(email.Trim(), der);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or CryptographicException)
        {
            logger.LogError("Google Play anahtarı okunamadı (Store__GooglePlay): {Error}", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Hizmet hesabıyla OAuth erişim belirteci alır; süresi bitene kadar (5 dakika payla) bellekte tutar.</summary>
    private async Task<string> AccessTokenAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_accessToken is not null && DateTime.UtcNow < _accessTokenUntil) return _accessToken;
            var account = ReadAccount() ?? throw new ServiceUnavailableException("store.unavailable", "Google Play doğrulaması henüz ayarlanmadı.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var header = JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" });
            var claims = JsonSerializer.SerializeToUtf8Bytes(new
            {
                iss = account.Email, scope = "https://www.googleapis.com/auth/androidpublisher", aud = TokenUri, iat = now, exp = now + 3600,
            });
            var input = $"{StoreCrypto.B64Url(header)}.{StoreCrypto.B64Url(claims)}";
            using var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(account.PrivateKey, out _);
            var assertion = $"{input}.{StoreCrypto.B64Url(rsa.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";

            using var response = await http.CreateClient(HttpClientName).PostAsync(TokenUri, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion,
            }), cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("Google erişim belirteci alınamadı: {Status}", (int)response.StatusCode);
                throw new ServiceUnavailableException("store.unavailable", "Google Play'e şu an ulaşılamıyor. Biraz sonra tekrar dene.");
            }
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            _accessToken = (string?)body?["access_token"]
                ?? throw new ServiceUnavailableException("store.unavailable", "Google Play'e şu an ulaşılamıyor.");
            _accessTokenUntil = DateTime.UtcNow.AddSeconds(Math.Max(60, ((int?)body?["expires_in"] ?? 3600) - 300));
            return _accessToken;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Erişim belirteciyle Google Play API'ye istek gönderir (POST'ta boş JSON gövdesi).</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(cancellationToken));
        if (method == HttpMethod.Post) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await http.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// Ürün satın almasının durumu. Yalnızca tamamlanmış (purchaseState 0) satın alma döner; iptal edilmiş, ödemesi
    /// bekleyen ya da mağazanın tanımadığı belirteçte null.
    /// </summary>
    public async Task<StorePurchase?> ProductAsync(string productId, string purchaseToken, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, Url(productId, purchaseToken), cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.BadRequest) return null;
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Google Play yanıtı {Status}", (int)response.StatusCode);
            throw new ServiceUnavailableException("store.unavailable", "Google Play'e şu an ulaşılamıyor. Biraz sonra tekrar dene.");
        }

        var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if ((int?)root?["purchaseState"] != 0) return null;
        return new StorePurchase(
            StoreKey: purchaseToken,
            ProductId: (string?)root?["productId"] ?? productId,
            AccountId: (string?)root?["obfuscatedExternalAccountId"],
            // purchaseType 0: lisans testi hesabıyla yapılan test satın alması
            Sandbox: (int?)root?["purchaseType"] == 0);
    }

    /// <summary>Satın almayı onaylar. Google 3 gün içinde onaylanmayan satın almayı iade eder.</summary>
    public async Task AcknowledgeAsync(string productId, string purchaseToken, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, Url(productId, purchaseToken) + ":acknowledge", cancellationToken);
        if (!response.IsSuccessStatusCode)
            logger.LogWarning("Google Play onayı başarısız: {Status}; uygulama satın almayı tüketirken yine onaylanır", (int)response.StatusCode);
    }

    private string Url(string productId, string purchaseToken) =>
        $"{Api}/{Uri.EscapeDataString(options.Value.PackageName)}/purchases/products/{Uri.EscapeDataString(productId)}/tokens/{Uri.EscapeDataString(purchaseToken)}";
}

/// <summary>Platforma göre App Store ya da Google Play'e sorar.</summary>
internal sealed class StoreVerifier(AppleStoreClient apple, GooglePlayClient google, ILogger<StoreVerifier> logger) : IStoreVerifier
{
    /// <summary>iOS'ta işlem bilgisini, Android'de ürün satın almasını mağazadan okur.</summary>
    public Task<StorePurchase?> VerifyConsumableAsync(string platform, string productId, string key, CancellationToken cancellationToken) =>
        platform == "ios" ? apple.TransactionAsync(key, cancellationToken) : google.ProductAsync(productId, key, cancellationToken);

    /// <summary>Android'de satın almayı onaylar; hata kaydı loglanır ama satın alma işlemi bozulmaz.</summary>
    public async Task AcknowledgeAsync(string platform, string productId, string key, CancellationToken cancellationToken)
    {
        if (platform != "android") return;
        try
        {
            await google.AcknowledgeAsync(productId, key, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or ServiceUnavailableException or TaskCanceledException)
        {
            logger.LogWarning("Google Play onayı gönderilemedi: {Error}", ex.GetType().Name);
        }
    }
}
