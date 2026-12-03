const { withStringsXml, AndroidConfig } = require('expo/config-plugins');

// Telefonda görünen uygulama adı. app.json'daki "name" bilerek ASCII'dir ("Yakinda"): iOS'ta Xcode hedefinin
// adı bundan üretilir ve "ı" harfi hedef adında düşürüldüğü için EAS hedefi bulamıyordu ("Could not find
// target 'Yaknda'"). Görünen ad iOS'ta CFBundleDisplayName (app.json), Android'de aşağıdaki app_name ile verilir.
const DISPLAY_NAME = 'Yakında';

/**
 * Android'de uygulamanın telefondaki adını (strings.xml → app_name) DISPLAY_NAME yapar.
 */
function withAndroidDisplayName(config) {
  return withStringsXml(config, (mod) => {
    mod.modResults = AndroidConfig.Strings.setStringItem(
      [{ $: { name: 'app_name', translatable: 'false' }, _: DISPLAY_NAME }],
      mod.modResults,
    );
    return mod;
  });
}

/**
 * app.json'un üzerine derleme anında eklenen ayarlar.
 *
 * APP_LINK_DOMAIN (ör. api.yakinda.app) verilirse paylaşım bağlantıları (https://<alan-adı>/e/{id})
 * doğrudan uygulamada açılır: iOS Universal Links (associatedDomains) ve Android App Links (autoVerify).
 * Sunucu, doğrulama dosyalarını (/.well-known/...) API ayarlarıyla sunar; README → "Paylaşım bağlantısı".
 * Değerler eas.json'daki derleme profillerinden ve EAS ortam değişkenlerinden gelir; Expo Go'da/yerelde boş kalır
 * ve hiçbir şey eklenmez.
 */
module.exports = ({ config }) => {
  const domain = process.env.APP_LINK_DOMAIN;
  // Android'de harita için Google Maps anahtarı (Expo Go kendi anahtarını kullanır; mağaza derlemesinde şart).
  // EAS ortam değişkeni olarak verilir: README → "Mağaza derlemesi".
  const mapsKey = process.env.GOOGLE_MAPS_API_KEY;

  const ios = { ...config.ios };
  const android = { ...config.android };

  if (domain) {
    ios.associatedDomains = [`applinks:${domain}`];
    android.intentFilters = [
      {
        action: 'VIEW',
        autoVerify: true,
        data: [{ scheme: 'https', host: domain, pathPrefix: '/e/' }],
        category: ['BROWSABLE', 'DEFAULT'],
      },
    ];
  }

  if (mapsKey) {
    android.config = { ...android.config, googleMaps: { apiKey: mapsKey } };
  }

  return withAndroidDisplayName({ ...config, ios, android });
};
