-- =====================================================================
-- Öne çıkarma: organizatörün mağazadan satın aldığı süreli öne çıkarmalar
-- =====================================================================

-- Her satır bir satın alma. store_key mağazanın satın almaya verdiği kimlik (iOS işlem kimliği, Android
-- satın alma belirteci); benzersizdir, aynı satın alma ikinci kez kullanılamaz. Etkinlik, ends_at'i şu andan
-- sonra olan bir satırı varsa öne çıkmış sayılır.
CREATE TABLE event_promotions (
    id          uuid PRIMARY KEY,
    event_id    uuid        NOT NULL REFERENCES events (id),
    user_id     uuid        NOT NULL REFERENCES users (id),
    platform    varchar(10) NOT NULL CHECK (platform IN ('ios', 'android')),
    product_id  varchar(100) NOT NULL,
    store_key   varchar(2000) NOT NULL,
    sandbox     boolean     NOT NULL,
    starts_at   timestamptz NOT NULL,
    ends_at     timestamptz NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_event_promotions_time CHECK (ends_at > starts_at)
);

CREATE UNIQUE INDEX ux_event_promotions_store_key ON event_promotions (store_key);
CREATE INDEX ix_event_promotions_event ON event_promotions (event_id, ends_at DESC);
