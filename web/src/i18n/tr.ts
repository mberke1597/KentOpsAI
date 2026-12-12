// All user-visible strings. Components read text from here, never inline.
import type { AlertStatus, IncidentStatus, Severity } from '../api/types'

export const tr = {
  app: {
    title: 'KentOps AI',
  },
  connection: {
    live: 'Canlı',
    connecting: 'Bağlanıyor',
    offline: 'Bağlantı yok',
  },
  incidents: {
    heading: 'Açık olaylar',
    loading: 'Olaylar yükleniyor',
    loadError: 'Olaylar yüklenemedi.',
    retry: 'Yeniden dene',
    empty: 'Açık olay yok',
    notFound: 'Bu olay bulunamadı.',
    selectPrompt: 'Ayrıntıları görmek için bir olay seçin.',
    detailLoading: 'Olay ayrıntısı yükleniyor',
    detailError: 'Olay ayrıntısı yüklenemedi.',
  },
  detail: {
    summary: 'Türkçe özet',
    noAnalysis: 'Henüz analiz yok.',
    confidence: 'Güven',
    needsReview: 'İnceleme gerekli',
    model: 'Model',
    team: 'Ekip',
    services: 'Servisler',
    severity: 'Önem',
    status: 'Durum',
    alerts: 'Alarmlar',
    noAlerts: 'Bu olaya bağlı alarm yok.',
    alertService: 'Servis',
  },
  status: {
    open: 'Açık',
    analyzing: 'Analiz ediliyor',
    mitigating: 'Azaltılıyor',
    resolved: 'Çözüldü',
  } satisfies Record<IncidentStatus, string>,
  severity: {
    info: 'Bilgi',
    warning: 'Uyarı',
    critical: 'Kritik',
  } satisfies Record<Severity, string>,
  alertStatus: {
    firing: 'Aktif',
    resolved: 'Çözüldü',
  } satisfies Record<AlertStatus, string>,
} as const
