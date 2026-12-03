const fs = require('fs');
const path = require('path');
const { withStringsXml, withDangerousMod, AndroidConfig } = require('expo/config-plugins');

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

// Android sürüm derlemesinde R8 (kod küçültücü) WorkManager'ın Room veritabanı sınıflarını yeniden adlandırıyor;
// WorkManager açılışta veritabanını yansıtmayla (sınıf adından) kurduğu için uygulama daha ilk ekranda
// "Failed to create an instance of class androidx.work.impl.WorkDatabase" ile çöküyordu (Play dahili test,
// 3 Aralık 2026). WorkManager'ı bildirim kütüphanesi kullanıyor. Bu kurallar o sınıfları olduğu gibi tutar.
const PROGUARD_RULES = `
# Yakında: WorkManager / Room (app.config.js → withRoomProguardRules)
-keep class androidx.work.impl.WorkDatabase { *; }
-keep class androidx.work.impl.WorkDatabase_Impl { *; }
-keep class * extends androidx.room.RoomDatabase { *; }
`;

/**
 * Android'de proguard-rules.pro dosyasının sonuna PROGUARD_RULES'u ekler (bir kez).
 */
function withRoomProguardRules(config) {
  return withDangerousMod(config, [
    'android',
    async (mod) => {
      const file = path.join(mod.modRequest.platformProjectRoot, 'app', 'proguard-rules.pro');
      // Dosya tek seferde açılır; okuma ve ekleme aynı tanıtıcı üzerinden yapılır (yoksa oluşturulur).
      const fd = fs.openSync(file, 'a+');
      try {
        if (!fs.readFileSync(fd, 'utf8').includes('Yakında: WorkManager / Room')) fs.writeSync(fd, PROGUARD_RULES);
      } finally {
        fs.closeSync(fd);
      }
      return mod;
    },
  ]);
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

  return withRoomProguardRules(withAndroidDisplayName({ ...config, ios, android }));
};
