import * as SecureStore from 'expo-secure-store';
import {
  ErrorCode,
  fetchProducts,
  finishTransaction,
  getAvailablePurchases,
  initConnection,
  purchaseUpdatedListener,
  requestPurchase,
  type Product,
  type Purchase,
  type PurchaseError,
  type PurchaseIOS,
} from 'expo-iap';
import { Platform } from 'react-native';
import { ApiError } from '@/api/client';
import { eventsApi } from '@/api/endpoints';

/**
 * Öne çıkarma satın alması (App Store / Google Play, expo-iap). Ürün tüketilebilir: her satın alma etkinliği 24 saat
 * (en geç başlangıcına kadar) öne çıkarır. Satın alma mağazada yapılır, doğrulamayı sunucu yapar
 * (POST /api/events/{id}/promote): sunucu kabul ettiğinde ya da kesin olarak reddettiğinde işlem kapatılır (ürün
 * tüketilir). Sunucuya ulaşılamazsa işlem açık kalır; mağaza onu sonraki açılışta yeniden verir ve bekleyen etkinlik
 * kimliğiyle sunucuya yeniden bildirilir.
 *
 * Mağaza kurulumu: App Store Connect'te "Consumable", Play Console'da tek seferlik ürün; ikisinde de kimlik
 * PROMOTION_PRODUCT.
 */
export const PROMOTION_PRODUCT = 'yakinda_boost_24h';

// Satın alma başlarken hangi etkinlik için olduğu cihaza yazılır: mağaza işlemi, uygulama kapanıp açılsa da yeniden
// verir ama etkinliği bilmez.
const PENDING_EVENT_KEY = 'yakinda.pendingPromotionEvent';

export class PromotionError extends Error {}

let connected: Promise<boolean> | null = null;

/** Mağaza bağlantısını bir kez kurar; başarısız olursa bir sonraki çağrı yeniden dener. */
function connect(): Promise<boolean> {
  if (!connected) {
    connected = initConnection().catch((err: unknown) => {
      connected = null;
      throw err;
    });
  }
  return connected;
}

const isCancelled = (err: unknown) => (err as PurchaseError | undefined)?.code === ErrorCode.UserCancelled;

/** iOS'ta işlem kimliği, Android'de satın alma belirteci: sunucunun mağazaya soracağı anahtar. */
function purchaseKey(p: Purchase): string | null {
  return Platform.OS === 'ios' ? (p as PurchaseIOS).transactionId || p.id : (p.purchaseToken ?? null);
}

/** Aynı işlem aynı anda iki kez gönderilmesin (dinleyici ve geri yükleme aynı anda verebilir). */
const inflight = new Map<string, Promise<string | null>>();

/**
 * Tamamlanmış satın almayı bekleyen etkinlik için sunucuya bildirir ve öne çıkarmanın bitişini döner. Sunucu kabul
 * ederse ya da kesin olarak reddederse (4xx) işlem kapatılır; ağ hatasında açık kalır.
 */
async function report(purchase: Purchase): Promise<string | null> {
  const key = purchaseKey(purchase);
  if (!key || purchase.productId !== PROMOTION_PRODUCT || purchase.purchaseState !== 'purchased') return null;
  const existing = inflight.get(key);
  if (existing) return existing;

  const task = (async () => {
    const eventId = await SecureStore.getItemAsync(PENDING_EVENT_KEY);
    if (!eventId) return null;
    try {
      const { promotedUntil } = await eventsApi.promote(eventId, {
        platform: Platform.OS === 'ios' ? 'ios' : 'android',
        productId: PROMOTION_PRODUCT,
        transactionId: Platform.OS === 'ios' ? key : undefined,
        purchaseToken: Platform.OS === 'android' ? key : undefined,
      });
      await finishTransaction({ purchase, isConsumable: true }).catch(() => undefined);
      await SecureStore.deleteItemAsync(PENDING_EVENT_KEY).catch(() => undefined);
      return promotedUntil;
    } catch (err) {
      if (err instanceof ApiError && err.status >= 400 && err.status < 500) {
        await finishTransaction({ purchase, isConsumable: true }).catch(() => undefined);
        await SecureStore.deleteItemAsync(PENDING_EVENT_KEY).catch(() => undefined);
      }
      throw err;
    } finally {
      inflight.delete(key);
    }
  })();
  inflight.set(key, task);
  return task;
}

/**
 * Mağaza olaylarını dinler: tamamlanan satın alma sunucuya bildirilir. Yarıda kalmış satın almalar (uygulama
 * bildirmeden kapandıysa) da burada tamamlanır. Ekran kapanınca dönen fonksiyon çağrılır.
 */
export function listenPromotions(handlers: {
  onPromoted: (promotedUntil: string) => void;
  onPending: () => void;
  onError: (err: unknown) => void;
}): () => void {
  const sub = purchaseUpdatedListener((purchase) => {
    if (purchase.productId !== PROMOTION_PRODUCT) return;
    if (purchase.purchaseState === 'pending') {
      handlers.onPending();
      return;
    }
    report(purchase)
      .then((until) => {
        if (until) handlers.onPromoted(until);
      })
      .catch(handlers.onError);
  });

  connect()
    .then(() => getAvailablePurchases())
    .then((purchases) => {
      for (const p of purchases) {
        if (p.productId !== PROMOTION_PRODUCT) continue;
        report(p)
          .then((until) => {
            if (until) handlers.onPromoted(until);
          })
          .catch(() => undefined);
      }
    })
    .catch(() => undefined);

  return () => sub.remove();
}

/** Öne çıkarmanın mağazadaki fiyatı (kullanıcının para birimiyle, ör. "₺39,99"); alınamazsa null. */
export async function promotionPrice(): Promise<string | null> {
  try {
    await connect();
    const products = ((await fetchProducts({ skus: [PROMOTION_PRODUCT], type: 'in-app' })) ?? []) as Product[];
    const product = products.find((p) => p.id === PROMOTION_PRODUCT);
    const display = product as { displayPrice?: string; localizedPrice?: string } | undefined;
    return display?.displayPrice ?? display?.localizedPrice ?? null;
  } catch {
    return null;
  }
}

/**
 * Etkinlik için öne çıkarma satın alma penceresini açar; sonuç listenPromotions ile gelir. Vazgeçilirse false.
 * userId satın almaya hesap kimliği olarak yazılır; sunucu satın almanın bu hesaba ait olduğunu buradan anlar.
 */
export async function buyPromotion(eventId: string, userId: string): Promise<boolean> {
  await connect();
  const products = ((await fetchProducts({ skus: [PROMOTION_PRODUCT], type: 'in-app' })) ?? []) as Product[];
  if (!products.some((p) => p.id === PROMOTION_PRODUCT)) {
    throw new PromotionError('Öne çıkarma mağazada henüz hazır değil. Biraz sonra tekrar dene.');
  }

  await SecureStore.setItemAsync(PENDING_EVENT_KEY, eventId);
  try {
    await requestPurchase({
      type: 'in-app',
      request: {
        apple: { sku: PROMOTION_PRODUCT, appAccountToken: userId, andDangerouslyFinishTransactionAutomatically: false },
        google: { skus: [PROMOTION_PRODUCT], obfuscatedAccountId: userId },
      },
    });
    return true;
  } catch (err) {
    if (isCancelled(err)) return false;
    throw err;
  }
}
