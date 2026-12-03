import { useMutation, useQueryClient } from '@tanstack/react-query';
import { router, Stack, useLocalSearchParams } from 'expo-router';
import { useCallback, useEffect, useState, type ReactNode } from 'react';
import { ActivityIndicator, Alert, Image, Linking, Platform, Pressable, RefreshControl, ScrollView, Share, StyleSheet, Text, View } from 'react-native';
import MapView, { Marker } from 'react-native-maps';
import { API_URL, errorMessage, mediaUrl } from '@/api/client';
import { eventsApi, safetyApi } from '@/api/endpoints';
import type { EventDetail, Participant } from '@/api/types';
import { Avatar } from '@/components/Avatar';
import { RatingBadge, StarRating } from '@/components/StarRating';
import { Badge, Button, Card, EmptyState, FullScreenLoader, SectionTitle, TextField } from '@/components/ui';
import { queryKeys, useEventDetail, useInvalidateEvent, useParticipants, useRatings } from '@/hooks/queries';
import { goBackOrHome } from '@/navigation';
import { useAuth } from '@/auth/AuthContext';
import { buyPromotion, listenPromotions, promotionPrice, PromotionError } from '@/store/promotion';
import { colors, font, radius, spacing } from '@/theme';
import { formatDateTimeLong, formatEventBadge, formatEventDate, formatEventRange } from '@/utils/format';

/**
 * Etkinlik detay ekranı. Adresteki kimlikle detayı yükler; yüklenirken gösterge, hata ya da boş
 * sonuçta "bulunamadı" durumu gösterir. Sayfayı bölümlerden kurar: başlık, eylem butonları, katılımcılar
 * (organizatöre yönetim paneli, diğerlerine liste), oylama, şikayet/engelle bağlantıları ve yorumlar.
 * Aşağı çekince detayla birlikte katılımcılar ve yorumlar da yenilenir.
 */
export default function EventDetailScreen() {
  const { id } = useLocalSearchParams<{ id: string }>();
  const eventQuery = useEventDetail(id);
  const event = eventQuery.data;
  const queryClient = useQueryClient();
  const [refreshing, setRefreshing] = useState(false);

  // Aşağı çekince: detay, katılımcılar ve yorumlar ayrı sorgular olduğu için hepsi birlikte yenilenir
  // (anahtarları ['event', id] ile başlar). Yalnızca detay yenilenirse "1 bekleyen" rozeti görünür ama
  // bekleyen kişinin satırı gelmez.
  const onRefresh = useCallback(async () => {
    setRefreshing(true);
    try {
      await queryClient.refetchQueries({ queryKey: queryKeys.event(id), type: 'active' });
    } finally {
      setRefreshing(false);
    }
  }, [queryClient, id]);

  if (eventQuery.isLoading) return <FullScreenLoader />;

  if (eventQuery.isError || !event) {
    return (
      <EmptyState
        emoji="🤷"
        title="Etkinlik bulunamadı"
        message={eventQuery.error ? errorMessage(eventQuery.error) : undefined}
        actionLabel="Geri dön"
        onAction={goBackOrHome}
      />
    );
  }

  return (
    <>
      <Stack.Screen options={{ title: event.categoryName }} />
      <ScrollView
        style={styles.screen}
        contentContainerStyle={styles.content}
        // Klavye açıkken butona ilk dokunuş klavyeyi kapatmakla yetinmesin; iOS'ta yorum kutusu klavyenin
        // altında kalmasın.
        keyboardShouldPersistTaps="handled"
        automaticallyAdjustKeyboardInsets
        refreshControl={<RefreshControl refreshing={refreshing} onRefresh={onRefresh} tintColor={colors.primary} />}
      >
        <Header event={event} />
        <ActionPanel event={event} />
        {event.isOrganizer ? <ParticipantsPanel event={event} /> : <AttendeesPreview event={event} />}
        <RatingPanel event={event} />
        {!event.isOrganizer ? <SafetyLinks event={event} /> : null}
        <RatingsList event={event} />
      </ScrollView>
    </>
  );
}

// ------------------------------------------------------------------ Başlık + bilgiler

/**
 * Etkinliğin üst kısmı: kapak görseli, başlık, durum ve kontenjan rozetleri, tarih, mekan, katılımcı
 * bilgisi, küçük harita ve organizatör kartı.
 */
function Header({ event }: { event: EventDetail }) {
  // İptal edildi / kaldırıldı / bitti / başladı; hiçbiri değilse kontenjan durumu.
  const badge = formatEventBadge(event);

  // Yol tarifini telefonun harita uygulamasında açar: iOS'ta Apple Maps adresi, Android'de geo: bağlantısı.
  const openDirections = () => {
    const { latitude, longitude } = event;
    const label = encodeURIComponent(event.placeName ?? event.title);
    const url =
      Platform.OS === 'ios'
        ? `http://maps.apple.com/?daddr=${latitude},${longitude}&q=${label}`
        : `geo:${latitude},${longitude}?q=${latitude},${longitude}(${label})`;
    Linking.openURL(url).catch(() =>
      Linking.openURL(`https://www.google.com/maps/dir/?api=1&destination=${latitude},${longitude}`),
    );
  };

  const cover = mediaUrl(event.imageUrl);

  return (
    <View style={styles.section}>
      {cover ? <Image source={{ uri: cover }} style={styles.cover} accessibilityLabel="Etkinlik görseli" /> : null}
      <View style={styles.titleRow}>
        <Text style={styles.emoji}>{event.categoryEmoji}</Text>
        <View style={styles.flex}>
          <Text style={font.title}>{event.title}</Text>
          <View style={styles.badgeRow}>
            {event.isPromoted ? <Badge label="⭐ Öne çıkan" tone="primary" /> : null}
            <Badge label={badge.label} tone={badge.tone} />
            {event.joinPolicy === 'ApprovalRequired' ? <Badge label="Organizatör onaylı" tone="primary" /> : null}
          </View>
        </View>
      </View>

      <Card style={styles.infoCard}>
        <InfoRow icon="📅" text={formatEventRange(event.startsAt, event.endsAt)} />
        <InfoRow icon="📍" text={[event.placeName, event.address].filter(Boolean).join(' · ') || 'Konum haritada'} />
        <InfoRow
          icon="👥"
          text={
            event.capacity == null
              ? `${event.participantCount} katılımcı (sınırsız)`
              : `${event.participantCount} / ${event.capacity} katılımcı`
          }
        />
        {event.waitlistCount > 0 ? (
          <InfoRow icon="⏳" text={`${event.waitlistCount} kişi bekleme listesinde`} />
        ) : null}
      </Card>

      <View style={styles.mapBox}>
        <MapView
          // initialRegion yalnızca ilk çizimde uygulanır; etkinliğin yeri düzenlenirse harita yeni konumla
          // yeniden kurulsun diye anahtar konuma bağlıdır.
          key={`${event.latitude},${event.longitude}`}
          style={StyleSheet.absoluteFill}
          initialRegion={{ latitude: event.latitude, longitude: event.longitude, latitudeDelta: 0.008, longitudeDelta: 0.008 }}
          scrollEnabled={false}
          zoomEnabled={false}
          rotateEnabled={false}
          pitchEnabled={false}
        >
          <Marker coordinate={{ latitude: event.latitude, longitude: event.longitude }} pinColor={colors.primary} />
        </MapView>
        <Pressable style={styles.directions} onPress={openDirections}>
          <Text style={styles.directionsText}>Yol tarifi</Text>
        </Pressable>
      </View>

      <Pressable onPress={() => router.push(`/user/${event.organizerId}`)}>
        <Card style={styles.organizerCard}>
          <Avatar name={event.organizerName} url={event.organizerAvatarUrl} size={44} />
          <View style={styles.flex}>
            <Text style={font.small}>Organizatör</Text>
            <Text style={styles.organizerName}>{event.organizerName}</Text>
          </View>
          <RatingBadge value={event.organizerRating} count={event.organizerRatingCount} emptyLabel="Henüz puan yok" />
        </Card>
      </Pressable>

      {event.description ? <Text style={styles.description}>{event.description}</Text> : null}
    </View>
  );
}

/** Tek bilgi satırı: solda simge, sağda metin. */
function InfoRow({ icon, text }: { icon: string; text: string }) {
  return (
    <View style={styles.infoRow}>
      <Text style={styles.infoIcon}>{icon}</Text>
      <Text style={[font.body, styles.flex]}>{text}</Text>
    </View>
  );
}

// ------------------------------------------------------------------ Katıl / Ayrıl / İptal

/**
 * Katıl butonu gösterilmediğinde kullanıcıya nedenini söyler. Organizatör, zaten katılan/bekleyen
 * ya da reddedilen kullanıcı için null döner (onların durumu ayrıca gösteriliyor).
 */
function joinBlockedReason(event: EventDetail): string | null {
  if (event.status === 'Removed') return 'Bu etkinlik topluluk kurallarına aykırı bulunduğu için kaldırıldı.';
  if (event.canJoin || event.isOrganizer || event.status === 'Cancelled') return null;
  if (event.myParticipationStatus === 'Approved' || event.myParticipationStatus === 'Pending') return null;
  if (event.myParticipationStatus === 'Waitlisted') return null;
  if (event.myParticipationStatus === 'Rejected') return null;

  if (new Date(event.startsAt).getTime() <= Date.now()) {
    return 'Etkinlik başladı, artık yeni katılım alınmıyor.';
  }
  if (event.spotsLeft === 0) return 'Kontenjan dolu, şu an katılım alınmıyor.';
  return null;
}

/**
 * Eylem butonları. Hangi butonun görüneceğini sunucunun gönderdiği bayraklar belirler (canJoin, canLeave,
 * canCancel, canEdit, canChat); kullanıcının katılım durumu ve bekleme listesindeki sırası da yazılır.
 * Katıl butonu yoksa nedeni gösterilir.
 */
function ActionPanel({ event }: { event: EventDetail }) {
  const invalidate = useInvalidateEvent();
  // Başarısız işlemde sunucunun mesajını uyarı olarak gösterir.
  const onError = (error: unknown) => Alert.alert('İşlem yapılamadı', errorMessage(error));

  // Katılma isteği. Başarıda etkinlik verisini yeniletir; durum "bekleyen" ya da "bekleme listesi" ise
  // kullanıcıya ne olacağını açıklayan bir uyarı gösterir.
  const join = useMutation({
    mutationFn: () => eventsApi.join(event.id),
    onSuccess: (result) => {
      invalidate(event.id);
      if (result.status === 'Pending') Alert.alert('İstek gönderildi', 'Organizatör onayladığında katılımcı olacaksın.');
      if (result.status === 'Waitlisted') {
        Alert.alert('Bekleme listesindesin', 'Yer açılınca sırayla alınırsın; sıran gelince bildirim gelir.');
      }
    },
    onError,
  });

  // Etkinlikten ayrılma isteği; başarıda etkinlik verisini yeniletir.
  const leave = useMutation({ mutationFn: () => eventsApi.leave(event.id), onSuccess: () => invalidate(event.id), onError });
  // Etkinliği iptal etme isteği (organizatör); başarıda etkinlik verisini yeniletir.
  const cancel = useMutation({ mutationFn: () => eventsApi.cancel(event.id), onSuccess: () => invalidate(event.id), onError });

  // "Vazgeç / Evet" onay penceresi açar; Evet'e basılırsa verilen işlemi çalıştırır.
  const confirm = (title: string, message: string, onConfirm: () => void) =>
    Alert.alert(title, message, [
      { text: 'Vazgeç', style: 'cancel' },
      { text: 'Evet', style: 'destructive', onPress: onConfirm },
    ]);

  const statusText =
    event.myParticipationStatus === 'Approved'
      ? '✅ Katılıyorsun'
      : event.myParticipationStatus === 'Pending'
        ? '⏳ Katılım isteğin onay bekliyor'
        : event.myParticipationStatus === 'Waitlisted'
          ? `🎟️ Bekleme listesindesin${event.myWaitlistPosition ? ` (${event.myWaitlistPosition}. sıra)` : ''}`
        : event.myParticipationStatus === 'Rejected'
          ? 'Katılım isteğin kabul edilmedi'
          : null;

  const blockedReason = joinBlockedReason(event);

  const shareUrl = `${API_URL}/e/${event.id}`;
  // Telefonun paylaşım menüsünü açar: etkinliğin adı, tarihi ve API'deki paylaşım sayfasının bağlantısı.
  // iOS metni ve bağlantıyı ayrı ayrı alır (ikisi de gönderilir); bağlantı metnin içine de yazılırsa
  // mesajda iki kez görünür. Android yalnızca metni kullandığı için bağlantı orada metne eklenir.
  const share = () => {
    const text = `${event.categoryEmoji} ${event.title}\n${formatDateTimeLong(event.startsAt)}`;
    Share.share(Platform.OS === 'ios' ? { message: text, url: shareUrl } : { message: `${text}\n${shareUrl}` }).catch(
      () => undefined,
    );
  };

  // Ayrılma onayı kullanıcının durumuna göre sorulur: onaylı katılımcı yerini bırakır, bekleyen isteğini
  // geri çeker, bekleme listesindeki sırasını kaybeder.
  const leaveConfirm =
    event.myParticipationStatus === 'Pending'
      ? { title: 'İsteği geri çek', message: 'Katılım isteğin iptal edilecek. Emin misin?' }
      : event.myParticipationStatus === 'Waitlisted'
        ? { title: 'Bekleme listesinden çık', message: 'Sıranı kaybedersin; yeniden girersen en sona eklenirsin. Emin misin?' }
        : { title: 'Etkinlikten ayrıl', message: 'Yerini başkası alabilir. Emin misin?' };

  return (
    <View style={styles.actions}>
      <View style={styles.quickRow}>
        {event.canChat ? (
          <Button title="💬 Sohbet" variant="secondary" onPress={() => router.push(`/event/chat/${event.id}`)} style={styles.quickButton} />
        ) : null}
        {event.status === 'Active' ? <Button title="📤 Paylaş" variant="secondary" onPress={share} style={styles.quickButton} /> : null}
      </View>
      {statusText ? <Text style={styles.statusText}>{statusText}</Text> : null}
      {blockedReason ? <Text style={[font.small, styles.blockedText]}>{blockedReason}</Text> : null}

      {event.canJoin ? (
        <Button
          title={
            // Onaylı etkinlikte sırada bekleyen varsa yeni gelen de sıraya girer (sunucudaki kuralla aynı).
            event.spotsLeft === 0 || (event.joinPolicy === 'ApprovalRequired' && event.waitlistCount > 0)
              ? 'Bekleme listesine gir'
              : event.joinPolicy === 'ApprovalRequired'
                ? 'Katılım isteği gönder'
                : 'Katıl'
          }
          onPress={() => join.mutate()}
          loading={join.isPending}
        />
      ) : null}

      {event.canLeave ? (
        <Button
          title={
            event.myParticipationStatus === 'Pending'
              ? 'İsteği geri çek'
              : event.myParticipationStatus === 'Waitlisted'
                ? 'Bekleme listesinden çık'
                : 'Ayrıl'
          }
          variant="ghost"
          onPress={() => confirm(leaveConfirm.title, leaveConfirm.message, () => leave.mutate())}
          loading={leave.isPending}
        />
      ) : null}

      {event.isOrganizer && event.status === 'Active' ? <PromotePanel event={event} /> : null}

      {event.canEdit ? (
        <Button title="Düzenle" variant="secondary" onPress={() => router.push(`/event/edit/${event.id}`)} />
      ) : null}

      {event.canCancel ? (
        <Button
          title="Etkinliği iptal et"
          variant="danger"
          onPress={() => confirm('Etkinliği iptal et', 'Bu işlem geri alınamaz.', () => cancel.mutate())}
          loading={cancel.isPending}
        />
      ) : null}
    </View>
  );
}

// ------------------------------------------------------------------ Öne çıkarma

/**
 * Organizatörün öne çıkarma paneli. Öne çıkarılmışsa bitiş saatini yazar; satın alınabiliyorsa (canPromote)
 * mağaza fiyatıyla "Öne çıkar" butonu gösterir. Satın alma mağazada yapılır, sonucu dinleyici sunucuya bildirir;
 * sunucu kabul edince etkinlik yenilenir.
 */
function PromotePanel({ event }: { event: EventDetail }) {
  const { user } = useAuth();
  const invalidate = useInvalidateEvent();
  const [price, setPrice] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  // Mağaza fiyatı bir kez okunur; mağaza olayları ekran açıkken dinlenir (yarıda kalmış satın alma da burada
  // tamamlanır).
  useEffect(() => {
    let alive = true;
    promotionPrice().then((value) => {
      if (alive) setPrice(value);
    });
    const stop = listenPromotions({
      onPromoted: (until) => {
        setBusy(false);
        invalidate(event.id);
        Alert.alert('Öne çıkarıldı', `Etkinliğin ${formatDateTimeLong(until)} saatine kadar listede üstte görünecek.`);
      },
      onPending: () => {
        setBusy(false);
        Alert.alert('Ödeme bekleniyor', 'Ödeme tamamlanınca etkinliğin öne çıkarılacak.');
      },
      onError: (error) => {
        setBusy(false);
        Alert.alert('Öne çıkarılamadı', errorMessage(error));
      },
    });
    return () => {
      alive = false;
      stop();
    };
  }, [event.id, invalidate]);

  // Mağazanın satın alma penceresini açar; vazgeçilirse ya da hata olursa bekleme durumu kalkar.
  const buy = async () => {
    if (!user) return;
    setBusy(true);
    try {
      const started = await buyPromotion(event.id, user.id);
      if (!started) setBusy(false);
    } catch (error) {
      setBusy(false);
      Alert.alert('Öne çıkarılamadı', error instanceof PromotionError ? error.message : errorMessage(error));
    }
  };

  return (
    <Card style={styles.promoteCard}>
      <Text style={styles.promoteTitle}>⭐ Öne çıkar</Text>
      {event.promotedUntil ? (
        <Text style={font.small}>Etkinliğin {formatDateTimeLong(event.promotedUntil)} saatine kadar listede ve haritada üstte.</Text>
      ) : (
        <Text style={font.small}>24 saat boyunca (etkinlik daha önce başlarsa başlayana kadar) yakındakiler listesinde ve haritada üstte görünsün.</Text>
      )}
      {event.canPromote ? (
        <Button
          title={`${event.promotedUntil ? '24 saat uzat' : 'Öne çıkar'}${price ? ` · ${price}` : ''}`}
          onPress={buy}
          loading={busy}
        />
      ) : null}
    </Card>
  );
}

// ------------------------------------------------------------------ Şikayet / engelle

/** App Store 1.2: kullanıcı içeriğini şikayet etme ve kötü niyetli kullanıcıyı engelleme. */
function SafetyLinks({ event }: { event: EventDetail }) {
  const invalidate = useInvalidateEvent();
  // Organizatörü engeller; başarıda listeleri yeniletir, bilgi verir ve önceki ekrana döner (etkinlik
  // artık görünmez).
  const block = useMutation({
    mutationFn: () => safetyApi.block(event.organizerId),
    onSuccess: () => {
      invalidate();
      Alert.alert('Engellendi', `${event.organizerName} artık etkinliklerini sana gösteremez, sen de onunkileri görmezsin.`);
      goBackOrHome();
    },
    onError: (error) => Alert.alert('İşlem yapılamadı', errorMessage(error)),
  });

  return (
    <View style={styles.safetyRow}>
      <Pressable
        hitSlop={8}
        onPress={() => router.push({ pathname: '/report', params: { targetType: 'Event', targetId: event.id, label: event.title } })}
      >
        <Text style={styles.safetyLink}>🚩 Etkinliği şikayet et</Text>
      </Pressable>
      <Pressable
        hitSlop={8}
        onPress={() =>
          Alert.alert(
            'Organizatörü engelle',
            `${event.organizerName} adlı kullanıcıyı engellemek istiyor musun? Birbirinizin yaklaşan etkinliklerindeki katılımlarınız da sona erer.`,
            [
              { text: 'Vazgeç', style: 'cancel' },
              { text: 'Engelle', style: 'destructive', onPress: () => block.mutate() },
            ],
          )
        }
      >
        <Text style={styles.safetyLink}>🚫 Organizatörü engelle</Text>
      </Pressable>
    </View>
  );
}

// ------------------------------------------------------------------ Katılımcılar

/**
 * Organizatörün katılımcı paneli: önce bekleyen istekler (Onayla / Reddet butonlarıyla), sonra onaylı
 * katılımcılar. Butonlar yalnızca etkinlik aktifken ve başlamadan önce görünür.
 */
function ParticipantsPanel({ event }: { event: EventDetail }) {
  const participants = useParticipants(event.id);
  const invalidate = useInvalidateEvent();
  const queryClient = useQueryClient();

  // Bekleyen isteği onaylar ya da reddeder; başarıda etkinliği ve katılımcı listesini yeniletir.
  // İstek sürerken bütün Onayla / Reddet butonları kapanır: aynı isteğe iki kez basılırsa ikincisi
  // "sadece bekleyen istekler onaylanabilir" hatası döndürür ve başarılı işlemin ardından hata görünür.
  const review = useMutation({
    mutationFn: ({ userId, approve }: { userId: string; approve: boolean }) =>
      approve ? eventsApi.approve(event.id, userId) : eventsApi.reject(event.id, userId),
    onSuccess: () => {
      invalidate(event.id);
      queryClient.invalidateQueries({ queryKey: queryKeys.participants(event.id) });
    },
    onError: (error) => Alert.alert('İşlem yapılamadı', errorMessage(error)),
  });

  const list = participants.data ?? [];
  const pending = list.filter((p) => p.status === 'Pending');
  const approved = list.filter((p) => p.status === 'Approved');
  const notStarted = new Date(event.startsAt).getTime() > Date.now() && event.status === 'Active';

  return (
    <Card style={styles.panel}>
      <SectionTitle right={event.pendingCount > 0 ? <Badge label={`${event.pendingCount} bekleyen`} tone="warning" /> : undefined}>
        Katılımcılar
      </SectionTitle>

      {participants.isLoading ? <ActivityIndicator color={colors.primary} /> : null}
      {participants.isError ? (
        <Text style={font.small} onPress={() => participants.refetch()}>
          Katılımcılar yüklenemedi. Tekrar denemek için dokun.
        </Text>
      ) : null}
      {participants.isSuccess && list.length === 0 ? <Text style={font.small}>Henüz katılan yok.</Text> : null}

      {pending.map((p) => (
        <ParticipantRow key={p.userId} participant={p}>
          {notStarted ? (
            <View style={styles.reviewButtons}>
              <Button
                title="Onayla"
                onPress={() => review.mutate({ userId: p.userId, approve: true })}
                loading={review.isPending && review.variables?.userId === p.userId && review.variables?.approve === true}
                disabled={review.isPending}
                style={styles.smallButton}
              />
              <Button
                title="Reddet"
                variant="ghost"
                onPress={() => review.mutate({ userId: p.userId, approve: false })}
                loading={review.isPending && review.variables?.userId === p.userId && review.variables?.approve === false}
                disabled={review.isPending}
                style={styles.smallButton}
              />
            </View>
          ) : null}
        </ParticipantRow>
      ))}

      {approved.map((p) => (
        <ParticipantRow key={p.userId} participant={p} />
      ))}
    </Card>
  );
}

/**
 * Organizatör olmayanlara gösterilen "Katılanlar" listesi. Hiç katılımcı yoksa istek atılmaz ve bölüm
 * gösterilmez.
 */
function AttendeesPreview({ event }: { event: EventDetail }) {
  const participants = useParticipants(event.id, event.participantCount > 0);
  if (event.participantCount === 0) return null;
  return (
    <Card style={styles.panel}>
      <SectionTitle>Katılanlar</SectionTitle>
      {(participants.data ?? []).map((p) => (
        <ParticipantRow key={p.userId} participant={p} />
      ))}
    </Card>
  );
}

/**
 * Tek katılımcı satırı: fotoğraf, ad ve kendi organizatör puanı. Satıra dokununca kullanıcının profili
 * açılır; sağ tarafa (children) eylem butonları konabilir.
 */
function ParticipantRow({ participant, children }: { participant: Participant; children?: ReactNode }) {
  return (
    <View style={styles.participantRow}>
      <Pressable style={styles.participantInfo} onPress={() => router.push(`/user/${participant.userId}`)}>
        <Avatar name={participant.displayName} url={participant.avatarUrl} size={34} />
        <View style={styles.flex}>
          <Text style={font.body}>{participant.displayName}</Text>
          <RatingBadge value={participant.averageRating} count={participant.ratingCount} emptyLabel="Organizatör puanı yok" />
        </View>
      </Pressable>
      {children}
    </View>
  );
}

// ------------------------------------------------------------------ Oylama

/**
 * Oylama paneli: yalnızca onaylı katılımcıya gösterilir (organizatöre, iptal edilmiş ve kaldırılmış
 * etkinlikte gösterilmez). Oylama henüz açılmadıysa ya da kapandıysa bunu yazar; açıksa yıldız ve yorum
 * formunu gösterir. Daha önce verilen puan formda hazır gelir.
 */
function RatingPanel({ event }: { event: EventDetail }) {
  const invalidate = useInvalidateEvent();
  const queryClient = useQueryClient();
  const [score, setScore] = useState(event.myScore ?? 0);
  const [comment, setComment] = useState(event.myComment ?? '');

  useEffect(() => {
    setScore(event.myScore ?? 0);
    setComment(event.myComment ?? '');
  }, [event.myScore, event.myComment]);

  // Puanı gönderir (boş yorum null olarak gider). Başarıda etkinliği ve yorum listesini yeniletir,
  // teşekkür mesajı gösterir.
  const rate = useMutation({
    mutationFn: () => eventsApi.rate(event.id, score, comment.trim() || null),
    onSuccess: () => {
      invalidate(event.id);
      queryClient.invalidateQueries({ queryKey: queryKeys.ratings(event.id) });
      Alert.alert('Teşekkürler!', 'Puanın organizatörün ortalamasına yansıdı.');
    },
    onError: (error) => Alert.alert('Puan verilemedi', errorMessage(error)),
  });

  const opensAt = new Date(event.ratingOpensAt).getTime();
  const isParticipant = event.myParticipationStatus === 'Approved';

  // Organizatör kendi etkinliğini oylayamaz, katılımcı olmayanlara panel gösterilmez. İptal edilen ya da
  // kaldırılan etkinlik oylanamaz; orada "oylama süresi doldu" yazmak yanıltıcı olur.
  if (event.isOrganizer || !isParticipant || event.status !== 'Active') return null;

  return (
    <Card style={styles.panel}>
      <SectionTitle>{event.myScore ? 'Puanın' : 'Etkinliği puanla'}</SectionTitle>

      {event.canRate ? (
        <>
          <StarRating value={score} onChange={setScore} size={36} />
          <TextField
            label="Yorum (isteğe bağlı)"
            value={comment}
            onChangeText={setComment}
            placeholder="Nasıldı?"
            multiline
            maxLength={500}
          />
          <Button
            title={event.myScore ? 'Puanı güncelle' : 'Puanı gönder'}
            onPress={() => rate.mutate()}
            disabled={score < 1}
            loading={rate.isPending}
          />
        </>
      ) : Date.now() < opensAt ? (
        <Text style={font.small}>Oylama etkinlik başladığında ({formatEventDate(event.ratingOpensAt)}) açılır.</Text>
      ) : (
        <>
          {event.myScore ? <StarRating value={event.myScore} size={24} /> : null}
          <Text style={font.small}>Bu etkinliğin oylama süresi doldu.</Text>
        </>
      )}
    </Card>
  );
}

/**
 * Etkinliğe gelen puan ve yorumların listesi; başlığın sağında ortalama ve oy sayısı. Hiç oy yoksa
 * bölüm gösterilmez.
 */
function RatingsList({ event }: { event: EventDetail }) {
  const ratings = useRatings(event.id);
  if (event.ratingCount === 0) return null;

  return (
    <Card style={styles.panel}>
      <SectionTitle right={<RatingBadge value={event.averageRating} count={event.ratingCount} />}>Değerlendirmeler</SectionTitle>
      {(ratings.data?.items ?? []).map((rating) => (
        <View key={rating.raterId} style={styles.ratingRow}>
          <View style={styles.ratingHeader}>
            <Avatar name={rating.raterName} url={rating.raterAvatarUrl} size={24} />
            <Text style={[styles.raterName, styles.flex]}>{rating.raterName}</Text>
            <StarRating value={rating.score} size={14} />
          </View>
          {rating.comment ? <Text style={font.body}>{rating.comment}</Text> : null}
        </View>
      ))}
    </Card>
  );
}

const styles = StyleSheet.create({
  quickRow: { flexDirection: 'row', gap: spacing.sm },
  quickButton: { flex: 1 },
  safetyRow: { flexDirection: 'row', justifyContent: 'space-between', flexWrap: 'wrap', gap: spacing.md, paddingVertical: spacing.sm },
  safetyLink: { fontSize: 13, color: colors.muted },
  flex: { flex: 1 },
  screen: { backgroundColor: colors.background },
  content: { padding: spacing.lg, gap: spacing.lg, paddingBottom: spacing.xxl },
  section: { gap: spacing.md },
  titleRow: { flexDirection: 'row', gap: spacing.md, alignItems: 'flex-start' },
  emoji: { fontSize: 40 },
  badgeRow: { flexDirection: 'row', flexWrap: 'wrap', gap: spacing.xs, marginTop: spacing.sm },
  infoCard: { gap: spacing.sm },
  infoRow: { flexDirection: 'row', gap: spacing.sm, alignItems: 'flex-start' },
  infoIcon: { fontSize: 16, width: 24 },
  mapBox: { height: 160, borderRadius: radius.lg, overflow: 'hidden' },
  directions: {
    position: 'absolute',
    right: spacing.sm,
    bottom: spacing.sm,
    backgroundColor: colors.card,
    borderRadius: radius.pill,
    paddingHorizontal: spacing.md,
    paddingVertical: spacing.sm,
  },
  directionsText: { color: colors.primary, fontWeight: '600' },
  organizerCard: { flexDirection: 'row', alignItems: 'center', gap: spacing.md },
  cover: { width: '100%', aspectRatio: 16 / 9, borderRadius: radius.lg, backgroundColor: colors.primaryLight },
  organizerName: { fontSize: 16, fontWeight: '600', color: colors.text },
  description: { fontSize: 15, lineHeight: 22, color: colors.text },
  actions: { gap: spacing.sm },
  promoteCard: { gap: spacing.sm, borderColor: colors.primary, borderWidth: 1 },
  promoteTitle: { fontSize: 16, fontWeight: '700', color: colors.text },
  statusText: { fontSize: 15, fontWeight: '600', color: colors.text, textAlign: 'center' },
  blockedText: { textAlign: 'center' },
  panel: { gap: spacing.md },
  participantRow: { flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between', gap: spacing.sm },
  participantInfo: { flexDirection: 'row', alignItems: 'center', gap: spacing.sm, flex: 1 },
  reviewButtons: { flexDirection: 'row', gap: spacing.xs },
  smallButton: { minHeight: 36, paddingHorizontal: spacing.md },
  ratingRow: { gap: 4, paddingTop: spacing.sm, borderTopWidth: StyleSheet.hairlineWidth, borderTopColor: colors.border },
  ratingHeader: { flexDirection: 'row', justifyContent: 'space-between', alignItems: 'center', gap: spacing.sm },
  raterName: { fontWeight: '600', color: colors.text },
});
