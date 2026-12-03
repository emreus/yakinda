using System.Collections.Concurrent;
using Yakinda.Application.Abstractions.Payments;

namespace Yakinda.Api.IntegrationTests;

/// <summary>
/// App Store ve Google Play yerine geçen sahte doğrulayıcı. Testler bir satın almayı Add ile tanımlar (mağazada
/// varmış gibi); tanımlanmamış satın alma mağazada yok sayılır. Onaylanan satın almalar Acknowledged'da birikir.
/// </summary>
public sealed class FakeStoreVerifier : IStoreVerifier
{
    private readonly ConcurrentDictionary<string, StorePurchase> _purchases = new();

    public ConcurrentBag<string> Acknowledged { get; } = new();

    /// <summary>Mağazada bir satın alma varmış gibi tanımlar ve belirtecini döner (Android biçiminde).</summary>
    public string Add(Guid accountId, string productId = "yakinda_boost_24h")
    {
        var token = "test-token-" + Guid.NewGuid().ToString("N");
        _purchases[token] = new StorePurchase(token, productId, accountId.ToString(), Sandbox: true);
        return token;
    }

    /// <summary>Tanımlanmış satın almayı döner; yoksa null (mağaza tanımıyor).</summary>
    public Task<StorePurchase?> VerifyConsumableAsync(string platform, string productId, string key, CancellationToken cancellationToken) =>
        Task.FromResult(_purchases.TryGetValue(key, out var purchase) ? purchase : null);

    /// <summary>Onaylanan satın almayı kaydeder.</summary>
    public Task AcknowledgeAsync(string platform, string productId, string key, CancellationToken cancellationToken)
    {
        Acknowledged.Add(key);
        return Task.CompletedTask;
    }
}
